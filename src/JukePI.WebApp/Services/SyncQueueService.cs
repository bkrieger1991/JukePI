using System.Text.Json;
using JukePI.WebApp.Data;
using JukePI.WebApp.Data.Entities;
using JukePI.WebApp.Realtime;
using Microsoft.EntityFrameworkCore;
using JukePI.Shared.Json;
using JukePI.Shared.Protocol;

namespace JukePI.WebApp.Services;

public interface ISyncQueueService
{
    Task<SyncJob> EnqueueJobAsync(
        Guid deviceId,
        SyncJobType jobType,
        object? payload = null,
        Guid? albumId = null,
        bool replacePendingOfSameType = false,
        bool sendWakeupIfOnline = true,
        CancellationToken cancellationToken = default);

    Task CancelPendingJobsAsync(
        Guid deviceId,
        Guid? albumId,
        SyncJobType jobType,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SyncJob>> GetPendingJobsForDeviceAsync(
        Guid deviceId,
        CancellationToken cancellationToken = default);

    Task<int> GetPendingJobCountAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default);

    Task ReportProgressAsync(
        Guid deviceId,
        Guid jobId,
        Guid? albumId,
        string stage,
        string currentFile,
        int completedFiles,
        int totalFiles,
        long bytesDownloaded,
        long bytesTotal,
        int percent,
        CancellationToken cancellationToken = default);

    Task<bool> CompleteJobAsync(
        Guid deviceId,
        Guid jobId,
        bool succeeded,
        string? errorMessage = null,
        Guid? reportedAlbumId = null,
        int? syncedMetaVersion = null,
        int? syncedContentVersion = null,
        CancellationToken cancellationToken = default);

    Task WakeDeviceIfPendingAsync(
        Guid deviceId,
        CancellationToken cancellationToken = default);
}

public sealed class SyncQueueService : ISyncQueueService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IDeviceConnectionManager _connectionManager;
    private readonly IDeviceEventBus _eventBus;
    private readonly ILogger<SyncQueueService> _logger;

    public SyncQueueService(
        IDbContextFactory<AppDbContext> dbFactory,
        IDeviceConnectionManager connectionManager,
        IDeviceEventBus eventBus,
        ILogger<SyncQueueService> logger)
    {
        _dbFactory = dbFactory;
        _connectionManager = connectionManager;
        _eventBus = eventBus;
        _logger = logger;
    }

    public static int GetDefaultPriority(SyncJobType jobType) => jobType switch
    {
        SyncJobType.OtaUpdate => 5,
        SyncJobType.SyncConfig or SyncJobType.SyncAlarms => 10,
        SyncJobType.SyncMascots => 15,
        SyncJobType.UpdateMeta or SyncJobType.UpdateCover or SyncJobType.ResetProgress or SyncJobType.ResetStats => 20,
        SyncJobType.DeleteAlbum => 30,
        SyncJobType.UploadAlbum => 35,
        SyncJobType.DownloadAlbum => 40,
        _ => 40
    };

    public static string ToProtocolJobType(SyncJobType jobType) => jobType switch
    {
        SyncJobType.OtaUpdate => "ota_update",
        SyncJobType.SyncConfig => "sync_config",
        SyncJobType.SyncAlarms => "sync_alarms",
        SyncJobType.SyncMascots => "sync_mascots",
        SyncJobType.UpdateMeta => "update_meta",
        SyncJobType.UpdateCover => "update_cover",
        SyncJobType.ResetProgress => "reset_progress",
        SyncJobType.ResetStats => "reset_stats",
        SyncJobType.DeleteAlbum => "delete_album",
        SyncJobType.DownloadAlbum => "download_album",
        SyncJobType.UploadAlbum => "upload_album",
        _ => "unknown"
    };

    public async Task<SyncJob> EnqueueJobAsync(
        Guid deviceId,
        SyncJobType jobType,
        object? payload = null,
        Guid? albumId = null,
        bool replacePendingOfSameType = false,
        bool sendWakeupIfOnline = true,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;

        if (replacePendingOfSameType)
        {
            var existingPending = await db.SyncJobs
                .Where(j =>
                    j.DeviceId == deviceId &&
                    j.JobType == jobType &&
                    j.AlbumId == albumId &&
                    (j.Status == SyncJobStatus.Pending || j.Status == SyncJobStatus.InProgress))
                .ToListAsync(cancellationToken);

            foreach (var oldJob in existingPending)
            {
                oldJob.Status = SyncJobStatus.Cancelled;
                oldJob.UpdatedAt = now;
            }
        }

        var payloadJson = payload switch
        {
            null => "{}",
            string raw when !string.IsNullOrWhiteSpace(raw) => raw,
            _ => JsonSerializer.Serialize(payload, DeviceJsonOptions.SnakeCase)
        };

        var job = new SyncJob
        {
            DeviceId = deviceId,
            AlbumId = albumId,
            JobType = jobType,
            Priority = GetDefaultPriority(jobType),
            Status = SyncJobStatus.Pending,
            ProgressPercent = 0,
            PayloadJson = payloadJson,
            CreatedAt = now,
            UpdatedAt = now
        };

        db.SyncJobs.Add(job);
        await db.SaveChangesAsync(cancellationToken);

        var householdId = await db.Devices
            .AsNoTracking()
            .Where(d => d.Id == deviceId)
            .Select(d => d.HouseholdId)
            .FirstOrDefaultAsync(cancellationToken);

        if (householdId != Guid.Empty)
        {
            _eventBus.Publish(new SyncJobUpdatedEvent(householdId, deviceId, job.Id, job.Status, now));
        }

        if (sendWakeupIfOnline && _connectionManager.IsConnected(deviceId))
        {
            await _connectionManager.SendEnvelopeAsync(
                deviceId,
                DeviceEnvelope.CreateCommand(DeviceActions.SyncWakeup),
                cancellationToken);
        }

        _logger.LogInformation(
            "Enqueued SyncJob {JobId} ({JobType}, priority {Priority}) for device {DeviceId}",
            job.Id,
            jobType,
            job.Priority,
            deviceId);

        return job;
    }

    public async Task CancelPendingJobsAsync(
        Guid deviceId,
        Guid? albumId,
        SyncJobType jobType,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var pending = await db.SyncJobs
            .Where(j =>
                j.DeviceId == deviceId &&
                j.JobType == jobType &&
                j.AlbumId == albumId &&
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

    public async Task<IReadOnlyList<SyncJob>> GetPendingJobsForDeviceAsync(
        Guid deviceId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var jobs = await db.SyncJobs
            .AsNoTracking()
            .Where(j =>
                j.DeviceId == deviceId &&
                (j.Status == SyncJobStatus.Pending || j.Status == SyncJobStatus.InProgress))
            .ToListAsync(cancellationToken);

        return jobs
            .OrderBy(j => j.Priority)
            .ThenBy(j => j.CreatedAt)
            .ToList();
    }

    public async Task<int> GetPendingJobCountAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.SyncJobs
            .AsNoTracking()
            .CountAsync(
                j => j.DeviceId == deviceId &&
                     j.Device.HouseholdId == householdId &&
                     (j.Status == SyncJobStatus.Pending || j.Status == SyncJobStatus.InProgress),
                cancellationToken);
    }

    public async Task ReportProgressAsync(
        Guid deviceId,
        Guid jobId,
        Guid? albumId,
        string stage,
        string currentFile,
        int completedFiles,
        int totalFiles,
        long bytesDownloaded,
        long bytesTotal,
        int percent,
        CancellationToken cancellationToken = default)
    {
        var clampedPercent = Math.Clamp(percent, 0, 100);
        var now = DateTimeOffset.UtcNow;

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var job = await db.SyncJobs
            .Include(j => j.Device)
            .FirstOrDefaultAsync(j => j.Id == jobId && j.DeviceId == deviceId, cancellationToken);

        Guid householdId;
        var effectiveAlbumId = albumId ?? job?.AlbumId;

        if (job is not null)
        {
            householdId = job.Device.HouseholdId;
            if (job.Status == SyncJobStatus.Pending || job.Status == SyncJobStatus.InProgress)
            {
                job.Status = SyncJobStatus.InProgress;
                job.ProgressPercent = clampedPercent;
                job.UpdatedAt = now;
            }
        }
        else
        {
            householdId = await db.Devices
                .AsNoTracking()
                .Where(d => d.Id == deviceId)
                .Select(d => d.HouseholdId)
                .FirstOrDefaultAsync(cancellationToken);
        }

        if (effectiveAlbumId.HasValue)
        {
            var link = await db.DeviceAlbums.FirstOrDefaultAsync(
                da => da.DeviceId == deviceId && da.AlbumId == effectiveAlbumId.Value,
                cancellationToken);

            if (link is not null && link.SyncStatus != DeviceAlbumSyncStatus.PendingDelete)
            {
                link.SyncStatus = DeviceAlbumSyncStatus.Syncing;
                link.SyncProgressPercent = clampedPercent;
                link.LastError = null;
                link.UpdatedAt = now;
            }
        }

        await db.SaveChangesAsync(cancellationToken);

        if (householdId != Guid.Empty)
        {
            _eventBus.Publish(new DeviceSyncProgressEvent(
                householdId,
                deviceId,
                jobId,
                effectiveAlbumId,
                stage,
                currentFile,
                completedFiles,
                totalFiles,
                bytesDownloaded,
                bytesTotal,
                clampedPercent,
                now));
        }
    }

    public async Task<bool> CompleteJobAsync(
        Guid deviceId,
        Guid jobId,
        bool succeeded,
        string? errorMessage = null,
        Guid? reportedAlbumId = null,
        int? syncedMetaVersion = null,
        int? syncedContentVersion = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var job = await db.SyncJobs
            .Include(j => j.Device)
            .Include(j => j.Album)
            .FirstOrDefaultAsync(j => j.Id == jobId && j.DeviceId == deviceId, cancellationToken);

        if (job is null)
        {
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        job.Status = succeeded ? SyncJobStatus.Completed : SyncJobStatus.Failed;
        job.ProgressPercent = succeeded ? 100 : job.ProgressPercent;
        job.ErrorMessage = succeeded ? null : errorMessage;
        job.Attempts += 1;
        job.UpdatedAt = now;

        var effectiveAlbumId = job.AlbumId ?? reportedAlbumId ?? TryExtractAlbumIdFromPayload(job.PayloadJson);
        var libraryChanged = false;

        if (job.JobType == SyncJobType.UploadAlbum)
        {
            if (succeeded && reportedAlbumId.HasValue && !job.AlbumId.HasValue)
            {
                var albumExists = await db.Albums.AsNoTracking()
                    .AnyAsync(a => a.Id == reportedAlbumId.Value && a.HouseholdId == job.Device.HouseholdId, cancellationToken);
                if (albumExists)
                {
                    job.AlbumId = reportedAlbumId.Value;
                }
            }
            libraryChanged = true;
        }
        else if (effectiveAlbumId.HasValue &&
            job.JobType is SyncJobType.DownloadAlbum or SyncJobType.UpdateMeta or SyncJobType.UpdateCover or SyncJobType.DeleteAlbum)
        {
            var link = await db.DeviceAlbums.FirstOrDefaultAsync(
                da => da.DeviceId == deviceId && da.AlbumId == effectiveAlbumId.Value,
                cancellationToken);

            if (link is not null)
            {
                if (job.JobType == SyncJobType.DeleteAlbum)
                {
                    if (succeeded)
                    {
                        db.DeviceAlbums.Remove(link);
                    }
                    else
                    {
                        link.SyncStatus = DeviceAlbumSyncStatus.Error;
                        link.LastError = errorMessage ?? "Album konnte nicht von der Box entfernt werden.";
                        link.UpdatedAt = now;
                    }
                }
                else if (succeeded)
                {
                    link.SyncStatus = DeviceAlbumSyncStatus.Synced;
                    link.SyncProgressPercent = 100;
                    link.LastError = null;
                    link.SyncedMetaVersion = Math.Max(
                        link.SyncedMetaVersion,
                        syncedMetaVersion ?? job.Album?.MetaVersion ?? 1);

                    if (job.JobType == SyncJobType.DownloadAlbum)
                    {
                        link.SyncedContentVersion = Math.Max(
                            link.SyncedContentVersion,
                            syncedContentVersion ?? job.Album?.ContentVersion ?? 1);
                    }
                    link.UpdatedAt = now;
                }
                else
                {
                    link.SyncStatus = DeviceAlbumSyncStatus.Error;
                    link.LastError = errorMessage ?? "Synchronisation fehlgeschlagen.";
                    link.UpdatedAt = now;
                }

                libraryChanged = true;
            }
        }

        await db.SaveChangesAsync(cancellationToken);

        _eventBus.Publish(new SyncJobUpdatedEvent(job.Device.HouseholdId, deviceId, job.Id, job.Status, now));
        if (libraryChanged)
        {
            _eventBus.Publish(new LibraryUpdatedEvent(job.Device.HouseholdId, deviceId, effectiveAlbumId, now));
        }

        _logger.LogInformation(
            "SyncJob {JobId} ({JobType}) for device {DeviceId} finished with {Status}",
            job.Id,
            job.JobType,
            deviceId,
            job.Status);

        return true;
    }

    public async Task WakeDeviceIfPendingAsync(
        Guid deviceId,
        CancellationToken cancellationToken = default)
    {
        if (!_connectionManager.IsConnected(deviceId))
        {
            return;
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var hasPending = await db.SyncJobs
            .AsNoTracking()
            .AnyAsync(
                j => j.DeviceId == deviceId &&
                     (j.Status == SyncJobStatus.Pending || j.Status == SyncJobStatus.InProgress),
                cancellationToken);

        if (hasPending)
        {
            await _connectionManager.SendEnvelopeAsync(
                deviceId,
                DeviceEnvelope.CreateCommand(DeviceActions.SyncWakeup),
                cancellationToken);
        }
    }

    private static Guid? TryExtractAlbumIdFromPayload(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("album_id", out var el) &&
                el.ValueKind == JsonValueKind.String &&
                Guid.TryParse(el.GetString(), out var parsed))
            {
                return parsed;
            }
        }
        catch (JsonException)
        {
            // Ignore invalid payload.
        }

        return null;
    }
}
