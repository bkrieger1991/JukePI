using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JukePI.Pi.Cloud;
using JukePI.Pi.Core;
using JukePI.Shared.Protocol;

namespace JukePI.Pi.Test;

public sealed class OtaMigrationRunnerTests : IDisposable
{
    private readonly string _tempRoot;

    public OtaMigrationRunnerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"jukepi-mig-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void RunPendingMigrations_ExecutesInOrder_IgnoresInvalidNames_AndIsIdempotent()
    {
        var appDir = Path.Combine(_tempRoot, "app");
        var dataDir = Path.Combine(_tempRoot, "data");
        var migrationsDir = Path.Combine(appDir, "scripts", "ota-migrations");
        Directory.CreateDirectory(migrationsDir);
        Directory.CreateDirectory(dataDir);

        File.WriteAllText(Path.Combine(migrationsDir, "README.md"), "# docs\n");
        File.WriteAllText(Path.Combine(migrationsDir, "bad_name.sh"), "#!/usr/bin/env bash\necho ignore\n");
        File.WriteAllText(Path.Combine(migrationsDir, "99_short.sh"), "#!/usr/bin/env bash\necho ignore\n");
        File.WriteAllText(Path.Combine(migrationsDir, "002_second.sh"), "#!/usr/bin/env bash\necho two\n");
        File.WriteAllText(Path.Combine(migrationsDir, "001_first.sh"), "#!/usr/bin/env bash\necho one\n");

        var executed = new List<(string Command, string[] Args, Dictionary<string, string> Env, int Timeout)>();
        var runner = new OtaMigrationRunner(
            commandExecutor: (cmd, args, env, timeout) =>
            {
                executed.Add((cmd, args.ToArray(), new Dictionary<string, string>(env), timeout));
                return (0, "ok", string.Empty, false);
            },
            isWindowsProvider: () => false,
            privilegedHelperAvailableProvider: () => true);

        var firstRun = runner.RunPendingMigrations(appDir, dataDir, "3.9.0");
        Assert.Equal(2, firstRun.AppliedCount);
        Assert.Equal(0, firstRun.FailedCount);
        Assert.Equal(0, firstRun.SkippedCount);
        Assert.Collection(
            executed,
            call =>
            {
                Assert.Equal("/usr/bin/env", call.Command);
                Assert.Equal(["bash", Path.Combine(migrationsDir, "001_first.sh")], call.Args);
                Assert.Equal(Path.GetFullPath(appDir), call.Env["JUKEPI_APP_DIR"]);
                Assert.Equal(Path.GetFullPath(dataDir), call.Env["JUKEPI_DATA_DIR"]);
                Assert.Equal("3.9.0", call.Env["JUKEPI_TARGET_VERSION"]);
                Assert.Equal("0", call.Env["JUKEPI_IS_PRIVILEGED"]);
                Assert.Equal(180, call.Timeout);
            },
            call =>
            {
                Assert.Equal("/usr/bin/env", call.Command);
                Assert.Equal(["bash", Path.Combine(migrationsDir, "002_second.sh")], call.Args);
            });

        // Second run with unchanged files must skip both
        executed.Clear();
        var secondRun = runner.RunPendingMigrations(appDir, dataDir, "3.9.0");
        Assert.Empty(executed);
        Assert.Equal(0, secondRun.AppliedCount);
        Assert.Equal(2, secondRun.SkippedCount);
        Assert.All(secondRun.Results, r => Assert.Equal("skipped_already_applied", r.Status));

        // Modifying 001_first.sh changes its SHA-256, causing only 001_first.sh to re-run
        File.WriteAllText(Path.Combine(migrationsDir, "001_first.sh"), "#!/usr/bin/env bash\necho one-v2\n");
        var thirdRun = runner.RunPendingMigrations(appDir, dataDir, "3.9.1");
        Assert.Equal(1, thirdRun.AppliedCount);
        Assert.Equal(1, thirdRun.SkippedCount);
        Assert.Single(executed);
        Assert.EndsWith("001_first.sh", executed[0].Args[1]);
    }

    [Fact]
    public void RunPendingMigrations_FailureAndTimeout_DoNotMarkApplied_AndRetryNextRun()
    {
        var appDir = Path.Combine(_tempRoot, "app_fail");
        var dataDir = Path.Combine(_tempRoot, "data_fail");
        var migrationsDir = Path.Combine(appDir, "scripts", "ota-migrations");
        Directory.CreateDirectory(migrationsDir);
        Directory.CreateDirectory(dataDir);

        File.WriteAllText(
            Path.Combine(migrationsDir, "001_fails.sh"),
            "#!/usr/bin/env bash\n# jukepi-migration: timeout=45\nexit 1\n");
        File.WriteAllText(
            Path.Combine(migrationsDir, "002_times_out.sh"),
            "#!/usr/bin/env bash\n# jukepi-migration: timeout=9999\nsleep 5\n");

        var attempt = 0;
        var seenTimeouts = new List<int>();
        var runner = new OtaMigrationRunner(
            commandExecutor: (cmd, args, env, timeout) =>
            {
                seenTimeouts.Add(timeout);
                if (attempt == 0)
                {
                    return args[1].EndsWith("001_fails.sh", StringComparison.Ordinal)
                        ? (12, string.Empty, "apt-get failed", false)
                        : (-1, string.Empty, string.Empty, true);
                }
                return (0, "recovered", string.Empty, false);
            },
            isWindowsProvider: () => false,
            privilegedHelperAvailableProvider: () => true);

        var run1 = runner.RunPendingMigrations(appDir, dataDir, "3.9.0");
        Assert.Equal(0, run1.AppliedCount);
        Assert.Equal(2, run1.FailedCount);
        Assert.Equal([45, 600], seenTimeouts); // 9999 clamped to MaxTimeoutSeconds (600)
        Assert.Equal("failed", run1.Results[0].Status);
        Assert.Contains("apt-get failed", run1.Results[0].Message);
        Assert.Equal("timeout", run1.Results[1].Status);
        Assert.False(File.Exists(Path.Combine(appDir, OtaMigrationRunner.AppliedMigrationsFilename)));

        // Subsequent run retries both and marks them applied upon success
        attempt = 1;
        var run2 = runner.RunPendingMigrations(appDir, dataDir, "3.9.0");
        Assert.Equal(2, run2.AppliedCount);
        Assert.Equal(0, run2.FailedCount);
        Assert.True(File.Exists(Path.Combine(appDir, OtaMigrationRunner.AppliedMigrationsFilename)));
    }

    [Fact]
    public void RunPendingMigrations_RequiresRootDirective_UsesHelperOrSkipsWhenUnavailable()
    {
        var appDir = Path.Combine(_tempRoot, "app_root");
        var dataDir = Path.Combine(_tempRoot, "data_root");
        var migrationsDir = Path.Combine(appDir, "scripts", "ota-migrations");
        Directory.CreateDirectory(migrationsDir);
        Directory.CreateDirectory(dataDir);

        File.WriteAllText(
            Path.Combine(migrationsDir, "001_root_task.sh"),
            "#!/usr/bin/env bash\n# jukepi-migration: requires-root\necho install\n");

        var helperAvailable = false;
        var executed = new List<(string Command, string[] Args, Dictionary<string, string> Env)>();
        var runner = new OtaMigrationRunner(
            commandExecutor: (cmd, args, env, _) =>
            {
                executed.Add((cmd, args.ToArray(), new Dictionary<string, string>(env)));
                return (0, "ok", string.Empty, false);
            },
            isWindowsProvider: () => false,
            privilegedHelperAvailableProvider: () => helperAvailable);

        var skippedRun = runner.RunPendingMigrations(appDir, dataDir, "3.9.0");
        Assert.Empty(executed);
        Assert.Equal(0, skippedRun.AppliedCount);
        Assert.Equal(1, skippedRun.SkippedCount);
        Assert.Equal("skipped_requires_root", skippedRun.Results[0].Status);

        helperAvailable = true;
        var appliedRun = runner.RunPendingMigrations(appDir, dataDir, "3.9.0");
        Assert.Equal(1, appliedRun.AppliedCount);
        Assert.Single(executed);
        Assert.Equal("sudo", executed[0].Command);
        Assert.Equal(["-n", OtaMigrationRunner.PrivilegedHelperPath, "001_root_task.sh"], executed[0].Args);
        Assert.Equal("1", executed[0].Env["JUKEPI_IS_PRIVILEGED"]);
    }

    [Fact]
    public void OtaUpdater_ApplyUpdate_ExtractsAndRunsMigrations_AndPreservesAppliedStateAcrossUpdates()
    {
        var appDir = Path.Combine(_tempRoot, "opt_jukepi");
        var dataDir = Path.Combine(_tempRoot, "var_lib_jukepi");
        Directory.CreateDirectory(appDir);
        Directory.CreateDirectory(dataDir);

        static byte[] BuildBundle(string version, string migrationScriptContent)
        {
            using var ms = new MemoryStream();
            using (var gzip = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: false))
            {
                void AddEntry(string path, string text)
                {
                    var bytes = Encoding.UTF8.GetBytes(text);
                    var entry = new PaxTarEntry(TarEntryType.RegularFile, path)
                    {
                        DataStream = new MemoryStream(bytes)
                    };
                    tar.WriteEntry(entry);
                }

                AddEntry("bin/JukePI.Pi", $"binary-{version}");
                AddEntry("bin/version.txt", $"{version}\n");
                AddEntry("scripts/ota-migrations/001_setup_something.sh", migrationScriptContent);
            }
            return ms.ToArray();
        }

        const string scriptContent = "#!/usr/bin/env bash\necho migrating\n";
        var bundle1 = BuildBundle("3.9.0", scriptContent);
        var sha1 = Convert.ToHexStringLower(SHA256.HashData(bundle1));
        var bundle2 = BuildBundle("3.9.1", scriptContent);
        var sha2 = Convert.ToHexStringLower(SHA256.HashData(bundle2));

        var currentBundle = bundle1;
        var stubHttp = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(currentBundle)
        });

        var execCount = 0;
        var runner = new OtaMigrationRunner(
            commandExecutor: (_, _, _, _) =>
            {
                execCount++;
                return (0, "migrated", string.Empty, false);
            },
            isWindowsProvider: () => false,
            privilegedHelperAvailableProvider: () => true);

        var updater = new OtaUpdater(
            httpClientFactory: () => new HttpClient(stubHttp),
            freeBytesProvider: _ => 512L * 1024 * 1024,
            homeDirProvider: () => appDir,
            dataDirProvider: () => dataDir,
            migrationRunner: runner);

        var creds = new DeviceCredentials { DeviceId = "d1", DeviceToken = "t1", ServerUrl = "https://cloud.test" };

        var res1 = updater.ApplyUpdate(creds, "https://cloud.test", "ota-1", "3.9.0", sha1);
        Assert.NotNull(res1.Migrations);
        Assert.Equal(1, res1.Migrations!.AppliedCount);
        Assert.Equal(1, execCount);
        Assert.True(File.Exists(Path.Combine(appDir, "scripts", "ota-migrations", "001_setup_something.sh")));
        Assert.True(File.Exists(Path.Combine(appDir, OtaMigrationRunner.AppliedMigrationsFilename)));

        // Second OTA update with the same migration script preserves .applied_ota_migrations.json and skips re-execution
        currentBundle = bundle2;
        var res2 = updater.ApplyUpdate(creds, "https://cloud.test", "ota-2", "3.9.1", sha2);
        Assert.NotNull(res2.Migrations);
        Assert.Equal(0, res2.Migrations!.AppliedCount);
        Assert.Equal(1, res2.Migrations!.SkippedCount);
        Assert.Equal("skipped_already_applied", res2.Migrations.Results[0].Status);
        Assert.Equal(1, execCount);
        Assert.Equal("3.9.1", File.ReadAllText(Path.Combine(appDir, "version.txt")).Trim());
    }

    [Fact]
    public void RunPendingMigrations_DeferredExitCode_DoesNotMarkApplied_AndRetriesLater()
    {
        var appDir = Path.Combine(_tempRoot, "app_defer");
        var dataDir = Path.Combine(_tempRoot, "data_defer");
        var migrationsDir = Path.Combine(appDir, "scripts", "ota-migrations");
        Directory.CreateDirectory(migrationsDir);
        Directory.CreateDirectory(dataDir);

        File.WriteAllText(Path.Combine(migrationsDir, "001_ensure_spotify_if_enabled.sh"), "#!/usr/bin/env bash\nexit 75\n");

        var nextExitCode = OtaMigrationRunner.DeferredExitCode;
        var runner = new OtaMigrationRunner(
            commandExecutor: (_, _, _, _) => (nextExitCode, "deferred", string.Empty, false),
            isWindowsProvider: () => false,
            privilegedHelperAvailableProvider: () => true);

        var run1 = runner.RunPendingMigrations(appDir, dataDir, "3.9.0");
        Assert.Equal(0, run1.AppliedCount);
        Assert.Equal(0, run1.FailedCount);
        Assert.Equal(1, run1.DeferredCount);
        Assert.Equal("deferred", run1.Results[0].Status);
        Assert.False(File.Exists(Path.Combine(appDir, OtaMigrationRunner.AppliedMigrationsFilename)));

        // Once precondition is met, a subsequent run applies the script cleanly
        nextExitCode = 0;
        var run2 = runner.RunPendingMigrations(appDir, dataDir, "3.9.0");
        Assert.Equal(1, run2.AppliedCount);
        Assert.Equal(0, run2.DeferredCount);
        Assert.True(File.Exists(Path.Combine(appDir, OtaMigrationRunner.AppliedMigrationsFilename)));

        // Already-applied script is skipped unless force: true
        var skipped = runner.RunSingleMigration(appDir, dataDir, "001_ensure_spotify_if_enabled.sh", "3.9.0", force: false);
        Assert.Equal("skipped_already_applied", skipped.Status);

        var forced = runner.RunSingleMigration(appDir, dataDir, "001_ensure_spotify_if_enabled.sh", "3.9.0", force: true);
        Assert.Equal("applied", forced.Status);

        var missing = runner.RunSingleMigration(appDir, dataDir, "099_missing.sh", "3.9.0", force: true);
        Assert.Equal("skipped_missing", missing.Status);
    }

    [Fact]
    public void CommandHandler_ApplyConfig_TriggersOnDemandMigrationsForSpotifyAndPiper()
    {
        var appDir = Path.Combine(_tempRoot, "app_ondemand");
        var dataDir = Path.Combine(_tempRoot, "data_ondemand");
        var musicDir = Path.Combine(dataDir, "music");
        Directory.CreateDirectory(appDir);
        Directory.CreateDirectory(musicDir);

        var cfgMgr = new ConfigManager(Path.Combine(appDir, "config.json"));
        var lib = new LibraryScanner(musicDir);
        lib.Scan();
        var fsm = new StateMachine(
            cfgMgr,
            lib,
            new NoopPlaybackBackend(),
            alarmManager: new AlarmManager(Path.Combine(appDir, "alarms.json"), Path.Combine(dataDir, "alarms")),
            announcementManager: new AnnouncementManager(Path.Combine(_tempRoot, "ann"), Path.Combine(appDir, "assets", "piper")));

        var runner = new RecordingMigrationRunner();
        var installedPaths = new HashSet<string>(StringComparer.Ordinal);
        var handler = new CommandHandler(
            cfgMgr,
            lib,
            fsm,
            fsm.AlarmManager,
            fsm.AnnouncementManager,
            migrationRunner: runner,
            appDirProvider: () => appDir,
            dataDirProvider: () => dataDir,
            fileExistsProvider: path => installedPaths.Contains(path),
            runOnDemandSynchronously: true);

        // 1) Default chime_only + spotify disabled -> triggers nothing
        handler.ApplyConfigPayload(JsonSerializer.SerializeToElement(new
        {
            config = new
            {
                spotify = new { enabled = false },
                announcement = new { enabled = true, tts_engine = "chime_only" }
            }
        }));
        Assert.Empty(runner.TriggeredScripts);

        // 2) Enabling spotify without go-librespot triggers 001_ensure_spotify_if_enabled.sh
        handler.ApplyConfigPayload(JsonSerializer.SerializeToElement(new
        {
            config = new
            {
                spotify = new { enabled = true }
            }
        }));
        Assert.Equal(["001_ensure_spotify_if_enabled.sh"], runner.TriggeredScripts);

        // 3) Switching tts_engine to piper without /opt/piper/piper triggers 002_ensure_piper_if_enabled.sh
        installedPaths.Add("/usr/local/bin/go-librespot");
        runner.TriggeredScripts.Clear();
        handler.ApplyConfigPayload(JsonSerializer.SerializeToElement(new
        {
            config = new
            {
                announcement = new { enabled = true, tts_engine = "piper", piper_model = "/opt/jukepi/assets/piper/de_DE-thorsten-medium.onnx" }
            }
        }));
        Assert.Equal(["002_ensure_piper_if_enabled.sh"], runner.TriggeredScripts);

        // 4) Once binary + model exist, nothing extra is triggered
        installedPaths.Add("/opt/piper/piper");
        installedPaths.Add("/opt/jukepi/assets/piper/de_DE-thorsten-medium.onnx");
        runner.TriggeredScripts.Clear();
        handler.ApplyConfigPayload(JsonSerializer.SerializeToElement(new
        {
            config = new
            {
                spotify = new { enabled = true },
                announcement = new { enabled = true, tts_engine = "piper" }
            }
        }));
        Assert.Empty(runner.TriggeredScripts);
    }

    private sealed class RecordingMigrationRunner : IOtaMigrationRunner
    {
        public List<string> TriggeredScripts { get; } = [];

        public OtaMigrationRunSummary RunPendingMigrations(
            string appDir,
            string dataDir,
            string targetVersion,
            Action<string, string, int, int>? onProgress = null)
            => new([]);

        public OtaMigrationScriptResult RunSingleMigration(
            string appDir,
            string dataDir,
            string scriptName,
            string targetVersion,
            bool force = false)
        {
            TriggeredScripts.Add(scriptName);
            return new OtaMigrationScriptResult(scriptName, "applied", 0, true);
        }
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

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
            => _handler(request);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_handler(request));
    }
}
