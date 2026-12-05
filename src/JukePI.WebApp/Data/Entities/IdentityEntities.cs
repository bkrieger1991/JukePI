using JukePI.Shared.Localization;
using JukePI.WebApp.Auth;
using JukePI.WebApp.Options;

namespace JukePI.WebApp.Data.Entities;

public sealed class User
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public string AuthProvider { get; set; } = AuthProviders.Oidc;
    public required string AuthSubject { get; set; }
    public string Email { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public bool IsAdmin { get; set; }
    public string? PreferredLanguage { get; set; }
    public string? PreferredTimeFormat { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public LocalCredential? LocalCredential { get; set; }
    public ICollection<HouseholdMember> HouseholdMemberships { get; set; } = new List<HouseholdMember>();
}

public sealed class LocalCredential
{
    public Guid UserId { get; set; }
    public required string NormalizedUsername { get; set; }
    public required string PasswordHash { get; set; }
    public int FailedLoginAttempts { get; set; }
    public DateTimeOffset? LockoutEnd { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public User User { get; set; } = null!;
}

public sealed class Household
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Name { get; set; }
    public long StorageQuotaBytes { get; set; } = StorageOptions.DefaultQuota5GiB;
    public string DefaultLanguage { get; set; } = SupportedLanguages.LegacyDefaultLanguage;
    public string TimeFormat { get; set; } = TimeFormatMode.Default;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public ICollection<HouseholdMember> Members { get; set; } = new List<HouseholdMember>();
    public ICollection<HouseholdInvite> Invites { get; set; } = new List<HouseholdInvite>();
    public ICollection<Device> Devices { get; set; } = new List<Device>();
    public ICollection<Album> Albums { get; set; } = new List<Album>();
    public ICollection<CompanionToken> CompanionTokens { get; set; } = new List<CompanionToken>();
    public ICollection<UploadSession> UploadSessions { get; set; } = new List<UploadSession>();
}

public sealed class HouseholdMember
{
    public Guid HouseholdId { get; set; }
    public Guid UserId { get; set; }
    public HouseholdRole Role { get; set; } = HouseholdRole.Member;
    public DateTimeOffset JoinedAt { get; set; } = DateTimeOffset.UtcNow;

    public Household Household { get; set; } = null!;
    public User User { get; set; } = null!;
}

public sealed class HouseholdInvite
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid HouseholdId { get; set; }
    public required string TokenHash { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public Guid? UsedByUserId { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public Household Household { get; set; } = null!;
    public User? UsedByUser { get; set; }
}

public sealed class CompanionToken
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid HouseholdId { get; set; }
    public Guid? CreatedByUserId { get; set; }
    public required string Name { get; set; }
    public required string TokenHash { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public Household Household { get; set; } = null!;
    public User? CreatedByUser { get; set; }
}
