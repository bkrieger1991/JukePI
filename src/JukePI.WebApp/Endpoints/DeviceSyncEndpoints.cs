using System.Text.Json;
using System.Text.Json.Serialization;
using JukePI.WebApp.Auth;
using JukePI.WebApp.Services;

namespace JukePI.WebApp.Endpoints;

public static class DeviceSyncEndpoints
{
    public static IEndpointRouteBuilder MapDeviceSyncEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/device/sync/jobs", async (
            HttpContext httpContext,
            ISyncQueueService syncQueue,
            CancellationToken cancellationToken) =>
        {
            var deviceIdRaw = httpContext.User.FindFirst(DeviceAuthClaims.DeviceId)?.Value;
            if (!Guid.TryParse(deviceIdRaw, out var deviceId))
            {
                return Results.Unauthorized();
            }

            var jobs = await syncQueue.GetPendingJobsForDeviceAsync(deviceId, cancellationToken);
            var dtos = jobs.Select(j => new SyncJobItemResponse(
                j.Id,
                SyncQueueService.ToProtocolJobType(j.JobType),
                j.AlbumId,
                j.Priority,
                j.Status.ToString().ToLowerInvariant(),
                ParsePayloadOrEmpty(j.PayloadJson),
                j.CreatedAt)).ToList();

            return Results.Ok(new SyncJobsListResponse(dtos));
        })
        .RequireAuthorization(policy =>
        {
            policy.AddAuthenticationSchemes(DeviceAuthClaims.SchemeName);
            policy.RequireAuthenticatedUser();
        });

        endpoints.MapGet("/api/device/sync/jobs/{jobId:guid}/manifest", async (
            Guid jobId,
            HttpContext httpContext,
            ILibraryService libraryService,
            CancellationToken cancellationToken) =>
        {
            var deviceIdRaw = httpContext.User.FindFirst(DeviceAuthClaims.DeviceId)?.Value;
            if (!Guid.TryParse(deviceIdRaw, out var deviceId))
            {
                return Results.Unauthorized();
            }

            var manifest = await libraryService.BuildSyncJobManifestAsync(deviceId, jobId, cancellationToken);
            if (manifest is null)
            {
                return Results.NotFound(new { error = "Sync job manifest not found." });
            }

            return Results.Ok(manifest);
        })
        .RequireAuthorization(policy =>
        {
            policy.AddAuthenticationSchemes(DeviceAuthClaims.SchemeName);
            policy.RequireAuthenticatedUser();
        });

        endpoints.MapGet("/api/device/files/{albumId:guid}/{fileName}", async (
            Guid albumId,
            string fileName,
            HttpContext httpContext,
            ILibraryService libraryService,
            CancellationToken cancellationToken) =>
        {
            var deviceIdRaw = httpContext.User.FindFirst(DeviceAuthClaims.DeviceId)?.Value;
            if (!Guid.TryParse(deviceIdRaw, out var deviceId))
            {
                return Results.Unauthorized();
            }

            var fileInfo = await libraryService.TryResolveDeviceFileAsync(
                deviceId,
                albumId,
                fileName,
                cancellationToken);

            if (fileInfo is null)
            {
                return Results.NotFound(new { error = "File not found or album is not assigned to this device." });
            }

            return Results.File(
                fileInfo.FullPath,
                contentType: fileInfo.ContentType,
                enableRangeProcessing: true);
        })
        .RequireAuthorization(policy =>
        {
            policy.AddAuthenticationSchemes(DeviceAuthClaims.SchemeName);
            policy.RequireAuthenticatedUser();
        });

        endpoints.MapGet("/api/device/mascots/{slot}", async (
            string slot,
            HttpContext httpContext,
            IDeviceBackgroundService backgroundService,
            CancellationToken cancellationToken) =>
        {
            var deviceIdRaw = httpContext.User.FindFirst(DeviceAuthClaims.DeviceId)?.Value;
            if (!Guid.TryParse(deviceIdRaw, out var deviceId))
            {
                return Results.Unauthorized();
            }

            var asset = await backgroundService.TryResolveBackgroundForDeviceAsync(
                deviceId,
                slot,
                cancellationToken);

            if (asset is null)
            {
                return Results.NotFound(new { error = "Background slot not found." });
            }

            return Results.File(
                asset.Bytes,
                contentType: asset.ContentType,
                enableRangeProcessing: true);
        })
        .RequireAuthorization(policy =>
        {
            policy.AddAuthenticationSchemes(DeviceAuthClaims.SchemeName);
            policy.RequireAuthenticatedUser();
        });

        return endpoints;
    }

    private static JsonElement ParsePayloadOrEmpty(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return JsonDocument.Parse("{}").RootElement.Clone();
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return JsonDocument.Parse("{}").RootElement.Clone();
        }
    }

    private sealed record SyncJobsListResponse(
        [property: JsonPropertyName("jobs")] IReadOnlyList<SyncJobItemResponse> Jobs);

    private sealed record SyncJobItemResponse(
        [property: JsonPropertyName("id")] Guid Id,
        [property: JsonPropertyName("job_type")] string JobType,
        [property: JsonPropertyName("album_id")] Guid? AlbumId,
        [property: JsonPropertyName("priority")] int Priority,
        [property: JsonPropertyName("status")] string Status,
        [property: JsonPropertyName("payload")] JsonElement Payload,
        [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt);
}
