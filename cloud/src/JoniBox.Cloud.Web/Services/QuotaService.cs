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

    Task<QuotaReservationResult<UploadSession>> ReserveForUploadSessionAsync(
        UploadSession uploadSession,
        CancellationToken cancellationToken = default);

    Task<QuotaReservationResult<Album>> CommitAlbumAsync(
        Album album,
        Guid? releaseUploadSessionId = null,
        CancellationToken cancellationToken = default);
}

public sealed class QuotaService : IQuotaService
{
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> HouseholdLocks = new();
    private static readonly CultureInfo GermanCulture = CultureInfo.GetCultureInfo("de-DE");

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ILogger<QuotaService> _logger;

    public QuotaService(IDbContextFactory<AppDbContext> dbFactory, ILogger<QuotaService> logger)
    {
        _dbFactory = dbFactory;
        _logger = logger;
    }

    public async Task<QuotaSnapshot> GetUsageAsync(Guid householdId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await ComputeSnapshotAsync(db, householdId, excludeUploadSessionId: null, cancellationToken);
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

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var snapshot = await ComputeSnapshotAsync(db, householdId, excludeUploadSessionId: null, cancellationToken);
        if (requestedBytes <= snapshot.AvailableBytes)
        {
            return new QuotaCheckResult(true, snapshot);
        }

        return new QuotaCheckResult(false, snapshot, BuildExceededMessage(requestedBytes, snapshot));
    }

    public async Task<QuotaReservationResult<UploadSession>> ReserveForUploadSessionAsync(
        UploadSession uploadSession,
        CancellationToken cancellationToken = default)
    {
        if (uploadSession.TotalExpectedBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(uploadSession), "TotalExpectedBytes cannot be negative.");
        }

        return await ExecuteAtomicallyAsync(uploadSession.HouseholdId, async (db, ct) =>
        {
            var snapshot = await ComputeSnapshotAsync(db, uploadSession.HouseholdId, excludeUploadSessionId: null, ct);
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

            db.UploadSessions.Add(uploadSession);
            await db.SaveChangesAsync(ct);

            var updatedSnapshot = await ComputeSnapshotAsync(db, uploadSession.HouseholdId, excludeUploadSessionId: null, ct);
            return new QuotaReservationResult<UploadSession>(true, uploadSession, updatedSnapshot);
        }, cancellationToken);
    }

    public async Task<QuotaReservationResult<Album>> CommitAlbumAsync(
        Album album,
        Guid? releaseUploadSessionId = null,
        CancellationToken cancellationToken = default)
    {
        if (album.TotalBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(album), "TotalBytes cannot be negative.");
        }

        return await ExecuteAtomicallyAsync(album.HouseholdId, async (db, ct) =>
        {
            var snapshot = await ComputeSnapshotAsync(
                db,
                album.HouseholdId,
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

            db.Albums.Add(album);

            if (releaseUploadSessionId.HasValue)
            {
                var session = await db.UploadSessions
                    .FirstOrDefaultAsync(
                        u => u.Id == releaseUploadSessionId.Value && u.HouseholdId == album.HouseholdId,
                        ct);
                if (session is not null)
                {
                    session.Status = UploadSessionStatus.Completed;
                }
            }

            await db.SaveChangesAsync(ct);

            var updatedSnapshot = await ComputeSnapshotAsync(db, album.HouseholdId, excludeUploadSessionId: null, ct);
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

    private static async Task<QuotaSnapshot> ComputeSnapshotAsync(
        AppDbContext db,
        Guid householdId,
        Guid? excludeUploadSessionId,
        CancellationToken cancellationToken)
    {
        var household = await db.Households
            .AsNoTracking()
            .Where(h => h.Id == householdId)
            .Select(h => new { h.Id, h.StorageQuotaBytes })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new KeyNotFoundException($"Household '{householdId}' was not found.");

        var usedBytes = await db.Albums
            .AsNoTracking()
            .Where(a => a.HouseholdId == householdId)
            .SumAsync(a => (long?)a.TotalBytes, cancellationToken) ?? 0L;

        var now = DateTimeOffset.UtcNow;
        var openUploads = await db.UploadSessions
            .AsNoTracking()
            .Where(u => u.HouseholdId == householdId
                && u.Status == UploadSessionStatus.Open
                && (!excludeUploadSessionId.HasValue || u.Id != excludeUploadSessionId.Value))
            .Select(u => new { u.TotalExpectedBytes, u.ExpiresAt })
            .ToListAsync(cancellationToken);

        var reservedBytes = openUploads
            .Where(u => u.ExpiresAt > now)
            .Sum(u => u.TotalExpectedBytes);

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
        Func<AppDbContext, CancellationToken, Task<TResult>> action,
        CancellationToken cancellationToken)
    {
        var gate = HouseholdLocks.GetOrAdd(householdId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);

        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            if (db.Database.IsNpgsql())
            {
                // Row-level lock on the household record ensures cross-instance atomicity in PostgreSQL.
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT \"Id\" FROM \"Households\" WHERE \"Id\" = {householdId} FOR UPDATE",
                    cancellationToken);
            }

            var result = await action(db, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return result;
        }
        finally
        {
            gate.Release();
        }
    }
}
