using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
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
using JukePI.Shared.Dtos;

namespace JukePI.WebApp.Test;

public sealed class PhaseC8BackupAndHardeningTests : IClassFixture<WebAppIntegrationTests.TestWebApplicationFactory>
{
    private readonly WebAppIntegrationTests.TestWebApplicationFactory _factory;

    public PhaseC8BackupAndHardeningTests(WebAppIntegrationTests.TestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task ExportAndImport_HouseholdBackup_RoundtripsConfigAlarmsRadiosCoversTagsProgressAndStats()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var backupService = scope.ServiceProvider.GetRequiredService<IBackupService>();

        var household = new Household { Name = "Familie Backup-Test" };
        var device = new Device
        {
            Household = household,
            Name = "Kinderzimmer",
            HardwareId = "rpi-c8-roundtrip",
            TokenHash = TokenCrypto.Sha256Hex($"jb_dev_c8_{Guid.NewGuid():N}"),
            DesiredConfigVersion = 2,
            DesiredConfigJson = new DeviceConfigDto
            {
                Version = 2,
                DeviceName = "Kinderzimmer",
                Volume = new VolumeConfigDto { MaxHardwareLimit = 52, StartupVolume = 30, CurrentVirtualVolume = 35 },
                UsageLimits = new UsageLimitsConfigDto { Enabled = true, MorningStart = "07:15", EveningEnd = "19:45" }
            }.ToJson()
        };

        var alarm = new Alarm
        {
            Device = device,
            Time = "06:45",
            Label = "Schule",
            Enabled = true,
            WeekdaysJson = "[0,1,2,3,4]",
            Sound = "sanft.mp3",
            Volume = 55,
            FadeInSeconds = 20,
            SnoozeMinutes = 7,
            MaxSnoozeCount = 2
        };

        var audioAlbumId = Guid.CreateVersion7();
        var radioAlbumId = Guid.CreateVersion7();
        var audioCover = CoverImageProcessor.GenerateFallbackCover("Bibi Blocksberg", "Kiddinx", isRadio: false);
        var radioCover = CoverImageProcessor.GenerateFallbackCover("Die Maus Radio", "WDR", isRadio: true);

        var audioCoverKey = LibraryService.GetAlbumCoverRelativeKey(household.Id, audioAlbumId);
        var radioCoverKey = LibraryService.GetAlbumCoverRelativeKey(household.Id, radioAlbumId);
        await WriteStorageFileAsync(audioCoverKey, audioCover.JpegBytes);
        await WriteStorageFileAsync(radioCoverKey, radioCover.JpegBytes);

        // Also place a dummy mp3 file to verify audio files are NOT packaged into the compact backup ZIP
        var dummyMp3Key = $"{LibraryService.GetAlbumRelativeDir(household.Id, audioAlbumId)}/01 - Intro.mp3";
        await WriteStorageFileAsync(dummyMp3Key, new byte[2048]);

        var audioAlbum = new Album
        {
            Id = audioAlbumId,
            Household = household,
            FolderSlug = "bibi-blocksberg-hexerei",
            MediaType = AlbumMediaType.Album,
            Title = "Bibi Blocksberg – Hexerei",
            Artist = "Kiddinx",
            Audiobook = true,
            CoverStorageKey = audioCoverKey,
            TracksJson = """[{"file":"01 - Intro.mp3","title":"Kapitel 1","duration":185.5}]""",
            TotalBytes = audioCover.JpegBytes.LongLength + 2048
        };

        var radioAlbum = new Album
        {
            Id = radioAlbumId,
            Household = household,
            FolderSlug = "die-maus-radio",
            MediaType = AlbumMediaType.Radio,
            Title = "Die Maus Radio",
            Artist = "WDR",
            Audiobook = false,
            StreamUrl = "https://wdr-diemaus-live.icecastssl.wdr.de/wdr/diemaus/live/mp3/128/stream.mp3",
            StationsJson = """[{"name":"Die Maus","stream_url":"https://wdr-diemaus-live.icecastssl.wdr.de/wdr/diemaus/live/mp3/128/stream.mp3","subtitle":"WDR Kinder"}]""",
            CoverStorageKey = radioCoverKey,
            TotalBytes = radioCover.JpegBytes.LongLength
        };

        const string statsJson = """{"album_stats":{"play_count":12,"completed_count":4,"total_listen_seconds":3600},"tracks":{}}""";
        var audioLink = new DeviceAlbum
        {
            Device = device,
            Album = audioAlbum,
            TagId = "584191175012",
            SyncStatus = DeviceAlbumSyncStatus.Synced,
            SyncedContentVersion = 1,
            SyncedMetaVersion = 1,
            SavedTrackIndex = 2,
            SavedTimePos = 94.5,
            StatsJson = statsJson
        };
        var radioLink = new DeviceAlbum
        {
            Device = device,
            Album = radioAlbum,
            TagId = "112233445566",
            SyncStatus = DeviceAlbumSyncStatus.Synced,
            SyncedContentVersion = 1,
            SyncedMetaVersion = 1
        };

        db.AddRange(household, device, alarm, audioAlbum, radioAlbum, audioLink, radioLink);
        await db.SaveChangesAsync();

        // 1. Export household backup
        var export = await backupService.ExportBackupAsync(household.Id);
        Assert.True(export.Succeeded, export.Message);
        Assert.NotNull(export.ZipBytes);
        Assert.NotNull(export.Summary);
        Assert.Equal("household", export.Summary!.Scope);
        Assert.Equal(1, export.Summary.DeviceCount);
        Assert.Equal(2, export.Summary.AlbumCount);
        Assert.Equal(1, export.Summary.AlarmCount);
        Assert.Equal(2, export.Summary.CoverCount);
        Assert.EndsWith(".zip", export.FileName, StringComparison.OrdinalIgnoreCase);

        // Verify ZIP structure has metadata + covers, and NO .mp3 files
        using (var verifyMs = new MemoryStream(export.ZipBytes!))
        using (var zip = new ZipArchive(verifyMs, ZipArchiveMode.Read))
        {
            Assert.NotNull(zip.GetEntry("backup_manifest.json"));
            Assert.NotNull(zip.GetEntry("devices.json"));
            Assert.NotNull(zip.GetEntry("albums.json"));
            Assert.NotNull(zip.GetEntry($"covers/{audioAlbumId:D}.jpg"));
            Assert.NotNull(zip.GetEntry($"covers/{radioAlbumId:D}.jpg"));
            Assert.DoesNotContain(zip.Entries, e => e.FullName.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase));
        }

        // 2. Mutate database (simulate accidental changes & deleted radio/alarms)
        device.DesiredConfigJson = new DeviceConfigDto
        {
            Version = 3,
            DeviceName = "Kinderzimmer",
            Volume = new VolumeConfigDto { MaxHardwareLimit = 90 }
        }.ToJson();
        db.Alarms.Remove(alarm);
        db.DeviceAlbums.Remove(radioLink);
        db.Albums.Remove(radioAlbum);
        audioAlbum.Title = "Geänderter Titel";
        audioLink.TagId = string.Empty;
        audioLink.SavedTrackIndex = 0;
        audioLink.SavedTimePos = 0;
        audioLink.StatsJson = "{}";
        await db.SaveChangesAsync();

        // 3. Import backup back into the household
        await using var importStream = new MemoryStream(export.ZipBytes!);
        var import = await backupService.ImportBackupAsync(household.Id, importStream);
        Assert.True(import.Succeeded, import.Message);
        Assert.NotNull(import.Summary);
        Assert.Equal(1, import.Summary!.DevicesMatched);
        Assert.Equal(1, import.Summary.ConfigsRestored);
        Assert.Equal(1, import.Summary.AlarmsRestored);
        Assert.Equal(1, import.Summary.AlbumsUpdated);
        Assert.Equal(1, import.Summary.RadiosCreated);
        Assert.Equal(2, import.Summary.CoversRestored);
        Assert.Equal(2, import.Summary.AssignmentsRestored);
        Assert.Equal(0, import.Summary.SkippedMissingAudioAlbums);

        // 4. Verify database state & enqueued sync jobs
        using var verifyScope = _factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();

        var restoredDevice = await verifyDb.Devices.AsNoTracking()
            .Include(d => d.Alarms)
            .Include(d => d.DeviceAlbums)
            .ThenInclude(da => da.Album)
            .FirstAsync(d => d.Id == device.Id);

        var restoredCfg = DeviceConfigDto.ParseOrDefault(restoredDevice.DesiredConfigJson);
        Assert.Equal(52, restoredCfg.Volume.MaxHardwareLimit);
        Assert.True(restoredCfg.UsageLimits.Enabled);
        Assert.Equal("07:15", restoredCfg.UsageLimits.MorningStart);

        var restoredAlarm = Assert.Single(restoredDevice.Alarms);
        Assert.Equal("06:45", restoredAlarm.Time);
        Assert.Equal("Schule", restoredAlarm.Label);
        Assert.Equal("sanft.mp3", restoredAlarm.Sound);

        var restoredAudioLink = restoredDevice.DeviceAlbums.Single(da => da.AlbumId == audioAlbumId);
        Assert.Equal("Bibi Blocksberg – Hexerei", restoredAudioLink.Album.Title);
        Assert.Equal("584191175012", restoredAudioLink.TagId);
        Assert.Equal(2, restoredAudioLink.SavedTrackIndex);
        Assert.Equal(94.5, restoredAudioLink.SavedTimePos);
        Assert.Contains("\"play_count\":12", restoredAudioLink.StatsJson);

        var restoredRadioLink = restoredDevice.DeviceAlbums.Single(da => da.Album.MediaType == AlbumMediaType.Radio);
        Assert.Equal("Die Maus Radio", restoredRadioLink.Album.Title);
        Assert.Equal("112233445566", restoredRadioLink.TagId);
        Assert.False(string.IsNullOrWhiteSpace(restoredRadioLink.Album.CoverStorageKey));

        var pendingJobs = await verifyDb.SyncJobs.AsNoTracking()
            .Where(j => j.DeviceId == device.Id && j.Status == SyncJobStatus.Pending)
            .Select(j => j.JobType)
            .ToListAsync();

        Assert.Contains(SyncJobType.SyncConfig, pendingJobs);
        Assert.Contains(SyncJobType.SyncAlarms, pendingJobs);
        Assert.Contains(SyncJobType.UpdateMeta, pendingJobs);
        Assert.Contains(SyncJobType.UpdateCover, pendingJobs);
        Assert.Contains(SyncJobType.DownloadAlbum, pendingJobs);
    }

    [Fact]
    public async Task ExportDeviceBackup_AndImportIntoRepairedDevice_MapsConfigAlarmsAndAssignments()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var backupService = scope.ServiceProvider.GetRequiredService<IBackupService>();

        var household = new Household { Name = "Familie SD-Tausch" };
        var oldDevice = new Device
        {
            Household = household,
            Name = "Alte JukePI",
            HardwareId = "rpi-old-sd",
            TokenHash = TokenCrypto.Sha256Hex($"jb_dev_old_{Guid.NewGuid():N}"),
            DesiredConfigJson = new DeviceConfigDto
            {
                DeviceName = "Alte JukePI",
                Volume = new VolumeConfigDto { MaxHardwareLimit = 48, StartupVolume = 25 }
            }.ToJson()
        };
        var otherDevice = new Device
        {
            Household = household,
            Name = "Zweitbox",
            HardwareId = "rpi-other",
            TokenHash = TokenCrypto.Sha256Hex($"jb_dev_oth_{Guid.NewGuid():N}")
        };
        var alarm = new Alarm
        {
            Device = oldDevice,
            Time = "07:30",
            Label = "Aufstehen",
            Enabled = true,
            WeekdaysJson = "[0,1,2,3,4,5,6]"
        };
        var album = new Album
        {
            Household = household,
            FolderSlug = "pumuckl-folge-1",
            MediaType = AlbumMediaType.Album,
            Title = "Pumuckl Folge 1",
            Artist = "Ellis Kaut",
            Audiobook = true
        };
        var oldLink = new DeviceAlbum
        {
            Device = oldDevice,
            Album = album,
            TagId = "9988776655",
            SavedTrackIndex = 4,
            SavedTimePos = 12.0,
            StatsJson = """{"album_stats":{"play_count":7},"tracks":{}}"""
        };

        db.AddRange(household, oldDevice, otherDevice, alarm, album, oldLink);
        await db.SaveChangesAsync();

        // Export only oldDevice
        var export = await backupService.ExportBackupAsync(household.Id, oldDevice.Id);
        Assert.True(export.Succeeded, export.Message);
        Assert.Equal("device", export.Summary!.Scope);
        Assert.Equal(1, export.Summary.DeviceCount);

        // Simulate re-paired replacement Raspberry Pi with a new Device.Id and new HardwareId
        var replacementDevice = new Device
        {
            Household = household,
            Name = "Neue Kinderzimmer-Box",
            HardwareId = "rpi-new-sd",
            TokenHash = TokenCrypto.Sha256Hex($"jb_dev_new_{Guid.NewGuid():N}")
        };
        db.Devices.Add(replacementDevice);
        await db.SaveChangesAsync();

        await using var zipStream = new MemoryStream(export.ZipBytes!);
        var import = await backupService.ImportBackupAsync(
            household.Id,
            zipStream,
            new BackupImportOptions(TargetDeviceId: replacementDevice.Id));

        Assert.True(import.Succeeded, import.Message);
        Assert.Equal(1, import.Summary!.DevicesMatched);
        Assert.Equal(1, import.Summary.ConfigsRestored);
        Assert.Equal(1, import.Summary.AlarmsRestored);
        Assert.Equal(1, import.Summary.AssignmentsRestored);

        using var verifyScope = _factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var loadedNew = await verifyDb.Devices.AsNoTracking()
            .Include(d => d.Alarms)
            .Include(d => d.DeviceAlbums)
            .FirstAsync(d => d.Id == replacementDevice.Id);

        // Preserves new device's name while applying restored volume/settings
        Assert.Equal("Neue Kinderzimmer-Box", loadedNew.Name);
        var cfg = DeviceConfigDto.ParseOrDefault(loadedNew.DesiredConfigJson);
        Assert.Equal(48, cfg.Volume.MaxHardwareLimit);
        Assert.Single(loadedNew.Alarms);
        var link = Assert.Single(loadedNew.DeviceAlbums);
        Assert.Equal("9988776655", link.TagId);
        Assert.Equal(4, link.SavedTrackIndex);
    }

    [Fact]
    public async Task ImportBackup_WhenAudioAlbumMissing_ReportsGermanWarningAndSkipsGracefully()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var backupService = scope.ServiceProvider.GetRequiredService<IBackupService>();

        var household = new Household { Name = "Familie Missing Audio" };
        var album = new Album
        {
            Household = household,
            FolderSlug = "deleted-audio-album",
            MediaType = AlbumMediaType.Album,
            Title = "Gelöschtes Hörspiel",
            Artist = "Test"
        };
        db.AddRange(household, album);
        await db.SaveChangesAsync();

        var export = await backupService.ExportBackupAsync(household.Id);
        Assert.True(export.Succeeded);

        db.Albums.Remove(album);
        await db.SaveChangesAsync();

        await using var zipStream = new MemoryStream(export.ZipBytes!);
        var import = await backupService.ImportBackupAsync(household.Id, zipStream);
        Assert.True(import.Succeeded, import.Message);
        Assert.Equal(1, import.Summary!.SkippedMissingAudioAlbums);
        Assert.Contains(import.Summary.Warnings, w => w.Contains("Gelöschtes Hörspiel"));
    }

    [Fact]
    public async Task BackupEndpoints_HttpExportImportTenantIsolationAndSettingsUi_WorkEndToEnd()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        // 1. Unauthenticated requests rejected
        var unauthExport = await client.GetAsync("/api/backup/export");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthExport.StatusCode);

        var unauthImport = await client.PostAsync("/api/backup/import", new MultipartFormDataContent());
        Assert.Equal(HttpStatusCode.Unauthorized, unauthImport.StatusCode);

        // Seed Household A and Household B
        var subA = $"kc|c8-http-a-{Guid.NewGuid():N}";
        var subB = $"kc|c8-http-b-{Guid.NewGuid():N}";
        Guid devAId;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var userA = new User { AuthSubject = subA, Email = "a@c8.de", DisplayName = "Mama A" };
            var userB = new User { AuthSubject = subB, Email = "b@c8.de", DisplayName = "Papa B" };
            var hhA = new Household { Name = "Haushalt A" };
            var hhB = new Household { Name = "Haushalt B" };
            var devA = new Device
            {
                Household = hhA,
                Name = "Box A",
                HardwareId = "rpi-a",
                TokenHash = TokenCrypto.Sha256Hex($"jb_dev_a_{Guid.NewGuid():N}")
            };

            db.AddRange(userA, userB, hhA, hhB, devA);
            db.HouseholdMembers.AddRange(
                new HouseholdMember { Household = hhA, User = userA, Role = HouseholdRole.Owner },
                new HouseholdMember { Household = hhB, User = userB, Role = HouseholdRole.Owner });
            await db.SaveChangesAsync();
            devAId = devA.Id;
        }

        // 2. Household A exports ZIP over HTTP
        using var exportReq = new HttpRequestMessage(HttpMethod.Get, "/api/backup/export");
        exportReq.Headers.Add("X-Test-User-Sub", subA);
        exportReq.Headers.Add("X-Test-User-Name", "Mama A");
        var exportResp = await client.SendAsync(exportReq);
        Assert.Equal(HttpStatusCode.OK, exportResp.StatusCode);
        Assert.Equal("application/zip", exportResp.Content.Headers.ContentType?.MediaType);
        Assert.Contains("no-store", exportResp.Headers.CacheControl?.ToString() ?? string.Empty);
        var zipBytes = await exportResp.Content.ReadAsByteArrayAsync();
        Assert.True(zipBytes.Length > 0);

        // 3. Tenant isolation: Household B cannot export or target Household A's device
        using var crossExportReq = new HttpRequestMessage(HttpMethod.Get, $"/api/backup/export?deviceId={devAId:D}");
        crossExportReq.Headers.Add("X-Test-User-Sub", subB);
        crossExportReq.Headers.Add("X-Test-User-Name", "Papa B");
        var crossExportResp = await client.SendAsync(crossExportReq);
        Assert.Equal(HttpStatusCode.NotFound, crossExportResp.StatusCode);

        using (var crossForm = new MultipartFormDataContent())
        {
            var fileContent = new ByteArrayContent(zipBytes);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
            crossForm.Add(fileContent, "file", "backup.zip");
            crossForm.Add(new StringContent(devAId.ToString("D")), "targetDeviceId");

            using var crossImportReq = new HttpRequestMessage(HttpMethod.Post, "/api/backup/import") { Content = crossForm };
            crossImportReq.Headers.Add("X-Test-User-Sub", subB);
            crossImportReq.Headers.Add("X-Test-User-Name", "Papa B");
            var crossImportResp = await client.SendAsync(crossImportReq);
            Assert.Equal(HttpStatusCode.NotFound, crossImportResp.StatusCode);
        }

        // 4. Household A imports backup over HTTP
        using (var importForm = new MultipartFormDataContent())
        {
            var fileContent = new ByteArrayContent(zipBytes);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
            importForm.Add(fileContent, "file", "backup.zip");
            importForm.Add(new StringContent("true"), "restoreConfig");
            importForm.Add(new StringContent("true"), "restoreAlarms");
            importForm.Add(new StringContent("true"), "restoreAlbums");
            importForm.Add(new StringContent("true"), "restoreStats");

            using var importReq = new HttpRequestMessage(HttpMethod.Post, "/api/backup/import") { Content = importForm };
            importReq.Headers.Add("X-Test-User-Sub", subA);
            importReq.Headers.Add("X-Test-User-Name", "Mama A");
            var importResp = await client.SendAsync(importReq);
            Assert.Equal(HttpStatusCode.OK, importResp.StatusCode);

            using var doc = JsonDocument.Parse(await importResp.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(1, doc.RootElement.GetProperty("summary").GetProperty("devices_matched").GetInt32());
        }

        // 5. Settings page renders Backup & Export tab
        using var settingsReq = new HttpRequestMessage(HttpMethod.Get, "/settings");
        settingsReq.Headers.Add("X-Test-User-Sub", subA);
        settingsReq.Headers.Add("X-Test-User-Name", "Mama A");
        var settingsResp = await client.SendAsync(settingsReq);
        Assert.Equal(HttpStatusCode.OK, settingsResp.StatusCode);
        var settingsHtml = await settingsResp.Content.ReadAsStringAsync();
        Assert.Contains("Backup &amp; Export", settingsHtml);
    }

    [Fact]
    public async Task ImportBackup_RejectsCorruptZipPathTraversalAndUnsupportedVersion()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var backupService = scope.ServiceProvider.GetRequiredService<IBackupService>();

        var household = new Household { Name = "Familie Validation" };
        db.Households.Add(household);
        await db.SaveChangesAsync();

        // 1. Corrupt non-ZIP payload
        await using (var corrupt = new MemoryStream(Encoding.UTF8.GetBytes("not-a-zip-archive")))
        {
            var res = await backupService.ImportBackupAsync(household.Id, corrupt);
            Assert.False(res.Succeeded);
            Assert.Equal(400, res.HttpStatusCode);
        }

        // 2. Path traversal entry
        var traversalZip = BuildZipBytes(("../evil.txt", "pwned"));
        await using (var traversal = new MemoryStream(traversalZip))
        {
            var res = await backupService.ImportBackupAsync(household.Id, traversal);
            Assert.False(res.Succeeded);
            Assert.Equal(400, res.HttpStatusCode);
            Assert.Contains("Unsicherer Dateipfad", res.Message);
        }

        // 3. Missing manifest
        var noManifestZip = BuildZipBytes(("devices.json", "[]"));
        await using (var noManifest = new MemoryStream(noManifestZip))
        {
            var res = await backupService.ImportBackupAsync(household.Id, noManifest);
            Assert.False(res.Succeeded);
            Assert.Equal(400, res.HttpStatusCode);
            Assert.Contains("backup_manifest.json", res.Message);
        }

        // 4. Unsupported format_version
        var futureVersionZip = BuildZipBytes(("backup_manifest.json", """{"format_version":99}"""));
        await using (var futureVersion = new MemoryStream(futureVersionZip))
        {
            var res = await backupService.ImportBackupAsync(household.Id, futureVersion);
            Assert.False(res.Succeeded);
            Assert.Equal(400, res.HttpStatusCode);
            Assert.Contains("Nicht unterstützte Backup-Version", res.Message);
        }
    }

    private async Task WriteStorageFileAsync(string relativeKey, byte[] content)
    {
        var fullPath = Path.Combine(
            _factory.StorageRootPath,
            relativeKey.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        await File.WriteAllBytesAsync(fullPath, content);
    }

    private static byte[] BuildZipBytes(params (string Name, string Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(name);
                using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
                writer.Write(content);
            }
        }
        return ms.ToArray();
    }
}
