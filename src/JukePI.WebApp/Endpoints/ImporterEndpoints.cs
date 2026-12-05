using System.Security.Claims;
using JukePI.Shared.Dtos;
using JukePI.WebApp.Auth;
using JukePI.WebApp.Data;
using JukePI.WebApp.Media;
using JukePI.WebApp.Services;
using Microsoft.EntityFrameworkCore;

namespace JukePI.WebApp.Endpoints;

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
                .Select(h => new { h.Id, h.Name, h.DefaultLanguage, h.TimeFormat })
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
                return new CloudDeviceDto(
                    d.Id,
                    d.Name,
                    d.IsOnline,
                    string.IsNullOrWhiteSpace(status.LastUnknownTag) ? null : status.LastUnknownTag,
                    d.SoftwareVersion);
            }).ToList();

            var tokenName = user.FindFirstValue(CompanionAuthClaims.TokenName) ?? string.Empty;

            return Results.Json(
                new ImporterMeResponse(
                    ok: true,
                    householdId: household.Id,
                    householdName: household.Name,
                    tokenName: tokenName,
                    quota: new CloudQuotaDto(
                        quota.UsedBytes,
                        quota.ReservedBytes,
                        quota.QuotaBytes,
                        quota.AvailableBytes,
                        Math.Round(quota.UsedPercent, 2)),
                    devices: deviceDtos,
                    language: household.DefaultLanguage,
                    timeFormat: household.TimeFormat),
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
                    ok: true,
                    albumId: result.AlbumId!.Value,
                    title: result.Title ?? string.Empty,
                    totalBytes: result.TotalBytes,
                    message: result.Message,
                    assignedDevices: result.AssignedDevices,
                    warnings: result.Warnings.ToList()),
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
}
