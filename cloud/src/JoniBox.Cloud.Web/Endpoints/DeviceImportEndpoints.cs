using System.Security.Claims;
using System.Text.Json.Serialization;
using JoniBox.Cloud.Web.Auth;
using JoniBox.Cloud.Web.Services;

namespace JoniBox.Cloud.Web.Endpoints;

public static class DeviceImportEndpoints
{
    public static IEndpointRouteBuilder MapDeviceImportEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/device/import")
            .RequireAuthorization(policy => policy
                .AddAuthenticationSchemes(DeviceAuthClaims.SchemeName)
                .RequireAuthenticatedUser())
            .DisableAntiforgery();

        group.MapPost("/init", async (
            DeviceImportInitRequest request,
            ClaimsPrincipal user,
            IDeviceMediaImportService importService,
            CancellationToken cancellationToken) =>
        {
            if (!TryGetDeviceContext(user, out var deviceId, out var householdId))
            {
                return Results.Unauthorized();
            }

            var result = await importService.InitDeviceImportUploadAsync(
                deviceId,
                householdId,
                request,
                cancellationToken);

            if (!result.Succeeded)
            {
                return Results.Json(
                    new DeviceImportErrorResponse(false, result.Message),
                    statusCode: result.HttpStatusCode);
            }

            return Results.Json(
                new DeviceImportInitResponse(true, result.SessionId!.Value, result.ChunkSizeBytes),
                statusCode: StatusCodes.Status200OK);
        });

        group.MapPut("/{sessionId:guid}/files/{fileIndex:int}/chunks/{chunkIndex:int}", async (
            Guid sessionId,
            int fileIndex,
            int chunkIndex,
            HttpContext httpContext,
            ClaimsPrincipal user,
            IDeviceMediaImportService importService,
            CancellationToken cancellationToken) =>
        {
            if (!TryGetDeviceContext(user, out _, out var householdId))
            {
                return Results.Unauthorized();
            }

            var (succeeded, message, statusCode) = await importService.WriteDeviceImportChunkAsync(
                householdId,
                sessionId,
                fileIndex,
                chunkIndex,
                httpContext.Request.Body,
                cancellationToken);

            if (!succeeded)
            {
                return Results.Json(
                    new DeviceImportErrorResponse(false, message),
                    statusCode: statusCode);
            }

            return Results.Ok(new { ok = true });
        });

        group.MapPost("/{sessionId:guid}/commit", async (
            Guid sessionId,
            DeviceImportCommitRequest request,
            ClaimsPrincipal user,
            IDeviceMediaImportService importService,
            CancellationToken cancellationToken) =>
        {
            if (!TryGetDeviceContext(user, out var deviceId, out var householdId))
            {
                return Results.Unauthorized();
            }

            var result = await importService.CommitDeviceImportUploadAsync(
                deviceId,
                householdId,
                sessionId,
                request,
                cancellationToken);

            if (!result.Succeeded)
            {
                return Results.Json(
                    new DeviceImportErrorResponse(false, result.Message),
                    statusCode: result.HttpStatusCode);
            }

            return Results.Json(
                new DeviceImportCommitResponse(
                    Ok: true,
                    AlbumId: result.AlbumId!.Value,
                    FolderSlug: result.FolderSlug ?? string.Empty,
                    MetaVersion: result.MetaVersion,
                    ContentVersion: result.ContentVersion,
                    TagId: result.TagId ?? string.Empty,
                    TotalBytes: result.TotalBytes,
                    Message: result.Message,
                    Warnings: result.Warnings),
                statusCode: StatusCodes.Status200OK);
        });

        group.MapDelete("/{sessionId:guid}", async (
            Guid sessionId,
            ClaimsPrincipal user,
            IDeviceMediaImportService importService,
            CancellationToken cancellationToken) =>
        {
            if (!TryGetDeviceContext(user, out _, out var householdId))
            {
                return Results.Unauthorized();
            }

            var cancelled = await importService.CancelDeviceImportUploadAsync(
                householdId,
                sessionId,
                cancellationToken);

            return cancelled
                ? Results.Ok(new { ok = true })
                : Results.Json(new DeviceImportErrorResponse(false, "Upload-Sitzung nicht gefunden."), statusCode: StatusCodes.Status404NotFound);
        });

        return endpoints;
    }

    private static bool TryGetDeviceContext(ClaimsPrincipal user, out Guid deviceId, out Guid householdId)
    {
        householdId = Guid.Empty;
        var devRaw = user.FindFirstValue(DeviceAuthClaims.DeviceId);
        var hhRaw = user.FindFirstValue(DeviceAuthClaims.HouseholdId);
        return Guid.TryParse(devRaw, out deviceId) && Guid.TryParse(hhRaw, out householdId);
    }

    private sealed record DeviceImportErrorResponse(
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("error")] string Error);

    private sealed record DeviceImportInitResponse(
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("session_id")] Guid SessionId,
        [property: JsonPropertyName("chunk_size_bytes")] int ChunkSizeBytes);

    private sealed record DeviceImportCommitResponse(
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("album_id")] Guid AlbumId,
        [property: JsonPropertyName("folder_slug")] string FolderSlug,
        [property: JsonPropertyName("meta_version")] int MetaVersion,
        [property: JsonPropertyName("content_version")] int ContentVersion,
        [property: JsonPropertyName("tag_id")] string TagId,
        [property: JsonPropertyName("total_bytes")] long TotalBytes,
        [property: JsonPropertyName("message")] string Message,
        [property: JsonPropertyName("warnings")] IReadOnlyList<string> Warnings);
}
