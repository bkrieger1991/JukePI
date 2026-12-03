using System.Text.Json;
using JukePI.WebApp.Data;
using JukePI.WebApp.Data.Entities;
using JukePI.WebApp.Realtime;
using Microsoft.EntityFrameworkCore;
using JukePI.Shared.Dtos;
using JukePI.Shared.Protocol;

namespace JukePI.WebApp.Services;

public sealed record CommandDispatchResult(
    bool Succeeded,
    bool DeliveredLive,
    bool QueuedForSync,
    string Message);

public interface IDeviceCommandService
{
    Task<CommandDispatchResult> SetVolumeAsync(
        Guid householdId,
        Guid deviceId,
        int virtualVolume,
        CancellationToken cancellationToken = default);

    Task<CommandDispatchResult> SetSleepTimerAsync(
        Guid householdId,
        Guid deviceId,
        int minutes,
        bool extend = false,
        CancellationToken cancellationToken = default);

    Task<CommandDispatchResult> CancelSleepTimerAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default);

    Task<CommandDispatchResult> PreviewSleepTrainerAsync(
        Guid householdId,
        Guid deviceId,
        string phase,
        int durationSeconds = 15,
        CancellationToken cancellationToken = default);

    Task<CommandDispatchResult> StartSpotifyLinkingAsync(
        Guid householdId,
        Guid deviceId,
        int? timeoutSeconds = null,
        CancellationToken cancellationToken = default);

    Task<CommandDispatchResult> CancelSpotifyLinkingAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default);

    Task<CommandDispatchResult> DisconnectSpotifyAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default);

    Task<CommandDispatchResult> UpdateConfigAsync(
        Guid householdId,
        Guid deviceId,
        DeviceConfigDto config,
        CancellationToken cancellationToken = default);

    Task<CommandDispatchResult> RenameDeviceAsync(
        Guid householdId,
        Guid deviceId,
        string newName,
        CancellationToken cancellationToken = default);

    Task<CommandDispatchResult> AlarmTestAsync(
        Guid householdId,
        Guid deviceId,
        Guid alarmId,
        CancellationToken cancellationToken = default);

    Task<CommandDispatchResult> AlarmSnoozeAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default);

    Task<CommandDispatchResult> AlarmDismissAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default);

    Task<CommandDispatchResult> RescanLibraryAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default);

    Task<CommandDispatchResult> ResetAlbumProgressAsync(
        Guid householdId,
        Guid deviceId,
        Guid albumId,
        CancellationToken cancellationToken = default);

    Task<CommandDispatchResult> ResetAlbumStatsAsync(
        Guid householdId,
        Guid deviceId,
        Guid albumId,
        CancellationToken cancellationToken = default);

    Task<CommandDispatchResult> RebootDeviceAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default);

    Task<CommandDispatchResult> RestartPlayerAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default);

    Task<CommandDispatchResult> ShutdownDeviceAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default);
}

public sealed class DeviceCommandService : IDeviceCommandService
{
    private static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromSeconds(5);

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IDeviceConnectionManager _connectionManager;
    private readonly ISyncQueueService _syncQueue;
    private readonly IDeviceEventBus _eventBus;
    private readonly ILogger<DeviceCommandService> _logger;

    public DeviceCommandService(
        IDbContextFactory<AppDbContext> dbFactory,
        IDeviceConnectionManager connectionManager,
        ISyncQueueService syncQueue,
        IDeviceEventBus eventBus,
        ILogger<DeviceCommandService> logger)
    {
        _dbFactory = dbFactory;
        _connectionManager = connectionManager;
        _syncQueue = syncQueue;
        _eventBus = eventBus;
        _logger = logger;
    }

    public async Task<CommandDispatchResult> SetVolumeAsync(
        Guid householdId,
        Guid deviceId,
        int virtualVolume,
        CancellationToken cancellationToken = default)
    {
        if (!await OwnsDeviceAsync(householdId, deviceId, cancellationToken))
        {
            return new CommandDispatchResult(false, false, false, "JukePI nicht gefunden.");
        }

        var clamped = Math.Clamp(virtualVolume, 0, 100);
        return await SendLiveCommandAsync(
            deviceId,
            DeviceActions.SetVolume,
            new { virtual_volume = clamped },
            successMessage: $"Lautstärke auf {clamped} % gesetzt.",
            cancellationToken);
    }

    public async Task<CommandDispatchResult> SetSleepTimerAsync(
        Guid householdId,
        Guid deviceId,
        int minutes,
        bool extend = false,
        CancellationToken cancellationToken = default)
    {
        if (minutes is < 1 or > 240)
        {
            return new CommandDispatchResult(false, false, false, SleepTimerUiStrings.InvalidMinutesMessage);
        }

        if (!await OwnsDeviceAsync(householdId, deviceId, cancellationToken))
        {
            return new CommandDispatchResult(false, false, false, "JukePI nicht gefunden.");
        }

        return await SendLiveCommandAsync(
            deviceId,
            DeviceActions.SetSleepTimer,
            new { minutes, extend },
            successMessage: SleepTimerUiStrings.FormatStartedMessage(minutes, extend),
            cancellationToken);
    }

    public async Task<CommandDispatchResult> CancelSleepTimerAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default)
    {
        if (!await OwnsDeviceAsync(householdId, deviceId, cancellationToken))
        {
            return new CommandDispatchResult(false, false, false, "JukePI nicht gefunden.");
        }

        return await SendLiveCommandAsync(
            deviceId,
            DeviceActions.CancelSleepTimer,
            payload: null,
            successMessage: SleepTimerUiStrings.CancelledMessage,
            cancellationToken);
    }

    public async Task<CommandDispatchResult> PreviewSleepTrainerAsync(
        Guid householdId,
        Guid deviceId,
        string phase,
        int durationSeconds = 15,
        CancellationToken cancellationToken = default)
    {
        var normalizedPhase = (phase ?? string.Empty).Trim().ToLowerInvariant();
        if (normalizedPhase is not ("night" or "pre_wake" or "wake_ok" or "off"))
        {
            return new CommandDispatchResult(false, false, false, SleepTrainerUiStrings.InvalidPhaseMessage);
        }

        if (!await OwnsDeviceAsync(householdId, deviceId, cancellationToken))
        {
            return new CommandDispatchResult(false, false, false, "JukePI nicht gefunden.");
        }

        var clampedDuration = Math.Clamp(durationSeconds, 5, 120);
        return await SendLiveCommandAsync(
            deviceId,
            DeviceActions.SleepTrainerPreview,
            new { phase = normalizedPhase, duration_seconds = clampedDuration },
            successMessage: normalizedPhase == "off"
                ? SleepTrainerUiStrings.PreviewStoppedMessage
                : SleepTrainerUiStrings.FormatPreviewStartedMessage(normalizedPhase, clampedDuration),
            cancellationToken);
    }

    public async Task<CommandDispatchResult> StartSpotifyLinkingAsync(
        Guid householdId,
        Guid deviceId,
        int? timeoutSeconds = null,
        CancellationToken cancellationToken = default)
    {
        if (!await OwnsDeviceAsync(householdId, deviceId, cancellationToken))
        {
            return new CommandDispatchResult(false, false, false, "JukePI nicht gefunden.");
        }

        object? payload = timeoutSeconds.HasValue
            ? new { timeout_seconds = Math.Clamp(timeoutSeconds.Value, 60, 600) }
            : null;

        return await SendLiveCommandAsync(
            deviceId,
            DeviceActions.SpotifyStartLinking,
            payload,
            successMessage: "Spotify-Verbindungsmodus auf der JukePI gestartet.",
            cancellationToken);
    }

    public async Task<CommandDispatchResult> CancelSpotifyLinkingAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default)
    {
        if (!await OwnsDeviceAsync(householdId, deviceId, cancellationToken))
        {
            return new CommandDispatchResult(false, false, false, "JukePI nicht gefunden.");
        }

        return await SendLiveCommandAsync(
            deviceId,
            DeviceActions.SpotifyCancelLinking,
            payload: null,
            successMessage: "Spotify-Verbindungsmodus abgebrochen.",
            cancellationToken);
    }

    public async Task<CommandDispatchResult> DisconnectSpotifyAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default)
    {
        if (!await OwnsDeviceAsync(householdId, deviceId, cancellationToken))
        {
            return new CommandDispatchResult(false, false, false, "JukePI nicht gefunden.");
        }

        return await SendLiveCommandAsync(
            deviceId,
            DeviceActions.SpotifyDisconnect,
            payload: null,
            successMessage: "Spotify-Konto auf der JukePI getrennt.",
            cancellationToken);
    }

    public async Task<CommandDispatchResult> UpdateConfigAsync(
        Guid householdId,
        Guid deviceId,
        DeviceConfigDto config,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var device = await db.Devices.FirstOrDefaultAsync(
            d => d.Id == deviceId && d.HouseholdId == householdId,
            cancellationToken);

        if (device is null)
        {
            return new CommandDispatchResult(false, false, false, "JukePI nicht gefunden.");
        }

        config.ClampAndNormalize();
        var nextVersion = Math.Max(device.DesiredConfigVersion + 1, config.Version);
        config.Version = nextVersion;

        var nameChanged = !string.Equals(device.Name, config.DeviceName, StringComparison.Ordinal);
        device.Name = config.DeviceName;
        device.DesiredConfigVersion = nextVersion;
        device.DesiredConfigJson = config.ToJson();
        await db.SaveChangesAsync(cancellationToken);

        var now = DateTimeOffset.UtcNow;
        _eventBus.Publish(new DeviceConfigUpdatedEvent(householdId, deviceId, nextVersion, now));
        if (nameChanged)
        {
            _eventBus.Publish(new DeviceRenamedEvent(householdId, deviceId, device.Name, now));
        }

        var payload = new
        {
            version = nextVersion,
            config
        };

        if (_connectionManager.IsConnected(deviceId))
        {
            var envelope = DeviceEnvelope.CreateCommand(DeviceActions.ApplyConfig, payload);
            var ack = await _connectionManager.SendCommandAndWaitAckAsync(
                deviceId,
                envelope,
                DefaultCommandTimeout,
                cancellationToken);

            if (ack?.Ok == true)
            {
                await CancelPendingJobsAsync(deviceId, SyncJobType.SyncConfig, cancellationToken);
                return new CommandDispatchResult(
                    true,
                    true,
                    false,
                    "Einstellungen wurden sofort auf der JukePI übernommen.");
            }
        }

        await _syncQueue.EnqueueJobAsync(
            deviceId,
            SyncJobType.SyncConfig,
            payload,
            albumId: null,
            replacePendingOfSameType: true,
            sendWakeupIfOnline: false,
            cancellationToken: cancellationToken);

        return new CommandDispatchResult(
            true,
            false,
            true,
            "Einstellungen gespeichert – werden automatisch übertragen, sobald die Box wieder online ist.");
    }

    public async Task<CommandDispatchResult> RenameDeviceAsync(
        Guid householdId,
        Guid deviceId,
        string newName,
        CancellationToken cancellationToken = default)
    {
        var cleanName = (newName ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(cleanName))
        {
            return new CommandDispatchResult(false, false, false, "Bitte gib einen Namen für die JukePI ein.");
        }

        if (cleanName.Length > 200)
        {
            cleanName = cleanName[..200];
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var device = await db.Devices.AsNoTracking().FirstOrDefaultAsync(
            d => d.Id == deviceId && d.HouseholdId == householdId,
            cancellationToken);

        if (device is null)
        {
            return new CommandDispatchResult(false, false, false, "JukePI nicht gefunden.");
        }

        var cfg = DeviceConfigDto.ParseOrDefault(device.DesiredConfigJson, device.Name);
        cfg.DeviceName = cleanName;
        var res = await UpdateConfigAsync(householdId, deviceId, cfg, cancellationToken);
        if (!res.Succeeded)
        {
            return res;
        }

        return res with
        {
            Message = res.DeliveredLive
                ? $"JukePI heißt jetzt „{cleanName}“."
                : $"Name „{cleanName}“ gespeichert – wird übernommen, sobald die Box wieder online ist."
        };
    }

    public async Task<CommandDispatchResult> AlarmTestAsync(
        Guid householdId,
        Guid deviceId,
        Guid alarmId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var exists = await db.Alarms.AsNoTracking().AnyAsync(
            a => a.Id == alarmId && a.DeviceId == deviceId && a.Device.HouseholdId == householdId,
            cancellationToken);

        if (!exists)
        {
            return new CommandDispatchResult(false, false, false, "Wecker nicht gefunden.");
        }

        return await SendLiveCommandAsync(
            deviceId,
            DeviceActions.AlarmTest,
            new { alarm_id = alarmId.ToString("D") },
            successMessage: "Test-Wecker wurde auf der JukePI gestartet.",
            cancellationToken);
    }

    public async Task<CommandDispatchResult> AlarmSnoozeAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default)
    {
        if (!await OwnsDeviceAsync(householdId, deviceId, cancellationToken))
        {
            return new CommandDispatchResult(false, false, false, "JukePI nicht gefunden.");
        }

        return await SendLiveCommandAsync(
            deviceId,
            DeviceActions.AlarmSnooze,
            payload: null,
            successMessage: "Wecker wurde in den Schlummermodus versetzt.",
            cancellationToken);
    }

    public async Task<CommandDispatchResult> AlarmDismissAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default)
    {
        if (!await OwnsDeviceAsync(householdId, deviceId, cancellationToken))
        {
            return new CommandDispatchResult(false, false, false, "JukePI nicht gefunden.");
        }

        return await SendLiveCommandAsync(
            deviceId,
            DeviceActions.AlarmDismiss,
            payload: null,
            successMessage: "Wecker wurde ausgeschaltet.",
            cancellationToken);
    }

    public async Task<CommandDispatchResult> RescanLibraryAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default)
    {
        if (!await OwnsDeviceAsync(householdId, deviceId, cancellationToken))
        {
            return new CommandDispatchResult(false, false, false, "JukePI nicht gefunden.");
        }

        return await SendLiveCommandAsync(
            deviceId,
            DeviceActions.RescanLibrary,
            payload: null,
            successMessage: "Bibliothek wurde auf der JukePI neu eingelesen.",
            cancellationToken);
    }

    public async Task<CommandDispatchResult> ResetAlbumProgressAsync(
        Guid householdId,
        Guid deviceId,
        Guid albumId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var link = await db.DeviceAlbums
            .Include(da => da.Device)
            .FirstOrDefaultAsync(
                da => da.DeviceId == deviceId && da.AlbumId == albumId && da.Device.HouseholdId == householdId,
                cancellationToken);

        if (link is null)
        {
            return new CommandDispatchResult(false, false, false, "Album ist dieser JukePI nicht zugewiesen.");
        }

        link.SavedTrackIndex = 0;
        link.SavedTimePos = 0;
        link.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);

        var payload = new { album_id = albumId.ToString("D") };
        if (_connectionManager.IsConnected(deviceId))
        {
            var ack = await _connectionManager.SendCommandAndWaitAckAsync(
                deviceId,
                DeviceEnvelope.CreateCommand(DeviceActions.ResetAlbumProgress, payload),
                DefaultCommandTimeout,
                cancellationToken);

            if (ack?.Ok == true)
            {
                return new CommandDispatchResult(true, true, false, "Hörbuch-Fortschritt wurde zurückgesetzt.");
            }
        }

        await _syncQueue.EnqueueJobAsync(
            deviceId,
            SyncJobType.ResetProgress,
            payload,
            albumId: albumId,
            replacePendingOfSameType: true,
            sendWakeupIfOnline: false,
            cancellationToken: cancellationToken);

        return new CommandDispatchResult(
            true,
            false,
            true,
            "Fortschritt zurückgesetzt – wird übernommen, sobald die Box wieder online ist.");
    }

    public async Task<CommandDispatchResult> ResetAlbumStatsAsync(
        Guid householdId,
        Guid deviceId,
        Guid albumId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var link = await db.DeviceAlbums
            .Include(da => da.Device)
            .FirstOrDefaultAsync(
                da => da.DeviceId == deviceId && da.AlbumId == albumId && da.Device.HouseholdId == householdId,
                cancellationToken);

        if (link is null)
        {
            return new CommandDispatchResult(false, false, false, "Album ist dieser JukePI nicht zugewiesen.");
        }

        link.StatsJson = "{}";
        link.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);

        _eventBus.Publish(new DeviceStatisticsUpdatedEvent(householdId, deviceId, DateTimeOffset.UtcNow));

        var payload = new { album_id = albumId.ToString("D") };
        if (_connectionManager.IsConnected(deviceId))
        {
            var ack = await _connectionManager.SendCommandAndWaitAckAsync(
                deviceId,
                DeviceEnvelope.CreateCommand(DeviceActions.ResetAlbumStats, payload),
                DefaultCommandTimeout,
                cancellationToken);

            if (ack?.Ok == true)
            {
                return new CommandDispatchResult(true, true, false, "Hörstatistiken für dieses Album wurden zurückgesetzt.");
            }
        }

        await _syncQueue.EnqueueJobAsync(
            deviceId,
            SyncJobType.ResetStats,
            payload,
            albumId: albumId,
            replacePendingOfSameType: true,
            sendWakeupIfOnline: false,
            cancellationToken: cancellationToken);

        return new CommandDispatchResult(
            true,
            false,
            true,
            "Statistik zurückgesetzt – wird übernommen, sobald die Box wieder online ist.");
    }

    public async Task<CommandDispatchResult> RebootDeviceAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default)
    {
        if (!await OwnsDeviceAsync(householdId, deviceId, cancellationToken))
        {
            return new CommandDispatchResult(false, false, false, "JukePI nicht gefunden.");
        }

        return await SendLiveCommandAsync(
            deviceId,
            DeviceActions.SystemReboot,
            payload: null,
            successMessage: "JukePI wird neu gestartet …",
            cancellationToken);
    }

    public async Task<CommandDispatchResult> RestartPlayerAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default)
    {
        if (!await OwnsDeviceAsync(householdId, deviceId, cancellationToken))
        {
            return new CommandDispatchResult(false, false, false, "JukePI nicht gefunden.");
        }

        return await SendLiveCommandAsync(
            deviceId,
            DeviceActions.SystemRestartPlayer,
            payload: null,
            successMessage: "JukePI-Player wird neu gestartet …",
            cancellationToken);
    }

    public async Task<CommandDispatchResult> ShutdownDeviceAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default)
    {
        if (!await OwnsDeviceAsync(householdId, deviceId, cancellationToken))
        {
            return new CommandDispatchResult(false, false, false, "JukePI nicht gefunden.");
        }

        return await SendLiveCommandAsync(
            deviceId,
            DeviceActions.SystemShutdown,
            payload: null,
            successMessage: "JukePI wird heruntergefahren …",
            cancellationToken);
    }

    private async Task<bool> OwnsDeviceAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Devices.AsNoTracking().AnyAsync(
            d => d.Id == deviceId && d.HouseholdId == householdId,
            cancellationToken);
    }

    private async Task<CommandDispatchResult> SendLiveCommandAsync(
        Guid deviceId,
        string action,
        object? payload,
        string successMessage,
        CancellationToken cancellationToken)
    {
        if (!_connectionManager.IsConnected(deviceId))
        {
            return new CommandDispatchResult(
                false,
                false,
                false,
                "Die JukePI ist aktuell offline. Diese Aktion ist nur verfügbar, wenn die Box verbunden ist.");
        }

        var envelope = DeviceEnvelope.CreateCommand(action, payload);
        var ack = await _connectionManager.SendCommandAndWaitAckAsync(
            deviceId,
            envelope,
            DefaultCommandTimeout,
            cancellationToken);

        if (ack is null)
        {
            _logger.LogWarning("Command {Action} to device {DeviceId} timed out waiting for ACK", action, deviceId);
            return new CommandDispatchResult(
                false,
                false,
                false,
                "Die JukePI hat nicht rechtzeitig geantwortet.");
        }

        if (ack.Ok != true)
        {
            var err = string.IsNullOrWhiteSpace(ack.Error) ? "Unbekannter Fehler auf der JukePI." : ack.Error;
            return new CommandDispatchResult(false, true, false, err);
        }

        return new CommandDispatchResult(true, true, false, successMessage);
    }

    private async Task CancelPendingJobsAsync(
        Guid deviceId,
        SyncJobType jobType,
        CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var pending = await db.SyncJobs
            .Where(j =>
                j.DeviceId == deviceId &&
                j.JobType == jobType &&
                (j.Status == SyncJobStatus.Pending || j.Status == SyncJobStatus.InProgress))
            .ToListAsync(cancellationToken);

        if (pending.Count == 0)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        foreach (var job in pending)
        {
            job.Status = SyncJobStatus.Cancelled;
            job.UpdatedAt = now;
        }

        await db.SaveChangesAsync(cancellationToken);
    }
}
