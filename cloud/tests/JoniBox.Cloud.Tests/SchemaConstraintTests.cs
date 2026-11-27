using JoniBox.Cloud.Web.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace JoniBox.Cloud.Tests;

public sealed class SchemaConstraintTests
{
    [Fact]
    public async Task DeviceAlbum_PartialUniqueIndex_AllowsMultipleEmptyTagIdsOnSameDevice()
    {
        using var fixture = new SqliteDbFixture();
        await using var db = fixture.CreateContext();

        var household = new Household { Name = "Familie Test" };
        var device = new Device { Household = household, Name = "Kinderzimmer", TokenHash = "hash-1" };
        var album1 = new Album { Household = household, FolderSlug = "album-1", Title = "Album 1" };
        var album2 = new Album { Household = household, FolderSlug = "album-2", Title = "Album 2" };

        db.AddRange(household, device, album1, album2);
        db.DeviceAlbums.AddRange(
            new DeviceAlbum { Device = device, Album = album1, TagId = string.Empty },
            new DeviceAlbum { Device = device, Album = album2, TagId = string.Empty });

        await db.SaveChangesAsync();

        var count = await db.DeviceAlbums.CountAsync(da => da.DeviceId == device.Id);
        Assert.Equal(2, count);
    }

    [Fact]
    public async Task DeviceAlbum_PartialUniqueIndex_RejectsDuplicateNonEmptyTagIdOnSameDevice()
    {
        using var fixture = new SqliteDbFixture();
        await using var db = fixture.CreateContext();

        var household = new Household { Name = "Familie Test" };
        var device = new Device { Household = household, Name = "Kinderzimmer", TokenHash = "hash-2" };
        var album1 = new Album { Household = household, FolderSlug = "album-1", Title = "Album 1" };
        var album2 = new Album { Household = household, FolderSlug = "album-2", Title = "Album 2" };

        db.AddRange(household, device, album1, album2);
        db.DeviceAlbums.AddRange(
            new DeviceAlbum { Device = device, Album = album1, TagId = "1234567890" },
            new DeviceAlbum { Device = device, Album = album2, TagId = "1234567890" });

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task DeviceAlbum_PartialUniqueIndex_AllowsSameTagIdOnDifferentDevices()
    {
        using var fixture = new SqliteDbFixture();
        await using var db = fixture.CreateContext();

        var household = new Household { Name = "Familie Test" };
        var device1 = new Device { Household = household, Name = "Box 1", TokenHash = "hash-a" };
        var device2 = new Device { Household = household, Name = "Box 2", TokenHash = "hash-b" };
        var album = new Album { Household = household, FolderSlug = "album-1", Title = "Album 1" };

        db.AddRange(household, device1, device2, album);
        db.DeviceAlbums.AddRange(
            new DeviceAlbum { Device = device1, Album = album, TagId = "9876543210" },
            new DeviceAlbum { Device = device2, Album = album, TagId = "9876543210" });

        await db.SaveChangesAsync();

        Assert.Equal(2, await db.DeviceAlbums.CountAsync());
    }

    [Fact]
    public async Task PairingSession_PartialUniqueIndex_AllowsReuseAfterExpiryButNotWhilePending()
    {
        using var fixture = new SqliteDbFixture();
        await using var db = fixture.CreateContext();

        var expired = new PairingSession
        {
            Code = "482917",
            HardwareId = "rpi-1",
            PollSecretHash = "sec-1",
            Status = PairingSessionStatus.Expired,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-5)
        };
        var pending1 = new PairingSession
        {
            Code = "482917",
            HardwareId = "rpi-2",
            PollSecretHash = "sec-2",
            Status = PairingSessionStatus.Pending,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10)
        };

        db.PairingSessions.AddRange(expired, pending1);
        await db.SaveChangesAsync();

        db.PairingSessions.Add(new PairingSession
        {
            Code = "482917",
            HardwareId = "rpi-3",
            PollSecretHash = "sec-3",
            Status = PairingSessionStatus.Pending,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10)
        });

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task CompanionToken_TokenHash_MustBeUnique()
    {
        using var fixture = new SqliteDbFixture();
        await using var db = fixture.CreateContext();

        var household = new Household { Name = "Familie Test" };
        db.Households.Add(household);
        db.CompanionTokens.AddRange(
            new CompanionToken { Household = household, Name = "PC Wohnzimmer", TokenHash = "dup-hash" },
            new CompanionToken { Household = household, Name = "Laptop", TokenHash = "dup-hash" });

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }
}
