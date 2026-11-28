namespace JoniBox.Cloud.Web.Data.Entities;

public sealed class Device
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid HouseholdId { get; set; }
    public required string Name { get; set; }
    public string HardwareId { get; set; } = string.Empty;
    public required string TokenHash { get; set; }
    public bool IsOnline { get; set; }
    public DateTimeOffset? LastSeenAt { get; set; }
    public string SoftwareVersion { get; set; } = string.Empty;
    public string InstalledBundleSha256 { get; set; } = string.Empty;
    public long? DiskFreeBytes { get; set; }
    public long? DiskTotalBytes { get; set; }
    public string DesiredConfigJson { get; set; } = "{}";
    public int DesiredConfigVersion { get; set; }
    public string ReportedStatusJson { get; set; } = "{}";
    public string AlarmSoundsJson { get; set; } = "[]";
    public string ReportedLibraryJson { get; set; } = "[]";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public Household Household { get; set; } = null!;
    public ICollection<Alarm> Alarms { get; set; } = new List<Alarm>();
    public ICollection<SyncJob> SyncJobs { get; set; } = new List<SyncJob>();
    public ICollection<EphemeralBlob> EphemeralBlobs { get; set; } = new List<EphemeralBlob>();
    public ICollection<DeviceAlbum> DeviceAlbums { get; set; } = new List<DeviceAlbum>();
}

public sealed class Alarm
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid DeviceId { get; set; }
    public required string Time { get; set; }
    public string Label { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public string WeekdaysJson { get; set; } = "[]";
    public string Sound { get; set; } = string.Empty;
    public int Volume { get; set; } = 60;
    public int FadeInSeconds { get; set; } = 30;
    public int SnoozeMinutes { get; set; } = 5;
    public int MaxSnoozeCount { get; set; } = 3;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public Device Device { get; set; } = null!;
}

public sealed class PairingSession
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Code { get; set; }
    public required string HardwareId { get; set; }
    public required string PollSecretHash { get; set; }
    public PairingSessionStatus Status { get; set; } = PairingSessionStatus.Pending;
    public DateTimeOffset ExpiresAt { get; set; }
    public Guid? ClaimedByUserId { get; set; }
    public Guid? HouseholdId { get; set; }
    public Guid? DeviceId { get; set; }
    public string? OneTimeTokenProtected { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public User? ClaimedByUser { get; set; }
    public Household? Household { get; set; }
    public Device? Device { get; set; }
}

public sealed class EphemeralBlob
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid DeviceId { get; set; }
    public required string Purpose { get; set; }
    public required string StorageKey { get; set; }
    public required string MimeType { get; set; }
    public long SizeBytes { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public Device Device { get; set; } = null!;
}

public sealed class DeviceProvisioningToken
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid HouseholdId { get; set; }
    public Guid? CreatedByUserId { get; set; }
    public required string DeviceName { get; set; }
    public required string TokenHash { get; set; }
    public bool InstallPiper { get; set; } = true;
    public bool AutoReboot { get; set; } = true;
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public Guid? DeviceId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public Household Household { get; set; } = null!;
    public User? CreatedByUser { get; set; }
    public Device? Device { get; set; }
}
