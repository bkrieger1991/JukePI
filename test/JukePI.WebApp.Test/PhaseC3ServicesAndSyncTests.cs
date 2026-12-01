using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using JukePI.WebApp.Auth;
using JukePI.WebApp.Data;
using JukePI.WebApp.Data.Entities;
using JukePI.WebApp.Realtime;
using JukePI.WebApp.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using JukePI.Shared.Dtos;

namespace JukePI.WebApp.Test;

public sealed class PhaseC3ServicesAndSyncTests : IClassFixture<WebAppIntegrationTests.TestWebApplicationFactory>
{
    private readonly WebAppIntegrationTests.TestWebApplicationFactory _factory;

    public PhaseC3ServicesAndSyncTests(WebAppIntegrationTests.TestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task OfflineConfigAndAlarms_QueueSyncJobsWithDeduplicationAndEnforceTenantIsolation()
    {
        using var fixture = new SqliteDbFixture();
        await using var db = fixture.CreateContext();

        var hhA = new Household { Name = "Haushalt A" };
        var hhB = new Household { Name = "Haushalt B" };
        var deviceA = new Device
        {
            Household = hhA,
            Name = "Box A",
            HardwareId = "rpi-a",
            TokenHash = TokenCrypto.Sha256Hex("jb_dev_a")
        };
        db.AddRange(hhA, hhB, deviceA);
        await db.SaveChangesAsync();

        var connMgr = new DeviceConnectionManager(NullLogger<DeviceConnectionManager>.Instance);
        var eventBus = new DeviceEventBus(NullLogger<DeviceEventBus>.Instance);
        var syncQueue = new SyncQueueService(fixture, connMgr, eventBus, NullLogger<SyncQueueService>.Instance);
        var cmdService = new DeviceCommandService(fixture, connMgr, syncQueue, eventBus, NullLogger<DeviceCommandService>.Instance);
        var alarmService = new AlarmService(fixture, connMgr, syncQueue, eventBus);

        // Tenant isolation: Household B cannot control or edit Household A's device
        var unauthorizedVol = await cmdService.SetVolumeAsync(hhB.Id, deviceA.Id, 50);
        Assert.False(unauthorizedVol.Succeeded);

        var unauthorizedAlarm = await alarmService.CreateAlarmAsync(
            hhB.Id,
            deviceA.Id,
            new AlarmInput("07:00", "Schule", true, [0, 1, 2, 3, 4], "", 60, 30, 5, 3));
        Assert.False(unauthorizedAlarm.Succeeded);

        // Offline config updates queue a single active SyncConfig job (older pending job cancelled)
        var cfg1 = DeviceConfigDto.ParseOrDefault(null, "Box A");
        cfg1.Volume.MaxHardwareLimit = 50;
        var res1 = await cmdService.UpdateConfigAsync(hhA.Id, deviceA.Id, cfg1);
        Assert.True(res1.Succeeded);
        Assert.True(res1.QueuedForSync);
        Assert.False(res1.DeliveredLive);

        cfg1.Volume.MaxHardwareLimit = 45;
        cfg1.UsageLimits.Enabled = true;
        var res2 = await cmdService.UpdateConfigAsync(hhA.Id, deviceA.Id, cfg1);
        Assert.True(res2.Succeeded);
        Assert.True(res2.QueuedForSync);

        // Offline alarm CRUD queues a single active SyncAlarms job
        var created = await alarmService.CreateAlarmAsync(
            hhA.Id,
            deviceA.Id,
            new AlarmInput("06:45", "Aufstehen", true, [0, 1, 2, 3, 4], "bell.mp3", 65, 20, 5, 2));
        Assert.True(created.Succeeded);
        Assert.True(created.QueuedForSync);
        Assert.NotNull(created.Alarm);

        var toggled = await alarmService.ToggleAlarmAsync(hhA.Id, deviceA.Id, created.Alarm!.Id, false);
        Assert.True(toggled.Succeeded);
        Assert.True(toggled.QueuedForSync);

        var pending = await syncQueue.GetPendingJobsForDeviceAsync(deviceA.Id);
        Assert.Equal(2, pending.Count);
        Assert.Single(pending, j => j.JobType == SyncJobType.SyncConfig);
        Assert.Single(pending, j => j.JobType == SyncJobType.SyncAlarms);
        Assert.All(pending, j => Assert.Equal(10, j.Priority));

        // Ensure latest config value is inside the active SyncConfig payload
        var cfgJob = pending.Single(j => j.JobType == SyncJobType.SyncConfig);
        Assert.Contains("\"max_hardware_limit\":45", cfgJob.PayloadJson);
    }

    [Fact]
    public async Task LiveCommandAck_OfflineReconnectSyncEndpoint_AndTelemetryEvents_WorkEndToEnd()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var rawToken = $"jb_dev_c3_{Guid.NewGuid():N}";
        Guid householdId;
        Guid deviceId;
        Guid albumId;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var hh = new Household { Name = "C3 Live Haushalt" };
            var device = new Device
            {
                Household = hh,
                Name = "Wohnzimmer Box",
                HardwareId = "rpi-c3-live",
                TokenHash = TokenCrypto.Sha256Hex(rawToken)
            };
            var album = new Album
            {
                Household = hh,
                FolderSlug = "hoerbuch-c3",
                Title = "Die drei ???",
                Artist = "Europa",
                Audiobook = true
            };
            var link = new DeviceAlbum
            {
                Device = device,
                Album = album,
                TagId = "1234567890"
            };
            db.AddRange(hh, device, album, link);
            await db.SaveChangesAsync();

            householdId = hh.Id;
            deviceId = device.Id;
            albumId = album.Id;
        }

        // 1. While device is offline, create an alarm -> queues SyncAlarms job
        using (var scope = _factory.Services.CreateScope())
        {
            var alarmService = scope.ServiceProvider.GetRequiredService<IAlarmService>();
            var created = await alarmService.CreateAlarmAsync(
                householdId,
                deviceId,
                new AlarmInput("07:30", "Kindergarten", true, [0, 1, 2, 3, 4], "hahn.mp3", 55, 30, 5, 3));
            Assert.True(created.Succeeded);
            Assert.True(created.QueuedForSync);
        }

        // 2. Device calls GET /api/device/sync/jobs with Bearer token and receives the queued SyncAlarms job
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/device/sync/jobs"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", rawToken);
            var jobsResp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, jobsResp.StatusCode);

            using var jobsDoc = JsonDocument.Parse(await jobsResp.Content.ReadAsStringAsync());
            var jobs = jobsDoc.RootElement.GetProperty("jobs");
            Assert.Equal(1, jobs.GetArrayLength());
            Assert.Equal("sync_alarms", jobs[0].GetProperty("job_type").GetString());
        }

        // 3. Connect device via WSS and send DEVICE_HELLO -> receives ACK + SYNC_WAKEUP!
        var wsClient = _factory.Server.CreateWebSocketClient();
        wsClient.ConfigureRequest = r => r.Headers.Authorization = $"Bearer {rawToken}";
        using var ws = await wsClient.ConnectAsync(new Uri(_factory.Server.BaseAddress, "/ws/device"), CancellationToken.None);

        await SendJsonAsync(ws, new
        {
            v = 1,
            id = "hello-c3",
            type = "EVENT",
            action = "DEVICE_HELLO",
            ts = DateTimeOffset.UtcNow,
            payload = new
            {
                software_version = "3.0.2",
                disk_free_bytes = 12_000_000_000L,
                disk_total_bytes = 32_000_000_000L,
                config = new { version = 1, device_name = "Wohnzimmer Box", volume = new { max_hardware_limit = 55 } },
                alarm_sounds = new[] { new { id = "hahn.mp3", name = "Hahn", filename = "hahn.mp3" } },
                status = new { screen_mode = "idle", is_playing = false, virtual_volume = 40 }
            }
        });

        var msg1 = await ReceiveJsonAsync(ws);
        var msg2 = await ReceiveJsonAsync(ws);
        Assert.Equal("ACK", msg1.RootElement.GetProperty("type").GetString());
        Assert.Equal("COMMAND", msg2.RootElement.GetProperty("type").GetString());
        Assert.Equal("SYNC_WAKEUP", msg2.RootElement.GetProperty("action").GetString());

        // 4. Device sends HEARTBEAT (with wifi & uptime), PROGRESS_UPDATED, STATISTICS_DELTA, and SYNC_JOB_RESULT
        Guid pendingJobId;
        using (var scope = _factory.Services.CreateScope())
        {
            var syncQueue = scope.ServiceProvider.GetRequiredService<ISyncQueueService>();
            var jobs = await syncQueue.GetPendingJobsForDeviceAsync(deviceId);
            pendingJobId = jobs.Single().Id;
        }

        var jobCompletedTcs = new TaskCompletionSource<SyncJobUpdatedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var eventBus = _factory.Services.GetRequiredService<IDeviceEventBus>();
        using var eventSub = eventBus.Subscribe(householdId, ev =>
        {
            if (ev is SyncJobUpdatedEvent sj && sj.JobId == pendingJobId && sj.Status == SyncJobStatus.Completed)
            {
                jobCompletedTcs.TrySetResult(sj);
            }
        });

        await SendJsonAsync(ws, new
        {
            v = 1,
            id = "hb-1",
            type = "EVENT",
            action = "HEARTBEAT",
            ts = DateTimeOffset.UtcNow,
            payload = new
            {
                wifi = new { connected = true, ssid = "KinderWLAN", signal_dbm = -58, signal_percent = 84, ip_address = "192.168.1.42" },
                uptime_seconds = 3600,
                disk_free_bytes = 11_500_000_000L,
                disk_total_bytes = 32_000_000_000L
            }
        });

        await SendJsonAsync(ws, new
        {
            v = 1,
            id = "prog-1",
            type = "EVENT",
            action = "PROGRESS_UPDATED",
            ts = DateTimeOffset.UtcNow,
            payload = new
            {
                album_id = albumId.ToString("D"),
                tag_id = "1234567890",
                saved_track_index = 2,
                saved_time_pos = 145.5
            }
        });

        await SendJsonAsync(ws, new
        {
            v = 1,
            id = "stats-1",
            type = "EVENT",
            action = "STATISTICS_DELTA",
            ts = DateTimeOffset.UtcNow,
            payload = new
            {
                albums = new[]
                {
                    new
                    {
                        album_id = albumId.ToString("D"),
                        tag_id = "1234567890",
                        album_stats = new
                        {
                            play_count = 4,
                            completed_count = 2,
                            total_listen_seconds = 1850.5,
                            last_played_at = "2026-11-27T08:00:00"
                        },
                        tracks = new Dictionary<string, object>()
                    }
                }
            }
        });

        await SendJsonAsync(ws, new
        {
            v = 1,
            id = "sync-res-1",
            type = "EVENT",
            action = "SYNC_JOB_RESULT",
            ts = DateTimeOffset.UtcNow,
            payload = new
            {
                job_id = pendingJobId.ToString("D"),
                status = "completed"
            }
        });

        await jobCompletedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 5. Live SET_VOLUME command -> device receives command, sends ACK, service returns DeliveredLive=true
        var volTask = Task.Run(async () =>
        {
            using var scope = _factory.Services.CreateScope();
            var cmdService = scope.ServiceProvider.GetRequiredService<IDeviceCommandService>();
            return await cmdService.SetVolumeAsync(householdId, deviceId, 62);
        });

        var recvTask = ReceiveJsonAsync(ws);
        var finishedFirst = await Task.WhenAny(recvTask, volTask);
        if (finishedFirst == volTask)
        {
            var earlyResult = await volTask;
            Assert.Fail($"SetVolumeAsync returned before sending WS command: Succeeded={earlyResult.Succeeded}, Message={earlyResult.Message}");
        }

        var volCmdDoc = await recvTask;
        Assert.Equal("SET_VOLUME", volCmdDoc.RootElement.GetProperty("action").GetString());
        Assert.Equal(62, volCmdDoc.RootElement.GetProperty("payload").GetProperty("virtual_volume").GetInt32());
        var cmdId = volCmdDoc.RootElement.GetProperty("id").GetString()!;

        await SendJsonAsync(ws, new
        {
            v = 1,
            id = "ack-vol-1",
            type = "ACK",
            action = "SET_VOLUME",
            ts = DateTimeOffset.UtcNow,
            reply_to = cmdId,
            ok = true,
            payload = new { virtual_volume = 62 }
        });

        var volResult = await volTask;
        Assert.True(volResult.Succeeded);
        Assert.True(volResult.DeliveredLive);

        // 6. Verify persisted state in DB (wifi, uptime, audiobook progress, stats, completed sync job)
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var device = await db.Devices.AsNoTracking().FirstAsync(d => d.Id == deviceId);
            var status = DeviceStatusDto.ParseOrDefault(device.ReportedStatusJson);
            Assert.Equal("KinderWLAN", status.Wifi?.Ssid);
            Assert.Equal(84, status.Wifi?.SignalPercent);
            Assert.Equal(3600, status.UptimeSeconds);

            var link = await db.DeviceAlbums.AsNoTracking().FirstAsync(da => da.DeviceId == deviceId && da.AlbumId == albumId);
            Assert.Equal(2, link.SavedTrackIndex);
            Assert.Equal(145.5, link.SavedTimePos);
            var stats = AlbumStatisticsDocumentDto.ParseOrDefault(link.StatsJson);
            Assert.Equal(4, stats.AlbumStats.PlayCount);
            Assert.Equal(1850.5, stats.AlbumStats.TotalListenSeconds);

            var completedJob = await db.SyncJobs.AsNoTracking().FirstAsync(j => j.Id == pendingJobId);
            Assert.Equal(SyncJobStatus.Completed, completedJob.Status);
            Assert.Equal(100, completedJob.ProgressPercent);
        }

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
    }

    [Fact]
    public async Task PhaseC3Pages_DashboardAlarmsAndSettings_RenderCleanlyWithDeviceData()
    {
        var sub = $"kc|c3-ui-{Guid.NewGuid():N}";
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var user = new User { AuthSubject = sub, Email = "ui@test.de", DisplayName = "Mama UI" };
            var hh = new Household { Name = "UI Test Haushalt" };
            db.AddRange(user, hh);
            db.HouseholdMembers.Add(new HouseholdMember { Household = hh, User = user, Role = HouseholdRole.Owner });
            var device = new Device
            {
                Household = hh,
                Name = "Kinderzimmer",
                HardwareId = "rpi-ui-1",
                TokenHash = TokenCrypto.Sha256Hex($"jb_dev_ui_{Guid.NewGuid():N}"),
                IsOnline = false,
                SoftwareVersion = "3.0.2",
                DiskFreeBytes = 10_000_000_000L,
                DiskTotalBytes = 32_000_000_000L,
                AlarmSoundsJson = "[{\"id\":\"bell.mp3\",\"name\":\"Glocke\",\"filename\":\"bell.mp3\"}]",
                ReportedStatusJson = "{\"screen_mode\":\"idle\",\"virtual_volume\":42,\"max_hardware_limit\":60,\"wifi\":{\"connected\":true,\"ssid\":\"Heimnetz\",\"signal_percent\":80}}"
            };
            var album = new Album
            {
                Household = hh,
                FolderSlug = "pumuckl-ui",
                Title = "Meister Eder und sein Pumuckl",
                Artist = "BR",
                Audiobook = true
            };
            db.AddRange(device, album);
            db.Alarms.Add(new Alarm
            {
                Device = device,
                Time = "07:00",
                Label = "Aufstehen",
                Enabled = true,
                WeekdaysJson = "[0,1,2,3,4]",
                Sound = "bell.mp3",
                Volume = 60
            });
            db.DeviceAlbums.Add(new DeviceAlbum
            {
                Device = device,
                Album = album,
                TagId = "445566",
                StatsJson = "{\"album_stats\":{\"play_count\":5,\"completed_count\":3,\"total_listen_seconds\":2400}}"
            });
            await db.SaveChangesAsync();
        }

        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Test-User-Sub", sub);
        client.DefaultRequestHeaders.Add("X-Test-User-Name", "Mama UI");

        var dashResp = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, dashResp.StatusCode);
        var dashHtml = await dashResp.Content.ReadAsStringAsync();
        Assert.Contains("Live-Player", dashHtml);
        Assert.Contains("Kinderzimmer", dashHtml);
        Assert.Contains("Heimnetz", dashHtml);
        Assert.Contains("Meister Eder und sein Pumuckl", dashHtml);

        var alarmsResp = await client.GetAsync("/alarms");
        Assert.Equal(HttpStatusCode.OK, alarmsResp.StatusCode);
        var alarmsHtml = await alarmsResp.Content.ReadAsStringAsync();
        Assert.Contains("07:00", alarmsHtml);
        Assert.Contains("Aufstehen", alarmsHtml);
        Assert.Contains("Glocke", alarmsHtml);

        var settingsResp = await client.GetAsync("/settings");
        Assert.Equal(HttpStatusCode.OK, settingsResp.StatusCode);
        var settingsHtml = await settingsResp.Content.ReadAsStringAsync();
        Assert.Contains("Box-Einstellungen", settingsHtml);
        Assert.Contains("Schlafenszeit", settingsHtml);
        Assert.Contains("Lautstärkeausgleich", settingsHtml);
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
