using System.Text.Json;
using JukePI.DesktopImporter.Core.Models;

namespace JukePI.DesktopImporter.Core.Providers;

public sealed class LibriVoxProvider
{
    private const string ApiUrl = "https://librivox.org/api/feed/audiobooks/";

    private readonly HttpClient _httpClient;

    public LibriVoxProvider(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<IReadOnlyList<AlbumSearchResult>> SearchAlbumsAsync(
        string query,
        int limit = 20,
        CancellationToken cancellationToken = default)
    {
        var cleanQuery = (query ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(cleanQuery)) return Array.Empty<AlbumSearchResult>();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(12));

        var fetchLimit = Math.Clamp(limit * 2, 20, 60);
        var url = $"{ApiUrl}?title={Uri.EscapeDataString($"^{cleanQuery}")}&format=json&extended=1&limit={fetchLimit}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd("JukePIMediaImporter/2.0");

        using var resp = await _httpClient.SendAsync(req, cts.Token);
        if (!resp.IsSuccessStatusCode) return Array.Empty<AlbumSearchResult>();

        var body = await resp.Content.ReadAsStringAsync(cts.Token);
        using var doc = JsonDocument.Parse(body);
        return ParseSearchResponse(doc.RootElement, limit);
    }

    public Task<IReadOnlyList<AlbumSearchResult>> GetCuratedCollectionsAsync(CancellationToken cancellationToken = default) =>
        SearchAlbumsAsync("Märchen", 12, cancellationToken);

    public async Task<AlbumDetail> GetAlbumDetailAsync(string bookId, CancellationToken cancellationToken = default)
    {
        var cleanId = (bookId ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(cleanId))
        {
            throw new InvalidOperationException("Ungültige LibriVox-Buch-ID.");
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(12));

        var url = $"{ApiUrl}?id={Uri.EscapeDataString(cleanId)}&format=json&extended=1";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd("JukePIMediaImporter/2.0");

        using var resp = await _httpClient.SendAsync(req, cts.Token);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"LibriVox HTTP {(int)resp.StatusCode}");
        }

        var body = await resp.Content.ReadAsStringAsync(cts.Token);
        using var doc = JsonDocument.Parse(body);
        return ParseBookDetail(doc.RootElement, cleanId);
    }

    public static IReadOnlyList<AlbumSearchResult> ParseSearchResponse(JsonElement root, int limit = 20)
    {
        var results = new List<AlbumSearchResult>();
        if (!root.TryGetProperty("books", out var books) || books.ValueKind != JsonValueKind.Array)
        {
            return results;
        }

        foreach (var book in books.EnumerateArray())
        {
            if (book.ValueKind != JsonValueKind.Object) continue;
            var lang = GetString(book, "language").ToLowerInvariant();
            if (lang != "german" && lang != "deutsch") continue;

            var id = GetString(book, "id");
            var title = GetString(book, "title");
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(title)) continue;

            var numSec = GetInt(book, "num_sections");
            if (numSec <= 0 && book.TryGetProperty("sections", out var secs) && secs.ValueKind == JsonValueKind.Array)
            {
                numSec = secs.GetArrayLength();
            }

            var year = GetString(book, "copyright_year");
            results.Add(new AlbumSearchResult
            {
                ProviderId = "librivox",
                ItemId = id,
                SourceUrl = GetString(book, "url_librivox") is { Length: > 0 } u ? u : $"https://librivox.org/book/{id}",
                Title = title,
                Artist = FormatAuthors(book),
                ItemType = "audiobook",
                Year = string.IsNullOrEmpty(year) ? null : year,
                TrackCount = numSec > 0 ? numSec : null,
                CoverUrl = DeriveArchiveCover(GetString(book, "url_iarchive")),
                AudiobookDefault = true,
                BadgeLabel = "LibriVox"
            });

            if (results.Count >= Math.Max(1, limit)) break;
        }

        return results;
    }

    public static AlbumDetail ParseBookDetail(JsonElement root, string fallbackId)
    {
        if (!root.TryGetProperty("books", out var books) ||
            books.ValueKind != JsonValueKind.Array ||
            books.GetArrayLength() == 0)
        {
            throw new InvalidOperationException("LibriVox-Hörbuch wurde nicht gefunden.");
        }

        var book = books[0];
        var id = GetString(book, "id");
        if (string.IsNullOrEmpty(id)) id = fallbackId;

        var author = FormatAuthors(book);
        var tracks = new List<TrackItem>();

        if (book.TryGetProperty("sections", out var sections) && sections.ValueKind == JsonValueKind.Array)
        {
            var idx = 0;
            foreach (var sec in sections.EnumerateArray())
            {
                idx++;
                if (sec.ValueKind != JsonValueKind.Object) continue;
                var mp3Url = GetString(sec, "listen_url");
                var available = mp3Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                mp3Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
                var secNum = GetInt(sec, "section_number");
                var secTitle = GetString(sec, "title");

                tracks.Add(new TrackItem
                {
                    TrackNumber = secNum > 0 ? secNum : idx,
                    Title = string.IsNullOrEmpty(secTitle) ? $"Kapitel {idx}" : secTitle,
                    Artist = author,
                    DurationSeconds = Math.Max(0, GetInt(sec, "playtime")),
                    DownloadRef = mp3Url,
                    IsAvailable = available,
                    AvailabilityReason = available ? string.Empty : "Kein MP3-Link vorhanden",
                    MimeHint = "audio/mpeg"
                });
            }
        }

        var year = GetString(book, "copyright_year");
        return new AlbumDetail
        {
            ProviderId = "librivox",
            ItemId = id,
            SourceUrl = GetString(book, "url_librivox") is { Length: > 0 } u ? u : $"https://librivox.org/book/{id}",
            Title = GetString(book, "title"),
            Artist = author,
            ItemType = "audiobook",
            Year = string.IsNullOrEmpty(year) ? null : year,
            CoverUrl = DeriveArchiveCover(GetString(book, "url_iarchive")),
            Tracks = tracks,
            AudiobookDefault = true
        };
    }

    private static string FormatAuthors(JsonElement book)
    {
        if (!book.TryGetProperty("authors", out var authors) || authors.ValueKind != JsonValueKind.Array)
        {
            return "LibriVox";
        }

        var names = new List<string>();
        foreach (var a in authors.EnumerateArray())
        {
            if (a.ValueKind != JsonValueKind.Object) continue;
            var full = string.Join(" ", new[] { GetString(a, "first_name"), GetString(a, "last_name") }
                .Where(s => !string.IsNullOrEmpty(s)));
            if (!string.IsNullOrEmpty(full)) names.Add(full);
        }

        return names.Count > 0 ? string.Join(", ", names) : "LibriVox";
    }

    private static string? DeriveArchiveCover(string urlIarchive)
    {
        var clean = (urlIarchive ?? string.Empty).Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(clean)) return null;
        var lastSlash = clean.LastIndexOf('/');
        var id = lastSlash >= 0 ? clean[(lastSlash + 1)..].Trim() : clean;
        return string.IsNullOrEmpty(id) ? null : $"https://archive.org/services/img/{id}";
    }

    private static string GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.String
            ? (val.GetString() ?? string.Empty).Trim()
            : string.Empty;

    private static int GetInt(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var val)) return 0;
        if (val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out var i)) return i;
        if (val.ValueKind == JsonValueKind.String && int.TryParse(val.GetString(), out var s)) return s;
        return 0;
    }
}
