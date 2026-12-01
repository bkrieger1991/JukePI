using JukePI.WebApp.Data.Entities;
using JukePI.WebApp.Endpoints;
using JukePI.WebApp.Options;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace JukePI.WebApp.Auth;

public static class AuthServiceCollectionExtensions
{
    public static IServiceCollection AddJukePiAuthentication(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<AuthOptions>(configuration.GetSection(AuthOptions.SectionName));

        var authOptions = configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>()
            ?? new AuthOptions();
        var startupMode = authOptions.ResolveMode();

        services.AddSingleton<IPasswordHasher<LocalCredential>, PasswordHasher<LocalCredential>>();
        services.AddScoped<ILocalAuthService, LocalAuthService>();
        services.AddScoped<IAuthProvider>(sp =>
        {
            var currentMode = sp.GetRequiredService<IOptionsMonitor<AuthOptions>>().CurrentValue.ResolveMode();
            return currentMode == AuthMode.Oidc
                ? new OidcAuthProvider(sp.GetRequiredService<IOptionsMonitor<AuthOptions>>())
                : new LocalAuthProvider(sp.GetRequiredService<ILocalAuthService>());
        });

        var oidcOptions = authOptions.Oidc;
        var useOidcChallenge = startupMode == AuthMode.Oidc && oidcOptions.IsConfigured;

        var authBuilder = services.AddAuthentication(options =>
        {
            options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            options.DefaultAuthenticateScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            options.DefaultSignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = useOidcChallenge
                ? OpenIdConnectDefaults.AuthenticationScheme
                : CookieAuthenticationDefaults.AuthenticationScheme;
        });

        authBuilder.AddCookie(options =>
        {
            options.LoginPath = "/account/login";
            options.LogoutPath = "/account/logout";
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        });

        if (useOidcChallenge)
        {
            authBuilder.AddOpenIdConnect(OpenIdConnectDefaults.AuthenticationScheme, options =>
            {
                options.Authority = oidcOptions.Authority.TrimEnd('/');
                if (!string.IsNullOrWhiteSpace(oidcOptions.MetadataAddress))
                {
                    options.MetadataAddress = oidcOptions.MetadataAddress.Trim();
                }

                options.ClientId = oidcOptions.ClientId;
                if (!string.IsNullOrWhiteSpace(oidcOptions.ClientSecret))
                {
                    options.ClientSecret = oidcOptions.ClientSecret;
                }

                options.ResponseType = OpenIdConnectResponseType.Code;
                options.UsePkce = true;
                options.RequireHttpsMetadata = oidcOptions.RequireHttpsMetadata;
                options.SaveTokens = true;
                options.GetClaimsFromUserInfoEndpoint = true;
                options.MapInboundClaims = false;
                options.CallbackPath = "/signin-oidc";
                options.SignedOutCallbackPath = "/signout-callback-oidc";
                options.SignedOutRedirectUri = "/";

                options.Scope.Clear();
                foreach (var scope in oidcOptions.GetScopeList())
                {
                    options.Scope.Add(scope);
                }

                options.TokenValidationParameters = new TokenValidationParameters
                {
                    NameClaimType = "preferred_username",
                    RoleClaimType = "roles"
                };

                options.Events = new OpenIdConnectEvents
                {
                    OnTokenValidated = async context =>
                    {
                        if (context.Principal is null)
                        {
                            return;
                        }

                        var provisioning = context.HttpContext.RequestServices
                            .GetRequiredService<IUserProvisioningService>();
                        context.Request.Cookies.TryGetValue(
                            AuthEndpoints.PendingInviteCookieName,
                            out var pendingInviteToken);

                        await provisioning.EnsureUserProvisionedAsync(
                            context.Principal,
                            pendingInviteToken,
                            context.HttpContext.RequestAborted);

                        if (!string.IsNullOrEmpty(pendingInviteToken))
                        {
                            context.Response.Cookies.Delete(AuthEndpoints.PendingInviteCookieName);
                        }
                    }
                };
            });
        }

        authBuilder.AddScheme<AuthenticationSchemeOptions, DeviceTokenAuthHandler>(
            DeviceAuthClaims.SchemeName,
            _ => { });

        authBuilder.AddScheme<AuthenticationSchemeOptions, CompanionTokenAuthHandler>(
            CompanionAuthClaims.SchemeName,
            _ => { });

        return services;
    }

    public static async Task ApplyEmergencyPasswordResetAsync(
        this IServiceProvider services,
        CancellationToken cancellationToken = default)
    {
        await using var scope = services.CreateAsyncScope();
        var localAuth = scope.ServiceProvider.GetRequiredService<ILocalAuthService>();
        await localAuth.ApplyEmergencyPasswordResetAsync(cancellationToken);
    }
}
