using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using JukePI.Shared.Utils;
using JukePI.WebApp.Options;
using Microsoft.Extensions.Options;

namespace JukePI.WebApp.Media;

public sealed record SpotifyMetadataPreview(
    bool Succeeded,
    string Message,
    SpotifyContentType ContentType = SpotifyContentType.Album,
    string SpotifyUri = "",
    string WebUrl = "",
    string Title = "",
    string Artist = "",
    string? CoverUrl = null);

public interface ISpotifyMetadataService
{
    Task<SpotifyMetadataPreview> ResolveAsync(string inputUrlOrUri, CancellationToken cancellationToken = default);
}

/// <summary>
/// Resolves album/playlist title and cover via Spotify's public oEmbed endpoint (no API key needed),
/// optionally enriched by Spotify Web API client-credentials metadata if configured by the hoster.
/// </summary>
public sealed class SpotifyMetadataService : ISpotifyMetadataService
{
    public const string HttpClientName = "SpotifyMetadata";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly SpotifyOptions _options;
    private readonly ILogger<SpotifyMetadataService> _logger;

    public SpotifyMetadataService(
        IHttpClientFactory httpClientFactory,
        IOptions<SpotifyOptions> options,
        ILogger<SpotifyMetadataService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<SpotifyMetadataPreview> ResolveAsync(string inputUrlOrUri, CancellationToken cancellationToken = default)
    {
        if (!SpotifyUtils.TryParse(inputUrlOrUri, out var resource))
        {
            return new SpotifyMetadataPreview(
                false,
                "Bitte gib einen gültigen Spotify-Album- oder Playlist-Link (open.spotify.com oder spotify:album:/spotify:playlist:) ein.");
        }

        var defaultArtist = resource.Type == SpotifyContentType.Playlist ? "Spotify Playlist" : "Spotify Album";
        var client = _httpClientFactory.CreateClient(HttpClientName);

        string? title = null;
        string? artist = null;
        string? coverUrl = null;

        try
        {
            var oembedUrl = $"https://open.spotify.com/oembed?url={Uri.EscapeDataString(resource.WebUrl)}";
            using var resp = await client.GetAsync(oembedUrl, cancellationToken);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(cancellationToken);
                (title, coverUrl) = ParseOEmbedJson(json);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Spotify oEmbed lookup failed for {SpotifyUri}", resource.CanonicalUri);
        }

        if (_options.IsWebApiConfigured)
        {
            try
            {
                var apiMeta = await TryFetchWebApiMetadataAsync(client, resource, cancellationToken);
                if (apiMeta is not null)
                {
                    if (!string.IsNullOrWhiteSpace(apiMeta.Value.Title))
                        title = apiMeta.Value.Title;
                    if (!string.IsNullOrWhiteSpace(apiMeta.Value.Artist))
                        artist = apiMeta.Value.Artist;
                    if (!string.IsNullOrWhiteSpace(apiMeta.Value.CoverUrl))
                        coverUrl = apiMeta.Value.CoverUrl;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Spotify Web API lookup failed for {SpotifyUri}", resource.CanonicalUri);
            }
        }

        var cleanTitle = string.IsNullOrWhiteSpace(title)
            ? (resource.Type == SpotifyContentType.Playlist ? "Spotify Playlist" : "Spotify Album")
            : title.Trim();
        var cleanArtist = string.IsNullOrWhiteSpace(artist) ? defaultArtist : artist.Trim();

        return new SpotifyMetadataPreview(
            Succeeded: true,
            Message: string.IsNullOrWhiteSpace(title)
                ? "Spotify-Link erkannt (Titel konnte nicht automatisch geladen werden – bitte manuell ergänzen)."
                : "Spotify-Vorschau geladen.",
            ContentType: resource.Type,
            SpotifyUri: resource.CanonicalUri,
            WebUrl: resource.WebUrl,
            Title: cleanTitle,
            Artist: cleanArtist,
            CoverUrl: coverUrl);
    }

    internal static (string? Title, string? CoverUrl) ParseOEmbedJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return (null, null);

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return (null, null);

            string? title = null;
            if (doc.RootElement.TryGetProperty("title", out var titleEl) && titleEl.ValueKind == JsonValueKind.String)
                title = titleEl.GetString()?.Trim();

            string? thumb = null;
            if (doc.RootElement.TryGetProperty("thumbnail_url", out var thumbEl) && thumbEl.ValueKind == JsonValueKind.String)
            {
                var rawThumb = thumbEl.GetString()?.Trim();
                if (Uri.TryCreate(rawThumb, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
                    thumb = uri.ToString();
            }

            return (title, thumb);
        }
        catch
        {
            return (null, null);
        }
    }

    private async Task<(string? Title, string? Artist, string? CoverUrl)?> TryFetchWebApiMetadataAsync(
        HttpClient client,
        SpotifyResource resource,
        CancellationToken cancellationToken)
    {
        var token = await FetchClientCredentialsTokenAsync(client, cancellationToken);
        if (string.IsNullOrWhiteSpace(token))
            return null;

        var endpoint = resource.Type == SpotifyContentType.Playlist
            ? $"https://api.spotify.com/v1/playlists/{resource.Id}?fields=name,owner(display_name),images(url)"
            : $"https://api.spotify.com/v1/albums/{resource.Id}";

        using var req = new HttpRequestMessage(HttpMethod.Get, endpoint);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var resp = await client.SendAsync(req, cancellationToken);
        if (!resp.IsSuccessStatusCode)
            return null;

        var raw = await resp.Content.ReadAsStringAsync(cancellationToken);
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        var title = root.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String
            ? nEl.GetString()?.Trim()
            : null;

        string? artist = null;
        if (resource.Type == SpotifyContentType.Playlist)
        {
            if (root.TryGetProperty("owner", out var ownerEl) &&
                ownerEl.ValueKind == JsonValueKind.Object &&
                ownerEl.TryGetProperty("display_name", out var dnEl) &&
                dnEl.ValueKind == JsonValueKind.String)
            {
                artist = dnEl.GetString()?.Trim();
            }
        }
        else if (root.TryGetProperty("artists", out var artistsEl) && artistsEl.ValueKind == JsonValueKind.Array)
        {
            var names = artistsEl.EnumerateArray()
                .Where(a => a.ValueKind == JsonValueKind.Object && a.TryGetProperty("name", out var an) && an.ValueKind == JsonValueKind.String)
                .Select(a => a.GetProperty("name").GetString()?.Trim())
                .Where(s => !string.IsNullOrEmpty(s))
                .ToArray();
            if (names.Length > 0)
                artist = string.Join(", ", names);
        }

        string? coverUrl = null;
        if (root.TryGetProperty("images", out var imgsEl) && imgsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var img in imgsEl.EnumerateArray())
            {
                if (img.ValueKind == JsonValueKind.Object &&
                    img.TryGetProperty("url", out var urlEl) &&
                    urlEl.ValueKind == JsonValueKind.String)
                {
                    var rawUrl = urlEl.GetString()?.Trim();
                    if (Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
                    {
                        coverUrl = uri.ToString();
                        break;
                    }
                }
            }
        }

        return (title, artist, coverUrl);
    }

    private async Task<string?> FetchClientCredentialsTokenAsync(HttpClient client, CancellationToken cancellationToken)
    {
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ClientId}:{_options.ClientSecret}"));
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://accounts.spotify.com/api/token");
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        req.Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("grant_type", "client_credentials")]);

        using var resp = await client.SendAsync(req, cancellationToken);
        if (!resp.IsSuccessStatusCode)
            return null;

        var raw = await resp.Content.ReadAsStringAsync(cancellationToken);
        using var doc = JsonDocument.Parse(raw);
        if (doc.RootElement.ValueKind == JsonValueKind.Object &&
            doc.RootElement.TryGetProperty("access_token", out var tokEl) &&
            tokEl.ValueKind == JsonValueKind.String)
        {
            return tokEl.GetString();
        }

        return null;
    }
}
