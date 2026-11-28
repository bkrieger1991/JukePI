using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace JoniBox.Importer.Core.Models;

public static class ImporterJsonOptions
{
    public static readonly JsonSerializerOptions SnakeCase = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

public sealed class CloudQuotaDto
{
    [JsonPropertyName("used_bytes")]
    public long UsedBytes { get; set; }

    [JsonPropertyName("reserved_bytes")]
    public long ReservedBytes { get; set; }

    [JsonPropertyName("quota_bytes")]
    public long QuotaBytes { get; set; }

    [JsonPropertyName("available_bytes")]
    public long AvailableBytes { get; set; }

    [JsonPropertyName("used_percent")]
    public double UsedPercent { get; set; }
}

public sealed class CloudDeviceDto
{
    [JsonPropertyName("id")]
    public Guid Id { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("is_online")]
    public bool IsOnline { get; set; }

    [JsonPropertyName("last_unknown_tag")]
    public string? LastUnknownTag { get; set; }

    [JsonPropertyName("software_version")]
    public string SoftwareVersion { get; set; } = string.Empty;
}

public sealed class ImporterMeResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("household_id")]
    public Guid HouseholdId { get; set; }

    [JsonPropertyName("household_name")]
    public string HouseholdName { get; set; } = string.Empty;

    [JsonPropertyName("token_name")]
    public string TokenName { get; set; } = string.Empty;

    [JsonPropertyName("quota")]
    public CloudQuotaDto Quota { get; set; } = new();

    [JsonPropertyName("devices")]
    public List<CloudDeviceDto> Devices { get; set; } = new();
}

public sealed class ImporterUploadInitFileDto
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("chunk_count")]
    public int ChunkCount { get; set; }
}

public sealed class ImporterUploadInitRequest
{
    [JsonPropertyName("folder_name")]
    public string FolderName { get; set; } = string.Empty;

    [JsonPropertyName("files")]
    public List<ImporterUploadInitFileDto> Files { get; set; } = new();
}

public sealed class ImporterUploadInitResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("session_id")]
    public Guid SessionId { get; set; }

    [JsonPropertyName("chunk_size_bytes")]
    public int ChunkSizeBytes { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }
}

public sealed class ImporterTrackDto
{
    [JsonPropertyName("file")]
    public string File { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("duration")]
    public double Duration { get; set; }
}

public sealed class ImporterTargetDeviceDto
{
    [JsonPropertyName("device_id")]
    public Guid DeviceId { get; set; }

    [JsonPropertyName("tag_id")]
    public string? TagId { get; set; }

    [JsonPropertyName("force_reassign_tag")]
    public bool ForceReassignTag { get; set; }
}

public sealed class ImporterCommitRequest
{
    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("artist")]
    public string Artist { get; set; } = string.Empty;

    [JsonPropertyName("audiobook")]
    public bool Audiobook { get; set; }

    [JsonPropertyName("normalize_replay_gain")]
    public bool NormalizeReplayGain { get; set; }

    [JsonPropertyName("tracks")]
    public List<ImporterTrackDto> Tracks { get; set; } = new();

    [JsonPropertyName("target_devices")]
    public List<ImporterTargetDeviceDto> TargetDevices { get; set; } = new();
}

public sealed class ImporterCommitResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("album_id")]
    public Guid AlbumId { get; set; }

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("total_bytes")]
    public long TotalBytes { get; set; }

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    [JsonPropertyName("assigned_devices")]
    public int AssignedDevices { get; set; }

    [JsonPropertyName("warnings")]
    public List<string> Warnings { get; set; } = new();

    [JsonPropertyName("error")]
    public string? Error { get; set; }
}

public static class ByteSizeFormatter
{
    private static readonly CultureInfo GermanCulture = CultureInfo.GetCultureInfo("de-DE");

    public static string FormatBytes(long bytes)
    {
        const double kib = 1024.0;
        const double mib = kib * 1024.0;
        const double gib = mib * 1024.0;

        if (bytes >= gib)
            return $"{(bytes / gib).ToString("0.00", GermanCulture)} GiB";
        if (bytes >= mib)
            return $"{(bytes / mib).ToString("0.0", GermanCulture)} MiB";
        if (bytes >= kib)
            return $"{(bytes / kib).ToString("0.0", GermanCulture)} KiB";
        return $"{bytes} B";
    }

    public static string FormatDuration(int totalSeconds)
    {
        if (totalSeconds <= 0)
            return "–";
        var ts = TimeSpan.FromSeconds(totalSeconds);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes}:{ts.Seconds:D2}";
    }
}
