using System.Text.Json;
using System.Text.Json.Serialization;
using JoniBox.Cloud.Web.Options;
using JoniBox.Cloud.Web.Services;
using Microsoft.Extensions.Options;

namespace JoniBox.Cloud.Web.Endpoints;

public static class SetupEndpoints
{
    public const string BootstrapRateLimitPolicy = "setup-bootstrap";
    public const string DeviceSetupRateLimitPolicy = "device-setup";

    public static IEndpointRouteBuilder MapSetupEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/setup/bootstrap.sh", (
            HttpContext httpContext,
            IPiBundleProvider bundleProvider) =>
        {
            var script = bundleProvider.GetBootstrapScriptContent();
            if (script is null)
            {
                return Results.Json(
                    new ErrorResponse("bootstrap_unavailable", "Pi bootstrap script is not available on this server."),
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            httpContext.Response.Headers.CacheControl = "no-store";
            return Results.Text(script, "text/x-shellscript; charset=utf-8");
        })
        .AllowAnonymous()
        .RequireRateLimiting(BootstrapRateLimitPolicy);

        endpoints.MapPost("/api/setup/validate", async (
            HttpContext httpContext,
            IProvisioningService provisioningService,
            IPiBundleProvider bundleProvider,
            IOptions<CloudOptions> cloudOptions,
            CancellationToken ct) =>
        {
            var token = ExtractBearerToken(httpContext.Request);
            if (string.IsNullOrEmpty(token) || !token.StartsWith(ProvisioningService.TokenPrefix, StringComparison.Ordinal))
            {
                return Results.Json(
                    new ErrorResponse("invalid_or_expired_token", "Provisioning token is missing, invalid, expired, revoked, or already used."),
                    statusCode: StatusCodes.Status401Unauthorized);
            }

            var validation = await provisioningService.ValidateTokenAsync(token, ct);
            if (!validation.IsValid)
            {
                return Results.Json(
                    new ErrorResponse(validation.ErrorCode ?? "invalid_or_expired_token", "Provisioning token is invalid, expired, revoked, or already used."),
                    statusCode: StatusCodes.Status401Unauthorized);
            }

            var bundle = bundleProvider.GetBundleInfo();
            if (bundle is null)
            {
                return Results.Json(
                    new ErrorResponse("bundle_unavailable", "Pi application bundle is not available on this server."),
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            var serverUrl = ResolveServerUrl(cloudOptions.Value, httpContext.Request);

            return Results.Ok(new ValidateResponse(
                Valid: true,
                DeviceName: validation.DeviceName!,
                HouseholdName: validation.HouseholdName!,
                ServerUrl: serverUrl,
                ExpiresAt: validation.ExpiresAt!.Value,
                BundleAvailable: true,
                BundleVersion: bundle.Version,
                BundleSha256: bundle.Sha256,
                BundleSizeBytes: bundle.SizeBytes));
        })
        .AllowAnonymous()
        .RequireRateLimiting(DeviceSetupRateLimitPolicy);

        endpoints.MapGet("/api/setup/bundle.tar.gz", async (
            HttpContext httpContext,
            IProvisioningService provisioningService,
            IPiBundleProvider bundleProvider,
            CancellationToken ct) =>
        {
            var token = ExtractBearerToken(httpContext.Request);
            if (string.IsNullOrEmpty(token) || !await provisioningService.IsAuthorizedForBundleAsync(token, ct))
            {
                return Results.Json(
                    new ErrorResponse("unauthorized", "A valid provisioning or device bearer token is required."),
                    statusCode: StatusCodes.Status401Unauthorized);
            }

            var bundle = bundleProvider.GetBundleInfo();
            if (bundle is null || !File.Exists(bundle.BundlePath))
            {
                return Results.Json(
                    new ErrorResponse("bundle_unavailable", "Pi application bundle is not available on this server."),
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            httpContext.Response.Headers["X-Bundle-Sha256"] = bundle.Sha256;
            httpContext.Response.Headers["X-Bundle-Version"] = bundle.Version;
            httpContext.Response.Headers.CacheControl = "no-store";

            return Results.File(
                bundle.BundlePath,
                contentType: "application/gzip",
                fileDownloadName: PiBundleProvider.BundleFileName,
                enableRangeProcessing: true);
        })
        .AllowAnonymous()
        .RequireRateLimiting(DeviceSetupRateLimitPolicy);

        endpoints.MapGet("/api/setup/bundle.sha256", async (
            HttpContext httpContext,
            IProvisioningService provisioningService,
            IPiBundleProvider bundleProvider,
            CancellationToken ct) =>
        {
            var token = ExtractBearerToken(httpContext.Request);
            if (string.IsNullOrEmpty(token) || !await provisioningService.IsAuthorizedForBundleAsync(token, ct))
            {
                return Results.Json(
                    new ErrorResponse("unauthorized", "A valid provisioning or device bearer token is required."),
                    statusCode: StatusCodes.Status401Unauthorized);
            }

            var bundle = bundleProvider.GetBundleInfo();
            if (bundle is null)
            {
                return Results.Json(
                    new ErrorResponse("bundle_unavailable", "Pi application bundle is not available on this server."),
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            httpContext.Response.Headers.CacheControl = "no-store";
            return Results.Text(bundle.Sha256 + "\n", "text/plain; charset=utf-8");
        })
        .AllowAnonymous()
        .RequireRateLimiting(DeviceSetupRateLimitPolicy);

        endpoints.MapPost("/api/setup/claim", async (
            HttpContext httpContext,
            IProvisioningService provisioningService,
            IOptions<CloudOptions> cloudOptions,
            CancellationToken ct) =>
        {
            var token = ExtractBearerToken(httpContext.Request);
            if (string.IsNullOrEmpty(token) || !token.StartsWith(ProvisioningService.TokenPrefix, StringComparison.Ordinal))
            {
                return Results.Json(
                    new ErrorResponse("invalid_or_expired_token", "Provisioning token is missing, invalid, expired, revoked, or already used."),
                    statusCode: StatusCodes.Status401Unauthorized);
            }

            ClaimRequest? request;
            try
            {
                request = await httpContext.Request.ReadFromJsonAsync<ClaimRequest>(cancellationToken: ct);
            }
            catch (JsonException)
            {
                return Results.BadRequest(new ErrorResponse("invalid_payload", "Request body must be valid JSON."));
            }

            if (request is null || string.IsNullOrWhiteSpace(request.HardwareId))
            {
                return Results.BadRequest(new ErrorResponse("hardware_id_required", "hardware_id is required."));
            }

            var result = await provisioningService.ClaimTokenAsync(
                token,
                request.HardwareId,
                request.SoftwareVersion ?? string.Empty,
                ct);

            if (!result.Succeeded)
            {
                if (string.Equals(result.ErrorCode, "invalid_hardware_id", StringComparison.Ordinal))
                {
                    return Results.BadRequest(new ErrorResponse("hardware_id_required", "hardware_id is required."));
                }

                return Results.Json(
                    new ErrorResponse(result.ErrorCode ?? "invalid_or_expired_token", "Provisioning token is invalid, expired, revoked, or already used."),
                    statusCode: StatusCodes.Status401Unauthorized);
            }

            var serverUrl = string.IsNullOrWhiteSpace(result.ServerUrl)
                ? ResolveServerUrl(cloudOptions.Value, httpContext.Request)
                : result.ServerUrl;

            return Results.Ok(new ClaimResponse(
                DeviceId: result.DeviceId!.Value,
                DeviceName: result.DeviceName!,
                DeviceToken: result.DeviceToken!,
                ServerUrl: serverUrl));
        })
        .AllowAnonymous()
        .RequireRateLimiting(DeviceSetupRateLimitPolicy);

        return endpoints;
    }

    private static string? ExtractBearerToken(HttpRequest request)
    {
        if (!request.Headers.TryGetValue("Authorization", out var headerValues))
        {
            return null;
        }

        var header = headerValues.ToString().Trim();
        const string prefix = "Bearer ";
        if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var token = header[prefix.Length..].Trim();
        return string.IsNullOrEmpty(token) ? null : token;
    }

    private static string ResolveServerUrl(CloudOptions cloudOptions, HttpRequest request)
    {
        var configured = (cloudOptions.PublicBaseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (!string.IsNullOrEmpty(configured))
        {
            return configured;
        }

        return $"{request.Scheme}://{request.Host}".TrimEnd('/');
    }

    private sealed record ErrorResponse(
        [property: JsonPropertyName("error")] string Error,
        [property: JsonPropertyName("message")] string Message);

    private sealed record ValidateResponse(
        [property: JsonPropertyName("valid")] bool Valid,
        [property: JsonPropertyName("device_name")] string DeviceName,
        [property: JsonPropertyName("household_name")] string HouseholdName,
        [property: JsonPropertyName("server_url")] string ServerUrl,
        [property: JsonPropertyName("expires_at")] DateTimeOffset ExpiresAt,
        [property: JsonPropertyName("bundle_available")] bool BundleAvailable,
        [property: JsonPropertyName("bundle_version")] string BundleVersion,
        [property: JsonPropertyName("bundle_sha256")] string BundleSha256,
        [property: JsonPropertyName("bundle_size_bytes")] long BundleSizeBytes);

    private sealed record ClaimRequest(
        [property: JsonPropertyName("hardware_id")] string? HardwareId,
        [property: JsonPropertyName("software_version")] string? SoftwareVersion);

    private sealed record ClaimResponse(
        [property: JsonPropertyName("device_id")] Guid DeviceId,
        [property: JsonPropertyName("device_name")] string DeviceName,
        [property: JsonPropertyName("device_token")] string DeviceToken,
        [property: JsonPropertyName("server_url")] string ServerUrl);
}
