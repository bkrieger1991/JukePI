using System.Text.Json.Serialization;
using JukePI.WebApp.Auth;
using JukePI.WebApp.Services;
using Microsoft.Net.Http.Headers;

namespace JukePI.WebApp.Endpoints;

public static class DeviceBackgroundEndpoints
{
    public static IEndpointRouteBuilder MapDeviceBackgroundEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/devices/{deviceId:guid}/mascots/{slot}", async (
            Guid deviceId,
            string slot,
            HttpContext httpContext,
            IHouseholdContext householdContext,
            IDeviceBackgroundService backgroundService,
            CancellationToken cancellationToken) =>
        {
            var scope = await householdContext.ResolveAsync(cancellationToken);
            if (scope is null)
            {
                return Results.Unauthorized();
            }

            var asset = await backgroundService.TryResolveBackgroundForWebAsync(
                scope.HouseholdId,
                deviceId,
                slot,
                cancellationToken);

            if (asset is null)
            {
                return Results.NotFound();
            }

            httpContext.Response.Headers[HeaderNames.CacheControl] = "private, no-cache";
            httpContext.Response.Headers[HeaderNames.ETag] = asset.ETag;

            var ifNoneMatch = httpContext.Request.Headers[HeaderNames.IfNoneMatch].ToString();
            if (!string.IsNullOrWhiteSpace(ifNoneMatch) &&
                string.Equals(ifNoneMatch.Trim(), asset.ETag, StringComparison.Ordinal))
            {
                return Results.StatusCode(StatusCodes.Status304NotModified);
            }

            return Results.File(asset.Bytes, contentType: asset.ContentType);
        })
        .RequireAuthorization();

        endpoints.MapPost("/api/devices/{deviceId:guid}/mascots/{slot}", async (
            Guid deviceId,
            string slot,
            HttpContext httpContext,
            IHouseholdContext householdContext,
            IDeviceBackgroundService backgroundService,
            CancellationToken cancellationToken) =>
        {
            var scope = await householdContext.ResolveAsync(cancellationToken);
            if (scope is null)
            {
                return Results.Unauthorized();
            }

            if (!httpContext.Request.HasFormContentType)
            {
                return Results.Json(
                    new BackgroundApiResponse(false, "Ungültige Anfrage: Bilddatei als multipart/form-data erwartet.", null),
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var form = await httpContext.Request.ReadFormAsync(cancellationToken);
            var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
            if (file is null || file.Length <= 0)
            {
                return Results.Json(
                    new BackgroundApiResponse(false, "Bitte wähle eine Bilddatei aus.", null),
                    statusCode: StatusCodes.Status400BadRequest);
            }

            await using var stream = file.OpenReadStream();
            var result = await backgroundService.UploadBackgroundAsync(
                scope.HouseholdId,
                deviceId,
                slot,
                stream,
                cancellationToken);

            return Results.Json(
                new BackgroundApiResponse(result.Succeeded, result.Message, result.SlotStatus),
                statusCode: result.HttpStatusCode);
        })
        .RequireAuthorization()
        .DisableAntiforgery();

        endpoints.MapDelete("/api/devices/{deviceId:guid}/mascots/{slot}", async (
            Guid deviceId,
            string slot,
            IHouseholdContext householdContext,
            IDeviceBackgroundService backgroundService,
            CancellationToken cancellationToken) =>
        {
            var scope = await householdContext.ResolveAsync(cancellationToken);
            if (scope is null)
            {
                return Results.Unauthorized();
            }

            var result = await backgroundService.ResetBackgroundAsync(
                scope.HouseholdId,
                deviceId,
                slot,
                cancellationToken);

            return Results.Json(
                new BackgroundApiResponse(result.Succeeded, result.Message, result.SlotStatus),
                statusCode: result.HttpStatusCode);
        })
        .RequireAuthorization()
        .DisableAntiforgery();

        return endpoints;
    }

    private sealed record BackgroundApiResponse(
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("message")] string Message,
        [property: JsonPropertyName("slot")] DeviceBackgroundSlotStatusDto? Slot);
}
