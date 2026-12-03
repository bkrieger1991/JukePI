using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using JukePI.Pi.Core;

namespace JukePI.Pi.Cloud;

public sealed record OtaMigrationScriptResult(
    string ScriptName,
    string Status,
    int ExitCode,
    bool Privileged,
    string? Message = null);

public sealed record OtaMigrationRunSummary(IReadOnlyList<OtaMigrationScriptResult> Results)
{
    public int AppliedCount => Results.Count(r => r.Status == "applied");
    public int FailedCount => Results.Count(r => r.Status is "failed" or "timeout");
    public int DeferredCount => Results.Count(r => r.Status == "deferred");
    public int SkippedCount => Results.Count(r => r.Status.StartsWith("skipped_", StringComparison.Ordinal));
}

public interface IOtaMigrationRunner
{
    OtaMigrationRunSummary RunPendingMigrations(
        string appDir,
        string dataDir,
        string targetVersion,
        Action<string, string, int, int>? onProgress = null);

    OtaMigrationScriptResult RunSingleMigration(
        string appDir,
        string dataDir,
        string scriptName,
        string targetVersion,
        bool force = false);
}

/// <summary>
/// Discovers, verifies, and idempotently executes versioned OTA post-update migration scripts.
/// </summary>
public sealed partial class OtaMigrationRunner : IOtaMigrationRunner
{
    public const string AppliedMigrationsFilename = ".applied_ota_migrations.json";
    public const string MigrationsRelativeDir = "scripts/ota-migrations";
    public const string PrivilegedHelperPath = "/usr/local/sbin/jukepi-run-ota-migration";
    public const int DeferredExitCode = 75;

    private const int DefaultTimeoutSeconds = 180;
    private const int MinTimeoutSeconds = 10;
    private const int MaxTimeoutSeconds = 600;
    private const int MaxDirectiveHeaderLines = 20;
    private const int MaxSnippetChars = 400;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    [GeneratedRegex(@"^[0-9]{3}_[A-Za-z0-9._-]+\.sh$")]
    private static partial Regex ValidScriptNameRegex();

    [GeneratedRegex(@"^\s*#\s*jukepi-migration:\s*(.+?)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex DirectiveLineRegex();

    private readonly Func<string, IReadOnlyList<string>, IReadOnlyDictionary<string, string>, int, (int ExitCode, string StdOut, string StdErr, bool TimedOut)> _commandExecutor;
    private readonly Func<bool> _isWindowsProvider;
    private readonly Func<bool> _privilegedHelperAvailableProvider;
    private readonly object _stateLock = new();

    public OtaMigrationRunner(
        Func<string, IReadOnlyList<string>, IReadOnlyDictionary<string, string>, int, (int ExitCode, string StdOut, string StdErr, bool TimedOut)>? commandExecutor = null,
        Func<bool>? isWindowsProvider = null,
        Func<bool>? privilegedHelperAvailableProvider = null)
    {
        _commandExecutor = commandExecutor ?? DefaultCommandExecutor;
        _isWindowsProvider = isWindowsProvider ?? (() => RuntimeInformation.IsOSPlatform(OSPlatform.Windows));
        _privilegedHelperAvailableProvider = privilegedHelperAvailableProvider ?? DefaultCheckPrivilegedHelperAvailable;
    }

    public OtaMigrationRunSummary RunPendingMigrations(
        string appDir,
        string dataDir,
        string targetVersion,
        Action<string, string, int, int>? onProgress = null)
    {
        var fullAppDir = Path.GetFullPath(appDir);
        var fullDataDir = Path.GetFullPath(dataDir);
        var migrationsDir = Path.Combine(fullAppDir, "scripts", "ota-migrations");
        if (!Directory.Exists(migrationsDir))
            return new OtaMigrationRunSummary([]);

        List<string> scripts;
        try
        {
            scripts = Directory.EnumerateFiles(migrationsDir, "*.sh", SearchOption.TopDirectoryOnly)
                .Where(path => ValidScriptNameRegex().IsMatch(Path.GetFileName(path)))
                .OrderBy(path => Path.GetFileName(path), StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[OTA-Migrations] Failed to enumerate '{migrationsDir}': {ex.Message}");
            return new OtaMigrationRunSummary([]);
        }

        if (scripts.Count == 0)
            return new OtaMigrationRunSummary([]);

        var statePath = Path.Combine(fullAppDir, AppliedMigrationsFilename);
        AppliedMigrationsState state;
        lock (_stateLock)
        {
            state = LoadState(statePath);
        }

        var results = new List<OtaMigrationScriptResult>(scripts.Count);
        bool? privilegedHelperAvailable = null;

        for (var i = 0; i < scripts.Count; i++)
        {
            var scriptPath = scripts[i];
            var scriptName = Path.GetFileName(scriptPath);
            var index = i + 1;
            var total = scripts.Count;

            var result = ExecuteMigrationScript(
                fullAppDir,
                fullDataDir,
                statePath,
                state,
                scriptPath,
                scriptName,
                targetVersion,
                force: false,
                ref privilegedHelperAvailable,
                status => onProgress?.Invoke(scriptName, status, index, total));
            results.Add(result);
        }

        return new OtaMigrationRunSummary(results);
    }

    public OtaMigrationScriptResult RunSingleMigration(
        string appDir,
        string dataDir,
        string scriptName,
        string targetVersion,
        bool force = false)
    {
        if (string.IsNullOrWhiteSpace(scriptName) || !ValidScriptNameRegex().IsMatch(scriptName.Trim()))
            return new OtaMigrationScriptResult(scriptName ?? string.Empty, "failed", -1, false, "Invalid migration script name.");

        var cleanName = scriptName.Trim();
        var fullAppDir = Path.GetFullPath(appDir);
        var fullDataDir = Path.GetFullPath(dataDir);
        var scriptPath = Path.Combine(fullAppDir, "scripts", "ota-migrations", cleanName);
        if (!File.Exists(scriptPath))
            return new OtaMigrationScriptResult(cleanName, "skipped_missing", 0, false, "Migration script not found.");

        var statePath = Path.Combine(fullAppDir, AppliedMigrationsFilename);
        AppliedMigrationsState state;
        lock (_stateLock)
        {
            state = LoadState(statePath);
        }

        bool? privilegedHelperAvailable = null;
        return ExecuteMigrationScript(
            fullAppDir,
            fullDataDir,
            statePath,
            state,
            scriptPath,
            cleanName,
            targetVersion,
            force,
            ref privilegedHelperAvailable,
            onStatus: null);
    }

    private OtaMigrationScriptResult ExecuteMigrationScript(
        string fullAppDir,
        string fullDataDir,
        string statePath,
        AppliedMigrationsState state,
        string scriptPath,
        string scriptName,
        string targetVersion,
        bool force,
        ref bool? privilegedHelperAvailable,
        Action<string>? onStatus)
    {
        string sha256;
        try
        {
            sha256 = OtaUpdater.ComputeFileSha256(scriptPath);
        }
        catch (Exception ex)
        {
            var msg = $"Failed to hash migration script: {ex.Message}";
            Console.Error.WriteLine($"[OTA-Migrations] {scriptName}: {msg}");
            onStatus?.Invoke("failed");
            return new OtaMigrationScriptResult(scriptName, "failed", -1, false, msg);
        }

        if (!force &&
            state.Migrations.TryGetValue(scriptName, out var existing) &&
            existing.ExitCode == 0 &&
            string.Equals(existing.Sha256, sha256, StringComparison.OrdinalIgnoreCase))
        {
            onStatus?.Invoke("skipped_already_applied");
            return new OtaMigrationScriptResult(scriptName, "skipped_already_applied", 0, existing.Privileged);
        }

        var (requiresRoot, timeoutSeconds) = ParseDirectives(scriptPath);

        if (_isWindowsProvider())
        {
            const string winMsg = "Shell migration scripts are not executed on Windows.";
            onStatus?.Invoke("skipped_unsupported_os");
            return new OtaMigrationScriptResult(scriptName, "skipped_unsupported_os", 0, requiresRoot, winMsg);
        }

        if (requiresRoot)
        {
            privilegedHelperAvailable ??= _privilegedHelperAvailableProvider();
            if (!privilegedHelperAvailable.Value)
            {
                var warnMsg =
                    $"Migration '{scriptName}' requires root; re-run jukepi-install.sh once to enable privileged OTA migrations.";
                Console.Error.WriteLine($"[OTA-Migrations] WARNING: {warnMsg}");
                onStatus?.Invoke("skipped_requires_root");
                return new OtaMigrationScriptResult(scriptName, "skipped_requires_root", 0, true, warnMsg);
            }
        }

        var cleanVersion = string.IsNullOrWhiteSpace(targetVersion) ? "unknown" : targetVersion.Trim();
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["JUKEPI_APP_DIR"] = fullAppDir,
            ["JUKEPI_DATA_DIR"] = fullDataDir,
            ["JUKEPI_CONFIG_PATH"] = Path.Combine(fullAppDir, "config.json"),
            ["JUKEPI_TARGET_VERSION"] = cleanVersion,
            ["JUKEPI_IS_PRIVILEGED"] = requiresRoot ? "1" : "0"
        };

        onStatus?.Invoke("running");

        var command = requiresRoot ? "sudo" : "/usr/bin/env";
        IReadOnlyList<string> args = requiresRoot
            ? ["-n", PrivilegedHelperPath, scriptName]
            : ["bash", scriptPath];

        (int ExitCode, string StdOut, string StdErr, bool TimedOut) execResult;
        try
        {
            execResult = _commandExecutor(command, args, env, timeoutSeconds);
        }
        catch (Exception ex)
        {
            var errMsg = $"Execution threw exception: {ex.Message}";
            Console.Error.WriteLine($"[OTA-Migrations] {scriptName} failed: {errMsg}");
            onStatus?.Invoke("failed");
            return new OtaMigrationScriptResult(scriptName, "failed", -1, requiresRoot, TruncateSnippet(errMsg));
        }

        if (execResult.TimedOut)
        {
            var timeoutMsg = $"Migration timed out after {timeoutSeconds}s.";
            Console.Error.WriteLine($"[OTA-Migrations] {scriptName}: {timeoutMsg}");
            onStatus?.Invoke("timeout");
            return new OtaMigrationScriptResult(scriptName, "timeout", execResult.ExitCode, requiresRoot, timeoutMsg);
        }

        if (execResult.ExitCode == 0)
        {
            Console.WriteLine($"[OTA-Migrations] Applied '{scriptName}' (privileged={requiresRoot}).");
            lock (_stateLock)
            {
                var latestState = LoadState(statePath);
                latestState.Migrations[scriptName] = new AppliedMigrationEntry
                {
                    Sha256 = sha256,
                    AppliedAtUtc = DateTimeOffset.UtcNow.ToString("O"),
                    TargetVersion = cleanVersion,
                    ExitCode = 0,
                    Privileged = requiresRoot
                };
                SaveState(statePath, latestState);
                state.Migrations[scriptName] = latestState.Migrations[scriptName];
            }
            onStatus?.Invoke("applied");
            return new OtaMigrationScriptResult(scriptName, "applied", 0, requiresRoot, TruncateSnippet(execResult.StdOut));
        }

        if (execResult.ExitCode == DeferredExitCode)
        {
            var info = TruncateSnippet(execResult.StdOut);
            Console.WriteLine($"[OTA-Migrations] Deferred '{scriptName}' (exit {DeferredExitCode}): {info}");
            onStatus?.Invoke("deferred");
            return new OtaMigrationScriptResult(scriptName, "deferred", DeferredExitCode, requiresRoot, info);
        }

        var snippet = TruncateSnippet(!string.IsNullOrWhiteSpace(execResult.StdErr) ? execResult.StdErr : execResult.StdOut);
        Console.Error.WriteLine($"[OTA-Migrations] {scriptName} failed with exit code {execResult.ExitCode}: {snippet}");
        onStatus?.Invoke("failed");
        return new OtaMigrationScriptResult(scriptName, "failed", execResult.ExitCode, requiresRoot, snippet);
    }

    internal static (bool RequiresRoot, int TimeoutSeconds) ParseDirectives(string scriptPath)
    {
        var requiresRoot = false;
        var timeoutSeconds = DefaultTimeoutSeconds;

        try
        {
            using var reader = new StreamReader(scriptPath, Encoding.UTF8);
            for (var lineNum = 0; lineNum < MaxDirectiveHeaderLines; lineNum++)
            {
                var line = reader.ReadLine();
                if (line is null) break;

                var match = DirectiveLineRegex().Match(line);
                if (!match.Success) continue;

                var directive = match.Groups[1].Value.Trim();
                if (string.Equals(directive, "requires-root", StringComparison.OrdinalIgnoreCase))
                {
                    requiresRoot = true;
                }
                else if (directive.StartsWith("timeout=", StringComparison.OrdinalIgnoreCase) &&
                         int.TryParse(directive["timeout=".Length..].Trim(), out var parsedTimeout))
                {
                    timeoutSeconds = Math.Clamp(parsedTimeout, MinTimeoutSeconds, MaxTimeoutSeconds);
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[OTA-Migrations] Could not read directives from '{scriptPath}': {ex.Message}");
        }

        return (requiresRoot, timeoutSeconds);
    }

    private bool DefaultCheckPrivilegedHelperAvailable()
    {
        if (_isWindowsProvider() || !File.Exists(PrivilegedHelperPath))
            return false;

        try
        {
            var res = _commandExecutor(
                "sudo",
                ["-n", PrivilegedHelperPath, "--check"],
                new Dictionary<string, string>(StringComparer.Ordinal),
                10);
            return !res.TimedOut && res.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static (int ExitCode, string StdOut, string StdErr, bool TimedOut) DefaultCommandExecutor(
        string command,
        IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string> env,
        int timeoutSeconds)
    {
        var psi = new ProcessStartInfo
        {
            FileName = command,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        foreach (var (key, value) in env)
            psi.Environment[key] = value;

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start process '{command}'.");

        var stdOutTask = proc.StandardOutput.ReadToEndAsync();
        var stdErrTask = proc.StandardError.ReadToEndAsync();

        var completed = proc.WaitForExit(Math.Max(1, timeoutSeconds) * 1000);
        if (!completed)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            try { proc.WaitForExit(2000); } catch { }
        }

        var stdOut = SafeAwaitOutput(stdOutTask);
        var stdErr = SafeAwaitOutput(stdErrTask);
        return (completed ? proc.ExitCode : -1, stdOut, stdErr, !completed);
    }

    private static string SafeAwaitOutput(Task<string> task)
    {
        try
        {
            return task.Wait(2000) ? task.Result : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static AppliedMigrationsState LoadState(string statePath)
    {
        if (!File.Exists(statePath))
            return new AppliedMigrationsState();

        try
        {
            var raw = File.ReadAllText(statePath, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<AppliedMigrationsState>(raw, JsonOptions);
            if (parsed is not null)
            {
                parsed.Migrations ??= new Dictionary<string, AppliedMigrationEntry>(StringComparer.Ordinal);
                return parsed;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[OTA-Migrations] Ignoring corrupt state file '{statePath}': {ex.Message}");
        }

        return new AppliedMigrationsState();
    }

    private static void SaveState(string statePath, AppliedMigrationsState state)
    {
        try
        {
            var json = JsonSerializer.Serialize(state, JsonOptions) + "\n";
            PiPaths.WriteTextAtomic(statePath, json);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[OTA-Migrations] Failed to persist state '{statePath}': {ex.Message}");
        }
    }

    private static string? TruncateSnippet(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var clean = raw.Trim();
        return clean.Length <= MaxSnippetChars ? clean : clean[..MaxSnippetChars] + "...";
    }

    private sealed class AppliedMigrationsState
    {
        [JsonPropertyName("migrations")]
        public Dictionary<string, AppliedMigrationEntry> Migrations { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed class AppliedMigrationEntry
    {
        [JsonPropertyName("sha256")]
        public string Sha256 { get; set; } = string.Empty;

        [JsonPropertyName("applied_at_utc")]
        public string AppliedAtUtc { get; set; } = string.Empty;

        [JsonPropertyName("target_version")]
        public string TargetVersion { get; set; } = string.Empty;

        [JsonPropertyName("exit_code")]
        public int ExitCode { get; set; }

        [JsonPropertyName("privileged")]
        public bool Privileged { get; set; }
    }
}
