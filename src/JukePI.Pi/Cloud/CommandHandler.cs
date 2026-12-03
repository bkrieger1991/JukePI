using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using JukePI.Pi.Core;
using JukePI.Shared.Dtos;
using JukePI.Shared.Protocol;

namespace JukePI.Pi.Cloud;

/// <summary>
/// Dispatches Cloud -> Pi COMMAND envelopes onto JukePI subsystems and returns ACK envelopes.
/// </summary>
public sealed partial class CommandHandler
{
    private static readonly Dictionary<string, string> ContentTypeToExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        ["audio/webm"] = ".webm",
        ["video/webm"] = ".webm",
        ["audio/ogg"] = ".ogg",
        ["application/ogg"] = ".ogg",
        ["audio/mp4"] = ".m4a",
        ["audio/m4a"] = ".m4a",
        ["audio/x-m4a"] = ".m4a",
        ["audio/aac"] = ".m4a",
        ["audio/mpeg"] = ".mp3",
        ["audio/mp3"] = ".mp3",
        ["audio/wav"] = ".wav",
        ["audio/x-wav"] = ".wav",
        ["audio/wave"] = ".wav"
    };

    [GeneratedRegex(@"filename=""?([^"";\r\n]+)""?", RegexOptions.IgnoreCase)]
    private static partial Regex ContentDispositionFilenameRegex();

    private const string GoLibrespotBinaryPath = "/usr/local/bin/go-librespot";
    private const string PiperBinaryPath = "/opt/piper/piper";
    private const string SpotifyEnsureMigrationScript = "001_ensure_spotify_if_enabled.sh";
    private const string PiperEnsureMigrationScript = "002_ensure_piper_if_enabled.sh";

    private readonly Action<string[]> _systemExecutor;
    private readonly Func<HttpClient> _httpClientFactory;
    private readonly int _systemActionDelayMs;
    private readonly IOtaMigrationRunner _migrationRunner;
    private readonly Func<string> _appDirProvider;
    private readonly Func<string> _dataDirProvider;
    private readonly Func<string, bool> _fileExistsProvider;
    private readonly bool _runOnDemandSynchronously;
    private readonly ConcurrentDictionary<string, byte> _inFlightMigrations = new(StringComparer.Ordinal);

    public ConfigManager ConfigManager { get; }
    public LibraryScanner LibraryScanner { get; }
    public StateMachine StateMachine { get; }
    public AlarmManager AlarmManager { get; }
    public AnnouncementManager AnnouncementManager { get; }
    public CredentialsStore? CredentialsStore { get; }
    public Action? SyncWakeupCallback { get; set; }
    public Action<string, object?>? EventSender { get; set; }

    public CommandHandler(
        ConfigManager configManager,
        LibraryScanner libraryScanner,
        StateMachine stateMachine,
        AlarmManager alarmManager,
        AnnouncementManager? announcementManager = null,
        CredentialsStore? credentialsStore = null,
        Action? syncWakeupCallback = null,
        Action<string, object?>? eventSender = null,
        Action<string[]>? systemExecutor = null,
        Func<HttpClient>? httpClientFactory = null,
        int systemActionDelayMs = 750,
        IOtaMigrationRunner? migrationRunner = null,
        Func<string>? appDirProvider = null,
        Func<string>? dataDirProvider = null,
        Func<string, bool>? fileExistsProvider = null,
        bool runOnDemandSynchronously = false)
    {
        ConfigManager = configManager;
        LibraryScanner = libraryScanner;
        StateMachine = stateMachine;
        AlarmManager = alarmManager;
        AnnouncementManager = announcementManager ?? stateMachine.AnnouncementManager;
        CredentialsStore = credentialsStore;
        SyncWakeupCallback = syncWakeupCallback;
        EventSender = eventSender;
        _systemExecutor = systemExecutor ?? DefaultSystemExecutor;
        _httpClientFactory = httpClientFactory ?? (() => new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(20)
        });
        _systemActionDelayMs = Math.Max(0, systemActionDelayMs);
        _migrationRunner = migrationRunner ?? new OtaMigrationRunner();
        _appDirProvider = appDirProvider ?? PiPaths.ResolveAppDir;
        _dataDirProvider = dataDirProvider ?? PiPaths.ResolveDataDir;
        _fileExistsProvider = fileExistsProvider ?? File.Exists;
        _runOnDemandSynchronously = runOnDemandSynchronously;
    }

    public DeviceEnvelope HandleCommand(DeviceEnvelope command)
    {
        var action = (command.Action ?? string.Empty).Trim().ToUpperInvariant();
        var payload = command.Payload.ValueKind == JsonValueKind.Object ? command.Payload : default;

        try
        {
            object? result = action switch
            {
                DeviceActions.SetVolume => HandleSetVolume(payload),
                DeviceActions.SetSleepTimer => HandleSetSleepTimer(payload),
                DeviceActions.CancelSleepTimer => HandleCancelSleepTimer(),
                DeviceActions.ApplyConfig => ApplyConfigPayload(payload),
                DeviceActions.ApplyAlarms => ApplyAlarmsPayload(payload),
                DeviceActions.AlarmTest => HandleAlarmTest(payload),
                DeviceActions.AlarmSnooze => new { snoozed = StateMachine.SnoozeAlarm() },
                DeviceActions.AlarmDismiss => new { dismissed = StateMachine.DismissAlarm() },
                DeviceActions.AnnounceTts => HandleAnnounceTts(payload),
                DeviceActions.AnnounceAudio => HandleAnnounceAudioAsync(payload).GetAwaiter().GetResult(),
                DeviceActions.AnnounceDismiss => new { dismissed = StateMachine.DismissAnnouncement() },
                DeviceActions.RescanLibrary => HandleRescanLibrary(),
                DeviceActions.ResetAlbumProgress => ResetAlbumProgressPayload(payload),
                DeviceActions.ResetAlbumStats => ResetAlbumStatsPayload(payload),
                DeviceActions.SyncWakeup => HandleSyncWakeup(),
                DeviceActions.SystemReboot => ScheduleSystemCommand(["sudo", "-n", "reboot"], "reboot"),
                DeviceActions.SystemRestartPlayer => ScheduleSystemCommand(["sudo", "-n", "systemctl", "restart", "jukepi.service"], "restart_player"),
                DeviceActions.SystemShutdown => ScheduleSystemCommand(["sudo", "-n", "shutdown", "-h", "now"], "shutdown"),
                DeviceActions.SleepTrainerPreview => HandleSleepTrainerPreview(payload),
                DeviceActions.SpotifyStartLinking => HandleSpotifyStartLinking(payload),
                DeviceActions.SpotifyCancelLinking => HandleSpotifyCancelLinking(),
                DeviceActions.SpotifyDisconnect => HandleSpotifyDisconnect(),
                _ => null
            };

            if (result is null && action is not (
                DeviceActions.SetVolume or DeviceActions.SetSleepTimer or DeviceActions.CancelSleepTimer or
                DeviceActions.ApplyConfig or DeviceActions.ApplyAlarms or
                DeviceActions.AlarmTest or DeviceActions.AlarmSnooze or DeviceActions.AlarmDismiss or
                DeviceActions.AnnounceTts or DeviceActions.AnnounceAudio or DeviceActions.AnnounceDismiss or
                DeviceActions.RescanLibrary or DeviceActions.ResetAlbumProgress or DeviceActions.ResetAlbumStats or
                DeviceActions.SyncWakeup or DeviceActions.SystemReboot or DeviceActions.SystemRestartPlayer or
                DeviceActions.SystemShutdown or DeviceActions.SleepTrainerPreview or
                DeviceActions.SpotifyStartLinking or DeviceActions.SpotifyCancelLinking or DeviceActions.SpotifyDisconnect))
            {
                return DeviceEnvelope.CreateAck(command.Id, action, ok: false, error: $"Unsupported command action: {action}");
            }

            if (action is DeviceActions.AlarmSnooze or DeviceActions.AlarmDismiss or DeviceActions.AnnounceDismiss)
                EmitStatusSnapshot();

            return DeviceEnvelope.CreateAck(command.Id, action, ok: true, payload: result);
        }
        catch (Exception ex)
        {
            return DeviceEnvelope.CreateAck(command.Id, action, ok: false, error: ex.Message);
        }
    }

    private void EmitStatusSnapshot()
    {
        try { EventSender?.Invoke(DeviceActions.StatusSnapshot, StateMachine.GetStatusSnapshot()); } catch { }
    }

    private object HandleSetVolume(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("virtual_volume", out var volEl) || volEl.ValueKind != JsonValueKind.Number)
            throw new ArgumentException("Missing required field: virtual_volume");

        var virtualVolume = Math.Clamp(volEl.GetDouble(), 0.0, 100.0);
        var realVolume = StateMachine.SetVirtualVolume(virtualVolume, persist: true);
        EmitStatusSnapshot();
        return new { virtual_volume = (int)Math.Round(virtualVolume), real_volume = realVolume };
    }

    private object HandleSetSleepTimer(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty("minutes", out var minEl) ||
            minEl.ValueKind != JsonValueKind.Number ||
            !minEl.TryGetInt32(out var minutes) ||
            minutes < SleepTimerService.MinMinutes ||
            minutes > SleepTimerService.MaxMinutes)
        {
            throw new ArgumentException($"Missing or invalid field: minutes ({SleepTimerService.MinMinutes}-{SleepTimerService.MaxMinutes})");
        }

        var extend = GetBool(payload, "extend", fallback: false);
        var remaining = StateMachine.SetSleepTimer(minutes, extend);
        EmitStatusSnapshot();
        return new { minutes, extend, sleep_timer_remaining_seconds = remaining };
    }

    private object HandleCancelSleepTimer()
    {
        var cancelled = StateMachine.CancelSleepTimer();
        EmitStatusSnapshot();
        return new { cancelled, sleep_timer_remaining_seconds = 0 };
    }

    private object HandleSleepTrainerPreview(JsonElement payload)
    {
        var rawPhase = GetStr(payload, "phase") ?? "night";
        if (!StateMachine.SleepTrainerScheduler.TryParsePhase(rawPhase, out var phase))
        {
            throw new ArgumentException($"Invalid sleep_trainer phase: {rawPhase}");
        }

        var durationSeconds = 15;
        if (payload.ValueKind == JsonValueKind.Object &&
            payload.TryGetProperty("duration_seconds", out var durEl) &&
            durEl.ValueKind == JsonValueKind.Number &&
            durEl.TryGetInt32(out var parsedDuration))
        {
            durationSeconds = Math.Clamp(parsedDuration, 5, 120);
        }

        var activePhase = StateMachine.TriggerSleepTrainerPreview(phase, durationSeconds);
        EmitStatusSnapshot();
        return new
        {
            phase = StateMachine.SleepTrainerScheduler.ToProtocolString(activePhase),
            preview_active = activePhase != SleepPhase.Off,
            duration_seconds = activePhase == SleepPhase.Off ? 0 : durationSeconds
        };
    }

    private object HandleSpotifyStartLinking(JsonElement payload)
    {
        int? timeoutSeconds = null;
        if (payload.ValueKind == JsonValueKind.Object &&
            payload.TryGetProperty("timeout_seconds", out var el) &&
            el.ValueKind == JsonValueKind.Number &&
            el.TryGetInt32(out var parsed))
        {
            timeoutSeconds = parsed;
        }

        var cfg = ConfigManager.GetConfig();
        if (cfg.Spotify.Enabled && !_fileExistsProvider(GoLibrespotBinaryPath))
        {
            TriggerOnDemandComponentsIfNeeded(cfg);
        }

        if (!StateMachine.StartSpotifyLinking(timeoutSeconds))
        {
            var status = StateMachine.GetSpotifyStatus();
            if (_inFlightMigrations.ContainsKey(SpotifyEnsureMigrationScript))
                throw new InvalidOperationException("go-librespot wird gerade im Hintergrund installiert – bitte in ca. 15 Sekunden erneut versuchen.");

            throw new InvalidOperationException(status.ErrorMessage ?? "Spotify-Verknüpfung konnte nicht gestartet werden.");
        }

        EmitStatusSnapshot();
        var updated = StateMachine.GetSpotifyStatus();
        return new
        {
            link_state = updated.LinkState,
            linking_remaining_seconds = updated.LinkingRemainingSeconds,
            enabled = updated.Enabled,
            binary_installed = updated.BinaryInstalled
        };
    }

    private object HandleSpotifyCancelLinking()
    {
        StateMachine.CancelSpotifyLinking();
        EmitStatusSnapshot();
        var updated = StateMachine.GetSpotifyStatus();
        return new
        {
            link_state = updated.LinkState,
            linking_remaining_seconds = updated.LinkingRemainingSeconds
        };
    }

    private object HandleSpotifyDisconnect()
    {
        StateMachine.DisconnectSpotify();
        EmitStatusSnapshot();
        var updated = StateMachine.GetSpotifyStatus();
        return new
        {
            link_state = updated.LinkState,
            account_display_name = updated.AccountDisplayName
        };
    }

    public object ApplyConfigPayload(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Config payload must be a JSON object.");

        var rawConfig = payload.TryGetProperty("config", out var nested) && nested.ValueKind == JsonValueKind.Object
            ? nested
            : payload;

        var merged = JsonNode.Parse(rawConfig.GetRawText()) as JsonObject
            ?? throw new ArgumentException("Config payload must be a JSON object.");

        if (payload.TryGetProperty("version", out var verEl) && merged["version"] is null)
            merged["version"] = JsonNode.Parse(verEl.GetRawText());

        if (merged["cloud"] is JsonObject cloudObj)
        {
            var serverUrl = cloudObj["server_url"]?.ToString()?.Trim();
            if (string.IsNullOrEmpty(serverUrl))
                cloudObj.Remove("server_url");
        }

        double? explicitVolume = null;
        if (merged["volume"] is JsonObject volObj && volObj["current_virtual_volume"] is JsonValue jv && jv.TryGetValue<double>(out var dv))
            explicitVolume = dv;

        var updated = ConfigManager.Update(merged);
        StateMachine.ApplyConfigChanges(explicitVolume);
        TriggerOnDemandComponentsIfNeeded(updated);
        EmitStatusSnapshot();
        return new { version = updated.Version, device_name = updated.DeviceName };
    }

    private void TriggerOnDemandComponentsIfNeeded(DeviceConfigDto cfg)
    {
        var appDir = _appDirProvider();

        if (cfg.Spotify.Enabled && !_fileExistsProvider(GoLibrespotBinaryPath))
        {
            ScheduleOnDemandMigration(SpotifyEnsureMigrationScript, onApplied: () =>
            {
                StateMachine.ApplyConfigChanges(null);
                EmitStatusSnapshot();
            });
        }

        if (cfg.Announcement.Enabled &&
            string.Equals(cfg.Announcement.TtsEngine, "piper", StringComparison.OrdinalIgnoreCase) &&
            (!_fileExistsProvider(PiperBinaryPath) || !HasPiperModel(cfg.Announcement.PiperModel, appDir)))
        {
            ScheduleOnDemandMigration(PiperEnsureMigrationScript, onApplied: EmitStatusSnapshot);
        }
    }

    private bool HasPiperModel(string? configuredModelPath, string appDir)
    {
        if (!string.IsNullOrWhiteSpace(configuredModelPath) && _fileExistsProvider(configuredModelPath))
            return true;

        var piperDir = Path.Combine(appDir, "assets", "piper");
        if (!Directory.Exists(piperDir))
            return false;

        try
        {
            return Directory.EnumerateFiles(piperDir, "*.onnx", SearchOption.TopDirectoryOnly)
                .Any(path => _fileExistsProvider(path) && new FileInfo(path).Length > 0);
        }
        catch
        {
            return false;
        }
    }

    private void ScheduleOnDemandMigration(string scriptName, Action? onApplied = null)
    {
        if (!_inFlightMigrations.TryAdd(scriptName, 0))
            return;

        void Execute()
        {
            try
            {
                var appDir = _appDirProvider();
                var dataDir = _dataDirProvider();
                var result = _migrationRunner.RunSingleMigration(
                    appDir,
                    dataDir,
                    scriptName,
                    PiVersion.Current,
                    force: true);

                if (result.Status == "applied")
                    onApplied?.Invoke();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[OTA-Migrations] On-demand '{scriptName}' error: {ex.Message}");
            }
            finally
            {
                _inFlightMigrations.TryRemove(scriptName, out _);
            }
        }

        if (_runOnDemandSynchronously)
            Execute();
        else
            _ = Task.Run(Execute);
    }

    public object ApplyAlarmsPayload(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("alarms", out var alarmsEl) || alarmsEl.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("Missing required list field: alarms");

        var replaced = AlarmManager.ReplaceAlarms(alarmsEl);
        EmitStatusSnapshot();
        return new { count = replaced.Count };
    }

    private object HandleAlarmTest(JsonElement payload)
    {
        var alarmId = GetStr(payload, "alarm_id") ?? string.Empty;
        if (string.IsNullOrEmpty(alarmId))
            throw new ArgumentException("Missing required field: alarm_id");

        var alarmStatus = StateMachine.TriggerAlarmTest(alarmId);
        EmitStatusSnapshot();
        return new { alarm = alarmStatus };
    }

    private object HandleAnnounceTts(JsonElement payload)
    {
        var cfg = ConfigManager.GetConfig();
        if (!cfg.Announcement.Enabled)
            throw new UnauthorizedAccessException("Durchsagen sind in den Einstellungen deaktiviert.");

        var text = GetStr(payload, "text") ?? string.Empty;
        var icon = GetStr(payload, "icon") ?? AnnouncementManager.DefaultTtsIcon;
        var presetId = GetStr(payload, "preset_id");
        var resumePlayback = GetBool(payload, "resume_playback", true);

        var prepared = AnnouncementManager.PrepareTtsAnnouncement(
            text: text,
            icon: icon,
            chimeEnabled: cfg.Announcement.ChimeEnabled,
            presetId: presetId,
            ttsEngine: cfg.Announcement.TtsEngine,
            piperModel: cfg.Announcement.PiperModel,
            piperLengthScale: cfg.Announcement.PiperLengthScale);

        try
        {
            var status = StateMachine.TriggerAnnouncement(
                prepared.Text,
                prepared.Icon,
                prepared.AudioFiles,
                resumePlayback,
                prepared.CleanupPaths);
            EmitStatusSnapshot();
            return new { announcement = status, tts_backend = prepared.TtsBackend, source = prepared.Source };
        }
        catch
        {
            AnnouncementManager.CleanupFiles(prepared.CleanupPaths);
            throw;
        }
    }

    private async Task<object> HandleAnnounceAudioAsync(JsonElement payload)
    {
        var cfg = ConfigManager.GetConfig();
        if (!cfg.Announcement.Enabled)
            throw new UnauthorizedAccessException("Durchsagen sind in den Einstellungen deaktiviert.");

        var blobId = GetStr(payload, "blob_id") ?? string.Empty;
        var downloadUrl = GetStr(payload, "download_url") ?? string.Empty;
        if (string.IsNullOrEmpty(downloadUrl) && !string.IsNullOrEmpty(blobId))
            downloadUrl = $"/api/device/ephemeral/{blobId}";
        if (string.IsNullOrEmpty(downloadUrl))
            throw new ArgumentException("Fehlende Download-URL für die Sprachnachricht.");

        var creds = CredentialsStore?.Load();
        var serverUrl = !string.IsNullOrEmpty(creds?.ServerUrl) ? creds.ServerUrl : (cfg.Cloud.ServerUrl ?? string.Empty);
        var fullUrl = ResolveSameOriginUrl(downloadUrl, serverUrl);

        using var client = _httpClientFactory();
        using var req = new HttpRequestMessage(HttpMethod.Get, fullUrl);
        if (!string.IsNullOrEmpty(creds?.DeviceToken))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", creds.DeviceToken);

        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        resp.EnsureSuccessStatusCode();

        await using var stream = await resp.Content.ReadAsStreamAsync();
        using var ms = new MemoryStream();
        var buf = new byte[65536];
        int read;
        while ((read = await stream.ReadAsync(buf)) > 0)
        {
            if (ms.Length + read > AnnouncementManager.MaxAudioUploadBytes)
                throw new ArgumentException("Audiodatei ist zu groß (maximal 10 MB erlaubt).");
            ms.Write(buf, 0, read);
        }

        var contentDisposition = resp.Content.Headers.ContentDisposition?.ToString();
        var contentType = resp.Content.Headers.ContentType?.MediaType;
        var filename = InferAudioFilename(GetStr(payload, "filename"), contentDisposition, contentType, blobId);
        var text = GetStr(payload, "text");
        var icon = GetStr(payload, "icon") ?? AnnouncementManager.DefaultVoiceIcon;
        var resumePlayback = GetBool(payload, "resume_playback", true);

        var prepared = AnnouncementManager.PrepareAudioAnnouncement(
            filename,
            ms.ToArray(),
            text,
            icon,
            cfg.Announcement.ChimeEnabled);

        try
        {
            var status = StateMachine.TriggerAnnouncement(
                prepared.Text,
                prepared.Icon,
                prepared.AudioFiles,
                resumePlayback,
                prepared.CleanupPaths);
            EmitStatusSnapshot();
            return new { announcement = status, blob_id = blobId };
        }
        catch
        {
            AnnouncementManager.CleanupFiles(prepared.CleanupPaths);
            throw;
        }
    }

    private object HandleRescanLibrary()
    {
        var albums = LibraryScanner.Scan();
        StateMachine.OnLibraryRescanned();
        EmitStatusSnapshot();
        var installed = LibraryScanner.BuildInstalledAlbumsInventory();
        try { EventSender?.Invoke(DeviceActions.LocalLibraryInventory, new { installed_albums = installed }); } catch { }
        return new { assigned_album_count = albums.Count, installed_album_count = installed.Count };
    }

    public object ResetAlbumProgressPayload(JsonElement payload)
    {
        var albumId = GetStr(payload, "album_id") ?? string.Empty;
        if (string.IsNullOrEmpty(albumId))
            throw new ArgumentException("Missing required field: album_id");

        var album = LibraryScanner.FindAlbum(albumId);
        if (album is null)
            return new { album_id = albumId, found = false };

        LibraryScanner.ResetAudiobookProgress(album);
        StateMachine.ResetAlbumProgress(album.Path);
        EmitStatusSnapshot();
        return new { album_id = albumId, found = true };
    }

    public object ResetAlbumStatsPayload(JsonElement payload)
    {
        var albumId = GetStr(payload, "album_id") ?? string.Empty;
        if (string.IsNullOrEmpty(albumId))
            throw new ArgumentException("Missing required field: album_id");

        var album = LibraryScanner.FindAlbum(albumId);
        if (album is null)
            return new { album_id = albumId, found = false };

        StateMachine.StatisticsManager.ResetAlbumStatistics(album);
        var fresh = StateMachine.StatisticsManager.GetAlbumStatistics(album);
        EventSender?.Invoke(DeviceActions.StatisticsDelta, new
        {
            albums = new[]
            {
                new
                {
                    album_id = string.IsNullOrEmpty(album.AlbumId) ? albumId : album.AlbumId,
                    tag_id = album.TagId,
                    titel = album.Titel,
                    interpret = album.Interpret,
                    album_stats = fresh.AlbumStats,
                    tracks = fresh.Tracks
                }
            }
        });
        return new { album_id = albumId, found = true };
    }

    private object HandleSyncWakeup()
    {
        SyncWakeupCallback?.Invoke();
        return new { scheduled = SyncWakeupCallback is not null };
    }

    private object ScheduleSystemCommand(string[] args, string actionName)
    {
        if (_systemActionDelayMs <= 0)
        {
            _systemExecutor(args);
        }
        else
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(_systemActionDelayMs);
                _systemExecutor(args);
            });
        }
        return new { scheduled = actionName };
    }

    private static void DefaultSystemExecutor(string[] args)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || args.Length == 0)
            return;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = args[0],
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            for (var i = 1; i < args.Length; i++)
                psi.ArgumentList.Add(args[i]);
            Process.Start(psi);
        }
        catch { }
    }

    public static string ResolveSameOriginUrl(string downloadUrl, string serverUrl)
    {
        var raw = (downloadUrl ?? string.Empty).Trim();
        var baseUrl = (serverUrl ?? string.Empty).Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(raw))
            throw new ArgumentException("Missing required field: download_url");

        if (raw.StartsWith('/'))
        {
            if (string.IsNullOrEmpty(baseUrl))
                throw new InvalidOperationException("Cloud server URL is not configured.");
            return $"{baseUrl}{raw}";
        }

        if (!Uri.TryCreate(raw, UriKind.Absolute, out var parsed) ||
            (parsed.Scheme is not "http" and not "https"))
        {
            throw new ArgumentException("Invalid download_url scheme.");
        }

        if (!string.IsNullOrEmpty(baseUrl) && Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseParsed))
        {
            if (!string.Equals(parsed.Authority, baseParsed.Authority, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Refusing to send device credentials to a different host.");
        }

        return raw;
    }

    private static string InferAudioFilename(string? payloadFilename, string? contentDisposition, string? contentType, string blobId)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(payloadFilename))
            candidates.Add(Path.GetFileName(payloadFilename.Trim()));
        if (!string.IsNullOrWhiteSpace(contentDisposition))
        {
            var m = ContentDispositionFilenameRegex().Match(contentDisposition);
            if (m.Success) candidates.Add(Path.GetFileName(m.Groups[1].Value.Trim()));
        }

        foreach (var c in candidates)
        {
            if (AnnouncementManager.AllowedAudioExtensions.Contains(Path.GetExtension(c)))
                return c;
        }

        var mime = (contentType ?? string.Empty).Split(';')[0].Trim();
        if (ContentTypeToExtension.TryGetValue(mime, out var ext))
        {
            var safeId = new string(blobId.Where(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_').ToArray());
            if (string.IsNullOrEmpty(safeId)) safeId = "voice";
            return $"announce_{safeId}{ext}";
        }

        return candidates.Count > 0 ? candidates[0] : "voice.webm";
    }

    private static string? GetStr(JsonElement el, string key)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString()?.Trim()
            : null;

    private static bool GetBool(JsonElement el, string key, bool fallback)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(key, out var p)) return fallback;
        if (p.ValueKind == JsonValueKind.True) return true;
        if (p.ValueKind == JsonValueKind.False) return false;
        return fallback;
    }
}
