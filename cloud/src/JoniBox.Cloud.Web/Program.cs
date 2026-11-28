using System.Threading.RateLimiting;
using JoniBox.Cloud.Web.Auth;
using JoniBox.Cloud.Web.Components;
using JoniBox.Cloud.Web.Data;
using JoniBox.Cloud.Web.Endpoints;
using JoniBox.Cloud.Web.Media;
using JoniBox.Cloud.Web.Options;
using JoniBox.Cloud.Web.Realtime;
using JoniBox.Cloud.Web.Services;
using JoniBox.Cloud.Web.Workers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Logging;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using MudBlazor.Services;

var builder = WebApplication.CreateBuilder(args);

if (builder.Environment.IsDevelopment())
{
    IdentityModelEventSource.ShowPII = true;
}

builder.Services.Configure<CloudOptions>(builder.Configuration.GetSection(CloudOptions.SectionName));
builder.Services.Configure<DatabaseOptions>(builder.Configuration.GetSection(DatabaseOptions.SectionName));
builder.Services.Configure<KeycloakOptions>(builder.Configuration.GetSection(KeycloakOptions.SectionName));
builder.Services.Configure<StorageOptions>(builder.Configuration.GetSection(StorageOptions.SectionName));
builder.Services.Configure<MediaOptions>(builder.Configuration.GetSection(MediaOptions.SectionName));
builder.Services.Configure<SetupOptions>(builder.Configuration.GetSection(SetupOptions.SectionName));

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});

var storageOptions = builder.Configuration.GetSection(StorageOptions.SectionName).Get<StorageOptions>() ?? new StorageOptions();
var dpKeysPath = string.IsNullOrWhiteSpace(storageOptions.DataProtectionKeysPath)
    ? Path.Combine(AppContext.BaseDirectory, "dpkeys")
    : storageOptions.DataProtectionKeysPath;

try
{
    Directory.CreateDirectory(dpKeysPath);
    builder.Services.AddDataProtection()
        .SetApplicationName("JoniBox.Cloud")
        .PersistKeysToFileSystem(new DirectoryInfo(dpKeysPath));
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
{
    var fallbackPath = Path.Combine(Path.GetTempPath(), "jonibox-dpkeys");
    Directory.CreateDirectory(fallbackPath);
    builder.Services.AddDataProtection()
        .SetApplicationName("JoniBox.Cloud")
        .PersistKeysToFileSystem(new DirectoryInfo(fallbackPath));
}

var connectionString = builder.Configuration.GetConnectionString("Default")
    ?? "Host=localhost;Port=5432;Database=jonibox;Username=jonibox;Password=changeme";

builder.Services.AddDbContextFactory<AppDbContext>(options =>
    options.UseNpgsql(connectionString));
builder.Services.AddScoped(sp =>
    sp.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext());

builder.Services.AddHttpContextAccessor();
builder.Services.AddHttpClient();
builder.Services.AddHttpClient(RadioBrowserProvider.HttpClientName);
builder.Services.AddHttpClient(CoverLookupService.HttpClientName);
builder.Services.AddSingleton<IDeviceEventBus, DeviceEventBus>();
builder.Services.AddSingleton<IDeviceConnectionManager, DeviceConnectionManager>();
builder.Services.AddSingleton<DeviceWebSocketHandler>();
builder.Services.AddSingleton<IPiBundleProvider, PiBundleProvider>();
builder.Services.AddScoped<IUserProvisioningService, UserProvisioningService>();
builder.Services.AddScoped<IHouseholdContext, HouseholdContext>();
builder.Services.AddScoped<IHouseholdInviteService, HouseholdInviteService>();
builder.Services.AddScoped<IQuotaService, QuotaService>();
builder.Services.AddScoped<IPairingService, PairingService>();
builder.Services.AddScoped<IProvisioningService, ProvisioningService>();
builder.Services.AddScoped<ICompanionTokenService, CompanionTokenService>();
builder.Services.AddScoped<ISyncQueueService, SyncQueueService>();
builder.Services.AddScoped<IDeviceCommandService, DeviceCommandService>();
builder.Services.AddScoped<IAlarmService, AlarmService>();
builder.Services.AddScoped<IAnnouncementService, AnnouncementService>();
builder.Services.AddScoped<ILibraryService, LibraryService>();
builder.Services.AddScoped<IDeviceMediaImportService, DeviceMediaImportService>();
builder.Services.AddScoped<IDeviceOtaService, DeviceOtaService>();
builder.Services.AddScoped<IDeviceMascotService, DeviceMascotService>();
builder.Services.AddScoped<IBackupService, BackupService>();
builder.Services.AddScoped<IRadioBrowserProvider, RadioBrowserProvider>();
builder.Services.AddScoped<ICoverLookupService, CoverLookupService>();
builder.Services.AddScoped<IReplayGainService, ReplayGainService>();
builder.Services.AddScoped<IUploadInspectService, UploadInspectService>();
builder.Services.AddScoped<IMediaPackagerService, MediaPackagerService>();
builder.Services.AddSingleton<IStorageCleanupService, StorageCleanupService>();
builder.Services.AddHostedService<StorageCleanupWorker>();

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy(DevicePairingEndpoints.PairingRateLimitPolicy, httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 60,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
    options.AddPolicy(SetupEndpoints.BootstrapRateLimitPolicy, httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 30,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
    options.AddPolicy(SetupEndpoints.DeviceSetupRateLimitPolicy, httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 20,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
});

var keycloakOptions = builder.Configuration.GetSection(KeycloakOptions.SectionName).Get<KeycloakOptions>() ?? new KeycloakOptions();
var authBuilder = builder.Services.AddAuthentication(options =>
{
    options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
    options.DefaultAuthenticateScheme = CookieAuthenticationDefaults.AuthenticationScheme;
    options.DefaultSignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = keycloakOptions.IsConfigured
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

if (keycloakOptions.IsConfigured)
{
    authBuilder.AddOpenIdConnect(OpenIdConnectDefaults.AuthenticationScheme, options =>
    {
        options.Authority = keycloakOptions.Authority.TrimEnd('/');
        if (!string.IsNullOrWhiteSpace(keycloakOptions.MetadataAddress))
        {
            options.MetadataAddress = keycloakOptions.MetadataAddress.Trim();
        }

        options.ClientId = keycloakOptions.ClientId;
        if (!string.IsNullOrWhiteSpace(keycloakOptions.ClientSecret))
        {
            options.ClientSecret = keycloakOptions.ClientSecret;
        }

        options.ResponseType = OpenIdConnectResponseType.Code;
        options.UsePkce = true;
        options.RequireHttpsMetadata = keycloakOptions.RequireHttpsMetadata;
        options.SaveTokens = true;
        options.GetClaimsFromUserInfoEndpoint = true;
        options.MapInboundClaims = false;
        options.CallbackPath = "/signin-oidc";
        options.SignedOutCallbackPath = "/signout-callback-oidc";
        options.SignedOutRedirectUri = "/";

        options.Scope.Clear();
        options.Scope.Add("openid");
        options.Scope.Add("profile");
        options.Scope.Add("email");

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

                var provisioning = context.HttpContext.RequestServices.GetRequiredService<IUserProvisioningService>();
                context.Request.Cookies.TryGetValue(AuthEndpoints.PendingInviteCookieName, out var pendingInviteToken);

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

builder.Services.AddAuthorization();
builder.Services.AddCascadingAuthenticationState();

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.AddMudServices();

var app = builder.Build();

var databaseOptions = builder.Configuration.GetSection(DatabaseOptions.SectionName).Get<DatabaseOptions>() ?? new DatabaseOptions();
if (databaseOptions.AutoMigrate)
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    if (db.Database.IsNpgsql())
    {
        await db.Database.MigrateAsync();
    }
}

app.UseForwardedHeaders();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseStaticFiles();
app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(20)
});
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapAuthEndpoints();
app.MapDeviceGatewayEndpoints();
app.MapSetupEndpoints();
app.MapDeviceSyncEndpoints();
app.MapDeviceImportEndpoints();
app.MapAnnouncementEndpoints();
app.MapMediaEndpoints();
app.MapDeviceMascotEndpoints();
app.MapUploadEndpoints();
app.MapImporterEndpoints();
app.MapBackupEndpoints();
app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();

public partial class Program
{
}
