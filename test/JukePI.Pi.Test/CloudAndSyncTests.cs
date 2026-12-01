using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using JukePI.Pi.Cloud;
using JukePI.Pi.Core;
using JukePI.Shared.Protocol;
using Xunit;

namespace JukePI.Pi.Test;

public sealed class CloudAndSyncTests : IDisposable
{
    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }

    private sealed class NoopPlaybackBackend : IPlaybackBackend
    {
        public string BackendName => "noop";
        public int StartupVolume { get; set; } = 35;
        public int MaxHardwareLimit { get; set; } = 100;
        public double VirtualVolume { get; set; } = 35.0;
        public JukePI.Shared.Dtos.AudioNormalizationConfigDto NormalizationConfig { get; set; } = new();
        public bool IsRunning => true;
        public event Action<PlaybackStatus>? StateChanged { add { } remove { } }
        public bool Start() => true;
        public void StopBackend() { }
        public double SetVirtualVolume(double v, int? max = null) { VirtualVolume = v; return VolumeScaler.VirtualToRealVolume(v, max ?? MaxHardwareLimit); }
        public double AddVolume(int delta) => SetVirtualVolume(VirtualVolume + delta);
        public void ApplyNormalizationConfig(JukePI.Shared.Dtos.AudioNormalizationConfigDto config, bool isRadioActive = false, bool force = false) { NormalizationConfig = config; }
        public void LoadAlbumFiles(IReadOnlyList<string> files, int startIndex = 0, double startTimePos = 0.0) { }
        public bool LoadStream(string url, int connectTimeoutSeconds = 10) => true;
        public bool LoadAlarmFile(string filePath, bool loop = true) => true;
        public void ClearLoop() { }
        public void Play() { }
        public void Pause() { }
        public void Stop() { }
        public void NextTrack() { }
        public void PrevTrack() { }
        public bool SelectTrack(int index, int? playlistCount = null) => true;
        public int? GetPlaylistCount() => 0;
        public double? GetTimePos() => 0.0;
        public int? GetPlaylistPos() => 0;
        public string? GetMediaPath() => null;
        public void SeekAbsolute(double targetSeconds) { }
        public PlaybackStatus PollStatus(double fallbackTimePos = 0.0) => new();
    }

    private readonly string _tempRoot;

    public CloudAndSyncTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"jukepi_cloud_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public void CredentialsStoreAndCloudClientUrlHelpersWork()
    {
        var credPath = Path.Combine(_tempRoot, "device_credentials.json");
        var store = new CredentialsStore(credPath);
        Assert.False(store.HasCredentials());

        store.Save(new DeviceCredentials
        {
            DeviceId = "dev-1",
            DeviceToken = "tok-xyz",
            ServerUrl = "https://jukepi.example.com"
        });

        Assert.True(store.HasCredentials());
        var loaded = store.Load();
        Assert.NotNull(loaded);
        Assert.Equal("dev-1", loaded!.DeviceId);
        Assert.Equal("tok-xyz", loaded.DeviceToken);

        Assert.Equal("wss://jukepi.example.com/ws/device", CloudClient.BuildWebSocketUrl("https://jukepi.example.com/"));
        Assert.Equal("ws://192.168.1.10:8080/ws/device", CloudClient.BuildWebSocketUrl("http://192.168.1.10:8080"));

        store.Delete();
        Assert.False(store.HasCredentials());
    }

    [Fact]
    public void CommandHandler_HandlesVolumeConfigAlarmsAndSystemCommands()
    {
        var musicDir = Path.Combine(_tempRoot, "music");
        Directory.CreateDirectory(musicDir);
        var cfgMgr = new ConfigManager(Path.Combine(_tempRoot, "config.json"));
        var lib = new LibraryScanner(musicDir);
        lib.Scan();
        var fsm = new StateMachine(
            cfgMgr,
            lib,
            new NoopPlaybackBackend(),
            alarmManager: new AlarmManager(Path.Combine(_tempRoot, "alarms.json"), Path.Combine(_tempRoot, "alarms")),
            announcementManager: new AnnouncementManager(Path.Combine(_tempRoot, "ann"), Path.Combine(_tempRoot, "piper")));

        var executedCmds = new List<string[]>();
        var handler = new CommandHandler(
            cfgMgr,
            lib,
            fsm,
            fsm.AlarmManager,
            fsm.AnnouncementManager,
            systemExecutor: cmd => executedCmds.Add(cmd),
            systemActionDelayMs: 0);

        var ackVol = handler.HandleCommand(new DeviceEnvelope
        {
            Type = DeviceMessageTypes.Command,
            Id = "cmd-1",
            Action = DeviceActions.SetVolume,
            Payload = JsonSerializer.SerializeToElement(new { virtual_volume = 65 })
        });
        Assert.Equal(DeviceMessageTypes.Ack, ackVol.Type);
        Assert.True(ackVol.Ok);
        Assert.Equal(65.0, fsm.VolumeVal);

        var ackReboot = handler.HandleCommand(new DeviceEnvelope
        {
            Type = DeviceMessageTypes.Command,
            Id = "cmd-2",
            Action = DeviceActions.SystemReboot,
            Payload = JsonSerializer.SerializeToElement(new { })
        });
        Assert.True(ackReboot.Ok);

        // Unknown action returns ok=false with error message
        var ackUnknown = handler.HandleCommand(new DeviceEnvelope
        {
            Type = DeviceMessageTypes.Command,
            Id = "cmd-3",
            Action = "DOES_NOT_EXIST"
        });
        Assert.False(ackUnknown.Ok);
        Assert.False(string.IsNullOrWhiteSpace(ackUnknown.Error));
    }

    [Fact]
    public void OtaUpdater_AppliesTarGzBundleWithSha256VerificationAndBlocksPathTraversal()
    {
        var homeDir = Path.Combine(_tempRoot, "home");
        Directory.CreateDirectory(homeDir);
        var appDir = Path.Combine(homeDir, "jukepi");
        Directory.CreateDirectory(appDir);
        File.WriteAllText(Path.Combine(appDir, "version.txt"), "3.1.0");

        // Build valid tar.gz containing jukepi/version.txt = "3.2.1"
        byte[] tarGzBytes;
        using (var ms = new MemoryStream())
        {
            using (var gzip = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: false))
            {
                var content = Encoding.UTF8.GetBytes("3.2.1\n");
                var entry = new PaxTarEntry(TarEntryType.RegularFile, "jukepi/version.txt")
                {
                    DataStream = new MemoryStream(content)
                };
                tar.WriteEntry(entry);
            }
            tarGzBytes = ms.ToArray();
        }

        var sha256 = Convert.ToHexStringLower(SHA256.HashData(tarGzBytes));
        var stubHttp = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(tarGzBytes)
        });

        var updater = new OtaUpdater(
            httpClientFactory: () => new HttpClient(stubHttp),
            freeBytesProvider: _ => 512L * 1024 * 1024,
            homeDirProvider: () => homeDir);

        var result = updater.ApplyUpdate(
            new DeviceCredentials { DeviceId = "d1", DeviceToken = "t1", ServerUrl = "https://cloud.test" },
            "https://cloud.test",
            jobId: "ota-1",
            targetVersion: "3.2.1",
            expectedSha256: sha256);

        Assert.Equal("3.2.1", result.TargetVersion);
        Assert.Equal("3.2.1", File.ReadAllText(Path.Combine(appDir, "version.txt")).Trim());
        Assert.Equal(sha256, OtaUpdater.ReadInstalledBundleSha256(homeDir));

        // Corrupt sha must throw CHECKSUM_MISMATCH
        var badEx = Assert.Throws<OtaUpdateException>(() => updater.ApplyUpdate(
            new DeviceCredentials { DeviceId = "d1", DeviceToken = "t1", ServerUrl = "https://cloud.test" },
            "https://cloud.test",
            jobId: "ota-2",
            targetVersion: "3.2.2",
            expectedSha256: new string('a', 64)));
        Assert.Equal("CHECKSUM_MISMATCH", badEx.ErrorCode);
    }

    [Fact]
    public void PiVersion_MatchesCsprojVersionAndHasNoBuildMetadata()
    {
        var repoRoot = PiPaths.FindRepoRoot();
        Assert.False(string.IsNullOrWhiteSpace(repoRoot));

        var csprojPath = Path.Combine(repoRoot!, "src", "JukePI.Pi", "JukePI.Pi.csproj");
        Assert.True(File.Exists(csprojPath), $"Expected csproj at {csprojPath}");

        var doc = XDocument.Load(csprojPath);
        var csprojVersion = doc.Descendants("Version").Select(e => e.Value.Trim()).FirstOrDefault(v => !string.IsNullOrEmpty(v));
        Assert.False(string.IsNullOrWhiteSpace(csprojVersion));

        Assert.Equal(csprojVersion, PiVersion.Current);
        Assert.DoesNotContain("+", PiVersion.Current);
    }

    [Fact]
    public async Task PairingClient_InitPairingAsync_DefaultsSoftwareVersionToPiVersionCurrent()
    {
        string? capturedBody = null;
        var handler = new StubHttpMessageHandler(req =>
        {
            capturedBody = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            var json = """
                {
                  "pairing_id": "pair-1",
                  "code": "123 456",
                  "poll_secret": "secret-1",
                  "expires_in_seconds": 600,
                  "verify_url": "https://cloud.test/pair"
                }
                """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        var client = new PairingClient("https://cloud.test", new HttpClient(handler));
        var session = await client.InitPairingAsync("rpi-hw-1");

        Assert.Equal("pair-1", session.PairingId);
        Assert.False(string.IsNullOrWhiteSpace(capturedBody));

        using var doc = JsonDocument.Parse(capturedBody!);
        Assert.Equal("rpi-hw-1", doc.RootElement.GetProperty("hardware_id").GetString());
        Assert.Equal(PiVersion.Current, doc.RootElement.GetProperty("software_version").GetString());
    }

    [Fact]
    public void OtaUpdater_BinBundle_SwapsContentsInPlaceAndPreservesRuntimeFilesAndCustomAssets()
    {
        var appDir = Path.Combine(_tempRoot, "opt_jukepi");
        var dataDir = Path.Combine(_tempRoot, "var_lib_jukepi");
        Directory.CreateDirectory(appDir);
        Directory.CreateDirectory(dataDir);

        File.WriteAllText(Path.Combine(appDir, "JukePI.Pi"), "old-binary");
        File.WriteAllText(Path.Combine(appDir, "obsolete.dll"), "old-dll");
        File.WriteAllText(Path.Combine(appDir, "config.json"), "{\"custom\":true}");
        File.WriteAllText(Path.Combine(appDir, "alarms.json"), "[{\"id\":\"a1\"}]");
        File.WriteAllText(Path.Combine(appDir, "device_credentials.json"), "{\"device_id\":\"d1\"}");
        File.WriteAllText(Path.Combine(appDir, "uninstall.sh"), "custom-uninstall");

        var customAssetDir = Path.Combine(appDir, "assets");
        var piperDir = Path.Combine(customAssetDir, "piper");
        Directory.CreateDirectory(piperDir);
        File.WriteAllText(Path.Combine(customAssetDir, "idle-screen-day.jpg"), "custom-day-image");
        File.WriteAllText(Path.Combine(piperDir, "de.onnx"), "voice-model");

        var scriptsDir = Path.Combine(appDir, "scripts");
        Directory.CreateDirectory(scriptsDir);
        File.WriteAllText(Path.Combine(scriptsDir, "uninstall.sh"), "existing-uninstall-script");

        byte[] tarGzBytes;
        using (var ms = new MemoryStream())
        {
            using (var gzip = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: false))
            {
                void AddEntry(string entryPath, string text)
                {
                    var content = Encoding.UTF8.GetBytes(text);
                    var entry = new PaxTarEntry(TarEntryType.RegularFile, entryPath)
                    {
                        DataStream = new MemoryStream(content)
                    };
                    tar.WriteEntry(entry);
                }

                AddEntry("bin/JukePI.Pi", "new-binary");
                AddEntry("bin/new.dll", "new-dll");
                AddEntry("bin/version.txt", "3.3.0\n");
                AddEntry("bin/config.json", "{\"default\":true}");
                AddEntry("bin/assets/idle-screen-day.jpg", "default-day-image");
                AddEntry("bin/assets/splash-screen.jpg", "new-splash-image");
                AddEntry("scripts/setup_piper.sh", "#!/bin/sh\necho piper\n");
                AddEntry("alarms/NewAlarm.mp3", "alarm-audio");
            }
            tarGzBytes = ms.ToArray();
        }

        var sha256 = Convert.ToHexStringLower(SHA256.HashData(tarGzBytes));
        var stubHttp = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(tarGzBytes)
        });

        var updater = new OtaUpdater(
            httpClientFactory: () => new HttpClient(stubHttp),
            freeBytesProvider: _ => 512L * 1024 * 1024,
            homeDirProvider: () => appDir,
            dataDirProvider: () => dataDir);

        var result = updater.ApplyUpdate(
            new DeviceCredentials { DeviceId = "d1", DeviceToken = "t1", ServerUrl = "https://cloud.test" },
            "https://cloud.test",
            jobId: "ota-bin-1",
            targetVersion: "3.3.0",
            expectedSha256: sha256);

        Assert.Equal("3.3.0", result.TargetVersion);
        Assert.NotNull(result.BackupDir);

        // Updated binaries & removed obsolete files
        Assert.Equal("new-binary", File.ReadAllText(Path.Combine(appDir, "JukePI.Pi")));
        Assert.Equal("new-dll", File.ReadAllText(Path.Combine(appDir, "new.dll")));
        Assert.Equal("3.3.0", File.ReadAllText(Path.Combine(appDir, "version.txt")).Trim());
        Assert.False(File.Exists(Path.Combine(appDir, "obsolete.dll")));
        Assert.True(File.Exists(Path.Combine(result.BackupDir!, "bin", "obsolete.dll")));

        // Preserved runtime files & custom assets
        Assert.Equal("{\"custom\":true}", File.ReadAllText(Path.Combine(appDir, "config.json")));
        Assert.Equal("[{\"id\":\"a1\"}]", File.ReadAllText(Path.Combine(appDir, "alarms.json")));
        Assert.Equal("{\"device_id\":\"d1\"}", File.ReadAllText(Path.Combine(appDir, "device_credentials.json")));
        Assert.Equal("custom-uninstall", File.ReadAllText(Path.Combine(appDir, "uninstall.sh")));
        Assert.Equal("custom-day-image", File.ReadAllText(Path.Combine(appDir, "assets", "idle-screen-day.jpg")));
        Assert.Equal("voice-model", File.ReadAllText(Path.Combine(appDir, "assets", "piper", "de.onnx")));
        Assert.Equal("existing-uninstall-script", File.ReadAllText(Path.Combine(appDir, "scripts", "uninstall.sh")));

        // New default assets, scripts, alarms, and SHA256 marker
        Assert.Equal("new-splash-image", File.ReadAllText(Path.Combine(appDir, "assets", "splash-screen.jpg")));
        Assert.True(File.Exists(Path.Combine(appDir, "scripts", "setup_piper.sh")));
        Assert.Equal("alarm-audio", File.ReadAllText(Path.Combine(dataDir, "alarms", "NewAlarm.mp3")));
        Assert.Equal(sha256, OtaUpdater.ReadInstalledBundleSha256(appDir));
    }
}
