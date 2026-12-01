using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JukePI.WebApp.Auth;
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
using JukePI.Shared.Protocol;

namespace JukePI.WebApp.Test;

public sealed class DeviceOtaUpdateTests
{
    [Theory]
    [InlineData("3.1.0", "3.2.0", -1)]
    [InlineData("v3.1.0", "3.2.0", -1)]
    [InlineData("3.2.0", "3.2.0", 0)]
    [InlineData("v3.2.0", "3.2.0", 0)]
    [InlineData("3.10.0", "3.2.0", 1)]
    [InlineData("3.2.0-rc1", "3.2.0", -1)]
    [InlineData("3.2.0", "3.2.0-rc1", 1)]
    [InlineData("", "3.2.0", -1)]
    public void CompareVersions_HandlesSemVerCorrectly(string current, string target, int expectedSign)
    {
        var actual = DeviceOtaService.CompareVersions(current, target);
        Assert.Equal(expectedSign, Math.Sign(actual));
    }

    [Fact]
    public async Task OtaUpdate_EndToEndLifecycle_SemVerDetection_BundleDownload_AndPostRestartReconnect()
    {
        using var factory = new OtaTestWebApplicationFactory(bundleVersion: "3.2.0");
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "10.9.0.1");

        var devToken = $"jb_dev_ota_{Guid.NewGuid():N}";
        Guid householdId;
        Guid foreignHouseholdId;
        Guid deviceId;

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var userA = new User { AuthSubject = $"kc|ota-a-{Guid.NewGuid():N}", Email = "ota-a@test.de", DisplayName = "Mama" };
            var userB = new User { AuthSubject = $"kc|ota-b-{Guid.NewGuid():N}", Email = "ota-b@test.de", DisplayName = "Fremd" };
            var hhA = new Household { Name = "OTA Haushalt A" };
            var hhB = new Household { Name = "OTA Haushalt B" };
            var device = new Device
            {
                Household = hhA,
                Name = "Kinderzimmer Pi",
                HardwareId = "rpi-ota-1",
                TokenHash = TokenCrypto.Sha256Hex(devToken),
                SoftwareVersion = "3.1.0"
            };
            db.AddRange(userA, userB, hhA, hhB, device);
            db.HouseholdMembers.AddRange(
                new HouseholdMember { Household = hhA, User = userA, Role = HouseholdRole.Owner },
                new HouseholdMember { Household = hhB, User = userB, Role = HouseholdRole.Owner });
            await db.SaveChangesAsync();

            householdId = hhA.Id;
            foreignHouseholdId = hhB.Id;
            deviceId = device.Id;
        }

        // 1. Box connects via WebSocket with old version 3.1.0
        var wsClient = factory.Server.CreateWebSocketClient();
        wsClient.ConfigureRequest = req => req.Headers.Authorization = $"Bearer {devToken}";
        using var ws1 = await wsClient.ConnectAsync(new Uri("ws://localhost/ws/device"), CancellationToken.None);

        await SendWsEventAsync(ws1, DeviceActions.DeviceHello, new
        {
            software_version = "3.1.0",
            installed_bundle_sha256 = new string('0', 64)
        });
        await ReceiveTextAsync(ws1); // DEVICE_HELLO ACK

        // 2. Verify OTA status & tenant isolation
        Guid otaJobId;
        using (var scope = factory.Services.CreateScope())
        {
            var otaService = scope.ServiceProvider.GetRequiredService<IDeviceOtaService>();

            Assert.Null(await otaService.GetDeviceOtaStatusAsync(foreignHouseholdId, deviceId));
            var foreignStart = await otaService.StartOtaUpdateAsync(foreignHouseholdId, deviceId);
            Assert.False(foreignStart.Succeeded);

            var status = await otaService.GetDeviceOtaStatusAsync(householdId, deviceId);
            Assert.NotNull(status);
            Assert.True(status!.BundleAvailable);
            Assert.True(status.UpdateAvailable);
            Assert.Equal("3.1.0", status.CurrentVersion);
            Assert.Equal("3.2.0", status.TargetVersion);
            Assert.Equal(factory.BundleSha256, status.TargetSha256);

            // Start OTA update
            var startRes = await otaService.StartOtaUpdateAsync(householdId, deviceId);
            Assert.True(startRes.Succeeded);
            Assert.NotNull(startRes.JobId);
            otaJobId = startRes.JobId!.Value;
        }

        // 3. Device polls GET /api/device/sync/jobs and gets priority-5 ota_update job
        using (var jobsReq = new HttpRequestMessage(HttpMethod.Get, "/api/device/sync/jobs"))
        {
            jobsReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", devToken);
            var jobsResp = await client.SendAsync(jobsReq);
            Assert.Equal(HttpStatusCode.OK, jobsResp.StatusCode);
            using var doc = JsonDocument.Parse(await jobsResp.Content.ReadAsStringAsync());
            var job = Assert.Single(doc.RootElement.GetProperty("jobs").EnumerateArray());
            Assert.Equal(otaJobId, job.GetProperty("id").GetGuid());
            Assert.Equal("ota_update", job.GetProperty("job_type").GetString());
            Assert.Equal(5, job.GetProperty("priority").GetInt32());
            Assert.Equal("3.2.0", job.GetProperty("payload").GetProperty("target_version").GetString());
            Assert.Equal(factory.BundleSha256, job.GetProperty("payload").GetProperty("sha256").GetString());
        }

        // 4. Device downloads bundle via /api/setup/bundle.tar.gz using jb_dev_... token and verifies SHA-256
        using (var dlReq = new HttpRequestMessage(HttpMethod.Get, "/api/setup/bundle.tar.gz"))
        {
            dlReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", devToken);
            var dlResp = await client.SendAsync(dlReq);
            Assert.Equal(HttpStatusCode.OK, dlResp.StatusCode);
            var bytes = await dlResp.Content.ReadAsByteArrayAsync();
            var actualSha = Convert.ToHexStringLower(SHA256.HashData(bytes));
            Assert.Equal(factory.BundleSha256, actualSha);
        }

        // 5. Device emits SYNC_PROGRESS and SYNC_JOB_RESULT(completed), then disconnects & reconnects as v3.2.0
        await SendWsEventAsync(ws1, DeviceActions.SyncProgress, new
        {
            job_id = otaJobId.ToString("D"),
            stage = "installing",
            current_file = "jukepi/",
            completed_files = 0,
            total_files = 1,
            bytes_downloaded = factory.BundleBytes.Length,
            bytes_total = factory.BundleBytes.Length,
            percent = 85
        });

        await SendWsEventAsync(ws1, DeviceActions.SyncJobResult, new
        {
            job_id = otaJobId.ToString("D"),
            status = "completed"
        });

        await Task.Delay(150);
        await ws1.CloseAsync(WebSocketCloseStatus.NormalClosure, "restarting", CancellationToken.None);

        // Box comes back online after systemd restart with new version & bundle SHA-256!
        using var ws2 = await wsClient.ConnectAsync(new Uri("ws://localhost/ws/device"), CancellationToken.None);
        await SendWsEventAsync(ws2, DeviceActions.DeviceHello, new
        {
            software_version = "3.2.0",
            installed_bundle_sha256 = factory.BundleSha256
        });
        await ReceiveTextAsync(ws2);

        // 6. Verify OTA status is now up to date, normal start rejected, force reinstall allowed
        using (var scope = factory.Services.CreateScope())
        {
            var otaService = scope.ServiceProvider.GetRequiredService<IDeviceOtaService>();
            var status = await otaService.GetDeviceOtaStatusAsync(householdId, deviceId);
            Assert.NotNull(status);
            Assert.Equal("3.2.0", status!.CurrentVersion);
            Assert.Equal(factory.BundleSha256, status.InstalledBundleSha256);
            Assert.False(status.UpdateAvailable);
            Assert.Null(status.ActiveJobId);
            Assert.NotNull(status.LastCompletedAt);

            var noop = await otaService.StartOtaUpdateAsync(householdId, deviceId, force: false);
            Assert.False(noop.Succeeded);

            var forced = await otaService.StartOtaUpdateAsync(householdId, deviceId, force: true);
            Assert.True(forced.Succeeded);
            Assert.NotNull(forced.JobId);

            // Pending OTA job can be cancelled
            var cancelled = await otaService.CancelPendingOtaUpdateAsync(householdId, deviceId, forced.JobId!.Value);
            Assert.True(cancelled);
        }

        await ws2.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
    }

    private static async Task SendWsEventAsync(WebSocket ws, string action, object payload)
    {
        var envelope = new
        {
            v = 1,
            id = Guid.NewGuid().ToString(),
            type = "EVENT",
            action,
            ts = DateTimeOffset.UtcNow,
            payload
        };
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(envelope));
        await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
    }

    private static async Task<string> ReceiveTextAsync(WebSocket ws)
    {
        var buffer = new byte[4096];
        var res = await ws.ReceiveAsync(buffer, CancellationToken.None);
        return Encoding.UTF8.GetString(buffer, 0, res.Count);
    }

    private sealed class OtaTestWebApplicationFactory : WebApplicationFactory<Program>
    {
        private readonly SqliteConnection _sqliteConnection;
        private readonly string _tempRoot;

        public byte[] BundleBytes { get; }
        public string BundleSha256 { get; }

        public OtaTestWebApplicationFactory(string bundleVersion)
        {
            _sqliteConnection = new SqliteConnection("DataSource=:memory:");
            _sqliteConnection.Open();

            _tempRoot = Path.Combine(Path.GetTempPath(), $"jukepi-ota-test-{Guid.NewGuid():N}");
            var bundleDir = Path.Combine(_tempRoot, "pi-bundle");
            Directory.CreateDirectory(bundleDir);
            Directory.CreateDirectory(Path.Combine(_tempRoot, "storage"));
            Directory.CreateDirectory(Path.Combine(_tempRoot, "dpkeys"));

            BundleBytes = Encoding.UTF8.GetBytes("FAKE-GZIP-OTA-BUNDLE-" + Guid.NewGuid().ToString("N"));
            BundleSha256 = Convert.ToHexStringLower(SHA256.HashData(BundleBytes));

            File.WriteAllBytes(Path.Combine(bundleDir, PiBundleProvider.BundleFileName), BundleBytes);
            File.WriteAllText(Path.Combine(bundleDir, PiBundleProvider.Sha256FileName), BundleSha256 + "\n");
            File.WriteAllText(
                Path.Combine(bundleDir, PiBundleProvider.ManifestFileName),
                JsonSerializer.Serialize(new
                {
                    version = bundleVersion,
                    sha256 = BundleSha256,
                    size_bytes = BundleBytes.Length,
                    built_at_utc = DateTimeOffset.UtcNow
                }));
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Database:AutoMigrate"] = "false",
                    ["Cloud:PublicBaseUrl"] = "https://ota.jukepi.test",
                    ["Storage:RootPath"] = Path.Combine(_tempRoot, "storage"),
                    ["Storage:DataProtectionKeysPath"] = Path.Combine(_tempRoot, "dpkeys"),
                    ["Setup:BundleDirectory"] = Path.Combine(_tempRoot, "pi-bundle")
                });
            });

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<AppDbContext>>();
                services.RemoveAll<IDbContextFactory<AppDbContext>>();
                services.RemoveAll<IDbContextOptionsConfiguration<AppDbContext>>();
                services.RemoveAll<AppDbContext>();

                services.AddDbContextFactory<AppDbContext>(options => options.UseSqlite(_sqliteConnection));
                services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext());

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
                try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
            }
        }
    }
}
