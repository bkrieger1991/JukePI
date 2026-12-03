using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using JukePI.Pi.Cloud;
using JukePI.Pi.Core;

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
