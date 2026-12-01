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

public sealed class SleepTimerCommandTests : IClassFixture<WebAppIntegrationTests.TestWebApplicationFactory>
{
    private readonly WebAppIntegrationTests.TestWebApplicationFactory _factory;

    public SleepTimerCommandTests(WebAppIntegrationTests.TestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task SetAndCancelSleepTimer_EnforceTenantIsolationValidationAndOfflineChecks()
    {
        using var fixture = new SqliteDbFixture();
        await using var db = fixture.CreateContext();

        var hhA = new Household { Name = "Haushalt A" };
        var hhB = new Household { Name = "Haushalt B" };
        var deviceA = new Device
        {
            Household = hhA,
            Name = "Schlafzimmer Box",
            HardwareId = "rpi-sleep-a",
            TokenHash = TokenCrypto.Sha256Hex("jb_dev_sleep_a")
        };
        db.AddRange(hhA, hhB, deviceA);
        await db.SaveChangesAsync();

        var connMgr = new DeviceConnectionManager(NullLogger<DeviceConnectionManager>.Instance);
        var eventBus = new DeviceEventBus(NullLogger<DeviceEventBus>.Instance);
        var syncQueue = new SyncQueueService(fixture, connMgr, eventBus, NullLogger<SyncQueueService>.Instance);
        var cmdService = new DeviceCommandService(fixture, connMgr, syncQueue, eventBus, NullLogger<DeviceCommandService>.Instance);

        // Tenant isolation
        var unauthSet = await cmdService.SetSleepTimerAsync(hhB.Id, deviceA.Id, 30);
        Assert.False(unauthSet.Succeeded);

        var unauthCancel = await cmdService.CancelSleepTimerAsync(hhB.Id, deviceA.Id);
        Assert.False(unauthCancel.Succeeded);

        // Validation
        var invalidZero = await cmdService.SetSleepTimerAsync(hhA.Id, deviceA.Id, 0);
        Assert.False(invalidZero.Succeeded);

        var invalidHigh = await cmdService.SetSleepTimerAsync(hhA.Id, deviceA.Id, 241);
        Assert.False(invalidHigh.Succeeded);

        // Offline device
        var offlineSet = await cmdService.SetSleepTimerAsync(hhA.Id, deviceA.Id, 30);
        Assert.False(offlineSet.Succeeded);
        Assert.False(offlineSet.DeliveredLive);

        var offlineCancel = await cmdService.CancelSleepTimerAsync(hhA.Id, deviceA.Id);
        Assert.False(offlineCancel.Succeeded);
    }

    [Fact]
    public async Task SleepTimer_LiveWebSocketDispatch_SnapshotPersistence_AndDashboardRender_WorkEndToEnd()
    {
        var rawToken = $"jb_dev_sleep_{Guid.NewGuid():N}";
        var sub = $"parent-sleep-{Guid.NewGuid():N}";
        Guid householdId;
        Guid deviceId;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var hh = new Household { Name = "Schlummer Haushalt" };
            var user = new User
            {
                AuthSubject = sub,
                Email = "papa@test.de",
                DisplayName = "Papa"
            };
            var device = new Device
            {
                Household = hh,
                Name = "Kinderzimmer Box",
                HardwareId = $"rpi-sleep-{Guid.NewGuid():N}",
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
            id = "hello-sleep",
            type = "EVENT",
            action = "DEVICE_HELLO",
            ts = DateTimeOffset.UtcNow,
            payload = new
            {
                software_version = "3.4.0",
                status = new
                {
                    screen_mode = "playing",
                    is_playing = true,
                    virtual_volume = 40,
                    sleep_timer_remaining_seconds = 0
                }
            }
        });

        var helloAck = await ReceiveJsonAsync(ws);
        Assert.Equal("ACK", helloAck.RootElement.GetProperty("type").GetString());

        // 1. Dispatch SET_SLEEP_TIMER (30 min)
        var setTask = Task.Run(async () =>
        {
            using var scope = _factory.Services.CreateScope();
            var cmdService = scope.ServiceProvider.GetRequiredService<IDeviceCommandService>();
            return await cmdService.SetSleepTimerAsync(householdId, deviceId, 30, extend: false);
        });

        var setCmdDoc = await ReceiveCommandAsync(ws, setTask);
        Assert.Equal(DeviceActions.SetSleepTimer, setCmdDoc.RootElement.GetProperty("action").GetString());
        Assert.Equal(30, setCmdDoc.RootElement.GetProperty("payload").GetProperty("minutes").GetInt32());
        Assert.False(setCmdDoc.RootElement.GetProperty("payload").GetProperty("extend").GetBoolean());
        var setCmdId = setCmdDoc.RootElement.GetProperty("id").GetString()!;

        await SendJsonAsync(ws, new
        {
            v = 1,
            id = "ack-set-sleep",
            type = "ACK",
            action = DeviceActions.SetSleepTimer,
            reply_to = setCmdId,
            ts = DateTimeOffset.UtcNow,
            ok = true,
            payload = new { minutes = 30, extend = false, sleep_timer_remaining_seconds = 1800 }
        });

        var setResult = await setTask;
        Assert.True(setResult.Succeeded);
        Assert.True(setResult.DeliveredLive);

        // 2. Device pushes STATUS_SNAPSHOT with sleep_timer_remaining_seconds = 1800
        await SendJsonAsync(ws, new
        {
            v = 1,
            id = "snap-sleep-1",
            type = "EVENT",
            action = DeviceActions.StatusSnapshot,
            ts = DateTimeOffset.UtcNow,
            payload = new
            {
                screen_mode = "playing",
                is_playing = true,
                track_title = "Gute Nacht Geschichte",
                track_artist = "Erzähler",
                virtual_volume = 40,
                sleep_timer_remaining_seconds = 1800
            }
        });

        // Wait briefly for snapshot persistence
        DeviceStatusDto? persisted = null;
        for (var i = 0; i < 20; i++)
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var dev = await db.Devices.AsNoTracking().SingleAsync(d => d.Id == deviceId);
            var parsed = DeviceStatusDto.ParseOrDefault(dev.ReportedStatusJson);
            if (parsed.SleepTimerRemainingSeconds == 1800)
            {
                persisted = parsed;
                break;
            }
            await Task.Delay(25);
        }

        Assert.NotNull(persisted);
        Assert.Equal(1800, persisted!.SleepTimerRemainingSeconds);

        // 3. Dashboard renders sleep timer presets and active countdown chip
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Test-User-Sub", sub);
        client.DefaultRequestHeaders.Add("X-Test-User-Name", "Papa");

        var dashResp = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, dashResp.StatusCode);
        var dashHtml = await dashResp.Content.ReadAsStringAsync();
        Assert.Contains(SleepTimerUiStrings.SectionLabel, dashHtml);
        Assert.Contains("30:00", dashHtml);
        Assert.Contains(SleepTimerUiStrings.CancelLabel, dashHtml);

        // 4. Dispatch CANCEL_SLEEP_TIMER
        var cancelTask = Task.Run(async () =>
        {
            using var scope = _factory.Services.CreateScope();
            var cmdService = scope.ServiceProvider.GetRequiredService<IDeviceCommandService>();
            return await cmdService.CancelSleepTimerAsync(householdId, deviceId);
        });

        var cancelCmdDoc = await ReceiveCommandAsync(ws, cancelTask);
        Assert.Equal(DeviceActions.CancelSleepTimer, cancelCmdDoc.RootElement.GetProperty("action").GetString());
        var cancelCmdId = cancelCmdDoc.RootElement.GetProperty("id").GetString()!;

        await SendJsonAsync(ws, new
        {
            v = 1,
            id = "ack-cancel-sleep",
            type = "ACK",
            action = DeviceActions.CancelSleepTimer,
            reply_to = cancelCmdId,
            ts = DateTimeOffset.UtcNow,
            ok = true,
            payload = new { cancelled = true, sleep_timer_remaining_seconds = 0 }
        });

        var cancelResult = await cancelTask;
        Assert.True(cancelResult.Succeeded);
        Assert.True(cancelResult.DeliveredLive);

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
