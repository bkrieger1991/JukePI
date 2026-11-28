using System.Text.Json;
using System.Text.Json.Serialization;
using JoniBox.Cloud.Web.Auth;
using JoniBox.Cloud.Web.Services;

namespace JoniBox.Cloud.Web.Endpoints;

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
