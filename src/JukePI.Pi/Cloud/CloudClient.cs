using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using JukePI.Pi.Core;
using JukePI.Shared.Dtos;
using JukePI.Shared.Protocol;

namespace JukePI.Pi.Cloud;

/// <summary>
/// Persistent outbound WSS /ws/device client with pairing flow, exponential backoff, and 4001 revoke handling.
/// </summary>
public sealed class CloudClient
{
    public static readonly double[] BackoffScheduleSeconds = [1.0, 2.0, 5.0, 10.0, 30.0, 60.0];

    private readonly ConfigManager _configManager;
    private readonly CredentialsStore _credentialsStore;
    private readonly StateMachine? _stateMachine;
    private readonly AlarmManager? _alarmManager;
    private readonly CommandHandler? _commandHandler;
    private readonly SyncManager? _syncManager;
    private readonly Func<WifiStatusDto> _wifiProvider;
    private readonly Func<string, PairingClient> _pairingClientFactory;
    private readonly string _hardwareId;
    private readonly string _softwareVersion;
    private readonly double _pairingPollIntervalSeconds;
    private readonly double _pairingRetryIntervalSeconds;

    private CancellationTokenSource? _cts;
    private Task? _mainTask;
    private TaskCompletionSource<bool>? _newCodeSignal;
    private Channel<DeviceEnvelope>? _sendChannel;
    private long _startedTicks;

    public bool IsConnected { get; private set; }

    public CloudClient(
        ConfigManager configManager,
        CredentialsStore? credentialsStore = null,
        StateMachine? stateMachine = null,
        AlarmManager? alarmManager = null,
        CommandHandler? commandHandler = null,
        SyncManager? syncManager = null,
        Func<WifiStatusDto>? wifiProvider = null,
        Func<string, PairingClient>? pairingClientFactory = null,
        string? hardwareId = null,
        string? softwareVersion = null,
        double pairingPollIntervalSeconds = 2.5,
        double pairingRetryIntervalSeconds = 5.0)
    {
        _configManager = configManager;
        _credentialsStore = credentialsStore ?? new CredentialsStore();
        _stateMachine = stateMachine;
        _alarmManager = alarmManager;
        _commandHandler = commandHandler;
        _syncManager = syncManager;
        _wifiProvider = wifiProvider ?? (() => WifiInfoProvider.GetWifiStatus());
        _pairingClientFactory = pairingClientFactory ?? (url => new PairingClient(url));
        _hardwareId = string.IsNullOrWhiteSpace(hardwareId) ? CredentialsStore.GetHardwareId() : hardwareId;
        _softwareVersion = string.IsNullOrWhiteSpace(softwareVersion) ? PiVersion.Current : softwareVersion;
        _pairingPollIntervalSeconds = Math.Max(0.05, pairingPollIntervalSeconds);
        _pairingRetryIntervalSeconds = Math.Max(0.05, pairingRetryIntervalSeconds);

        _stateMachine?.SetCloudEventSink((action, payload) => SendEvent(action, payload));
    }

    public static string BuildWebSocketUrl(string serverUrl)
    {
        var cleaned = (serverUrl ?? string.Empty).Trim().TrimEnd('/');
        var uri = new Uri(cleaned);
        var wsScheme = string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws";
        var basePath = uri.AbsolutePath.TrimEnd('/');
        return $"{wsScheme}://{uri.Authority}{basePath}/ws/device";
    }

    public static double ComputeBackoffSeconds(int attempt, Random? rng = null)
    {
        var idx = Math.Clamp(attempt, 0, BackoffScheduleSeconds.Length - 1);
        var baseDelay = BackoffScheduleSeconds[idx];
        var generator = rng ?? Random.Shared;
        var jitter = baseDelay * 0.2 * generator.NextDouble();
        return Math.Round(baseDelay + jitter, 3);
    }

    public bool Start()
    {
        if (_mainTask is { IsCompleted: false }) return true;
        _cts = new CancellationTokenSource();
        _startedTicks = Environment.TickCount64;
        _sendChannel = Channel.CreateBounded<DeviceEnvelope>(new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.DropOldest
        });
        _mainTask = Task.Run(() => MainLoopAsync(_cts.Token));
        return true;
    }

    public void Stop(int timeoutMs = 5000)
    {
        try { _cts?.Cancel(); } catch { }
        try { _newCodeSignal?.TrySetResult(true); } catch { }
        try { _mainTask?.Wait(timeoutMs); } catch { }
        _cts?.Dispose();
        _cts = null;
        _mainTask = null;
        IsConnected = false;
    }

    public void RequestNewPairingCode()
        => _newCodeSignal?.TrySetResult(true);

    public bool SendEvent(string action, object? payload = null)
    {
        if (!IsConnected || _sendChannel is null)
            return false;

        object? effectivePayload = payload;
        if (action == DeviceActions.StatusSnapshot && payload is DeviceStatusDto statusDto && statusDto.Wifi is null)
        {
            try { statusDto.Wifi = _wifiProvider(); } catch { }
        }

        var envelope = new DeviceEnvelope
        {
            Version = 1,
            Id = Guid.NewGuid().ToString(),
            Type = DeviceMessageTypes.Event,
            Action = action,
            Timestamp = DateTimeOffset.UtcNow,
            Ok = true,
            Payload = effectivePayload is null
                ? JsonDocument.Parse("{}").RootElement.Clone()
                : JsonSerializer.SerializeToElement(effectivePayload, DeviceEnvelope.SerializerOptions)
        };

        return _sendChannel.Writer.TryWrite(envelope);
    }

    private async Task MainLoopAsync(CancellationToken ct)
    {
        var backoffAttempt = 0;

        while (!ct.IsCancellationRequested)
        {
            var creds = _credentialsStore.Load();
            if (creds is null)
            {
                backoffAttempt = 0;
                var paired = await RunPairingCycleAsync(ct);
                if (!paired) continue;
                creds = _credentialsStore.Load();
                if (creds is null) continue;
            }

            _stateMachine?.SetPairingState(null);
            var outcome = await RunWebSocketSessionAsync(creds, ct);
            IsConnected = false;

            if (outcome == "revoked")
            {
                _credentialsStore.Delete();
                backoffAttempt = 0;
                continue;
            }
            if (outcome == "stopped" || ct.IsCancellationRequested)
                break;
            if (outcome == "connected_then_dropped")
                backoffAttempt = 0;

            var delay = ComputeBackoffSeconds(backoffAttempt++);
            try { await Task.Delay(TimeSpan.FromSeconds(delay), ct); } catch { break; }
        }
    }

    private async Task<bool> RunPairingCycleAsync(CancellationToken ct)
    {
        _newCodeSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverUrl = (_configManager.GetConfig().Cloud.ServerUrl ?? "https://jukepi.example.com").Trim().TrimEnd('/');
        var pairingClient = _pairingClientFactory(serverUrl);

        _stateMachine?.SetPairingState(new PairingState("initializing"));

        PairingSessionInfo session;
        try
        {
            session = await pairingClient.InitPairingAsync(_hardwareId, _softwareVersion, ct);
        }
        catch (PairingException ex)
        {
            _stateMachine?.SetPairingState(new PairingState("error", ErrorMessage: ex.Message));
            await WaitOrNewCodeAsync(_pairingRetryIntervalSeconds, ct);
            return false;
        }

        var expiresAt = session.CreatedAtMonotonic + session.ExpiresInSeconds;
        _stateMachine?.SetPairingState(new PairingState("pending", session.Code, session.VerifyUrl, expiresAt));

        while (!ct.IsCancellationRequested)
        {
            if (_newCodeSignal.Task.IsCompleted)
                return false;

            var nowMono = Environment.TickCount64 / 1000.0;
            if (nowMono >= expiresAt)
            {
                _stateMachine?.SetPairingState(new PairingState(
                    "expired", session.Code, session.VerifyUrl, expiresAt,
                    "Code abgelaufen – tippe auf „Neuen Code“."));
                await WaitForNewCodeIndefinitelyAsync(ct);
                return false;
            }

            PairingPollResponse pollRes;
            try
            {
                pollRes = await pairingClient.PollOnceAsync(session.PairingId, session.PollSecret, ct);
            }
            catch (PairingException ex)
            {
                _stateMachine?.SetPairingState(new PairingState("error", session.Code, session.VerifyUrl, expiresAt, ex.Message));
                await WaitOrNewCodeAsync(_pairingRetryIntervalSeconds, ct);
                continue;
            }

            if (pollRes.Status == "approved" && !string.IsNullOrEmpty(pollRes.DeviceId) && !string.IsNullOrEmpty(pollRes.DeviceToken))
            {
                _credentialsStore.Save(new DeviceCredentials
                {
                    DeviceId = pollRes.DeviceId,
                    DeviceToken = pollRes.DeviceToken,
                    ServerUrl = serverUrl
                });
                _stateMachine?.SetPairingState(null);
                return true;
            }

            if (pollRes.Status == "expired")
            {
                _stateMachine?.SetPairingState(new PairingState(
                    "expired", session.Code, session.VerifyUrl, expiresAt,
                    "Code abgelaufen – tippe auf „Neuen Code“."));
                await WaitForNewCodeIndefinitelyAsync(ct);
                return false;
            }

            _stateMachine?.SetPairingState(new PairingState("pending", session.Code, session.VerifyUrl, expiresAt));
            await WaitOrNewCodeAsync(_pairingPollIntervalSeconds, ct);
        }

        return false;
    }

    private async Task<string> RunWebSocketSessionAsync(DeviceCredentials credentials, CancellationToken ct)
    {
        var serverUrl = !string.IsNullOrEmpty(credentials.ServerUrl)
            ? credentials.ServerUrl
            : (_configManager.GetConfig().Cloud.ServerUrl ?? "https://jukepi.example.com");
        var wsUrl = BuildWebSocketUrl(serverUrl);
        var wasConnected = false;

        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Authorization", $"Bearer {credentials.DeviceToken}");
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);

        try
        {
            await ws.ConnectAsync(new Uri(wsUrl), ct);
            IsConnected = true;
            wasConnected = true;

            var helloPayload = BuildHelloPayload();
            var hello = new DeviceEnvelope
            {
                Version = 1,
                Id = Guid.NewGuid().ToString(),
                Type = DeviceMessageTypes.Event,
                Action = DeviceActions.DeviceHello,
                Timestamp = DateTimeOffset.UtcNow,
                Ok = true,
                Payload = JsonSerializer.SerializeToElement(helloPayload, DeviceEnvelope.SerializerOptions)
            };
            await SendEnvelopeAsync(ws, hello, ct);
            _syncManager?.TriggerSync();

            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var recvTask = ReceiveLoopAsync(ws, sessionCts.Token);
            var sendTask = SendLoopAsync(ws, sessionCts.Token);
            var hbTask = HeartbeatLoopAsync(ws, sessionCts.Token);

            var completed = await Task.WhenAny(recvTask, sendTask, hbTask);
            sessionCts.Cancel();
            try { await Task.WhenAll(recvTask, sendTask, hbTask); } catch { }

            if (ct.IsCancellationRequested)
            {
                if (ws.State == WebSocketState.Open)
                    try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "shutdown", CancellationToken.None); } catch { }
                return "stopped";
            }

            if (ws.CloseStatus.HasValue && (int)ws.CloseStatus.Value == DeviceWebSocketCloseCodes.DeviceRevoked)
                return "revoked";

            if (completed == recvTask && await recvTask == "revoked")
                return "revoked";

            return "connected_then_dropped";
        }
        catch (WebSocketException ex) when (ex.Message.Contains("401", StringComparison.Ordinal))
        {
            return "revoked";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return "stopped";
        }
        catch
        {
            return wasConnected ? "connected_then_dropped" : "failed";
        }
    }

    private async Task<string> ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();

        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            ms.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    if ((int?)result.CloseStatus == DeviceWebSocketCloseCodes.DeviceRevoked)
                        return "revoked";
                    return "closed";
                }
                if (result.MessageType == WebSocketMessageType.Text)
                    ms.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            if (result.MessageType != WebSocketMessageType.Text) continue;

            var raw = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            DeviceEnvelope? env;
            try
            {
                env = JsonSerializer.Deserialize<DeviceEnvelope>(raw, DeviceEnvelope.SerializerOptions);
            }
            catch
            {
                continue;
            }

            if (env is not null && env.Type == DeviceMessageTypes.Command)
            {
                var ack = _commandHandler is not null
                    ? await Task.Run(() => _commandHandler.HandleCommand(env), ct)
                    : DeviceEnvelope.CreateAck(env.Id, env.Action, ok: false, error: "Command handler not initialized.");
                await SendEnvelopeAsync(ws, ack, ct);
            }
        }

        return "closed";
    }

    private async Task SendLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        if (_sendChannel is null) return;
        await foreach (var env in _sendChannel.Reader.ReadAllAsync(ct))
        {
            if (ws.State != WebSocketState.Open) break;
            await SendEnvelopeAsync(ws, env, ct);
        }
    }

    private async Task HeartbeatLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            var intervalSec = Math.Max(5, _configManager.GetConfig().Cloud.HeartbeatIntervalSeconds);
            await Task.Delay(TimeSpan.FromSeconds(intervalSec), ct);
            if (ws.State != WebSocketState.Open) break;

            var hbPayload = BuildHeartbeatPayload();
            var hb = new DeviceEnvelope
            {
                Version = 1,
                Id = Guid.NewGuid().ToString(),
                Type = DeviceMessageTypes.Event,
                Action = DeviceActions.Heartbeat,
                Timestamp = DateTimeOffset.UtcNow,
                Ok = true,
                Payload = JsonSerializer.SerializeToElement(hbPayload, DeviceEnvelope.SerializerOptions)
            };
            await SendEnvelopeAsync(ws, hb, ct);
        }
    }

    private static async Task SendEnvelopeAsync(ClientWebSocket ws, DeviceEnvelope envelope, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(envelope, DeviceEnvelope.SerializerOptions);
        var bytes = Encoding.UTF8.GetBytes(json);
        await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
    }

    private object BuildHelloPayload()
    {
        var (freeBytes, totalBytes) = GetDiskUsage(PiPaths.ResolveMusicDir());
        var cfg = _configManager.GetConfig();

        var alarmSounds = _alarmManager?.ListAvailableSounds()
            .Select(s => new AlarmSoundDto { Id = s.Filename, Name = s.Label, Filename = s.Filename })
            .ToList() ?? [];

        WifiStatusDto? wifi = null;
        try { wifi = _wifiProvider(); } catch { }

        var status = _stateMachine?.GetStatusSnapshot() ?? new DeviceStatusDto();
        if (wifi is not null) status.Wifi = wifi;

        var installedAlbums = _stateMachine?.LibraryScanner.BuildInstalledAlbumsInventory() ?? [];

        return new
        {
            software_version = _softwareVersion,
            installed_bundle_sha256 = OtaUpdater.ReadInstalledBundleSha256(PiPaths.ResolveJukePiHome()),
            disk_free_bytes = freeBytes,
            disk_total_bytes = totalBytes,
            config_version = cfg.Version,
            config = cfg,
            alarms_version = 1,
            alarm_sounds = alarmSounds,
            installed_albums = installedAlbums,
            status
        };
    }

    private object BuildHeartbeatPayload()
    {
        var (freeBytes, totalBytes) = GetDiskUsage(PiPaths.ResolveMusicDir());
        WifiStatusDto? wifi = null;
        try { wifi = _wifiProvider(); } catch { }
        return new
        {
            wifi,
            uptime_seconds = Math.Max(0L, (Environment.TickCount64 - _startedTicks) / 1000L),
            disk_free_bytes = freeBytes,
            disk_total_bytes = totalBytes
        };
    }

    private async Task WaitOrNewCodeAsync(double seconds, CancellationToken ct)
    {
        if (_newCodeSignal is null)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(seconds), ct); } catch { }
            return;
        }
        try
        {
            await Task.WhenAny(_newCodeSignal.Task, Task.Delay(TimeSpan.FromSeconds(seconds), ct));
        }
        catch { }
    }

    private async Task WaitForNewCodeIndefinitelyAsync(CancellationToken ct)
    {
        if (_newCodeSignal is null) return;
        var cancelTcs = new TaskCompletionSource<bool>();
        using var reg = ct.Register(() => cancelTcs.TrySetResult(true));
        await Task.WhenAny(_newCodeSignal.Task, cancelTcs.Task);
    }

    private static (long FreeBytes, long TotalBytes) GetDiskUsage(string path)
    {
        try
        {
            var target = Directory.Exists(path) ? path : (Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".");
            var root = Path.GetPathRoot(Path.GetFullPath(target)) ?? "/";
            var di = new DriveInfo(root);
            return (di.AvailableFreeSpace, di.TotalSize);
        }
        catch
        {
            return (0, 0);
        }
    }
}
