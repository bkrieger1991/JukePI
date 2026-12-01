using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using JukePI.WebApp.Auth;
using JukePI.WebApp.Data;
using JukePI.WebApp.Data.Entities;
using JukePI.WebApp.Media;
using JukePI.WebApp.Realtime;
using JukePI.WebApp.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using JukePI.Shared.Utils;

namespace JukePI.WebApp.Test;

public sealed class PhaseC5LibraryAndSyncTests : IClassFixture<WebAppIntegrationTests.TestWebApplicationFactory>
{
    private readonly WebAppIntegrationTests.TestWebApplicationFactory _factory;

    public PhaseC5LibraryAndSyncTests(WebAppIntegrationTests.TestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Theory]
    [InlineData("04:A2:3B:5C:11:22:33", "584193293077", true)]
    [InlineData("04a23b5c112233", "584193293077", true)]
    [InlineData("04-A2-3B-5C-11-22-33-44-55-66", "584193293077", true)]
    [InlineData("12:34:56:78", "78187493384", true)]
    [InlineData("584193293077", "584193293077", false)]
    [InlineData("TAG_CUSTOM_01", "TAG_CUSTOM_01", false)]
    [InlineData("", "", false)]
    public void NfcUtils_NormalizesHexSerialsMatchingPiAndDesktop(string raw, string expected, bool expectedIsSerial)
    {
        Assert.Equal(expectedIsSerial, NfcUtils.IsNfcToolsSerial(raw));
        Assert.Equal(expected, NfcUtils.NormalizeTagId(raw));
    }

    [Fact]
    public void CoverImageProcessor_CropsRectangularImageTo600x600JpegAndGeneratesFallback()
    {
        // Create an 800x400 rectangular PNG in memory
        using var srcSurface = SKSurface.Create(new SKImageInfo(800, 400));
        srcSurface.Canvas.Clear(SKColors.CornflowerBlue);
        using var srcSnapshot = srcSurface.Snapshot();
        using var srcPng = srcSnapshot.Encode(SKEncodedImageFormat.Png, 100);

        var processed = CoverImageProcessor.ProcessToSquareJpeg(srcPng.ToArray());
        Assert.Equal(600, processed.Width);
        Assert.Equal(600, processed.Height);
        Assert.Equal(64, processed.Sha256Hex.Length);
        Assert.True(processed.JpegBytes.Length > 100);

        using var decoded = SKBitmap.Decode(processed.JpegBytes);
        Assert.NotNull(decoded);
        Assert.Equal(600, decoded!.Width);
        Assert.Equal(600, decoded.Height);

        var fallback = CoverImageProcessor.GenerateFallbackCover("Pumuckl", "BR", isRadio: false);
        Assert.Equal(600, fallback.Width);
        Assert.Equal(600, fallback.Height);
        Assert.True(fallback.JpegBytes.Length > 100);
    }

    [Fact]
    public async Task LibraryMultiBoxSync_ManifestRangeDownloadCoverETagDeltaUpdatesAndDeletion_WorkEndToEnd()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var ownerSubA = $"kc|c5-owner-a-{Guid.NewGuid():N}";
        var ownerSubB = $"kc|c5-owner-b-{Guid.NewGuid():N}";
        var devAToken = $"jb_dev_c5_a_{Guid.NewGuid():N}";
        var devBToken = $"jb_dev_c5_b_{Guid.NewGuid():N}";

        Guid hhAId;
        Guid devAId;
        Guid devBId;
        Guid album1Id;
        Guid album2Id;

        var audioPayload = Encoding.UTF8.GetBytes("ID3" + new string('X', 2000) + "END-MARKER");

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var userA = new User { AuthSubject = ownerSubA, Email = "c5a@test.de", DisplayName = "Mama C5" };
            var userB = new User { AuthSubject = ownerSubB, Email = "c5b@test.de", DisplayName = "Papa B" };
            var hhA = new Household { Name = "C5 Haushalt A" };
            var hhB = new Household { Name = "C5 Haushalt B" };
            var devA = new Device
            {
                Household = hhA,
                Name = "Kinderzimmer",
                HardwareId = "rpi-c5-a",
                TokenHash = TokenCrypto.Sha256Hex(devAToken)
            };
            var devB = new Device
            {
                Household = hhA,
                Name = "Wohnzimmer",
                HardwareId = "rpi-c5-b",
                TokenHash = TokenCrypto.Sha256Hex(devBToken)
            };
            var album1 = new Album
            {
                Household = hhA,
                FolderSlug = "pumuckl-c5",
                Title = "Pumuckl Folge 1",
                Artist = "BR",
                Audiobook = true,
                TracksJson = "[{\"file\":\"01 - Spuk.mp3\",\"title\":\"Spuk in der Werkstatt\",\"duration\":120}]"
            };
            var album2 = new Album
            {
                Household = hhA,
                FolderSlug = "kinderlieder-c5",
                Title = "Kinderlieder Mix",
                Artist = "Band"
            };

            db.AddRange(userA, userB, hhA, hhB, devA, devB, album1, album2);
            db.HouseholdMembers.AddRange(
                new HouseholdMember { Household = hhA, User = userA, Role = HouseholdRole.Owner },
                new HouseholdMember { Household = hhB, User = userB, Role = HouseholdRole.Owner });
            await db.SaveChangesAsync();

            hhAId = hhA.Id;
            devAId = devA.Id;
            devBId = devB.Id;
            album1Id = album1.Id;
            album2Id = album2.Id;

            // Write audio file + cover to album1 storage directory and rebuild manifest
            var album1Dir = Path.Combine(
                _factory.StorageRootPath,
                LibraryService.GetAlbumRelativeDir(hhAId, album1Id).Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(album1Dir);
            await File.WriteAllBytesAsync(Path.Combine(album1Dir, "01 - Spuk.mp3"), audioPayload);

            var coverImg = CoverImageProcessor.GenerateFallbackCover("Pumuckl", "BR", isRadio: false);
            await File.WriteAllBytesAsync(Path.Combine(album1Dir, "cover.jpg"), coverImg.JpegBytes);

            var libService = scope.ServiceProvider.GetRequiredService<ILibraryService>();
            var manifest = await libService.RebuildAlbumManifestAsync(hhAId, album1Id);
            Assert.Equal(2, manifest.Files.Count);
        }

        // 1. Assign album1 to Device A with 7-byte hex NFC serial (normalizes to 584193293077)
        Guid downloadJobId;
        using (var scope = _factory.Services.CreateScope())
        {
            var libService = scope.ServiceProvider.GetRequiredService<ILibraryService>();
            var assign1 = await libService.AssignAlbumToDeviceAsync(hhAId, album1Id, devAId, "04:A2:3B:5C:11:22:33");
            Assert.True(assign1.Succeeded);

            // Assigning album2 to the same NFC tag on Device A without forceReassign must detect duplicate conflict!
            var conflict = await libService.AssignAlbumToDeviceAsync(hhAId, album2Id, devAId, "584193293077", forceReassignTag: false);
            Assert.False(conflict.Succeeded);
            Assert.True(conflict.HasTagConflict);
            Assert.Equal(album1Id, conflict.ConflictingAlbumId);

            // Force-reassign clears album1's tag and assigns tag to album2
            var forced = await libService.AssignAlbumToDeviceAsync(hhAId, album2Id, devAId, "584193293077", forceReassignTag: true);
            Assert.True(forced.Succeeded);

            var syncQueue = scope.ServiceProvider.GetRequiredService<ISyncQueueService>();
            var pendingJobs = await syncQueue.GetPendingJobsForDeviceAsync(devAId);
            downloadJobId = pendingJobs.First(j => j.JobType == SyncJobType.DownloadAlbum && j.AlbumId == album1Id).Id;
        }

        // 2. Device A fetches manifest for DownloadAlbum job
        string fileUrl;
        using (var manifestReq = new HttpRequestMessage(HttpMethod.Get, $"/api/device/sync/jobs/{downloadJobId:D}/manifest"))
        {
            manifestReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", devAToken);
            var resp = await client.SendAsync(manifestReq);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.Equal("pumuckl-c5", doc.RootElement.GetProperty("folder_slug").GetString());
            Assert.Equal("Pumuckl Folge 1", doc.RootElement.GetProperty("album_json").GetProperty("titel").GetString());
            var files = doc.RootElement.GetProperty("files");
            Assert.Equal(2, files.GetArrayLength());
            var audioFile = files.EnumerateArray().First(f => f.GetProperty("name").GetString() == "01 - Spuk.mp3");
            fileUrl = audioFile.GetProperty("url").GetString()!;
            Assert.Equal(audioPayload.Length, audioFile.GetProperty("size").GetInt64());
        }

        // 3. Device A downloads a partial byte range (HTTP 206 Partial Content!)
        using (var rangeReq = new HttpRequestMessage(HttpMethod.Get, fileUrl))
        {
            rangeReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", devAToken);
            rangeReq.Headers.Range = new RangeHeaderValue(500, 999);
            var rangeResp = await client.SendAsync(rangeReq);
            Assert.Equal(HttpStatusCode.PartialContent, rangeResp.StatusCode);
            var slice = await rangeResp.Content.ReadAsByteArrayAsync();
            Assert.Equal(500, slice.Length);
            Assert.Equal(audioPayload[500..1000], slice);
        }

        // 4. Device B is NOT assigned to album1 -> GET /api/device/files/... must return 404!
        using (var unauthorizedFileReq = new HttpRequestMessage(HttpMethod.Get, fileUrl))
        {
            unauthorizedFileReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", devBToken);
            var resp = await client.SendAsync(unauthorizedFileReq);
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        }

        // 5. Cover endpoint: ETag + 304 NotModified + Household isolation
        string etag;
        using (var coverReq = new HttpRequestMessage(HttpMethod.Get, $"/api/media/covers/{album1Id:D}"))
        {
            coverReq.Headers.Add("X-Test-User-Sub", ownerSubA);
            var coverResp = await client.SendAsync(coverReq);
            Assert.Equal(HttpStatusCode.OK, coverResp.StatusCode);
            Assert.Contains("private", coverResp.Headers.CacheControl?.ToString() ?? string.Empty);
            etag = coverResp.Headers.ETag!.ToString();
            Assert.False(string.IsNullOrWhiteSpace(etag));
        }

        using (var cachedReq = new HttpRequestMessage(HttpMethod.Get, $"/api/media/covers/{album1Id:D}"))
        {
            cachedReq.Headers.Add("X-Test-User-Sub", ownerSubA);
            cachedReq.Headers.TryAddWithoutValidation("If-None-Match", etag);
            var cachedResp = await client.SendAsync(cachedReq);
            Assert.Equal(HttpStatusCode.NotModified, cachedResp.StatusCode);
        }

        using (var otherHouseholdCoverReq = new HttpRequestMessage(HttpMethod.Get, $"/api/media/covers/{album1Id:D}"))
        {
            otherHouseholdCoverReq.Headers.Add("X-Test-User-Sub", ownerSubB);
            var deniedResp = await client.SendAsync(otherHouseholdCoverReq);
            Assert.Equal(HttpStatusCode.NotFound, deniedResp.StatusCode);
        }

        // 6. Connect Device A via WebSocket, send SYNC_PROGRESS and SYNC_JOB_RESULT -> updates DeviceAlbum live!
        var wsClient = _factory.Server.CreateWebSocketClient();
        wsClient.ConfigureRequest = r => r.Headers.Authorization = $"Bearer {devAToken}";
        using var ws = await wsClient.ConnectAsync(new Uri(_factory.Server.BaseAddress, "/ws/device"), CancellationToken.None);

        var progressTcs = new TaskCompletionSource<DeviceSyncProgressEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completedTcs = new TaskCompletionSource<SyncJobUpdatedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var eventBus = _factory.Services.GetRequiredService<IDeviceEventBus>();
        using var sub = eventBus.Subscribe(hhAId, ev =>
        {
            if (ev is DeviceSyncProgressEvent pe && pe.JobId == downloadJobId)
            {
                progressTcs.TrySetResult(pe);
            }
            if (ev is SyncJobUpdatedEvent sj && sj.JobId == downloadJobId && sj.Status == SyncJobStatus.Completed)
            {
                completedTcs.TrySetResult(sj);
            }
        });

        await SendJsonAsync(ws, new
        {
            v = 1,
            id = "prog-c5",
            type = "EVENT",
            action = "SYNC_PROGRESS",
            ts = DateTimeOffset.UtcNow,
            payload = new
            {
                job_id = downloadJobId.ToString("D"),
                album_id = album1Id.ToString("D"),
                stage = "downloading",
                current_file = "01 - Spuk.mp3",
                completed_files = 0,
                total_files = 2,
                bytes_downloaded = 1000,
                bytes_total = audioPayload.Length,
                percent = 55
            }
        });

        var progressEvent = await progressTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(55, progressEvent.Percent);

        await SendJsonAsync(ws, new
        {
            v = 1,
            id = "res-c5",
            type = "EVENT",
            action = "SYNC_JOB_RESULT",
            ts = DateTimeOffset.UtcNow,
            payload = new
            {
                job_id = downloadJobId.ToString("D"),
                album_id = album1Id.ToString("D"),
                status = "completed",
                meta_version = 1,
                content_version = 1
            }
        });

        await completedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 7. Delta updates (Metadata + Cover upload) enqueue UpdateMeta & UpdateCover without DownloadAlbum!
        using (var scope = _factory.Services.CreateScope())
        {
            var libService = scope.ServiceProvider.GetRequiredService<ILibraryService>();
            var metaRes = await libService.UpdateAlbumMetadataAsync(
                hhAId,
                album1Id,
                new AlbumMetadataUpdateInput("Pumuckl Folge 1 (Remastered)", "BR Klassik", true));
            Assert.True(metaRes.Succeeded);

            var newCover = CoverImageProcessor.GenerateFallbackCover("Neu", "BR", isRadio: false);
            await using var coverStream = new MemoryStream(newCover.JpegBytes);
            var coverRes = await libService.UpdateAlbumCoverAsync(hhAId, album1Id, coverStream);
            Assert.True(coverRes.Succeeded);

            var syncQueue = scope.ServiceProvider.GetRequiredService<ISyncQueueService>();
            var deltaJobs = await syncQueue.GetPendingJobsForDeviceAsync(devAId);
            Assert.Contains(deltaJobs, j => j.JobType == SyncJobType.UpdateMeta && j.AlbumId == album1Id);
            Assert.Contains(deltaJobs, j => j.JobType == SyncJobType.UpdateCover && j.AlbumId == album1Id);
            Assert.DoesNotContain(deltaJobs, j => j.JobType == SyncJobType.DownloadAlbum && j.AlbumId == album1Id);

            // 8. Delete from Cloud frees 5-GiB quota immediately and enqueues DeleteAlbum for Device A!
            var quota = scope.ServiceProvider.GetRequiredService<IQuotaService>();
            var beforeQuota = await quota.GetUsageAsync(hhAId);
            Assert.True(beforeQuota.UsedBytes > 0);

            var delRes = await libService.DeleteAlbumFromCloudAsync(hhAId, album1Id);
            Assert.True(delRes.Succeeded);

            var afterQuota = await quota.GetUsageAsync(hhAId);
            Assert.Equal(0, afterQuota.UsedBytes);

            var afterJobs = await syncQueue.GetPendingJobsForDeviceAsync(devAId);
            Assert.Contains(afterJobs, j => j.JobType == SyncJobType.DeleteAlbum && j.PayloadJson.Contains(album1Id.ToString("D")));
        }

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
    }

    [Fact]
    public async Task LibraryPageAndWebNfcScript_RenderCleanlyWithAlbumsAndFilters()
    {
        var sub = $"kc|c5-ui-{Guid.NewGuid():N}";
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var user = new User { AuthSubject = sub, Email = "lib@test.de", DisplayName = "Mama Lib" };
            var hh = new Household { Name = "Mediathek Haushalt" };
            var dev = new Device
            {
                Household = hh,
                Name = "Kinderzimmer Box",
                HardwareId = "rpi-c5-ui",
                TokenHash = TokenCrypto.Sha256Hex($"jb_dev_c5_ui_{Guid.NewGuid():N}"),
                IsOnline = true,
                ReportedStatusJson = "{\"last_unknown_tag\":\"584191175012\"}"
            };
            var album = new Album
            {
                Household = hh,
                FolderSlug = "benjamin-bluemchen",
                Title = "Benjamin Blümchen im Zoo",
                Artist = "Kiddinx",
                Audiobook = true,
                TotalBytes = 12_500_000
            };
            db.AddRange(user, hh, dev, album);
            db.HouseholdMembers.Add(new HouseholdMember { Household = hh, User = user, Role = HouseholdRole.Owner });
            db.DeviceAlbums.Add(new DeviceAlbum
            {
                Device = dev,
                Album = album,
                TagId = "584191175012",
                SyncStatus = DeviceAlbumSyncStatus.Synced,
                SyncProgressPercent = 100
            });
            await db.SaveChangesAsync();
        }

        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Test-User-Sub", sub);
        client.DefaultRequestHeaders.Add("X-Test-User-Name", "Mama Lib");

        var resp = await client.GetAsync("/library");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var html = WebUtility.HtmlDecode(await resp.Content.ReadAsStringAsync());
        Assert.Contains("Mediathek", html);
        Assert.Contains("Benjamin Blümchen im Zoo", html);
        Assert.Contains("Auf dieser Box", html);
        Assert.Contains("Ohne Kachel", html);
        Assert.Contains("Hörbücher", html);
        Assert.Contains("Synchronisiert", html);
        Assert.Contains("584191175012", html);

        var jsResp = await client.GetAsync("/js/webNfc.js");
        Assert.Equal(HttpStatusCode.OK, jsResp.StatusCode);
        var jsBody = await jsResp.Content.ReadAsStringAsync();
        Assert.Contains("NDEFReader", jsBody);
        Assert.Contains("startScan", jsBody);
    }

    private static async Task SendJsonAsync(WebSocket ws, object payload)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
    }
}
