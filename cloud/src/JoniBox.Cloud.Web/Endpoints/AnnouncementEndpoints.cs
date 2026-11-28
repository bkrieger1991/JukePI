using System.Text.Json.Serialization;
using JoniBox.Cloud.Web.Auth;
using JoniBox.Cloud.Web.Services;

namespace JoniBox.Cloud.Web.Endpoints;

public static class AnnouncementEndpoints
{
    public static IEndpointRouteBuilder MapAnnouncementEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/devices/{deviceId:guid}/announce/audio", async (
            Guid deviceId,
            HttpContext httpContext,
            IHouseholdContext householdContext,
            IAnnouncementService announcementService,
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
                    new AnnouncementErrorResponse(false, "Ungültige Anfrage: Audiodatei als multipart/form-data erwartet."),
                    statusCode: StatusCodes.Status400BadRequest);
            }

            IFormCollection form;
            try
            {
                form = await httpContext.Request.ReadFormAsync(cancellationToken);
            }
            catch (InvalidDataException)
            {
                return Results.Json(
                    new AnnouncementErrorResponse(false, "Audiodatei ist zu groß oder beschädigt (maximal 10 MB erlaubt)."),
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
            if (file is null || file.Length <= 0)
            {
                return Results.Json(
                    new AnnouncementErrorResponse(false, "Bitte wähle eine Audiodatei aus oder nimm zuerst eine Sprachnachricht auf."),
                    statusCode: StatusCodes.Status400BadRequest);
            }

            if (file.Length > AnnouncementService.MaxAudioBytes)
            {
                return Results.Json(
                    new AnnouncementErrorResponse(false, "Audiodatei ist zu groß (maximal 10 MB erlaubt)."),
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var text = form["text"].ToString();
            var icon = form["icon"].ToString();
            var resumeRaw = form["resume_playback"].ToString();
            var resumePlayback = string.IsNullOrWhiteSpace(resumeRaw) ||
                !string.Equals(resumeRaw.Trim(), "false", StringComparison.OrdinalIgnoreCase);

            await using var stream = file.OpenReadStream();
            var result = await announcementService.SendAudioAsync(
                scope.HouseholdId,
                deviceId,
                stream,
                file.FileName,
                file.ContentType,
                text,
                icon,
                resumePlayback,
                cancellationToken);

            if (!result.Succeeded)
            {
                return Results.Json(
                    new AnnouncementErrorResponse(false, result.Message),
                    statusCode: result.HttpStatusCode);
            }

            return Results.Json(
                new AnnouncementAudioSuccessResponse(true, result.Message, result.BlobId),
                statusCode: StatusCodes.Status200OK);
        })
        .RequireAuthorization()
        .DisableAntiforgery();

        endpoints.MapGet("/api/device/ephemeral/{blobId:guid}", async (
            Guid blobId,
            HttpContext httpContext,
            IAnnouncementService announcementService,
            CancellationToken cancellationToken) =>
        {
            var deviceIdRaw = httpContext.User.FindFirst(DeviceAuthClaims.DeviceId)?.Value;
            if (!Guid.TryParse(deviceIdRaw, out var deviceId))
            {
                return Results.Unauthorized();
            }

            var info = await announcementService.TryResolveEphemeralBlobAsync(deviceId, blobId, cancellationToken);
            if (info is null)
            {
                return Results.NotFound(new { error = "Ephemeral blob not found or expired." });
            }

            return Results.File(
                info.FullPath,
                contentType: info.MimeType,
                fileDownloadName: info.FileName,
                enableRangeProcessing: false);
        })
        .RequireAuthorization(policy =>
        {
            policy.AddAuthenticationSchemes(DeviceAuthClaims.SchemeName);
            policy.RequireAuthenticatedUser();
        });

        return endpoints;
    }

    private sealed record AnnouncementAudioSuccessResponse(
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("message")] string Message,
        [property: JsonPropertyName("blob_id")] Guid? BlobId);

    private sealed record AnnouncementErrorResponse(
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("error")] string Error);
}
