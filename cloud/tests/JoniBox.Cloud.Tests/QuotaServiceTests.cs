using JoniBox.Cloud.Web.Data.Entities;
using JoniBox.Cloud.Web.Options;
using JoniBox.Cloud.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace JoniBox.Cloud.Tests;

public sealed class QuotaServiceTests
{
    private const long OneGiB = 1024L * 1024 * 1024;

    [Fact]
    public async Task GetUsage_ComputesUsedReservedAndAvailableAccurately_IgnoringInactiveRecords()
    {
        using var fixture = new SqliteDbFixture();
        await using var db = fixture.CreateContext();

        var household = new Household { Name = "Haushalt A", StorageQuotaBytes = StorageOptions.DefaultQuota5GiB };
        var otherHousehold = new Household { Name = "Haushalt B", StorageQuotaBytes = StorageOptions.DefaultQuota5GiB };
        db.Households.AddRange(household, otherHousehold);

        // Used albums
        db.Albums.AddRange(
            new Album { Household = household, FolderSlug = "a1", Title = "A1", TotalBytes = OneGiB },
            new Album { Household = household, FolderSlug = "a2", Title = "A2", TotalBytes = 500 * 1024 * 1024L },
            new Album { Household = otherHousehold, FolderSlug = "b1", Title = "B1", TotalBytes = 3 * OneGiB });

        // Active vs inactive media jobs
        db.MediaJobs.AddRange(
            new MediaJob { Household = household, ProviderId = "ytmusic", Status = MediaJobStatus.Queued, ReservedBytes = 256 * 1024 * 1024L },
            new MediaJob { Household = household, ProviderId = "ard", Status = MediaJobStatus.Running, ReservedBytes = 128 * 1024 * 1024L },
            new MediaJob { Household = household, ProviderId = "ard", Status = MediaJobStatus.Completed, ReservedBytes = 999 * 1024 * 1024L },
            new MediaJob { Household = household, ProviderId = "ard", Status = MediaJobStatus.Failed, ReservedBytes = 999 * 1024 * 1024L });

        // Active vs expired/closed upload sessions
        db.UploadSessions.AddRange(
            new UploadSession
            {
                Household = household,
                TempPath = "/tmp/active",
                Status = UploadSessionStatus.Open,
                TotalExpectedBytes = 128 * 1024 * 1024L,
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
            },
            new UploadSession
            {
                Household = household,
                TempPath = "/tmp/expired",
                Status = UploadSessionStatus.Open,
                TotalExpectedBytes = OneGiB,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1)
            },
            new UploadSession
            {
                Household = household,
                TempPath = "/tmp/cancelled",
                Status = UploadSessionStatus.Cancelled,
                TotalExpectedBytes = OneGiB,
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
            });

        await db.SaveChangesAsync();

        var quota = new QuotaService(db, NullLogger<QuotaService>.Instance);
        var snapshot = await quota.GetUsageAsync(household.Id);

        var expectedUsed = OneGiB + 500 * 1024 * 1024L;
        var expectedReserved = (256 + 128 + 128) * 1024 * 1024L;

        Assert.Equal(StorageOptions.DefaultQuota5GiB, snapshot.QuotaBytes);
        Assert.Equal(expectedUsed, snapshot.UsedBytes);
        Assert.Equal(expectedReserved, snapshot.ReservedBytes);
        Assert.Equal(StorageOptions.DefaultQuota5GiB - expectedUsed - expectedReserved, snapshot.AvailableBytes);
    }

    [Fact]
    public async Task ReserveAndCommit_EnforcesLimitWithGermanErrorAndReleasesReservationOnCommit()
    {
        using var fixture = new SqliteDbFixture();
        await using var db = fixture.CreateContext();

        var household = new Household { Name = "Haushalt", StorageQuotaBytes = OneGiB };
        db.Households.Add(household);
        await db.SaveChangesAsync();

        var quota = new QuotaService(db, NullLogger<QuotaService>.Instance);

        // Reserve 800 MiB for a MediaJob.
        var job = new MediaJob
        {
            HouseholdId = household.Id,
            ProviderId = "ytmusic",
            Status = MediaJobStatus.Queued,
            ReservedBytes = 800 * 1024 * 1024L
        };
        var reserve1 = await quota.ReserveForMediaJobAsync(job);
        Assert.True(reserve1.Succeeded);

        // Attempting to reserve another 300 MiB exceeds the 1 GiB quota.
        var upload = new UploadSession
        {
            HouseholdId = household.Id,
            TempPath = "/tmp/upload-too-big",
            TotalExpectedBytes = 300 * 1024 * 1024L,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
        };
        var reserve2 = await quota.ReserveForUploadSessionAsync(upload);
        Assert.False(reserve2.Succeeded);
        Assert.Contains("Speicherlimit erreicht", reserve2.ErrorMessage);

        // Committing the 800 MiB album while releasing the MediaJob reservation succeeds cleanly.
        var album = new Album
        {
            HouseholdId = household.Id,
            FolderSlug = "hoerspiel-1",
            Title = "Hörspiel 1",
            TotalBytes = 800 * 1024 * 1024L
        };
        var committed = await quota.CommitAlbumAsync(album, releaseMediaJobId: job.Id);
        Assert.True(committed.Succeeded);
        Assert.Equal(800 * 1024 * 1024L, committed.Snapshot.UsedBytes);
        Assert.Equal(0L, committed.Snapshot.ReservedBytes);
    }

    [Fact]
    public async Task ConcurrentReservations_NeverExceedHouseholdQuota()
    {
        using var fixture = new SqliteDbFixture();
        Guid householdId;
        await using (var setupDb = fixture.CreateContext())
        {
            var household = new Household { Name = "Race Test", StorageQuotaBytes = OneGiB };
            setupDb.Households.Add(household);
            await setupDb.SaveChangesAsync();
            householdId = household.Id;
        }

        // Launch 6 parallel upload reservations of 600 MiB each against a 1 GiB limit: strictly 1 must succeed.
        var tasks = Enumerable.Range(0, 6).Select(async index =>
        {
            await using var db = fixture.CreateContext();
            var quota = new QuotaService(db, NullLogger<QuotaService>.Instance);
            var session = new UploadSession
            {
                HouseholdId = householdId,
                TempPath = $"/tmp/race-{index}",
                TotalExpectedBytes = 600 * 1024 * 1024L,
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
            };
            return await quota.ReserveForUploadSessionAsync(session);
        });

        var results = await Task.WhenAll(tasks);

        Assert.Equal(1, results.Count(r => r.Succeeded));
        Assert.Equal(5, results.Count(r => !r.Succeeded));
    }

    [Fact]
    public void FormatBytes_FormatsGermanUnits()
    {
        Assert.Equal("512 B", QuotaService.FormatBytes(512));
        Assert.Equal("2,0 KiB", QuotaService.FormatBytes(2048));
        Assert.Equal("150,0 MiB", QuotaService.FormatBytes(150 * 1024 * 1024L));
        Assert.Equal("5,00 GiB", QuotaService.FormatBytes(StorageOptions.DefaultQuota5GiB));
    }
}
