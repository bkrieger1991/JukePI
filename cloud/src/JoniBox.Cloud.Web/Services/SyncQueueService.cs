using System.Text.Json;
using JoniBox.Cloud.Web.Data;
using JoniBox.Cloud.Web.Data.Entities;
using JoniBox.Cloud.Web.Realtime;
using Microsoft.EntityFrameworkCore;

namespace JoniBox.Cloud.Web.Services;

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

    Task<IReadOnlyList<SyncJob>> GetPendingJobsForDeviceAsync(
        Guid deviceId,
        CancellationToken cancellationToken = default);

    Task<int> GetPendingJobCountAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default);

    Task<bool> CompleteJobAsync(
        Guid deviceId,
        Guid jobId,
        bool succeeded,
        string? errorMessage = null,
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
        SyncJobType.SyncConfig or SyncJobType.SyncAlarms => 10,
        SyncJobType.UpdateMeta or SyncJobType.UpdateCover or SyncJobType.ResetProgress or SyncJobType.ResetStats => 20,
        SyncJobType.DeleteAlbum => 30,
        SyncJobType.DownloadAlbum => 40,
        _ => 40
    };

    public static string ToProtocolJobType(SyncJobType jobType) => jobType switch
    {
        SyncJobType.SyncConfig => "sync_config",
        SyncJobType.SyncAlarms => "sync_alarms",
        SyncJobType.UpdateMeta => "update_meta",
        SyncJobType.UpdateCover => "update_cover",
        SyncJobType.ResetProgress => "reset_progress",
        SyncJobType.ResetStats => "reset_stats",
        SyncJobType.DeleteAlbum => "delete_album",
        SyncJobType.DownloadAlbum => "download_album",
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

    public async Task<bool> CompleteJobAsync(
        Guid deviceId,
        Guid jobId,
        bool succeeded,
        string? errorMessage = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var job = await db.SyncJobs
            .Include(j => j.Device)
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
        await db.SaveChangesAsync(cancellationToken);

        _eventBus.Publish(new SyncJobUpdatedEvent(job.Device.HouseholdId, deviceId, job.Id, job.Status, now));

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
}
