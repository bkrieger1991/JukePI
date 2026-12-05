using System.Text.Encodings.Web;
using System.Text.Unicode;
using System.Threading.RateLimiting;
using JukePI.Shared.Localization;
using JukePI.WebApp.Auth;
using JukePI.WebApp.Components;
using JukePI.WebApp.Data;
using JukePI.WebApp.Endpoints;
using JukePI.WebApp.Localization;
using JukePI.WebApp.Media;
using JukePI.WebApp.Options;
using JukePI.WebApp.Realtime;
using JukePI.WebApp.Services;
using JukePI.WebApp.Workers;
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
using MudBlazor;
using MudBlazor.Services;

var builder = WebApplication.CreateBuilder(args);

if (builder.Environment.IsDevelopment())
{
    IdentityModelEventSource.ShowPII = true;
}

builder.Services.Configure<CloudOptions>(builder.Configuration.GetSection(CloudOptions.SectionName));
builder.Services.Configure<DatabaseOptions>(builder.Configuration.GetSection(DatabaseOptions.SectionName));
builder.Services.Configure<StorageOptions>(builder.Configuration.GetSection(StorageOptions.SectionName));
builder.Services.Configure<MediaOptions>(builder.Configuration.GetSection(MediaOptions.SectionName));
builder.Services.Configure<SetupOptions>(builder.Configuration.GetSection(SetupOptions.SectionName));
builder.Services.Configure<SpotifyOptions>(builder.Configuration.GetSection(SpotifyOptions.SectionName));

builder.Services.Configure<Microsoft.Extensions.WebEncoders.WebEncoderOptions>(options =>
{
    options.TextEncoderSettings = new TextEncoderSettings(UnicodeRanges.BasicLatin, UnicodeRanges.Latin1Supplement);
});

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
        .SetApplicationName("JukePI.Cloud")
        .PersistKeysToFileSystem(new DirectoryInfo(dpKeysPath));
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
{
    var fallbackPath = Path.Combine(Path.GetTempPath(), "jukepi-dpkeys");
    Directory.CreateDirectory(fallbackPath);
    builder.Services.AddDataProtection()
        .SetApplicationName("JukePI.Cloud")
        .PersistKeysToFileSystem(new DirectoryInfo(fallbackPath));
}

builder.Services.AddJukePiDatabase(builder.Configuration);

builder.Services.AddHttpContextAccessor();
builder.Services.AddHttpClient();
builder.Services.AddHttpClient(RadioBrowserProvider.HttpClientName);
builder.Services.AddHttpClient(CoverLookupService.HttpClientName);
builder.Services.AddHttpClient(SpotifyMetadataService.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(10));
builder.Services.AddSingleton<IDeviceEventBus, DeviceEventBus>();
builder.Services.AddSingleton<IDeviceConnectionManager, DeviceConnectionManager>();
builder.Services.AddSingleton<DeviceWebSocketHandler>();
builder.Services.AddSingleton<IPiBundleProvider, PiBundleProvider>();
builder.Services.AddScoped<WebAppLocalizer>();
builder.Services.AddScoped<ILocalizer>(sp => sp.GetRequiredService<WebAppLocalizer>());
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
builder.Services.AddScoped<IDeviceBackgroundService, DeviceBackgroundService>();
builder.Services.AddScoped<IBackupService, BackupService>();
builder.Services.AddScoped<IRadioBrowserProvider, RadioBrowserProvider>();
builder.Services.AddScoped<ISpotifyMetadataService, SpotifyMetadataService>();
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
    options.AddPolicy(AuthEndpoints.AuthLoginRateLimitPolicy, httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
});

builder.Services.AddJukePiAuthentication(builder.Configuration);

builder.Services.AddAuthorization();
builder.Services.AddCascadingAuthenticationState();

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.AddMudServices();
builder.Services.AddScoped<MudLocalizer, JukePiMudLocalizer>();

var app = builder.Build();

await app.Services.ApplyDatabaseMigrationsAsync(builder.Configuration);
await app.Services.ApplyEmergencyPasswordResetAsync();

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
app.Use(async (context, next) =>
{
    if (context.User.Identity?.IsAuthenticated == true &&
        !context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase) &&
        !context.Request.Path.StartsWithSegments("/ws", StringComparison.OrdinalIgnoreCase))
    {
        var householdContext = context.RequestServices.GetRequiredService<IHouseholdContext>();
        await householdContext.ResolveAsync(context.RequestAborted);
    }

    var localizer = context.RequestServices.GetRequiredService<WebAppLocalizer>();
    localizer.SyncCurrentCulture();
    await next();
});
app.UseAuthorization();
app.UseAntiforgery();

app.MapAuthEndpoints();
app.MapDeviceGatewayEndpoints();
app.MapSetupEndpoints();
app.MapDeviceSyncEndpoints();
app.MapDeviceImportEndpoints();
app.MapAnnouncementEndpoints();
app.MapMediaEndpoints();
app.MapDeviceBackgroundEndpoints();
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
