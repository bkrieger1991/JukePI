using System.Security.Claims;
using System.Text.Json.Serialization;
using JoniBox.Cloud.Web.Auth;
using JoniBox.Cloud.Web.Data;
using JoniBox.Cloud.Web.Media;
using JoniBox.Cloud.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace JoniBox.Cloud.Web.Endpoints;

public static class ImporterEndpoints
{
    public static IEndpointRouteBuilder MapImporterEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/importer")
            .RequireAuthorization(policy => policy
                .AddAuthenticationSchemes(CompanionAuthClaims.SchemeName)
                .RequireAuthenticatedUser())
            .DisableAntiforgery();

        group.MapGet("/me", async (
            ClaimsPrincipal user,
            IDbContextFactory<AppDbContext> dbFactory,
            IQuotaService quotaService,
            CancellationToken cancellationToken) =>
        {
            if (!TryGetHouseholdId(user, out var householdId))
            {
                return Results.Unauthorized();
            }

            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var household = await db.Households
                .AsNoTracking()
                .Where(h => h.Id == householdId)
                .Select(h => new { h.Id, h.Name })
                .FirstOrDefaultAsync(cancellationToken);

            if (household is null)
            {
                return Results.NotFound(new ImporterErrorResponse(false, "Haushalt nicht gefunden."));
            }

            var quota = await quotaService.GetUsageAsync(householdId, cancellationToken);
            var devices = await db.Devices
                .AsNoTracking()
                .Where(d => d.HouseholdId == householdId)
                .OrderBy(d => d.Name)
                .ToListAsync(cancellationToken);

            var deviceDtos = devices.Select(d =>
            {
                var status = DeviceStatusDto.ParseOrDefault(d.ReportedStatusJson);
                return new ImporterDeviceDto(
                    d.Id,
                    d.Name,
                    d.IsOnline,
                    string.IsNullOrWhiteSpace(status.LastUnknownTag) ? null : status.LastUnknownTag,
                    d.SoftwareVersion);
            }).ToList();

            var tokenName = user.FindFirstValue(CompanionAuthClaims.TokenName) ?? string.Empty;

            return Results.Json(
                new ImporterMeResponse(
                    Ok: true,
                    HouseholdId: household.Id,
                    HouseholdName: household.Name,
                    TokenName: tokenName,
                    Quota: new ImporterQuotaDto(
                        quota.UsedBytes,
                        quota.ReservedBytes,
                        quota.QuotaBytes,
                        quota.AvailableBytes,
                        Math.Round(quota.UsedPercent, 2)),
                    Devices: deviceDtos),
                statusCode: StatusCodes.Status200OK);
        });

        group.MapPost("/uploads/init", async (
            UploadInitRequest request,
            ClaimsPrincipal user,
            IMediaPackagerService packager,
            CancellationToken cancellationToken) =>
        {
            if (!TryGetHouseholdId(user, out var householdId))
            {
                return Results.Unauthorized();
            }

            var result = await packager.InitUploadSessionAsync(householdId, request, cancellationToken);
            if (!result.Succeeded)
            {
                return Results.Json(
                    new ImporterErrorResponse(false, result.Message),
                    statusCode: result.HttpStatusCode);
            }

            return Results.Json(
                new ImporterUploadInitResponse(true, result.SessionId!.Value, result.ChunkSizeBytes),
                statusCode: StatusCodes.Status200OK);
        });

        group.MapPut("/uploads/{sessionId:guid}/files/{fileIndex:int}/chunks/{chunkIndex:int}", async (
            Guid sessionId,
            int fileIndex,
            int chunkIndex,
            HttpContext httpContext,
            ClaimsPrincipal user,
            IMediaPackagerService packager,
            CancellationToken cancellationToken) =>
        {
            if (!TryGetHouseholdId(user, out var householdId))
            {
                return Results.Unauthorized();
            }

            var (succeeded, message, statusCode) = await packager.WriteChunkAsync(
                householdId,
                sessionId,
                fileIndex,
                chunkIndex,
                httpContext.Request.Body,
                cancellationToken);

            if (!succeeded)
            {
                return Results.Json(new ImporterErrorResponse(false, message), statusCode: statusCode);
            }

            return Results.Ok(new { ok = true });
        });

        group.MapPost("/uploads/{sessionId:guid}/commit", async (
            Guid sessionId,
            ImporterCommitRequest request,
            ClaimsPrincipal user,
            IMediaPackagerService packager,
            CancellationToken cancellationToken) =>
        {
            if (!TryGetHouseholdId(user, out var householdId))
            {
                return Results.Unauthorized();
            }

            var result = await packager.CommitPrePackagedImporterSessionAsync(
                householdId,
                sessionId,
                request,
                cancellationToken);

            if (!result.Succeeded)
            {
                return Results.Json(
                    new ImporterErrorResponse(false, result.Message),
                    statusCode: result.HttpStatusCode);
            }

            return Results.Json(
                new ImporterCommitResponse(
                    Ok: true,
                    AlbumId: result.AlbumId!.Value,
                    Title: result.Title ?? string.Empty,
                    TotalBytes: result.TotalBytes,
                    Message: result.Message,
                    AssignedDevices: result.AssignedDevices,
                    Warnings: result.Warnings),
                statusCode: StatusCodes.Status200OK);
        });

        group.MapDelete("/uploads/{sessionId:guid}", async (
            Guid sessionId,
            ClaimsPrincipal user,
            IMediaPackagerService packager,
            CancellationToken cancellationToken) =>
        {
            if (!TryGetHouseholdId(user, out var householdId))
            {
                return Results.Unauthorized();
            }

            var cancelled = await packager.CancelUploadSessionAsync(householdId, sessionId, cancellationToken);
            return cancelled
                ? Results.Ok(new { ok = true })
                : Results.Json(new ImporterErrorResponse(false, "Upload-Sitzung nicht gefunden."), statusCode: StatusCodes.Status404NotFound);
        });

        return endpoints;
    }

    private static bool TryGetHouseholdId(ClaimsPrincipal user, out Guid householdId)
    {
        var raw = user.FindFirstValue(CompanionAuthClaims.HouseholdId);
        return Guid.TryParse(raw, out householdId);
    }

    private sealed record ImporterErrorResponse(
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("error")] string Error);

    private sealed record ImporterQuotaDto(
        [property: JsonPropertyName("used_bytes")] long UsedBytes,
        [property: JsonPropertyName("reserved_bytes")] long ReservedBytes,
        [property: JsonPropertyName("quota_bytes")] long QuotaBytes,
        [property: JsonPropertyName("available_bytes")] long AvailableBytes,
        [property: JsonPropertyName("used_percent")] double UsedPercent);

    private sealed record ImporterDeviceDto(
        [property: JsonPropertyName("id")] Guid Id,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("is_online")] bool IsOnline,
        [property: JsonPropertyName("last_unknown_tag")] string? LastUnknownTag,
        [property: JsonPropertyName("software_version")] string SoftwareVersion);

    private sealed record ImporterMeResponse(
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("household_id")] Guid HouseholdId,
        [property: JsonPropertyName("household_name")] string HouseholdName,
        [property: JsonPropertyName("token_name")] string TokenName,
        [property: JsonPropertyName("quota")] ImporterQuotaDto Quota,
        [property: JsonPropertyName("devices")] IReadOnlyList<ImporterDeviceDto> Devices);

    private sealed record ImporterUploadInitResponse(
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("session_id")] Guid SessionId,
        [property: JsonPropertyName("chunk_size_bytes")] int ChunkSizeBytes);

    private sealed record ImporterCommitResponse(
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("album_id")] Guid AlbumId,
        [property: JsonPropertyName("title")] string Title,
        [property: JsonPropertyName("total_bytes")] long TotalBytes,
        [property: JsonPropertyName("message")] string Message,
        [property: JsonPropertyName("assigned_devices")] int AssignedDevices,
        [property: JsonPropertyName("warnings")] IReadOnlyList<string> Warnings);
}
