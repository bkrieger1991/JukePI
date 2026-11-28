using System.Text.Json.Serialization;
using JoniBox.Cloud.Web.Auth;
using JoniBox.Cloud.Web.Services;
using Microsoft.Net.Http.Headers;

namespace JoniBox.Cloud.Web.Endpoints;

public static class BackupEndpoints
{
    public static IEndpointRouteBuilder MapBackupEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/backup/export", async (
            Guid? deviceId,
            HttpContext httpContext,
            IHouseholdContext householdContext,
            IBackupService backupService,
            CancellationToken cancellationToken) =>
        {
            var scope = await householdContext.ResolveAsync(cancellationToken);
            if (scope is null)
            {
                return Results.Unauthorized();
            }

            var result = await backupService.ExportBackupAsync(scope.HouseholdId, deviceId, cancellationToken);
            if (!result.Succeeded || result.ZipBytes is null)
            {
                return Results.Json(
                    new BackupApiErrorResponse(false, result.Message),
                    statusCode: StatusCodes.Status404NotFound);
            }

            httpContext.Response.Headers[HeaderNames.CacheControl] = "no-store";
            return Results.File(result.ZipBytes, "application/zip", result.FileName);
        })
        .RequireAuthorization();

        endpoints.MapPost("/api/backup/import", async (
            HttpContext httpContext,
            IHouseholdContext householdContext,
            IBackupService backupService,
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
                    new BackupImportApiResponse(false, "Ungültige Anfrage: Backup-ZIP als multipart/form-data erwartet.", null),
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var form = await httpContext.Request.ReadFormAsync(cancellationToken);
            var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
            if (file is null || file.Length <= 0)
            {
                return Results.Json(
                    new BackupImportApiResponse(false, "Bitte wähle eine JoniBox-Backup-ZIP-Datei aus.", null),
                    statusCode: StatusCodes.Status400BadRequest);
            }

            Guid? targetDeviceId = null;
            if (Guid.TryParse(form["targetDeviceId"].FirstOrDefault(), out var parsedDeviceId) &&
                parsedDeviceId != Guid.Empty)
            {
                targetDeviceId = parsedDeviceId;
            }

            var options = new BackupImportOptions(
                TargetDeviceId: targetDeviceId,
                RestoreDeviceConfig: ParseBoolOrDefault(form["restoreConfig"].FirstOrDefault(), true),
                RestoreAlarms: ParseBoolOrDefault(form["restoreAlarms"].FirstOrDefault(), true),
                RestoreAlbumsAndCovers: ParseBoolOrDefault(form["restoreAlbums"].FirstOrDefault(), true),
                RestoreDeviceAssignmentsAndStats: ParseBoolOrDefault(form["restoreStats"].FirstOrDefault(), true));

            await using var stream = file.OpenReadStream();
            var result = await backupService.ImportBackupAsync(scope.HouseholdId, stream, options, cancellationToken);

            return Results.Json(
                new BackupImportApiResponse(result.Succeeded, result.Message, result.Summary),
                statusCode: result.HttpStatusCode);
        })
        .RequireAuthorization()
        .DisableAntiforgery();

        return endpoints;
    }

    private static bool ParseBoolOrDefault(string? value, bool defaultValue)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return defaultValue;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "1" or "true" or "yes" or "on" => true,
            "0" or "false" or "no" or "off" => false,
            _ => defaultValue
        };
    }

    private sealed record BackupApiErrorResponse(
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("message")] string Message);

    private sealed record BackupImportApiResponse(
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("message")] string Message,
        [property: JsonPropertyName("summary")] BackupImportSummaryDto? Summary);
}
