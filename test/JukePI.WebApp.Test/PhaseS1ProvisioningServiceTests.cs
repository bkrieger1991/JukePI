using JukePI.WebApp.Auth;
using JukePI.WebApp.Data.Entities;
using JukePI.WebApp.Options;
using JukePI.WebApp.Realtime;
using JukePI.WebApp.Services;
using JukePI.WebApp.Workers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace JukePI.WebApp.Test;

public sealed class PhaseS1ProvisioningServiceTests
{
    private static ProvisioningService CreateService(
        SqliteDbFixture fixture,
        IDeviceEventBus? eventBus = null,
        SetupOptions? setupOptions = null,
        CloudOptions? cloudOptions = null)
    {
        return new ProvisioningService(
            fixture,
            Microsoft.Extensions.Options.Options.Create(setupOptions ?? new SetupOptions()),
            Microsoft.Extensions.Options.Options.Create(cloudOptions ?? new CloudOptions { PublicBaseUrl = "https://box.example.com/" }),
            eventBus ?? new DeviceEventBus(NullLogger<DeviceEventBus>.Instance),
            NullLogger<ProvisioningService>.Instance);
    }

    private static async Task<(Household Household, User Owner)> SeedHouseholdAsync(
        SqliteDbFixture fixture,
        string householdName,
        string userDisplayName)
    {
        await using var db = fixture.CreateContext();
        var user = new User
        {
            AuthSubject = $"kc|s1-{Guid.NewGuid():N}",
            Email = $"{Guid.NewGuid():N}@example.de",
            DisplayName = userDisplayName
        };
        var household = new Household { Name = householdName };
        db.AddRange(user, household);
        db.HouseholdMembers.Add(new HouseholdMember
        {
            Household = household,
            User = user,
            Role = HouseholdRole.Owner
        });
        await db.SaveChangesAsync();
        return (household, user);
    }

    [Fact]
    public async Task CreateListRevoke_EnforcesTenantIsolationAndStoresOnlyTokenHash()
    {
        using var fixture = new SqliteDbFixture();
        var (householdA, userA) = await SeedHouseholdAsync(fixture, "Familie A", "Mama A");
        var (householdB, userB) = await SeedHouseholdAsync(fixture, "Familie B", "Papa B");

        var service = CreateService(fixture, setupOptions: new SetupOptions { TokenTtlMinutes = 60 });

        // Non-member cannot create token in household A.
        var unauthorizedCreate = await service.CreateTokenAsync(
            householdA.Id,
            userB.Id,
            "Fremde Box",
            installPiper: true,
            autoReboot: true);
        Assert.False(unauthorizedCreate.Succeeded);
        Assert.Null(unauthorizedCreate.RawToken);

        // Member creates two tokens in household A and one in household B.
        var created1 = await service.CreateTokenAsync(
            householdA.Id,
            userA.Id,
            "Kinderzimmer",
            installPiper: true,
            autoReboot: true);
        Assert.True(created1.Succeeded);
        Assert.NotNull(created1.RawToken);
        Assert.StartsWith(ProvisioningService.TokenPrefix, created1.RawToken);
        Assert.NotNull(created1.Token);
        Assert.Equal("Kinderzimmer", created1.Token.DeviceName);
        Assert.Equal("Mama A", created1.Token.CreatedByName);
        Assert.True(created1.Token.InstallPiper);
        Assert.True(created1.Token.AutoReboot);

        var created2 = await service.CreateTokenAsync(
            householdA.Id,
            userA.Id,
            "Wohnzimmer",
            installPiper: false,
            autoReboot: false);
        Assert.True(created2.Succeeded);
        Assert.NotNull(created2.Token);
        Assert.False(created2.Token.InstallPiper);
        Assert.False(created2.Token.AutoReboot);

        var createdB = await service.CreateTokenAsync(
            householdB.Id,
            userB.Id,
            "Box B",
            installPiper: true,
            autoReboot: true);
        Assert.True(createdB.Succeeded);

        // Verify database stores SHA-256 hash and never the plaintext token.
        await using (var db = fixture.CreateContext())
        {
            var stored = await db.DeviceProvisioningTokens.SingleAsync(t => t.Id == created1.Token.Id);
            Assert.Equal(TokenCrypto.Sha256Hex(created1.RawToken!), stored.TokenHash);
            Assert.NotEqual(created1.RawToken, stored.TokenHash);
        }

        // List active tokens for household A only returns household A's tokens.
        var activeA = await service.ListActiveTokensAsync(householdA.Id);
        Assert.Equal(2, activeA.Count);
        Assert.All(activeA, t => Assert.NotEqual("Box B", t.DeviceName));

        // Cross-tenant revoke fails.
        var crossRevoke = await service.RevokeTokenAsync(householdB.Id, created1.Token.Id);
        Assert.False(crossRevoke);

        // Same-tenant revoke succeeds and removes token from active list.
        var revoked = await service.RevokeTokenAsync(householdA.Id, created1.Token.Id);
        Assert.True(revoked);

        var activeAAfterRevoke = await service.ListActiveTokensAsync(householdA.Id);
        Assert.Single(activeAAfterRevoke);
        Assert.Equal(created2.Token.Id, activeAAfterRevoke[0].Id);
    }

    [Fact]
    public async Task ValidateBundleAuthAndClaim_CreatesDevicePublishesEventAndConsumesToken()
    {
        using var fixture = new SqliteDbFixture();
        var (household, user) = await SeedHouseholdAsync(fixture, "Familie Muster", "Papa Muster");

        var eventBus = new DeviceEventBus(NullLogger<DeviceEventBus>.Instance);
        var receivedEvents = new List<DeviceRealtimeEvent>();
        using var subscription = eventBus.Subscribe(household.Id, ev => receivedEvents.Add(ev));

        var service = CreateService(
            fixture,
            eventBus: eventBus,
            cloudOptions: new CloudOptions { PublicBaseUrl = "https://jukepi.test/" });

        var created = await service.CreateTokenAsync(
            household.Id,
            user.Id,
            "Kinderzimmer",
            installPiper: true,
            autoReboot: true);
        Assert.True(created.Succeeded);
        var rawToken = created.RawToken!;

        // Validate can be called multiple times without consuming the token.
        var validation1 = await service.ValidateTokenAsync(rawToken);
        Assert.True(validation1.IsValid);
        Assert.Null(validation1.ErrorCode);
        Assert.Equal("Kinderzimmer", validation1.DeviceName);
        Assert.Equal("Familie Muster", validation1.HouseholdName);
        Assert.NotNull(validation1.ExpiresAt);

        var validation2 = await service.ValidateTokenAsync(rawToken);
        Assert.True(validation2.IsValid);

        // Bundle auth accepts active provisioning token and rejects garbage.
        Assert.True(await service.IsAuthorizedForBundleAsync(rawToken));
        Assert.False(await service.IsAuthorizedForBundleAsync("jb_prov_nonexistent"));
        Assert.False(await service.IsAuthorizedForBundleAsync("jb_dev_nonexistent"));
        Assert.False(await service.IsAuthorizedForBundleAsync("invalid_prefix_token"));

        // Missing hardwareId fails without consuming the token.
        var badClaim = await service.ClaimTokenAsync(rawToken, "   ", "3.1.0");
        Assert.False(badClaim.Succeeded);
        Assert.Equal("invalid_hardware_id", badClaim.ErrorCode);
        Assert.True((await service.ValidateTokenAsync(rawToken)).IsValid);

        // Valid claim consumes token, creates device, and publishes DevicePairedEvent.
        var claim = await service.ClaimTokenAsync(rawToken, "rpi-10000000a1b2c3d4", "3.1.0");
        Assert.True(claim.Succeeded);
        Assert.Null(claim.ErrorCode);
        Assert.NotNull(claim.DeviceId);
        Assert.Equal("Kinderzimmer", claim.DeviceName);
        Assert.NotNull(claim.DeviceToken);
        Assert.StartsWith(ProvisioningService.DeviceTokenPrefix, claim.DeviceToken);
        Assert.Equal("https://jukepi.test", claim.ServerUrl);

        // DevicePairedEvent published exactly once.
        var pairedEvent = Assert.Single(receivedEvents.OfType<DevicePairedEvent>());
        Assert.Equal(household.Id, pairedEvent.HouseholdId);
        Assert.Equal(claim.DeviceId.Value, pairedEvent.DeviceId);
        Assert.Equal("Kinderzimmer", pairedEvent.DeviceName);

        // Verify persisted Device and consumed token link.
        await using (var db = fixture.CreateContext())
        {
            var device = await db.Devices.SingleAsync(d => d.Id == claim.DeviceId.Value);
            Assert.Equal(household.Id, device.HouseholdId);
            Assert.Equal("Kinderzimmer", device.Name);
            Assert.Equal("rpi-10000000a1b2c3d4", device.HardwareId);
            Assert.Equal("3.1.0", device.SoftwareVersion);
            Assert.Equal(TokenCrypto.Sha256Hex(claim.DeviceToken!), device.TokenHash);

            var tokenRow = await db.DeviceProvisioningTokens.SingleAsync(t => t.Id == created.Token!.Id);
            Assert.NotNull(tokenRow.ConsumedAt);
            Assert.Equal(device.Id, tokenRow.DeviceId);
        }

        // Consumed provisioning token is no longer valid for validate, bundle auth, revoke, or second claim.
        Assert.False((await service.ValidateTokenAsync(rawToken)).IsValid);
        Assert.False(await service.IsAuthorizedForBundleAsync(rawToken));
        Assert.False(await service.RevokeTokenAsync(household.Id, created.Token!.Id));

        // Newly issued device token IS authorized for bundle download.
        Assert.True(await service.IsAuthorizedForBundleAsync(claim.DeviceToken!));

        // Second claim fails with invalid_or_expired_token and creates no duplicate device.
        var secondClaim = await service.ClaimTokenAsync(rawToken, "rpi-other", "3.1.0");
        Assert.False(secondClaim.Succeeded);
        Assert.Equal("invalid_or_expired_token", secondClaim.ErrorCode);
        Assert.Single(receivedEvents.OfType<DevicePairedEvent>());

        await using (var db = fixture.CreateContext())
        {
            Assert.Equal(1, await db.Devices.CountAsync());
        }
    }

    [Fact]
    public async Task ExpiredAndRevokedTokens_FailValidateBundleAuthAndClaim()
    {
        using var fixture = new SqliteDbFixture();
        var (household, user) = await SeedHouseholdAsync(fixture, "Haushalt Test", "Admin");
        var service = CreateService(fixture);

        var createdRevoked = await service.CreateTokenAsync(household.Id, user.Id, "Box Revoked", true, true);
        var createdExpired = await service.CreateTokenAsync(household.Id, user.Id, "Box Expired", true, true);
        Assert.True(createdRevoked.Succeeded);
        Assert.True(createdExpired.Succeeded);

        Assert.True(await service.RevokeTokenAsync(household.Id, createdRevoked.Token!.Id));

        await using (var db = fixture.CreateContext())
        {
            var expiredRow = await db.DeviceProvisioningTokens.SingleAsync(t => t.Id == createdExpired.Token!.Id);
            expiredRow.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-5);
            await db.SaveChangesAsync();
        }

        // Revoked token rejected everywhere.
        var revokedVal = await service.ValidateTokenAsync(createdRevoked.RawToken!);
        Assert.False(revokedVal.IsValid);
        Assert.Equal("invalid_or_expired_token", revokedVal.ErrorCode);
        Assert.False(await service.IsAuthorizedForBundleAsync(createdRevoked.RawToken!));
        var revokedClaim = await service.ClaimTokenAsync(createdRevoked.RawToken!, "rpi-revoked", "3.1.0");
        Assert.False(revokedClaim.Succeeded);
        Assert.Equal("invalid_or_expired_token", revokedClaim.ErrorCode);

        // Expired token rejected everywhere.
        var expiredVal = await service.ValidateTokenAsync(createdExpired.RawToken!);
        Assert.False(expiredVal.IsValid);
        Assert.Equal("invalid_or_expired_token", expiredVal.ErrorCode);
        Assert.False(await service.IsAuthorizedForBundleAsync(createdExpired.RawToken!));
        var expiredClaim = await service.ClaimTokenAsync(createdExpired.RawToken!, "rpi-expired", "3.1.0");
        Assert.False(expiredClaim.Succeeded);
        Assert.Equal("invalid_or_expired_token", expiredClaim.ErrorCode);

        // Active list excludes both revoked and expired tokens.
        var active = await service.ListActiveTokensAsync(household.Id);
        Assert.Empty(active);
    }

    [Fact]
    public async Task ConcurrentClaims_StrictlyOneSucceedsAndCreatesSingleDevice()
    {
        using var fixture = new SqliteDbFixture();
        var (household, user) = await SeedHouseholdAsync(fixture, "Race Haushalt", "Parent");

        var eventBus = new DeviceEventBus(NullLogger<DeviceEventBus>.Instance);
        var pairedCount = 0;
        using var sub = eventBus.Subscribe(household.Id, ev =>
        {
            if (ev is DevicePairedEvent)
            {
                Interlocked.Increment(ref pairedCount);
            }
        });

        var setupService = CreateService(fixture, eventBus: eventBus);
        var created = await setupService.CreateTokenAsync(household.Id, user.Id, "Race Box", true, true);
        Assert.True(created.Succeeded);
        var rawToken = created.RawToken!;

        var tasks = Enumerable.Range(0, 8).Select(async index =>
        {
            var svc = CreateService(fixture, eventBus: eventBus);
            return await svc.ClaimTokenAsync(rawToken, $"rpi-race-{index}", "3.1.0");
        });

        var results = await Task.WhenAll(tasks);

        Assert.Equal(1, results.Count(r => r.Succeeded));
        Assert.Equal(7, results.Count(r => !r.Succeeded && r.ErrorCode == "invalid_or_expired_token"));
        Assert.Equal(1, pairedCount);

        await using var db = fixture.CreateContext();
        Assert.Equal(1, await db.Devices.CountAsync());
    }

    [Fact]
    public async Task MaxActiveTokensLimit_EnforcedPerHouseholdAndIgnoresRevokedOrExpired()
    {
        using var fixture = new SqliteDbFixture();
        var (household, user) = await SeedHouseholdAsync(fixture, "Limit Haushalt", "Parent");

        var service = CreateService(
            fixture,
            setupOptions: new SetupOptions { MaxActiveTokensPerHousehold = 2, TokenTtlMinutes = 2 }); // clamped to 5 min

        var t1 = await service.CreateTokenAsync(household.Id, user.Id, "Box 1", true, true);
        var t2 = await service.CreateTokenAsync(household.Id, user.Id, "Box 2", true, true);
        Assert.True(t1.Succeeded);
        Assert.True(t2.Succeeded);

        // Verify TTL clamping (2 min -> at least 5 min).
        Assert.True(t1.Token!.ExpiresAt >= t1.Token.CreatedAt.AddMinutes(4.9));

        // Third active token is rejected with German message.
        var t3 = await service.CreateTokenAsync(household.Id, user.Id, "Box 3", true, true);
        Assert.False(t3.Succeeded);
        Assert.Contains("2 aktive Installations-Befehle", t3.Message);

        // Revoking one frees a slot.
        Assert.True(await service.RevokeTokenAsync(household.Id, t1.Token.Id));
        var t4 = await service.CreateTokenAsync(household.Id, user.Id, "Box 4", true, true);
        Assert.True(t4.Succeeded);
    }

    [Fact]
    public async Task StorageCleanupService_PurgesOnlyStaleProvisioningTokensPastRetentionWindow()
    {
        using var fixture = new SqliteDbFixture();
        var (household, user) = await SeedHouseholdAsync(fixture, "Cleanup Haushalt", "Parent");
        var now = DateTimeOffset.UtcNow;

        var tempRoot = Path.Combine(Path.GetTempPath(), $"jukepi-s1-cleanup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            await using (var db = fixture.CreateContext())
            {
                db.DeviceProvisioningTokens.AddRange(
                    // Keep: active unexpired token
                    new DeviceProvisioningToken
                    {
                        HouseholdId = household.Id,
                        CreatedByUserId = user.Id,
                        DeviceName = "keep-active",
                        TokenHash = TokenCrypto.Sha256Hex("jb_prov_keep_active"),
                        ExpiresAt = now.AddMinutes(45),
                        CreatedAt = now.AddMinutes(-15)
                    },
                    // Keep: recently expired (within 24h retention)
                    new DeviceProvisioningToken
                    {
                        HouseholdId = household.Id,
                        CreatedByUserId = user.Id,
                        DeviceName = "keep-recent-expired",
                        TokenHash = TokenCrypto.Sha256Hex("jb_prov_keep_recent_expired"),
                        ExpiresAt = now.AddHours(-2),
                        CreatedAt = now.AddHours(-3)
                    },
                    // Keep: recently consumed (within 24h retention)
                    new DeviceProvisioningToken
                    {
                        HouseholdId = household.Id,
                        CreatedByUserId = user.Id,
                        DeviceName = "keep-recent-consumed",
                        TokenHash = TokenCrypto.Sha256Hex("jb_prov_keep_recent_consumed"),
                        ExpiresAt = now.AddMinutes(30),
                        ConsumedAt = now.AddHours(-1),
                        CreatedAt = now.AddHours(-2)
                    },
                    // Keep: recently revoked (within 24h retention)
                    new DeviceProvisioningToken
                    {
                        HouseholdId = household.Id,
                        CreatedByUserId = user.Id,
                        DeviceName = "keep-recent-revoked",
                        TokenHash = TokenCrypto.Sha256Hex("jb_prov_keep_recent_revoked"),
                        ExpiresAt = now.AddMinutes(30),
                        RevokedAt = now.AddHours(-1),
                        CreatedAt = now.AddHours(-2)
                    },
                    // Purge: expired > 24h ago
                    new DeviceProvisioningToken
                    {
                        HouseholdId = household.Id,
                        CreatedByUserId = user.Id,
                        DeviceName = "purge-expired",
                        TokenHash = TokenCrypto.Sha256Hex("jb_prov_purge_expired"),
                        ExpiresAt = now.AddHours(-30),
                        CreatedAt = now.AddHours(-31)
                    },
                    // Purge: consumed > 24h ago
                    new DeviceProvisioningToken
                    {
                        HouseholdId = household.Id,
                        CreatedByUserId = user.Id,
                        DeviceName = "purge-consumed",
                        TokenHash = TokenCrypto.Sha256Hex("jb_prov_purge_consumed"),
                        ExpiresAt = now.AddHours(-20),
                        ConsumedAt = now.AddHours(-26),
                        CreatedAt = now.AddHours(-27)
                    },
                    // Purge: revoked > 24h ago
                    new DeviceProvisioningToken
                    {
                        HouseholdId = household.Id,
                        CreatedByUserId = user.Id,
                        DeviceName = "purge-revoked",
                        TokenHash = TokenCrypto.Sha256Hex("jb_prov_purge_revoked"),
                        ExpiresAt = now.AddHours(1),
                        RevokedAt = now.AddHours(-25),
                        CreatedAt = now.AddHours(-26)
                    });

                await db.SaveChangesAsync();
            }

            var cleanup = new StorageCleanupService(
                fixture,
                Microsoft.Extensions.Options.Options.Create(new StorageOptions { RootPath = tempRoot }),
                NullLogger<StorageCleanupService>.Instance);

            var report = await cleanup.CleanupOnceAsync();

            Assert.Equal(3, report.PurgedProvisioningTokens);

            await using (var db = fixture.CreateContext())
            {
                var remainingNames = await db.DeviceProvisioningTokens
                    .Select(t => t.DeviceName)
                    .ToListAsync();

                Assert.Equal(4, remainingNames.Count);
                Assert.Contains("keep-active", remainingNames);
                Assert.Contains("keep-recent-expired", remainingNames);
                Assert.Contains("keep-recent-consumed", remainingNames);
                Assert.Contains("keep-recent-revoked", remainingNames);
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }
}
