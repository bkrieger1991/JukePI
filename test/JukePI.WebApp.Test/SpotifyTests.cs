using System.IO.Compression;
using System.Net;
using System.Text;
using JukePI.Shared.Dtos;
using JukePI.WebApp.Auth;
using JukePI.WebApp.Data;
using JukePI.WebApp.Data.Entities;
using JukePI.WebApp.Media;
using JukePI.WebApp.Options;
using JukePI.WebApp.Realtime;
using JukePI.WebApp.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace JukePI.WebApp.Test;

public sealed class SpotifyTests : IClassFixture<WebAppIntegrationTests.TestWebApplicationFactory>
{
    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private readonly WebAppIntegrationTests.TestWebApplicationFactory _factory;

    public SpotifyTests(WebAppIntegrationTests.TestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task SpotifyMetadataService_ResolvesOEmbedAndRejectsInvalidLinks()
    {
        var handler = new StubHttpMessageHandler(req =>
        {
            if (req.RequestUri?.Host == "open.spotify.com" && req.RequestUri.AbsolutePath == "/oembed")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {
                          "title": "Bibi & Tina – Hits",
                          "thumbnail_url": "https://i.scdn.co/image/ab67616d0000b2731234567890"
                        }
                        """, Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var svc = new SpotifyMetadataService(
            new StubHttpClientFactory(handler),
            Microsoft.Extensions.Options.Options.Create(new SpotifyOptions()),
            NullLogger<SpotifyMetadataService>.Instance);

        var bad = await svc.ResolveAsync("https://open.spotify.com/track/61mWefnWQOLf90gepjOCb3");
        Assert.False(bad.Succeeded);

        var ok = await svc.ResolveAsync("https://open.spotify.com/intl-de/playlist/37i9dQZF1DXcBWIGoYBM5M?si=xyz");
        Assert.True(ok.Succeeded);
        Assert.Equal("spotify:playlist:37i9dQZF1DXcBWIGoYBM5M", ok.SpotifyUri);
        Assert.Equal("Bibi & Tina – Hits", ok.Title);
        Assert.Equal("https://i.scdn.co/image/ab67616d0000b2731234567890", ok.CoverUrl);
    }

    [Fact]
    public async Task CreateSpotifyAlbum_BuildDeviceAlbumJson_AndBackupRoundTrip_WorkWithoutSecrets()
    {
        Guid hhId;
        Guid devId;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var hh = new Household { Name = "Spotify Haushalt" };
            var dev = new Device
            {
                Household = hh,
                Name = "Wohnzimmer",
                HardwareId = $"rpi-sp-{Guid.NewGuid():N}",
                TokenHash = TokenCrypto.Sha256Hex($"jb_dev_sp_{Guid.NewGuid():N}")
            };
            db.AddRange(hh, dev);
            await db.SaveChangesAsync();
            hhId = hh.Id;
            devId = dev.Id;
        }

        Guid createdAlbumId;
        using (var scope = _factory.Services.CreateScope())
        {
            var packager = scope.ServiceProvider.GetRequiredService<IMediaPackagerService>();
            var created = await packager.CreateSpotifyAlbumAsync(
                hhId,
                new CreateSpotifyAlbumRequest(
                    Title: "Benjamin Blümchen",
                    Artist: "Kiddinx",
                    SpotifyUriOrUrl: "https://open.spotify.com/album/3KIlhMEiSYNn8VD7e6yglU?si=abc",
                    TargetDevices: [new TargetDeviceAssignmentInput(devId, "555666777")]));

            Assert.True(created.Succeeded, created.Message);
            Assert.NotNull(created.AlbumId);
            createdAlbumId = created.AlbumId!.Value;
        }

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var album = await db.Albums.Include(a => a.DeviceAlbums).FirstAsync(a => a.Id == createdAlbumId);
            Assert.Equal(AlbumMediaType.Spotify, album.MediaType);
            Assert.Equal("spotify:album:3KIlhMEiSYNn8VD7e6yglU", album.SpotifyUri);
            Assert.True(album.TotalBytes > 0);
            Assert.True(album.TotalBytes < 500_000);

            var link = Assert.Single(album.DeviceAlbums);
            var albumJson = LibraryService.BuildDeviceAlbumJsonElement(album, link);
            Assert.Equal("spotify", albumJson.GetProperty("type").GetString());
            Assert.Equal("spotify:album:3KIlhMEiSYNn8VD7e6yglU", albumJson.GetProperty("spotify_uri").GetString());

            var backupSvc = scope.ServiceProvider.GetRequiredService<IBackupService>();
            var libSvc = scope.ServiceProvider.GetRequiredService<ILibraryService>();

            var exported = await backupSvc.ExportBackupAsync(hhId, deviceId: null);
            Assert.True(exported.Succeeded);
            Assert.NotNull(exported.ZipBytes);
            using (var zipStream = new MemoryStream(exported.ZipBytes!))
            using (var zip = new ZipArchive(zipStream, ZipArchiveMode.Read))
            {
                var albumsEntry = zip.GetEntry("albums.json");
                Assert.NotNull(albumsEntry);
                using var reader = new StreamReader(albumsEntry!.Open(), Encoding.UTF8);
                var albumsJson = await reader.ReadToEndAsync();
                Assert.Contains("\"media_type\": \"spotify\"", albumsJson);
                Assert.Contains("spotify:album:3KIlhMEiSYNn8VD7e6yglU", albumsJson);
            }

            var deleted = await libSvc.DeleteAlbumFromCloudAsync(hhId, createdAlbumId);
            Assert.True(deleted.Succeeded);

            using var ms = new MemoryStream(exported.ZipBytes!);
            var restored = await backupSvc.ImportBackupAsync(hhId, ms, new BackupImportOptions(
                RestoreDeviceConfig: false,
                RestoreAlarms: false,
                RestoreAlbumsAndCovers: true,
                RestoreDeviceAssignmentsAndStats: true));

            Assert.True(restored.Succeeded, restored.Message);

            var restoredAlbum = await db.Albums.AsNoTracking().FirstOrDefaultAsync(a => a.HouseholdId == hhId);
            Assert.NotNull(restoredAlbum);
            Assert.Equal(AlbumMediaType.Spotify, restoredAlbum!.MediaType);
            Assert.Equal("spotify:album:3KIlhMEiSYNn8VD7e6yglU", restoredAlbum.SpotifyUri);
            Assert.Equal("Benjamin Blümchen", restoredAlbum.Title);
        }
    }

    [Fact]
    public async Task SpotifyDeviceCommands_EnforceTenantIsolationAndOfflineChecks()
    {
        using var fixture = new SqliteDbFixture();
        await using var db = fixture.CreateContext();

        var hhA = new Household { Name = "Haushalt A" };
        var hhB = new Household { Name = "Haushalt B" };
        var deviceA = new Device
        {
            Household = hhA,
            Name = "Box A",
            HardwareId = "rpi-sp-cmd",
            TokenHash = TokenCrypto.Sha256Hex("jb_dev_sp_cmd")
        };
        db.AddRange(hhA, hhB, deviceA);
        await db.SaveChangesAsync();

        var connMgr = new DeviceConnectionManager(NullLogger<DeviceConnectionManager>.Instance);
        var eventBus = new DeviceEventBus(NullLogger<DeviceEventBus>.Instance);
        var syncQueue = new SyncQueueService(fixture, connMgr, eventBus, NullLogger<SyncQueueService>.Instance);
        var cmdSvc = new DeviceCommandService(fixture, connMgr, syncQueue, eventBus, NullLogger<DeviceCommandService>.Instance);

        Assert.False((await cmdSvc.StartSpotifyLinkingAsync(hhB.Id, deviceA.Id)).Succeeded);
        Assert.False((await cmdSvc.CancelSpotifyLinkingAsync(hhB.Id, deviceA.Id)).Succeeded);
        Assert.False((await cmdSvc.DisconnectSpotifyAsync(hhB.Id, deviceA.Id)).Succeeded);

        var offlineStart = await cmdSvc.StartSpotifyLinkingAsync(hhA.Id, deviceA.Id, 180);
        Assert.False(offlineStart.Succeeded);
        Assert.Contains("offline", offlineStart.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UploadAndSettingsPages_GateSpotifyBuilderAndRenderSpotifySettings()
    {
        var sub = $"kc|sp-ui-{Guid.NewGuid():N}";
        Guid devId;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var user = new User { AuthSubject = sub, Email = $"sp-{Guid.NewGuid():N}@test.de", DisplayName = "Mama" };
            var hh = new Household { Name = "Spotify UI Haushalt" };
            var dev = new Device
            {
                Household = hh,
                Name = "Spotify Box",
                HardwareId = $"rpi-sp-ui-{Guid.NewGuid():N}",
                TokenHash = TokenCrypto.Sha256Hex($"jb_dev_sp_ui_{Guid.NewGuid():N}"),
                DesiredConfigJson = new DeviceConfigDto { Spotify = new SpotifyConfigDto { Enabled = false } }.ToJson()
            };
            db.AddRange(user, hh, dev);
            db.HouseholdMembers.Add(new HouseholdMember { Household = hh, User = user, Role = HouseholdRole.Owner });
            await db.SaveChangesAsync();
            devId = dev.Id;
        }

        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Test-User-Sub", sub);
        client.DefaultRequestHeaders.Add("X-Test-User-Name", "Mama");

        // When spotify.enabled is false, /upload must NOT render the Spotify tab
        var uploadDisabledHtml = await (await client.GetAsync("/upload")).Content.ReadAsStringAsync();
        Assert.DoesNotContain(SpotifyUiStrings.UploadTabLabel, uploadDisabledHtml);

        // Settings page renders with disabled notice and Zeroconf warning
        var settingsHtml = await (await client.GetAsync("/settings/spotify")).Content.ReadAsStringAsync();
        Assert.Contains(SpotifyUiStrings.EnabledSwitchLabel, settingsHtml);
        Assert.Contains("UDP 5353", settingsHtml);

        // Enable spotify on device -> /upload now renders the Spotify tab
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var dev = await db.Devices.FirstAsync(d => d.Id == devId);
            dev.DesiredConfigJson = new DeviceConfigDto { Spotify = new SpotifyConfigDto { Enabled = true } }.ToJson();
            await db.SaveChangesAsync();
        }

        var uploadEnabledHtml = await (await client.GetAsync("/upload")).Content.ReadAsStringAsync();
        Assert.Contains(SpotifyUiStrings.UploadTabLabel, uploadEnabledHtml);
    }
}
