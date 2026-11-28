using System.Runtime.InteropServices;

namespace JoniBox.Importer.Core.Services;

public sealed record BinaryAvailability(
    string? FfmpegPath,
    string? FfprobePath,
    string? YtdlpPath,
    string? DenoPath)
{
    public bool HasFfmpeg => !string.IsNullOrWhiteSpace(FfmpegPath);
    public bool HasYtdlp => !string.IsNullOrWhiteSpace(YtdlpPath);
}

public static class BinaryLocator
{
    private static readonly bool IsWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

    public static BinaryAvailability ProbeAll() =>
        new(FindFfmpeg(), FindFfprobe(), FindYtdlp(), FindDeno());

    public static string? FindFfmpeg() => FindBinary("ffmpeg");

    public static string? FindFfprobe()
    {
        var ffmpeg = FindFfmpeg();
        if (!string.IsNullOrWhiteSpace(ffmpeg))
        {
            var sibling = Path.Combine(
                Path.GetDirectoryName(ffmpeg)!,
                IsWindows ? "ffprobe.exe" : "ffprobe");
            if (File.Exists(sibling))
            {
                return sibling;
            }
        }
        return FindBinary("ffprobe");
    }

    public static string? FindYtdlp() => FindBinary("yt-dlp");

    public static string? FindDeno() => FindBinary("deno");

    public static string? FindBinary(string baseName)
    {
        var exeName = IsWindows ? $"{baseName}.exe" : baseName;

        foreach (var dir in GetSearchDirectories())
        {
            var candidate = Path.Combine(dir, exeName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        if (IsWindows && (baseName == "ffmpeg" || baseName == "ffprobe"))
        {
            var wingetHit = FindInWingetFfmpeg(exeName);
            if (wingetHit is not null)
            {
                return wingetHit;
            }
        }

        return FindInSystemPath(exeName);
    }

    private static IEnumerable<string> GetSearchDirectories()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "resources", "bin"),
            Path.Combine(AppContext.BaseDirectory, "bin"),
            Path.Combine(Environment.CurrentDirectory, "resources", "bin"),
            Path.Combine(Environment.CurrentDirectory, "desktop-v2", "resources", "bin"),
            Path.Combine(Environment.CurrentDirectory, "desktop", "resources", "bin")
        };

        // Walk upwards from AppContext.BaseDirectory to find repo-level resources/bin during dev runs
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; depth < 7 && dir is not null; depth++)
        {
            candidates.Add(Path.Combine(dir.FullName, "resources", "bin"));
            candidates.Add(Path.Combine(dir.FullName, "desktop-v2", "resources", "bin"));
            candidates.Add(Path.Combine(dir.FullName, "desktop", "resources", "bin"));
            dir = dir.Parent;
        }

        foreach (var c in candidates)
        {
            var full = Path.GetFullPath(c);
            if (seen.Add(full) && Directory.Exists(full))
            {
                yield return full;
            }
        }
    }

    private static string? FindInWingetFfmpeg(string exeName)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            return null;
        }

        var packagesDir = Path.Combine(localAppData, "Microsoft", "WinGet", "Packages");
        if (!Directory.Exists(packagesDir))
        {
            return null;
        }

        try
        {
            foreach (var pkgDir in Directory.EnumerateDirectories(packagesDir, "Gyan.FFmpeg*"))
            {
                var direct = Path.Combine(pkgDir, "bin", exeName);
                if (File.Exists(direct))
                {
                    return direct;
                }

                foreach (var subDir in Directory.EnumerateDirectories(pkgDir))
                {
                    var nested = Path.Combine(subDir, "bin", exeName);
                    if (File.Exists(nested))
                    {
                        return nested;
                    }
                }
            }
        }
        catch
        {
            // Ignore filesystem permissions errors
        }

        return null;
    }

    private static string? FindInSystemPath(string exeName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return null;
        }

        foreach (var segment in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var candidate = Path.Combine(segment.Trim('"'), exeName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
                // Skip invalid PATH entries
            }
        }

        return null;
    }
}
