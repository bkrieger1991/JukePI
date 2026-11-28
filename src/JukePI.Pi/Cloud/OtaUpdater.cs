using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using JukePI.Pi.Core;

namespace JukePI.Pi.Cloud;

public sealed class OtaUpdateException : Exception
{
    public string ErrorCode { get; }
    public OtaUpdateException(string errorCode, string message, Exception? inner = null)
        : base(message, inner)
    {
        ErrorCode = errorCode;
    }
}

public sealed record OtaUpdateResult(string TargetVersion, string Sha256, string? BackupDir);

/// <summary>
/// Atomic, SHA-256-verified, rollback-safe OTA updater for Raspberry Pi bundles.
/// </summary>
public sealed partial class OtaUpdater
{
    public const string InstalledBundleSha256Filename = ".installed_bundle_sha256";
    private const long MinOtaFreeBytes = 50L * 1024 * 1024;
    private const int MaxDownloadAttempts = 3;

    private static readonly string[] HomeAddOnlyDirs = ["Alarms"];

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex Sha256HexRegex();

    private readonly Func<HttpClient> _httpClientFactory;
    private readonly Func<string, long> _freeBytesProvider;
    private readonly Func<string> _homeDirProvider;

    public OtaUpdater(
        Func<HttpClient>? httpClientFactory = null,
        Func<string, long>? freeBytesProvider = null,
        Func<string>? homeDirProvider = null)
    {
        _httpClientFactory = httpClientFactory ?? (() => new HttpClient { Timeout = TimeSpan.FromSeconds(120) });
        _freeBytesProvider = freeBytesProvider ?? DefaultFreeBytes;
        _homeDirProvider = homeDirProvider ?? PiPaths.ResolveJukePiHome;
    }

    public static bool IsValidSha256Hex(string? value)
        => !string.IsNullOrWhiteSpace(value) && Sha256HexRegex().IsMatch(value.Trim().ToLowerInvariant());

    public static string ReadInstalledBundleSha256(string? homeDir = null)
    {
        var baseDir = string.IsNullOrWhiteSpace(homeDir) ? PiPaths.ResolveJukePiHome() : homeDir;
        var marker = Path.Combine(baseDir, InstalledBundleSha256Filename);
        if (!File.Exists(marker)) return string.Empty;
        try
        {
            var raw = File.ReadAllText(marker).Trim().ToLowerInvariant();
            return IsValidSha256Hex(raw) ? raw : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    public static void WriteInstalledBundleSha256(string homeDir, string sha256Hex)
    {
        var clean = sha256Hex.Trim().ToLowerInvariant();
        if (!IsValidSha256Hex(clean)) return;
        PiPaths.WriteTextAtomic(Path.Combine(homeDir, InstalledBundleSha256Filename), clean + "\n");
    }

    public OtaUpdateResult ApplyUpdate(
        DeviceCredentials credentials,
        string serverUrl,
        string jobId,
        string targetVersion,
        string expectedSha256,
        long expectedSizeBytes = 0,
        string downloadUrl = "/api/setup/bundle.tar.gz",
        Action<string, string, long, long, int, bool>? onProgress = null)
    {
        var cleanSha = (expectedSha256 ?? string.Empty).Trim().ToLowerInvariant();
        if (!IsValidSha256Hex(cleanSha))
            throw new OtaUpdateException("INVALID_PAYLOAD", "OTA-Auftrag enthält keine gültige SHA-256-Prüfsumme.");

        var cleanVersion = string.IsNullOrWhiteSpace(targetVersion) ? "unknown" : targetVersion.Trim();
        var resolvedUrl = ResolveOtaUrl(downloadUrl, serverUrl);
        var homeDir = Path.GetFullPath(_homeDirProvider());
        Directory.CreateDirectory(homeDir);

        var requiredFree = Math.Max(MinOtaFreeBytes, Math.Max(0, expectedSizeBytes) * 4);
        var freeBytes = _freeBytesProvider(homeDir);
        if (freeBytes < requiredFree)
            throw new OtaUpdateException("INSUFFICIENT_STORAGE",
                $"Nicht genügend SD-Speicher für das OTA-Update frei (benötigt: {requiredFree} B, frei: {freeBytes} B).");

        var safeJob = Regex.Replace(string.IsNullOrWhiteSpace(jobId) ? Guid.NewGuid().ToString("N") : jobId, @"[^A-Za-z0-9._-]+", "_");
        if (safeJob.Length > 64) safeJob = safeJob[..64];
        var workDir = Path.Combine(homeDir, ".ota_staging", safeJob);
        if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
        Directory.CreateDirectory(workDir);

        var archivePath = Path.Combine(workDir, "jukepi-pi-bundle.tar.gz");
        var extractedDir = Path.Combine(workDir, "extracted");
        Directory.CreateDirectory(extractedDir);

        try
        {
            onProgress?.Invoke("downloading", "jukepi-pi-bundle.tar.gz", 0, Math.Max(0, expectedSizeBytes), 0, true);
            var downloaded = DownloadBundle(credentials, resolvedUrl, archivePath, cleanSha, Math.Max(0, expectedSizeBytes), onProgress);

            onProgress?.Invoke("extracting", "jukepi-pi-bundle.tar.gz", downloaded, downloaded, 65, true);
            SafeExtractTarGz(archivePath, extractedDir);

            onProgress?.Invoke("verifying", "bundle", downloaded, downloaded, 75, true);
            if (!Directory.Exists(Path.Combine(extractedDir, "jukepi")) && !Directory.Exists(Path.Combine(extractedDir, "bin")))
                throw new OtaUpdateException("INVALID_BUNDLE", "Update-Paket ist unvollständig.");

            onProgress?.Invoke("installing", "bin/", downloaded, downloaded, 85, true);
            var backupDir = AtomicInstall(homeDir, extractedDir);

            WriteInstalledBundleSha256(homeDir, cleanSha);
            PruneOldBackups(Path.Combine(homeDir, ".ota_backup"), keep: 1);

            onProgress?.Invoke("restarting", $"v{cleanVersion}", downloaded, downloaded, 100, true);
            return new OtaUpdateResult(cleanVersion, cleanSha, backupDir);
        }
        finally
        {
            try { if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    public static void SafeExtractTarGz(string archivePath, string destDir)
    {
        var destFull = Path.GetFullPath(destDir);
        try
        {
            using var fs = File.OpenRead(archivePath);
            using var gz = new GZipStream(fs, CompressionMode.Decompress);
            using var reader = new TarReader(gz);
            TarEntry? entry;
            while ((entry = reader.GetNextEntry()) is not null)
            {
                var name = (entry.Name ?? string.Empty).Replace('\\', '/');
                if (string.IsNullOrEmpty(name) || name == ".") continue;

                if (entry.EntryType is TarEntryType.SymbolicLink or TarEntryType.HardLink or
                    TarEntryType.CharacterDevice or TarEntryType.BlockDevice or TarEntryType.Fifo)
                {
                    throw new OtaUpdateException("TAR_SECURITY_ERROR", $"Unsicherer Archiv-Eintrag abgelehnt: {name}");
                }

                if (name.StartsWith('/') || Path.IsPathRooted(name) || name.Split('/').Contains(".."))
                    throw new OtaUpdateException("TAR_SECURITY_ERROR", $"Unsicherer Archiv-Pfad (Path Traversal) abgelehnt: {name}");

                var targetPath = Path.GetFullPath(Path.Combine(destFull, name));
                if (!targetPath.Equals(destFull, StringComparison.OrdinalIgnoreCase) &&
                    !targetPath.StartsWith(destFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    throw new OtaUpdateException("TAR_SECURITY_ERROR", $"Archiv-Eintrag zeigt außerhalb des Zielverzeichnisses: {name}");
                }

                if (entry.EntryType == TarEntryType.Directory)
                {
                    Directory.CreateDirectory(targetPath);
                }
                else if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                    entry.ExtractToFile(targetPath, overwrite: true);
                }
            }
        }
        catch (OtaUpdateException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new OtaUpdateException("EXTRACT_ERROR", $"Update-Paket konnte nicht entpackt werden: {ex.Message}", ex);
        }
    }

    private long DownloadBundle(
        DeviceCredentials credentials,
        string url,
        string archivePath,
        string expectedSha256,
        long expectedSizeBytes,
        Action<string, string, long, long, int, bool>? onProgress)
    {
        OtaUpdateException? lastError = null;
        using var client = _httpClientFactory();

        for (var attempt = 1; attempt <= MaxDownloadAttempts; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credentials.DeviceToken);
                using var resp = client.Send(req, HttpCompletionOption.ResponseHeadersRead);
                resp.EnsureSuccessStatusCode();

                var total = Math.Max(expectedSizeBytes, resp.Content.Headers.ContentLength ?? 0);
                long downloaded = 0;
                using (var input = resp.Content.ReadAsStream())
                using (var output = new FileStream(archivePath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[64 * 1024];
                    int read;
                    while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        output.Write(buffer, 0, read);
                        downloaded += read;
                        var pct = total <= 0 ? 60 : Math.Min(60, (int)((downloaded * 60) / Math.Max(1, total)));
                        onProgress?.Invoke("downloading", "jukepi-pi-bundle.tar.gz", downloaded, total, pct, false);
                    }
                    output.Flush(flushToDisk: true);
                }
            }
            catch (Exception ex)
            {
                lastError = new OtaUpdateException("DOWNLOAD_ERROR", $"Update-Download fehlgeschlagen: {ex.Message}", ex);
                continue;
            }

            var actualSha = ComputeFileSha256(archivePath);
            if (!string.Equals(actualSha, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                try { if (File.Exists(archivePath)) File.Delete(archivePath); } catch { }
                lastError = new OtaUpdateException("CHECKSUM_MISMATCH", "Prüfsummenfehler (SHA-256) beim Herunterladen des Update-Pakets.");
                continue;
            }

            return new FileInfo(archivePath).Length;
        }

        throw lastError ?? new OtaUpdateException("DOWNLOAD_ERROR", "Update-Paket konnte nicht heruntergeladen werden.");
    }

    private static string? AtomicInstall(string homeDir, string extractedDir)
    {
        var swapTargetName = Directory.Exists(Path.Combine(extractedDir, "bin")) ? "bin" : "jukepi";
        var newDir = Path.Combine(extractedDir, swapTargetName);
        if (!Directory.Exists(newDir)) return null;

        var liveDir = Path.Combine(homeDir, swapTargetName);
        var backupRoot = Path.Combine(homeDir, ".ota_backup");
        Directory.CreateDirectory(backupRoot);
        var backupDir = Path.Combine(backupRoot, $"backup_{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}_{Guid.NewGuid().ToString("N")[..6]}");
        Directory.CreateDirectory(backupDir);
        var backupTarget = Path.Combine(backupDir, swapTargetName);
        var movedOld = false;

        try
        {
            if (Directory.Exists(liveDir))
            {
                Directory.Move(liveDir, backupTarget);
                movedOld = true;
            }
            Directory.Move(newDir, liveDir);
        }
        catch (Exception ex)
        {
            if (movedOld && Directory.Exists(backupTarget) && !Directory.Exists(liveDir))
            {
                try { Directory.Move(backupTarget, liveDir); } catch { }
            }
            throw new OtaUpdateException("INSTALL_ERROR", $"Update konnte nicht atomar installiert werden: {ex.Message}", ex);
        }

        // Preserve runtime config.json and custom synced assets/ (mascots, splash, Piper models) inside the app dir
        if (movedOld)
        {
            var prevConfig = Path.Combine(backupTarget, "config.json");
            var liveConfig = Path.Combine(liveDir, "config.json");
            if (File.Exists(prevConfig))
                PiPaths.CopyFileAtomic(prevConfig, liveConfig);

            var prevAssets = Path.Combine(backupTarget, "assets");
            if (Directory.Exists(prevAssets))
            {
                var liveAssets = Path.Combine(liveDir, "assets");
                foreach (var prevFile in Directory.EnumerateFiles(prevAssets, "*", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(prevAssets, prevFile);
                    var dstFile = Path.Combine(liveAssets, rel);
                    PiPaths.CopyFileAtomic(prevFile, dstFile);
                }
            }
        }

        // Add-only merge for bundle assets/ into live app assets/ (never into homeDir/assets/)
        var extractedAssets = Path.Combine(extractedDir, "assets");
        if (Directory.Exists(extractedAssets))
        {
            var liveAssets = Path.Combine(liveDir, "assets");
            foreach (var srcFile in Directory.EnumerateFiles(extractedAssets, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(extractedAssets, srcFile);
                var dstFile = Path.Combine(liveAssets, rel);
                if (!File.Exists(dstFile))
                    PiPaths.CopyFileAtomic(srcFile, dstFile);
            }
        }

        // Add-only merge for Alarms/ in home directory
        foreach (var relDir in HomeAddOnlyDirs)
        {
            var srcRoot = Path.Combine(extractedDir, relDir);
            if (!Directory.Exists(srcRoot)) continue;
            var dstRoot = Path.Combine(homeDir, relDir);
            foreach (var srcFile in Directory.EnumerateFiles(srcRoot, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(srcRoot, srcFile);
                var dstFile = Path.Combine(dstRoot, rel);
                if (!File.Exists(dstFile))
                    PiPaths.CopyFileAtomic(srcFile, dstFile);
            }
        }

        return movedOld ? backupDir : null;
    }

    private static void PruneOldBackups(string backupRoot, int keep)
    {
        if (!Directory.Exists(backupRoot)) return;
        try
        {
            var dirs = Directory.EnumerateDirectories(backupRoot)
                .OrderByDescending(Directory.GetLastWriteTimeUtc)
                .Skip(Math.Max(0, keep));
            foreach (var stale in dirs)
            {
                try { Directory.Delete(stale, recursive: true); } catch { }
            }
        }
        catch { }
    }

    public static string ComputeFileSha256(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        return Convert.ToHexStringLower(SHA256.HashData(fs));
    }

    private static string ResolveOtaUrl(string downloadUrl, string serverUrl)
    {
        var raw = string.IsNullOrWhiteSpace(downloadUrl) ? "/api/setup/bundle.tar.gz" : downloadUrl.Trim();
        var baseUrl = (serverUrl ?? string.Empty).Trim().TrimEnd('/');
        if (raw.StartsWith('/'))
        {
            if (string.IsNullOrEmpty(baseUrl))
                throw new OtaUpdateException("CONFIG_ERROR", "Cloud server_url ist nicht konfiguriert.");
            return $"{baseUrl}{raw}";
        }
        return CommandHandler.ResolveSameOriginUrl(raw, baseUrl);
    }

    private static long DefaultFreeBytes(string path)
    {
        var target = Directory.Exists(path) ? path : (Path.GetDirectoryName(Path.GetFullPath(path)) ?? path);
        var root = Path.GetPathRoot(Path.GetFullPath(target)) ?? "/";
        return new DriveInfo(root).AvailableFreeSpace;
    }
}
