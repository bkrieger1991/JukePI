using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using JoniBox.Cloud.Web.Auth;
using JoniBox.Cloud.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace JoniBox.Cloud.Web.Realtime;

public sealed class DeviceWebSocketHandler
{
    private const int MaxMessageBytes = 512 * 1024; // 512 KiB per JSON frame

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IDeviceConnectionManager _connectionManager;
    private readonly IDeviceEventBus _eventBus;
    private readonly ILogger<DeviceWebSocketHandler> _logger;

    public DeviceWebSocketHandler(
        IServiceScopeFactory scopeFactory,
        IDeviceConnectionManager connectionManager,
        IDeviceEventBus eventBus,
        ILogger<DeviceWebSocketHandler> logger)
    {
        _scopeFactory = scopeFactory;
        _connectionManager = connectionManager;
        _eventBus = eventBus;
        _logger = logger;
    }

    public async Task HandleAsync(HttpContext httpContext)
    {
        if (!httpContext.WebSockets.IsWebSocketRequest)
        {
            httpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var deviceIdRaw = httpContext.User.FindFirst(DeviceAuthClaims.DeviceId)?.Value;
        var householdIdRaw = httpContext.User.FindFirst(DeviceAuthClaims.HouseholdId)?.Value;
        if (!Guid.TryParse(deviceIdRaw, out var deviceId) || !Guid.TryParse(householdIdRaw, out var householdId))
        {
            httpContext.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        using var socket = await httpContext.WebSockets.AcceptWebSocketAsync();
        var connection = _connectionManager.Register(deviceId, householdId, socket);
        await SetOnlineStatusAsync(deviceId, isOnline: true);
        _eventBus.Publish(new DevicePresenceChangedEvent(householdId, deviceId, IsOnline: true, DateTimeOffset.UtcNow));

        try
        {
            await ReceiveLoopAsync(connection, httpContext.RequestAborted);
        }
        catch (OperationCanceledException)
        {
            // Server shutdown or request abort.
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
        {
            _logger.LogDebug(ex, "WebSocket closed unexpectedly for device {DeviceId}", deviceId);
        }
        finally
        {
            var wasActive = _connectionManager.Unregister(deviceId, connection.ConnectionId);
            if (wasActive)
            {
                await SetOnlineStatusAsync(deviceId, isOnline: false);
                _eventBus.Publish(new DevicePresenceChangedEvent(householdId, deviceId, IsOnline: false, DateTimeOffset.UtcNow));
            }
        }
    }

    private async Task ReceiveLoopAsync(ActiveDeviceConnection connection, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];

        while (connection.Socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await connection.Socket.ReceiveAsync(buffer, cancellationToken);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    if (connection.Socket.State == WebSocketState.CloseReceived)
                    {
                        await connection.Socket.CloseOutputAsync(
                            WebSocketCloseStatus.NormalClosure,
                            "Closing",
                            CancellationToken.None);
                    }
                    return;
                }

                ms.Write(buffer, 0, result.Count);
                if (ms.Length > MaxMessageBytes)
                {
                    _logger.LogWarning("Device {DeviceId} exceeded max WebSocket message size", connection.DeviceId);
                    await connection.CloseAsync((int)WebSocketCloseStatus.MessageTooBig, "Message too large", CancellationToken.None);
                    return;
                }
            }
            while (!result.EndOfMessage);

            if (result.MessageType != WebSocketMessageType.Text)
            {
                continue;
            }

            var rawJson = Encoding.UTF8.GetString(ms.ToArray());
            await ProcessMessageAsync(connection, rawJson, cancellationToken);
        }
    }

    private async Task ProcessMessageAsync(
        ActiveDeviceConnection connection,
        string rawJson,
        CancellationToken cancellationToken)
    {
        DeviceEnvelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<DeviceEnvelope>(rawJson, DeviceEnvelope.SerializerOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Malformed JSON envelope from device {DeviceId}", connection.DeviceId);
            return;
        }

        if (envelope is null)
        {
            return;
        }

        if (string.Equals(envelope.Type, DeviceMessageTypes.Ack, StringComparison.OrdinalIgnoreCase))
        {
            _connectionManager.TryCompleteAck(envelope);
            return;
        }

        if (!string.Equals(envelope.Type, DeviceMessageTypes.Event, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        switch (envelope.Action)
        {
            case DeviceActions.DeviceHello:
                await HandleDeviceHelloAsync(connection, envelope.Payload, cancellationToken);
                await connection.SendEnvelopeAsync(
                    DeviceEnvelope.CreateAck(envelope.Id, DeviceActions.DeviceHello),
                    cancellationToken);
                break;

            case DeviceActions.Heartbeat:
                await HandleHeartbeatAsync(connection, envelope.Payload, cancellationToken);
                break;

            case DeviceActions.StatusSnapshot:
                await HandleStatusSnapshotAsync(connection, envelope.Payload, cancellationToken);
                break;

            case DeviceActions.UnknownTagScanned:
                HandleUnknownTagScanned(connection, envelope.Payload);
                break;

            default:
                await TouchLastSeenAsync(connection.DeviceId, cancellationToken);
                _logger.LogDebug(
                    "Received event {Action} from device {DeviceId}",
                    envelope.Action,
                    connection.DeviceId);
                break;
        }
    }

    private async Task HandleDeviceHelloAsync(
        ActiveDeviceConnection connection,
        JsonElement payload,
        CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var device = await db.Devices.FirstOrDefaultAsync(d => d.Id == connection.DeviceId, cancellationToken);
        if (device is null)
        {
            await connection.CloseAsync(DeviceWebSocketCloseCodes.DeviceRevoked, "Device revoked", cancellationToken);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        device.IsOnline = true;
        device.LastSeenAt = now;

        if (TryGetString(payload, "software_version", out var swVersion))
        {
            device.SoftwareVersion = swVersion[..Math.Min(swVersion.Length, 64)];
        }

        if (TryGetInt64(payload, "disk_free_bytes", out var freeBytes))
        {
            device.DiskFreeBytes = freeBytes;
        }

        if (TryGetInt64(payload, "disk_total_bytes", out var totalBytes))
        {
            device.DiskTotalBytes = totalBytes;
        }

        if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("alarm_sounds", out var alarmSounds) &&
            alarmSounds.ValueKind == JsonValueKind.Array)
        {
            device.AlarmSoundsJson = alarmSounds.GetRawText();
        }

        string? statusJson = null;
        if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("status", out var statusEl) &&
            statusEl.ValueKind == JsonValueKind.Object)
        {
            statusJson = statusEl.GetRawText();
            device.ReportedStatusJson = statusJson;
        }

        await db.SaveChangesAsync(cancellationToken);

        _eventBus.Publish(new DevicePresenceChangedEvent(connection.HouseholdId, connection.DeviceId, true, now));
        if (statusJson is not null)
        {
            _eventBus.Publish(new DeviceStatusUpdatedEvent(connection.HouseholdId, connection.DeviceId, statusJson, now));
        }
    }

    private async Task HandleHeartbeatAsync(
        ActiveDeviceConnection connection,
        JsonElement payload,
        CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var device = await db.Devices.FirstOrDefaultAsync(d => d.Id == connection.DeviceId, cancellationToken);
        if (device is null)
        {
            await connection.CloseAsync(DeviceWebSocketCloseCodes.DeviceRevoked, "Device revoked", cancellationToken);
            return;
        }

        device.IsOnline = true;
        device.LastSeenAt = DateTimeOffset.UtcNow;
        if (TryGetInt64(payload, "disk_free_bytes", out var freeBytes))
        {
            device.DiskFreeBytes = freeBytes;
        }

        if (TryGetInt64(payload, "disk_total_bytes", out var totalBytes))
        {
            device.DiskTotalBytes = totalBytes;
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task HandleStatusSnapshotAsync(
        ActiveDeviceConnection connection,
        JsonElement payload,
        CancellationToken cancellationToken)
    {
        var statusJson = payload.ValueKind == JsonValueKind.Object ? payload.GetRawText() : "{}";
        var now = DateTimeOffset.UtcNow;

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var device = await db.Devices.FirstOrDefaultAsync(d => d.Id == connection.DeviceId, cancellationToken);
        if (device is null)
        {
            await connection.CloseAsync(DeviceWebSocketCloseCodes.DeviceRevoked, "Device revoked", cancellationToken);
            return;
        }

        device.IsOnline = true;
        device.LastSeenAt = now;
        device.ReportedStatusJson = statusJson;
        await db.SaveChangesAsync(cancellationToken);

        _eventBus.Publish(new DeviceStatusUpdatedEvent(connection.HouseholdId, connection.DeviceId, statusJson, now));
    }

    private void HandleUnknownTagScanned(ActiveDeviceConnection connection, JsonElement payload)
    {
        if (TryGetString(payload, "tag_id", out var tagId))
        {
            _eventBus.Publish(new UnknownTagScannedEvent(
                connection.HouseholdId,
                connection.DeviceId,
                tagId,
                DateTimeOffset.UtcNow));
        }
    }

    private async Task TouchLastSeenAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var device = await db.Devices.FirstOrDefaultAsync(d => d.Id == deviceId, cancellationToken);
        if (device is not null)
        {
            device.LastSeenAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task SetOnlineStatusAsync(Guid deviceId, bool isOnline)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var device = await db.Devices.FirstOrDefaultAsync(d => d.Id == deviceId);
            if (device is not null)
            {
                device.IsOnline = isOnline;
                device.LastSeenAt = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to update online status ({IsOnline}) for device {DeviceId}", isOnline, deviceId);
        }
    }

    private static bool TryGetString(JsonElement obj, string prop, out string value)
    {
        if (obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(prop, out var el) &&
            el.ValueKind == JsonValueKind.String)
        {
            var str = el.GetString();
            if (!string.IsNullOrWhiteSpace(str))
            {
                value = str.Trim();
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    private static bool TryGetInt64(JsonElement obj, string prop, out long value)
    {
        if (obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(prop, out var el) &&
            el.ValueKind == JsonValueKind.Number &&
            el.TryGetInt64(out value))
        {
            return true;
        }

        value = 0;
        return false;
    }
}
