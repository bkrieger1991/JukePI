using System.Security.Claims;
using System.Text.Encodings.Web;
using JoniBox.Cloud.Web.Data;
using JoniBox.Cloud.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace JoniBox.Cloud.Web.Auth;

public static class CompanionAuthClaims
{
    public const string SchemeName = "CompanionBearer";
    public const string TokenId = "companion_token_id";
    public const string HouseholdId = "household_id";
    public const string TokenName = "companion_token_name";
}

public sealed class CompanionTokenAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;

    public CompanionTokenAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        IDbContextFactory<AppDbContext> dbFactory)
        : base(options, logger, encoder)
    {
        _dbFactory = dbFactory;
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("Authorization", out var authHeaders))
        {
            return AuthenticateResult.NoResult();
        }

        var header = authHeaders.ToString().Trim();
        const string prefix = "Bearer ";
        if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return AuthenticateResult.NoResult();
        }

        var rawToken = header[prefix.Length..].Trim();
        if (string.IsNullOrWhiteSpace(rawToken) ||
            !rawToken.StartsWith(CompanionTokenService.TokenPrefix, StringComparison.Ordinal))
        {
            return AuthenticateResult.Fail("Invalid companion importer bearer token format.");
        }

        var tokenHash = TokenCrypto.Sha256Hex(rawToken);
        await using var db = await _dbFactory.CreateDbContextAsync(Context.RequestAborted);
        var token = await db.CompanionTokens
            .FirstOrDefaultAsync(t => t.TokenHash == tokenHash && t.RevokedAt == null, Context.RequestAborted);

        if (token is null)
        {
            return AuthenticateResult.Fail("Companion importer token not recognized or revoked.");
        }

        var now = DateTimeOffset.UtcNow;
        if (token.LastUsedAt is null || (now - token.LastUsedAt.Value) >= TimeSpan.FromMinutes(1))
        {
            token.LastUsedAt = now;
            await db.SaveChangesAsync(Context.RequestAborted);
        }

        var claims = new[]
        {
            new Claim(CompanionAuthClaims.TokenId, token.Id.ToString("D")),
            new Claim(CompanionAuthClaims.HouseholdId, token.HouseholdId.ToString("D")),
            new Claim(CompanionAuthClaims.TokenName, token.Name),
            new Claim(ClaimTypes.NameIdentifier, token.Id.ToString("D"))
        };

        var identity = new ClaimsIdentity(claims, CompanionAuthClaims.SchemeName);
        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, CompanionAuthClaims.SchemeName);
        return AuthenticateResult.Success(ticket);
    }
}
