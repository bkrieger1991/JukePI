using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using JukePI.WebApp.Auth;
using JukePI.WebApp.Data;
using JukePI.WebApp.Data.Entities;
using JukePI.WebApp.Options;
using JukePI.WebApp.Realtime;
using JukePI.WebApp.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using JukePI.Shared.Protocol;

namespace JukePI.WebApp.Test;

public sealed class PairingAndGatewayTests : IClassFixture<WebAppIntegrationTests.TestWebApplicationFactory>
{
    private readonly WebAppIntegrationTests.TestWebApplicationFactory _factory;

    public PairingAndGatewayTests(WebAppIntegrationTests.TestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task PairingService_InitApproveAndOneTimePoll_WorksEndToEndAndConsumesSecret()
    {
        using var fixture = new SqliteDbFixture();
        await using var db = fixture.CreateContext();

        var dp = DataProtectionProvider.Create("JukePI.Tests");
        var eventBus = new DeviceEventBus(NullLogger<DeviceEventBus>.Instance);
        var connMgr = new DeviceConnectionManager(NullLogger<DeviceConnectionManager>.Instance);
        var service = new PairingService(
            fixture,
            dp,
            Microsoft.Extensions.Options.Options.Create(new CloudOptions { PublicBaseUrl = "https://jukepi.test" }),
            connMgr,
            eventBus,
            NullLogger<PairingService>.Instance);

        var user = new User { AuthSubject = "kc|pair-owner", Email = "p@test.de", DisplayName = "Mama" };
        var household = new Household { Name = "Familie Test" };
        db.AddRange(user, household);
        await db.SaveChangesAsync();

        // 1. Pi initializes pairing
        var init = await service.InitPairingAsync("rpi-10000000abcd", "3.0.0");
        Assert.Equal(600, init.ExpiresInSeconds);
        Assert.Matches(@"^\d{3}-\d{3}$", init.FormattedCode);
        Assert.StartsWith("ps_", init.PollSecret);
        Assert.Equal($"https://jukepi.test/pair?code={init.RawCode}", init.VerifyUrl);

        // 2. Poll before approval returns Pending; wrong secret returns Unauthorized
        Assert.Equal(PairingPollStatus.Pending, (await service.PollPairingAsync(init.PairingId, init.PollSecret)).Status);
        Assert.Equal(PairingPollStatus.Unauthorized, (await service.PollPairingAsync(init.PairingId, "ps_wrong")).Status);

        // 3. Parent approves in Blazor /pair (accepting formatted code with dash)
        var approved = await service.ApprovePairingAsync(init.FormattedCode, "Kinderzimmer", household.Id, user.Id);
        Assert.True(approved.Succeeded);
        Assert.NotNull(approved.Device);
        Assert.Equal("Kinderzimmer", approved.Device!.Name);

        // 4. First poll delivers one-time token and consumes the session
        var firstPoll = await service.PollPairingAsync(init.PairingId, init.PollSecret);
        Assert.Equal(PairingPollStatus.Approved, firstPoll.Status);
        Assert.Equal(approved.Device.Id, firstPoll.DeviceId);
        Assert.NotNull(firstPoll.DeviceToken);
        Assert.StartsWith("jb_dev_", firstPoll.DeviceToken);
        Assert.Equal(TokenCrypto.Sha256Hex(firstPoll.DeviceToken!), approved.Device.TokenHash);

        // 5. Second poll does NOT redeliver the token; protected token is cleared in DB
        var secondPoll = await service.PollPairingAsync(init.PairingId, init.PollSecret);
        Assert.Equal(PairingPollStatus.Expired, secondPoll.Status);
        Assert.Null(secondPoll.DeviceToken);

        var sessionInDb = await db.PairingSessions.AsNoTracking().FirstAsync(s => s.Id == init.PairingId);
        Assert.Equal(PairingSessionStatus.Consumed, sessionInDb.Status);
        Assert.Null(sessionInDb.OneTimeTokenProtected);
    }

    [Fact]
    public async Task PairingHttpAndWebSocketGateway_LiveConnectHelloAndRevoke4001()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        // 1. Seed a household + user in test DB
        Guid householdId;
        Guid userId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var user = new User { AuthSubject = $"kc|ws-{Guid.NewGuid():N}", Email = "ws@test.de", DisplayName = "Papa" };
            var household = new Household { Name = "WS Haushalt" };
            db.AddRange(user, household);
            db.HouseholdMembers.Add(new HouseholdMember { Household = household, User = user, Role = HouseholdRole.Owner });
            await db.SaveChangesAsync();
            householdId = household.Id;
            userId = user.Id;
        }

        // 2. Call POST /api/device/pairing/init
        var initResp = await client.PostAsJsonAsync("/api/device/pairing/init", new
        {
            hardware_id = "rpi-ws-test-01",
            software_version = "3.0.0"
        });
        Assert.Equal(HttpStatusCode.OK, initResp.StatusCode);

        using var initDoc = JsonDocument.Parse(await initResp.Content.ReadAsStringAsync());
        var pairingId = initDoc.RootElement.GetProperty("pairing_id").GetGuid();
        var code = initDoc.RootElement.GetProperty("code").GetString()!;
        var pollSecret = initDoc.RootElement.GetProperty("poll_secret").GetString()!;
        Assert.Equal(600, initDoc.RootElement.GetProperty("expires_in_seconds").GetInt32());

        // 3. Poll while pending
        var pendingResp = await client.PostAsJsonAsync("/api/device/pairing/poll", new
        {
            pairing_id = pairingId,
            poll_secret = pollSecret
        });
        Assert.Equal(HttpStatusCode.OK, pendingResp.StatusCode);
        using (var pendingDoc = JsonDocument.Parse(await pendingResp.Content.ReadAsStringAsync()))
        {
            Assert.Equal("pending", pendingDoc.RootElement.GetProperty("status").GetString());
        }

        // 4. Approve via PairingService
        using (var scope = _factory.Services.CreateScope())
        {
            var pairingService = scope.ServiceProvider.GetRequiredService<IPairingService>();
            var approved = await pairingService.ApprovePairingAsync(code, "Spielzimmer", householdId, userId);
            Assert.True(approved.Succeeded);
        }

        // 5. Poll to obtain device_id + device_token
        var approvedResp = await client.PostAsJsonAsync("/api/device/pairing/poll", new
        {
            pairing_id = pairingId,
            poll_secret = pollSecret
        });
        Assert.Equal(HttpStatusCode.OK, approvedResp.StatusCode);
        using var approvedDoc = JsonDocument.Parse(await approvedResp.Content.ReadAsStringAsync());
        Assert.Equal("approved", approvedDoc.RootElement.GetProperty("status").GetString());
        var deviceId = approvedDoc.RootElement.GetProperty("device_id").GetGuid();
        var deviceToken = approvedDoc.RootElement.GetProperty("device_token").GetString()!;
        Assert.StartsWith("jb_dev_", deviceToken);

        // 6. WebSocket with invalid token fails handshake
        var wsClientInvalid = _factory.Server.CreateWebSocketClient();
        wsClientInvalid.ConfigureRequest = req => req.Headers.Authorization = "Bearer jb_dev_invalid_token";
        await Assert.ThrowsAnyAsync<Exception>(
            () => wsClientInvalid.ConnectAsync(new Uri(_factory.Server.BaseAddress, "/ws/device"), CancellationToken.None));

        // 7. Subscribe to DeviceEventBus and connect valid device over WebSocket
        var eventBus = _factory.Services.GetRequiredService<IDeviceEventBus>();
        var events = new List<DeviceRealtimeEvent>();
        using var sub = eventBus.Subscribe(householdId, e => { lock (events) { events.Add(e); } });

        var wsClient = _factory.Server.CreateWebSocketClient();
        wsClient.ConfigureRequest = req => req.Headers.Authorization = $"Bearer {deviceToken}";
        using var ws = await wsClient.ConnectAsync(new Uri(_factory.Server.BaseAddress, "/ws/device"), CancellationToken.None);
        Assert.Equal(WebSocketState.Open, ws.State);

        // 8. Send DEVICE_HELLO and expect ACK
        var hello = new
        {
            v = 1,
            id = "hello-msg-1",
            type = "EVENT",
            action = "DEVICE_HELLO",
            ts = DateTimeOffset.UtcNow,
            reply_to = (string?)null,
            ok = true,
            error = (string?)null,
            payload = new
            {
                software_version = "3.0.1",
                disk_free_bytes = 8_000_000_000L,
                disk_total_bytes = 32_000_000_000L,
                alarm_sounds = new[] { new { id = "bell", name = "Glocke", filename = "bell.mp3" } },
                status = new { screen_mode = "idle", is_playing = false, virtual_volume = 35 }
            }
        };
        var helloBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(hello));
        await ws.SendAsync(helloBytes, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);

        var recvBuf = new byte[4096];
        var ackRecv = await ws.ReceiveAsync(recvBuf, CancellationToken.None);
        Assert.Equal(WebSocketMessageType.Text, ackRecv.MessageType);
        var ackJson = Encoding.UTF8.GetString(recvBuf, 0, ackRecv.Count);
        using (var ackDoc = JsonDocument.Parse(ackJson))
        {
            Assert.Equal("ACK", ackDoc.RootElement.GetProperty("type").GetString());
            Assert.Equal("hello-msg-1", ackDoc.RootElement.GetProperty("reply_to").GetString());
            Assert.True(ackDoc.RootElement.GetProperty("ok").GetBoolean());
        }

        // Verify device online & metadata persisted in DB
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var device = await db.Devices.AsNoTracking().FirstAsync(d => d.Id == deviceId);
            Assert.True(device.IsOnline);
            Assert.Equal("3.0.1", device.SoftwareVersion);
            Assert.Equal(8_000_000_000L, device.DiskFreeBytes);
            Assert.Contains("bell.mp3", device.AlarmSoundsJson);
        }

        lock (events)
        {
            Assert.Contains(events, e => e is DevicePresenceChangedEvent p && p.DeviceId == deviceId && p.IsOnline);
        }

        // 9. Unpair device from WebApp -> WebSocket closes with 4001 immediately!
        using (var scope = _factory.Services.CreateScope())
        {
            var pairingService = scope.ServiceProvider.GetRequiredService<IPairingService>();
            var unpaired = await pairingService.UnpairDeviceAsync(householdId, deviceId);
            Assert.True(unpaired);
        }

        var closeRecv = await ws.ReceiveAsync(recvBuf, CancellationToken.None);
        Assert.Equal(WebSocketMessageType.Close, closeRecv.MessageType);
        Assert.Equal((WebSocketCloseStatus)DeviceWebSocketCloseCodes.DeviceRevoked, closeRecv.CloseStatus);

        // 10. Subsequent reconnect with revoked token is rejected
        var wsClientAfter = _factory.Server.CreateWebSocketClient();
        wsClientAfter.ConfigureRequest = req => req.Headers.Authorization = $"Bearer {deviceToken}";
        await Assert.ThrowsAnyAsync<Exception>(
            () => wsClientAfter.ConnectAsync(new Uri(_factory.Server.BaseAddress, "/ws/device"), CancellationToken.None));
    }
}
