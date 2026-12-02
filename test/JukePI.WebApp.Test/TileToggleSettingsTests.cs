using System.Net;
using JukePI.Shared.Dtos;
using JukePI.WebApp.Auth;
using JukePI.WebApp.Data;
using JukePI.WebApp.Data.Entities;
using JukePI.WebApp.Realtime;
using JukePI.WebApp.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace JukePI.WebApp.Test;

public sealed class TileToggleSettingsTests : IClassFixture<WebAppIntegrationTests.TestWebApplicationFactory>
{
    private readonly WebAppIntegrationTests.TestWebApplicationFactory _factory;

    public TileToggleSettingsTests(WebAppIntegrationTests.TestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task UpdateConfigAsync_PersistsUiTilesEnabledAndQueuesSyncJob()
    {
        using var fixture = new SqliteDbFixture();
        await using var db = fixture.CreateContext();

        var hh = new Household { Name = "Kachel-Haushalt" };
        var device = new Device
        {
            Household = hh,
            Name = "Touch-Box",
            HardwareId = "rpi-tiles-toggle",
            TokenHash = TokenCrypto.Sha256Hex("jb_dev_tiles")
        };
        db.AddRange(hh, device);
        await db.SaveChangesAsync();

        var connMgr = new DeviceConnectionManager(NullLogger<DeviceConnectionManager>.Instance);
        var eventBus = new DeviceEventBus(NullLogger<DeviceEventBus>.Instance);
        var syncQueue = new SyncQueueService(fixture, connMgr, eventBus, NullLogger<SyncQueueService>.Instance);
        var cmdService = new DeviceCommandService(fixture, connMgr, syncQueue, eventBus, NullLogger<DeviceCommandService>.Instance);

        var cfg = DeviceConfigDto.ParseOrDefault(null, device.Name);
        Assert.True(cfg.Ui.TilesEnabled);
        cfg.Ui.TilesEnabled = false;

        var res = await cmdService.UpdateConfigAsync(hh.Id, device.Id, cfg);
        Assert.True(res.Succeeded);
        Assert.True(res.QueuedForSync);

        await using var verifyDb = fixture.CreateContext();
        var updatedDevice = await verifyDb.Devices.AsNoTracking().SingleAsync(d => d.Id == device.Id);
        var persistedCfg = DeviceConfigDto.ParseOrDefault(updatedDevice.DesiredConfigJson, updatedDevice.Name);
        Assert.False(persistedCfg.Ui.TilesEnabled);

        var pending = await syncQueue.GetPendingJobsForDeviceAsync(device.Id);
        var syncConfigJob = Assert.Single(pending, j => j.JobType == SyncJobType.SyncConfig);
        Assert.Contains("\"tiles_enabled\":false", syncConfigJob.PayloadJson);
    }

    [Fact]
    public async Task SettingsPage_RendersTileModeToggleLabel()
    {
        var sub = $"kc|tiles-ui-{Guid.NewGuid():N}";
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var user = new User { AuthSubject = sub, Email = "tiles@test.de", DisplayName = "Mama" };
            var hh = new Household { Name = "Kachel UI Haushalt" };
            var device = new Device
            {
                Household = hh,
                Name = "Wohnzimmer Box",
                HardwareId = $"rpi-tiles-ui-{Guid.NewGuid():N}",
                TokenHash = TokenCrypto.Sha256Hex($"jb_dev_tiles_ui_{Guid.NewGuid():N}")
            };
            db.AddRange(user, hh, device);
            db.HouseholdMembers.Add(new HouseholdMember { Household = hh, User = user, Role = HouseholdRole.Owner });
            await db.SaveChangesAsync();
        }

        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Test-User-Sub", sub);
        client.DefaultRequestHeaders.Add("X-Test-User-Name", "Mama");

        var resp = await client.GetAsync("/settings");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var html = await resp.Content.ReadAsStringAsync();
        Assert.Contains(DeviceSettingsUiStrings.TilesEnabledSwitchLabel, html);
    }

    [Theory]
    [InlineData("/settings", "Lautstärke")]
    [InlineData("/settings/backgrounds", "Hintergrundbilder")]
    [InlineData("/settings/device", "Software-Update")]
    [InlineData("/settings/household", "Cloud-Speicher")]
    [InlineData("/settings/importer", "API-Tokens")]
    [InlineData("/settings/backup", "Backup exportieren")]
    public async Task SettingsSubpages_RenderVerticalNavigationAndExpectedSection(string route, string expectedSectionMarker)
    {
        var sub = $"kc|subpage-{Guid.NewGuid():N}";
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var user = new User { AuthSubject = sub, Email = $"sub-{Guid.NewGuid():N}@test.de", DisplayName = "Mama" };
            var hh = new Household { Name = "Nav Haushalt" };
            var device = new Device
            {
                Household = hh,
                Name = "Kinderzimmer",
                HardwareId = $"rpi-sub-{Guid.NewGuid():N}",
                TokenHash = TokenCrypto.Sha256Hex($"jb_dev_sub_{Guid.NewGuid():N}")
            };
            db.AddRange(user, hh, device);
            db.HouseholdMembers.Add(new HouseholdMember { Household = hh, User = user, Role = HouseholdRole.Owner });
            await db.SaveChangesAsync();
        }

        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Test-User-Sub", sub);
        client.DefaultRequestHeaders.Add("X-Test-User-Name", "Mama");

        var resp = await client.GetAsync(route);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var html = WebUtility.HtmlDecode(await resp.Content.ReadAsStringAsync());

        // Every settings subpage renders the left vertical navigation menu
        Assert.Contains(DeviceSettingsUiStrings.NavBoxSettings, html);
        Assert.Contains(DeviceSettingsUiStrings.NavBackgrounds, html);
        Assert.Contains(DeviceSettingsUiStrings.NavDevice, html);
        Assert.Contains(DeviceSettingsUiStrings.NavHousehold, html);
        Assert.Contains(DeviceSettingsUiStrings.NavImporter, html);
        Assert.Contains(DeviceSettingsUiStrings.NavBackup, html);
        Assert.Contains(expectedSectionMarker, html);
    }
}
