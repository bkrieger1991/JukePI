using System.Text.Json;
using System.Xml.Linq;
using JukePI.DesktopImporter.Core.Models;

namespace JukePI.DesktopImporter.Core.Providers;

public sealed class PodcastProvider
{
    private const string ItunesSearchUrl = "https://itunes.apple.com/search";
    private static readonly XNamespace ItunesNs = "http://www.itunes.com/dtds/podcast-1.0.dtd";

    private readonly HttpClient _httpClient;

    public PodcastProvider(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public static bool CanHandleUrl(string url)
    {
        if (!Uri.TryCreate((url ?? string.Empty).Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        var path = uri.AbsolutePath.ToLowerInvariant();
        return path.EndsWith(".rss") || path.EndsWith(".xml") || path.Contains("/feed");
    }

    public static int ParseItunesDuration(string? raw)
    {
        var text = (raw ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(text)) return 0;

        if (int.TryParse(text, out var seconds))
        {
            return Math.Max(0, seconds);
        }

        var parts = text.Split(':');
        if (parts.Length == 2 &&
            double.TryParse(parts[0], out var m) &&
            double.TryParse(parts[1], out var s))
        {
            return Math.Max(0, (int)Math.Round(m * 60 + s));
        }

        if (parts.Length == 3 &&
            double.TryParse(parts[0], out var h) &&
            double.TryParse(parts[1], out var m3) &&
            double.TryParse(parts[2], out var s3))
        {
            return Math.Max(0, (int)Math.Round(h * 3600 + m3 * 60 + s3));
        }

        return 0;
    }

    public async Task<IReadOnlyList<AlbumSearchResult>> SearchAlbumsAsync(
        string query,
        int limit = 20,
        CancellationToken cancellationToken = default)
    {
        var cleanQuery = (query ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(cleanQuery)) return Array.Empty<AlbumSearchResult>();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(10));

        var clampedLimit = Math.Clamp(limit, 1, 50);
        var url = $"{ItunesSearchUrl}?media=podcast&entity=podcast&country=DE&term={Uri.EscapeDataString(cleanQuery)}&limit={clampedLimit}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd("JukePIMediaImporter/2.0");

        using var resp = await _httpClient.SendAsync(req, cts.Token);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Podcast-Suche HTTP {(int)resp.StatusCode}");
        }

        var body = await resp.Content.ReadAsStringAsync(cts.Token);
        using var doc = JsonDocument.Parse(body);
        var results = new List<AlbumSearchResult>();

        if (!doc.RootElement.TryGetProperty("results", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return results;
        }

        foreach (var item in arr.EnumerateArray())
        {
            var feedUrl = item.TryGetProperty("feedUrl", out var f) ? (f.GetString() ?? string.Empty).Trim() : string.Empty;
            var title = item.TryGetProperty("collectionName", out var c) ? (c.GetString() ?? string.Empty).Trim() : string.Empty;
            if (string.IsNullOrEmpty(title) && item.TryGetProperty("trackName", out var tn))
            {
                title = (tn.GetString() ?? string.Empty).Trim();
            }

            if (string.IsNullOrEmpty(feedUrl) || string.IsNullOrEmpty(title)) continue;

            var artist = item.TryGetProperty("artistName", out var a) ? (a.GetString() ?? "Podcast").Trim() : "Podcast";
            int? trackCount = item.TryGetProperty("trackCount", out var tc) && tc.ValueKind == JsonValueKind.Number && tc.TryGetInt32(out var tcInt)
                ? tcInt
                : null;
            var cover = item.TryGetProperty("artworkUrl600", out var a600) ? a600.GetString() : null;
            if (string.IsNullOrWhiteSpace(cover) && item.TryGetProperty("artworkUrl100", out var a100))
            {
                cover = a100.GetString();
            }

            results.Add(new AlbumSearchResult
            {
                ProviderId = "podcast",
                ItemId = feedUrl,
                SourceUrl = feedUrl,
                Title = title,
                Artist = artist,
                ItemType = "podcast",
                TrackCount = trackCount,
                CoverUrl = string.IsNullOrWhiteSpace(cover) ? null : cover.Trim(),
                AudiobookDefault = true,
                BadgeLabel = "Podcast"
            });
        }

        return results;
    }

    public async Task<AlbumDetail> GetAlbumDetailAsync(string feedUrl, CancellationToken cancellationToken = default)
    {
        var cleanUrl = (feedUrl ?? string.Empty).Trim();
        if (!Uri.TryCreate(cleanUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException("Bitte eine gültige Podcast-RSS-URL angeben.");
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(15));

        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.UserAgent.ParseAdd("JukePIMediaImporter/2.0");

        using var resp = await _httpClient.SendAsync(req, cts.Token);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Podcast-Feed HTTP {(int)resp.StatusCode}");
        }

        var xml = await resp.Content.ReadAsStringAsync(cts.Token);
        return ParseRssFeed(xml, cleanUrl);
    }

    public static AlbumDetail ParseRssFeed(string xml, string feedUrl)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Podcast-RSS-Feed konnte nicht gelesen werden: {ex.Message}", ex);
        }

        var channel = doc.Root?.Element("channel")
            ?? throw new InvalidOperationException("Ungültiger Podcast-RSS-Feed (kein <channel>-Element).");

        var showTitle = (channel.Element("title")?.Value ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(showTitle)) showTitle = "Podcast";

        var showAuthor = (channel.Element(ItunesNs + "author")?.Value ??
                          channel.Element("author")?.Value ??
                          "Podcast").Trim();
        if (string.IsNullOrEmpty(showAuthor)) showAuthor = "Podcast";

        var coverUrl = channel.Element(ItunesNs + "image")?.Attribute("href")?.Value?.Trim();
        if (string.IsNullOrWhiteSpace(coverUrl))
        {
            coverUrl = channel.Element("image")?.Element("url")?.Value?.Trim();
        }

        var tracks = new List<TrackItem>();
        foreach (var item in channel.Elements("item"))
        {
            var enclosure = item.Element("enclosure");
            var encUrl = enclosure?.Attribute("url")?.Value?.Trim() ?? string.Empty;
            if (!encUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !encUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var encType = (enclosure?.Attribute("type")?.Value ?? string.Empty).Trim().ToLowerInvariant();
            if (!string.IsNullOrEmpty(encType) &&
                (encType.StartsWith("video/", StringComparison.Ordinal) ||
                 (!encType.StartsWith("audio/", StringComparison.Ordinal) &&
                  !encType.Contains("mp3") &&
                  !encType.Contains("mpeg"))))
            {
                continue;
            }

            var epTitle = (item.Element("title")?.Value ?? string.Empty).Trim();
            var epAuthor = (item.Element(ItunesNs + "author")?.Value ?? showAuthor).Trim();
            var duration = ParseItunesDuration(item.Element(ItunesNs + "duration")?.Value);

            tracks.Add(new TrackItem
            {
                TrackNumber = tracks.Count + 1,
                Title = string.IsNullOrEmpty(epTitle) ? $"Folge {tracks.Count + 1}" : epTitle,
                Artist = string.IsNullOrEmpty(epAuthor) ? showAuthor : epAuthor,
                DurationSeconds = duration,
                DownloadRef = encUrl,
                IsAvailable = true,
                MimeHint = encType
            });

            if (tracks.Count >= 150) break;
        }

        if (tracks.Count == 0)
        {
            throw new InvalidOperationException("Im Podcast-Feed wurden keine Audio-Episoden gefunden.");
        }

        return new AlbumDetail
        {
            ProviderId = "podcast",
            ItemId = feedUrl,
            SourceUrl = feedUrl,
            Title = showTitle,
            Artist = showAuthor,
            ItemType = "podcast",
            CoverUrl = string.IsNullOrWhiteSpace(coverUrl) ? null : coverUrl,
            Tracks = tracks,
            AudiobookDefault = true
        };
    }
}
