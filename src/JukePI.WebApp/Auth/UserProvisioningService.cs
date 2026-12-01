using System.Security.Claims;
using JukePI.WebApp.Data;
using JukePI.WebApp.Data.Entities;
using JukePI.WebApp.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace JukePI.WebApp.Auth;

public sealed record ProvisionedUserResult(
    User User,
    Household ActiveHousehold,
    HouseholdRole Role,
    bool IsNewUser,
    bool JoinedViaInvite);

public interface IUserProvisioningService
{
    Task<ProvisionedUserResult> EnsureUserProvisionedAsync(
        ClaimsPrincipal principal,
        string? pendingInviteToken = null,
        CancellationToken cancellationToken = default);
}

public sealed class UserProvisioningService : IUserProvisioningService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly StorageOptions _storageOptions;
    private readonly ILogger<UserProvisioningService> _logger;

    public UserProvisioningService(
        IDbContextFactory<AppDbContext> dbFactory,
        IOptions<StorageOptions> storageOptions,
        ILogger<UserProvisioningService> logger)
    {
        _dbFactory = dbFactory;
        _storageOptions = storageOptions.Value;
        _logger = logger;
    }

    public async Task<ProvisionedUserResult> EnsureUserProvisionedAsync(
        ClaimsPrincipal principal,
        string? pendingInviteToken = null,
        CancellationToken cancellationToken = default)
    {
        var authProvider = ExtractClaim(principal, AuthClaimTypes.Provider) ?? AuthProviders.Oidc;
        var authSubject = ExtractClaim(principal, "sub", ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(authSubject))
        {
            throw new UnauthorizedAccessException("Authenticated principal is missing required 'sub' claim.");
        }

        var email = ExtractClaim(principal, "email", ClaimTypes.Email) ?? string.Empty;
        var displayName = ExtractClaim(principal, "name", ClaimTypes.Name, "preferred_username", "given_name", "nickname")
            ?? (!string.IsNullOrWhiteSpace(email) ? email.Split('@')[0] : "Elternteil");

        var now = DateTimeOffset.UtcNow;
        var isNewUser = false;
        var joinedViaInvite = false;

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var user = await db.Users
            .Include(u => u.HouseholdMemberships)
            .ThenInclude(m => m.Household)
            .FirstOrDefaultAsync(
                u => u.AuthProvider == authProvider && u.AuthSubject == authSubject,
                cancellationToken);

        if (user is null)
        {
            user = new User
            {
                AuthProvider = authProvider,
                AuthSubject = authSubject,
                Email = email,
                DisplayName = displayName,
                CreatedAt = now
            };
            db.Users.Add(user);
            isNewUser = true;
            _logger.LogInformation(
                "Provisioning new user for {AuthProvider} subject {AuthSubject}",
                authProvider,
                authSubject);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(email) && !string.Equals(user.Email, email, StringComparison.Ordinal))
            {
                user.Email = email;
            }

            if (!string.IsNullOrWhiteSpace(displayName) && !string.Equals(user.DisplayName, displayName, StringComparison.Ordinal))
            {
                user.DisplayName = displayName;
            }
        }

        HouseholdMember? activeMembership = null;

        if (!string.IsNullOrWhiteSpace(pendingInviteToken))
        {
            var tokenHash = TokenCrypto.Sha256Hex(pendingInviteToken.Trim());
            var invite = await db.HouseholdInvites
                .Include(i => i.Household)
                .FirstOrDefaultAsync(i => i.TokenHash == tokenHash, cancellationToken);

            if (invite is not null && invite.UsedAt is null && invite.ExpiresAt > now)
            {
                var existingMembership = user.HouseholdMemberships
                    .FirstOrDefault(m => m.HouseholdId == invite.HouseholdId);

                if (existingMembership is not null)
                {
                    activeMembership = existingMembership;
                }
                else
                {
                    var membership = new HouseholdMember
                    {
                        HouseholdId = invite.HouseholdId,
                        UserId = user.Id,
                        User = user,
                        Household = invite.Household,
                        Role = HouseholdRole.Member,
                        JoinedAt = now
                    };
                    db.HouseholdMembers.Add(membership);
                    user.HouseholdMemberships.Add(membership);

                    invite.UsedByUserId = user.Id;
                    invite.UsedAt = now;

                    activeMembership = membership;
                    joinedViaInvite = true;
                    _logger.LogInformation(
                        "User {UserId} joined household {HouseholdId} via invite {InviteId}",
                        user.Id,
                        invite.HouseholdId,
                        invite.Id);
                }
            }
        }

        if (activeMembership is null)
        {
            activeMembership = user.HouseholdMemberships
                .OrderByDescending(m => m.Role == HouseholdRole.Owner)
                .ThenBy(m => m.JoinedAt)
                .FirstOrDefault();
        }

        if (activeMembership is null)
        {
            var householdName = string.IsNullOrWhiteSpace(displayName)
                ? "Mein Haushalt"
                : $"Haushalt von {displayName}";

            var household = new Household
            {
                Name = householdName,
                StorageQuotaBytes = _storageOptions.DefaultQuotaBytes > 0
                    ? _storageOptions.DefaultQuotaBytes
                    : StorageOptions.DefaultQuota5GiB,
                CreatedAt = now
            };

            var membership = new HouseholdMember
            {
                HouseholdId = household.Id,
                Household = household,
                UserId = user.Id,
                User = user,
                Role = HouseholdRole.Owner,
                JoinedAt = now
            };

            db.Households.Add(household);
            db.HouseholdMembers.Add(membership);
            user.HouseholdMemberships.Add(membership);
            activeMembership = membership;

            _logger.LogInformation(
                "Created default household {HouseholdId} with quota {QuotaBytes} bytes for user {UserId}",
                household.Id,
                household.StorageQuotaBytes,
                user.Id);
        }

        await db.SaveChangesAsync(cancellationToken);

        return new ProvisionedUserResult(
            user,
            activeMembership.Household,
            activeMembership.Role,
            isNewUser,
            joinedViaInvite);
    }

    private static string? ExtractClaim(ClaimsPrincipal principal, params string[] claimTypes)
    {
        foreach (var type in claimTypes)
        {
            var value = principal.FindFirstValue(type);
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }
}
