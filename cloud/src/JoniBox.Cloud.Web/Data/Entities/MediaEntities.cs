namespace JoniBox.Cloud.Web.Data.Entities;

public sealed class Album
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid HouseholdId { get; set; }
    public required string FolderSlug { get; set; }
    public AlbumMediaType MediaType { get; set; } = AlbumMediaType.Album;
    public required string Title { get; set; }
    public string Artist { get; set; } = string.Empty;
    public bool Audiobook { get; set; }
    public string? StreamUrl { get; set; }
    public string StationsJson { get; set; } = "[]";
    public string TracksJson { get; set; } = "[]";
    public string? CoverStorageKey { get; set; }
    public string ManifestJson { get; set; } = "{}";
    public long TotalBytes { get; set; }
    public int MetaVersion { get; set; } = 1;
    public int ContentVersion { get; set; } = 1;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public Household Household { get; set; } = null!;
    public ICollection<DeviceAlbum> DeviceAlbums { get; set; } = new List<DeviceAlbum>();
}

public sealed class DeviceAlbum
{
    public Guid DeviceId { get; set; }
    public Guid AlbumId { get; set; }
    public string TagId { get; set; } = string.Empty;
    public DeviceAlbumSyncStatus SyncStatus { get; set; } = DeviceAlbumSyncStatus.Pending;
    public int SyncedMetaVersion { get; set; }
    public int SyncedContentVersion { get; set; }
    public int SyncProgressPercent { get; set; }
    public string? LastError { get; set; }
    public int SavedTrackIndex { get; set; }
    public double SavedTimePos { get; set; }
    public string StatsJson { get; set; } = "{}";
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public Device Device { get; set; } = null!;
    public Album Album { get; set; } = null!;
}

public sealed class SyncJob
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid DeviceId { get; set; }
    public Guid? AlbumId { get; set; }
    public SyncJobType JobType { get; set; }
    public int Priority { get; set; } = 40;
    public SyncJobStatus Status { get; set; } = SyncJobStatus.Pending;
    public int ProgressPercent { get; set; }
    public string PayloadJson { get; set; } = "{}";
    public string? ErrorMessage { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public Device Device { get; set; } = null!;
    public Album? Album { get; set; }
}

public sealed class MediaJob
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid HouseholdId { get; set; }
    public string TargetDeviceIdsJson { get; set; } = "[]";
    public required string ProviderId { get; set; }
    public string RequestJson { get; set; } = "{}";
    public long ReservedBytes { get; set; }
    public MediaJobStatus Status { get; set; } = MediaJobStatus.Queued;
    public string Stage { get; set; } = string.Empty;
    public int ProgressPercent { get; set; }
    public string Message { get; set; } = string.Empty;
    public Guid? ResultAlbumId { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public Household Household { get; set; } = null!;
    public Album? ResultAlbum { get; set; }
}

public sealed class UploadSession
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid HouseholdId { get; set; }
    public long TotalExpectedBytes { get; set; }
    public long ReceivedBytes { get; set; }
    public required string TempPath { get; set; }
    public UploadSessionStatus Status { get; set; } = UploadSessionStatus.Open;
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public Household Household { get; set; } = null!;
}
