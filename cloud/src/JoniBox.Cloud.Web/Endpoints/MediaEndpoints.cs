using System.Text.Json.Serialization;
using JoniBox.Cloud.Web.Auth;
using JoniBox.Cloud.Web.Services;
using Microsoft.Net.Http.Headers;

namespace JoniBox.Cloud.Web.Endpoints;

public static class MediaEndpoints
{
    public static IEndpointRouteBuilder MapMediaEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/media/covers/{albumId:guid}", async (
            Guid albumId,
            HttpContext httpContext,
            IHouseholdContext householdContext,
            ILibraryService libraryService,
            CancellationToken cancellationToken) =>
        {
            var scope = await householdContext.ResolveAsync(cancellationToken);
            if (scope is null)
            {
                return Results.Unauthorized();
            }

            var cover = await libraryService.TryResolveHouseholdCoverAsync(
                scope.HouseholdId,
                albumId,
                cancellationToken);

            if (cover is null)
            {
                return Results.NotFound();
            }

            httpContext.Response.Headers[HeaderNames.CacheControl] = "private, max-age=86400";
            httpContext.Response.Headers[HeaderNames.ETag] = cover.ETag;

            var ifNoneMatch = httpContext.Request.Headers[HeaderNames.IfNoneMatch].ToString();
            if (!string.IsNullOrWhiteSpace(ifNoneMatch) &&
                string.Equals(ifNoneMatch.Trim(), cover.ETag, StringComparison.Ordinal))
            {
                return Results.StatusCode(StatusCodes.Status304NotModified);
            }

            return Results.File(cover.FullPath, contentType: cover.ContentType);
        })
        .RequireAuthorization();

        endpoints.MapPost("/api/media/covers/{albumId:guid}", async (
            Guid albumId,
            HttpContext httpContext,
            IHouseholdContext householdContext,
            ILibraryService libraryService,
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
                    new CoverUploadResponse(false, "Ungültige Anfrage: Bilddatei als multipart/form-data erwartet."),
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var form = await httpContext.Request.ReadFormAsync(cancellationToken);
            var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
            if (file is null || file.Length <= 0)
            {
                return Results.Json(
                    new CoverUploadResponse(false, "Bitte wähle ein Cover-Bild aus."),
                    statusCode: StatusCodes.Status400BadRequest);
            }

            await using var stream = file.OpenReadStream();
            var result = await libraryService.UpdateAlbumCoverAsync(
                scope.HouseholdId,
                albumId,
                stream,
                cancellationToken);

            return Results.Json(
                new CoverUploadResponse(result.Succeeded, result.Message),
                statusCode: result.Succeeded ? StatusCodes.Status200OK : StatusCodes.Status400BadRequest);
        })
        .RequireAuthorization()
        .DisableAntiforgery();

        return endpoints;
    }

    private sealed record CoverUploadResponse(
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("message")] string Message);
}
