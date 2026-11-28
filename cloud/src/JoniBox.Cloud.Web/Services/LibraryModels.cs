using System.Text.Json;
using System.Text.Json.Serialization;
using JoniBox.Cloud.Web.Data.Entities;

namespace JoniBox.Cloud.Web.Services;

public sealed class AlbumTrackDto
{
    [JsonPropertyName("file")]
    public string File { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("duration")]
    public double Duration { get; set; }

    public static List<AlbumTrackDto> ParseList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Trim() == "[]")
        {
            return new List<AlbumTrackDto>();
        }

        try
        {
            return JsonSerializer.Deserialize<List<AlbumTrackDto>>(json, DeviceJsonOptions.SnakeCase)
                ?? new List<AlbumTrackDto>();
        }
        catch (JsonException)
        {
            return new List<AlbumTrackDto>();
        }
    }
}

public sealed class RadioStationDto
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("stream_url")]
    public string StreamUrl { get; set; } = string.Empty;

    [JsonPropertyName("subtitle")]
    public string Subtitle { get; set; } = string.Empty;

    public static List<RadioStationDto> ParseList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Trim() == "[]")
        {
            return new List<RadioStationDto>();
        }

        try
        {
            return JsonSerializer.Deserialize<List<RadioStationDto>>(json, DeviceJsonOptions.SnakeCase)
                ?? new List<RadioStationDto>();
        }
        catch (JsonException)
        {
            return new List<RadioStationDto>();
        }
    }
}

public sealed class AlbumManifestFileDto
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;
}

public sealed class AlbumManifestDto
{
    [JsonPropertyName("files")]
    public List<AlbumManifestFileDto> Files { get; set; } = new();

    public static AlbumManifestDto ParseOrEmpty(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Trim() == "{}")
        {
            return new AlbumManifestDto();
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<AlbumManifestDto>(json, DeviceJsonOptions.SnakeCase);
            if (parsed is not null)
            {
                parsed.Files ??= new List<AlbumManifestFileDto>();
                return parsed;
            }
        }
        catch (JsonException)
        {
            // Ignore malformed manifest and rebuild on demand.
        }

        return new AlbumManifestDto();
    }
}

public sealed record DeviceSyncManifestFileDto(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("url")] string Url);

public sealed record DeviceSyncManifestResponse(
    [property: JsonPropertyName("job_id")] Guid JobId,
    [property: JsonPropertyName("job_type")] string JobType,
    [property: JsonPropertyName("album_id")] Guid AlbumId,
    [property: JsonPropertyName("folder_slug")] string FolderSlug,
    [property: JsonPropertyName("meta_version")] int MetaVersion,
    [property: JsonPropertyName("content_version")] int ContentVersion,
    [property: JsonPropertyName("total_bytes")] long TotalBytes,
    [property: JsonPropertyName("album_json")] JsonElement AlbumJson,
    [property: JsonPropertyName("files")] IReadOnlyList<DeviceSyncManifestFileDto> Files);

public sealed record DeviceAlbumAssignmentDto(
    Guid DeviceId,
    string DeviceName,
    bool DeviceIsOnline,
    string TagId,
    DeviceAlbumSyncStatus SyncStatus,
    int SyncedMetaVersion,
    int SyncedContentVersion,
    int SyncProgressPercent,
    string? LastError,
    int SavedTrackIndex,
    double SavedTimePos);

public sealed record LibraryAlbumItemDto(
    Guid AlbumId,
    string FolderSlug,
    AlbumMediaType MediaType,
    string Title,
    string Artist,
    bool Audiobook,
    string? StreamUrl,
    bool HasCover,
    long TotalBytes,
    int MetaVersion,
    int ContentVersion,
    IReadOnlyList<AlbumTrackDto> Tracks,
    IReadOnlyList<RadioStationDto> Stations,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<DeviceAlbumAssignmentDto> Assignments);

public sealed record AlbumMetadataUpdateInput(
    string Title,
    string Artist,
    bool Audiobook,
    IReadOnlyList<AlbumTrackDto>? Tracks = null,
    IReadOnlyList<RadioStationDto>? Stations = null);

public sealed record LibraryOperationResult(
    bool Succeeded,
    string Message,
    bool HasTagConflict = false,
    Guid? ConflictingAlbumId = null,
    string? ConflictingAlbumTitle = null);

public sealed record ResolvedDeviceFileInfo(
    string FullPath,
    string ContentType,
    string FileName);

public sealed record ResolvedCoverInfo(
    string FullPath,
    string ContentType,
    string ETag);
