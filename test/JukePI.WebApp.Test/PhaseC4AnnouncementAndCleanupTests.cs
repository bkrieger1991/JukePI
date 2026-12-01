using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using JukePI.WebApp.Auth;
using JukePI.WebApp.Data;
using JukePI.WebApp.Data.Entities;
using JukePI.WebApp.Options;
using JukePI.WebApp.Services;
using JukePI.WebApp.Workers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace JukePI.WebApp.Test;

public sealed class PhaseC4AnnouncementAndCleanupTests : IClassFixture<WebAppIntegrationTests.TestWebApplicationFactory>
{
    private readonly WebAppIntegrationTests.TestWebApplicationFactory _factory;

    public PhaseC4AnnouncementAndCleanupTests(WebAppIntegrationTests.TestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task AnnouncementTtsVoiceUploadEphemeralDownloadAndDismiss_WorkEndToEndWithTenantIsolation()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var subOwnerA = $"kc|c4-owner-a-{Guid.NewGuid():N}";
        var subOwnerB = $"kc|c4-owner-b-{Guid.NewGuid():N}";
        var deviceAToken = $"jb_dev_c4_a_{Guid.NewGuid():N}";
        var deviceBToken = $"jb_dev_c4_b_{Guid.NewGuid():N}";

        Guid householdAId;
        Guid householdBId;
        Guid deviceAId;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var userA = new User { AuthSubject = subOwnerA, Email = "a@test.de", DisplayName = "Mama A" };
            var userB = new User { AuthSubject = subOwnerB, Email = "b@test.de", DisplayName = "Papa B" };
            var hhA = new Household { Name = "Haushalt A" };
            var hhB = new Household { Name = "Haushalt B" };
            var devA = new Device
            {
                Household = hhA,
                Name = "Kinderzimmer A",
                HardwareId = "rpi-c4-a",
                TokenHash = TokenCrypto.Sha256Hex(deviceAToken)
            };
            var devB = new Device
            {
                Household = hhB,
                Name = "Kinderzimmer B",
                HardwareId = "rpi-c4-b",
                TokenHash = TokenCrypto.Sha256Hex(deviceBToken)
            };

            db.AddRange(userA, userB, hhA, hhB, devA, devB);
            db.HouseholdMembers.AddRange(
                new HouseholdMember { Household = hhA, User = userA, Role = HouseholdRole.Owner },
                new HouseholdMember { Household = hhB, User = userB, Role = HouseholdRole.Owner });
            await db.SaveChangesAsync();

            householdAId = hhA.Id;
            householdBId = hhB.Id;
            deviceAId = devA.Id;
        }

        // 1. Offline check & presets catalog
        using (var scope = _factory.Services.CreateScope())
        {
            var announcements = scope.ServiceProvider.GetRequiredService<IAnnouncementService>();
            var presets = announcements.GetPresets();
            Assert.Equal(5, presets.Count);
            Assert.Contains(presets, p => p.Id == "essen" && p.Text == "Essen ist fertig!");

            var offlineResult = await announcements.SendTtsAsync(householdAId, deviceAId, "Hallo!");
            Assert.False(offlineResult.Succeeded);
            Assert.Equal(503, offlineResult.HttpStatusCode);

            var wrongTenant = await announcements.SendTtsAsync(householdBId, deviceAId, "Hallo!");
            Assert.False(wrongTenant.Succeeded);
            Assert.Equal(404, wrongTenant.HttpStatusCode);
        }

        // 2. Connect Device A via WebSocket
        var wsClient = _factory.Server.CreateWebSocketClient();
        wsClient.ConfigureRequest = r => r.Headers.Authorization = $"Bearer {deviceAToken}";
        using var ws = await wsClient.ConnectAsync(new Uri(_factory.Server.BaseAddress, "/ws/device"), CancellationToken.None);

        await SendJsonAsync(ws, new
        {
            v = 1,
            id = "hello-c4",
            type = "EVENT",
            action = "DEVICE_HELLO",
            ts = DateTimeOffset.UtcNow,
            payload = new { software_version = "3.0.4", status = new { screen_mode = "idle" } }
        });
        var helloAck = await ReceiveJsonAsync(ws);
        Assert.Equal("ACK", helloAck.RootElement.GetProperty("type").GetString());

        // 3. Live TTS announcement (preset) -> Pi receives ANNOUNCE_TTS and replies ACK
        var ttsTask = Task.Run(async () =>
        {
            using var scope = _factory.Services.CreateScope();
            var announcements = scope.ServiceProvider.GetRequiredService<IAnnouncementService>();
            return await announcements.SendTtsAsync(householdAId, deviceAId, "", null, presetId: "essen", resumePlayback: true);
        });

        var ttsCmd = await ReceiveJsonAsync(ws);
        Assert.Equal("ANNOUNCE_TTS", ttsCmd.RootElement.GetProperty("action").GetString());
        Assert.Equal("Essen ist fertig!", ttsCmd.RootElement.GetProperty("payload").GetProperty("text").GetString());
        Assert.Equal("🍽️", ttsCmd.RootElement.GetProperty("payload").GetProperty("icon").GetString());
        Assert.True(ttsCmd.RootElement.GetProperty("payload").GetProperty("resume_playback").GetBoolean());

        await SendJsonAsync(ws, new
        {
            v = 1,
            id = "ack-tts",
            type = "ACK",
            action = "ANNOUNCE_TTS",
            ts = DateTimeOffset.UtcNow,
            reply_to = ttsCmd.RootElement.GetProperty("id").GetString(),
            ok = true,
            payload = new { }
        });

        var ttsRes = await ttsTask;
        Assert.True(ttsRes.Succeeded);
        Assert.Contains("Essen ist fertig!", ttsRes.Message);

        // 4. Smartphone voice upload via POST /api/devices/{deviceId}/announce/audio
        var expectedAudioBytes = Encoding.UTF8.GetBytes("OggS-simulated-voice-recording-data-1234567890");

        // Cross-household upload must be rejected (404)
        using (var crossReq = BuildAudioUploadRequest(deviceAId, expectedAudioBytes, "voice.ogg", "audio/ogg", "Test", subOwnerB))
        {
            var crossResp = await client.SendAsync(crossReq);
            Assert.Equal(HttpStatusCode.NotFound, crossResp.StatusCode);
        }

        // Unsupported file extension / mime must be rejected (400)
        using (var badReq = BuildAudioUploadRequest(deviceAId, expectedAudioBytes, "malware.exe", "application/octet-stream", "Test", subOwnerA))
        {
            var badResp = await client.SendAsync(badReq);
            Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);
            var badBody = await badResp.Content.ReadAsStringAsync();
            Assert.Contains("Nicht unterstütztes Audioformat", badBody);
        }

        // Valid upload from Owner A triggers ANNOUNCE_AUDIO -> Device A downloads ephemeral blob -> ACK -> 200 OK
        var uploadTask = Task.Run(async () =>
        {
            using var req = BuildAudioUploadRequest(deviceAId, expectedAudioBytes, "aufnahme.ogg", "audio/ogg", "Gleich gibt's Kuchen!", subOwnerA);
            return await client.SendAsync(req);
        });

        var audioCmd = await ReceiveJsonAsync(ws);
        Assert.Equal("ANNOUNCE_AUDIO", audioCmd.RootElement.GetProperty("action").GetString());
        var audioPayload = audioCmd.RootElement.GetProperty("payload");
        var downloadUrl = audioPayload.GetProperty("download_url").GetString()!;
        Assert.StartsWith("/api/device/ephemeral/", downloadUrl);
        Assert.Equal("Gleich gibt's Kuchen!", audioPayload.GetProperty("text").GetString());
        Assert.Equal("🎙️", audioPayload.GetProperty("icon").GetString());

        // Device B must NOT be able to download Device A's ephemeral blob!
        using (var stolenReq = new HttpRequestMessage(HttpMethod.Get, downloadUrl))
        {
            stolenReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", deviceBToken);
            var stolenResp = await client.SendAsync(stolenReq);
            Assert.Equal(HttpStatusCode.NotFound, stolenResp.StatusCode);
        }

        // Device A downloads its own ephemeral blob with Bearer token
        using (var dlReq = new HttpRequestMessage(HttpMethod.Get, downloadUrl))
        {
            dlReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", deviceAToken);
            var dlResp = await client.SendAsync(dlReq);
            Assert.Equal(HttpStatusCode.OK, dlResp.StatusCode);
            Assert.Equal("audio/ogg", dlResp.Content.Headers.ContentType?.MediaType);
            var downloadedBytes = await dlResp.Content.ReadAsByteArrayAsync();
            Assert.Equal(expectedAudioBytes, downloadedBytes);
        }

        // Device A acknowledges ANNOUNCE_AUDIO
        await SendJsonAsync(ws, new
        {
            v = 1,
            id = "ack-audio",
            type = "ACK",
            action = "ANNOUNCE_AUDIO",
            ts = DateTimeOffset.UtcNow,
            reply_to = audioCmd.RootElement.GetProperty("id").GetString(),
            ok = true,
            payload = new { }
        });

        var uploadResp = await uploadTask;
        Assert.Equal(HttpStatusCode.OK, uploadResp.StatusCode);
        var uploadBody = await uploadResp.Content.ReadAsStringAsync();
        Assert.Contains("Sprachnachricht wird jetzt auf der JukePI abgespielt", uploadBody);

        // 5. Live ANNOUNCE_DISMISS
        var dismissTask = Task.Run(async () =>
        {
            using var scope = _factory.Services.CreateScope();
            var announcements = scope.ServiceProvider.GetRequiredService<IAnnouncementService>();
            return await announcements.DismissAsync(householdAId, deviceAId);
        });

        var dismissCmd = await ReceiveJsonAsync(ws);
        Assert.Equal("ANNOUNCE_DISMISS", dismissCmd.RootElement.GetProperty("action").GetString());
        await SendJsonAsync(ws, new
        {
            v = 1,
            id = "ack-dismiss",
            type = "ACK",
            action = "ANNOUNCE_DISMISS",
            ts = DateTimeOffset.UtcNow,
            reply_to = dismissCmd.RootElement.GetProperty("id").GetString(),
            ok = true,
            payload = new { dismissed = true }
        });

        var dismissRes = await dismissTask;
        Assert.True(dismissRes.Succeeded);

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
    }

    [Fact]
    public async Task StorageCleanupService_DeletesExpiredBlobsUploadsPairingsAndOrphanFiles()
    {
        using var fixture = new SqliteDbFixture();
        var tempRoot = Path.Combine(Path.GetTempPath(), $"jb-cleanup-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var expiredBlobRel = "ephemeral/announcements/expired.webm";
            var activeBlobRel = "ephemeral/announcements/active.webm";
            var orphanFilePath = Path.Combine(tempRoot, "ephemeral", "announcements", "orphan.ogg");
            var expiredUploadDirRel = "uploads/expired-session";
            var activeUploadDirRel = "uploads/active-session";

            Directory.CreateDirectory(Path.Combine(tempRoot, "ephemeral", "announcements"));
            Directory.CreateDirectory(Path.Combine(tempRoot, "uploads", "expired-session"));
            Directory.CreateDirectory(Path.Combine(tempRoot, "uploads", "active-session"));

            var expiredBlobPath = Path.Combine(tempRoot, expiredBlobRel.Replace('/', Path.DirectorySeparatorChar));
            var activeBlobPath = Path.Combine(tempRoot, activeBlobRel.Replace('/', Path.DirectorySeparatorChar));
            await File.WriteAllTextAsync(expiredBlobPath, "expired");
            await File.WriteAllTextAsync(activeBlobPath, "active");
            await File.WriteAllTextAsync(orphanFilePath, "orphan");
            File.SetLastWriteTimeUtc(orphanFilePath, DateTime.UtcNow.AddHours(-1));
            await File.WriteAllTextAsync(Path.Combine(tempRoot, "uploads", "expired-session", "chunk0.bin"), "chunk");
            await File.WriteAllTextAsync(Path.Combine(tempRoot, "uploads", "active-session", "chunk0.bin"), "chunk");

            var now = DateTimeOffset.UtcNow;
            await using (var db = fixture.CreateContext())
            {
                var hh = new Household { Name = "Cleanup Haushalt" };
                var dev = new Device
                {
                    Household = hh,
                    Name = "Cleanup Box",
                    HardwareId = "rpi-cleanup",
                    TokenHash = TokenCrypto.Sha256Hex("jb_dev_cleanup")
                };
                db.AddRange(hh, dev);

                db.EphemeralBlobs.AddRange(
                    new EphemeralBlob
                    {
                        Device = dev,
                        Purpose = AnnouncementService.AnnouncementAudioPurpose,
                        StorageKey = expiredBlobRel,
                        MimeType = "audio/webm",
                        SizeBytes = 7,
                        ExpiresAt = now.AddMinutes(-2)
                    },
                    new EphemeralBlob
                    {
                        Device = dev,
                        Purpose = AnnouncementService.AnnouncementAudioPurpose,
                        StorageKey = activeBlobRel,
                        MimeType = "audio/webm",
                        SizeBytes = 6,
                        ExpiresAt = now.AddMinutes(5)
                    });

                db.UploadSessions.AddRange(
                    new UploadSession
                    {
                        Household = hh,
                        TotalExpectedBytes = 1000,
                        TempPath = expiredUploadDirRel,
                        Status = UploadSessionStatus.Open,
                        ExpiresAt = now.AddMinutes(-10)
                    },
                    new UploadSession
                    {
                        Household = hh,
                        TotalExpectedBytes = 2000,
                        TempPath = activeUploadDirRel,
                        Status = UploadSessionStatus.Open,
                        ExpiresAt = now.AddMinutes(30)
                    },
                    new UploadSession
                    {
                        Household = hh,
                        TotalExpectedBytes = 500,
                        TempPath = "uploads/old-cancelled",
                        Status = UploadSessionStatus.Cancelled,
                        ExpiresAt = now.AddHours(-48)
                    });

                db.PairingSessions.AddRange(
                    new PairingSession
                    {
                        Code = "111222",
                        HardwareId = "rpi-1",
                        PollSecretHash = TokenCrypto.Sha256Hex("ps1"),
                        Status = PairingSessionStatus.Approved,
                        OneTimeTokenProtected = "secret-protected",
                        ExpiresAt = now.AddMinutes(-5)
                    },
                    new PairingSession
                    {
                        Code = "333444",
                        HardwareId = "rpi-2",
                        PollSecretHash = TokenCrypto.Sha256Hex("ps2"),
                        Status = PairingSessionStatus.Pending,
                        ExpiresAt = now.AddMinutes(8)
                    },
                    new PairingSession
                    {
                        Code = "555666",
                        HardwareId = "rpi-3",
                        PollSecretHash = TokenCrypto.Sha256Hex("ps3"),
                        Status = PairingSessionStatus.Consumed,
                        ExpiresAt = now.AddHours(-36)
                    });

                await db.SaveChangesAsync();
            }

            var cleanupService = new StorageCleanupService(
                fixture,
                Microsoft.Extensions.Options.Options.Create(new StorageOptions { RootPath = tempRoot, EphemeralBlobTtlMinutes = 5 }),
                NullLogger<StorageCleanupService>.Instance);

            var report = await cleanupService.CleanupOnceAsync();

            Assert.Equal(1, report.DeletedEphemeralBlobs);
            Assert.Equal(1, report.ExpiredUploadSessions);
            Assert.Equal(1, report.PurgedUploadSessions);
            Assert.Equal(1, report.ExpiredPairingSessions);
            Assert.Equal(1, report.PurgedPairingSessions);
            Assert.Equal(1, report.DeletedOrphanFiles);

            Assert.False(File.Exists(expiredBlobPath));
            Assert.True(File.Exists(activeBlobPath));
            Assert.False(File.Exists(orphanFilePath));
            Assert.False(Directory.Exists(Path.Combine(tempRoot, "uploads", "expired-session")));
            Assert.True(Directory.Exists(Path.Combine(tempRoot, "uploads", "active-session")));

            await using (var db = fixture.CreateContext())
            {
                Assert.Single(await db.EphemeralBlobs.ToListAsync());
                var expiredPairing = await db.PairingSessions.FirstAsync(p => p.Code == "111222");
                Assert.Equal(PairingSessionStatus.Expired, expiredPairing.Status);
                Assert.Null(expiredPairing.OneTimeTokenProtected);
                Assert.False(await db.PairingSessions.AnyAsync(p => p.Code == "555666"));
                Assert.True(await db.PairingSessions.AnyAsync(p => p.Code == "333444" && p.Status == PairingSessionStatus.Pending));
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

    [Fact]
    public async Task AnnouncePageAndVoiceRecorderScript_RenderCleanlyWithPresetsAndLiveBanner()
    {
        var sub = $"kc|c4-ui-{Guid.NewGuid():N}";
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var user = new User { AuthSubject = sub, Email = "announce@test.de", DisplayName = "Mama Announce" };
            var hh = new Household { Name = "Durchsage Haushalt" };
            db.AddRange(user, hh);
            db.HouseholdMembers.Add(new HouseholdMember { Household = hh, User = user, Role = HouseholdRole.Owner });
            db.Devices.Add(new Device
            {
                Household = hh,
                Name = "Kinderzimmer Box",
                HardwareId = "rpi-c4-ui",
                TokenHash = TokenCrypto.Sha256Hex($"jb_dev_c4_ui_{Guid.NewGuid():N}"),
                IsOnline = true,
                ReportedStatusJson = "{\"screen_mode\":\"player\",\"announcement\":{\"active\":true,\"text\":\"Essen ist fertig!\",\"icon\":\"🍽️\",\"phase\":\"playing\"}}"
            });
            await db.SaveChangesAsync();
        }

        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Test-User-Sub", sub);
        client.DefaultRequestHeaders.Add("X-Test-User-Name", "Mama Announce");

        var pageResp = await client.GetAsync("/announce");
        Assert.Equal(HttpStatusCode.OK, pageResp.StatusCode);
        var html = WebUtility.HtmlDecode(await pageResp.Content.ReadAsStringAsync());
        Assert.Contains("Eltern-Durchsagen", html);
        Assert.Contains("Schnell-Durchsagen", html);
        Assert.Contains("Essen ist fertig!", html);
        Assert.Contains("Zähneputzen", html);
        Assert.Contains("Freitext vorlesen", html);
        Assert.Contains("Persönliche Sprachnachricht", html);
        Assert.Contains("Aktive Durchsage auf Kinderzimmer Box", html);
        Assert.Contains("Durchsage beenden", html);

        var jsResp = await client.GetAsync("/js/voiceRecorder.js");
        Assert.Equal(HttpStatusCode.OK, jsResp.StatusCode);
        var jsBody = await jsResp.Content.ReadAsStringAsync();
        Assert.Contains("startRecording", jsBody);
        Assert.Contains("uploadRecordedAudio", jsBody);
    }

    private static HttpRequestMessage BuildAudioUploadRequest(
        Guid deviceId,
        byte[] audioBytes,
        string fileName,
        string contentType,
        string caption,
        string userSub)
    {
        var content = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(audioBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        content.Add(fileContent, "file", fileName);
        content.Add(new StringContent(caption), "text");
        content.Add(new StringContent("🎙️"), "icon");
        content.Add(new StringContent("true"), "resume_playback");

        var req = new HttpRequestMessage(HttpMethod.Post, $"/api/devices/{deviceId:D}/announce/audio")
        {
            Content = content
        };
        req.Headers.Add("X-Test-User-Sub", userSub);
        req.Headers.Add("X-Test-User-Name", "TestParent");
        return req;
    }

    private static async Task SendJsonAsync(WebSocket ws, object payload)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
    }

    private static async Task<JsonDocument> ReceiveJsonAsync(WebSocket ws)
    {
        var buffer = new byte[8192];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = await ws.ReceiveAsync(buffer, cts.Token);
        var json = Encoding.UTF8.GetString(buffer, 0, result.Count);
        return JsonDocument.Parse(json);
    }
}
