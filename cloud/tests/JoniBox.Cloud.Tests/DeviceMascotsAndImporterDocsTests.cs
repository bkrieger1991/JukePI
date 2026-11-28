using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using JoniBox.Cloud.Web.Auth;
using JoniBox.Cloud.Web.Data;
using JoniBox.Cloud.Web.Data.Entities;
using JoniBox.Cloud.Web.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace JoniBox.Cloud.Tests;

public sealed class DeviceMascotsAndImporterDocsTests : IClassFixture<WebAppIntegrationTests.TestWebApplicationFactory>
{
    private readonly WebAppIntegrationTests.TestWebApplicationFactory _factory;

    public DeviceMascotsAndImporterDocsTests(WebAppIntegrationTests.TestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task MascotUploadResetDeviceDownloadAndTenantIsolation_WorkEndToEnd()
    {
        var subA = $"kc|mascot-a-{Guid.NewGuid():N}";
        var subB = $"kc|mascot-b-{Guid.NewGuid():N}";
        var deviceTokenA1 = $"jb_dev_{Guid.NewGuid():N}";
        var deviceTokenA2 = $"jb_dev_{Guid.NewGuid():N}";

        Guid deviceA1Id;
        Guid deviceA2Id;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var userA = new User { OidcSub = subA, Email = "mascot-a@test.de", DisplayName = "Mama A" };
            var userB = new User { OidcSub = subB, Email = "mascot-b@test.de", DisplayName = "Papa B" };
            var hhA = new Household { Name = "Haushalt A" };
            var hhB = new Household { Name = "Haushalt B" };

            var devA1 = new Device
            {
                Household = hhA,
                Name = "Jonibox",
                HardwareId = "hw-m-a1",
                TokenHash = TokenCrypto.Sha256Hex(deviceTokenA1)
            };
            var devA2 = new Device
            {
                Household = hhA,
                Name = "Kinderzimmer",
                HardwareId = "hw-m-a2",
                TokenHash = TokenCrypto.Sha256Hex(deviceTokenA2)
            };

            db.AddRange(userA, userB, hhA, hhB, devA1, devA2);
            db.HouseholdMembers.AddRange(
                new HouseholdMember { Household = hhA, User = userA, Role = HouseholdRole.Owner },
                new HouseholdMember { Household = hhB, User = userB, Role = HouseholdRole.Owner });
            await db.SaveChangesAsync();

            deviceA1Id = devA1.Id;
            deviceA2Id = devA2.Id;
        }

        using var clientA = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        clientA.DefaultRequestHeaders.Add("X-Test-User-Sub", subA);
        clientA.DefaultRequestHeaders.Add("X-Test-User-Name", "Mama A");

        using var clientB = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        clientB.DefaultRequestHeaders.Add("X-Test-User-Sub", subB);
        clientB.DefaultRequestHeaders.Add("X-Test-User-Name", "Papa B");

        // 1. Default preview works for all 4 slots and produces 800x480 images
        foreach (var slot in new[] { "idle_day", "idle_evening", "bedtime", "kiosk" })
        {
            var defaultResp = await clientA.GetAsync($"/api/devices/{deviceA1Id:D}/mascots/{slot}");
            Assert.Equal(HttpStatusCode.OK, defaultResp.StatusCode);
            var defaultBytes = await defaultResp.Content.ReadAsByteArrayAsync();
            using var bmp = SKBitmap.Decode(defaultBytes);
            Assert.NotNull(bmp);
            Assert.Equal(800, bmp.Width);
            Assert.Equal(480, bmp.Height);
        }

        // 2. Upload custom image (non-5:3 dimensions 1200x1200) to device A1 'idle_day' and 'kiosk'
        var redSamplePng = CreateSolidPngBytes(1200, 1200, new SKColor(220, 40, 40));
        var greenSamplePng = CreateSolidPngBytes(1600, 900, new SKColor(30, 190, 90));

        using (var form = new MultipartFormDataContent())
        {
            form.Add(new ByteArrayContent(redSamplePng), "file", "day.png");
            var uploadResp = await clientA.PostAsync($"/api/devices/{deviceA1Id:D}/mascots/idle_day", form);
            Assert.Equal(HttpStatusCode.OK, uploadResp.StatusCode);
            var uploadJson = JsonDocument.Parse(await uploadResp.Content.ReadAsStringAsync());
            Assert.True(uploadJson.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(uploadJson.RootElement.GetProperty("slot").GetProperty("isCustom").GetBoolean());
        }

        using (var form = new MultipartFormDataContent())
        {
            form.Add(new ByteArrayContent(greenSamplePng), "file", "splash.png");
            var uploadResp = await clientA.PostAsync($"/api/devices/{deviceA1Id:D}/mascots/kiosk", form);
            Assert.Equal(HttpStatusCode.OK, uploadResp.StatusCode);
        }

        // 3. Verify Device A1 gets a queued sync_mascots job with SHA-256 matching GET /api/device/mascots/{slot}
        using var piClient = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        piClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", deviceTokenA1);

        var jobsResp = await piClient.GetAsync("/api/device/sync/jobs");
        Assert.Equal(HttpStatusCode.OK, jobsResp.StatusCode);
        var jobsDoc = JsonDocument.Parse(await jobsResp.Content.ReadAsStringAsync());
        var mascotJobs = jobsDoc.RootElement.GetProperty("jobs")
            .EnumerateArray()
            .Where(j => j.GetProperty("job_type").GetString() == "sync_mascots")
            .ToList();
        Assert.Single(mascotJobs);

        var files = mascotJobs[0].GetProperty("payload").GetProperty("files").EnumerateArray().ToList();
        Assert.Equal(4, files.Count);

        var dayEntry = files.First(f => f.GetProperty("slot").GetString() == "idle_day");
        Assert.True(dayEntry.GetProperty("is_custom").GetBoolean());
        var dayExpectedSha = dayEntry.GetProperty("sha256").GetString()!;

        var piDayResp = await piClient.GetAsync("/api/device/mascots/idle_day");
        Assert.Equal(HttpStatusCode.OK, piDayResp.StatusCode);
        Assert.Equal("image/jpeg", piDayResp.Content.Headers.ContentType?.MediaType);
        var piDayBytes = await piDayResp.Content.ReadAsByteArrayAsync();
        Assert.Equal(dayExpectedSha, Convert.ToHexStringLower(SHA256.HashData(piDayBytes)));
        using (var dayBmp = SKBitmap.Decode(piDayBytes))
        {
            Assert.NotNull(dayBmp);
            Assert.Equal(800, dayBmp.Width);
            Assert.Equal(480, dayBmp.Height);
            // Red image uploaded -> center pixel is strongly red
            var center = dayBmp.GetPixel(400, 240);
            Assert.True(center.Red > 180 && center.Green < 80);
        }

        var piKioskResp = await piClient.GetAsync("/api/device/mascots/kiosk");
        Assert.Equal(HttpStatusCode.OK, piKioskResp.StatusCode);
        Assert.Equal("image/png", piKioskResp.Content.Headers.ContentType?.MediaType);
        var piKioskBytes = await piKioskResp.Content.ReadAsByteArrayAsync();
        using (var kioskBmp = SKBitmap.Decode(piKioskBytes))
        {
            Assert.NotNull(kioskBmp);
            Assert.Equal(800, kioskBmp.Width);
            Assert.Equal(480, kioskBmp.Height);
            var center = kioskBmp.GetPixel(400, 240);
            Assert.True(center.Green > 160 && center.Red < 80);
        }

        // 4. Per-box isolation: Device A2 still uses default image (NOT A1's red image)
        using var piClientA2 = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        piClientA2.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", deviceTokenA2);
        var piA2DayBytes = await piClientA2.GetByteArrayAsync("/api/device/mascots/idle_day");
        Assert.NotEqual(dayExpectedSha, Convert.ToHexStringLower(SHA256.HashData(piA2DayBytes)));

        // 5. Tenant isolation: Household B cannot read, overwrite, or delete Household A's mascots
        var forbiddenGet = await clientB.GetAsync($"/api/devices/{deviceA1Id:D}/mascots/idle_day");
        Assert.Equal(HttpStatusCode.NotFound, forbiddenGet.StatusCode);

        using (var form = new MultipartFormDataContent())
        {
            form.Add(new ByteArrayContent(redSamplePng), "file", "hijack.png");
            var forbiddenPost = await clientB.PostAsync($"/api/devices/{deviceA1Id:D}/mascots/idle_day", form);
            Assert.Equal(HttpStatusCode.NotFound, forbiddenPost.StatusCode);
        }

        var forbiddenDelete = await clientB.DeleteAsync($"/api/devices/{deviceA1Id:D}/mascots/idle_day");
        Assert.Equal(HttpStatusCode.NotFound, forbiddenDelete.StatusCode);

        // 6. Resetting device A1 'idle_day' restores default and queues updated sync_mascots job
        var resetResp = await clientA.DeleteAsync($"/api/devices/{deviceA1Id:D}/mascots/idle_day");
        Assert.Equal(HttpStatusCode.OK, resetResp.StatusCode);
        var resetJson = JsonDocument.Parse(await resetResp.Content.ReadAsStringAsync());
        Assert.False(resetJson.RootElement.GetProperty("slot").GetProperty("isCustom").GetBoolean());

        var piDayAfterResetBytes = await piClient.GetByteArrayAsync("/api/device/mascots/idle_day");
        Assert.Equal(
            Convert.ToHexStringLower(SHA256.HashData(piA2DayBytes)),
            Convert.ToHexStringLower(SHA256.HashData(piDayAfterResetBytes)));
    }

    [Fact]
    public async Task WebAppPages_UseJukePiBrandingAndExposeImporterApiDocsWithoutDesktopImporter()
    {
        var sub = $"kc|branding-{Guid.NewGuid():N}";
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Test-User-Sub", sub);
        client.DefaultRequestHeaders.Add("X-Test-User-Name", "Mama JukePI");

        var settingsResp = await client.GetAsync("/settings");
        Assert.Equal(HttpStatusCode.OK, settingsResp.StatusCode);
        var settingsHtml = WebUtility.HtmlDecode(await settingsResp.Content.ReadAsStringAsync());

        Assert.Contains("JukePI", settingsHtml);
        Assert.Contains("JukePI-Konfiguration", settingsHtml);
        Assert.Contains("Bilder & Maskottchen", settingsHtml);
        Assert.Contains("Importer-API", settingsHtml);
        Assert.DoesNotContain("JoniBox", settingsHtml);
        Assert.DoesNotContain("Desktop-Importer", settingsHtml);
        Assert.DoesNotContain("Desktop Media-Importer", settingsHtml);

        var dashResp = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, dashResp.StatusCode);
        var dashHtml = WebUtility.HtmlDecode(await dashResp.Content.ReadAsStringAsync());
        Assert.Contains("<title>Übersicht – JukePI</title>", dashHtml);
        Assert.DoesNotContain("JoniBox", dashHtml);
    }

    private static byte[] CreateSolidPngBytes(int width, int height, SKColor color)
    {
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using var surface = SKSurface.Create(info)!;
        surface.Canvas.Clear(color);
        surface.Canvas.Flush();
        using var snapshot = surface.Snapshot();
        using var data = snapshot.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
