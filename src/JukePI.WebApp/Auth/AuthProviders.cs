using JukePI.WebApp.Endpoints;
using JukePI.WebApp.Options;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Options;

namespace JukePI.WebApp.Auth;

public interface IAuthProvider
{
    AuthMode Mode { get; }
    bool IsConfigured { get; }

    Task<IResult> HandleLoginGetAsync(
        HttpContext httpContext,
        string safeReturnUrl,
        CancellationToken cancellationToken = default);

    Task<IResult> HandleLogoutAsync(
        HttpContext httpContext,
        CancellationToken cancellationToken = default);
}

public sealed class LocalAuthProvider : IAuthProvider
{
    private readonly ILocalAuthService _localAuthService;

    public LocalAuthProvider(ILocalAuthService localAuthService)
    {
        _localAuthService = localAuthService;
    }

    public AuthMode Mode => AuthMode.Local;
    public bool IsConfigured => true;

    public async Task<IResult> HandleLoginGetAsync(
        HttpContext httpContext,
        string safeReturnUrl,
        CancellationToken cancellationToken = default)
    {
        var hasUsers = await _localAuthService.HasAnyUsersAsync(cancellationToken);
        var encodedReturnUrl = Uri.EscapeDataString(safeReturnUrl);

        return hasUsers
            ? Results.Redirect($"/login?returnUrl={encodedReturnUrl}")
            : Results.Redirect($"/setup?returnUrl={encodedReturnUrl}");
    }

    public async Task<IResult> HandleLogoutAsync(
        HttpContext httpContext,
        CancellationToken cancellationToken = default)
    {
        httpContext.Response.Cookies.Delete(AuthEndpoints.PendingInviteCookieName);
        await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return Results.Redirect("/login");
    }
}

public sealed class OidcAuthProvider : IAuthProvider
{
    private readonly IOptionsMonitor<AuthOptions> _authOptions;

    public OidcAuthProvider(IOptionsMonitor<AuthOptions> authOptions)
    {
        _authOptions = authOptions;
    }

    public AuthMode Mode => AuthMode.Oidc;
    public bool IsConfigured => _authOptions.CurrentValue.Oidc.IsConfigured;

    public async Task<IResult> HandleLoginGetAsync(
        HttpContext httpContext,
        string safeReturnUrl,
        CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
        {
            return Results.Problem(
                title: AuthUiStrings.OidcNotConfiguredTitle,
                detail: AuthUiStrings.OidcNotConfiguredDetail,
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        if (AuthEndpoints.TryExtractInviteToken(safeReturnUrl, out var inviteToken))
        {
            httpContext.Response.Cookies.Append(
                AuthEndpoints.PendingInviteCookieName,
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
    }

    public async Task<IResult> HandleLogoutAsync(
        HttpContext httpContext,
        CancellationToken cancellationToken = default)
    {
        httpContext.Response.Cookies.Delete(AuthEndpoints.PendingInviteCookieName);
        await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);

        if (IsConfigured)
        {
            var authProperties = new AuthenticationProperties
            {
                RedirectUri = "/"
            };

            await httpContext.SignOutAsync(OpenIdConnectDefaults.AuthenticationScheme, authProperties);
            return Results.Empty;
        }

        return Results.Redirect("/");
    }
}
