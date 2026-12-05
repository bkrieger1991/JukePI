using System.Text.Json.Serialization;

namespace JukePI.Shared.Dtos;

public sealed record ImporterErrorResponse(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("error")] string Error);

public sealed class CloudQuotaDto
{
    public CloudQuotaDto() { }

    public CloudQuotaDto(long usedBytes, long reservedBytes, long quotaBytes, long availableBytes, double usedPercent)
    {
        UsedBytes = usedBytes;
        ReservedBytes = reservedBytes;
        QuotaBytes = quotaBytes;
        AvailableBytes = availableBytes;
        UsedPercent = usedPercent;
    }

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
    public CloudDeviceDto() { }

    public CloudDeviceDto(Guid id, string name, bool isOnline, string? lastUnknownTag, string softwareVersion)
    {
        Id = id;
        Name = name;
        IsOnline = isOnline;
        LastUnknownTag = lastUnknownTag;
        SoftwareVersion = softwareVersion;
    }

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
    public ImporterMeResponse() { }

    public ImporterMeResponse(
        bool ok,
        Guid householdId,
        string householdName,
        string tokenName,
        CloudQuotaDto quota,
        List<CloudDeviceDto> devices,
        string language = "de",
        string timeFormat = "24h")
    {
        Ok = ok;
        HouseholdId = householdId;
        HouseholdName = householdName;
        TokenName = tokenName;
        Quota = quota;
        Devices = devices;
        Language = language;
        TimeFormat = timeFormat;
    }

    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("household_id")]
    public Guid HouseholdId { get; set; }

    [JsonPropertyName("household_name")]
    public string HouseholdName { get; set; } = string.Empty;

    [JsonPropertyName("token_name")]
    public string TokenName { get; set; } = string.Empty;

    [JsonPropertyName("language")]
    public string Language { get; set; } = "de";

    [JsonPropertyName("time_format")]
    public string TimeFormat { get; set; } = "24h";

    [JsonPropertyName("quota")]
    public CloudQuotaDto Quota { get; set; } = new();

    [JsonPropertyName("devices")]
    public List<CloudDeviceDto> Devices { get; set; } = new();
}

public sealed class UploadInitFileDescriptor
{
    public UploadInitFileDescriptor() { }

    public UploadInitFileDescriptor(string name, long size, int chunkCount)
    {
        Name = name;
        Size = size;
        ChunkCount = chunkCount;
    }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("chunk_count")]
    public int ChunkCount { get; set; }
}

public sealed class UploadInitRequest
{
    public UploadInitRequest() { }

    public UploadInitRequest(string? folderName, List<UploadInitFileDescriptor> files)
    {
        FolderName = folderName;
        Files = files;
    }

    [JsonPropertyName("folder_name")]
    public string? FolderName { get; set; }

    [JsonPropertyName("files")]
    public List<UploadInitFileDescriptor> Files { get; set; } = new();
}

public sealed class ImporterUploadInitResponse
{
    public ImporterUploadInitResponse() { }

    public ImporterUploadInitResponse(bool ok, Guid sessionId, int chunkSizeBytes, string? error = null)
    {
        Ok = ok;
        SessionId = sessionId;
        ChunkSizeBytes = chunkSizeBytes;
        Error = error;
    }

    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("session_id")]
    public Guid SessionId { get; set; }

    [JsonPropertyName("chunk_size_bytes")]
    public int ChunkSizeBytes { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }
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
    public string? Title { get; set; }

    [JsonPropertyName("artist")]
    public string? Artist { get; set; }

    [JsonPropertyName("audiobook")]
    public bool? Audiobook { get; set; }

    [JsonPropertyName("normalize_replay_gain")]
    public bool NormalizeReplayGain { get; set; }

    [JsonPropertyName("tracks")]
    public List<AlbumTrackDto>? Tracks { get; set; }

    [JsonPropertyName("target_devices")]
    public List<ImporterTargetDeviceDto>? TargetDevices { get; set; }
}

public sealed class ImporterCommitResponse
{
    public ImporterCommitResponse() { }

    public ImporterCommitResponse(
        bool ok,
        Guid albumId,
        string title,
        long totalBytes,
        string message,
        int assignedDevices,
        List<string> warnings,
        string? error = null)
    {
        Ok = ok;
        AlbumId = albumId;
        Title = title;
        TotalBytes = totalBytes;
        Message = message;
        AssignedDevices = assignedDevices;
        Warnings = warnings;
        Error = error;
    }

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
