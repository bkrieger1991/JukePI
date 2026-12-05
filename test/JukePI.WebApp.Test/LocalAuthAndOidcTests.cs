using System.Net;
using System.Text.RegularExpressions;
using JukePI.WebApp.Auth;
using JukePI.WebApp.Data;
using JukePI.WebApp.Data.Entities;
using JukePI.WebApp.Options;
using JukePI.WebApp.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace JukePI.WebApp.Test;

public sealed partial class LocalAuthAndOidcTests
{
    [GeneratedRegex(@"name=""__RequestVerificationToken""[^>]*value=""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex AntiforgeryInputRegex();

    [Theory]
    [InlineData(null, AuthMode.Local)]
    [InlineData("", AuthMode.Local)]
    [InlineData("Local", AuthMode.Local)]
    [InlineData("local", AuthMode.Local)]
    [InlineData("Oidc", AuthMode.Oidc)]
    [InlineData("oidc", AuthMode.Oidc)]
    public void AuthOptions_ResolveMode_ParsesValidModes(string? raw, AuthMode expected)
    {
        var opts = new AuthOptions { Mode = raw ?? string.Empty };
        Assert.Equal(expected, opts.ResolveMode());
    }

    [Fact]
    public void AuthOptions_ResolveMode_ThrowsForUnsupportedMode()
    {
        var opts = new AuthOptions { Mode = "KeycloakLegacy" };
        Assert.Throws<InvalidOperationException>(() => opts.ResolveMode());
    }

    [Fact]
    public void OidcAuthOptions_GetScopeList_SplitsAndDeduplicates()
    {
        var oidc = new OidcAuthOptions { Scopes = "openid, profile; email openid" };
        Assert.Equal(["openid", "profile", "email"], oidc.GetScopeList());
    }

    [Fact]
    public async Task LocalAuthService_InitialAdmin_Login_Lockout_And_PasswordReset_Work()
    {
        using var fixture = new SqliteDbFixture();
        var authOptions = new SimpleOptionsMonitor<AuthOptions>(new AuthOptions
        {
            Mode = "Local",
            Local = new LocalAuthOptions
            {
                AllowRegistration = false,
                MinPasswordLength = 8,
                MaxFailedLoginAttempts = 3,
                LockoutMinutes = 15
            }
        });
        var service = CreateLocalAuthService(fixture, authOptions);

        Assert.False(await service.HasAnyUsersAsync());

        var adminResult = await service.CreateInitialAdminAsync(
            "Mama@Beispiel.de",
            "Mama",
            "Familie Test",
            "SuperGeheim123!");

        Assert.True(adminResult.Succeeded);
        Assert.NotNull(adminResult.User);
        Assert.True(adminResult.User!.IsAdmin);
        Assert.Equal(AuthProviders.Local, adminResult.User.AuthProvider);
        Assert.True(await service.HasAnyUsersAsync());

        // Password hash must never equal plaintext.
        await using (var db = fixture.CreateContext())
        {
            var cred = await db.LocalCredentials.SingleAsync(c => c.UserId == adminResult.User.Id);
            Assert.Equal("mama@beispiel.de", cred.NormalizedUsername);
            Assert.NotEqual("SuperGeheim123!", cred.PasswordHash);
            Assert.DoesNotContain("SuperGeheim123!", cred.PasswordHash, StringComparison.Ordinal);
        }

        // Second setup attempt must be rejected.
        var secondSetup = await service.CreateInitialAdminAsync("other@test.de", "Other", "Other", "SuperGeheim123!");
        Assert.False(secondSetup.Succeeded);

        // Wrong password increments counter and triggers lockout on 3rd attempt.
        Assert.False((await service.AuthenticateAsync("mama@beispiel.de", "wrong1")).Succeeded);
        Assert.False((await service.AuthenticateAsync("mama@beispiel.de", "wrong2")).Succeeded);
        var lockedResult = await service.AuthenticateAsync("mama@beispiel.de", "wrong3");
        Assert.False(lockedResult.Succeeded);
        Assert.True(lockedResult.IsLockedOut);

        // Even correct password is blocked while locked out.
        var blockedValid = await service.AuthenticateAsync("mama@beispiel.de", "SuperGeheim123!");
        Assert.False(blockedValid.Succeeded);
        Assert.True(blockedValid.IsLockedOut);

        // Emergency password reset clears lockout and sets new password.
        authOptions.CurrentValue = new AuthOptions
        {
            Mode = "Local",
            Local = new LocalAuthOptions
            {
                AllowRegistration = false,
                MinPasswordLength = 8,
                MaxFailedLoginAttempts = 3,
                LockoutMinutes = 15,
                EmergencyResetEmail = "MAMA@BEISPIEL.DE",
                EmergencyResetPassword = "NotfallPasswort99!"
            }
        };
        await service.ApplyEmergencyPasswordResetAsync();

        var afterReset = await service.AuthenticateAsync("mama@beispiel.de", "NotfallPasswort99!");
        Assert.True(afterReset.Succeeded);
        Assert.NotNull(afterReset.Principal);

        // User can change own password.
        var wrongChange = await service.ChangePasswordAsync(adminResult.User.Id, "wrong", "NeuPasswort123!");
        Assert.False(wrongChange.Succeeded);
        var okChange = await service.ChangePasswordAsync(adminResult.User.Id, "NotfallPasswort99!", "NeuPasswort123!");
        Assert.True(okChange.Succeeded);
        Assert.True((await service.AuthenticateAsync("mama@beispiel.de", "NeuPasswort123!")).Succeeded);
    }

    [Fact]
    public async Task LocalAuthService_RegistrationPolicy_InviteRedemption_And_AdminReset_Work()
    {
        using var fixture = new SqliteDbFixture();
        var authOptions = new SimpleOptionsMonitor<AuthOptions>(new AuthOptions
        {
            Mode = "Local",
            Local = new LocalAuthOptions
            {
                AllowRegistration = false,
                MinPasswordLength = 8,
                MaxFailedLoginAttempts = 3,
                LockoutMinutes = 15
            }
        });
        var service = CreateLocalAuthService(fixture, authOptions);
        var setup = await service.CreateInitialAdminAsync("mama@test.de", "Mama", "Familie Test", "Passwort123!");
        Assert.True(setup.Succeeded);

        // Registration without invite is blocked when AllowRegistration = false.
        var blockedReg = await service.RegisterAsync("papa@test.de", "Papa", "Passwort456!");
        Assert.False(blockedReg.Succeeded);

        // Create invite for household and register second parent via invite.
        Guid householdId;
        await using (var db = fixture.CreateContext())
        {
            householdId = (await db.Households.SingleAsync()).Id;
        }

        var inviteSvc = new HouseholdInviteService(
            fixture,
            Microsoft.Extensions.Options.Options.Create(new CloudOptions { PublicBaseUrl = "https://jukepi.example.com" }),
            NullLogger<HouseholdInviteService>.Instance);
        var invite = await inviteSvc.CreateInviteAsync(householdId, setup.User!.Id);

        var invitedReg = await service.RegisterAsync("papa@test.de", "Papa", "Passwort456!", invite.RawToken);
        Assert.True(invitedReg.Succeeded);
        Assert.NotNull(invitedReg.User);

        await using (var db = fixture.CreateContext())
        {
            var members = await db.HouseholdMembers
                .Where(m => m.HouseholdId == householdId)
                .ToListAsync();
            Assert.Equal(2, members.Count);
            Assert.Contains(members, m => m.UserId == invitedReg.User!.Id && m.Role == HouseholdRole.Member);
        }

        // Household Owner can reset member's password; Member cannot reset Owner's password.
        var forbiddenReset = await service.AdminResetPasswordAsync(invitedReg.User!.Id, setup.User.Id, "HackAttempt123!");
        Assert.False(forbiddenReset.Succeeded);

        var ownerReset = await service.AdminResetPasswordAsync(setup.User.Id, invitedReg.User.Id, "NeuesPapaPass123!");
        Assert.True(ownerReset.Succeeded);
        Assert.True((await service.AuthenticateAsync("papa@test.de", "NeuesPapaPass123!")).Succeeded);

        // Public registration works when AllowRegistration = true (provisions separate household).
        authOptions.CurrentValue = new AuthOptions
        {
            Mode = "Local",
            Local = new LocalAuthOptions { AllowRegistration = true, MinPasswordLength = 8 }
        };
        var openReg = await service.RegisterAsync("oma@test.de", "Oma", "OmaPasswort123!");
        Assert.True(openReg.Succeeded);

        await using (var db = fixture.CreateContext())
        {
            var omaHouseholdId = await db.HouseholdMembers
                .Where(m => m.UserId == openReg.User!.Id)
                .Select(m => m.HouseholdId)
                .SingleAsync();
            Assert.NotEqual(householdId, omaHouseholdId);
        }
    }

    [Fact]
    public async Task LocalAuthHttpFlow_Setup_Csrf_Login_Logout_And_TenantIsolation_WorkEndToEnd()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"jb-local-auth-{Guid.NewGuid():N}");
        var dbPath = Path.Combine(tempRoot, "auth.db");
        Directory.CreateDirectory(tempRoot);

        try
        {
            await using var factory = new LocalAuthWebFactory(tempRoot, $"Data Source={dbPath}", allowRegistration: true);
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false,
                HandleCookies = true
            });

            // 1. /account/login redirects to /setup when no users exist.
            var loginRedirect = await client.GetAsync("/account/login");
            Assert.Equal(HttpStatusCode.Redirect, loginRedirect.StatusCode);
            Assert.StartsWith("/setup", loginRedirect.Headers.Location?.ToString());

            // 2. POST /account/setup without CSRF token is rejected with 400.
            var csrfFail = await client.PostAsync("/account/setup", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["username"] = "admin@test.de",
                ["displayName"] = "Admin",
                ["householdName"] = "Haus A",
                ["password"] = "Geheim123!",
                ["confirmPassword"] = "Geheim123!"
            }));
            Assert.Equal(HttpStatusCode.BadRequest, csrfFail.StatusCode);

            // 3. GET /setup renders setup form (defaults to English without Accept-Language) with AntiforgeryToken; valid POST signs user in.
            var setupHtml = await client.GetStringAsync("/setup");
            Assert.Contains("Set up JukePI", setupHtml);
            var setupToken = ExtractAntiforgeryToken(setupHtml);

            var setupResp = await client.PostAsync("/account/setup", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = setupToken,
                ["returnUrl"] = "/",
                ["username"] = "admin@test.de",
                ["displayName"] = "Admin",
                ["householdName"] = "Haus A",
                ["password"] = "Geheim123!",
                ["confirmPassword"] = "Geheim123!"
            }));
            Assert.Equal(HttpStatusCode.Redirect, setupResp.StatusCode);
            Assert.Equal("/", setupResp.Headers.Location?.ToString());

            // Authenticated user can load / (200 OK).
            var homeResp = await client.GetAsync("/");
            Assert.Equal(HttpStatusCode.OK, homeResp.StatusCode);

            // Second POST /account/setup from an unauthenticated client cannot create another admin.
            using var unauthClient = factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false,
                HandleCookies = true
            });
            var secondLoginHtml = await unauthClient.GetStringAsync("/login");
            var secondCsrfToken = ExtractAntiforgeryToken(secondLoginHtml);
            var secondSetupResp = await unauthClient.PostAsync("/account/setup", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = secondCsrfToken,
                ["username"] = "hacker@test.de",
                ["displayName"] = "Hacker",
                ["householdName"] = "Haus X",
                ["password"] = "Geheim123!",
                ["confirmPassword"] = "Geheim123!"
            }));
            Assert.Equal(HttpStatusCode.Redirect, secondSetupResp.StatusCode);
            Assert.StartsWith("/setup?error=", secondSetupResp.Headers.Location?.ToString());

            // 4. Logout clears session cookie.
            var logoutResp = await client.GetAsync("/account/logout");
            Assert.Equal(HttpStatusCode.Redirect, logoutResp.StatusCode);
            Assert.Equal("/login", logoutResp.Headers.Location?.ToString());

            var afterLogoutHome = await client.GetAsync("/");
            Assert.Equal(HttpStatusCode.Redirect, afterLogoutHome.StatusCode);

            // 5. Login via /login form restores session.
            var loginHtml = await client.GetStringAsync("/login");
            Assert.Contains("Sign in", loginHtml);
            var loginToken = ExtractAntiforgeryToken(loginHtml);

            var loginPost = await client.PostAsync("/account/login", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = loginToken,
                ["returnUrl"] = "/",
                ["username"] = "admin@test.de",
                ["password"] = "Geheim123!"
            }));
            Assert.Equal(HttpStatusCode.Redirect, loginPost.StatusCode);
            Assert.Equal("/", loginPost.Headers.Location?.ToString());
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/")).StatusCode);

            // 6. Register a second independent local user and verify tenant isolation.
            using var clientB = factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false,
                HandleCookies = true
            });
            var regHtml = await clientB.GetStringAsync("/register");
            var regToken = ExtractAntiforgeryToken(regHtml);
            var regPost = await clientB.PostAsync("/account/register", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = regToken,
                ["username"] = "familyb@test.de",
                ["displayName"] = "Familie B",
                ["password"] = "Geheim456!",
                ["confirmPassword"] = "Geheim456!"
            }));
            Assert.Equal(HttpStatusCode.Redirect, regPost.StatusCode);

            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var households = await db.Households.OrderBy(h => h.CreatedAt).ToListAsync();
            Assert.Equal(2, households.Count);
            var deviceA = new Device { HouseholdId = households[0].Id, Name = "Box A", TokenHash = "local-iso-a" };
            db.Devices.Add(deviceA);
            await db.SaveChangesAsync();

            // Client B cannot access Household A's device cover/mascot endpoint.
            var crossTenantResp = await clientB.GetAsync($"/api/devices/{deviceA.Id}/mascots/idle_day");
            Assert.Equal(HttpStatusCode.NotFound, crossTenantResp.StatusCode);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(tempRoot))
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
            }
            catch
            {
                // Ignore temp cleanup errors.
            }
        }
    }

    private static string ExtractAntiforgeryToken(string html)
    {
        var match = AntiforgeryInputRegex().Match(html);
        Assert.True(match.Success, "Expected __RequestVerificationToken hidden input in HTML form.");
        return WebUtility.HtmlDecode(match.Groups[1].Value);
    }

    private static LocalAuthService CreateLocalAuthService(
        SqliteDbFixture fixture,
        IOptionsMonitor<AuthOptions> authOptions)
    {
        var storageOptions = new SimpleOptionsMonitor<StorageOptions>(new StorageOptions());
        var provisioning = new UserProvisioningService(
            fixture,
            Microsoft.Extensions.Options.Options.Create(storageOptions.CurrentValue),
            NullLogger<UserProvisioningService>.Instance);

        return new LocalAuthService(
            fixture,
            new PasswordHasher<LocalCredential>(),
            provisioning,
            authOptions,
            storageOptions,
            NullLogger<LocalAuthService>.Instance);
    }

    private sealed class SimpleOptionsMonitor<T>(T initialValue) : IOptionsMonitor<T>
    {
        public T CurrentValue { get; set; } = initialValue;
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class LocalAuthWebFactory(string tempRoot, string connectionString, bool allowRegistration)
        : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Production");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Database:Provider"] = "Sqlite",
                    ["Database:AutoMigrate"] = "true",
                    ["ConnectionStrings:Default"] = connectionString,
                    ["Auth:Mode"] = "Local",
                    ["Auth:Local:AllowRegistration"] = allowRegistration ? "true" : "false",
                    ["Storage:RootPath"] = Path.Combine(tempRoot, "storage"),
                    ["Storage:DataProtectionKeysPath"] = Path.Combine(tempRoot, "dpkeys")
                });
            });
        }
    }
}
