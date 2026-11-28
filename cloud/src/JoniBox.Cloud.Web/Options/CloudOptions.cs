namespace JoniBox.Cloud.Web.Options;

public sealed class CloudOptions
{
    public const string SectionName = "Cloud";

    public string PublicBaseUrl { get; set; } = "https://jonibox.example.com";
}

public sealed class DatabaseOptions
{
    public const string SectionName = "Database";

    public bool AutoMigrate { get; set; } = true;
}

public sealed class KeycloakOptions
{
    public const string SectionName = "Keycloak";

    public string Authority { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public bool RequireHttpsMetadata { get; set; } = true;
    public string MetadataAddress { get; set; } = string.Empty;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Authority) &&
        !string.IsNullOrWhiteSpace(ClientId);
}

public sealed class StorageOptions
{
    public const string SectionName = "Storage";

    public const long DefaultQuota5GiB = 5L * 1024 * 1024 * 1024; // 5_368_709_120 bytes

    public string RootPath { get; set; } = "/data/storage";
    public string DataProtectionKeysPath { get; set; } = "/data/dpkeys";
    public long DefaultQuotaBytes { get; set; } = DefaultQuota5GiB;
    public long MaxSingleFileBytes { get; set; } = 157_286_400; // 150 MiB
    public long MaxUploadSessionBytes { get; set; } = 2_147_483_648; // 2 GiB
    public long UploadChunkMaxBytes { get; set; } = 16_777_216; // 16 MiB
    public int EphemeralBlobTtlMinutes { get; set; } = 5;
}

public sealed class MediaOptions
{
    public const string SectionName = "Media";

    public string FfmpegPath { get; set; } = "ffmpeg";
    public string FfprobePath { get; set; } = "ffprobe";
}

public sealed class SetupOptions
{
    public const string SectionName = "Setup";

    /// <summary>Directory containing jonibox-pi-bundle.tar.gz, .sha256, and bundle-manifest.json.</summary>
    public string BundleDirectory { get; set; } = string.Empty;

    /// <summary>Lifetime of a generated one-time Pi provisioning token in minutes (default: 60).</summary>
    public int TokenTtlMinutes { get; set; } = 60;

    /// <summary>Maximum number of concurrent active (unconsumed, unrevoked, unexpired) tokens per household.</summary>
    public int MaxActiveTokensPerHousehold { get; set; } = 5;
}
