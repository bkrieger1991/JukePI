using JukePI.Shared.Dtos;
using JukePI.WebApp.Data.Entities;

namespace JukePI.WebApp.Services;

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
    IReadOnlyList<DeviceAlbumAssignmentDto> Assignments,
    string? SpotifyUri = null);

public sealed record AlbumMetadataUpdateInput(
    string Title,
    string Artist,
    bool Audiobook,
    IReadOnlyList<AlbumTrackDto>? Tracks = null,
    IReadOnlyList<RadioStationDto>? Stations = null,
    string? SpotifyUri = null);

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
