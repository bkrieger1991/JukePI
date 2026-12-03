namespace JukePI.WebApp.Data.Entities;

public enum HouseholdRole
{
    Owner,
    Member
}

public enum AlbumMediaType
{
    Album,
    Radio,
    Spotify
}

public enum DeviceAlbumSyncStatus
{
    Pending,
    Syncing,
    Synced,
    PendingDelete,
    Error
}

public enum SyncJobType
{
    SyncConfig,
    SyncAlarms,
    SyncMascots,
    UpdateMeta,
    UpdateCover,
    ResetProgress,
    ResetStats,
    DeleteAlbum,
    DownloadAlbum,
    UploadAlbum,
    OtaUpdate
}

public enum SyncJobStatus
{
    Pending,
    InProgress,
    Completed,
    Failed,
    Cancelled
}

public enum UploadSessionStatus
{
    Open,
    Completed,
    Expired,
    Cancelled
}

public enum PairingSessionStatus
{
    Pending,
    Approved,
    Consumed,
    Expired
}
