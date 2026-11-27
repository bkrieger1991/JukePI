using JoniBox.Cloud.Web.Options;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Options;

namespace JoniBox.Cloud.Web.Endpoints;

public static class AuthEndpoints
{
    public const string PendingInviteCookieName = "jb_pending_invite";

    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/health", () => Results.Ok(new
        {
            status = "ok",
            timestamp = DateTimeOffset.UtcNow
        })).AllowAnonymous();

        endpoints.MapGet("/account/login", async (
            HttpContext httpContext,
            IOptions<KeycloakOptions> keycloakOptions,
            string? returnUrl) =>
        {
            var safeReturnUrl = SanitizeReturnUrl(returnUrl);

            if (!keycloakOptions.Value.IsConfigured)
            {
                return Results.Problem(
                    title: "Anmeldung nicht konfiguriert",
                    detail: "Keycloak ist auf diesem Server noch nicht konfiguriert (Keycloak:Authority / Keycloak:ClientId fehlen).",
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            if (TryExtractInviteToken(safeReturnUrl, out var inviteToken))
            {
                httpContext.Response.Cookies.Append(
                    PendingInviteCookieName,
                    inviteToken,
                    new CookieOptions
                    {
                        HttpOnly = true,
                        Secure = httpContext.Request.IsHttps,
                        SameSite = SameSiteMode.Lax,
                        MaxAge = TimeSpan.FromMinutes(15),
                        IsEssential = true
                    });
            }

            var authProperties = new AuthenticationProperties
            {
                RedirectUri = safeReturnUrl
            };

            await httpContext.ChallengeAsync(OpenIdConnectDefaults.AuthenticationScheme, authProperties);
            return Results.Empty;
        }).AllowAnonymous();

        endpoints.MapGet("/account/logout", async (
            HttpContext httpContext,
            IOptions<KeycloakOptions> keycloakOptions) =>
        {
            httpContext.Response.Cookies.Delete(PendingInviteCookieName);

            await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);

            if (keycloakOptions.Value.IsConfigured)
            {
                var authProperties = new AuthenticationProperties
                {
                    RedirectUri = "/"
                };

                await httpContext.SignOutAsync(OpenIdConnectDefaults.AuthenticationScheme, authProperties);
                return Results.Empty;
            }

            return Results.Redirect("/");
        });

        return endpoints;
    }

    public static string SanitizeReturnUrl(string? returnUrl)
    {
        if (string.IsNullOrWhiteSpace(returnUrl))
        {
            return "/";
        }

        var trimmed = returnUrl.Trim();
        if (!trimmed.StartsWith('/') || trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith("/\\", StringComparison.Ordinal))
        {
            return "/";
        }

        return trimmed;
    }

    public static bool TryExtractInviteToken(string path, out string token)
    {
        const string prefix = "/invite/";
        if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            var remainder = path[prefix.Length..];
            var queryIndex = remainder.IndexOfAny(['?', '#']);
            if (queryIndex >= 0)
            {
                remainder = remainder[..queryIndex];
            }

            remainder = remainder.Trim('/');
            if (!string.IsNullOrWhiteSpace(remainder))
            {
                token = remainder;
                return true;
            }
        }

        token = string.Empty;
        return false;
    }
}
