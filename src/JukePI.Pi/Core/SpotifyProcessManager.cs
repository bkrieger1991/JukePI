using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using JukePI.Shared.Dtos;

namespace JukePI.Pi.Core;

public interface ISpotifyProcessManager : IDisposable
{
    string SpotifyDir { get; }
    bool IsRunning { get; }
    bool IsLinkingModeActive { get; }

    bool IsBinaryInstalled(string? configuredBinaryPath = null);
    bool HasStoredCredentials();
    string? ReadStoredAccountDisplayName();
    bool StartDaemon(SpotifyConfigDto config, string deviceName, bool linkingMode);
    void StopDaemon();
    void DeleteStoredCredentials();
}

/// <summary>
/// Manages go-librespot config generation, POSIX permissions (0700/0600), and process lifecycle.
/// </summary>
public sealed class SpotifyProcessManager : ISpotifyProcessManager
{
    private readonly object _lock = new();
    private Process? _process;
    private bool _isLinkingModeActive;

    public string SpotifyDir { get; }

    public SpotifyProcessManager(string? spotifyDir = null)
    {
        SpotifyDir = string.IsNullOrWhiteSpace(spotifyDir)
            ? PiPaths.ResolveSpotifyDir()
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(spotifyDir));
    }

    public bool IsRunning
    {
        get
        {
            lock (_lock)
            {
                return _process is { HasExited: false };
            }
        }
    }

    public bool IsLinkingModeActive
    {
        get
        {
            lock (_lock)
            {
                return _process is { HasExited: false } && _isLinkingModeActive;
            }
        }
    }

    public bool IsBinaryInstalled(string? configuredBinaryPath = null)
        => !string.IsNullOrWhiteSpace(PiPaths.ResolveSpotifyBinaryPath(configuredBinaryPath));

    public bool HasStoredCredentials()
    {
        foreach (var path in GetCredentialFileCandidates())
        {
            try
            {
                if (File.Exists(path) && new FileInfo(path).Length > 2)
                    return true;
            }
            catch
            {
                // Ignore unreadable files
            }
        }
        return false;
    }

    public string? ReadStoredAccountDisplayName()
    {
        foreach (var path in GetCredentialFileCandidates())
        {
            try
            {
                if (!File.Exists(path))
                    continue;

                var raw = File.ReadAllText(path);
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    continue;

                if (doc.RootElement.TryGetProperty("username", out var userEl) && userEl.ValueKind == JsonValueKind.String)
                {
                    var val = userEl.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(val))
                        return val;
                }
            }
            catch
            {
                // Never log raw credential contents
            }
        }

        return null;
    }

    public bool StartDaemon(SpotifyConfigDto config, string deviceName, bool linkingMode)
    {
        lock (_lock)
        {
            StopDaemonLocked();

            var binaryPath = PiPaths.ResolveSpotifyBinaryPath(config.BinaryPath);
            if (string.IsNullOrWhiteSpace(binaryPath) || !File.Exists(binaryPath))
                return false;

            EnsureSecureSpotifyDirectory();
            var yaml = BuildConfigYaml(config, deviceName, linkingMode);
            var configFilePath = Path.Combine(SpotifyDir, "config.yml");
            var mode = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? (UnixFileMode?)null
                : UnixFileMode.UserRead | UnixFileMode.UserWrite;

            if (!PiPaths.WriteTextAtomic(configFilePath, yaml, mode))
                return false;

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = binaryPath,
                    WorkingDirectory = SpotifyDir,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("-config_dir");
                psi.ArgumentList.Add(SpotifyDir);

                var proc = Process.Start(psi);
                if (proc is null)
                    return false;

                DrainStreamAsync(proc.StandardOutput);
                DrainStreamAsync(proc.StandardError);
                _process = proc;
                _isLinkingModeActive = linkingMode;
                return true;
            }
            catch
            {
                _process = null;
                _isLinkingModeActive = false;
                return false;
            }
        }
    }

    public void StopDaemon()
    {
        lock (_lock)
        {
            StopDaemonLocked();
        }
    }

    public void DeleteStoredCredentials()
    {
        lock (_lock)
        {
            StopDaemonLocked();

            foreach (var file in GetCredentialFileCandidates().Concat([Path.Combine(SpotifyDir, "config.yml")]))
            {
                try
                {
                    if (File.Exists(file))
                        File.Delete(file);
                }
                catch
                {
                    // Ignore cleanup failures
                }
            }
        }
    }

    public static string BuildConfigYaml(SpotifyConfigDto config, string deviceName, bool linkingMode)
    {
        var effectiveName = !string.IsNullOrWhiteSpace(config.DeviceName)
            ? config.DeviceName.Trim()
            : (!string.IsNullOrWhiteSpace(deviceName) ? deviceName.Trim() : "JukePI");
        var escapedName = effectiveName.Replace("\\", "\\\\").Replace("\"", "\\\"");

        var sb = new StringBuilder();
        sb.AppendLine($"device_name: \"{escapedName}\"");
        sb.AppendLine("device_type: speaker");
        sb.AppendLine($"bitrate: {config.Bitrate}");
        sb.AppendLine("volume_steps: 100");
        sb.AppendLine("external_volume: false");
        sb.AppendLine($"normalisation_enabled: {(config.NormalisationEnabled ? "true" : "false")}");
        sb.AppendLine("server:");
        sb.AppendLine("  enabled: true");
        sb.AppendLine("  address: \"127.0.0.1\"");
        sb.AppendLine($"  port: {config.ApiPort}");
        sb.AppendLine($"zeroconf_enabled: {(linkingMode ? "true" : "false")}");
        sb.AppendLine($"zeroconf_port: {config.ZeroconfPort}");
        sb.AppendLine("credentials:");
        sb.AppendLine($"  type: {(linkingMode ? "zeroconf" : "stored")}");
        return sb.ToString();
    }

    private IEnumerable<string> GetCredentialFileCandidates()
    {
        yield return Path.Combine(SpotifyDir, "state.json");
        yield return Path.Combine(SpotifyDir, "credentials.json");
    }

    private void EnsureSecureSpotifyDirectory()
    {
        Directory.CreateDirectory(SpotifyDir);
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            try
            {
                File.SetUnixFileMode(
                    SpotifyDir,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch
            {
                // Ignore if filesystem does not support POSIX permissions
            }
        }
    }

    private void StopDaemonLocked()
    {
        _isLinkingModeActive = false;
        if (_process is null)
            return;

        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(1500);
            }
        }
        catch
        {
            // Ignore shutdown races
        }
        finally
        {
            try { _process.Dispose(); } catch { }
            _process = null;
        }
    }

    private static void DrainStreamAsync(StreamReader reader)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                while (await reader.ReadLineAsync() is not null)
                {
                }
            }
            catch
            {
                // Ignore stream close
            }
        });
    }

    public void Dispose() => StopDaemon();
}
