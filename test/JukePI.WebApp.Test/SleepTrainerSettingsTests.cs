using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using JukePI.Shared.Dtos;
using JukePI.Shared.Protocol;
using JukePI.WebApp.Auth;
using JukePI.WebApp.Data;
using JukePI.WebApp.Data.Entities;
using JukePI.WebApp.Realtime;
using JukePI.WebApp.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace JukePI.WebApp.Test;

public sealed class SleepTrainerSettingsTests : IClassFixture<WebAppIntegrationTests.TestWebApplicationFactory>
{
    private readonly WebAppIntegrationTests.TestWebApplicationFactory _factory;

    public SleepTrainerSettingsTests(WebAppIntegrationTests.TestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task UpdateConfigAndPreviewSleepTrainer_EnforceValidationOfflineAndTenantIsolation()
    {
        using var fixture = new SqliteDbFixture();
        await using var db = fixture.CreateContext();

        var hhA = new Household { Name = "Haushalt A" };
        var hhB = new Household { Name = "Haushalt B" };
        var deviceA = new Device
        {
            Household = hhA,
            Name = "Kinderzimmer Box",
            HardwareId = "rpi-trainer-a",
            TokenHash = TokenCrypto.Sha256Hex("jb_dev_trainer_a")
        };
        db.AddRange(hhA, hhB, deviceA);
        await db.SaveChangesAsync();

        var connMgr = new DeviceConnectionManager(NullLogger<DeviceConnectionManager>.Instance);
        var eventBus = new DeviceEventBus(NullLogger<DeviceEventBus>.Instance);
        var syncQueue = new SyncQueueService(fixture, connMgr, eventBus, NullLogger<SyncQueueService>.Instance);
        var cmdService = new DeviceCommandService(fixture, connMgr, syncQueue, eventBus, NullLogger<DeviceCommandService>.Instance);

        // Default config preserves disabled-by-default invariant
        var defaultCfg = DeviceConfigDto.ParseOrDefault(deviceA.DesiredConfigJson, deviceA.Name);
        Assert.False(defaultCfg.SleepTrainer.Enabled);

        // UpdateConfigAsync normalizes hex colors and clamps ranges
        defaultCfg.SleepTrainer.Enabled = true;
        defaultCfg.SleepTrainer.NightColor = "#abc";
        defaultCfg.SleepTrainer.PreWakeColor = "invalid-hex";
        defaultCfg.SleepTrainer.WakeColor = "#44bb77ff";
        defaultCfg.SleepTrainer.PreWakeMinutes = 999;
        defaultCfg.SleepTrainer.GreenDurationMinutes = 1;
        defaultCfg.SleepTrainer.NightBrightnessPercent = 1;

        var saveRes = await cmdService.UpdateConfigAsync(hhA.Id, deviceA.Id, defaultCfg);
        Assert.True(saveRes.Succeeded);
        Assert.True(saveRes.QueuedForSync);

        await using (var verifyDb = fixture.CreateContext())
        {
            var stored = await verifyDb.Devices.AsNoTracking().SingleAsync(d => d.Id == deviceA.Id);
            var parsed = DeviceConfigDto.ParseOrDefault(stored.DesiredConfigJson, stored.Name);
            Assert.True(parsed.SleepTrainer.Enabled);
            Assert.Equal("#AABBCC", parsed.SleepTrainer.NightColor);
            Assert.Equal(SleepTrainerConfigDto.DefaultPreWakeColor, parsed.SleepTrainer.PreWakeColor);
            Assert.Equal("#44BB77", parsed.SleepTrainer.WakeColor);
            Assert.Equal(120, parsed.SleepTrainer.PreWakeMinutes);
            Assert.Equal(5, parsed.SleepTrainer.GreenDurationMinutes);
            Assert.Equal(5, parsed.SleepTrainer.NightBrightnessPercent);
        }

        // Preview validation, tenant isolation, and offline checks
        var invalidPhase = await cmdService.PreviewSleepTrainerAsync(hhA.Id, deviceA.Id, "disco");
        Assert.False(invalidPhase.Succeeded);
        Assert.Equal(SleepTrainerUiStrings.InvalidPhaseMessage, invalidPhase.Message);

        var crossTenant = await cmdService.PreviewSleepTrainerAsync(hhB.Id, deviceA.Id, "night");
        Assert.False(crossTenant.Succeeded);

        var offlinePreview = await cmdService.PreviewSleepTrainerAsync(hhA.Id, deviceA.Id, "night");
        Assert.False(offlinePreview.Succeeded);
        Assert.False(offlinePreview.DeliveredLive);
    }

    [Fact]
    public async Task SleepTrainer_LivePreviewCommand_AndSettingsPageRender_WorkEndToEnd()
    {
        var rawToken = $"jb_dev_trainer_{Guid.NewGuid():N}";
        var sub = $"parent-trainer-{Guid.NewGuid():N}";
        Guid householdId;
        Guid deviceId;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var hh = new Household { Name = "Schlaftrainer Haushalt" };
            var user = new User
            {
                AuthSubject = sub,
                Email = "mama@test.de",
                DisplayName = "Mama"
            };
            var device = new Device
            {
                Household = hh,
                Name = "Schlafbox",
                HardwareId = $"rpi-trainer-{Guid.NewGuid():N}",
                TokenHash = TokenCrypto.Sha256Hex(rawToken)
            };
            db.AddRange(hh, user, device);
            db.HouseholdMembers.Add(new HouseholdMember
            {
                Household = hh,
                User = user,
                Role = HouseholdRole.Owner
            });
            await db.SaveChangesAsync();

            householdId = hh.Id;
            deviceId = device.Id;
        }

        var wsClient = _factory.Server.CreateWebSocketClient();
        wsClient.ConfigureRequest = r => r.Headers.Authorization = $"Bearer {rawToken}";
        using var ws = await wsClient.ConnectAsync(new Uri(_factory.Server.BaseAddress, "/ws/device"), CancellationToken.None);

        await SendJsonAsync(ws, new
        {
            v = 1,
            id = "hello-trainer",
            type = "EVENT",
            action = DeviceActions.DeviceHello,
            ts = DateTimeOffset.UtcNow,
            payload = new
            {
                software_version = "3.7.0",
                status = new
                {
                    screen_mode = "sleep_trainer",
                    sleep_trainer_phase = "wake_ok",
                    sleep_trainer_preview_active = false
                }
            }
        });

        var helloAck = await ReceiveJsonAsync(ws);
        Assert.Equal("ACK", helloAck.RootElement.GetProperty("type").GetString());

        // Live preview command is dispatched with normalized phase and clamped duration
        var previewTask = Task.Run(async () =>
        {
            using var scope = _factory.Services.CreateScope();
            var cmdService = scope.ServiceProvider.GetRequiredService<IDeviceCommandService>();
            return await cmdService.PreviewSleepTrainerAsync(householdId, deviceId, "PRE_WAKE", durationSeconds: 500);
        });

        var cmdDoc = await ReceiveCommandAsync(ws, previewTask);
        Assert.Equal(DeviceActions.SleepTrainerPreview, cmdDoc.RootElement.GetProperty("action").GetString());
        Assert.Equal("pre_wake", cmdDoc.RootElement.GetProperty("payload").GetProperty("phase").GetString());
        Assert.Equal(120, cmdDoc.RootElement.GetProperty("payload").GetProperty("duration_seconds").GetInt32());
        var cmdId = cmdDoc.RootElement.GetProperty("id").GetString()!;

        await SendJsonAsync(ws, new
        {
            v = 1,
            id = "ack-preview",
            type = "ACK",
            action = DeviceActions.SleepTrainerPreview,
            reply_to = cmdId,
            ts = DateTimeOffset.UtcNow,
            ok = true,
            payload = new { phase = "pre_wake", preview_active = true, duration_seconds = 120 }
        });

        var previewResult = await previewTask;
        Assert.True(previewResult.Succeeded);
        Assert.True(previewResult.DeliveredLive);

        // Settings page & Dashboard render expected German strings
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Test-User-Sub", sub);
        client.DefaultRequestHeaders.Add("X-Test-User-Name", "Mama");

        var settingsResp = await client.GetAsync("/settings/sleep-trainer");
        Assert.Equal(HttpStatusCode.OK, settingsResp.StatusCode);
        var settingsHtml = WebUtility.HtmlDecode(await settingsResp.Content.ReadAsStringAsync());
        Assert.Contains(SleepTrainerUiStrings.ScheduleCardTitle, settingsHtml);
        Assert.Contains(SleepTrainerUiStrings.ColorsCardTitle, settingsHtml);
        Assert.Contains(SleepTrainerUiStrings.TestOnBoxButton, settingsHtml);
        Assert.Contains(DeviceSettingsUiStrings.NavSleepTrainer, settingsHtml);

        var dashResp = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, dashResp.StatusCode);
        var dashHtml = WebUtility.HtmlDecode(await dashResp.Content.ReadAsStringAsync());
        Assert.Contains(SleepTrainerUiStrings.DashboardWakeOkLabel, dashHtml);

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
    }

    private static async Task<JsonDocument> ReceiveCommandAsync(WebSocket ws, Task<CommandDispatchResult> pendingTask)
    {
        var recvTask = ReceiveJsonAsync(ws);
        var first = await Task.WhenAny(recvTask, pendingTask);
        if (first == pendingTask)
        {
            var res = await pendingTask;
            Assert.Fail($"Command returned before WS message arrived: Succeeded={res.Succeeded}, Message={res.Message}");
        }

        return await recvTask;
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
