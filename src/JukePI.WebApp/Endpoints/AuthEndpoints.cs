using JukePI.Shared.Localization;
using JukePI.WebApp.Auth;
using JukePI.WebApp.Localization;
using JukePI.WebApp.Options;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Options;

namespace JukePI.WebApp.Endpoints;

public static class AuthEndpoints
{
    public const string PendingInviteCookieName = "jb_pending_invite";
    public const string AuthLoginRateLimitPolicy = "auth-login";

    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/health", () => Results.Ok(new
        {
            status = "ok",
            timestamp = DateTimeOffset.UtcNow
        })).AllowAnonymous();

        endpoints.MapGet("/account/set-language", async (
            HttpContext httpContext,
            IHouseholdContext householdContext,
            string? lang,
            string? returnUrl,
            CancellationToken cancellationToken) =>
        {
            var normalized = SupportedLanguages.NormalizeOrFallback(lang, SupportedLanguages.DefaultLanguage);
            httpContext.Response.Cookies.Append(
                WebAppLocaleConstants.LanguageCookieName,
                normalized,
                new CookieOptions
                {
                    Path = "/",
                    HttpOnly = false,
                    IsEssential = true,
                    SameSite = SameSiteMode.Lax,
                    Secure = httpContext.Request.IsHttps,
                    MaxAge = TimeSpan.FromDays(365)
                });

            if (httpContext.User.Identity?.IsAuthenticated == true)
            {
                var scope = await householdContext.ResolveAsync(cancellationToken);
                if (scope is not null)
                {
                    await householdContext.UpdateUserPreferencesAsync(
                        normalized,
                        scope.UserPreferredTimeFormat,
                        cancellationToken);
                }
            }

            return Results.Redirect(SanitizeReturnUrl(returnUrl));
        }).AllowAnonymous();

        endpoints.MapGet("/account/login", async (
            HttpContext httpContext,
            IAuthProvider authProvider,
            string? returnUrl,
            CancellationToken cancellationToken) =>
        {
            var safeReturnUrl = SanitizeReturnUrl(returnUrl);
            return await authProvider.HandleLoginGetAsync(httpContext, safeReturnUrl, cancellationToken);
        }).AllowAnonymous();

        endpoints.MapPost("/account/setup", async (
            HttpContext httpContext,
            IAntiforgery antiforgery,
            IOptionsMonitor<AuthOptions> authOptions,
            ILocalAuthService localAuthService,
            CancellationToken cancellationToken) =>
        {
            if (authOptions.CurrentValue.ResolveMode() != AuthMode.Local)
            {
                return Results.NotFound();
            }

            if (!await ValidateAntiforgeryAsync(antiforgery, httpContext))
            {
                return Results.BadRequest(AuthUiStrings.InvalidCsrfToken);
            }

            var form = await httpContext.Request.ReadFormAsync(cancellationToken);
            var safeReturnUrl = SanitizeReturnUrl(form["returnUrl"]);
            var username = form["username"].ToString();
            var displayName = form["displayName"].ToString();
            var householdName = form["householdName"].ToString();
            var password = form["password"].ToString();
            var confirmPassword = form["confirmPassword"].ToString();
            var formLang = form["language"].ToString();
            var initialLanguage = !string.IsNullOrWhiteSpace(formLang)
                ? SupportedLanguages.NormalizeOrFallback(formLang, SupportedLanguages.DefaultLanguage)
                : WebAppLocalizer.ResolveFromHttpContext(httpContext);

            if (!string.Equals(password, confirmPassword, StringComparison.Ordinal))
            {
                return RedirectWithError("/setup", AuthUiStrings.PasswordMismatch, safeReturnUrl);
            }

            var result = await localAuthService.CreateInitialAdminAsync(
                username,
                displayName,
                householdName,
                password,
                cancellationToken,
                initialLanguage: initialLanguage);

            if (!result.Succeeded || result.Principal is null)
            {
                return RedirectWithError("/setup", result.ErrorMessage ?? AuthUiStrings.SetupAlreadyCompleted, safeReturnUrl);
            }

            httpContext.Response.Cookies.Append(
                WebAppLocaleConstants.LanguageCookieName,
                initialLanguage,
                new CookieOptions
                {
                    Path = "/",
                    HttpOnly = false,
                    IsEssential = true,
                    SameSite = SameSiteMode.Lax,
                    Secure = httpContext.Request.IsHttps,
                    MaxAge = TimeSpan.FromDays(365)
                });

            await httpContext.SignInAsync(
                CookieAuthenticationDefaults.AuthenticationScheme,
                result.Principal);

            return Results.Redirect(safeReturnUrl);
        })
        .AllowAnonymous()
        .RequireRateLimiting(AuthLoginRateLimitPolicy);

        endpoints.MapPost("/account/login", async (
            HttpContext httpContext,
            IAntiforgery antiforgery,
            IOptionsMonitor<AuthOptions> authOptions,
            ILocalAuthService localAuthService,
            IUserProvisioningService userProvisioning,
            CancellationToken cancellationToken) =>
        {
            if (authOptions.CurrentValue.ResolveMode() != AuthMode.Local)
            {
                return Results.NotFound();
            }

            if (!await ValidateAntiforgeryAsync(antiforgery, httpContext))
            {
                return Results.BadRequest(AuthUiStrings.InvalidCsrfToken);
            }

            var form = await httpContext.Request.ReadFormAsync(cancellationToken);
            var safeReturnUrl = SanitizeReturnUrl(form["returnUrl"]);
            var username = form["username"].ToString();
            var password = form["password"].ToString();

            var result = await localAuthService.AuthenticateAsync(username, password, cancellationToken);
            if (!result.Succeeded || result.Principal is null)
            {
                return RedirectWithError(
                    "/login",
                    result.ErrorMessage ?? AuthUiStrings.InvalidCredentials,
                    safeReturnUrl);
            }

            if (TryExtractInviteToken(safeReturnUrl, out var inviteToken))
            {
                await userProvisioning.EnsureUserProvisionedAsync(
                    result.Principal,
                    inviteToken,
                    cancellationToken);
            }

            await httpContext.SignInAsync(
                CookieAuthenticationDefaults.AuthenticationScheme,
                result.Principal);

            return Results.Redirect(safeReturnUrl);
        })
        .AllowAnonymous()
        .RequireRateLimiting(AuthLoginRateLimitPolicy);

        endpoints.MapPost("/account/register", async (
            HttpContext httpContext,
            IAntiforgery antiforgery,
            IOptionsMonitor<AuthOptions> authOptions,
            ILocalAuthService localAuthService,
            CancellationToken cancellationToken) =>
        {
            if (authOptions.CurrentValue.ResolveMode() != AuthMode.Local)
            {
                return Results.NotFound();
            }

            if (!await ValidateAntiforgeryAsync(antiforgery, httpContext))
            {
                return Results.BadRequest(AuthUiStrings.InvalidCsrfToken);
            }

            var form = await httpContext.Request.ReadFormAsync(cancellationToken);
            var username = form["username"].ToString();
            var displayName = form["displayName"].ToString();
            var password = form["password"].ToString();
            var confirmPassword = form["confirmPassword"].ToString();
            var inviteToken = form["invite"].ToString();

            var redirectTarget = string.IsNullOrWhiteSpace(inviteToken)
                ? "/register"
                : $"/register?invite={Uri.EscapeDataString(inviteToken.Trim())}";

            if (!string.Equals(password, confirmPassword, StringComparison.Ordinal))
            {
                return RedirectWithError(redirectTarget, AuthUiStrings.PasswordMismatch);
            }

            var result = await localAuthService.RegisterAsync(
                username,
                displayName,
                password,
                string.IsNullOrWhiteSpace(inviteToken) ? null : inviteToken,
                cancellationToken);

            if (!result.Succeeded || result.Principal is null)
            {
                return RedirectWithError(
                    redirectTarget,
                    result.ErrorMessage ?? AuthUiStrings.RegistrationNotAllowed);
            }

            await httpContext.SignInAsync(
                CookieAuthenticationDefaults.AuthenticationScheme,
                result.Principal);

            return Results.Redirect("/");
        })
        .AllowAnonymous()
        .RequireRateLimiting(AuthLoginRateLimitPolicy);

        endpoints.MapGet("/account/logout", async (
            HttpContext httpContext,
            IAuthProvider authProvider,
            CancellationToken cancellationToken) =>
        {
            return await authProvider.HandleLogoutAsync(httpContext, cancellationToken);
        });

        endpoints.MapPost("/account/logout", async (
            HttpContext httpContext,
            IAuthProvider authProvider,
            CancellationToken cancellationToken) =>
        {
            return await authProvider.HandleLogoutAsync(httpContext, cancellationToken);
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

    private static async Task<bool> ValidateAntiforgeryAsync(IAntiforgery antiforgery, HttpContext httpContext)
    {
        try
        {
            await antiforgery.ValidateRequestAsync(httpContext);
            return true;
        }
        catch (AntiforgeryValidationException)
        {
            return false;
        }
    }

    private static IResult RedirectWithError(string path, string errorMessage, string? returnUrl = null)
    {
        var separator = path.Contains('?') ? '&' : '?';
        var url = $"{path}{separator}error={Uri.EscapeDataString(errorMessage)}";
        if (!string.IsNullOrWhiteSpace(returnUrl) && returnUrl != "/")
        {
            url += $"&returnUrl={Uri.EscapeDataString(returnUrl)}";
        }

        return Results.Redirect(url);
    }
}
