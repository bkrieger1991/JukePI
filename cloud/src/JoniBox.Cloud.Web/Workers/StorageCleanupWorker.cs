using JoniBox.Cloud.Web.Data;
using JoniBox.Cloud.Web.Data.Entities;
using JoniBox.Cloud.Web.Options;
using JoniBox.Cloud.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace JoniBox.Cloud.Web.Workers;

public sealed record StorageCleanupReport(
    int DeletedEphemeralBlobs,
    int ExpiredUploadSessions,
    int PurgedUploadSessions,
    int ExpiredPairingSessions,
    int PurgedPairingSessions,
    int DeletedOrphanFiles,
    int PurgedProvisioningTokens = 0);

public interface IStorageCleanupService
{
    Task<StorageCleanupReport> CleanupOnceAsync(CancellationToken cancellationToken = default);
}

public sealed class StorageCleanupService : IStorageCleanupService
{
    private static readonly TimeSpan StaleRetentionWindow = TimeSpan.FromHours(24);

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly StorageOptions _storageOptions;
    private readonly ILogger<StorageCleanupService> _logger;

    public StorageCleanupService(
        IDbContextFactory<AppDbContext> dbFactory,
        IOptions<StorageOptions> storageOptions,
        ILogger<StorageCleanupService> logger)
    {
        _dbFactory = dbFactory;
        _storageOptions = storageOptions.Value;
        _logger = logger;
    }

    public async Task<StorageCleanupReport> CleanupOnceAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var purgeCutoff = now.Subtract(StaleRetentionWindow);
        var rootPath = AnnouncementService.ResolveStorageRootPath(_storageOptions.RootPath);

        int deletedBlobs = 0;
        int expiredUploads = 0;
        int purgedUploads = 0;
        int expiredPairings = 0;
        int purgedPairings = 0;
        int purgedProvisioningTokens = 0;
        HashSet<string> activeEphemeralPaths;

        await using (var db = await _dbFactory.CreateDbContextAsync(cancellationToken))
        {
            // 1. Clean up expired EphemeralBlobs (files + DB rows).
            var allBlobs = await db.EphemeralBlobs.ToListAsync(cancellationToken);
            activeEphemeralPaths = new HashSet<string>(
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

            foreach (var blob in allBlobs)
            {
                var resolved = AnnouncementService.TryResolvePathWithinRoot(rootPath, blob.StorageKey, out var fullPath);
                if (blob.ExpiresAt <= now)
                {
                    if (resolved)
                    {
                        TryDeleteFile(fullPath);
                    }

                    db.EphemeralBlobs.Remove(blob);
                    deletedBlobs++;
                }
                else if (resolved)
                {
                    activeEphemeralPaths.Add(fullPath);
                }
            }

            // 2. Clean up expired/cancelled UploadSessions (temp files + status updates + stale DB rows).
            var uploadSessions = await db.UploadSessions
                .Where(u => u.Status != UploadSessionStatus.Completed)
                .ToListAsync(cancellationToken);

            foreach (var session in uploadSessions)
            {
                if (session.Status == UploadSessionStatus.Open && session.ExpiresAt <= now)
                {
                    session.Status = UploadSessionStatus.Expired;
                    TryDeleteTempTarget(rootPath, session.TempPath);
                    expiredUploads++;
                }
                else if (session.Status is UploadSessionStatus.Expired or UploadSessionStatus.Cancelled)
                {
                    TryDeleteTempTarget(rootPath, session.TempPath);
                    if (session.ExpiresAt <= purgeCutoff)
                    {
                        db.UploadSessions.Remove(session);
                        purgedUploads++;
                    }
                }
            }

            // 3. Clean up expired PairingSessions (expire Pending/Approved past TTL, clear protected tokens, purge old rows).
            var pairingSessions = await db.PairingSessions.ToListAsync(cancellationToken);
            foreach (var session in pairingSessions)
            {
                if (session.Status is PairingSessionStatus.Pending or PairingSessionStatus.Approved &&
                    session.ExpiresAt <= now)
                {
                    session.Status = PairingSessionStatus.Expired;
                    session.OneTimeTokenProtected = null;
                    expiredPairings++;
                }
                else if (session.Status is PairingSessionStatus.Expired or PairingSessionStatus.Consumed &&
                         session.ExpiresAt <= purgeCutoff)
                {
                    db.PairingSessions.Remove(session);
                    purgedPairings++;
                }
            }

            // 4. Clean up stale DeviceProvisioningTokens (expired, consumed, or revoked past retention window).
            var provisioningTokens = await db.DeviceProvisioningTokens.ToListAsync(cancellationToken);
            foreach (var token in provisioningTokens)
            {
                if (token.ExpiresAt <= purgeCutoff ||
                    (token.ConsumedAt.HasValue && token.ConsumedAt.Value <= purgeCutoff) ||
                    (token.RevokedAt.HasValue && token.RevokedAt.Value <= purgeCutoff))
                {
                    db.DeviceProvisioningTokens.Remove(token);
                    purgedProvisioningTokens++;
                }
            }

            if (deletedBlobs > 0 || expiredUploads > 0 || purgedUploads > 0 ||
                expiredPairings > 0 || purgedPairings > 0 || purgedProvisioningTokens > 0)
            {
                await db.SaveChangesAsync(cancellationToken);
            }
        }

        // 5. Clean up orphaned files under <root>/ephemeral/ that have no active DB row and exceeded TTL grace period.
        var deletedOrphans = CleanupOrphanedEphemeralFiles(rootPath, activeEphemeralPaths, now);

        var report = new StorageCleanupReport(
            deletedBlobs,
            expiredUploads,
            purgedUploads,
            expiredPairings,
            purgedPairings,
            deletedOrphans,
            purgedProvisioningTokens);

        if (deletedBlobs > 0 || expiredUploads > 0 || purgedUploads > 0 ||
            expiredPairings > 0 || purgedPairings > 0 || deletedOrphans > 0 ||
            purgedProvisioningTokens > 0)
        {
            _logger.LogInformation(
                "Storage cleanup removed {Blobs} ephemeral blobs, expired {ExpiredUploads} uploads (purged {PurgedUploads}), expired {ExpiredPairings} pairings (purged {PurgedPairings}), purged {PurgedProvisioningTokens} provisioning tokens, deleted {Orphans} orphan files",
                report.DeletedEphemeralBlobs,
                report.ExpiredUploadSessions,
                report.PurgedUploadSessions,
                report.ExpiredPairingSessions,
                report.PurgedPairingSessions,
                report.PurgedProvisioningTokens,
                report.DeletedOrphanFiles);
        }

        return report;
    }

    private int CleanupOrphanedEphemeralFiles(
        string rootPath,
        HashSet<string> activeEphemeralPaths,
        DateTimeOffset now)
    {
        var ephemeralDir = Path.Combine(rootPath, "ephemeral");
        if (!Directory.Exists(ephemeralDir))
        {
            return 0;
        }

        var graceMinutes = Math.Max(_storageOptions.EphemeralBlobTtlMinutes * 2, 15);
        var orphanCutoffUtc = now.AddMinutes(-graceMinutes).UtcDateTime;
        var deleted = 0;

        try
        {
            foreach (var file in Directory.EnumerateFiles(ephemeralDir, "*", SearchOption.AllDirectories))
            {
                var fullPath = Path.GetFullPath(file);
                if (activeEphemeralPaths.Contains(fullPath))
                {
                    continue;
                }

                try
                {
                    if (File.GetLastWriteTimeUtc(fullPath) <= orphanCutoffUtc)
                    {
                        File.Delete(fullPath);
                        deleted++;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogDebug(ex, "Could not delete orphaned ephemeral file {Path}", fullPath);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not scan ephemeral directory {Path}", ephemeralDir);
        }

        return deleted;
    }

    private void TryDeleteTempTarget(string rootPath, string tempPath)
    {
        if (!AnnouncementService.TryResolvePathWithinRoot(rootPath, tempPath, out var fullPath))
        {
            return;
        }

        try
        {
            if (Directory.Exists(fullPath))
            {
                Directory.Delete(fullPath, recursive: true);
            }
            else if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not delete expired upload temp path {Path}", fullPath);
        }
    }

    private void TryDeleteFile(string fullPath)
    {
        try
        {
            if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not delete expired ephemeral blob file {Path}", fullPath);
        }
    }
}

public sealed class StorageCleanupWorker : BackgroundService
{
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(30);

    private readonly IStorageCleanupService _cleanupService;
    private readonly ILogger<StorageCleanupWorker> _logger;

    public StorageCleanupWorker(
        IStorageCleanupService cleanupService,
        ILogger<StorageCleanupWorker> logger)
    {
        _cleanupService = cleanupService;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(InitialDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        using var timer = new PeriodicTimer(CleanupInterval);
        do
        {
            try
            {
                await _cleanupService.CleanupOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "StorageCleanupWorker iteration failed.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
