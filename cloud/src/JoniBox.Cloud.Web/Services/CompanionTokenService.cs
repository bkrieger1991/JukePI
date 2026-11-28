using JoniBox.Cloud.Web.Auth;
using JoniBox.Cloud.Web.Data;
using JoniBox.Cloud.Web.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace JoniBox.Cloud.Web.Services;

public sealed record CompanionTokenSummaryDto(
    Guid Id,
    string Name,
    string CreatedByName,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastUsedAt,
    DateTimeOffset? RevokedAt)
{
    public bool IsRevoked => RevokedAt.HasValue;
}

public sealed record CreatedCompanionTokenResult(
    bool Succeeded,
    string Message,
    string? RawToken = null,
    CompanionTokenSummaryDto? Token = null);

public interface ICompanionTokenService
{
    Task<CreatedCompanionTokenResult> CreateTokenAsync(
        Guid householdId,
        Guid userId,
        string name,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CompanionTokenSummaryDto>> ListTokensAsync(
        Guid householdId,
        CancellationToken cancellationToken = default);

    Task<bool> RevokeTokenAsync(
        Guid householdId,
        Guid tokenId,
        CancellationToken cancellationToken = default);
}

public sealed class CompanionTokenService : ICompanionTokenService
{
    public const string TokenPrefix = "jb_imp_";

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ILogger<CompanionTokenService> _logger;

    public CompanionTokenService(
        IDbContextFactory<AppDbContext> dbFactory,
        ILogger<CompanionTokenService> logger)
    {
        _dbFactory = dbFactory;
        _logger = logger;
    }

    public async Task<CreatedCompanionTokenResult> CreateTokenAsync(
        Guid householdId,
        Guid userId,
        string name,
        CancellationToken cancellationToken = default)
    {
        var cleanName = (name ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(cleanName))
        {
            return new CreatedCompanionTokenResult(false, "Bitte gib einen Namen für das Importer-Token ein (z. B. „Mein Musik-Importer“).");
        }

        if (cleanName.Length > 200)
        {
            cleanName = cleanName[..200];
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var membershipExists = await db.HouseholdMembers
            .AsNoTracking()
            .AnyAsync(m => m.HouseholdId == householdId && m.UserId == userId, cancellationToken);
        if (!membershipExists)
        {
            return new CreatedCompanionTokenResult(false, "Keine Berechtigung für diesen Haushalt.");
        }

        var creatorName = await db.Users
            .AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.DisplayName)
            .FirstOrDefaultAsync(cancellationToken) ?? string.Empty;

        var rawToken = $"{TokenPrefix}{TokenCrypto.GenerateSecureToken(32)}";
        var tokenHash = TokenCrypto.Sha256Hex(rawToken);
        var now = DateTimeOffset.UtcNow;

        var entity = new CompanionToken
        {
            Id = Guid.CreateVersion7(),
            HouseholdId = householdId,
            CreatedByUserId = userId,
            Name = cleanName,
            TokenHash = tokenHash,
            CreatedAt = now
        };

        db.CompanionTokens.Add(entity);
        await db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Created companion importer token {TokenId} ('{TokenName}') for household {HouseholdId}",
            entity.Id,
            entity.Name,
            householdId);

        var summary = new CompanionTokenSummaryDto(
            entity.Id,
            entity.Name,
            creatorName,
            entity.CreatedAt,
            entity.LastUsedAt,
            entity.RevokedAt);

        return new CreatedCompanionTokenResult(
            true,
            $"Importer-Token „{entity.Name}“ wurde erstellt. Bitte kopiere es jetzt – es wird nur einmal angezeigt.",
            rawToken,
            summary);
    }

    public async Task<IReadOnlyList<CompanionTokenSummaryDto>> ListTokensAsync(
        Guid householdId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var tokens = await db.CompanionTokens
            .AsNoTracking()
            .Include(t => t.CreatedByUser)
            .Where(t => t.HouseholdId == householdId)
            .ToListAsync(cancellationToken);

        return tokens
            .OrderBy(t => t.RevokedAt.HasValue)
            .ThenByDescending(t => t.CreatedAt)
            .Select(t => new CompanionTokenSummaryDto(
                t.Id,
                t.Name,
                t.CreatedByUser?.DisplayName ?? "Unbekannt",
                t.CreatedAt,
                t.LastUsedAt,
                t.RevokedAt))
            .ToList();
    }

    public async Task<bool> RevokeTokenAsync(
        Guid householdId,
        Guid tokenId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var token = await db.CompanionTokens
            .FirstOrDefaultAsync(t => t.Id == tokenId && t.HouseholdId == householdId, cancellationToken);

        if (token is null)
        {
            return false;
        }

        if (token.RevokedAt is null)
        {
            token.RevokedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation(
                "Revoked companion importer token {TokenId} ('{TokenName}') for household {HouseholdId}",
                token.Id,
                token.Name,
                householdId);
        }

        return true;
    }
}
