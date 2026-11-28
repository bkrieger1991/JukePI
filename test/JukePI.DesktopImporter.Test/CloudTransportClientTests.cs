using System.Net;
using System.Text;
using System.Text.Json;
using JukePI.DesktopImporter.Core.Models;
using JukePI.DesktopImporter.Core.Services;
using JukePI.Shared.Dtos;

namespace JukePI.DesktopImporter.Test;

public sealed class CloudTransportClientTests : IDisposable
{
    private readonly string _tempDir;

    public CloudTransportClientTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"jb-imp-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task GetMeAsync_SendsBearerTokenAndParsesQuotaAndDevices()
    {
        string? seenAuth = null;
        string? seenPath = null;

        var handler = new StubHandler(req =>
        {
            seenAuth = req.Headers.Authorization?.ToString();
            seenPath = req.RequestUri?.AbsolutePath;
            return JsonResponse(HttpStatusCode.OK, """
                {
                  "ok": true,
                  "household_id": "11111111-1111-1111-1111-111111111111",
                  "household_name": "Familie Muster",
                  "token_name": "PC",
                  "quota": {
                    "used_bytes": 1073741824,
                    "reserved_bytes": 0,
                    "quota_bytes": 5368709120,
                    "available_bytes": 4294967296,
                    "used_percent": 20.0
                  },
                  "devices": [
                    {
                      "id": "22222222-2222-2222-2222-222222222222",
                      "name": "Kinderzimmer",
                      "is_online": true,
                      "last_unknown_tag": "584191175012",
                      "software_version": "3.0.0"
                    }
                  ]
                }
                """);
        });

        using var http = new HttpClient(handler);
        var client = new CloudTransportClient(http);
        client.Configure("jukepi.example.com/", "jb_imp_secret123");

        Assert.Equal("https://jukepi.example.com", client.ServerUrl);
        var me = await client.GetMeAsync();

        Assert.Equal("Bearer jb_imp_secret123", seenAuth);
        Assert.Equal("/api/importer/me", seenPath);
        Assert.Equal("Familie Muster", me.HouseholdName);
        Assert.Equal(20.0, me.Quota.UsedPercent);
        Assert.Single(me.Devices);
        Assert.Equal("584191175012", me.Devices[0].LastUnknownTag);
    }

    [Fact]
    public async Task UploadPackagedAlbumAsync_Splits5MiBChunksRetriesTransientErrorsAndCommits()
    {
        // Create 1 file larger than 5 MiB (6 MiB -> 2 chunks) + 1 cover.jpg (1 chunk)
        var bigTrack = new byte[6 * 1024 * 1024];
        Random.Shared.NextBytes(bigTrack);
        await File.WriteAllBytesAsync(Path.Combine(_tempDir, "01 - Lied.mp3"), bigTrack);
        await File.WriteAllBytesAsync(Path.Combine(_tempDir, "cover.jpg"), [0xFF, 0xD8, 0xFF, 0xD9]);

        var sessionId = Guid.NewGuid();
        var receivedChunks = new List<(string Path, int Length)>();
        var transientFails = 0;
        string? commitPayload = null;

        var handler = new StubHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Post && path == "/api/importer/uploads/init")
            {
                return JsonResponse(HttpStatusCode.OK, $$"""
                    { "ok": true, "session_id": "{{sessionId:D}}", "chunk_size_bytes": 5242880 }
                    """);
            }

            if (req.Method == HttpMethod.Put && path.Contains("/chunks/"))
            {
                // Simulate 1 transient 503 error on the very first chunk to verify retry logic
                if (transientFails == 0)
                {
                    transientFails++;
                    return JsonResponse(HttpStatusCode.ServiceUnavailable, """{"ok":false,"error":"Kurz überlastet"}""");
                }

                var bytes = req.Content!.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                receivedChunks.Add((path, bytes.Length));
                return JsonResponse(HttpStatusCode.OK, """{"ok":true}""");
            }

            if (req.Method == HttpMethod.Post && path.EndsWith("/commit"))
            {
                commitPayload = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return JsonResponse(HttpStatusCode.OK, """
                    {
                      "ok": true,
                      "album_id": "33333333-3333-3333-3333-333333333333",
                      "title": "Test Album",
                      "total_bytes": 6291460,
                      "message": "Erfolgreich importiert",
                      "assigned_devices": 1,
                      "warnings": []
                    }
                    """);
            }

            return JsonResponse(HttpStatusCode.NotFound, """{"ok":false}""");
        });

        using var http = new HttpClient(handler);
        var client = new CloudTransportClient(http);
        client.Configure("https://cloud.local", "jb_imp_abc");

        var devId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var resp = await client.UploadPackagedAlbumAsync(
            _tempDir,
            "Test Album",
            "Test Artist",
            audiobook: false,
            [new AlbumTrackDto { File = "01 - Lied.mp3", Title = "Lied", Duration = 180 }],
            [new TargetDeviceSelection(devId, "Kinderzimmer", "04:A2:3B:5C:11:22:33")]);

        Assert.True(resp.Ok);
        Assert.Equal(1, resp.AssignedDevices);
        Assert.Equal(1, transientFails);

        // 01 - Lied.mp3 (2 chunks: 5 MiB + 1 MiB) + cover.jpg (1 chunk: 4 bytes) = 3 chunks
        Assert.Equal(3, receivedChunks.Count);
        Assert.Equal(5 * 1024 * 1024, receivedChunks[0].Length);
        Assert.Equal(1 * 1024 * 1024, receivedChunks[1].Length);
        Assert.Equal(4, receivedChunks[2].Length);

        Assert.NotNull(commitPayload);
        using var commitDoc = JsonDocument.Parse(commitPayload!);
        Assert.Equal("584193293077", commitDoc.RootElement.GetProperty("target_devices")[0].GetProperty("tag_id").GetString());
    }

    [Fact]
    public async Task UploadPackagedAlbumAsync_OnQuotaConflictThrowsGermanMessageAndDoesNotUploadChunks()
    {
        await File.WriteAllBytesAsync(Path.Combine(_tempDir, "01 - Track.mp3"), [1, 2, 3, 4]);

        var handler = new StubHandler(_ =>
            JsonResponse(HttpStatusCode.Conflict, """{"ok":false,"error":"Speicherlimit erreicht (5 GiB)."}"""));

        using var http = new HttpClient(handler);
        var client = new CloudTransportClient(http);
        client.Configure("https://cloud.local", "jb_imp_abc");

        var ex = await Assert.ThrowsAsync<CloudTransportException>(() =>
            client.UploadPackagedAlbumAsync(_tempDir, "Big", "Artist", false, [], []));

        Assert.Equal(HttpStatusCode.Conflict, ex.StatusCode);
        Assert.Contains("Speicherlimit erreicht", ex.Message);
    }

    [Fact]
    public async Task UploadPackagedAlbumAsync_CancelsServerSessionOnCommitFailure()
    {
        await File.WriteAllBytesAsync(Path.Combine(_tempDir, "01 - Track.mp3"), [1, 2, 3, 4]);
        var sessionId = Guid.NewGuid();
        var deleteCalled = false;

        var handler = new StubHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Post && path == "/api/importer/uploads/init")
                return JsonResponse(HttpStatusCode.OK, $$"""{"ok":true,"session_id":"{{sessionId:D}}","chunk_size_bytes":5242880}""");
            if (req.Method == HttpMethod.Put)
                return JsonResponse(HttpStatusCode.OK, """{"ok":true}""");
            if (req.Method == HttpMethod.Post && path.EndsWith("/commit"))
                return JsonResponse(HttpStatusCode.BadRequest, """{"ok":false,"error":"Ungültiges Paket"}""");
            if (req.Method == HttpMethod.Delete && path.EndsWith($"/{sessionId:D}"))
            {
                deleteCalled = true;
                return JsonResponse(HttpStatusCode.OK, """{"ok":true}""");
            }
            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        using var http = new HttpClient(handler);
        var client = new CloudTransportClient(http);
        client.Configure("https://cloud.local", "jb_imp_abc");

        await Assert.ThrowsAsync<CloudTransportException>(() =>
            client.UploadPackagedAlbumAsync(_tempDir, "Bad", "Artist", false, [], []));

        Assert.True(deleteCalled);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }
}
