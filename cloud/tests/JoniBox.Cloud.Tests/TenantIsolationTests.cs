using System.Security.Claims;
using JoniBox.Cloud.Web.Auth;
using JoniBox.Cloud.Web.Data;
using JoniBox.Cloud.Web.Data.Entities;
using JoniBox.Cloud.Web.Options;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace JoniBox.Cloud.Tests;

public sealed class TenantIsolationTests
{
    private sealed class FixedHttpContextAccessor(HttpContext httpContext) : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; } = httpContext;
    }

    private static HouseholdContext CreateHouseholdContext(SqliteDbFixture fixture, ClaimsPrincipal? user)
    {
        var httpContext = new DefaultHttpContext();
        if (user is not null)
        {
            httpContext.User = user;
        }

        var accessor = new FixedHttpContextAccessor(httpContext);
        var provisioning = new UserProvisioningService(
            fixture,
            Microsoft.Extensions.Options.Options.Create(new StorageOptions()),
            NullLogger<UserProvisioningService>.Instance);

        return new HouseholdContext(fixture, provisioning, accessor);
    }

    private static ClaimsPrincipal CreatePrincipal(string sub, string name) =>
        new(new ClaimsIdentity(
        [
            new Claim("sub", sub),
            new Claim("name", name),
            new Claim(ClaimTypes.Email, $"{name.ToLowerInvariant()}@example.com")
        ], "TestAuth"));

    [Fact]
    public async Task HouseholdContext_StrictlyIsolatesDevicesAlbumsAlarmsTokensAndUploadsAcrossTenants()
    {
        using var fixture = new SqliteDbFixture();
        await using var db = fixture.CreateContext();

        var ctxA = CreateHouseholdContext(fixture, CreatePrincipal("kc|family-a", "FamilieA"));
        var ctxB = CreateHouseholdContext(fixture, CreatePrincipal("kc|family-b", "FamilieB"));

        var scopeA = await ctxA.RequireHouseholdAsync();
        var scopeB = await ctxB.RequireHouseholdAsync();
        Assert.NotEqual(scopeA.HouseholdId, scopeB.HouseholdId);

        var deviceA = new Device { HouseholdId = scopeA.HouseholdId, Name = "Box A", TokenHash = "tok-a" };
        var deviceB = new Device { HouseholdId = scopeB.HouseholdId, Name = "Box B", TokenHash = "tok-b" };
        var albumA = new Album { HouseholdId = scopeA.HouseholdId, FolderSlug = "a1", Title = "Album A", TotalBytes = 1000 };
        var albumB = new Album { HouseholdId = scopeB.HouseholdId, FolderSlug = "b1", Title = "Album B", TotalBytes = 2000 };
        var alarmA = new Alarm { Device = deviceA, Time = "07:00", Label = "Aufstehen A" };
        var alarmB = new Alarm { Device = deviceB, Time = "07:30", Label = "Aufstehen B" };
        var tokenA = new CompanionToken { HouseholdId = scopeA.HouseholdId, CreatedByUserId = scopeA.UserId, Name = "Importer A", TokenHash = "imp-a" };
        var tokenB = new CompanionToken { HouseholdId = scopeB.HouseholdId, CreatedByUserId = scopeB.UserId, Name = "Importer B", TokenHash = "imp-b" };
        var uploadA = new UploadSession { HouseholdId = scopeA.HouseholdId, TempPath = "/tmp/a", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) };
        var uploadB = new UploadSession { HouseholdId = scopeB.HouseholdId, TempPath = "/tmp/b", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) };

        db.AddRange(deviceA, deviceB, albumA, albumB, alarmA, alarmB, tokenA, tokenB, uploadA, uploadB);
        await db.SaveChangesAsync();

        // Tenant A can access all its own resources.
        Assert.NotNull(await ctxA.FindOwnedDeviceAsync(deviceA.Id));
        Assert.NotNull(await ctxA.FindOwnedAlbumAsync(albumA.Id));
        Assert.NotNull(await ctxA.FindOwnedAlarmAsync(alarmA.Id));
        Assert.NotNull(await ctxA.FindOwnedCompanionTokenAsync(tokenA.Id));
        Assert.NotNull(await ctxA.FindOwnedUploadSessionAsync(uploadA.Id));

        // Tenant A CANNOT access any resource belonging to Tenant B.
        Assert.Null(await ctxA.FindOwnedDeviceAsync(deviceB.Id));
        Assert.Null(await ctxA.FindOwnedAlbumAsync(albumB.Id));
        Assert.Null(await ctxA.FindOwnedAlarmAsync(alarmB.Id));
        Assert.Null(await ctxA.FindOwnedCompanionTokenAsync(tokenB.Id));
        Assert.Null(await ctxA.FindOwnedUploadSessionAsync(uploadB.Id));

        // Tenant A cannot switch into Tenant B's household.
        Assert.False(await ctxA.SwitchHouseholdAsync(scopeB.HouseholdId));
        Assert.Equal(scopeA.HouseholdId, ctxA.HouseholdId);
    }

    [Fact]
    public async Task HouseholdContext_UnauthenticatedUser_ThrowsUnauthorized()
    {
        using var fixture = new SqliteDbFixture();

        var ctx = CreateHouseholdContext(fixture, user: null);

        Assert.Null(await ctx.ResolveAsync());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => ctx.RequireHouseholdAsync());
    }

    [Fact]
    public async Task HouseholdContext_ConcurrentResolveAndLookups_DoNotTriggerDbContextConcurrencyError()
    {
        using var fixture = new SqliteDbFixture();
        var ctx = CreateHouseholdContext(fixture, CreatePrincipal("kc|concurrent-user", "ParallelParent"));
        var quota = new Web.Services.QuotaService(fixture, NullLogger<Web.Services.QuotaService>.Instance);

        // Simulate MainLayout, DeviceSelector, QuotaBar, and Dashboard initializing simultaneously in one Blazor circuit.
        var resolveTasks = Enumerable.Range(0, 8).Select(_ => ctx.ResolveAsync()).ToArray();
        var scopes = await Task.WhenAll(resolveTasks);

        Assert.All(scopes, s => Assert.NotNull(s));
        var householdId = scopes[0]!.HouseholdId;
        Assert.All(scopes, s => Assert.Equal(householdId, s!.HouseholdId));

        var parallelReads = new Task[]
        {
            quota.GetUsageAsync(householdId),
            quota.GetUsageAsync(householdId),
            ctx.FindOwnedDeviceAsync(Guid.NewGuid()),
            ctx.FindOwnedAlbumAsync(Guid.NewGuid())
        };
        await Task.WhenAll(parallelReads);
    }
}
