using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace JukePI.Pi.Core;

public static class PiVersion
{
    public static string Current { get; } = ReadVersion();

    private static string ReadVersion()
    {
        var assembly = typeof(PiVersion).Assembly;
        var info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var clean = info.Split('+', 2)[0].Trim();
            if (!string.IsNullOrEmpty(clean))
                return clean;
        }

        var v = assembly.GetName().Version;
        if (v is not null)
            return $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";

        return "0.0.0";
    }
}

public static class PiPaths
{
    public static readonly string[] ValidTtsEngines = ["auto", "piper", "pico2wave", "espeak-ng", "chime_only"];
    public const string DefaultPiperModelPath = "assets/piper/de_DE-thorsten-medium.onnx";

    public static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && dir is not null; i++)
        {
            if (File.Exists(Path.Combine(dir.FullName, "JukePI.slnx")) ||
                File.Exists(Path.Combine(dir.FullName, "JukePI.sln")) ||
                Directory.Exists(Path.Combine(dir.FullName, "jukepi")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }

        var cwd = new DirectoryInfo(Environment.CurrentDirectory);
        for (var i = 0; i < 5 && cwd is not null; i++)
        {
            if (File.Exists(Path.Combine(cwd.FullName, "JukePI.slnx")) ||
                File.Exists(Path.Combine(cwd.FullName, "JukePI.sln")) ||
                Directory.Exists(Path.Combine(cwd.FullName, "jukepi")))
            {
                return cwd.FullName;
            }
            cwd = cwd.Parent;
        }

        return null;
    }

    public static string ResolveAppDir()
    {
        var envApp = (Environment.GetEnvironmentVariable("JUKEPI_APP_DIR") ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(envApp))
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(envApp));

        const string piOptApp = "/opt/jukepi";
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) &&
            FindRepoRoot() is null &&
            Directory.Exists(piOptApp))
        {
            return piOptApp;
        }

        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
    }

    public static string ResolveDataDir()
    {
        var envData = (Environment.GetEnvironmentVariable("JUKEPI_DATA_DIR") ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(envData))
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(envData));

        const string piVarData = "/var/lib/jukepi";
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) &&
            (Directory.Exists(piVarData) || FindRepoRoot() is null))
        {
            return piVarData;
        }

        return ResolveJukePiHome();
    }

    public static string ResolveAssetsDir()
    {
        var envAssets = (Environment.GetEnvironmentVariable("JUKEPI_ASSETS_DIR") ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(envAssets))
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(envAssets));

        return Path.Combine(ResolveAppDir(), "assets");
    }

    public static string ResolveJukePiHome()
    {
        var envHome = (Environment.GetEnvironmentVariable("JUKEPI_HOME") ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(envHome))
            return envHome;

        var repoRoot = FindRepoRoot();
        if (!string.IsNullOrEmpty(repoRoot))
        {
            if (Directory.Exists(Path.Combine(repoRoot, "music")) ||
                Directory.Exists(Path.Combine(repoRoot, "alarms")))
            {
                return repoRoot;
            }
        }

        const string piVarData = "/var/lib/jukepi";
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && Directory.Exists(piVarData))
            return piVarData;

        return repoRoot ?? ResolveAppDir();
    }

    public static string ResolveConfigPath()
    {
        var env = Environment.GetEnvironmentVariable("JUKEPI_CONFIG_PATH");
        return !string.IsNullOrWhiteSpace(env) ? env.Trim() : Path.Combine(ResolveAppDir(), "config.json");
    }

    public static string ResolveMusicDir()
    {
        var env = Environment.GetEnvironmentVariable("JUKEPI_MUSIC_DIR");
        if (!string.IsNullOrWhiteSpace(env))
            return env.Trim();

        return Path.Combine(ResolveDataDir(), "music");
    }

    public static string ResolveMpvSocket()
    {
        var env = Environment.GetEnvironmentVariable("JUKEPI_MPV_SOCKET");
        if (!string.IsNullOrWhiteSpace(env))
            return env.Trim();

        return RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? Path.Combine(Path.GetTempPath(), $"jukepi-mpvsocket-{Environment.ProcessId}")
            : "/tmp/mpvsocket";
    }

    public static string ResolveAlarmsDir()
    {
        var env = Environment.GetEnvironmentVariable("JUKEPI_ALARMS_DIR");
        return !string.IsNullOrWhiteSpace(env) ? env.Trim() : Path.Combine(ResolveDataDir(), "alarms");
    }

    public static string ResolveAlarmsFile()
    {
        var env = Environment.GetEnvironmentVariable("JUKEPI_ALARMS_FILE");
        return !string.IsNullOrWhiteSpace(env) ? env.Trim() : Path.Combine(ResolveAppDir(), "alarms.json");
    }

    public static string ResolveCredentialsPath()
    {
        var env = Environment.GetEnvironmentVariable("JUKEPI_CREDENTIALS_PATH");
        return !string.IsNullOrWhiteSpace(env) ? env.Trim() : Path.Combine(ResolveAppDir(), "device_credentials.json");
    }

    public static string ResolvePiperDir()
    {
        var env = Environment.GetEnvironmentVariable("JUKEPI_PIPER_DIR");
        return !string.IsNullOrWhiteSpace(env) ? env.Trim() : Path.Combine(ResolveAssetsDir(), "piper");
    }

    public static string ResolveSpotifyDir()
    {
        var env = Environment.GetEnvironmentVariable("JUKEPI_SPOTIFY_DIR");
        return !string.IsNullOrWhiteSpace(env) ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(env.Trim())) : Path.Combine(ResolveAppDir(), "spotify");
    }

    public static string? ResolveSpotifyBinaryPath(string? configuredPath = null)
    {
        var binName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "go-librespot.exe" : "go-librespot";
        var candidates = new List<string?>
        {
            Environment.GetEnvironmentVariable("JUKEPI_SPOTIFY_BIN"),
            configuredPath,
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? null : "/usr/local/bin/go-librespot",
            Path.Combine(ResolveSpotifyDir(), binName),
            Path.Combine(ResolveAppDir(), binName)
        };

        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate))
                continue;

            var trimmed = candidate.Trim();
            if (File.Exists(trimmed))
                return Path.GetFullPath(trimmed);
        }

        return null;
    }

    public static IReadOnlyList<string> ResolveDayMascotPaths() => ResolveAssetPaths("idle-screen-day.jpg");

    public static IReadOnlyList<string> ResolveEveningMascotPaths() => ResolveAssetPaths("idle-screen-evening.jpg");

    public static IReadOnlyList<string> ResolveBedtimeMascotPaths() => ResolveAssetPaths("locked-screen.jpg");

    public static string? ResolveSplashPath()
    {
        var assetsDir = ResolveAssetsDir();
        var repo = FindRepoRoot();
        var candidates = new List<string>
        {
            Path.Combine(assetsDir, "splash-screen.jpg")
        };
        if (!string.IsNullOrEmpty(repo))
        {
            candidates.Add(Path.Combine(repo, "assets", "splash-screen.jpg"));
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    private static IReadOnlyList<string> ResolveAssetPaths(string filename)
    {
        var assetsDir = ResolveAssetsDir();
        var repo = FindRepoRoot();
        var list = new List<string>
        {
            Path.Combine(assetsDir, filename)
        };
        if (!string.IsNullOrEmpty(repo))
        {
            list.Add(Path.Combine(repo, "assets", filename));
        }

        return list.Distinct(StringComparer.Ordinal).ToList();
    }

    public static bool WriteTextAtomic(string targetPath, string content, UnixFileMode? posixMode = null)
    {
        var fullPath = Path.GetFullPath(targetPath);
        var dir = Path.GetDirectoryName(fullPath) ?? ".";
        Directory.CreateDirectory(dir);
        var tmpPath = Path.Combine(dir, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                if (posixMode.HasValue && !RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    File.SetUnixFileMode(tmpPath, posixMode.Value);
                }
                var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content);
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tmpPath, fullPath, overwrite: true);
            if (posixMode.HasValue && !RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                File.SetUnixFileMode(fullPath, posixMode.Value);
            }
            return true;
        }
        catch
        {
            try
            {
                if (File.Exists(tmpPath)) File.Delete(tmpPath);
            }
            catch
            {
                // Ignore cleanup error
            }
            return false;
        }
    }

    public static void CopyFileAtomic(string sourcePath, string targetPath)
    {
        var fullTarget = Path.GetFullPath(targetPath);
        var dir = Path.GetDirectoryName(fullTarget) ?? ".";
        Directory.CreateDirectory(dir);
        var tmpPath = Path.Combine(dir, $".{Path.GetFileName(fullTarget)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.Copy(sourcePath, tmpPath, overwrite: true);
            File.Move(tmpPath, fullTarget, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tmpPath)) File.Delete(tmpPath);
            }
            catch
            {
                // Ignore cleanup error
            }
        }
    }
}
