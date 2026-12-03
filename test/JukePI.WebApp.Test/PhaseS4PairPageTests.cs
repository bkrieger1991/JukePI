using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using JukePI.WebApp.Components.Pages;
using JukePI.WebApp.Data;
using JukePI.WebApp.Data.Entities;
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

public sealed class PhaseS4PairPageTests
{
    [Fact]
    public void BuildInstallCommand_FormatsExpectedOneLinerWithOptionalFlags()
    {
        var defaultCmd = Pair.BuildInstallCommand(
            "https://jukepi.home.tld/",
            "jb_prov_secret123",
            installPiper: false,
            autoReboot: true);
        Assert.Equal(
            "curl -fsSL https://jukepi.home.tld/api/setup/bootstrap.sh | bash -s -- --token jb_prov_secret123 --server https://jukepi.home.tld",
            defaultCmd);

        var customCmd = Pair.BuildInstallCommand(
            "https://jukepi.home.tld",
            "jb_prov_secret123",
            installPiper: true,
            autoReboot: false);
        Assert.Equal(
            "curl -fsSL https://jukepi.home.tld/api/setup/bootstrap.sh | bash -s -- --token jb_prov_secret123 --server https://jukepi.home.tld --with-piper --no-reboot",
            customCmd);

        var spotifyCmd = Pair.BuildInstallCommand(
            "https://jukepi.home.tld",
            "jb_prov_secret123",
            installPiper: false,
            autoReboot: true,
            installSpotify: true);
        Assert.Equal(
            "curl -fsSL https://jukepi.home.tld/api/setup/bootstrap.sh | bash -s -- --token jb_prov_secret123 --server https://jukepi.home.tld --with-spotify",
            spotifyCmd);
    }

    [Fact]
    public async Task PairPage_RendersBothTabsAndOpenTokensWhenBundleIsAvailable()
    {
        using var factory = new PairPageWebApplicationFactory(populateBundle: true);
        var sub = $"kc|s4-pair-{Guid.NewGuid():N}";

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var provisioning = scope.ServiceProvider.GetRequiredService<IProvisioningService>();

            var user = new User { AuthSubject = sub, Email = "pair-s4@test.de", DisplayName = "Mama S4" };
            var hh = new Household { Name = "Familie S4" };
            db.AddRange(user, hh);
            db.HouseholdMembers.Add(new HouseholdMember { Household = hh, User = user, Role = HouseholdRole.Owner });
            await db.SaveChangesAsync();

            var created = await provisioning.CreateTokenAsync(hh.Id, user.Id, "Kinderzimmer S4", true, true);
            Assert.True(created.Succeeded);
        }

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Test-User-Sub", sub);
        client.DefaultRequestHeaders.Add("X-Test-User-Name", "Mama S4");

        var resp = await client.GetAsync("/pair");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var html = WebUtility.HtmlDecode(await resp.Content.ReadAsStringAsync());
        Assert.Contains("Neue Box einrichten", html);
        Assert.Contains("Vorhandene Box koppeln (Code / QR)", html);
        Assert.Contains("Installations-Befehl erstellen", html);
        Assert.Contains("Sprachausgabe für Durchsagen mitinstallieren", html);
        Assert.Contains("Nach Einrichtung automatisch neu starten", html);
        Assert.Contains("Spotify-Unterstützung mitinstallieren (go-librespot)", html);
        Assert.Contains("Offene Installations-Befehle (1)", html);
        Assert.Contains("Kinderzimmer S4", html);
        Assert.DoesNotContain("ist auf diesem Server aktuell nicht verfügbar", html);
    }

    [Fact]
    public async Task PairPage_WithQueryCode_OpensSecondTabWithFormattedCode()
    {
        using var factory = new PairPageWebApplicationFactory(populateBundle: true);
        var sub = $"kc|s4-deeplink-{Guid.NewGuid():N}";

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Test-User-Sub", sub);
        client.DefaultRequestHeaders.Add("X-Test-User-Name", "Papa S4");

        var resp = await client.GetAsync("/pair?code=482917");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var html = WebUtility.HtmlDecode(await resp.Content.ReadAsStringAsync());
        Assert.Contains("Vorhandene Box koppeln (Code / QR)", html);
        Assert.Contains("6-stelliger Kopplungscode", html);
        Assert.Contains("482-917", html);
        Assert.Contains("JukePI jetzt koppeln", html);
    }

    [Fact]
    public async Task PairPage_WithoutBundle_ShowsUnavailableWarning()
    {
        using var factory = new PairPageWebApplicationFactory(populateBundle: false);
        var sub = $"kc|s4-nobundle-{Guid.NewGuid():N}";

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Test-User-Sub", sub);
        client.DefaultRequestHeaders.Add("X-Test-User-Name", "Dev S4");

        var resp = await client.GetAsync("/pair");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var html = WebUtility.HtmlDecode(await resp.Content.ReadAsStringAsync());
        Assert.Contains("Die automatische Einrichtung ist auf diesem Server aktuell nicht verfügbar", html);
    }

    private sealed class PairPageWebApplicationFactory : WebApplicationFactory<Program>
    {
        private readonly SqliteConnection _sqliteConnection;
        private readonly string _tempRootPath;
        private readonly string _bundleDir;

        public PairPageWebApplicationFactory(bool populateBundle)
        {
            _sqliteConnection = new SqliteConnection("DataSource=:memory:");
            _sqliteConnection.Open();
            _tempRootPath = Path.Combine(Path.GetTempPath(), $"jb-s4-test-{Guid.NewGuid():N}");
            _bundleDir = Path.Combine(_tempRootPath, "pi-bundle");
            Directory.CreateDirectory(_bundleDir);

            if (populateBundle)
            {
                var payload = Encoding.UTF8.GetBytes("s4-bundle-bytes");
                var sha = Convert.ToHexStringLower(SHA256.HashData(payload));
                File.WriteAllBytes(Path.Combine(_bundleDir, PiBundleProvider.BundleFileName), payload);
                File.WriteAllText(Path.Combine(_bundleDir, PiBundleProvider.Sha256FileName), sha + "\n");
                File.WriteAllText(
                    Path.Combine(_bundleDir, PiBundleProvider.ManifestFileName),
                    JsonSerializer.Serialize(new { version = "3.1.0", sha256 = sha, size_bytes = payload.Length }));
                File.WriteAllText(
                    Path.Combine(_bundleDir, PiBundleProvider.BootstrapFileName),
                    "#!/usr/bin/env bash\nset -euo pipefail\n");
            }
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Database:AutoMigrate"] = "false",
                    ["Cloud:PublicBaseUrl"] = "https://jukepi.example.com",
                    ["Auth:Mode"] = "Local",
                    ["Auth:Oidc:Authority"] = "",
                    ["Auth:Oidc:ClientId"] = "",
                    ["Auth:Oidc:ClientSecret"] = "",
                    ["Storage:RootPath"] = Path.Combine(_tempRootPath, "storage"),
                    ["Storage:DataProtectionKeysPath"] = Path.Combine(_tempRootPath, "dpkeys"),
                    ["Setup:BundleDirectory"] = _bundleDir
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
                    options.DefaultAuthenticateScheme = PairTestAuthHandler.SchemeName;
                    options.DefaultChallengeScheme = PairTestAuthHandler.SchemeName;
                    options.DefaultScheme = PairTestAuthHandler.SchemeName;
                }).AddScheme<AuthenticationSchemeOptions, PairTestAuthHandler>(PairTestAuthHandler.SchemeName, _ => { });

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

    private sealed class PairTestAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public const string SchemeName = "PairTestScheme";

        public PairTestAuthHandler(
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
                new Claim(ClaimTypes.Email, $"{name.ToLowerInvariant().Replace(' ', '.')}@test.local")
            };

            var identity = new ClaimsIdentity(claims, SchemeName);
            var principal = new ClaimsPrincipal(identity);
            var ticket = new AuthenticationTicket(principal, SchemeName);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }
}
