using System.Collections.Concurrent;
using System.Globalization;
using JoniBox.Cloud.Web.Data;
using JoniBox.Cloud.Web.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace JoniBox.Cloud.Web.Services;

public sealed record QuotaSnapshot(
    Guid HouseholdId,
    long QuotaBytes,
    long UsedBytes,
    long ReservedBytes,
    long AvailableBytes)
{
    public double UsedPercent =>
        QuotaBytes <= 0
            ? 100.0
            : Math.Clamp((double)(UsedBytes + ReservedBytes) / QuotaBytes * 100.0, 0.0, 100.0);
}

public sealed record QuotaCheckResult(
    bool Allowed,
    QuotaSnapshot Snapshot,
    string? ErrorMessage = null);

public sealed record QuotaReservationResult<T>(
    bool Succeeded,
    T? Entity,
    QuotaSnapshot Snapshot,
    string? ErrorMessage = null);

public interface IQuotaService
{
    Task<QuotaSnapshot> GetUsageAsync(Guid householdId, CancellationToken cancellationToken = default);

    Task<QuotaCheckResult> CheckAvailableAsync(
        Guid householdId,
        long requestedBytes,
        CancellationToken cancellationToken = default);

    Task<QuotaReservationResult<MediaJob>> ReserveForMediaJobAsync(
        MediaJob mediaJob,
        CancellationToken cancellationToken = default);

    Task<QuotaReservationResult<UploadSession>> ReserveForUploadSessionAsync(
        UploadSession uploadSession,
        CancellationToken cancellationToken = default);

    Task<QuotaReservationResult<Album>> CommitAlbumAsync(
        Album album,
        Guid? releaseMediaJobId = null,
        Guid? releaseUploadSessionId = null,
        CancellationToken cancellationToken = default);
}

public sealed class QuotaService : IQuotaService
{
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> HouseholdLocks = new();
    private static readonly CultureInfo GermanCulture = CultureInfo.GetCultureInfo("de-DE");

    private readonly AppDbContext _db;
    private readonly ILogger<QuotaService> _logger;

    public QuotaService(AppDbContext db, ILogger<QuotaService> logger)
    {
        _db = db;
        _logger = logger;
    }

    public async Task<QuotaSnapshot> GetUsageAsync(Guid householdId, CancellationToken cancellationToken = default)
    {
        return await ComputeSnapshotAsync(householdId, excludeMediaJobId: null, excludeUploadSessionId: null, cancellationToken);
    }

    public async Task<QuotaCheckResult> CheckAvailableAsync(
        Guid householdId,
        long requestedBytes,
        CancellationToken cancellationToken = default)
    {
        if (requestedBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(requestedBytes), "Requested bytes cannot be negative.");
        }

        var snapshot = await ComputeSnapshotAsync(householdId, null, null, cancellationToken);
        if (requestedBytes <= snapshot.AvailableBytes)
        {
            return new QuotaCheckResult(true, snapshot);
        }

        return new QuotaCheckResult(false, snapshot, BuildExceededMessage(requestedBytes, snapshot));
    }

    public async Task<QuotaReservationResult<MediaJob>> ReserveForMediaJobAsync(
        MediaJob mediaJob,
        CancellationToken cancellationToken = default)
    {
        if (mediaJob.ReservedBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(mediaJob), "ReservedBytes cannot be negative.");
        }

        return await ExecuteAtomicallyAsync(mediaJob.HouseholdId, async ct =>
        {
            var snapshot = await ComputeSnapshotAsync(mediaJob.HouseholdId, null, null, ct);
            if (mediaJob.ReservedBytes > snapshot.AvailableBytes)
            {
                _logger.LogWarning(
                    "Quota exceeded for household {HouseholdId} when reserving media job ({RequestedBytes} requested, {AvailableBytes} available)",
                    mediaJob.HouseholdId,
                    mediaJob.ReservedBytes,
                    snapshot.AvailableBytes);

                return new QuotaReservationResult<MediaJob>(
                    false,
                    null,
                    snapshot,
                    BuildExceededMessage(mediaJob.ReservedBytes, snapshot));
            }

            _db.MediaJobs.Add(mediaJob);
            await _db.SaveChangesAsync(ct);

            var updatedSnapshot = await ComputeSnapshotAsync(mediaJob.HouseholdId, null, null, ct);
            return new QuotaReservationResult<MediaJob>(true, mediaJob, updatedSnapshot);
        }, cancellationToken);
    }

    public async Task<QuotaReservationResult<UploadSession>> ReserveForUploadSessionAsync(
        UploadSession uploadSession,
        CancellationToken cancellationToken = default)
    {
        if (uploadSession.TotalExpectedBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(uploadSession), "TotalExpectedBytes cannot be negative.");
        }

        return await ExecuteAtomicallyAsync(uploadSession.HouseholdId, async ct =>
        {
            var snapshot = await ComputeSnapshotAsync(uploadSession.HouseholdId, null, null, ct);
            if (uploadSession.TotalExpectedBytes > snapshot.AvailableBytes)
            {
                _logger.LogWarning(
                    "Quota exceeded for household {HouseholdId} when initializing upload session ({RequestedBytes} requested, {AvailableBytes} available)",
                    uploadSession.HouseholdId,
                    uploadSession.TotalExpectedBytes,
                    snapshot.AvailableBytes);

                return new QuotaReservationResult<UploadSession>(
                    false,
                    null,
                    snapshot,
                    BuildExceededMessage(uploadSession.TotalExpectedBytes, snapshot));
            }

            _db.UploadSessions.Add(uploadSession);
            await _db.SaveChangesAsync(ct);

            var updatedSnapshot = await ComputeSnapshotAsync(uploadSession.HouseholdId, null, null, ct);
            return new QuotaReservationResult<UploadSession>(true, uploadSession, updatedSnapshot);
        }, cancellationToken);
    }

    public async Task<QuotaReservationResult<Album>> CommitAlbumAsync(
        Album album,
        Guid? releaseMediaJobId = null,
        Guid? releaseUploadSessionId = null,
        CancellationToken cancellationToken = default)
    {
        if (album.TotalBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(album), "TotalBytes cannot be negative.");
        }

        return await ExecuteAtomicallyAsync(album.HouseholdId, async ct =>
        {
            var snapshot = await ComputeSnapshotAsync(
                album.HouseholdId,
                releaseMediaJobId,
                releaseUploadSessionId,
                ct);

            if (album.TotalBytes > snapshot.AvailableBytes)
            {
                return new QuotaReservationResult<Album>(
                    false,
                    null,
                    snapshot,
                    BuildExceededMessage(album.TotalBytes, snapshot));
            }

            _db.Albums.Add(album);

            if (releaseMediaJobId.HasValue)
            {
                var job = await _db.MediaJobs
                    .FirstOrDefaultAsync(
                        j => j.Id == releaseMediaJobId.Value && j.HouseholdId == album.HouseholdId,
                        ct);
                if (job is not null)
                {
                    job.Status = MediaJobStatus.Completed;
                    job.ResultAlbumId = album.Id;
                    job.ReservedBytes = 0;
                    job.UpdatedAt = DateTimeOffset.UtcNow;
                }
            }

            if (releaseUploadSessionId.HasValue)
            {
                var session = await _db.UploadSessions
                    .FirstOrDefaultAsync(
                        u => u.Id == releaseUploadSessionId.Value && u.HouseholdId == album.HouseholdId,
                        ct);
                if (session is not null)
                {
                    session.Status = UploadSessionStatus.Completed;
                }
            }

            await _db.SaveChangesAsync(ct);

            var updatedSnapshot = await ComputeSnapshotAsync(album.HouseholdId, null, null, ct);
            return new QuotaReservationResult<Album>(true, album, updatedSnapshot);
        }, cancellationToken);
    }

    public static string FormatBytes(long bytes)
    {
        const double kib = 1024.0;
        const double mib = kib * 1024.0;
        const double gib = mib * 1024.0;

        if (bytes >= gib)
        {
            return $"{(bytes / gib).ToString("0.00", GermanCulture)} GiB";
        }

        if (bytes >= mib)
        {
            return $"{(bytes / mib).ToString("0.0", GermanCulture)} MiB";
        }

        if (bytes >= kib)
        {
            return $"{(bytes / kib).ToString("0.0", GermanCulture)} KiB";
        }

        return $"{bytes} B";
    }

    private static string BuildExceededMessage(long requestedBytes, QuotaSnapshot snapshot)
    {
        return $"Speicherlimit erreicht: Für diesen Vorgang werden {FormatBytes(requestedBytes)} benötigt, es sind jedoch nur noch {FormatBytes(snapshot.AvailableBytes)} von {FormatBytes(snapshot.QuotaBytes)} frei. Bitte lösche zuerst nicht mehr benötigte Alben aus der Cloud-Mediathek.";
    }

    private async Task<QuotaSnapshot> ComputeSnapshotAsync(
        Guid householdId,
        Guid? excludeMediaJobId,
        Guid? excludeUploadSessionId,
        CancellationToken cancellationToken)
    {
        var household = await _db.Households
            .AsNoTracking()
            .Where(h => h.Id == householdId)
            .Select(h => new { h.Id, h.StorageQuotaBytes })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new KeyNotFoundException($"Household '{householdId}' was not found.");

        var usedBytes = await _db.Albums
            .AsNoTracking()
            .Where(a => a.HouseholdId == householdId)
            .SumAsync(a => (long?)a.TotalBytes, cancellationToken) ?? 0L;

        var activeMediaJobBytes = await _db.MediaJobs
            .AsNoTracking()
            .Where(j => j.HouseholdId == householdId
                && (j.Status == MediaJobStatus.Queued || j.Status == MediaJobStatus.Running)
                && (!excludeMediaJobId.HasValue || j.Id != excludeMediaJobId.Value))
            .SumAsync(j => (long?)j.ReservedBytes, cancellationToken) ?? 0L;

        var now = DateTimeOffset.UtcNow;
        var openUploads = await _db.UploadSessions
            .AsNoTracking()
            .Where(u => u.HouseholdId == householdId
                && u.Status == UploadSessionStatus.Open
                && (!excludeUploadSessionId.HasValue || u.Id != excludeUploadSessionId.Value))
            .Select(u => new { u.TotalExpectedBytes, u.ExpiresAt })
            .ToListAsync(cancellationToken);

        var activeUploadBytes = openUploads
            .Where(u => u.ExpiresAt > now)
            .Sum(u => u.TotalExpectedBytes);

        var reservedBytes = activeMediaJobBytes + activeUploadBytes;
        var availableBytes = Math.Max(0L, household.StorageQuotaBytes - usedBytes - reservedBytes);

        return new QuotaSnapshot(
            householdId,
            household.StorageQuotaBytes,
            usedBytes,
            reservedBytes,
            availableBytes);
    }

    private async Task<TResult> ExecuteAtomicallyAsync<TResult>(
        Guid householdId,
        Func<CancellationToken, Task<TResult>> action,
        CancellationToken cancellationToken)
    {
        var gate = HouseholdLocks.GetOrAdd(householdId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);

        try
        {
            if (_db.Database.CurrentTransaction is not null)
            {
                return await action(cancellationToken);
            }

            await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
            if (_db.Database.IsNpgsql())
            {
                // Row-level lock on the household record ensures cross-instance atomicity in PostgreSQL.
                await _db.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT \"Id\" FROM \"Households\" WHERE \"Id\" = {householdId} FOR UPDATE",
                    cancellationToken);
            }

            var result = await action(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return result;
        }
        finally
        {
            gate.Release();
        }
    }
}
