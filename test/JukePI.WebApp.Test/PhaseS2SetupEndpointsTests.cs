using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JukePI.WebApp.Data;
using JukePI.WebApp.Data.Entities;
using JukePI.WebApp.Realtime;
using JukePI.WebApp.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace JukePI.WebApp.Test;

public sealed class PhaseS2SetupEndpointsTests
{
    private static async Task<(Guid HouseholdId, Guid UserId, string RawToken)> CreateSeededTokenAsync(
        SetupTestWebApplicationFactory factory,
        string deviceName = "Kinderzimmer")
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var provisioning = scope.ServiceProvider.GetRequiredService<IProvisioningService>();

        var user = new User
        {
            AuthSubject = $"kc|s2-{Guid.NewGuid():N}",
            Email = $"s2-{Guid.NewGuid():N}@test.de",
            DisplayName = "Elternteil S2"
        };
        var household = new Household { Name = "Familie Setup" };
        db.AddRange(user, household);
        db.HouseholdMembers.Add(new HouseholdMember
        {
            Household = household,
            User = user,
            Role = HouseholdRole.Owner
        });
        await db.SaveChangesAsync();

        var created = await provisioning.CreateTokenAsync(
            household.Id,
            user.Id,
            deviceName,
            installPiper: true,
            autoReboot: true);
        Assert.True(created.Succeeded);
        return (household.Id, user.Id, created.RawToken!);
    }

    [Fact]
    public async Task BootstrapScript_Returns200AnonymouslyWithStrictLfLineEndings()
    {
        using var factory = new SetupTestWebApplicationFactory(populateBundle: true);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "10.2.0.1");

        var response = await client.GetAsync("/api/setup/bootstrap.sh");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/x-shellscript", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("utf-8", response.Content.Headers.ContentType?.CharSet);
        Assert.True(response.Headers.CacheControl?.NoStore ?? false);

        var body = await response.Content.ReadAsStringAsync();
        Assert.StartsWith("#!/usr/bin/env bash\n", body);
        Assert.DoesNotContain("\r\n", body);
        Assert.DoesNotContain("\r", body);
    }

    [Fact]
    public async Task ValidateEndpoint_ChecksBearerTokenAndReturnsBundleMetadata()
    {
        using var factory = new SetupTestWebApplicationFactory(populateBundle: true);
        var (_, _, rawToken) = await CreateSeededTokenAsync(factory, "Spielzimmer");

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "10.2.0.2");

        // Missing Authorization header -> 401
        var noAuth = await client.PostAsync("/api/setup/validate", content: null);
        Assert.Equal(HttpStatusCode.Unauthorized, noAuth.StatusCode);

        // Invalid token -> 401 with snake_case error payload
        using (var badReq = new HttpRequestMessage(HttpMethod.Post, "/api/setup/validate"))
        {
            badReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "jb_prov_invalid_token");
            var badResp = await client.SendAsync(badReq);
            Assert.Equal(HttpStatusCode.Unauthorized, badResp.StatusCode);
            using var badDoc = JsonDocument.Parse(await badResp.Content.ReadAsStringAsync());
            Assert.Equal("invalid_or_expired_token", badDoc.RootElement.GetProperty("error").GetString());
        }

        // Valid provisioning token -> 200 with metadata (does not consume token)
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/setup/validate"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", rawToken);
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            Assert.True(root.GetProperty("valid").GetBoolean());
            Assert.Equal("Spielzimmer", root.GetProperty("device_name").GetString());
            Assert.Equal("Familie Setup", root.GetProperty("household_name").GetString());
            Assert.Equal("https://setup.jukepi.test", root.GetProperty("server_url").GetString());
            Assert.True(root.GetProperty("bundle_available").GetBoolean());
            Assert.Equal("3.1.0", root.GetProperty("bundle_version").GetString());
            Assert.Equal(factory.ExpectedBundleSha256, root.GetProperty("bundle_sha256").GetString());
            Assert.Equal(factory.ExpectedBundleSizeBytes, root.GetProperty("bundle_size_bytes").GetInt64());
        }
    }

    [Fact]
    public async Task BundleAndSha256Endpoints_RequireAuthAcceptProvAndDevTokensAndMatchPayloadHash()
    {
        using var factory = new SetupTestWebApplicationFactory(populateBundle: true);
        var (_, _, provToken) = await CreateSeededTokenAsync(factory, "Wohnzimmer");

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "10.2.0.3");

        // Anonymous requests -> 401
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/setup/bundle.tar.gz")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/setup/bundle.sha256")).StatusCode);

        // Authorized with jb_prov_... token -> 200 and matching SHA-256
        string shaFromEndpoint;
        using (var shaReq = new HttpRequestMessage(HttpMethod.Get, "/api/setup/bundle.sha256"))
        {
            shaReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", provToken);
            var shaResp = await client.SendAsync(shaReq);
            Assert.Equal(HttpStatusCode.OK, shaResp.StatusCode);
            Assert.Equal("text/plain", shaResp.Content.Headers.ContentType?.MediaType);
            shaFromEndpoint = (await shaResp.Content.ReadAsStringAsync()).Trim();
            Assert.Equal(factory.ExpectedBundleSha256, shaFromEndpoint);
        }

        using (var bundleReq = new HttpRequestMessage(HttpMethod.Get, "/api/setup/bundle.tar.gz"))
        {
            bundleReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", provToken);
            var bundleResp = await client.SendAsync(bundleReq);
            Assert.Equal(HttpStatusCode.OK, bundleResp.StatusCode);
            Assert.Equal("application/gzip", bundleResp.Content.Headers.ContentType?.MediaType);
            Assert.Equal(factory.ExpectedBundleSha256, bundleResp.Headers.GetValues("X-Bundle-Sha256").Single());
            Assert.Equal("3.1.0", bundleResp.Headers.GetValues("X-Bundle-Version").Single());
            Assert.Contains("bytes", bundleResp.Headers.AcceptRanges);

            var payloadBytes = await bundleResp.Content.ReadAsByteArrayAsync();
            var computedSha = Convert.ToHexStringLower(SHA256.HashData(payloadBytes));
            Assert.Equal(shaFromEndpoint, computedSha);
        }

        // Claim token to obtain jb_dev_... token
        string deviceToken;
        using (var claimReq = new HttpRequestMessage(HttpMethod.Post, "/api/setup/claim"))
        {
            claimReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", provToken);
            claimReq.Content = JsonContent.Create(new { hardware_id = "rpi-s2-bundle", software_version = "3.1.0" });
            var claimResp = await client.SendAsync(claimReq);
            Assert.Equal(HttpStatusCode.OK, claimResp.StatusCode);
            using var claimDoc = JsonDocument.Parse(await claimResp.Content.ReadAsStringAsync());
            deviceToken = claimDoc.RootElement.GetProperty("device_token").GetString()!;
            Assert.StartsWith("jb_dev_", deviceToken);
        }

        // Consumed jb_prov_... is rejected, whereas jb_dev_... is authorized for bundle & sha256
        using (var consumedReq = new HttpRequestMessage(HttpMethod.Get, "/api/setup/bundle.tar.gz"))
        {
            consumedReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", provToken);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(consumedReq)).StatusCode);
        }

        using (var devBundleReq = new HttpRequestMessage(HttpMethod.Get, "/api/setup/bundle.tar.gz"))
        {
            devBundleReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", deviceToken);
            var devResp = await client.SendAsync(devBundleReq);
            Assert.Equal(HttpStatusCode.OK, devResp.StatusCode);
            var bytes = await devResp.Content.ReadAsByteArrayAsync();
            Assert.Equal(factory.ExpectedBundleSha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        }

        using (var devShaReq = new HttpRequestMessage(HttpMethod.Get, "/api/setup/bundle.sha256"))
        {
            devShaReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", deviceToken);
            var devShaResp = await client.SendAsync(devShaReq);
            Assert.Equal(HttpStatusCode.OK, devShaResp.StatusCode);
            Assert.Equal(factory.ExpectedBundleSha256, (await devShaResp.Content.ReadAsStringAsync()).Trim());
        }
    }

    [Fact]
    public async Task ClaimEndpoint_EndToEndConnectsDeviceWebSocketAndRejectsSecondClaim()
    {
        using var factory = new SetupTestWebApplicationFactory(populateBundle: true);
        var (householdId, _, provToken) = await CreateSeededTokenAsync(factory, "Kinderzimmer Neu");

        var eventBus = factory.Services.GetRequiredService<IDeviceEventBus>();
        var events = new List<DeviceRealtimeEvent>();
        using var sub = eventBus.Subscribe(householdId, e => { lock (events) { events.Add(e); } });

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "10.2.0.4");

        // Missing hardware_id -> 400 without consuming token
        using (var missingHwReq = new HttpRequestMessage(HttpMethod.Post, "/api/setup/claim"))
        {
            missingHwReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", provToken);
            missingHwReq.Content = JsonContent.Create(new { hardware_id = "  ", software_version = "3.1.0" });
            Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(missingHwReq)).StatusCode);
        }

        // Valid claim -> 200 with device_id, device_name, device_token, server_url
        Guid deviceId;
        string deviceToken;
        using (var claimReq = new HttpRequestMessage(HttpMethod.Post, "/api/setup/claim"))
        {
            claimReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", provToken);
            claimReq.Content = JsonContent.Create(new
            {
                hardware_id = "rpi-10000000s2test",
                software_version = "3.1.0"
            });
            var claimResp = await client.SendAsync(claimReq);
            Assert.Equal(HttpStatusCode.OK, claimResp.StatusCode);

            using var doc = JsonDocument.Parse(await claimResp.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            deviceId = root.GetProperty("device_id").GetGuid();
            Assert.Equal("Kinderzimmer Neu", root.GetProperty("device_name").GetString());
            deviceToken = root.GetProperty("device_token").GetString()!;
            Assert.StartsWith("jb_dev_", deviceToken);
            Assert.Equal("https://setup.jukepi.test", root.GetProperty("server_url").GetString());
        }

        lock (events)
        {
            Assert.Contains(events, e => e is DevicePairedEvent p && p.DeviceId == deviceId && p.DeviceName == "Kinderzimmer Neu");
        }

        // Second claim with same provisioning token -> 401
        using (var secondClaimReq = new HttpRequestMessage(HttpMethod.Post, "/api/setup/claim"))
        {
            secondClaimReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", provToken);
            secondClaimReq.Content = JsonContent.Create(new
            {
                hardware_id = "rpi-10000000s2test",
                software_version = "3.1.0"
            });
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(secondClaimReq)).StatusCode);
        }

        // Immediate WebSocket connection to /ws/device using the claimed device_token works end-to-end
        var wsClient = factory.Server.CreateWebSocketClient();
        wsClient.ConfigureRequest = req => req.Headers.Authorization = $"Bearer {deviceToken}";
        using var ws = await wsClient.ConnectAsync(new Uri(factory.Server.BaseAddress, "/ws/device"), CancellationToken.None);
        Assert.Equal(WebSocketState.Open, ws.State);

        var hello = new
        {
            v = 1,
            id = "s2-hello-1",
            type = "EVENT",
            action = "DEVICE_HELLO",
            ts = DateTimeOffset.UtcNow,
            reply_to = (string?)null,
            ok = true,
            error = (string?)null,
            payload = new
            {
                software_version = "3.1.0",
                disk_free_bytes = 12_000_000_000L,
                disk_total_bytes = 32_000_000_000L,
                alarm_sounds = Array.Empty<object>(),
                status = new { screen_mode = "idle", is_playing = false, virtual_volume = 40 }
            }
        };
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(hello));
        await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);

        var recvBuf = new byte[4096];
        var ackRecv = await ws.ReceiveAsync(recvBuf, CancellationToken.None);
        Assert.Equal(WebSocketMessageType.Text, ackRecv.MessageType);
        using (var ackDoc = JsonDocument.Parse(Encoding.UTF8.GetString(recvBuf, 0, ackRecv.Count)))
        {
            Assert.Equal("ACK", ackDoc.RootElement.GetProperty("type").GetString());
            Assert.Equal("s2-hello-1", ackDoc.RootElement.GetProperty("reply_to").GetString());
            Assert.True(ackDoc.RootElement.GetProperty("ok").GetBoolean());
        }

        lock (events)
        {
            Assert.Contains(events, e => e is DevicePresenceChangedEvent p && p.DeviceId == deviceId && p.IsOnline);
        }
    }

    [Fact]
    public async Task MissingBundleDirectoryFiles_Return503ServiceUnavailable()
    {
        using var factory = new SetupTestWebApplicationFactory(populateBundle: false);
        var (_, _, provToken) = await CreateSeededTokenAsync(factory, "No Bundle Box");

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "10.2.0.5");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/api/setup/bootstrap.sh")).StatusCode);

        using (var valReq = new HttpRequestMessage(HttpMethod.Post, "/api/setup/validate"))
        {
            valReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", provToken);
            var valResp = await client.SendAsync(valReq);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, valResp.StatusCode);
            using var doc = JsonDocument.Parse(await valResp.Content.ReadAsStringAsync());
            Assert.Equal("bundle_unavailable", doc.RootElement.GetProperty("error").GetString());
        }

        using (var bundleReq = new HttpRequestMessage(HttpMethod.Get, "/api/setup/bundle.tar.gz"))
        {
            bundleReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", provToken);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.SendAsync(bundleReq)).StatusCode);
        }
    }

    private sealed class SetupTestWebApplicationFactory : WebApplicationFactory<Program>
    {
        private readonly SqliteConnection _sqliteConnection;
        private readonly string _tempRootPath;
        private readonly string _bundleDir;

        public string ExpectedBundleSha256 { get; } = string.Empty;
        public long ExpectedBundleSizeBytes { get; }

        public SetupTestWebApplicationFactory(bool populateBundle)
        {
            _sqliteConnection = new SqliteConnection("DataSource=:memory:");
            _sqliteConnection.Open();
            _tempRootPath = Path.Combine(Path.GetTempPath(), $"jb-s2-test-{Guid.NewGuid():N}");
            _bundleDir = Path.Combine(_tempRootPath, "pi-bundle");
            Directory.CreateDirectory(_bundleDir);

            if (populateBundle)
            {
                var samplePayload = Encoding.UTF8.GetBytes("synthetic-gzip-payload-for-phase-s2-integration-test");
                var bundlePath = Path.Combine(_bundleDir, PiBundleProvider.BundleFileName);
                File.WriteAllBytes(bundlePath, samplePayload);

                ExpectedBundleSizeBytes = samplePayload.Length;
                ExpectedBundleSha256 = Convert.ToHexStringLower(SHA256.HashData(samplePayload));

                File.WriteAllText(
                    Path.Combine(_bundleDir, PiBundleProvider.Sha256FileName),
                    ExpectedBundleSha256 + "\n",
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

                var manifestJson = JsonSerializer.Serialize(new
                {
                    version = "3.1.0",
                    sha256 = ExpectedBundleSha256,
                    size_bytes = ExpectedBundleSizeBytes,
                    built_at_utc = DateTimeOffset.UtcNow.ToString("O")
                });
                File.WriteAllText(
                    Path.Combine(_bundleDir, PiBundleProvider.ManifestFileName),
                    manifestJson,
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

                // Intentionally include CRLF on disk to verify PiBundleProvider/endpoint normalizes to strict LF.
                var scriptWithCrlf = "#!/usr/bin/env bash\r\nset -euo pipefail\r\necho \"JukePI Setup\"\r\n";
                File.WriteAllText(
                    Path.Combine(_bundleDir, PiBundleProvider.BootstrapFileName),
                    scriptWithCrlf,
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Database:AutoMigrate"] = "false",
                    ["Cloud:PublicBaseUrl"] = "https://setup.jukepi.test",
                    ["Auth:Mode"] = "Local",
                    ["Auth:Oidc:Authority"] = "",
                    ["Auth:Oidc:ClientId"] = "",
                    ["Auth:Oidc:ClientSecret"] = "",
                    ["Storage:RootPath"] = Path.Combine(_tempRootPath, "storage"),
                    ["Storage:DataProtectionKeysPath"] = Path.Combine(_tempRootPath, "dpkeys"),
                    ["Setup:BundleDirectory"] = _bundleDir
                });
            });

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<AppDbContext>>();
                services.RemoveAll<IDbContextOptionsConfiguration<AppDbContext>>();
                services.RemoveAll<IDbContextFactory<AppDbContext>>();
                services.RemoveAll<AppDbContext>();

                services.AddDbContextFactory<AppDbContext>(options =>
                    options.UseSqlite(_sqliteConnection));
                services.AddScoped(sp =>
                    sp.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext());

                using var sp = services.BuildServiceProvider();
                using var scope = sp.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.Database.EnsureCreated();
            });
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                _sqliteConnection.Dispose();
                try
                {
                    if (Directory.Exists(_tempRootPath))
                    {
                        Directory.Delete(_tempRootPath, recursive: true);
                    }
                }
                catch
                {
                    // Ignore temp directory cleanup errors on test shutdown.
                }
            }
        }
    }
}
