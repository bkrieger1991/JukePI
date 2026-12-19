using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using JukePI.WebApp.Data;
using JukePI.WebApp.Endpoints;
using JukePI.WebApp.Options;
using JukePI.WebApp.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JukePI.WebApp.Test;

public sealed class WebAppIntegrationTests : IClassFixture<WebAppIntegrationTests.TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;

    public WebAppIntegrationTests(TestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task HealthAndPwaAssets_ReturnSuccessAnonymously()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var health = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        var manifest = await client.GetAsync("/manifest.webmanifest");
        Assert.Equal(HttpStatusCode.OK, manifest.StatusCode);
        var manifestBody = await manifest.Content.ReadAsStringAsync();
        Assert.Contains("JukePI", manifestBody);

        var sw = await client.GetAsync("/sw.js");
        Assert.Equal(HttpStatusCode.OK, sw.StatusCode);
        var swBody = await sw.Content.ReadAsStringAsync();
        Assert.Contains("/_blazor", swBody);
        Assert.Contains("/offline.html", swBody);

        var offline = await client.GetAsync("/offline.html");
        Assert.Equal(HttpStatusCode.OK, offline.StatusCode);
        var offlineBody = await offline.Content.ReadAsStringAsync();
        Assert.Contains("Du bist momentan offline", offlineBody);
    }

    [Fact]
    public async Task HomePage_Unauthenticated_TriggersAuthenticationChallenge()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var response = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task AccountLogin_WhenOidcUnconfigured_ReturnsGermanServiceUnavailableProblem()
    {
        using var oidcFactory = _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Auth:Mode"] = "Oidc",
                    ["Auth:Oidc:Authority"] = "",
                    ["Auth:Oidc:ClientId"] = "",
                    ["Auth:Oidc:ClientSecret"] = ""
                });
            });
        });
        using var client = oidcFactory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var response = await client.GetAsync("/account/login");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("Anmeldung nicht konfiguriert", body);
        Assert.Contains("OIDC", body);
    }

    [Fact]
    public async Task HomePage_Authenticated_RendersMudBlazorShellAndProvisions5GiBHousehold()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Test-User-Sub", "kc|integration-parent");
        client.DefaultRequestHeaders.Add("X-Test-User-Name", "Laura");

        var response = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();

        Assert.Contains("Übersicht", html);
        Assert.Contains("Upload &amp; Radio", html);
        Assert.Contains("Mediathek", html);
        Assert.Contains("Durchsagen", html);
        Assert.Contains("Wecker", html);
        Assert.Contains("Einstellungen", html);
        Assert.Contains("5,00 GB", html);
        Assert.Contains("https://github.com/bkrieger1991/JukePI", html);
        Assert.Contains("JukePI by bkrieger1991", html);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = await db.Users
            .Include(u => u.HouseholdMemberships)
            .ThenInclude(m => m.Household)
            .FirstOrDefaultAsync(u => u.AuthSubject == "kc|integration-parent");

        Assert.NotNull(user);
        Assert.Single(user.HouseholdMemberships);
        Assert.Equal(StorageOptions.DefaultQuota5GiB, user.HouseholdMemberships.First().Household.StorageQuotaBytes);
    }

    [Fact]
    public async Task InvitePage_RendersHouseholdNameForValidInvite()
    {
        string rawToken;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var inviteService = scope.ServiceProvider.GetRequiredService<IHouseholdInviteService>();

            var ownerUser = new Data.Entities.User
            {
                AuthSubject = "kc|invite-owner",
                Email = "owner@test.de",
                DisplayName = "Elternteil 1"
            };
            var household = new Data.Entities.Household { Name = "Familie Sonnenschein" };
            db.Users.Add(ownerUser);
            db.Households.Add(household);
            db.HouseholdMembers.Add(new Data.Entities.HouseholdMember
            {
                Household = household,
                User = ownerUser,
                Role = Data.Entities.HouseholdRole.Owner
            });
            await db.SaveChangesAsync();

            var created = await inviteService.CreateInviteAsync(household.Id, ownerUser.Id);
            rawToken = created.RawToken;
        }

        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var response = await client.GetAsync($"/invite/{rawToken}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("Familie Sonnenschein", html);
        Assert.Contains("Sign in", html);
        Assert.Contains("components-reconnect-modal", html);
    }

    [Theory]
    [InlineData(null, "/")]
    [InlineData("", "/")]
    [InlineData("/settings", "/settings")]
    [InlineData("/invite/abc123", "/invite/abc123")]
    [InlineData("//evil.example/phish", "/")]
    [InlineData("https://evil.example/phish", "/")]
    [InlineData("/\\evil.example", "/")]
    public void SanitizeReturnUrl_PreventsOpenRedirects(string? input, string expected)
    {
        Assert.Equal(expected, AuthEndpoints.SanitizeReturnUrl(input));
    }

    [Fact]
    public async Task LanguageSwitch_TranslatesMainAndSettingsPagesToEnglish()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Test-User-Sub", "kc|lang-switch-user");
        client.DefaultRequestHeaders.Add("X-Test-User-Name", "Alex");

        // Initial visit provisions user & household (legacy default: de)
        var initial = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, initial.StatusCode);
        var deHtml = await initial.Content.ReadAsStringAsync();
        Assert.Contains("lang=\"de\"", deHtml);
        Assert.Contains("Übersicht", deHtml);
        Assert.Contains("Noch keine JukePI gekoppelt", deHtml);

        // Switch language to English via /account/set-language
        var switchResp = await client.GetAsync("/account/set-language?lang=en&returnUrl=/");
        Assert.Equal(HttpStatusCode.Redirect, switchResp.StatusCode);

        // Verify Dashboard renders in English
        var enDash = await (await client.GetAsync("/")).Content.ReadAsStringAsync();
        Assert.Contains("lang=\"en\"", enDash);
        Assert.Contains("Dashboard", enDash);
        Assert.Contains("No JukePI box paired yet", enDash);
        Assert.DoesNotContain("Noch keine JukePI gekoppelt", enDash);

        // Verify Library, Upload, Alarms, Announce render in English
        var enLibrary = await (await client.GetAsync("/library")).Content.ReadAsStringAsync();
        Assert.Contains("Your library is empty", enLibrary);
        Assert.DoesNotContain("Deine Mediathek ist noch leer", enLibrary);

        var enUpload = await (await client.GetAsync("/upload")).Content.ReadAsStringAsync();
        Assert.Contains("Drag folder or audio files here", enUpload);
        Assert.DoesNotContain("Ordner oder Audiodateien hierher ziehen", enUpload);

        var enAlarms = await (await client.GetAsync("/alarms")).Content.ReadAsStringAsync();
        Assert.Contains("Schedule gentle wake-up alarms", enAlarms);
        Assert.DoesNotContain("Noch keine JukePI gekoppelt", enAlarms);

        var enAnnounce = await (await client.GetAsync("/announce")).Content.ReadAsStringAsync();
        Assert.Contains("No JukePI selected", enAnnounce);
        Assert.DoesNotContain("Keine JukePI ausgewählt", enAnnounce);

        // Verify Settings pages render in English
        var enHousehold = await (await client.GetAsync("/settings/household")).Content.ReadAsStringAsync();
        Assert.Contains("Household &amp; Members", enHousehold);
        Assert.Contains("My Personal Preferences", enHousehold);
        Assert.DoesNotContain("Zweites Elternteil einladen", enHousehold);

        var enBackup = await (await client.GetAsync("/settings/backup")).Content.ReadAsStringAsync();
        Assert.Contains("Export Backup", enBackup);
        Assert.Contains("Restore Backup", enBackup);
        Assert.DoesNotContain("Backup exportieren", enBackup);

        var enImporter = await (await client.GetAsync("/settings/importer")).Content.ReadAsStringAsync();
        Assert.Contains("Connect Custom Importer", enImporter);
        Assert.Contains("API Documentation for Custom Music Importers", enImporter);
        Assert.DoesNotContain("Eigenen Importer verbinden", enImporter);
    }

    public sealed class TestWebApplicationFactory : WebApplicationFactory<Program>
    {
        private readonly SqliteConnection _sqliteConnection;
        private readonly string _tempRootPath;

        public string StorageRootPath => _tempRootPath;

        public TestWebApplicationFactory()
        {
            _sqliteConnection = new SqliteConnection("DataSource=:memory:");
            _sqliteConnection.Open();
            _tempRootPath = Path.Combine(Path.GetTempPath(), $"jb-test-storage-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempRootPath);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Database:AutoMigrate"] = "false",
                    ["Auth:Mode"] = "Local",
                    ["Auth:Oidc:Authority"] = "",
                    ["Auth:Oidc:ClientId"] = "",
                    ["Auth:Oidc:ClientSecret"] = "",
                    ["Storage:RootPath"] = _tempRootPath,
                    ["Storage:DataProtectionKeysPath"] = Path.Combine(_tempRootPath, "dpkeys")
                });
            });

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<AppDbContext>>();
                services.RemoveAll<IDbContextOptionsConfiguration<AppDbContext>>();
                services.RemoveAll<IDbContextFactory<AppDbContext>>();
                services.RemoveAll<AppDbContext>();

                services.AddDbContextFactory<AppDbContext>(options =>
                    options.UseSqlite(_sqliteConnection));
                services.AddScoped(sp =>
                    sp.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext());

                services.AddAuthentication(options =>
                {
                    options.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                    options.DefaultChallengeScheme = TestAuthHandler.SchemeName;
                    options.DefaultScheme = TestAuthHandler.SchemeName;
                }).AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });

                using var sp = services.BuildServiceProvider();
                using var scope = sp.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.Database.EnsureCreated();
            });
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                _sqliteConnection.Dispose();
                try
                {
                    if (Directory.Exists(_tempRootPath))
                    {
                        Directory.Delete(_tempRootPath, recursive: true);
                    }
                }
                catch
                {
                    // Ignore temp directory cleanup errors on test shutdown.
                }
            }
        }
    }

    private sealed class TestAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public const string SchemeName = "TestScheme";

        public TestAuthHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder)
            : base(options, logger, encoder)
        {
        }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-User-Sub", out var subValues) ||
                string.IsNullOrWhiteSpace(subValues.ToString()))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var sub = subValues.ToString();
            var name = Request.Headers.TryGetValue("X-Test-User-Name", out var nameValues)
                ? nameValues.ToString()
                : "TestUser";

            var claims = new[]
            {
                new Claim("sub", sub),
                new Claim("name", name),
                new Claim(ClaimTypes.Email, $"{name.ToLowerInvariant()}@test.local")
            };

            var identity = new ClaimsIdentity(claims, SchemeName);
            var principal = new ClaimsPrincipal(identity);
            var ticket = new AuthenticationTicket(principal, SchemeName);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }
}
