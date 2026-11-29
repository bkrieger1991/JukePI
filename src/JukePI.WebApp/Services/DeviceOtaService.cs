using JukePI.WebApp.Data;
using JukePI.WebApp.Data.Entities;
using JukePI.WebApp.Realtime;
using Microsoft.EntityFrameworkCore;

namespace JukePI.WebApp.Services;

public sealed record DeviceOtaStatusDto(
    Guid DeviceId,
    string DeviceName,
    bool DeviceIsOnline,
    string CurrentVersion,
    string InstalledBundleSha256,
    bool BundleAvailable,
    string TargetVersion,
    string TargetSha256,
    long BundleSizeBytes,
    DateTimeOffset? BundleBuiltAtUtc,
    bool UpdateAvailable,
    bool IsNewerBuildSameVersion,
    Guid? ActiveJobId,
    SyncJobStatus? ActiveJobStatus,
    int ActiveJobProgressPercent,
    DateTimeOffset? LastCompletedAt,
    DateTimeOffset? LastFailedAt,
    string? LastError,
    int OutdatedDeviceCountInHousehold);

public sealed record OtaActionResult(
    bool Succeeded,
    string Message,
    Guid? JobId = null,
    int AffectedDevices = 0);

public interface IDeviceOtaService
{
    Task<DeviceOtaStatusDto?> GetDeviceOtaStatusAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default);

    Task<OtaActionResult> StartOtaUpdateAsync(
        Guid householdId,
        Guid deviceId,
        bool force = false,
        CancellationToken cancellationToken = default);

    Task<OtaActionResult> StartOtaUpdateForAllOutdatedAsync(
        Guid householdId,
        CancellationToken cancellationToken = default);

    Task<bool> CancelPendingOtaUpdateAsync(
        Guid householdId,
        Guid deviceId,
        Guid jobId,
        CancellationToken cancellationToken = default);
}

public sealed class DeviceOtaService : IDeviceOtaService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IPiBundleProvider _bundleProvider;
    private readonly ISyncQueueService _syncQueue;
    private readonly IDeviceEventBus _eventBus;
    private readonly ILogger<DeviceOtaService> _logger;

    public DeviceOtaService(
        IDbContextFactory<AppDbContext> dbFactory,
        IPiBundleProvider bundleProvider,
        ISyncQueueService syncQueue,
        IDeviceEventBus eventBus,
        ILogger<DeviceOtaService> logger)
    {
        _dbFactory = dbFactory;
        _bundleProvider = bundleProvider;
        _syncQueue = syncQueue;
        _eventBus = eventBus;
        _logger = logger;
    }

    public async Task<DeviceOtaStatusDto?> GetDeviceOtaStatusAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var devices = await db.Devices
            .AsNoTracking()
            .Where(d => d.HouseholdId == householdId)
            .ToListAsync(cancellationToken);

        var device = devices.FirstOrDefault(d => d.Id == deviceId);
        if (device is null)
        {
            return null;
        }

        var bundle = _bundleProvider.GetBundleInfo();
        var otaJobs = await db.SyncJobs
            .AsNoTracking()
            .Where(j => j.DeviceId == deviceId && j.JobType == SyncJobType.OtaUpdate)
            .ToListAsync(cancellationToken);

        var orderedJobs = otaJobs
            .OrderByDescending(j => j.UpdatedAt)
            .ThenByDescending(j => j.CreatedAt)
            .ToList();

        var activeJob = orderedJobs.FirstOrDefault(j => j.Status is SyncJobStatus.InProgress or SyncJobStatus.Pending);
        var lastCompleted = orderedJobs.FirstOrDefault(j => j.Status == SyncJobStatus.Completed);
        var latestJob = orderedJobs.FirstOrDefault();

        var (updateAvailable, newerBuildSameVersion) = EvaluateUpdateAvailability(device, bundle);
        var outdatedCount = bundle is null
            ? 0
            : devices.Count(d => EvaluateUpdateAvailability(d, bundle).UpdateAvailable);

        return new DeviceOtaStatusDto(
            DeviceId: device.Id,
            DeviceName: device.Name,
            DeviceIsOnline: device.IsOnline,
            CurrentVersion: device.SoftwareVersion ?? string.Empty,
            InstalledBundleSha256: device.InstalledBundleSha256 ?? string.Empty,
            BundleAvailable: bundle is not null,
            TargetVersion: bundle?.Version ?? string.Empty,
            TargetSha256: bundle?.Sha256 ?? string.Empty,
            BundleSizeBytes: bundle?.SizeBytes ?? 0L,
            BundleBuiltAtUtc: bundle?.BuiltAtUtc,
            UpdateAvailable: updateAvailable,
            IsNewerBuildSameVersion: newerBuildSameVersion,
            ActiveJobId: activeJob?.Id,
            ActiveJobStatus: activeJob?.Status,
            ActiveJobProgressPercent: activeJob?.ProgressPercent ?? 0,
            LastCompletedAt: lastCompleted?.UpdatedAt,
            LastFailedAt: latestJob?.Status == SyncJobStatus.Failed ? latestJob.UpdatedAt : null,
            LastError: latestJob?.Status == SyncJobStatus.Failed ? latestJob.ErrorMessage : null,
            OutdatedDeviceCountInHousehold: outdatedCount);
    }

    public async Task<OtaActionResult> StartOtaUpdateAsync(
        Guid householdId,
        Guid deviceId,
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        var status = await GetDeviceOtaStatusAsync(householdId, deviceId, cancellationToken);
        if (status is null)
        {
            return new OtaActionResult(false, "JukePI nicht gefunden.");
        }

        var bundle = _bundleProvider.GetBundleInfo();
        if (bundle is null || !File.Exists(bundle.BundlePath))
        {
            return new OtaActionResult(
                false,
                "Aktuell ist kein Update auf dem Server verfügbar.");
        }

        if (status.ActiveJobStatus == SyncJobStatus.InProgress)
        {
            return new OtaActionResult(
                false,
                $"Auf „{status.DeviceName}“ läuft bereits ein Update ({status.ActiveJobProgressPercent} %).",
                JobId: status.ActiveJobId);
        }

        if (!force && !status.UpdateAvailable)
        {
            return new OtaActionResult(
                false,
                $"„{status.DeviceName}“ ist bereits aktuell (v{bundle.Version}). Nutze bei Bedarf „Erneut installieren“.");
        }

        var payload = new
        {
            target_version = bundle.Version,
            sha256 = bundle.Sha256,
            size_bytes = bundle.SizeBytes,
            download_url = "/api/setup/bundle.tar.gz",
            force
        };

        var job = await _syncQueue.EnqueueJobAsync(
            deviceId,
            SyncJobType.OtaUpdate,
            payload,
            albumId: null,
            replacePendingOfSameType: true,
            sendWakeupIfOnline: true,
            cancellationToken: cancellationToken);

        _logger.LogInformation(
            "Enqueued OTA update job {JobId} (target v{TargetVersion}, sha={Sha}, force={Force}) for device {DeviceId} in household {HouseholdId}",
            job.Id,
            bundle.Version,
            bundle.Sha256[..Math.Min(12, bundle.Sha256.Length)],
            force,
            deviceId,
            householdId);

        var message = status.DeviceIsOnline
            ? $"Update auf Version {bundle.Version} für „{status.DeviceName}“ gestartet."
            : $"Update auf Version {bundle.Version} für „{status.DeviceName}“ vorgemerkt – startet automatisch, sobald die Box wieder online ist.";

        return new OtaActionResult(true, message, JobId: job.Id, AffectedDevices: 1);
    }

    public async Task<OtaActionResult> StartOtaUpdateForAllOutdatedAsync(
        Guid householdId,
        CancellationToken cancellationToken = default)
    {
        var bundle = _bundleProvider.GetBundleInfo();
        if (bundle is null || !File.Exists(bundle.BundlePath))
        {
            return new OtaActionResult(
                false,
                "Aktuell ist kein Update auf dem Server verfügbar.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var devices = await db.Devices
            .AsNoTracking()
            .Where(d => d.HouseholdId == householdId)
            .ToListAsync(cancellationToken);

        var started = 0;
        foreach (var device in devices)
        {
            var (updateAvailable, _) = EvaluateUpdateAvailability(device, bundle);
            if (!updateAvailable)
            {
                continue;
            }

            var res = await StartOtaUpdateAsync(householdId, device.Id, force: false, cancellationToken);
            if (res.Succeeded)
            {
                started++;
            }
        }

        if (started == 0)
        {
            return new OtaActionResult(false, "Alle Boxen in diesem Haushalt sind bereits aktuell oder werden schon aktualisiert.");
        }

        return new OtaActionResult(
            true,
            started == 1
                ? $"Update auf Version {bundle.Version} für 1 Box gestartet."
                : $"Update auf Version {bundle.Version} für {started} Boxen gestartet.",
            AffectedDevices: started);
    }

    public async Task<bool> CancelPendingOtaUpdateAsync(
        Guid householdId,
        Guid deviceId,
        Guid jobId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var job = await db.SyncJobs
            .Include(j => j.Device)
            .FirstOrDefaultAsync(
                j => j.Id == jobId &&
                     j.DeviceId == deviceId &&
                     j.Device.HouseholdId == householdId &&
                     j.JobType == SyncJobType.OtaUpdate &&
                     j.Status == SyncJobStatus.Pending,
                cancellationToken);

        if (job is null)
        {
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        job.Status = SyncJobStatus.Cancelled;
        job.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);

        _eventBus.Publish(new SyncJobUpdatedEvent(householdId, deviceId, job.Id, job.Status, now));
        return true;
    }

    public static (bool UpdateAvailable, bool IsNewerBuildSameVersion) EvaluateUpdateAvailability(
        Device device,
        PiBundleInfo? bundle)
    {
        if (bundle is null || string.IsNullOrWhiteSpace(bundle.Sha256))
        {
            return (false, false);
        }

        var cmp = CompareVersions(device.SoftwareVersion, bundle.Version);
        if (cmp < 0)
        {
            return (true, false);
        }

        if (cmp == 0 &&
            !string.IsNullOrWhiteSpace(device.InstalledBundleSha256) &&
            !string.Equals(device.InstalledBundleSha256.Trim(), bundle.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return (true, true);
        }

        return (false, false);
    }

    /// <summary>
    /// Compare two SemVer-like strings (e.g. "3.1.0" vs "v3.2.0" or "3.2.0-rc1").
    /// Returns negative if current &lt; target, 0 if equal, positive if current &gt; target.
    /// </summary>
    public static int CompareVersions(string? current, string? target)
    {
        var hasCurrent = TryParseSemVer(current, out var cur);
        var hasTarget = TryParseSemVer(target, out var tgt);

        if (!hasTarget)
        {
            return 0;
        }

        if (!hasCurrent)
        {
            return -1;
        }

        var maxLen = Math.Max(cur.Parts.Length, tgt.Parts.Length);
        for (var i = 0; i < maxLen; i++)
        {
            var a = i < cur.Parts.Length ? cur.Parts[i] : 0;
            var b = i < tgt.Parts.Length ? tgt.Parts[i] : 0;
            if (a != b)
            {
                return a.CompareTo(b);
            }
        }

        if (string.IsNullOrEmpty(cur.PreRelease) && string.IsNullOrEmpty(tgt.PreRelease))
        {
            return 0;
        }

        // Stable release (empty prerelease) is newer than a prerelease of the same version.
        if (string.IsNullOrEmpty(cur.PreRelease))
        {
            return 1;
        }

        if (string.IsNullOrEmpty(tgt.PreRelease))
        {
            return -1;
        }

        return string.Compare(cur.PreRelease, tgt.PreRelease, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParseSemVer(string? raw, out (int[] Parts, string PreRelease) parsed)
    {
        parsed = (Array.Empty<int>(), string.Empty);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var clean = raw.Trim();
        if (clean.StartsWith('v') || clean.StartsWith('V'))
        {
            clean = clean[1..];
        }

        var plusIdx = clean.IndexOf('+');
        if (plusIdx >= 0)
        {
            clean = clean[..plusIdx];
        }

        var preRelease = string.Empty;
        var dashIdx = clean.IndexOf('-');
        if (dashIdx >= 0)
        {
            preRelease = clean[(dashIdx + 1)..].Trim();
            clean = clean[..dashIdx];
        }

        var rawParts = clean.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (rawParts.Length == 0 || rawParts.Length > 4)
        {
            return false;
        }

        var nums = new int[rawParts.Length];
        for (var i = 0; i < rawParts.Length; i++)
        {
            if (!int.TryParse(rawParts[i], out var num) || num < 0)
            {
                return false;
            }
            nums[i] = num;
        }

        parsed = (nums, preRelease);
        return true;
    }
}
