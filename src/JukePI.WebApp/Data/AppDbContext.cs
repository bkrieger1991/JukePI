using JukePI.Shared.Localization;
using JukePI.WebApp.Auth;
using JukePI.WebApp.Data.Entities;
using JukePI.WebApp.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace JukePI.WebApp.Data;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options)
    {
    }

    protected AppDbContext(DbContextOptions options) : base(options)
    {
    }

    public DbSet<User> Users => Set<User>();
    public DbSet<LocalCredential> LocalCredentials => Set<LocalCredential>();
    public DbSet<Household> Households => Set<Household>();
    public DbSet<HouseholdMember> HouseholdMembers => Set<HouseholdMember>();
    public DbSet<HouseholdInvite> HouseholdInvites => Set<HouseholdInvite>();
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<Alarm> Alarms => Set<Alarm>();
    public DbSet<PairingSession> PairingSessions => Set<PairingSession>();
    public DbSet<EphemeralBlob> EphemeralBlobs => Set<EphemeralBlob>();
    public DbSet<Album> Albums => Set<Album>();
    public DbSet<DeviceAlbum> DeviceAlbums => Set<DeviceAlbum>();
    public DbSet<SyncJob> SyncJobs => Set<SyncJob>();
    public DbSet<CompanionToken> CompanionTokens => Set<CompanionToken>();
    public DbSet<UploadSession> UploadSessions => Set<UploadSession>();
    public DbSet<DeviceProvisioningToken> DeviceProvisioningTokens => Set<DeviceProvisioningToken>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        var isPostgres = Database.IsNpgsql();

        ConfigureUser(modelBuilder.Entity<User>());
        ConfigureLocalCredential(modelBuilder.Entity<LocalCredential>());
        ConfigureHousehold(modelBuilder.Entity<Household>());
        ConfigureHouseholdMember(modelBuilder.Entity<HouseholdMember>());
        ConfigureHouseholdInvite(modelBuilder.Entity<HouseholdInvite>());
        ConfigureDevice(modelBuilder.Entity<Device>(), isPostgres);
        ConfigureAlarm(modelBuilder.Entity<Alarm>(), isPostgres);
        ConfigurePairingSession(modelBuilder.Entity<PairingSession>());
        ConfigureEphemeralBlob(modelBuilder.Entity<EphemeralBlob>());
        ConfigureAlbum(modelBuilder.Entity<Album>(), isPostgres);
        ConfigureDeviceAlbum(modelBuilder.Entity<DeviceAlbum>(), isPostgres);
        ConfigureSyncJob(modelBuilder.Entity<SyncJob>(), isPostgres);
        ConfigureCompanionToken(modelBuilder.Entity<CompanionToken>());
        ConfigureUploadSession(modelBuilder.Entity<UploadSession>());
        ConfigureDeviceProvisioningToken(modelBuilder.Entity<DeviceProvisioningToken>());

        if (Database.IsSqlite())
        {
            ApplySqliteDateTimeOffsetConverters(modelBuilder);
        }
    }

    private static void ApplySqliteDateTimeOffsetConverters(ModelBuilder modelBuilder)
    {
        var converter = new DateTimeOffsetToBinaryConverter();
        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            foreach (var property in entityType.GetProperties())
            {
                if (property.ClrType == typeof(DateTimeOffset) || property.ClrType == typeof(DateTimeOffset?))
                {
                    property.SetValueConverter(converter);
                }
            }
        }
    }

    private static void ConfigureJsonColumn(PropertyBuilder<string> property, bool isPostgres, string defaultValue)
    {
        property.IsRequired().HasDefaultValue(defaultValue);
        if (isPostgres)
        {
            property.HasColumnType("jsonb");
        }
    }

    private static void ConfigureUser(EntityTypeBuilder<User> entity)
    {
        entity.HasKey(e => e.Id);
        entity.Property(e => e.AuthProvider)
            .IsRequired()
            .HasMaxLength(32)
            .HasDefaultValue(AuthProviders.Oidc);
        entity.Property(e => e.AuthSubject).IsRequired().HasMaxLength(256);
        entity.Property(e => e.Email).IsRequired().HasMaxLength(320);
        entity.Property(e => e.DisplayName).IsRequired().HasMaxLength(200);
        entity.Property(e => e.IsAdmin).HasDefaultValue(false);
        entity.Property(e => e.PreferredLanguage).HasMaxLength(16);
        entity.Property(e => e.PreferredTimeFormat).HasMaxLength(8);
        entity.HasIndex(e => new { e.AuthProvider, e.AuthSubject }).IsUnique();
    }

    private static void ConfigureLocalCredential(EntityTypeBuilder<LocalCredential> entity)
    {
        entity.HasKey(e => e.UserId);
        entity.Property(e => e.NormalizedUsername).IsRequired().HasMaxLength(320);
        entity.Property(e => e.PasswordHash).IsRequired().HasMaxLength(512);
        entity.HasIndex(e => e.NormalizedUsername).IsUnique();

        entity.HasOne(e => e.User)
            .WithOne(u => u.LocalCredential)
            .HasForeignKey<LocalCredential>(e => e.UserId)
            .OnDelete(DeleteBehavior.Cascade);
    }

    private static void ConfigureHousehold(EntityTypeBuilder<Household> entity)
    {
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Name).IsRequired().HasMaxLength(200);
        entity.Property(e => e.StorageQuotaBytes).HasDefaultValue(StorageOptions.DefaultQuota5GiB);
        entity.Property(e => e.DefaultLanguage)
            .IsRequired()
            .HasMaxLength(16)
            .HasDefaultValue(SupportedLanguages.LegacyDefaultLanguage);
        entity.Property(e => e.TimeFormat)
            .IsRequired()
            .HasMaxLength(8)
            .HasDefaultValue(TimeFormatMode.Default);
    }

    private static void ConfigureHouseholdMember(EntityTypeBuilder<HouseholdMember> entity)
    {
        entity.HasKey(e => new { e.HouseholdId, e.UserId });
        entity.Property(e => e.Role).HasConversion<string>().HasMaxLength(32);

        entity.HasOne(e => e.Household)
            .WithMany(h => h.Members)
            .HasForeignKey(e => e.HouseholdId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasOne(e => e.User)
            .WithMany(u => u.HouseholdMemberships)
            .HasForeignKey(e => e.UserId)
            .OnDelete(DeleteBehavior.Cascade);
    }

    private static void ConfigureHouseholdInvite(EntityTypeBuilder<HouseholdInvite> entity)
    {
        entity.HasKey(e => e.Id);
        entity.Property(e => e.TokenHash).IsRequired().HasMaxLength(128);
        entity.HasIndex(e => e.TokenHash).IsUnique();
        entity.HasIndex(e => e.ExpiresAt);

        entity.HasOne(e => e.Household)
            .WithMany(h => h.Invites)
            .HasForeignKey(e => e.HouseholdId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasOne(e => e.UsedByUser)
            .WithMany()
            .HasForeignKey(e => e.UsedByUserId)
            .OnDelete(DeleteBehavior.SetNull);
    }

    private static void ConfigureDevice(EntityTypeBuilder<Device> entity, bool isPostgres)
    {
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Name).IsRequired().HasMaxLength(200);
        entity.Property(e => e.HardwareId).IsRequired().HasMaxLength(128);
        entity.Property(e => e.TokenHash).IsRequired().HasMaxLength(128);
        entity.Property(e => e.SoftwareVersion).IsRequired().HasMaxLength(64);
        entity.Property(e => e.InstalledBundleSha256).IsRequired().HasMaxLength(64).HasDefaultValue(string.Empty);
        ConfigureJsonColumn(entity.Property(e => e.DesiredConfigJson), isPostgres, "{}");
        ConfigureJsonColumn(entity.Property(e => e.ReportedStatusJson), isPostgres, "{}");
        ConfigureJsonColumn(entity.Property(e => e.AlarmSoundsJson), isPostgres, "[]");
        ConfigureJsonColumn(entity.Property(e => e.ReportedLibraryJson), isPostgres, "[]");

        entity.HasIndex(e => e.TokenHash).IsUnique();
        entity.HasIndex(e => e.HouseholdId);

        entity.HasOne(e => e.Household)
            .WithMany(h => h.Devices)
            .HasForeignKey(e => e.HouseholdId)
            .OnDelete(DeleteBehavior.Cascade);
    }

    private static void ConfigureAlarm(EntityTypeBuilder<Alarm> entity, bool isPostgres)
    {
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Time).IsRequired().HasMaxLength(16);
        entity.Property(e => e.Label).IsRequired().HasMaxLength(200);
        entity.Property(e => e.Sound).IsRequired().HasMaxLength(256);
        ConfigureJsonColumn(entity.Property(e => e.WeekdaysJson), isPostgres, "[]");

        entity.HasIndex(e => e.DeviceId);

        entity.HasOne(e => e.Device)
            .WithMany(d => d.Alarms)
            .HasForeignKey(e => e.DeviceId)
            .OnDelete(DeleteBehavior.Cascade);
    }

    private static void ConfigurePairingSession(EntityTypeBuilder<PairingSession> entity)
    {
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Code).IsRequired().HasMaxLength(16);
        entity.Property(e => e.HardwareId).IsRequired().HasMaxLength(128);
        entity.Property(e => e.PollSecretHash).IsRequired().HasMaxLength(128);
        entity.Property(e => e.Status).HasConversion<string>().HasMaxLength(32);

        entity.HasIndex(e => e.Code)
            .IsUnique()
            .HasFilter("\"Status\" = 'Pending'");

        entity.HasIndex(e => e.ExpiresAt);

        entity.HasOne(e => e.ClaimedByUser)
            .WithMany()
            .HasForeignKey(e => e.ClaimedByUserId)
            .OnDelete(DeleteBehavior.SetNull);

        entity.HasOne(e => e.Household)
            .WithMany()
            .HasForeignKey(e => e.HouseholdId)
            .OnDelete(DeleteBehavior.SetNull);

        entity.HasOne(e => e.Device)
            .WithMany()
            .HasForeignKey(e => e.DeviceId)
            .OnDelete(DeleteBehavior.SetNull);
    }

    private static void ConfigureEphemeralBlob(EntityTypeBuilder<EphemeralBlob> entity)
    {
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Purpose).IsRequired().HasMaxLength(64);
        entity.Property(e => e.StorageKey).IsRequired().HasMaxLength(512);
        entity.Property(e => e.MimeType).IsRequired().HasMaxLength(128);
        entity.HasIndex(e => e.ExpiresAt);
        entity.HasIndex(e => e.DeviceId);

        entity.HasOne(e => e.Device)
            .WithMany(d => d.EphemeralBlobs)
            .HasForeignKey(e => e.DeviceId)
            .OnDelete(DeleteBehavior.Cascade);
    }

    private static void ConfigureAlbum(EntityTypeBuilder<Album> entity, bool isPostgres)
    {
        entity.HasKey(e => e.Id);
        entity.Property(e => e.FolderSlug).IsRequired().HasMaxLength(256);
        entity.Property(e => e.MediaType).HasConversion<string>().HasMaxLength(32);
        entity.Property(e => e.Title).IsRequired().HasMaxLength(300);
        entity.Property(e => e.Artist).IsRequired().HasMaxLength(300);
        entity.Property(e => e.StreamUrl).HasMaxLength(2048);
        entity.Property(e => e.SpotifyUri).HasMaxLength(256);
        entity.Property(e => e.CoverStorageKey).HasMaxLength(512);
        ConfigureJsonColumn(entity.Property(e => e.StationsJson), isPostgres, "[]");
        ConfigureJsonColumn(entity.Property(e => e.TracksJson), isPostgres, "[]");
        ConfigureJsonColumn(entity.Property(e => e.ManifestJson), isPostgres, "{}");

        entity.HasIndex(e => new { e.HouseholdId, e.FolderSlug }).IsUnique();

        entity.HasOne(e => e.Household)
            .WithMany(h => h.Albums)
            .HasForeignKey(e => e.HouseholdId)
            .OnDelete(DeleteBehavior.Cascade);
    }

    private static void ConfigureDeviceAlbum(EntityTypeBuilder<DeviceAlbum> entity, bool isPostgres)
    {
        entity.HasKey(e => new { e.DeviceId, e.AlbumId });
        entity.Property(e => e.TagId).IsRequired().HasMaxLength(64).HasDefaultValue(string.Empty);
        entity.Property(e => e.SyncStatus).HasConversion<string>().HasMaxLength(32);
        ConfigureJsonColumn(entity.Property(e => e.StatsJson), isPostgres, "{}");

        entity.HasIndex(e => new { e.DeviceId, e.TagId })
            .IsUnique()
            .HasFilter("\"TagId\" <> ''");

        entity.HasOne(e => e.Device)
            .WithMany(d => d.DeviceAlbums)
            .HasForeignKey(e => e.DeviceId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasOne(e => e.Album)
            .WithMany(a => a.DeviceAlbums)
            .HasForeignKey(e => e.AlbumId)
            .OnDelete(DeleteBehavior.Cascade);
    }

    private static void ConfigureSyncJob(EntityTypeBuilder<SyncJob> entity, bool isPostgres)
    {
        entity.HasKey(e => e.Id);
        entity.Property(e => e.JobType).HasConversion<string>().HasMaxLength(32);
        entity.Property(e => e.Status).HasConversion<string>().HasMaxLength(32);
        ConfigureJsonColumn(entity.Property(e => e.PayloadJson), isPostgres, "{}");

        entity.HasIndex(e => new { e.DeviceId, e.Status, e.Priority, e.CreatedAt });

        entity.HasOne(e => e.Device)
            .WithMany(d => d.SyncJobs)
            .HasForeignKey(e => e.DeviceId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasOne(e => e.Album)
            .WithMany()
            .HasForeignKey(e => e.AlbumId)
            .OnDelete(DeleteBehavior.SetNull);
    }

    private static void ConfigureCompanionToken(EntityTypeBuilder<CompanionToken> entity)
    {
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Name).IsRequired().HasMaxLength(200);
        entity.Property(e => e.TokenHash).IsRequired().HasMaxLength(128);
        entity.HasIndex(e => e.TokenHash).IsUnique();
        entity.HasIndex(e => e.HouseholdId);

        entity.HasOne(e => e.Household)
            .WithMany(h => h.CompanionTokens)
            .HasForeignKey(e => e.HouseholdId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasOne(e => e.CreatedByUser)
            .WithMany()
            .HasForeignKey(e => e.CreatedByUserId)
            .OnDelete(DeleteBehavior.SetNull);
    }

    private static void ConfigureUploadSession(EntityTypeBuilder<UploadSession> entity)
    {
        entity.HasKey(e => e.Id);
        entity.Property(e => e.TempPath).IsRequired().HasMaxLength(512);
        entity.Property(e => e.Status).HasConversion<string>().HasMaxLength(32);
        entity.HasIndex(e => new { e.HouseholdId, e.Status });
        entity.HasIndex(e => e.ExpiresAt);

        entity.HasOne(e => e.Household)
            .WithMany(h => h.UploadSessions)
            .HasForeignKey(e => e.HouseholdId)
            .OnDelete(DeleteBehavior.Cascade);
    }

    private static void ConfigureDeviceProvisioningToken(EntityTypeBuilder<DeviceProvisioningToken> entity)
    {
        entity.HasKey(e => e.Id);
        entity.Property(e => e.DeviceName).IsRequired().HasMaxLength(200);
        entity.Property(e => e.TokenHash).IsRequired().HasMaxLength(128);
        entity.HasIndex(e => e.TokenHash).IsUnique();
        entity.HasIndex(e => e.HouseholdId);
        entity.HasIndex(e => e.ExpiresAt);

        entity.HasOne(e => e.Household)
            .WithMany()
            .HasForeignKey(e => e.HouseholdId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasOne(e => e.CreatedByUser)
            .WithMany()
            .HasForeignKey(e => e.CreatedByUserId)
            .OnDelete(DeleteBehavior.SetNull);

        entity.HasOne(e => e.Device)
            .WithMany()
            .HasForeignKey(e => e.DeviceId)
            .OnDelete(DeleteBehavior.SetNull);
    }
}
