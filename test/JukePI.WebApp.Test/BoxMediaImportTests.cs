using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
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
using JukePI.Shared.Protocol;

namespace JukePI.WebApp.Test;

public sealed class BoxMediaImportTests : IClassFixture<WebAppIntegrationTests.TestWebApplicationFactory>
{
    private readonly WebAppIntegrationTests.TestWebApplicationFactory _factory;

    public BoxMediaImportTests(WebAppIntegrationTests.TestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task UnpairedBoxRePairedToNewHousehold_ImportsAlbumAudiobookAndRadio_EndToEnd()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var devToken = $"jb_dev_imp_{Guid.NewGuid():N}";
        Guid oldHouseholdId;
        Guid newHouseholdId;
        Guid newDeviceId;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var userOld = new User { AuthSubject = $"kc|old-{Guid.NewGuid():N}", Email = "old@test.de", DisplayName = "Alt" };
            var userNew = new User { AuthSubject = $"kc|new-{Guid.NewGuid():N}", Email = "new@test.de", DisplayName = "Neu" };
            var hhOld = new Household { Name = "Alter Haushalt" };
            var hhNew = new Household { Name = "Neuer Haushalt" };
            var device = new Device
            {
                Household = hhNew,
                Name = "Kinderzimmer Box",
                HardwareId = $"rpi-imp-{Guid.NewGuid():N}",
                TokenHash = TokenCrypto.Sha256Hex(devToken)
            };

            db.AddRange(userOld, userNew, hhOld, hhNew, device);
            db.HouseholdMembers.AddRange(
                new HouseholdMember { Household = hhOld, User = userOld, Role = HouseholdRole.Owner },
                new HouseholdMember { Household = hhNew, User = userNew, Role = HouseholdRole.Owner });
            await db.SaveChangesAsync();

            oldHouseholdId = hhOld.Id;
            newHouseholdId = hhNew.Id;
            newDeviceId = device.Id;
        }

        // 1. Box connects via WebSocket and sends DEVICE_HELLO with 3 local items carrying old household album_ids
        var oldAlbumId1 = Guid.CreateVersion7().ToString("D");
        var oldAlbumId2 = Guid.CreateVersion7().ToString("D");
        var wsClient = _factory.Server.CreateWebSocketClient();
        wsClient.ConfigureRequest = req => req.Headers.Authorization = $"Bearer {devToken}";
        using var ws = await wsClient.ConnectAsync(new Uri("ws://localhost/ws/device"), CancellationToken.None);

        var helloEnvelope = new
        {
            v = 1,
            id = Guid.NewGuid().ToString(),
            type = "EVENT",
            action = DeviceActions.DeviceHello,
            ts = DateTimeOffset.UtcNow,
            payload = new
            {
                software_version = "3.2.0",
                disk_free_bytes = 10_000_000_000L,
                disk_total_bytes = 32_000_000_000L,
                installed_albums = new object[]
                {
                    new
                    {
                        album_id = oldAlbumId1,
                        folder = "kinderhits-alt",
                        titel = "Kinderhits Vol. 1",
                        interpret = "Die Band",
                        media_type = "album",
                        audiobook = false,
                        tag_id = "111222333",
                        track_count = 2,
                        station_count = 0,
                        has_cover = true,
                        total_bytes = 4096
                    },
                    new
                    {
                        album_id = oldAlbumId2,
                        folder = "pumuckl-buch",
                        titel = "Pumuckl Folge 1",
                        interpret = "BR",
                        media_type = "album",
                        audiobook = true,
                        tag_id = "04:A2:3B:5C:11:22:33",
                        track_count = 1,
                        station_count = 0,
                        has_cover = false,
                        total_bytes = 2048,
                        saved_track_index = 0,
                        saved_time_pos = 42.5
                    },
                    new
                    {
                        album_id = "",
                        folder = "radio-maus",
                        titel = "Kinderradio Mix",
                        interpret = "2 Sender",
                        media_type = "radio",
                        audiobook = false,
                        tag_id = "999888777",
                        track_count = 0,
                        station_count = 2,
                        has_cover = false,
                        total_bytes = 0
                    }
                }
            }
        };

        var helloBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(helloEnvelope));
        await ws.SendAsync(helloBytes, WebSocketMessageType.Text, true, CancellationToken.None);

        // Wait for DEVICE_HELLO ACK
        var ackBuf = new byte[4096];
        var ackRes = await ws.ReceiveAsync(ackBuf, CancellationToken.None);
        Assert.Equal(WebSocketMessageType.Text, ackRes.MessageType);

        // 2. Verify tenant isolation & importable media discovery
        using (var scope = _factory.Services.CreateScope())
        {
            var importService = scope.ServiceProvider.GetRequiredService<IDeviceMediaImportService>();

            // Old household must not see new household's device
            var foreignSummary = await importService.GetImportableMediaForDeviceAsync(oldHouseholdId, newDeviceId);
            Assert.Null(foreignSummary);

            var summary = await importService.GetImportableMediaForDeviceAsync(newHouseholdId, newDeviceId);
            Assert.NotNull(summary);
            Assert.Equal(3, summary!.TotalLocalCount);
            Assert.Equal(0, summary.AlreadySyncedCount);
            Assert.Equal(3, summary.ImportableItems.Count);
            Assert.All(summary.ImportableItems, item => Assert.Equal(BoxImportableItemStatus.Available, item.Status));

            // Start importing all 3 items (album, audiobook, radio)
            var startRes = await importService.StartImportFromDeviceAsync(
                newHouseholdId,
                newDeviceId,
                ["kinderhits-alt", "pumuckl-buch", "radio-maus"],
                importTagIds: true);

            Assert.True(startRes.Succeeded);
            Assert.Equal(3, startRes.QueuedUploadCount);
            Assert.Equal(0, startRes.RelinkedCount);
        }

        // 3. Device polls GET /api/device/sync/jobs and receives 3 upload_album jobs
        using (var jobsReq = new HttpRequestMessage(HttpMethod.Get, "/api/device/sync/jobs"))
        {
            jobsReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", devToken);
            var jobsResp = await client.SendAsync(jobsReq);
            Assert.Equal(HttpStatusCode.OK, jobsResp.StatusCode);
            using var jobsDoc = JsonDocument.Parse(await jobsResp.Content.ReadAsStringAsync());
            var jobs = jobsDoc.RootElement.GetProperty("jobs").EnumerateArray().ToList();
            Assert.Equal(3, jobs.Count);
            Assert.All(jobs, j => Assert.Equal("upload_album", j.GetProperty("job_type").GetString()));
        }

        // 4a. Upload Music Album (2 tracks + cover)
        var track1 = Encoding.UTF8.GetBytes("ID3TRACK1" + new string('A', 1000));
        var track2 = Encoding.UTF8.GetBytes("ID3TRACK2" + new string('B', 1000));
        var coverBytes = CoverImageProcessor.GenerateFallbackCover("Kinderhits", "Die Band", isRadio: false).JpegBytes;

        var album1Commit = await ExecuteDeviceImportFlowAsync(
            client,
            devToken,
            folder: "kinderhits-alt",
            mediaType: "album",
            files: [("01 - Hallo.mp3", track1), ("02 - Tschuess.mp3", track2), ("cover.jpg", coverBytes)],
            commitPayload: new
            {
                folder = "kinderhits-alt",
                title = "Kinderhits Vol. 1",
                artist = "Die Band",
                media_type = "album",
                audiobook = false,
                tag_id = "111222333",
                import_tag_id = true,
                tracks = new[]
                {
                    new { file = "01 - Hallo.mp3", title = "Hallo Lied", duration = 123.5 },
                    new { file = "02 - Tschuess.mp3", title = "Tschüss Lied", duration = 98.0 }
                }
            });
        Assert.True(album1Commit.GetProperty("ok").GetBoolean());
        var importedAlbum1Id = album1Commit.GetProperty("album_id").GetGuid();

        // 4b. Upload Audiobook (1 track, no cover -> fallback generated, with resume pos & stats & hex NFC tag)
        var bookTrack = Encoding.UTF8.GetBytes("ID3BOOK" + new string('C', 1500));
        var album2Commit = await ExecuteDeviceImportFlowAsync(
            client,
            devToken,
            folder: "pumuckl-buch",
            mediaType: "album",
            files: [("01 - Spuk.mp3", bookTrack)],
            commitPayload: new
            {
                folder = "pumuckl-buch",
                title = "Pumuckl Folge 1",
                artist = "BR",
                media_type = "album",
                audiobook = true,
                tag_id = "04:A2:3B:5C:11:22:33",
                import_tag_id = true,
                saved_track_index = 0,
                saved_time_pos = 42.5,
                tracks = new[] { new { file = "01 - Spuk.mp3", title = "Spuk", duration = 600.0 } },
                stats = new { album_stats = new { play_count = 5 } }
            });
        Assert.True(album2Commit.GetProperty("ok").GetBoolean());
        Assert.Equal("584193293077", album2Commit.GetProperty("tag_id").GetString());
        var importedAlbum2Id = album2Commit.GetProperty("album_id").GetGuid();

        // 4c. Upload Webradio (0 files, 2 stations)
        var radioCommit = await ExecuteDeviceImportFlowAsync(
            client,
            devToken,
            folder: "radio-maus",
            mediaType: "radio",
            files: Array.Empty<(string, byte[])>(),
            commitPayload: new
            {
                folder = "radio-maus",
                title = "Kinderradio Mix",
                artist = "2 Sender",
                media_type = "radio",
                audiobook = false,
                tag_id = "999888777",
                import_tag_id = true,
                stream_url = "https://stream.example.test/maus",
                stations = new[]
                {
                    new { name = "Die Maus", stream_url = "https://stream.example.test/maus", subtitle = "WDR" },
                    new { name = "Radio Teddy", stream_url = "https://stream.example.test/teddy", subtitle = "Kinder" }
                }
            });
        Assert.True(radioCommit.GetProperty("ok").GetBoolean());
        var importedRadioId = radioCommit.GetProperty("album_id").GetGuid();

        // 5. Verify all 3 items are now in the new household's Mediathek, Synced on device, with NO DownloadAlbum jobs
        using (var scope = _factory.Services.CreateScope())
        {
            var libService = scope.ServiceProvider.GetRequiredService<ILibraryService>();
            var importService = scope.ServiceProvider.GetRequiredService<IDeviceMediaImportService>();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            var library = await libService.GetHouseholdLibraryAsync(newHouseholdId);
            Assert.Equal(3, library.Count);

            var libAlbum = library.Single(a => a.AlbumId == importedAlbum1Id);
            Assert.Equal(AlbumMediaType.Album, libAlbum.MediaType);
            Assert.False(libAlbum.Audiobook);
            Assert.Equal(2, libAlbum.Tracks.Count);
            Assert.True(libAlbum.HasCover);
            var albumLink = Assert.Single(libAlbum.Assignments);
            Assert.Equal(DeviceAlbumSyncStatus.Synced, albumLink.SyncStatus);
            Assert.Equal("111222333", albumLink.TagId);

            var libBook = library.Single(a => a.AlbumId == importedAlbum2Id);
            Assert.True(libBook.Audiobook);
            var bookLink = Assert.Single(libBook.Assignments);
            Assert.Equal(DeviceAlbumSyncStatus.Synced, bookLink.SyncStatus);
            Assert.Equal("584193293077", bookLink.TagId);
            Assert.Equal(42.5, bookLink.SavedTimePos);

            var dbBookLink = await db.DeviceAlbums.AsNoTracking()
                .SingleAsync(da => da.DeviceId == newDeviceId && da.AlbumId == importedAlbum2Id);
            Assert.Contains("play_count", dbBookLink.StatsJson);

            var libRadio = library.Single(a => a.AlbumId == importedRadioId);
            Assert.Equal(AlbumMediaType.Radio, libRadio.MediaType);
            Assert.Equal(2, libRadio.Stations.Count);
            Assert.True(libRadio.HasCover);
            var radioLink = Assert.Single(libRadio.Assignments);
            Assert.Equal(DeviceAlbumSyncStatus.Synced, radioLink.SyncStatus);
            Assert.Equal("999888777", radioLink.TagId);

            // Must NOT enqueue DownloadAlbum back onto the source box
            var downloadJobs = await db.SyncJobs.AsNoTracking()
                .Where(j => j.DeviceId == newDeviceId && j.JobType == SyncJobType.DownloadAlbum)
                .ToListAsync();
            Assert.Empty(downloadJobs);

            // Importable items must now be empty because ReportedLibraryJson was patched on commit
            var summaryAfter = await importService.GetImportableMediaForDeviceAsync(newHouseholdId, newDeviceId);
            Assert.NotNull(summaryAfter);
            Assert.Empty(summaryAfter!.ImportableItems);
            Assert.Equal(3, summaryAfter.AlreadySyncedCount);
        }

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
    }

    [Fact]
    public async Task RePairedToSameHousehold_RelinksWithoutReUpload_AndHandlesTagConflictsAndQuota()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var devToken = $"jb_dev_relink_{Guid.NewGuid():N}";
        Guid householdId;
        Guid deviceId;
        Guid existingAlbumId;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var user = new User { AuthSubject = $"kc|relink-{Guid.NewGuid():N}", Email = "relink@test.de", DisplayName = "ReLink" };
            var hh = new Household { Name = "ReLink Haushalt", StorageQuotaBytes = 500 }; // Tight quota for quota test!
            var existingAlbum = new Album
            {
                Household = hh,
                FolderSlug = "existing-album-1",
                Title = "Bereits in Cloud",
                Artist = "Künstler",
                Audiobook = true,
                TotalBytes = 100
            };
            var device = new Device
            {
                Household = hh,
                Name = "Re-Paired Box",
                HardwareId = $"rpi-relink-{Guid.NewGuid():N}",
                TokenHash = TokenCrypto.Sha256Hex(devToken),
                IsOnline = true
            };

            db.AddRange(user, hh, existingAlbum, device);
            db.HouseholdMembers.Add(new HouseholdMember { Household = hh, User = user, Role = HouseholdRole.Owner });
            await db.SaveChangesAsync();

            householdId = hh.Id;
            deviceId = device.Id;
            existingAlbumId = existingAlbum.Id;

            device.ReportedLibraryJson = JsonSerializer.Serialize(new object[]
            {
                new
                {
                    album_id = existingAlbumId.ToString("D"),
                    folder = "existing-album-1",
                    titel = "Bereits in Cloud",
                    interpret = "Künstler",
                    media_type = "album",
                    audiobook = true,
                    tag_id = "555666777",
                    track_count = 3,
                    station_count = 0,
                    has_cover = true,
                    total_bytes = 99_999_999L,
                    saved_track_index = 2,
                    saved_time_pos = 15.0
                },
                new
                {
                    album_id = "",
                    folder = "too-large-album",
                    titel = "Zu Großes Album",
                    interpret = "Band",
                    media_type = "album",
                    audiobook = false,
                    tag_id = "555666777",
                    track_count = 1,
                    station_count = 0,
                    has_cover = false,
                    total_bytes = 5_000L
                }
            });
            await db.SaveChangesAsync();
        }

        using (var scope = _factory.Services.CreateScope())
        {
            var importService = scope.ServiceProvider.GetRequiredService<IDeviceMediaImportService>();
            var summary = await importService.GetImportableMediaForDeviceAsync(householdId, deviceId);
            Assert.NotNull(summary);
            Assert.Equal(2, summary!.ImportableItems.Count);

            var relinkItem = summary.ImportableItems.Single(i => i.Folder == "existing-album-1");
            Assert.Equal(BoxImportableItemStatus.AlreadyInCloudRelinkable, relinkItem.Status);
            Assert.Equal(0L, relinkItem.RequiredCloudBytes);

            // 1. Relinking works even with tight quota because RequiredCloudBytes == 0!
            var relinkRes = await importService.StartImportFromDeviceAsync(
                householdId,
                deviceId,
                ["existing-album-1"],
                importTagIds: true);
            Assert.True(relinkRes.Succeeded);
            Assert.Equal(1, relinkRes.RelinkedCount);
            Assert.Equal(0, relinkRes.QueuedUploadCount);

            // 2. Starting upload for too-large-album is rejected by quota check
            var quotaFail = await importService.StartImportFromDeviceAsync(
                householdId,
                deviceId,
                ["too-large-album"],
                importTagIds: true);
            Assert.False(quotaFail.Succeeded);
            Assert.Contains("Speicherlimit", quotaFail.Message);
        }

        // 3. Direct device HTTP init also enforces quota -> 409 Conflict
        using (var initReq = new HttpRequestMessage(HttpMethod.Post, "/api/device/import/init"))
        {
            initReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", devToken);
            initReq.Content = JsonContent.Create(new
            {
                folder = "too-large-album",
                media_type = "album",
                files = new[] { new { name = "01.mp3", size = 5000L, chunk_count = 1 } }
            });
            var resp = await client.SendAsync(initReq);
            Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
        }

        // 4. Increase quota and commit a new radio with the SAME tag_id (555666777) -> succeeds without DB conflict, tag cleared with warning!
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var hh = await db.Households.FirstAsync(h => h.Id == householdId);
            hh.StorageQuotaBytes = 100 * 1024 * 1024;
            await db.SaveChangesAsync();
        }

        var collisionCommit = await ExecuteDeviceImportFlowAsync(
            client,
            devToken,
            folder: "radio-tag-collision",
            mediaType: "radio",
            files: Array.Empty<(string, byte[])>(),
            commitPayload: new
            {
                folder = "radio-tag-collision",
                title = "Kollisions-Radio",
                artist = "Test",
                media_type = "radio",
                tag_id = "555666777",
                import_tag_id = true,
                stream_url = "https://stream.example.test/collision"
            });
        Assert.True(collisionCommit.GetProperty("ok").GetBoolean());
        Assert.Equal(string.Empty, collisionCommit.GetProperty("tag_id").GetString());
        Assert.True(collisionCommit.GetProperty("warnings").GetArrayLength() > 0);
    }

    private static async Task<JsonElement> ExecuteDeviceImportFlowAsync(
        HttpClient client,
        string deviceToken,
        string folder,
        string mediaType,
        IReadOnlyList<(string Name, byte[] Data)> files,
        object commitPayload)
    {
        var descriptors = files.Select(f => new
        {
            name = f.Name,
            size = (long)f.Data.Length,
            chunk_count = 1
        }).ToList();

        Guid sessionId;
        using (var initReq = new HttpRequestMessage(HttpMethod.Post, "/api/device/import/init"))
        {
            initReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", deviceToken);
            initReq.Content = JsonContent.Create(new
            {
                folder,
                media_type = mediaType,
                files = descriptors
            });
            var initResp = await client.SendAsync(initReq);
            var initBody = await initResp.Content.ReadAsStringAsync();
            Assert.True(initResp.IsSuccessStatusCode, $"Init failed ({initResp.StatusCode}): {initBody}");
            using var doc = JsonDocument.Parse(initBody);
            sessionId = doc.RootElement.GetProperty("session_id").GetGuid();
        }

        for (var i = 0; i < files.Count; i++)
        {
            using var chunkReq = new HttpRequestMessage(
                HttpMethod.Put,
                $"/api/device/import/{sessionId:D}/files/{i}/chunks/0");
            chunkReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", deviceToken);
            chunkReq.Content = new ByteArrayContent(files[i].Data);
            chunkReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            var chunkResp = await client.SendAsync(chunkReq);
            Assert.Equal(HttpStatusCode.OK, chunkResp.StatusCode);
        }

        using (var commitReq = new HttpRequestMessage(HttpMethod.Post, $"/api/device/import/{sessionId:D}/commit"))
        {
            commitReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", deviceToken);
            commitReq.Content = JsonContent.Create(commitPayload);
            var commitResp = await client.SendAsync(commitReq);
            var commitBody = await commitResp.Content.ReadAsStringAsync();
            Assert.True(commitResp.IsSuccessStatusCode, $"Commit failed ({commitResp.StatusCode}): {commitBody}");
            using var doc = JsonDocument.Parse(commitBody);
            return doc.RootElement.Clone();
        }
    }
}
