namespace JoniBox.Cloud.Web.Data.Entities;

public enum HouseholdRole
{
    Owner,
    Member
}

public enum AlbumMediaType
{
    Album,
    Radio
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
    UpdateMeta,
    UpdateCover,
    ResetProgress,
    ResetStats,
    DeleteAlbum,
    DownloadAlbum
}

public enum SyncJobStatus
{
    Pending,
    InProgress,
    Completed,
    Failed,
    Cancelled
}

public enum MediaJobStatus
{
    Queued,
    Running,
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
