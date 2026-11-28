using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using JukePI.WebApp.Auth;
using JukePI.WebApp.Data;
using JukePI.WebApp.Services;
using Microsoft.EntityFrameworkCore;
using JukePI.Shared.Dtos;
using JukePI.Shared.Protocol;

namespace JukePI.WebApp.Realtime;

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
                await WakePendingSyncJobsAsync(connection.DeviceId, cancellationToken);
                break;

            case DeviceActions.Heartbeat:
                await HandleHeartbeatAsync(connection, envelope.Payload, cancellationToken);
                break;

            case DeviceActions.StatusSnapshot:
                await HandleStatusSnapshotAsync(connection, envelope.Payload, cancellationToken);
                break;

            case DeviceActions.UnknownTagScanned:
                await HandleUnknownTagScannedAsync(connection, envelope.Payload, cancellationToken);
                break;

            case DeviceActions.ProgressUpdated:
                await HandleProgressUpdatedAsync(connection, envelope.Payload, cancellationToken);
                break;

            case DeviceActions.StatisticsDelta:
                await HandleStatisticsDeltaAsync(connection, envelope.Payload, cancellationToken);
                break;

            case DeviceActions.SyncProgress:
                await HandleSyncProgressAsync(connection, envelope.Payload, cancellationToken);
                break;

            case DeviceActions.SyncJobResult:
                await HandleSyncJobResultAsync(connection, envelope.Payload, cancellationToken);
                break;

            case DeviceActions.LocalLibraryInventory:
                await HandleLocalLibraryInventoryAsync(connection, envelope.Payload, cancellationToken);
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

        if (TryGetString(payload, "installed_bundle_sha256", out var bundleSha))
        {
            var cleanSha = bundleSha.Trim().ToLowerInvariant();
            if (cleanSha.Length == 64 && cleanSha.All(Uri.IsHexDigit))
            {
                device.InstalledBundleSha256 = cleanSha;
            }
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

        var hasInstalledAlbums = false;
        if (payload.ValueKind == JsonValueKind.Object &&
            payload.TryGetProperty("installed_albums", out var installedAlbums) &&
            installedAlbums.ValueKind == JsonValueKind.Array)
        {
            device.ReportedLibraryJson = installedAlbums.GetRawText();
            hasInstalledAlbums = true;
        }

        if (device.DesiredConfigVersion == 0 &&
            (string.IsNullOrWhiteSpace(device.DesiredConfigJson) || device.DesiredConfigJson.Trim() == "{}") &&
            payload.ValueKind == JsonValueKind.Object &&
            payload.TryGetProperty("config", out var reportedConfig) &&
            reportedConfig.ValueKind == JsonValueKind.Object)
        {
            var seeded = DeviceConfigDto.ParseOrDefault(reportedConfig.GetRawText(), device.Name);
            seeded.DeviceName = device.Name;
            device.DesiredConfigJson = seeded.ToJson();
            device.DesiredConfigVersion = Math.Max(1, seeded.Version);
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
        if (hasInstalledAlbums)
        {
            _eventBus.Publish(new DeviceLibraryInventoryUpdatedEvent(connection.HouseholdId, connection.DeviceId, now));
        }
    }

    private async Task HandleLocalLibraryInventoryAsync(
        ActiveDeviceConnection connection,
        JsonElement payload,
        CancellationToken cancellationToken)
    {
        if (payload.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty("installed_albums", out var installedAlbums) ||
            installedAlbums.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var device = await db.Devices.FirstOrDefaultAsync(d => d.Id == connection.DeviceId, cancellationToken);
        if (device is null)
        {
            await connection.CloseAsync(DeviceWebSocketCloseCodes.DeviceRevoked, "Device revoked", cancellationToken);
            return;
        }

        device.ReportedLibraryJson = installedAlbums.GetRawText();
        device.LastSeenAt = now;
        await db.SaveChangesAsync(cancellationToken);

        _eventBus.Publish(new DeviceLibraryInventoryUpdatedEvent(connection.HouseholdId, connection.DeviceId, now));
    }

    private async Task WakePendingSyncJobsAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var syncQueue = scope.ServiceProvider.GetRequiredService<ISyncQueueService>();
            await syncQueue.WakeDeviceIfPendingAsync(deviceId, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to check pending sync jobs after DEVICE_HELLO for {DeviceId}", deviceId);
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

        var now = DateTimeOffset.UtcNow;
        device.IsOnline = true;
        device.LastSeenAt = now;
        if (TryGetInt64(payload, "disk_free_bytes", out var freeBytes))
        {
            device.DiskFreeBytes = freeBytes;
        }

        if (TryGetInt64(payload, "disk_total_bytes", out var totalBytes))
        {
            device.DiskTotalBytes = totalBytes;
        }

        if (payload.ValueKind == JsonValueKind.Object)
        {
            var hasWifi = payload.TryGetProperty("wifi", out var wifiEl) && wifiEl.ValueKind == JsonValueKind.Object;
            var hasUptime = TryGetInt64(payload, "uptime_seconds", out var uptimeSeconds);
            if (hasWifi || hasUptime)
            {
                var statusNode = ParseJsonObjectOrEmpty(device.ReportedStatusJson);
                if (hasWifi)
                {
                    statusNode["wifi"] = JsonNode.Parse(wifiEl.GetRawText());
                }
                if (hasUptime)
                {
                    statusNode["uptime_seconds"] = uptimeSeconds;
                }
                device.ReportedStatusJson = statusNode.ToJsonString();
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        _eventBus.Publish(new DeviceTelemetryUpdatedEvent(connection.HouseholdId, connection.DeviceId, now));
    }

    private async Task HandleStatusSnapshotAsync(
        ActiveDeviceConnection connection,
        JsonElement payload,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var device = await db.Devices.FirstOrDefaultAsync(d => d.Id == connection.DeviceId, cancellationToken);
        if (device is null)
        {
            await connection.CloseAsync(DeviceWebSocketCloseCodes.DeviceRevoked, "Device revoked", cancellationToken);
            return;
        }

        var incomingNode = payload.ValueKind == JsonValueKind.Object
            ? ParseJsonObjectOrEmpty(payload.GetRawText())
            : new JsonObject();
        var previousNode = ParseJsonObjectOrEmpty(device.ReportedStatusJson);

        if (incomingNode["wifi"] is null && previousNode["wifi"] is not null)
        {
            incomingNode["wifi"] = previousNode["wifi"]!.DeepClone();
        }
        if (incomingNode["uptime_seconds"] is null && previousNode["uptime_seconds"] is not null)
        {
            incomingNode["uptime_seconds"] = previousNode["uptime_seconds"]!.DeepClone();
        }

        var statusJson = incomingNode.ToJsonString();
        device.IsOnline = true;
        device.LastSeenAt = now;
        device.ReportedStatusJson = statusJson;
        await db.SaveChangesAsync(cancellationToken);

        _eventBus.Publish(new DeviceStatusUpdatedEvent(connection.HouseholdId, connection.DeviceId, statusJson, now));
    }

    private async Task HandleUnknownTagScannedAsync(
        ActiveDeviceConnection connection,
        JsonElement payload,
        CancellationToken cancellationToken)
    {
        if (!TryGetString(payload, "tag_id", out var tagId))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        using (var scope = _scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var device = await db.Devices.FirstOrDefaultAsync(d => d.Id == connection.DeviceId, cancellationToken);
            if (device is not null)
            {
                var statusNode = ParseJsonObjectOrEmpty(device.ReportedStatusJson);
                statusNode["last_unknown_tag"] = tagId;
                device.ReportedStatusJson = statusNode.ToJsonString();
                device.LastSeenAt = now;
                await db.SaveChangesAsync(cancellationToken);
            }
        }

        _eventBus.Publish(new UnknownTagScannedEvent(
            connection.HouseholdId,
            connection.DeviceId,
            tagId,
            now));
    }

    private async Task HandleProgressUpdatedAsync(
        ActiveDeviceConnection connection,
        JsonElement payload,
        CancellationToken cancellationToken)
    {
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var albumId = Guid.Empty;
        var hasAlbumGuid = TryGetString(payload, "album_id", out var albumIdRaw) &&
            Guid.TryParse(albumIdRaw, out albumId);
        var hasTag = TryGetString(payload, "tag_id", out var tagId);
        if (!hasAlbumGuid && !hasTag)
        {
            return;
        }

        var trackIndex = TryGetInt32(payload, "saved_track_index", out var parsedTrack) ? Math.Max(0, parsedTrack) : 0;
        var timePos = TryGetDouble(payload, "saved_time_pos", out var parsedPos) ? Math.Max(0.0, parsedPos) : 0.0;

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var link = hasAlbumGuid
            ? await db.DeviceAlbums.FirstOrDefaultAsync(
                da => da.DeviceId == connection.DeviceId && da.AlbumId == albumId,
                cancellationToken)
            : null;

        if (link is null && hasTag)
        {
            link = await db.DeviceAlbums.FirstOrDefaultAsync(
                da => da.DeviceId == connection.DeviceId && da.TagId == tagId,
                cancellationToken);
        }

        if (link is not null)
        {
            link.SavedTrackIndex = trackIndex;
            link.SavedTimePos = Math.Round(timePos, 2);
            link.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task HandleStatisticsDeltaAsync(
        ActiveDeviceConnection connection,
        JsonElement payload,
        CancellationToken cancellationToken)
    {
        if (payload.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty("albums", out var albumsEl) ||
            albumsEl.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var updatedAny = false;

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var deviceLinks = await db.DeviceAlbums
            .Where(da => da.DeviceId == connection.DeviceId)
            .ToListAsync(cancellationToken);

        foreach (var entry in albumsEl.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var albumId = Guid.Empty;
            var hasAlbumGuid = TryGetString(entry, "album_id", out var albumIdRaw) &&
                Guid.TryParse(albumIdRaw, out albumId);
            var hasTag = TryGetString(entry, "tag_id", out var tagId);

            var link = hasAlbumGuid
                ? deviceLinks.FirstOrDefault(da => da.AlbumId == albumId)
                : null;
            if (link is null && hasTag)
            {
                link = deviceLinks.FirstOrDefault(da => string.Equals(da.TagId, tagId, StringComparison.Ordinal));
            }

            if (link is null)
            {
                continue;
            }

            var statsDoc = new JsonObject();
            if (entry.TryGetProperty("album_stats", out var albumStatsEl) && albumStatsEl.ValueKind == JsonValueKind.Object)
            {
                statsDoc["album_stats"] = JsonNode.Parse(albumStatsEl.GetRawText());
            }
            if (entry.TryGetProperty("tracks", out var tracksEl) && tracksEl.ValueKind == JsonValueKind.Object)
            {
                statsDoc["tracks"] = JsonNode.Parse(tracksEl.GetRawText());
            }

            link.StatsJson = statsDoc.ToJsonString();
            link.UpdatedAt = now;
            updatedAny = true;
        }

        if (updatedAny)
        {
            await db.SaveChangesAsync(cancellationToken);
            _eventBus.Publish(new DeviceStatisticsUpdatedEvent(connection.HouseholdId, connection.DeviceId, now));
        }
    }

    private async Task HandleSyncProgressAsync(
        ActiveDeviceConnection connection,
        JsonElement payload,
        CancellationToken cancellationToken)
    {
        if (!TryGetString(payload, "job_id", out var jobIdRaw) || !Guid.TryParse(jobIdRaw, out var jobId))
        {
            return;
        }

        Guid? albumId = TryGetString(payload, "album_id", out var albumIdRaw) && Guid.TryParse(albumIdRaw, out var parsedAlbumId)
            ? parsedAlbumId
            : null;

        var stage = TryGetString(payload, "stage", out var s) ? s : "downloading";
        var currentFile = TryGetString(payload, "current_file", out var cf) ? cf : string.Empty;
        var completedFiles = TryGetInt32(payload, "completed_files", out var comp) ? comp : 0;
        var totalFiles = TryGetInt32(payload, "total_files", out var tot) ? tot : 0;
        var bytesDownloaded = TryGetInt64(payload, "bytes_downloaded", out var dl) ? dl : 0;
        var bytesTotal = TryGetInt64(payload, "bytes_total", out var bt) ? bt : 0;
        var percent = TryGetInt32(payload, "percent", out var pct) ? pct : 0;

        using var scope = _scopeFactory.CreateScope();
        var syncQueue = scope.ServiceProvider.GetRequiredService<ISyncQueueService>();
        await syncQueue.ReportProgressAsync(
            connection.DeviceId,
            jobId,
            albumId,
            stage,
            currentFile,
            completedFiles,
            totalFiles,
            bytesDownloaded,
            bytesTotal,
            percent,
            cancellationToken);
    }

    private async Task HandleSyncJobResultAsync(
        ActiveDeviceConnection connection,
        JsonElement payload,
        CancellationToken cancellationToken)
    {
        if (!TryGetString(payload, "job_id", out var jobIdRaw) || !Guid.TryParse(jobIdRaw, out var jobId))
        {
            return;
        }

        var status = TryGetString(payload, "status", out var statusStr) ? statusStr : "failed";
        var succeeded = string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase);
        TryGetString(payload, "error_code", out var errorCode);
        TryGetString(payload, "error_message", out var errorMessage);
        Guid? albumId = TryGetString(payload, "album_id", out var albumIdRaw) && Guid.TryParse(albumIdRaw, out var parsedAlbumId)
            ? parsedAlbumId
            : null;
        int? metaVersion = TryGetInt32(payload, "meta_version", out var mv) ? mv : null;
        int? contentVersion = TryGetInt32(payload, "content_version", out var cv) ? cv : null;

        var combinedError = string.IsNullOrWhiteSpace(errorMessage)
            ? (string.IsNullOrWhiteSpace(errorCode) ? null : errorCode)
            : (string.IsNullOrWhiteSpace(errorCode) ? errorMessage : $"{errorCode}: {errorMessage}");

        using var scope = _scopeFactory.CreateScope();
        var syncQueue = scope.ServiceProvider.GetRequiredService<ISyncQueueService>();
        await syncQueue.CompleteJobAsync(
            connection.DeviceId,
            jobId,
            succeeded,
            combinedError,
            albumId,
            metaVersion,
            contentVersion,
            cancellationToken);
    }

    private static JsonObject ParseJsonObjectOrEmpty(string? json)
    {
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                if (JsonNode.Parse(json) is JsonObject obj)
                {
                    return obj;
                }
            }
            catch (JsonException)
            {
                // Fall back to empty object
            }
        }
        return new JsonObject();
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

    private static bool TryGetInt32(JsonElement obj, string prop, out int value)
    {
        if (obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(prop, out var el) &&
            el.ValueKind == JsonValueKind.Number &&
            el.TryGetInt32(out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    private static bool TryGetDouble(JsonElement obj, string prop, out double value)
    {
        if (obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(prop, out var el) &&
            el.ValueKind == JsonValueKind.Number &&
            el.TryGetDouble(out value) &&
            double.IsFinite(value))
        {
            return true;
        }

        value = 0;
        return false;
    }
}
