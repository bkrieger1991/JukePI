namespace JukePI.DesktopImporter.Core.Models;

public sealed class AlbumSearchResult
{
    public string ProviderId { get; set; } = string.Empty;
    public string ItemId { get; set; } = string.Empty;
    public string SourceUrl { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string ItemType { get; set; } = "album"; // album | audiobook | series | podcast | playlist | single
    public string? Year { get; set; }
    public int? TrackCount { get; set; }
    public string? CoverUrl { get; set; }
    public bool AudiobookDefault { get; set; }
    public string BadgeLabel { get; set; } = string.Empty;
}

public sealed class ArtistSearchResult
{
    public string ProviderId { get; set; } = string.Empty;
    public string ArtistId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public string? ThumbnailUrl { get; set; }
}

public sealed class TrackItem
{
    public int TrackNumber { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public int DurationSeconds { get; set; }
    public string DownloadRef { get; set; } = string.Empty;
    public bool IsAvailable { get; set; } = true;
    public string AvailabilityReason { get; set; } = string.Empty;
    public double? ChapterStartSec { get; set; }
    public double? ChapterEndSec { get; set; }
    public string MimeHint { get; set; } = string.Empty;
}

public sealed class AlbumDetail
{
    public string ProviderId { get; set; } = string.Empty;
    public string ItemId { get; set; } = string.Empty;
    public string SourceUrl { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string ItemType { get; set; } = "album";
    public string? Year { get; set; }
    public string? CoverUrl { get; set; }
    public byte[]? CustomCoverBytes { get; set; }
    public List<TrackItem> Tracks { get; set; } = new();
    public List<AlbumSearchResult> OtherVersions { get; set; } = new();
    public bool AudiobookDefault { get; set; }
    public bool SupportsChapterSplit { get; set; }
    public bool ChapterSplitEnabled { get; set; } = true;
    public string MasterSourceRef { get; set; } = string.Empty;
}

public sealed record MusicSearchResponse(
    IReadOnlyList<AlbumSearchResult> Albums,
    IReadOnlyList<ArtistSearchResult> Artists);

public sealed record AudiobookSearchResponse(
    IReadOnlyList<AlbumSearchResult> Results,
    IReadOnlyList<string> Warnings);

public sealed record ImportProgressUpdate(
    string Stage, // downloading | packaging | normalizing | uploading | committing
    double Progress, // 0.0 .. 1.0
    string Message,
    int CurrentTrack = 0,
    int TotalTracks = 0,
    string TrackTitle = "",
    int? TrackNumber = null,
    string TrackStatus = "", // "" | active | success | error
    string? TrackError = null);

public sealed record TargetDeviceSelection(
    Guid DeviceId,
    string DeviceName,
    string? TagId = null,
    bool ForceReassignTag = false);

public sealed record ImportAlbumRequest(
    AlbumDetail Detail,
    string Title,
    string Artist,
    bool Audiobook,
    bool ChapterSplitEnabled,
    bool NormalizeReplayGain,
    int TargetBitrateKbps,
    bool UploadToCloud,
    IReadOnlyList<TargetDeviceSelection> TargetDevices);

public sealed record ImportAlbumResult(
    bool Succeeded,
    string Message,
    string Title = "",
    string Artist = "",
    string? LocalPackageDir = null,
    Guid? CloudAlbumId = null,
    int TrackCount = 0,
    long TotalBytes = 0,
    int AssignedDevices = 0,
    IReadOnlyList<string>? Warnings = null)
{
    public IReadOnlyList<string> Warnings { get; init; } = Warnings ?? Array.Empty<string>();
}
