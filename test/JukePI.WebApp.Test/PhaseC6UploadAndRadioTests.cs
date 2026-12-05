using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using JukePI.WebApp.Auth;
using JukePI.WebApp.Data;
using JukePI.WebApp.Data.Entities;
using JukePI.WebApp.Media;
using JukePI.WebApp.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;
using JukePI.Shared.Dtos;

namespace JukePI.WebApp.Test;

public sealed class PhaseC6UploadAndRadioTests : IClassFixture<WebAppIntegrationTests.TestWebApplicationFactory>
{
    private readonly WebAppIntegrationTests.TestWebApplicationFactory _factory;

    public PhaseC6UploadAndRadioTests(WebAppIntegrationTests.TestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public void VpsCleanup_DockerfileComposeAndDbContextContainNoLegacyOnlineScraperArtifacts()
    {
        var repoCloudDir = FindCloudRootDirectory();
        var dockerfile = File.ReadAllText(Path.Combine(repoCloudDir, "Dockerfile"));
        var compose = File.ReadAllText(Path.Combine(repoCloudDir, "docker-compose.yml"));

        var activeDockerLines = dockerfile
            .Split('\n')
            .Where(l => !l.TrimStart().StartsWith('#'))
            .ToArray();
        var activeDockerText = string.Join('\n', activeDockerLines);

        Assert.DoesNotContain("yt-dlp", activeDockerText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("deno", activeDockerText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("python3", activeDockerText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ffmpeg", activeDockerText, StringComparison.OrdinalIgnoreCase);

        Assert.DoesNotContain("pot-provider", compose, StringComparison.OrdinalIgnoreCase);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var entityNames = db.Model.GetEntityTypes().Select(e => e.ClrType.Name).ToList();
        Assert.DoesNotContain("MediaJob", entityNames);
    }

    [Fact]
    public void ReplayGainAndFfprobeParsers_MatchReferenceMathExactly()
    {
        const string sampleStderr = """
            [Parsed_ebur128_0 @ 0x1] t: 10.0  M: -14.2 S: -14.5
            [Parsed_ebur128_0 @ 0x1] Summary:

              Integrated loudness:
                I:         -14.2 LUFS
                Threshold: -24.5 LUFS

              True peak:
                Peak:      -1.0 dBFS
            """;

        var parsed = ReplayGainService.ParseFfmpegEbur128Output(sampleStderr);
        Assert.NotNull(parsed);
        Assert.Equal(-14.2, parsed!.Value.IntegratedLufs, 2);
        Assert.Equal(-1.0, parsed.Value.TruePeakDbtp, 2);

        var gainDb = ReplayGainService.ComputeReplayGainDb(parsed.Value.IntegratedLufs, ReplayGainService.DefaultTargetLufs);
        Assert.Equal(-3.80, gainDb, 2);
        Assert.Equal("-3.80 dB", ReplayGainService.FormatReplayGainGain(gainDb));

        var peakLinear = ReplayGainService.DbtpToLinearPeak(parsed.Value.TruePeakDbtp);
        Assert.InRange(peakLinear, 0.891, 0.892);
        Assert.Equal("0.891251", ReplayGainService.FormatReplayGainPeak(peakLinear));

        var (albumLufs, albumPeak) = ReplayGainService.ComputeAlbumLoudness([
            new TrackLoudnessMeasurement("a.mp3", -14.0, -1.0, 0.891251, -4.0),
            new TrackLoudnessMeasurement("b.mp3", -18.0, -2.0, 0.794328, 0.0)
        ]);
        Assert.InRange(albumLufs, -15.6, -15.5);
        Assert.Equal(0.891251, albumPeak, 6);

        const string chaptersJson = """
            {
              "chapters": [
                { "start_time": "0.000", "end_time": "125.500", "tags": { "title": "Kapitel 1: Der Anfang" } },
                { "start_time": "125.500", "end_time": "260.000", "tags": { "title": "Kapitel 2: Die Reise" } }
              ]
            }
            """;
        var chapters = UploadInspectService.ParseFfprobeChaptersJson(chaptersJson);
        Assert.Equal(2, chapters.Count);
        Assert.Equal("Kapitel 1: Der Anfang", chapters[0].Title);
        Assert.Equal(125.5, chapters[0].EndSeconds, 2);
        Assert.Equal("Kapitel 2: Die Reise", chapters[1].Title);
    }

    [Fact]
    public async Task RadioBrowserProvider_PresetsSearchPlaylistResolveAndSsrfGuard_WorkCleanly()
    {
        var handler = new StubHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri.Contains("radio-browser.info"))
            {
                var payload = """
                    [
                      {
                        "stationuuid": "st-1",
                        "name": "KiKA Test Radio",
                        "url_resolved": "https://streams.example.org/kika.mp3",
                        "countrycode": "DE",
                        "tags": "kinder,musik",
                        "codec": "MP3",
                        "bitrate": 128,
                        "favicon": "",
                        "votes": 42,
                        "homepage": "https://example.org"
                      }
                    ]
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
            }

            if (req.RequestUri.AbsoluteUri.EndsWith("/live.pls"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[playlist]\nFile1=https://streams.example.org/actual.mp3\n", Encoding.UTF8, "audio/x-scpls")
                };
            }

            if (req.RequestUri.AbsoluteUri.EndsWith("/actual.mp3"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("MP3DATA", Encoding.UTF8, "audio/mpeg")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var factory = new StubHttpClientFactory(handler);
        var provider = new RadioBrowserProvider(factory, NullLogger<RadioBrowserProvider>.Instance);

        var presets = provider.GetCuratedKidsPresets();
        Assert.Equal(8, presets.Count);
        Assert.Equal(5, presets.Count(p => p.Language == "de"));
        Assert.Equal(3, presets.Count(p => p.Language == "en"));
        Assert.Contains(presets, p => p.Name.Contains("Die Maus"));
        Assert.Contains(presets, p => p.Name.Contains("Radio TEDDY"));

        var searchRes = await provider.SearchStationsAsync("KiKA", "DE", 10);
        Assert.Single(searchRes);
        Assert.Equal("KiKA Test Radio", searchRes[0].Name);

        // Playlist (.pls) resolves to nested stream URL!
        var streamCheck = await provider.TestStreamAsync("https://streams.example.org/live.pls");
        Assert.True(streamCheck.Ok);
        Assert.Equal("https://streams.example.org/actual.mp3", streamCheck.ResolvedUrl);
        Assert.Equal("audio/mpeg", streamCheck.ContentType);

        // Private / localhost SSRF targets must be rejected!
        var ssrfLocal = await provider.TestStreamAsync("http://127.0.0.1:8080/health");
        Assert.False(ssrfLocal.Ok);
        var ssrfLan = await provider.TestStreamAsync("http://192.168.1.50/stream.mp3");
        Assert.False(ssrfLan.Ok);
    }

    [Fact]
    public async Task ChunkedUploadApi_QuotaEnforcementInspectPackageAndRadioCreate_WorkEndToEnd()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var subA = $"kc|c6-owner-a-{Guid.NewGuid():N}";
        var subB = $"kc|c6-owner-b-{Guid.NewGuid():N}";
        Guid hhAId;
        Guid devAId;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var userA = new User { AuthSubject = subA, Email = "c6a@test.de", DisplayName = "Mama C6" };
            var userB = new User { AuthSubject = subB, Email = "c6b@test.de", DisplayName = "Papa C6B" };
            var hhA = new Household { Name = "C6 Haushalt A", StorageQuotaBytes = 500_000 }; // 500 KB quota for fast quota test
            var hhB = new Household { Name = "C6 Haushalt B" };
            var devA = new Device
            {
                Household = hhA,
                Name = "Kinderzimmer C6",
                HardwareId = "rpi-c6-a",
                TokenHash = TokenCrypto.Sha256Hex($"jb_dev_c6_{Guid.NewGuid():N}")
            };

            db.AddRange(userA, userB, hhA, hhB, devA);
            db.HouseholdMembers.AddRange(
                new HouseholdMember { Household = hhA, User = userA, Role = HouseholdRole.Owner },
                new HouseholdMember { Household = hhB, User = userB, Role = HouseholdRole.Owner });
            await db.SaveChangesAsync();

            hhAId = hhA.Id;
            devAId = devA.Id;
        }

        // 1. Exceeding quota on /api/uploads/init returns 409 Conflict with clear German message
        using (var overQuotaReq = new HttpRequestMessage(HttpMethod.Post, "/api/uploads/init"))
        {
            overQuotaReq.Headers.Add("X-Test-User-Sub", subA);
            overQuotaReq.Content = JsonContent.Create(new
            {
                folder_name = "Riesiges Hoerbuch",
                files = new[] { new { name = "huge.m4b", size = 900_000L, chunk_count = 1 } }
            });
            var resp = await client.SendAsync(overQuotaReq);
            Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
            var body = await resp.Content.ReadAsStringAsync();
            Assert.Contains("Speicherlimit erreicht", body);
        }

        // 2. Prepare multi-chunk audio (.mp3 + .m4b), album.json, and PNG cover
        var trackBytes = Encoding.UTF8.GetBytes("ID3" + new string('M', 1024) + new string('P', 1024));
        var m4bBytes = Encoding.UTF8.GetBytes("FAKE-M4B-AUDIOBOOK-BYTES-123456");
        var albumJsonBytes = Encoding.UTF8.GetBytes(
            """{"titel":"Mein Hörbuch","interpret":"Erzähler","audiobook":true,"tag_id":"04:A2:3B:5C:11:22:33"}""");
        byte[] coverPngBytes;
        using (var surf = SKSurface.Create(new SKImageInfo(400, 300)))
        {
            surf.Canvas.Clear(SKColors.OrangeRed);
            using var snap = surf.Snapshot();
            using var enc = snap.Encode(SKEncodedImageFormat.Png, 100);
            coverPngBytes = enc.ToArray();
        }

        // Init upload session (track split into 2 chunks!)
        Guid sessionId;
        using (var initReq = new HttpRequestMessage(HttpMethod.Post, "/api/uploads/init"))
        {
            initReq.Headers.Add("X-Test-User-Sub", subA);
            initReq.Content = JsonContent.Create(new
            {
                folder_name = "Hoerbuch Ordner",
                files = new[]
                {
                    new { name = "01 - Kapitel Eins.mp3", size = (long)trackBytes.Length, chunk_count = 2 },
                    new { name = "02 - Bonus.m4b", size = (long)m4bBytes.Length, chunk_count = 1 },
                    new { name = "album.json", size = (long)albumJsonBytes.Length, chunk_count = 1 },
                    new { name = "cover.png", size = (long)coverPngBytes.Length, chunk_count = 1 }
                }
            });
            var initResp = await client.SendAsync(initReq);
            Assert.Equal(HttpStatusCode.OK, initResp.StatusCode);
            using var initDoc = JsonDocument.Parse(await initResp.Content.ReadAsStringAsync());
            sessionId = initDoc.RootElement.GetProperty("session_id").GetGuid();
        }

        // Cross-household user B cannot upload chunks into Household A's session (404)
        using (var stolenChunkReq = new HttpRequestMessage(HttpMethod.Put, $"/api/uploads/{sessionId:D}/files/0/chunks/0"))
        {
            stolenChunkReq.Headers.Add("X-Test-User-Sub", subB);
            stolenChunkReq.Content = new ByteArrayContent(trackBytes[..1000]);
            var stolenResp = await client.SendAsync(stolenChunkReq);
            Assert.Equal(HttpStatusCode.NotFound, stolenResp.StatusCode);
        }

        // Upload all chunks for all 4 files
        await UploadChunkAsync(client, subA, sessionId, 0, 0, trackBytes[..1000]);
        await UploadChunkAsync(client, subA, sessionId, 0, 1, trackBytes[1000..]);
        await UploadChunkAsync(client, subA, sessionId, 1, 0, m4bBytes);
        await UploadChunkAsync(client, subA, sessionId, 2, 0, albumJsonBytes);
        await UploadChunkAsync(client, subA, sessionId, 3, 0, coverPngBytes);

        // Complete upload & inspect
        using (var compReq = new HttpRequestMessage(HttpMethod.Post, $"/api/uploads/{sessionId:D}/complete"))
        {
            compReq.Headers.Add("X-Test-User-Sub", subA);
            var compResp = await client.SendAsync(compReq);
            Assert.Equal(HttpStatusCode.OK, compResp.StatusCode);
            using var doc = JsonDocument.Parse(await compResp.Content.ReadAsStringAsync());
            Assert.Equal("Mein Hörbuch", doc.RootElement.GetProperty("suggested_title").GetString());
            Assert.Equal("Erzähler", doc.RootElement.GetProperty("suggested_artist").GetString());
            Assert.True(doc.RootElement.GetProperty("suggested_audiobook").GetBoolean());
            Assert.Equal("584193293077", doc.RootElement.GetProperty("suggested_tag_id").GetString());
            Assert.True(doc.RootElement.GetProperty("has_cover").GetBoolean());
            Assert.Equal(2, doc.RootElement.GetProperty("tracks").GetArrayLength());
        }

        // Preview cover endpoint serves normalized JPEG for Stage-2 UI
        using (var prevReq = new HttpRequestMessage(HttpMethod.Get, $"/api/uploads/{sessionId:D}/preview-cover"))
        {
            prevReq.Headers.Add("X-Test-User-Sub", subA);
            var prevResp = await client.SendAsync(prevReq);
            Assert.Equal(HttpStatusCode.OK, prevResp.StatusCode);
            Assert.Equal("image/jpeg", prevResp.Content.Headers.ContentType?.MediaType);
        }

        // Commit Stage-2 album -> packages audio (.m4b -> .m4a), crops 600x600 cover.jpg, updates quota & enqueues DownloadAlbum!
        Guid committedAlbumId;
        using (var scope = _factory.Services.CreateScope())
        {
            var packager = scope.ServiceProvider.GetRequiredService<IMediaPackagerService>();
            var commitRes = await packager.CommitUploadSessionAsync(
                hhAId,
                sessionId,
                new CommitUploadedAlbumRequest(
                    Title: "Mein Hörbuch Final",
                    Artist: "Erzähler",
                    Audiobook: true,
                    NormalizeReplayGain: false,
                    SplitM4bChapters: false,
                    TargetDevices: [new TargetDeviceAssignmentInput(devAId, "584193293077")]));

            Assert.True(commitRes.Succeeded, commitRes.Message);
            Assert.NotNull(commitRes.AlbumId);
            Assert.True(commitRes.TotalBytes > 0);
            committedAlbumId = commitRes.AlbumId!.Value;

            // Verify .m4b was packaged as Pi-compatible .m4a and upload reservation was released!
            var quota = scope.ServiceProvider.GetRequiredService<IQuotaService>();
            var snap = await quota.GetUsageAsync(hhAId);
            Assert.Equal(0, snap.ReservedBytes);
            Assert.Equal(commitRes.TotalBytes, snap.UsedBytes);

            var albumDir = Path.Combine(
                _factory.StorageRootPath,
                LibraryService.GetAlbumRelativeDir(hhAId, committedAlbumId).Replace('/', Path.DirectorySeparatorChar));
            var packagedFiles = Directory.GetFiles(albumDir).Select(Path.GetFileName).ToList();
            Assert.Contains("cover.jpg", packagedFiles);
            Assert.Contains(packagedFiles, f => f!.EndsWith(".mp3"));
            Assert.Contains(packagedFiles, f => f!.EndsWith(".m4a"));

            var syncQueue = scope.ServiceProvider.GetRequiredService<ISyncQueueService>();
            var pending = await syncQueue.GetPendingJobsForDeviceAsync(devAId);
            Assert.Contains(pending, j => j.JobType == SyncJobType.DownloadAlbum && j.AlbumId == committedAlbumId);
        }

        // 3. Cancel upload session releases reserved quota immediately
        using (var init2Req = new HttpRequestMessage(HttpMethod.Post, "/api/uploads/init"))
        {
            init2Req.Headers.Add("X-Test-User-Sub", subA);
            init2Req.Content = JsonContent.Create(new
            {
                folder_name = "Cancel Me",
                files = new[] { new { name = "temp.mp3", size = 50_000L, chunk_count = 1 } }
            });
            var init2Resp = await client.SendAsync(init2Req);
            Assert.Equal(HttpStatusCode.OK, init2Resp.StatusCode);
            using var init2Doc = JsonDocument.Parse(await init2Resp.Content.ReadAsStringAsync());
            var cancelSessionId = init2Doc.RootElement.GetProperty("session_id").GetGuid();

            using var delReq = new HttpRequestMessage(HttpMethod.Delete, $"/api/uploads/{cancelSessionId:D}");
            delReq.Headers.Add("X-Test-User-Sub", subA);
            var delResp = await client.SendAsync(delReq);
            Assert.Equal(HttpStatusCode.OK, delResp.StatusCode);

            using var scope = _factory.Services.CreateScope();
            var quota = scope.ServiceProvider.GetRequiredService<IQuotaService>();
            var afterCancel = await quota.GetUsageAsync(hhAId);
            Assert.Equal(0, afterCancel.ReservedBytes);
        }

        // 4. Create Webradio album -> audio-free AlbumMediaType.Radio + fallback cover + DownloadAlbum job
        using (var scope = _factory.Services.CreateScope())
        {
            var packager = scope.ServiceProvider.GetRequiredService<IMediaPackagerService>();
            var radioRes = await packager.CreateRadioAlbumAsync(
                hhAId,
                new CreateRadioAlbumRequest(
                    Title: "Kinderradio Mix",
                    Subtitle: "Live Streams",
                    Stations:
                    [
                        new RadioStationDto { Name = "Die Maus", StreamUrl = "https://streams.example.org/maus.mp3" },
                        new RadioStationDto { Name = "Radio TEDDY", StreamUrl = "https://streams.example.org/teddy.mp3" }
                    ],
                    TargetDevices: [new TargetDeviceAssignmentInput(devAId, "111222333")]));

            Assert.True(radioRes.Succeeded, radioRes.Message);
            Assert.NotNull(radioRes.AlbumId);

            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var radioAlbum = await db.Albums.AsNoTracking().FirstAsync(a => a.Id == radioRes.AlbumId!.Value);
            Assert.Equal(AlbumMediaType.Radio, radioAlbum.MediaType);
            Assert.Equal("https://streams.example.org/maus.mp3", radioAlbum.StreamUrl);
            Assert.Contains("Radio TEDDY", radioAlbum.StationsJson);
        }
    }

    [Fact]
    public async Task UploadAndRadioPageAndChunkedUploaderScript_RenderCleanly()
    {
        var sub = $"kc|c6-ui-{Guid.NewGuid():N}";
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Test-User-Sub", sub);
        client.DefaultRequestHeaders.Add("X-Test-User-Name", "Mama Upload");

        var resp = await client.GetAsync("/upload");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var html = WebUtility.HtmlDecode(await resp.Content.ReadAsStringAsync());
        Assert.Contains("Lokale Dateien hochladen", html);
        Assert.Contains("Webradio anlegen", html);
        Assert.Contains("Ordner oder Audiodateien hierher ziehen", html);
        Assert.DoesNotContain("Desktop Media-Importer", html);

        var jsResp = await client.GetAsync("/js/chunkedUploader.js");
        Assert.Equal(HttpStatusCode.OK, jsResp.StatusCode);
        var jsBody = await jsResp.Content.ReadAsStringAsync();
        Assert.Contains("initDropZone", jsBody);
        Assert.Contains("/api/uploads/init", jsBody);
    }

    private static async Task UploadChunkAsync(
        HttpClient client,
        string userSub,
        Guid sessionId,
        int fileIndex,
        int chunkIndex,
        byte[] bytes)
    {
        using var req = new HttpRequestMessage(
            HttpMethod.Put,
            $"/api/uploads/{sessionId:D}/files/{fileIndex}/chunks/{chunkIndex}");
        req.Headers.Add("X-Test-User-Sub", userSub);
        req.Content = new ByteArrayContent(bytes);
        var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    private static string FindCloudRootDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Dockerfile")) &&
                File.Exists(Path.Combine(dir.FullName, "docker-compose.yml")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate cloud/ directory containing Dockerfile.");
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
