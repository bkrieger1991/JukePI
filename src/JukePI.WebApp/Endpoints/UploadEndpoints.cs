using System.Text.Json.Serialization;
using JukePI.WebApp.Auth;
using JukePI.WebApp.Media;
using JukePI.Shared.Dtos;

namespace JukePI.WebApp.Endpoints;

public static class UploadEndpoints
{
    public static IEndpointRouteBuilder MapUploadEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/uploads/init", async (
            UploadInitRequest request,
            IHouseholdContext householdContext,
            IMediaPackagerService packager,
            CancellationToken cancellationToken) =>
        {
            var scope = await householdContext.ResolveAsync(cancellationToken);
            if (scope is null)
            {
                return Results.Unauthorized();
            }

            var result = await packager.InitUploadSessionAsync(scope.HouseholdId, request, cancellationToken);
            if (!result.Succeeded)
            {
                return Results.Json(
                    new UploadErrorResponse(false, result.Message),
                    statusCode: result.HttpStatusCode);
            }

            return Results.Json(
                new UploadInitResponse(true, result.SessionId!.Value, result.ChunkSizeBytes),
                statusCode: StatusCodes.Status200OK);
        })
        .RequireAuthorization()
        .DisableAntiforgery();

        endpoints.MapPut("/api/uploads/{sessionId:guid}/files/{fileIndex:int}/chunks/{chunkIndex:int}", async (
            Guid sessionId,
            int fileIndex,
            int chunkIndex,
            HttpContext httpContext,
            IHouseholdContext householdContext,
            IMediaPackagerService packager,
            CancellationToken cancellationToken) =>
        {
            var scope = await householdContext.ResolveAsync(cancellationToken);
            if (scope is null)
            {
                return Results.Unauthorized();
            }

            var (succeeded, message, statusCode) = await packager.WriteChunkAsync(
                scope.HouseholdId,
                sessionId,
                fileIndex,
                chunkIndex,
                httpContext.Request.Body,
                cancellationToken);

            if (!succeeded)
            {
                return Results.Json(new UploadErrorResponse(false, message), statusCode: statusCode);
            }

            return Results.Ok(new { ok = true });
        })
        .RequireAuthorization()
        .DisableAntiforgery();

        endpoints.MapPost("/api/uploads/{sessionId:guid}/complete", async (
            Guid sessionId,
            IHouseholdContext householdContext,
            IMediaPackagerService packager,
            CancellationToken cancellationToken) =>
        {
            var scope = await householdContext.ResolveAsync(cancellationToken);
            if (scope is null)
            {
                return Results.Unauthorized();
            }

            var (succeeded, message, inspectResult, statusCode) = await packager.CompleteUploadAndInspectAsync(
                scope.HouseholdId,
                sessionId,
                cancellationToken);

            if (!succeeded || inspectResult is null)
            {
                return Results.Json(new UploadErrorResponse(false, message), statusCode: statusCode);
            }

            return Results.Ok(inspectResult);
        })
        .RequireAuthorization()
        .DisableAntiforgery();

        endpoints.MapDelete("/api/uploads/{sessionId:guid}", async (
            Guid sessionId,
            IHouseholdContext householdContext,
            IMediaPackagerService packager,
            CancellationToken cancellationToken) =>
        {
            var scope = await householdContext.ResolveAsync(cancellationToken);
            if (scope is null)
            {
                return Results.Unauthorized();
            }

            var cancelled = await packager.CancelUploadSessionAsync(scope.HouseholdId, sessionId, cancellationToken);
            return cancelled ? Results.Ok(new { ok = true }) : Results.NotFound();
        })
        .RequireAuthorization()
        .DisableAntiforgery();

        endpoints.MapGet("/api/uploads/{sessionId:guid}/preview-cover", async (
            Guid sessionId,
            IHouseholdContext householdContext,
            IMediaPackagerService packager,
            CancellationToken cancellationToken) =>
        {
            var scope = await householdContext.ResolveAsync(cancellationToken);
            if (scope is null)
            {
                return Results.Unauthorized();
            }

            var previewPath = await packager.TryGetSessionPreviewCoverPathAsync(
                scope.HouseholdId,
                sessionId,
                cancellationToken);

            if (previewPath is null)
            {
                return Results.NotFound();
            }

            return Results.File(previewPath, "image/jpeg");
        })
        .RequireAuthorization();

        return endpoints;
    }

    private sealed record UploadInitResponse(
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("session_id")] Guid SessionId,
        [property: JsonPropertyName("chunk_size_bytes")] int ChunkSizeBytes);

    private sealed record UploadErrorResponse(
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("error")] string Error);
}
