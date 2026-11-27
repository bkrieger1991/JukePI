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

public sealed class Auth0Options
{
    public const string SectionName = "Auth0";

    public string Domain { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Domain) &&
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

    public string YtDlpPath { get; set; } = "yt-dlp";
    public string FfmpegPath { get; set; } = "ffmpeg";
    public string FfprobePath { get; set; } = "ffprobe";
    public string PotProviderUrl { get; set; } = string.Empty;
    public string YtDlpCookiesPath { get; set; } = string.Empty;
    public string YtDlpProxy { get; set; } = string.Empty;
    public int MusicBitrateKbps { get; set; } = 192;
    public int AudiobookBitrateKbps { get; set; } = 128;
    public int MaxConcurrentJobs { get; set; } = 2;
}
