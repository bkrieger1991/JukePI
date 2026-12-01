using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using JukePI.WebApp.Auth;
using JukePI.WebApp.Data;
using JukePI.WebApp.Data.Entities;
using JukePI.WebApp.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace JukePI.WebApp.Test;

public sealed class PhaseC7ImporterApiTests : IClassFixture<WebAppIntegrationTests.TestWebApplicationFactory>
{
    private readonly WebAppIntegrationTests.TestWebApplicationFactory _factory;

    public PhaseC7ImporterApiTests(WebAppIntegrationTests.TestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task CompanionTokenService_CreatesHashedTokenListsAndRevokesProperly()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var tokenService = scope.ServiceProvider.GetRequiredService<ICompanionTokenService>();

        var user = new User { AuthSubject = $"kc|c7-svc-{Guid.NewGuid():N}", Email = "c7@test.de", DisplayName = "Papa C7" };
        var hh = new Household { Name = "Haushalt C7 Service" };
        db.AddRange(user, hh);
        db.HouseholdMembers.Add(new HouseholdMember { Household = hh, User = user, Role = HouseholdRole.Owner });
        await db.SaveChangesAsync();

        var created = await tokenService.CreateTokenAsync(hh.Id, user.Id, "Wohnzimmer-PC");
        Assert.True(created.Succeeded, created.Message);
        Assert.NotNull(created.RawToken);
        Assert.StartsWith("jb_imp_", created.RawToken);
        Assert.NotNull(created.Token);

        // Verify plaintext token is NEVER stored in DB, only SHA-256 hash
        var stored = await db.CompanionTokens.AsNoTracking().FirstAsync(t => t.Id == created.Token!.Id);
        Assert.NotEqual(created.RawToken, stored.TokenHash);
        Assert.Equal(TokenCrypto.Sha256Hex(created.RawToken!), stored.TokenHash);
        Assert.Null(stored.RevokedAt);

        var list = await tokenService.ListTokensAsync(hh.Id);
        Assert.Single(list);
        Assert.False(list[0].IsRevoked);

        var revoked = await tokenService.RevokeTokenAsync(hh.Id, created.Token!.Id);
        Assert.True(revoked);

        var listAfter = await tokenService.ListTokensAsync(hh.Id);
        Assert.Single(listAfter);
        Assert.True(listAfter[0].IsRevoked);
    }

    [Fact]
    public async Task ImporterApi_MeChunkedUploadCommitQuotaAndTenantIsolation_WorkEndToEnd()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        Guid hhAId;
        Guid devAId;
        string rawTokenA;
        string rawTokenB;
        Guid tokenAId;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var tokenService = scope.ServiceProvider.GetRequiredService<ICompanionTokenService>();

            var userA = new User { AuthSubject = $"kc|c7-a-{Guid.NewGuid():N}", Email = "c7a@test.de", DisplayName = "Mama C7A" };
            var userB = new User { AuthSubject = $"kc|c7-b-{Guid.NewGuid():N}", Email = "c7b@test.de", DisplayName = "Papa C7B" };
            var hhA = new Household { Name = "Familie C7A", StorageQuotaBytes = 400_000 }; // 400 KB for fast quota check
            var hhB = new Household { Name = "Familie C7B" };

            var devA = new Device
            {
                Household = hhA,
                Name = "Kinderzimmer C7",
                HardwareId = "rpi-c7-a",
                TokenHash = TokenCrypto.Sha256Hex($"jb_dev_c7_{Guid.NewGuid():N}"),
                IsOnline = true,
                SoftwareVersion = "3.0.0",
                ReportedStatusJson = """{"last_unknown_tag":"584191175012"}"""
            };

            db.AddRange(userA, userB, hhA, hhB, devA);
            db.HouseholdMembers.AddRange(
                new HouseholdMember { Household = hhA, User = userA, Role = HouseholdRole.Owner },
                new HouseholdMember { Household = hhB, User = userB, Role = HouseholdRole.Owner });
            await db.SaveChangesAsync();

            var createdA = await tokenService.CreateTokenAsync(hhA.Id, userA.Id, "Laptop A");
            var createdB = await tokenService.CreateTokenAsync(hhB.Id, userB.Id, "Laptop B");
            rawTokenA = createdA.RawToken!;
            rawTokenB = createdB.RawToken!;
            tokenAId = createdA.Token!.Id;
            hhAId = hhA.Id;
            devAId = devA.Id;
        }

        // 1. Unauthenticated or wrong prefix token fails with 401
        var unauthResp = await client.GetAsync("/api/importer/me");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);

        using (var wrongPrefixReq = new HttpRequestMessage(HttpMethod.Get, "/api/importer/me"))
        {
            wrongPrefixReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "jb_dev_wrongprefix");
            var wrongResp = await client.SendAsync(wrongPrefixReq);
            Assert.Equal(HttpStatusCode.Unauthorized, wrongResp.StatusCode);
        }

        // 2. GET /api/importer/me returns household name, quota & devices with last_unknown_tag
        using (var meReq = new HttpRequestMessage(HttpMethod.Get, "/api/importer/me"))
        {
            meReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", rawTokenA);
            var meResp = await client.SendAsync(meReq);
            Assert.Equal(HttpStatusCode.OK, meResp.StatusCode);
            using var doc = JsonDocument.Parse(await meResp.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            Assert.True(root.GetProperty("ok").GetBoolean());
            Assert.Equal("Familie C7A", root.GetProperty("household_name").GetString());
            Assert.Equal("Laptop A", root.GetProperty("token_name").GetString());
            Assert.Equal(400_000, root.GetProperty("quota").GetProperty("quota_bytes").GetInt64());
            Assert.Equal(400_000, root.GetProperty("quota").GetProperty("available_bytes").GetInt64());

            var devices = root.GetProperty("devices");
            Assert.Equal(1, devices.GetArrayLength());
            Assert.Equal("Kinderzimmer C7", devices[0].GetProperty("name").GetString());
            Assert.True(devices[0].GetProperty("is_online").GetBoolean());
            Assert.Equal("584191175012", devices[0].GetProperty("last_unknown_tag").GetString());
        }

        // 3. Over-quota init returns 409 Conflict
        using (var overReq = new HttpRequestMessage(HttpMethod.Post, "/api/importer/uploads/init"))
        {
            overReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", rawTokenA);
            overReq.Content = JsonContent.Create(new
            {
                folder_name = "Too Big",
                files = new[] { new { name = "01 - Track.mp3", size = 500_000L, chunk_count = 1 } }
            });
            var overResp = await client.SendAsync(overReq);
            Assert.Equal(HttpStatusCode.Conflict, overResp.StatusCode);
            var body = await overResp.Content.ReadAsStringAsync();
            Assert.Contains("Speicherlimit erreicht", body);
        }

        // 4. Full chunked upload + commit flow for pre-packaged album
        var track1 = Encoding.UTF8.GetBytes("ID3" + new string('A', 2048) + new string('B', 1024));
        var track2 = Encoding.UTF8.GetBytes("ID3" + new string('C', 1500));
        var albumJson = Encoding.UTF8.GetBytes("""{"titel":"Pumuckl Folge 1","interpret":"Ellis Kaut","audiobook":true}""");
        byte[] coverJpeg;
        using (var surf = SKSurface.Create(new SKImageInfo(300, 300)))
        {
            surf.Canvas.Clear(SKColors.DeepSkyBlue);
            using var snap = surf.Snapshot();
            using var enc = snap.Encode(SKEncodedImageFormat.Jpeg, 85);
            coverJpeg = enc.ToArray();
        }

        Guid sessionId;
        using (var initReq = new HttpRequestMessage(HttpMethod.Post, "/api/importer/uploads/init"))
        {
            initReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", rawTokenA);
            initReq.Content = JsonContent.Create(new
            {
                folder_name = "Ellis Kaut - Pumuckl Folge 1",
                files = new[]
                {
                    new { name = "01 - Spuk in der Werkstatt.mp3", size = (long)track1.Length, chunk_count = 2 },
                    new { name = "02 - Das verkaufte Bett.mp3", size = (long)track2.Length, chunk_count = 1 },
                    new { name = "cover.jpg", size = (long)coverJpeg.Length, chunk_count = 1 },
                    new { name = "album.json", size = (long)albumJson.Length, chunk_count = 1 }
                }
            });
            var initResp = await client.SendAsync(initReq);
            Assert.Equal(HttpStatusCode.OK, initResp.StatusCode);
            using var initDoc = JsonDocument.Parse(await initResp.Content.ReadAsStringAsync());
            sessionId = initDoc.RootElement.GetProperty("session_id").GetGuid();
        }

        // Cross-tenant isolation: Household B token cannot upload chunks or commit Household A's session
        using (var stealReq = new HttpRequestMessage(HttpMethod.Put, $"/api/importer/uploads/{sessionId:D}/files/0/chunks/0"))
        {
            stealReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", rawTokenB);
            stealReq.Content = new ByteArrayContent(track1[..1500]);
            var stealResp = await client.SendAsync(stealReq);
            Assert.Equal(HttpStatusCode.NotFound, stealResp.StatusCode);
        }

        await PutImporterChunkAsync(client, rawTokenA, sessionId, 0, 0, track1[..1500]);
        await PutImporterChunkAsync(client, rawTokenA, sessionId, 0, 1, track1[1500..]);
        await PutImporterChunkAsync(client, rawTokenA, sessionId, 1, 0, track2);
        await PutImporterChunkAsync(client, rawTokenA, sessionId, 2, 0, coverJpeg);
        await PutImporterChunkAsync(client, rawTokenA, sessionId, 3, 0, albumJson);

        Guid committedAlbumId;
        using (var commitReq = new HttpRequestMessage(HttpMethod.Post, $"/api/importer/uploads/{sessionId:D}/commit"))
        {
            commitReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", rawTokenA);
            commitReq.Content = JsonContent.Create(new
            {
                title = "Pumuckl Folge 1",
                artist = "Ellis Kaut",
                audiobook = true,
                normalize_replay_gain = false,
                tracks = new[]
                {
                    new { file = "01 - Spuk in der Werkstatt.mp3", title = "Spuk in der Werkstatt", duration = 1234.0 },
                    new { file = "02 - Das verkaufte Bett.mp3", title = "Das verkaufte Bett", duration = 1100.0 }
                },
                target_devices = new[]
                {
                    new { device_id = devAId, tag_id = "584191175012", force_reassign_tag = false }
                }
            });

            var commitResp = await client.SendAsync(commitReq);
            Assert.Equal(HttpStatusCode.OK, commitResp.StatusCode);
            using var commitDoc = JsonDocument.Parse(await commitResp.Content.ReadAsStringAsync());
            Assert.True(commitDoc.RootElement.GetProperty("ok").GetBoolean());
            committedAlbumId = commitDoc.RootElement.GetProperty("album_id").GetGuid();
            Assert.Equal(1, commitDoc.RootElement.GetProperty("assigned_devices").GetInt32());
            Assert.True(commitDoc.RootElement.GetProperty("total_bytes").GetInt64() > 0);
        }

        // Verify album persisted, quota updated, reservation cleared, DeviceAlbum + DownloadAlbum SyncJob created
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var quota = scope.ServiceProvider.GetRequiredService<IQuotaService>();
            var syncQueue = scope.ServiceProvider.GetRequiredService<ISyncQueueService>();

            var album = await db.Albums.AsNoTracking().FirstAsync(a => a.Id == committedAlbumId);
            Assert.Equal("Pumuckl Folge 1", album.Title);
            Assert.Equal("Ellis Kaut", album.Artist);
            Assert.StartsWith("ellis-kaut-pumuckl-folge-1-", album.FolderSlug);
            Assert.EndsWith(committedAlbumId.ToString("N")[^6..], album.FolderSlug);
            Assert.True(album.Audiobook);
            Assert.Contains("01 - Spuk in der Werkstatt.mp3", album.ManifestJson);
            Assert.Contains("cover.jpg", album.ManifestJson);

            var link = await db.DeviceAlbums.AsNoTracking()
                .FirstAsync(da => da.DeviceId == devAId && da.AlbumId == committedAlbumId);
            Assert.Equal("584191175012", link.TagId);

            var jobs = await syncQueue.GetPendingJobsForDeviceAsync(devAId);
            Assert.Contains(jobs, j => j.JobType == SyncJobType.DownloadAlbum && j.AlbumId == committedAlbumId);

            var usage = await quota.GetUsageAsync(hhAId);
            Assert.Equal(0, usage.ReservedBytes);
            Assert.Equal(album.TotalBytes, usage.UsedBytes);
        }

        // 5. DELETE /api/importer/uploads/{sessionId} cancels and frees reserved quota immediately
        using (var initCancelReq = new HttpRequestMessage(HttpMethod.Post, "/api/importer/uploads/init"))
        {
            initCancelReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", rawTokenA);
            initCancelReq.Content = JsonContent.Create(new
            {
                folder_name = "Cancel Importer",
                files = new[] { new { name = "01 - Temp.mp3", size = 20_000L, chunk_count = 1 } }
            });
            var initCancelResp = await client.SendAsync(initCancelReq);
            Assert.Equal(HttpStatusCode.OK, initCancelResp.StatusCode);
            using var doc = JsonDocument.Parse(await initCancelResp.Content.ReadAsStringAsync());
            var cancelId = doc.RootElement.GetProperty("session_id").GetGuid();

            using var delReq = new HttpRequestMessage(HttpMethod.Delete, $"/api/importer/uploads/{cancelId:D}");
            delReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", rawTokenA);
            var delResp = await client.SendAsync(delReq);
            Assert.Equal(HttpStatusCode.OK, delResp.StatusCode);

            using var scope = _factory.Services.CreateScope();
            var quota = scope.ServiceProvider.GetRequiredService<IQuotaService>();
            var usageAfter = await quota.GetUsageAsync(hhAId);
            Assert.Equal(0, usageAfter.ReservedBytes);
        }

        // 6. Revoking token immediately blocks /api/importer/me with 401
        using (var scope = _factory.Services.CreateScope())
        {
            var tokenService = scope.ServiceProvider.GetRequiredService<ICompanionTokenService>();
            await tokenService.RevokeTokenAsync(hhAId, tokenAId);
        }

        using (var revokedReq = new HttpRequestMessage(HttpMethod.Get, "/api/importer/me"))
        {
            revokedReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", rawTokenA);
            var revokedResp = await client.SendAsync(revokedReq);
            Assert.Equal(HttpStatusCode.Unauthorized, revokedResp.StatusCode);
        }
    }

    [Fact]
    public void BuildAlbumFolderSlug_IncludesArtistTitleUmlautsAndRandomHexSuffix()
    {
        var id1 = Guid.Parse("0195a8f2-1234-7000-8000-abcdef123456");
        var id2 = Guid.Parse("0195a8f2-1234-7000-8000-abcdef999999");

        var slug1 = JukePI.WebApp.Media.MediaPackagerService.BuildAlbumFolderSlug("Sabaton", "Legends", id1);
        var slug2 = JukePI.WebApp.Media.MediaPackagerService.BuildAlbumFolderSlug("Sabaton", "Legends", id2);
        Assert.Equal("sabaton-legends-123456", slug1);
        Assert.Equal("sabaton-legends-999999", slug2);
        Assert.NotEqual(slug1, slug2);

        var umlautSlug = JukePI.WebApp.Media.MediaPackagerService.BuildAlbumFolderSlug("Brüder Grimm", "Märchen für Groß & Klein", id1);
        Assert.Equal("brueder-grimm-maerchen-fuer-gross-klein-123456", umlautSlug);

        var unknownArtistSlug = JukePI.WebApp.Media.MediaPackagerService.BuildAlbumFolderSlug("Unbekannter Künstler", "Kinderlieder", id1);
        Assert.Equal("kinderlieder-123456", unknownArtistSlug);

        var radioSlug = JukePI.WebApp.Media.MediaPackagerService.BuildAlbumFolderSlug(null, "Die Maus Radio", id1, isRadio: true);
        Assert.Equal("radio-die-maus-radio-123456", radioSlug);
    }

    [Fact]
    public async Task SettingsPage_RendersImporterApiSectionCleanly()
    {
        var sub = $"kc|c7-ui-{Guid.NewGuid():N}";
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Test-User-Sub", sub);
        client.DefaultRequestHeaders.Add("X-Test-User-Name", "Mama Importer");

        var resp = await client.GetAsync("/settings");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var html = WebUtility.HtmlDecode(await resp.Content.ReadAsStringAsync());
        Assert.Contains("Importer-API", html);
        Assert.DoesNotContain("Desktop-Importer", html);
    }

    private static async Task PutImporterChunkAsync(
        HttpClient client,
        string bearerToken,
        Guid sessionId,
        int fileIndex,
        int chunkIndex,
        byte[] bytes)
    {
        using var req = new HttpRequestMessage(
            HttpMethod.Put,
            $"/api/importer/uploads/{sessionId:D}/files/{fileIndex}/chunks/{chunkIndex}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        req.Content = new ByteArrayContent(bytes);
        var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }
}
