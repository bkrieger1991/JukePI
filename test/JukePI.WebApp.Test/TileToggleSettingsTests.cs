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
    [InlineData("/settings/playback", "Lautstärkeausgleich")]
    [InlineData("/settings/bedtime", "Schlafenszeit aktivieren")]
    [InlineData("/settings/sleep-trainer", "Schlaftrainer")]
    [InlineData("/settings/display", "Anzeige, Sprache & Bedienung")]
    [InlineData("/settings/spotify", "Spotify-Streaming")]
    [InlineData("/settings/backgrounds", "Hintergrundbilder")]
    [InlineData("/settings/rfid", "RFID-Leser")]
    [InlineData("/settings/other", "Webradio")]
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

        // Every settings subpage renders the grouped left vertical navigation menu
        Assert.Contains(DeviceSettingsUiStrings.NavBoxSettings, html);
        Assert.Contains(DeviceSettingsUiStrings.NavGeneralGroup, html);
        Assert.Contains(DeviceSettingsUiStrings.NavPlayback, html);
        Assert.Contains(DeviceSettingsUiStrings.NavBedtime, html);
        Assert.Contains(DeviceSettingsUiStrings.NavDisplay, html);
        Assert.Contains(DeviceSettingsUiStrings.NavRfid, html);
        Assert.Contains(DeviceSettingsUiStrings.NavOther, html);
        Assert.Contains(DeviceSettingsUiStrings.NavBackgrounds, html);
        Assert.Contains(DeviceSettingsUiStrings.NavDevice, html);
        Assert.Contains(DeviceSettingsUiStrings.NavHousehold, html);
        Assert.Contains(DeviceSettingsUiStrings.NavImporter, html);
        Assert.Contains(DeviceSettingsUiStrings.NavBackup, html);
        Assert.Contains(expectedSectionMarker, html);
    }

    [Fact]
    public async Task BoxSettingsPage_RendersRfidCard_AndPersistsRfidConfig()
    {
        var sub = $"kc|rfid-ui-{Guid.NewGuid():N}";
        Guid householdId;
        Guid deviceId;
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var user = new User { AuthSubject = sub, Email = $"rfid-{Guid.NewGuid():N}@test.de", DisplayName = "Mama" };
            var hh = new Household { Name = "RFID UI Haushalt" };
            var device = new Device
            {
                Household = hh,
                Name = "Bastelbox",
                HardwareId = $"rpi-rfid-ui-{Guid.NewGuid():N}",
                TokenHash = TokenCrypto.Sha256Hex($"jb_dev_rfid_ui_{Guid.NewGuid():N}")
            };
            db.Users.Add(user);
            db.Households.Add(hh);
            db.HouseholdMembers.Add(new HouseholdMember { Household = hh, User = user, Role = HouseholdRole.Owner });
            db.Devices.Add(device);
            await db.SaveChangesAsync();
            householdId = hh.Id;
            deviceId = device.Id;
        }

        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Test-User-Sub", sub);
        client.DefaultRequestHeaders.Add("X-Test-User-Name", "Mama");

        var resp = await client.GetAsync("/settings/rfid");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var html = WebUtility.HtmlDecode(await resp.Content.ReadAsStringAsync());
        Assert.Contains(DeviceSettingsUiStrings.RfidCardTitle, html);
        Assert.Contains(DeviceSettingsUiStrings.RfidReaderLabel, html);

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var cmdSvc = scope.ServiceProvider.GetRequiredService<IDeviceCommandService>();
            var dto = new DeviceConfigDto
            {
                Rfid = new RfidConfigDto
                {
                    Reader = "usb-serial",
                    DevicePath = "/dev/ttyUSB0",
                    VendorId = "0x1a86",
                    ProductId = "7523",
                    BaudRate = 115200,
                    UidFormat = "reverse_hex",
                    RemovalTimeoutSeconds = 15
                }
            };
            await cmdSvc.UpdateConfigAsync(householdId, deviceId, dto);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var saved = await db.Devices.AsNoTracking().SingleAsync(d => d.Id == deviceId);
            var parsed = DeviceConfigDto.ParseOrDefault(saved.DesiredConfigJson, saved.Name);
            Assert.Equal("usb-serial", parsed.Rfid.Reader);
            Assert.Equal("/dev/ttyUSB0", parsed.Rfid.DevicePath);
            Assert.Equal("1a86", parsed.Rfid.VendorId);
            Assert.Equal("7523", parsed.Rfid.ProductId);
            Assert.Equal(115200, parsed.Rfid.BaudRate);
            Assert.Equal("reverse_hex", parsed.Rfid.UidFormat);
            Assert.Equal(15.0, parsed.Rfid.RemovalTimeoutSeconds);
        }
    }
}
