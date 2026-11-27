using System.Text.Json.Serialization;
using JoniBox.Cloud.Web.Auth;
using JoniBox.Cloud.Web.Realtime;
using JoniBox.Cloud.Web.Services;

namespace JoniBox.Cloud.Web.Endpoints;

public static class DevicePairingEndpoints
{
    public const string PairingRateLimitPolicy = "device-pairing";

    public static IEndpointRouteBuilder MapDeviceGatewayEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/device/pairing/init", async (
            PairingInitRequest request,
            IPairingService pairingService,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.HardwareId))
            {
                return Results.BadRequest(new { error = "hardware_id is required" });
            }

            var result = await pairingService.InitPairingAsync(
                request.HardwareId,
                request.SoftwareVersion ?? string.Empty,
                cancellationToken);

            return Results.Ok(new PairingInitResponse(
                result.PairingId,
                result.FormattedCode,
                result.PollSecret,
                result.ExpiresInSeconds,
                result.VerifyUrl));
        })
        .AllowAnonymous()
        .RequireRateLimiting(PairingRateLimitPolicy);

        endpoints.MapPost("/api/device/pairing/poll", async (
            PairingPollRequest request,
            IPairingService pairingService,
            CancellationToken cancellationToken) =>
        {
            if (request.PairingId == Guid.Empty || string.IsNullOrWhiteSpace(request.PollSecret))
            {
                return Results.BadRequest(new { error = "pairing_id and poll_secret are required" });
            }

            var result = await pairingService.PollPairingAsync(
                request.PairingId,
                request.PollSecret,
                cancellationToken);

            return result.Status switch
            {
                PairingPollStatus.Unauthorized => Results.Unauthorized(),
                PairingPollStatus.Pending => Results.Ok(new PairingPollPendingResponse("pending")),
                PairingPollStatus.Expired => Results.Ok(new PairingPollPendingResponse("expired")),
                PairingPollStatus.Approved => Results.Ok(new PairingPollApprovedResponse(
                    "approved",
                    result.DeviceId!.Value,
                    result.DeviceToken!)),
                _ => Results.Ok(new PairingPollPendingResponse("expired"))
            };
        })
        .AllowAnonymous()
        .RequireRateLimiting(PairingRateLimitPolicy);

        endpoints.Map("/ws/device", async (
            HttpContext httpContext,
            DeviceWebSocketHandler handler) =>
        {
            await handler.HandleAsync(httpContext);
        })
        .RequireAuthorization(policy =>
        {
            policy.AddAuthenticationSchemes(DeviceAuthClaims.SchemeName);
            policy.RequireAuthenticatedUser();
        });

        return endpoints;
    }

    private sealed record PairingInitRequest(
        [property: JsonPropertyName("hardware_id")] string HardwareId,
        [property: JsonPropertyName("software_version")] string? SoftwareVersion);

    private sealed record PairingInitResponse(
        [property: JsonPropertyName("pairing_id")] Guid PairingId,
        [property: JsonPropertyName("code")] string Code,
        [property: JsonPropertyName("poll_secret")] string PollSecret,
        [property: JsonPropertyName("expires_in_seconds")] int ExpiresInSeconds,
        [property: JsonPropertyName("verify_url")] string VerifyUrl);

    private sealed record PairingPollRequest(
        [property: JsonPropertyName("pairing_id")] Guid PairingId,
        [property: JsonPropertyName("poll_secret")] string PollSecret);

    private sealed record PairingPollPendingResponse(
        [property: JsonPropertyName("status")] string Status);

    private sealed record PairingPollApprovedResponse(
        [property: JsonPropertyName("status")] string Status,
        [property: JsonPropertyName("device_id")] Guid DeviceId,
        [property: JsonPropertyName("device_token")] string DeviceToken);
}
