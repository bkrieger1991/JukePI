using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using JukePI.Shared.Protocol;

namespace JukePI.WebApp.Realtime;

public sealed class ActiveDeviceConnection
{
    public Guid ConnectionId { get; } = Guid.NewGuid();
    public Guid DeviceId { get; }
    public Guid HouseholdId { get; }
    public WebSocket Socket { get; }
    public DateTimeOffset ConnectedAt { get; } = DateTimeOffset.UtcNow;

    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public ActiveDeviceConnection(Guid deviceId, Guid householdId, WebSocket socket)
    {
        DeviceId = deviceId;
        HouseholdId = householdId;
        Socket = socket;
    }

    public async Task<bool> SendEnvelopeAsync(DeviceEnvelope envelope, CancellationToken cancellationToken = default)
    {
        if (Socket.State != WebSocketState.Open)
        {
            return false;
        }

        var json = JsonSerializer.Serialize(envelope, DeviceEnvelope.SerializerOptions);
        var bytes = Encoding.UTF8.GetBytes(json);

        await _sendLock.WaitAsync(cancellationToken);
        try
        {
            if (Socket.State != WebSocketState.Open)
            {
                return false;
            }

            await Socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken);
            return true;
        }
        catch (WebSocketException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task CloseAsync(int closeCode, string reason, CancellationToken cancellationToken = default)
    {
        await _sendLock.WaitAsync(cancellationToken);
        try
        {
            if (Socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
                await Socket.CloseOutputAsync((WebSocketCloseStatus)closeCode, reason, timeoutCts.Token);
            }
        }
        catch
        {
            Socket.Abort();
        }
        finally
        {
            _sendLock.Release();
        }
    }
}

public interface IDeviceConnectionManager
{
    ActiveDeviceConnection Register(Guid deviceId, Guid householdId, WebSocket socket);
    bool Unregister(Guid deviceId, Guid connectionId);
    bool IsConnected(Guid deviceId);
    Task<bool> SendEnvelopeAsync(Guid deviceId, DeviceEnvelope envelope, CancellationToken cancellationToken = default);
    Task DisconnectAsync(Guid deviceId, int closeCode, string reason, CancellationToken cancellationToken = default);
    Task<DeviceEnvelope?> SendCommandAndWaitAckAsync(
        Guid deviceId,
        DeviceEnvelope command,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);
    bool TryCompleteAck(DeviceEnvelope ackEnvelope);
}

public sealed class DeviceConnectionManager : IDeviceConnectionManager
{
    private readonly ConcurrentDictionary<Guid, ActiveDeviceConnection> _connections = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<DeviceEnvelope>> _pendingAcks = new();
    private readonly ILogger<DeviceConnectionManager> _logger;

    public DeviceConnectionManager(ILogger<DeviceConnectionManager> logger)
    {
        _logger = logger;
    }

    public ActiveDeviceConnection Register(Guid deviceId, Guid householdId, WebSocket socket)
    {
        var connection = new ActiveDeviceConnection(deviceId, householdId, socket);
        if (_connections.TryGetValue(deviceId, out var existing))
        {
            _connections[deviceId] = connection;
            _ = Task.Run(() => existing.CloseAsync((int)WebSocketCloseStatus.NormalClosure, "Replaced by new connection"));
        }
        else
        {
            _connections[deviceId] = connection;
        }

        _logger.LogInformation("Device {DeviceId} connected (connection {ConnectionId})", deviceId, connection.ConnectionId);
        return connection;
    }

    public bool Unregister(Guid deviceId, Guid connectionId)
    {
        if (_connections.TryGetValue(deviceId, out var existing) && existing.ConnectionId == connectionId)
        {
            var removed = _connections.TryRemove(new KeyValuePair<Guid, ActiveDeviceConnection>(deviceId, existing));
            if (removed)
            {
                _logger.LogInformation("Device {DeviceId} disconnected (connection {ConnectionId})", deviceId, connectionId);
            }

            return removed;
        }

        return false;
    }

    public bool IsConnected(Guid deviceId)
    {
        return _connections.TryGetValue(deviceId, out var conn) && conn.Socket.State == WebSocketState.Open;
    }

    public async Task<bool> SendEnvelopeAsync(
        Guid deviceId,
        DeviceEnvelope envelope,
        CancellationToken cancellationToken = default)
    {
        if (!_connections.TryGetValue(deviceId, out var conn))
        {
            return false;
        }

        return await conn.SendEnvelopeAsync(envelope, cancellationToken);
    }

    public async Task DisconnectAsync(
        Guid deviceId,
        int closeCode,
        string reason,
        CancellationToken cancellationToken = default)
    {
        if (_connections.TryRemove(deviceId, out var conn))
        {
            _logger.LogInformation(
                "Disconnecting device {DeviceId} with close code {CloseCode}: {Reason}",
                deviceId,
                closeCode,
                reason);
            await conn.CloseAsync(closeCode, reason, cancellationToken);
        }
    }

    public async Task<DeviceEnvelope?> SendCommandAndWaitAckAsync(
        Guid deviceId,
        DeviceEnvelope command,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var tcs = new TaskCompletionSource<DeviceEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingAcks[command.Id] = tcs;

        try
        {
            var sent = await SendEnvelopeAsync(deviceId, command, cancellationToken);
            if (!sent)
            {
                return null;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);
            using var reg = timeoutCts.Token.Register(() => tcs.TrySetCanceled(timeoutCts.Token));

            return await tcs.Task;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            _pendingAcks.TryRemove(command.Id, out _);
        }
    }

    public bool TryCompleteAck(DeviceEnvelope ackEnvelope)
    {
        if (string.IsNullOrWhiteSpace(ackEnvelope.ReplyTo))
        {
            return false;
        }

        if (_pendingAcks.TryRemove(ackEnvelope.ReplyTo, out var tcs))
        {
            return tcs.TrySetResult(ackEnvelope);
        }

        return false;
    }
}
