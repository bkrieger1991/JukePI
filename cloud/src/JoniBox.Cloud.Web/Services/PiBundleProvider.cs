using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using JoniBox.Cloud.Web.Options;
using Microsoft.Extensions.Options;

namespace JoniBox.Cloud.Web.Services;

public sealed record PiBundleInfo(
    string BundlePath,
    string Sha256,
    string Version,
    long SizeBytes,
    DateTimeOffset BuiltAtUtc);

public interface IPiBundleProvider
{
    PiBundleInfo? GetBundleInfo();
    string? GetBootstrapScriptContent();
}

public sealed class PiBundleProvider : IPiBundleProvider
{
    public const string BundleFileName = "jonibox-pi-bundle.tar.gz";
    public const string Sha256FileName = "jonibox-pi-bundle.sha256";
    public const string ManifestFileName = "bundle-manifest.json";
    public const string BootstrapFileName = "bootstrap-pi.sh";

    private readonly SetupOptions _setupOptions;
    private readonly IHostEnvironment _environment;
    private readonly ILogger<PiBundleProvider> _logger;
    private readonly object _cacheLock = new();

    private CachedBundle? _cachedBundle;
    private CachedScript? _cachedScript;

    public PiBundleProvider(
        IOptions<SetupOptions> setupOptions,
        IHostEnvironment environment,
        ILogger<PiBundleProvider> logger)
    {
        _setupOptions = setupOptions.Value;
        _environment = environment;
        _logger = logger;
    }

    public PiBundleInfo? GetBundleInfo()
    {
        var bundleDir = ResolveBundleDirectory();
        var bundlePath = Path.Combine(bundleDir, BundleFileName);
        if (!File.Exists(bundlePath))
        {
            lock (_cacheLock)
            {
                _cachedBundle = null;
            }

            return null;
        }

        var manifestPath = Path.Combine(bundleDir, ManifestFileName);
        var sha256Path = Path.Combine(bundleDir, Sha256FileName);

        var bundleWriteUtc = File.GetLastWriteTimeUtc(bundlePath);
        var manifestWriteUtc = File.Exists(manifestPath) ? File.GetLastWriteTimeUtc(manifestPath) : DateTime.MinValue;
        var sha256WriteUtc = File.Exists(sha256Path) ? File.GetLastWriteTimeUtc(sha256Path) : DateTime.MinValue;

        lock (_cacheLock)
        {
            if (_cachedBundle is not null &&
                string.Equals(_cachedBundle.BundlePath, bundlePath, StringComparison.Ordinal) &&
                _cachedBundle.BundleWriteUtc == bundleWriteUtc &&
                _cachedBundle.ManifestWriteUtc == manifestWriteUtc &&
                _cachedBundle.Sha256WriteUtc == sha256WriteUtc)
            {
                return _cachedBundle.Info;
            }
        }

        try
        {
            var fileInfo = new FileInfo(bundlePath);
            var sizeBytes = fileInfo.Length;
            var version = "unknown";
            var sha256 = string.Empty;
            var builtAtUtc = new DateTimeOffset(bundleWriteUtc, TimeSpan.Zero);

            if (File.Exists(manifestPath))
            {
                var manifestJson = File.ReadAllText(manifestPath, Encoding.UTF8);
                var manifest = JsonSerializer.Deserialize<BundleManifestModel>(manifestJson);
                if (manifest is not null)
                {
                    if (!string.IsNullOrWhiteSpace(manifest.Version))
                    {
                        version = manifest.Version.Trim();
                    }

                    if (IsValidSha256Hex(manifest.Sha256))
                    {
                        sha256 = manifest.Sha256!.Trim().ToLowerInvariant();
                    }

                    if (manifest.BuiltAtUtc.HasValue)
                    {
                        builtAtUtc = manifest.BuiltAtUtc.Value.ToUniversalTime();
                    }
                }
            }

            if (string.IsNullOrEmpty(sha256) && File.Exists(sha256Path))
            {
                var rawSha = File.ReadAllText(sha256Path, Encoding.UTF8).Trim();
                var firstToken = rawSha.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (IsValidSha256Hex(firstToken))
                {
                    sha256 = firstToken!.ToLowerInvariant();
                }
            }

            if (string.IsNullOrEmpty(sha256))
            {
                using var stream = File.OpenRead(bundlePath);
                sha256 = Convert.ToHexStringLower(SHA256.HashData(stream));
            }

            var info = new PiBundleInfo(bundlePath, sha256, version, sizeBytes, builtAtUtc);

            lock (_cacheLock)
            {
                _cachedBundle = new CachedBundle(bundlePath, bundleWriteUtc, manifestWriteUtc, sha256WriteUtc, info);
            }

            return info;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(ex, "Failed to read Pi bundle metadata from {BundleDirectory}", bundleDir);
            return null;
        }
    }

    public string? GetBootstrapScriptContent()
    {
        var scriptPath = ResolveBootstrapScriptPath();
        if (scriptPath is null || !File.Exists(scriptPath))
        {
            lock (_cacheLock)
            {
                _cachedScript = null;
            }

            return null;
        }

        var lastWriteUtc = File.GetLastWriteTimeUtc(scriptPath);
        lock (_cacheLock)
        {
            if (_cachedScript is not null &&
                string.Equals(_cachedScript.ScriptPath, scriptPath, StringComparison.Ordinal) &&
                _cachedScript.LastWriteUtc == lastWriteUtc)
            {
                return _cachedScript.NormalizedContent;
            }
        }

        try
        {
            var rawContent = File.ReadAllText(scriptPath, Encoding.UTF8);
            var normalized = rawContent.Replace("\r\n", "\n", StringComparison.Ordinal)
                .Replace("\r", "\n", StringComparison.Ordinal);

            lock (_cacheLock)
            {
                _cachedScript = new CachedScript(scriptPath, lastWriteUtc, normalized);
            }

            return normalized;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Failed to read Pi bootstrap script from {ScriptPath}", scriptPath);
            return null;
        }
    }

    private string ResolveBundleDirectory()
    {
        if (!string.IsNullOrWhiteSpace(_setupOptions.BundleDirectory))
        {
            return Path.GetFullPath(_setupOptions.BundleDirectory.Trim());
        }

        return Path.Combine(AppContext.BaseDirectory, "pi-bundle");
    }

    private string? ResolveBootstrapScriptPath()
    {
        var bundleDir = ResolveBundleDirectory();
        var bundledPath = Path.Combine(bundleDir, BootstrapFileName);
        if (File.Exists(bundledPath))
        {
            return bundledPath;
        }

        // In Development mode without an explicit BundleDirectory override, fall back to <repoRoot>/scripts/bootstrap-pi.sh.
        if (string.IsNullOrWhiteSpace(_setupOptions.BundleDirectory) && _environment.IsDevelopment())
        {
            var current = new DirectoryInfo(_environment.ContentRootPath);
            for (var depth = 0; depth < 5 && current is not null; depth++)
            {
                var candidate = Path.Combine(current.FullName, "scripts", BootstrapFileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                current = current.Parent;
            }
        }

        return null;
    }

    private static bool IsValidSha256Hex(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (trimmed.Length != 64)
        {
            return false;
        }

        foreach (var ch in trimmed)
        {
            if (!Uri.IsHexDigit(ch))
            {
                return false;
            }
        }

        return true;
    }

    private sealed record CachedBundle(
        string BundlePath,
        DateTime BundleWriteUtc,
        DateTime ManifestWriteUtc,
        DateTime Sha256WriteUtc,
        PiBundleInfo Info);

    private sealed record CachedScript(
        string ScriptPath,
        DateTime LastWriteUtc,
        string NormalizedContent);

    private sealed class BundleManifestModel
    {
        [JsonPropertyName("version")]
        public string? Version { get; set; }

        [JsonPropertyName("sha256")]
        public string? Sha256 { get; set; }

        [JsonPropertyName("size_bytes")]
        public long? SizeBytes { get; set; }

        [JsonPropertyName("built_at_utc")]
        public DateTimeOffset? BuiltAtUtc { get; set; }
    }
}
