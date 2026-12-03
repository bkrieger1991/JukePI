using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace JukePI.Shared.Utils;

public enum SpotifyContentType
{
    Album,
    Playlist
}

public sealed record SpotifyResource(
    SpotifyContentType Type,
    string Id,
    string CanonicalUri,
    string WebUrl);

/// <summary>
/// Parses and normalizes Spotify album and playlist links/URIs into canonical spotify: URIs.
/// </summary>
public static partial class SpotifyUtils
{
    [GeneratedRegex(@"^spotify:(album|playlist):([A-Za-z0-9]{22})$", RegexOptions.IgnoreCase)]
    private static partial Regex SpotifyUriRegex();

    [GeneratedRegex(@"^/(?:intl-[a-z]{2}(?:-[a-z]{2})?/)?(album|playlist)/([A-Za-z0-9]{22})/?$", RegexOptions.IgnoreCase)]
    private static partial Regex SpotifyWebPathRegex();

    public static bool TryParse(string? input, [NotNullWhen(true)] out SpotifyResource? resource)
    {
        resource = null;
        if (string.IsNullOrWhiteSpace(input))
            return false;

        var trimmed = input.Trim();
        if (trimmed.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch)))
            return false;

        var uriMatch = SpotifyUriRegex().Match(trimmed);
        if (uriMatch.Success)
        {
            var type = ParseType(uriMatch.Groups[1].Value);
            var id = uriMatch.Groups[2].Value;
            resource = CreateResource(type, id);
            return true;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var webUri))
            return false;

        if (!string.Equals(webUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(webUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.Equals(webUri.Host, "open.spotify.com", StringComparison.OrdinalIgnoreCase))
            return false;

        var pathMatch = SpotifyWebPathRegex().Match(webUri.AbsolutePath);
        if (!pathMatch.Success)
            return false;

        var parsedType = ParseType(pathMatch.Groups[1].Value);
        var parsedId = pathMatch.Groups[2].Value;
        resource = CreateResource(parsedType, parsedId);
        return true;
    }

    public static bool TryNormalizeUri(string? input, out string normalizedUri)
    {
        if (TryParse(input, out var resource))
        {
            normalizedUri = resource.CanonicalUri;
            return true;
        }

        normalizedUri = string.Empty;
        return false;
    }

    private static SpotifyContentType ParseType(string raw) =>
        string.Equals(raw, "playlist", StringComparison.OrdinalIgnoreCase)
            ? SpotifyContentType.Playlist
            : SpotifyContentType.Album;

    private static SpotifyResource CreateResource(SpotifyContentType type, string id)
    {
        var typeSlug = type == SpotifyContentType.Playlist ? "playlist" : "album";
        return new SpotifyResource(
            Type: type,
            Id: id,
            CanonicalUri: $"spotify:{typeSlug}:{id}",
            WebUrl: $"https://open.spotify.com/{typeSlug}/{id}");
    }
}
