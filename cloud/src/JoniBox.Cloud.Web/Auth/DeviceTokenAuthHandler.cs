using System.Security.Claims;
using System.Text.Encodings.Web;
using JoniBox.Cloud.Web.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace JoniBox.Cloud.Web.Auth;

public static class DeviceAuthClaims
{
    public const string SchemeName = "DeviceBearer";
    public const string DeviceId = "device_id";
    public const string HouseholdId = "household_id";
    public const string DeviceName = "device_name";
}

public sealed class DeviceTokenAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;

    public DeviceTokenAuthHandler(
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
        if (string.IsNullOrWhiteSpace(rawToken) || !rawToken.StartsWith("jb_dev_", StringComparison.Ordinal))
        {
            return AuthenticateResult.Fail("Invalid device bearer token format.");
        }

        var tokenHash = TokenCrypto.Sha256Hex(rawToken);
        await using var db = await _dbFactory.CreateDbContextAsync(Context.RequestAborted);
        var device = await db.Devices
            .AsNoTracking()
            .Where(d => d.TokenHash == tokenHash)
            .Select(d => new { d.Id, d.HouseholdId, d.Name })
            .FirstOrDefaultAsync(Context.RequestAborted);

        if (device is null)
        {
            return AuthenticateResult.Fail("Device token not recognized or revoked.");
        }

        var claims = new[]
        {
            new Claim(DeviceAuthClaims.DeviceId, device.Id.ToString()),
            new Claim(DeviceAuthClaims.HouseholdId, device.HouseholdId.ToString()),
            new Claim(DeviceAuthClaims.DeviceName, device.Name),
            new Claim(ClaimTypes.NameIdentifier, device.Id.ToString())
        };

        var identity = new ClaimsIdentity(claims, DeviceAuthClaims.SchemeName);
        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, DeviceAuthClaims.SchemeName);
        return AuthenticateResult.Success(ticket);
    }
}
