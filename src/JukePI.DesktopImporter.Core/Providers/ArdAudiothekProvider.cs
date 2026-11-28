using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using JukePI.DesktopImporter.Core.Models;

namespace JukePI.DesktopImporter.Core.Providers;

public sealed partial class ArdAudiothekProvider
{
    private const string GraphqlUrl = "https://api.ardaudiothek.de/graphql";

    private const string SearchQuery = """
        query JukePISearch($query: String!, $limit: Int!) {
          search(query: $query, offset: 0, limit: $limit) {
            programSets {
              nodes {
                id
                title
                synopsis
                numberOfElements
                image {
                  url1X1
                  url
                }
                publicationService {
                  title
                }
              }
            }
          }
        }
        """;

    private const string ProgramSetQuery = """
        query JukePIProgramSet($id: ID!) {
          programSet(id: $id) {
            id
            title
            synopsis
            image {
              url1X1
              url
            }
            publicationService {
              title
            }
            items(offset: 0, first: 150) {
              nodes {
                id
                title
                duration
                publishDate
                audios {
                  url
                  downloadUrl
                  mimeType
                }
              }
            }
          }
        }
        """;

    private static readonly Dictionary<string, string> CuratedQueries = new(StringComparer.OrdinalIgnoreCase)
    {
        ["maus"] = "Die Maus",
        ["hoerspiel"] = "Kinderhörspiel",
        ["gutenacht"] = "Ohrenbär",
        ["wissen"] = "Kakadu"
    };

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex DigitsOnlyRegex();

    [GeneratedRegex(@"(\d{5,15})$")]
    private static partial Regex TrailingProgramSetIdRegex();

    private readonly HttpClient _httpClient;

    public ArdAudiothekProvider(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public static bool CanHandleUrl(string url)
    {
        return Uri.TryCreate((url ?? string.Empty).Trim(), UriKind.Absolute, out var uri) &&
               uri.Host.Contains("ardaudiothek.de", StringComparison.OrdinalIgnoreCase);
    }

    public static string ExtractProgramSetId(string itemIdOrUrl)
    {
        var raw = (itemIdOrUrl ?? string.Empty).Trim();
        if (DigitsOnlyRegex().IsMatch(raw))
        {
            return raw;
        }

        var cleaned = raw.Split('?')[0].TrimEnd('/');
        var match = TrailingProgramSetIdRegex().Match(cleaned);
        return match.Success ? match.Groups[1].Value : raw;
    }

    public async Task<IReadOnlyList<AlbumSearchResult>> SearchAlbumsAsync(
        string query,
        int limit = 20,
        CancellationToken cancellationToken = default)
    {
        var cleanQuery = (query ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(cleanQuery)) return Array.Empty<AlbumSearchResult>();

        using var doc = await PostGraphqlAsync(SearchQuery, new { query = cleanQuery, limit = Math.Max(1, limit) }, cancellationToken);
        return ParseSearchResponse(doc.RootElement);
    }

    public Task<IReadOnlyList<AlbumSearchResult>> GetCuratedCollectionsAsync(
        string sectionId = "maus",
        CancellationToken cancellationToken = default)
    {
        var q = CuratedQueries.TryGetValue((sectionId ?? string.Empty).Trim(), out var mapped)
            ? mapped
            : "Kinderhörspiel";
        return SearchAlbumsAsync(q, 12, cancellationToken);
    }

    public async Task<AlbumDetail> GetAlbumDetailAsync(string itemIdOrUrl, CancellationToken cancellationToken = default)
    {
        var psId = ExtractProgramSetId(itemIdOrUrl);
        if (string.IsNullOrWhiteSpace(psId))
        {
            throw new InvalidOperationException("Ungültige ARD-Audiothek-ID.");
        }

        using var doc = await PostGraphqlAsync(ProgramSetQuery, new { id = psId }, cancellationToken);
        return ParseProgramSetResponse(doc.RootElement, psId);
    }

    public static IReadOnlyList<AlbumSearchResult> ParseSearchResponse(JsonElement root)
    {
        var results = new List<AlbumSearchResult>();
        if (!root.TryGetProperty("data", out var data) ||
            !data.TryGetProperty("search", out var search) ||
            !search.TryGetProperty("programSets", out var sets) ||
            !sets.TryGetProperty("nodes", out var nodes) ||
            nodes.ValueKind != JsonValueKind.Array)
        {
            return results;
        }

        foreach (var node in nodes.EnumerateArray())
        {
            if (node.ValueKind != JsonValueKind.Object) continue;
            var psId = GetString(node, "id");
            var title = GetString(node, "title");
            var count = GetInt(node, "numberOfElements");
            if (string.IsNullOrEmpty(psId) || string.IsNullOrEmpty(title) || count <= 0) continue;

            var artist = node.TryGetProperty("publicationService", out var pub) && pub.ValueKind == JsonValueKind.Object
                ? GetString(pub, "title")
                : string.Empty;
            if (string.IsNullOrEmpty(artist)) artist = "ARD Audiothek";

            var coverUrl = node.TryGetProperty("image", out var img) ? FormatImageUrl(img, 300) : null;

            results.Add(new AlbumSearchResult
            {
                ProviderId = "ard",
                ItemId = psId,
                SourceUrl = $"https://www.ardaudiothek.de/sendung/jukepi/{psId}/",
                Title = title,
                Artist = artist,
                ItemType = "series",
                TrackCount = count,
                CoverUrl = coverUrl,
                AudiobookDefault = true,
                BadgeLabel = "ARD Audiothek"
            });
        }

        return results;
    }

    public static AlbumDetail ParseProgramSetResponse(JsonElement root, string fallbackId)
    {
        if (!root.TryGetProperty("data", out var data) ||
            !data.TryGetProperty("programSet", out var ps) ||
            ps.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("ARD-Audiothek-Reihe nicht gefunden.");
        }

        var title = GetString(ps, "title");
        if (string.IsNullOrEmpty(title))
        {
            throw new InvalidOperationException("ARD-Audiothek-Reihe nicht gefunden.");
        }

        var psId = GetString(ps, "id");
        if (string.IsNullOrEmpty(psId)) psId = fallbackId;

        var artist = ps.TryGetProperty("publicationService", out var pub) && pub.ValueKind == JsonValueKind.Object
            ? GetString(pub, "title")
            : string.Empty;
        if (string.IsNullOrEmpty(artist)) artist = "ARD Audiothek";

        var coverUrl = ps.TryGetProperty("image", out var img) ? FormatImageUrl(img, 600) : null;
        var tracks = new List<TrackItem>();

        if (ps.TryGetProperty("items", out var itemsEl) &&
            itemsEl.ValueKind == JsonValueKind.Object &&
            itemsEl.TryGetProperty("nodes", out var nodes) &&
            nodes.ValueKind == JsonValueKind.Array)
        {
            var idx = 0;
            foreach (var item in nodes.EnumerateArray())
            {
                idx++;
                if (item.ValueKind != JsonValueKind.Object) continue;
                var (audioUrl, mime) = item.TryGetProperty("audios", out var audios)
                    ? PickDirectAudio(audios)
                    : (string.Empty, string.Empty);

                var available = !string.IsNullOrEmpty(audioUrl);
                var trackTitle = GetString(item, "title");
                tracks.Add(new TrackItem
                {
                    TrackNumber = idx,
                    Title = string.IsNullOrEmpty(trackTitle) ? $"Folge {idx}" : trackTitle,
                    Artist = artist,
                    DurationSeconds = Math.Max(0, GetInt(item, "duration")),
                    DownloadRef = audioUrl,
                    IsAvailable = available,
                    AvailabilityReason = available ? string.Empty : "Keine direkte Audio-Datei verfügbar",
                    MimeHint = mime
                });
            }
        }

        return new AlbumDetail
        {
            ProviderId = "ard",
            ItemId = psId,
            SourceUrl = $"https://www.ardaudiothek.de/sendung/jukepi/{psId}/",
            Title = title,
            Artist = artist,
            ItemType = "series",
            CoverUrl = coverUrl,
            Tracks = tracks,
            AudiobookDefault = true
        };
    }

    private async Task<JsonDocument> PostGraphqlAsync(string query, object variables, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(12));

        using var req = new HttpRequestMessage(HttpMethod.Post, GraphqlUrl);
        req.Headers.UserAgent.ParseAdd("JukePIMediaImporter/2.0");
        req.Content = JsonContent.Create(new { query, variables });

        using var resp = await _httpClient.SendAsync(req, cts.Token);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"ARD Audiothek HTTP {(int)resp.StatusCode}");
        }

        var body = await resp.Content.ReadAsStringAsync(cts.Token);
        return JsonDocument.Parse(body);
    }

    private static string? FormatImageUrl(JsonElement img, int width)
    {
        if (img.ValueKind != JsonValueKind.Object) return null;
        var raw = GetString(img, "url1X1");
        if (string.IsNullOrEmpty(raw)) raw = GetString(img, "url");
        return string.IsNullOrEmpty(raw) ? null : raw.Replace("{width}", width.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private static (string Url, string Mime) PickDirectAudio(JsonElement audios)
    {
        if (audios.ValueKind != JsonValueKind.Array) return (string.Empty, string.Empty);

        var bestScore = -1;
        var bestUrl = string.Empty;
        var bestMime = string.Empty;

        foreach (var item in audios.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var mime = GetString(item, "mimeType").ToLowerInvariant();
            foreach (var (isDl, rawUrl) in new[] { (true, GetString(item, "downloadUrl")), (false, GetString(item, "url")) })
            {
                if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) ||
                    (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                {
                    continue;
                }

                var pathLower = uri.AbsolutePath.ToLowerInvariant();
                if (pathLower.EndsWith(".m3u8") || mime.Contains("mpegurl")) continue;

                var score = (isDl ? 4 : 2) + (pathLower.Contains("mp3") || mime.Contains("mpeg") ? 2 : 0);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestUrl = rawUrl;
                    bestMime = mime;
                }
            }
        }

        return (bestUrl, bestMime);
    }

    private static string GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.String
            ? (val.GetString() ?? string.Empty).Trim()
            : string.Empty;

    private static int GetInt(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var val)) return 0;
        if (val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out var i)) return i;
        if (val.ValueKind == JsonValueKind.Number && val.TryGetDouble(out var d)) return (int)Math.Round(d);
        if (val.ValueKind == JsonValueKind.String && int.TryParse(val.GetString(), out var s)) return s;
        return 0;
    }
}
