using JoniBox.Cloud.Web.Auth;
using JoniBox.Cloud.Web.Data;
using JoniBox.Cloud.Web.Data.Entities;
using JoniBox.Cloud.Web.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace JoniBox.Cloud.Web.Services;

public enum InviteValidationStatus
{
    Valid,
    NotFound,
    Expired,
    AlreadyUsed
}

public sealed record InviteCreationResult(
    Guid InviteId,
    string RawToken,
    string InviteUrl,
    DateTimeOffset ExpiresAt);

public sealed record InviteValidationResult(
    InviteValidationStatus Status,
    Guid? HouseholdId = null,
    string? HouseholdName = null,
    DateTimeOffset? ExpiresAt = null);

public sealed record InviteRedemptionResult(
    bool Succeeded,
    string Message,
    Guid? HouseholdId = null,
    string? HouseholdName = null);

public interface IHouseholdInviteService
{
    Task<InviteCreationResult> CreateInviteAsync(
        Guid householdId,
        Guid actingUserId,
        CancellationToken cancellationToken = default);

    Task<InviteValidationResult> ValidateInviteAsync(
        string rawToken,
        CancellationToken cancellationToken = default);

    Task<InviteRedemptionResult> RedeemInviteAsync(
        string rawToken,
        Guid userId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<HouseholdInvite>> GetActiveInvitesAsync(
        Guid householdId,
        CancellationToken cancellationToken = default);

    Task<bool> RevokeInviteAsync(
        Guid householdId,
        Guid inviteId,
        Guid actingUserId,
        CancellationToken cancellationToken = default);
}

public sealed class HouseholdInviteService : IHouseholdInviteService
{
    public static readonly TimeSpan InviteLifetime = TimeSpan.FromHours(24);

    private readonly AppDbContext _db;
    private readonly CloudOptions _cloudOptions;
    private readonly ILogger<HouseholdInviteService> _logger;

    public HouseholdInviteService(
        AppDbContext db,
        IOptions<CloudOptions> cloudOptions,
        ILogger<HouseholdInviteService> logger)
    {
        _db = db;
        _cloudOptions = cloudOptions.Value;
        _logger = logger;
    }

    public async Task<InviteCreationResult> CreateInviteAsync(
        Guid householdId,
        Guid actingUserId,
        CancellationToken cancellationToken = default)
    {
        var membership = await _db.HouseholdMembers
            .FirstOrDefaultAsync(
                m => m.HouseholdId == householdId && m.UserId == actingUserId,
                cancellationToken);

        if (membership is null || membership.Role != HouseholdRole.Owner)
        {
            throw new UnauthorizedAccessException("Only household owners can create invite links.");
        }

        var rawToken = TokenCrypto.GenerateSecureToken(32);
        var tokenHash = TokenCrypto.Sha256Hex(rawToken);
        var now = DateTimeOffset.UtcNow;
        var expiresAt = now.Add(InviteLifetime);

        var invite = new HouseholdInvite
        {
            HouseholdId = householdId,
            TokenHash = tokenHash,
            ExpiresAt = expiresAt,
            CreatedAt = now
        };

        _db.HouseholdInvites.Add(invite);
        await _db.SaveChangesAsync(cancellationToken);

        var baseUrl = (_cloudOptions.PublicBaseUrl ?? string.Empty).TrimEnd('/');
        var inviteUrl = string.IsNullOrEmpty(baseUrl)
            ? $"/invite/{rawToken}"
            : $"{baseUrl}/invite/{rawToken}";

        _logger.LogInformation(
            "Created household invite {InviteId} for household {HouseholdId} by user {UserId}",
            invite.Id,
            householdId,
            actingUserId);

        return new InviteCreationResult(invite.Id, rawToken, inviteUrl, expiresAt);
    }

    public async Task<InviteValidationResult> ValidateInviteAsync(
        string rawToken,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            return new InviteValidationResult(InviteValidationStatus.NotFound);
        }

        var tokenHash = TokenCrypto.Sha256Hex(rawToken.Trim());
        var invite = await _db.HouseholdInvites
            .AsNoTracking()
            .Include(i => i.Household)
            .FirstOrDefaultAsync(i => i.TokenHash == tokenHash, cancellationToken);

        if (invite is null)
        {
            return new InviteValidationResult(InviteValidationStatus.NotFound);
        }

        if (invite.UsedAt is not null)
        {
            return new InviteValidationResult(
                InviteValidationStatus.AlreadyUsed,
                invite.HouseholdId,
                invite.Household.Name,
                invite.ExpiresAt);
        }

        if (invite.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            return new InviteValidationResult(
                InviteValidationStatus.Expired,
                invite.HouseholdId,
                invite.Household.Name,
                invite.ExpiresAt);
        }

        return new InviteValidationResult(
            InviteValidationStatus.Valid,
            invite.HouseholdId,
            invite.Household.Name,
            invite.ExpiresAt);
    }

    public async Task<InviteRedemptionResult> RedeemInviteAsync(
        string rawToken,
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            return new InviteRedemptionResult(false, "Der Einladungslink ist ungültig.");
        }

        var tokenHash = TokenCrypto.Sha256Hex(rawToken.Trim());
        var now = DateTimeOffset.UtcNow;

        var invite = await _db.HouseholdInvites
            .Include(i => i.Household)
            .FirstOrDefaultAsync(i => i.TokenHash == tokenHash, cancellationToken);

        if (invite is null)
        {
            return new InviteRedemptionResult(false, "Der Einladungslink wurde nicht gefunden.");
        }

        if (invite.UsedAt is not null)
        {
            return new InviteRedemptionResult(false, "Dieser Einladungslink wurde bereits verwendet.");
        }

        if (invite.ExpiresAt <= now)
        {
            return new InviteRedemptionResult(false, "Dieser Einladungslink ist abgelaufen.");
        }

        var alreadyMember = await _db.HouseholdMembers
            .AnyAsync(
                m => m.HouseholdId == invite.HouseholdId && m.UserId == userId,
                cancellationToken);

        if (alreadyMember)
        {
            return new InviteRedemptionResult(
                true,
                $"Du bist bereits Mitglied im Haushalt „{invite.Household.Name}“.",
                invite.HouseholdId,
                invite.Household.Name);
        }

        _db.HouseholdMembers.Add(new HouseholdMember
        {
            HouseholdId = invite.HouseholdId,
            UserId = userId,
            Role = HouseholdRole.Member,
            JoinedAt = now
        });

        invite.UsedByUserId = userId;
        invite.UsedAt = now;

        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Redeemed invite {InviteId}: user {UserId} joined household {HouseholdId}",
            invite.Id,
            userId,
            invite.HouseholdId);

        return new InviteRedemptionResult(
            true,
            $"Willkommen im Haushalt „{invite.Household.Name}“!",
            invite.HouseholdId,
            invite.Household.Name);
    }

    public async Task<IReadOnlyList<HouseholdInvite>> GetActiveInvitesAsync(
        Guid householdId,
        CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var unusedInvites = await _db.HouseholdInvites
            .AsNoTracking()
            .Where(i => i.HouseholdId == householdId && i.UsedAt == null)
            .ToListAsync(cancellationToken);

        return unusedInvites
            .Where(i => i.ExpiresAt > now)
            .OrderByDescending(i => i.CreatedAt)
            .ToList();
    }

    public async Task<bool> RevokeInviteAsync(
        Guid householdId,
        Guid inviteId,
        Guid actingUserId,
        CancellationToken cancellationToken = default)
    {
        var isOwner = await _db.HouseholdMembers
            .AnyAsync(
                m => m.HouseholdId == householdId && m.UserId == actingUserId && m.Role == HouseholdRole.Owner,
                cancellationToken);

        if (!isOwner)
        {
            throw new UnauthorizedAccessException("Only household owners can revoke invites.");
        }

        var invite = await _db.HouseholdInvites
            .FirstOrDefaultAsync(i => i.Id == inviteId && i.HouseholdId == householdId, cancellationToken);

        if (invite is null)
        {
            return false;
        }

        _db.HouseholdInvites.Remove(invite);
        await _db.SaveChangesAsync(cancellationToken);
        return true;
    }
}
