using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using JukePI.DesktopImporter.Core.Models;

namespace JukePI.DesktopImporter.Core.Providers;

/// <summary>
/// Direct YouTube Music InnerTube (WEB_REMIX) client in pure C# — supports album/artist/playlist search,
/// artist discography browsing, and full album & playlist tracklist extraction.
/// </summary>
public sealed partial class YtMusicProvider
{
    private const string SearchEndpoint = "https://music.youtube.com/youtubei/v1/search?prettyPrint=false";
    private const string BrowseEndpoint = "https://music.youtube.com/youtubei/v1/browse?prettyPrint=false";

    // InnerTube WEB_REMIX search filter params
    private const string AlbumsFilterParam = "EgWKAQIYAWoMEA4QChADEAQQCRAF";
    private const string ArtistsFilterParam = "EgWKAQIgAWoMEA4QChADEAQQCRAF";
    private const string PlaylistsFilterParam = "EgeKAQQoAEABagwQDhAKEAMQBBAJEAU=";

    [GeneratedRegex(@"=w\d+-h\d+[^=&]*")]
    private static partial Regex ThumbSizeRegex();

    [GeneratedRegex(@"^\d{4}$")]
    private static partial Regex YearRegex();

    [GeneratedRegex(@"^(album|single|ep|show|song|video|playlist|artist|künstler|\d{4})$", RegexOptions.IgnoreCase)]
    private static partial Regex NonArtistTokenRegex();

    private readonly HttpClient _httpClient;

    public YtMusicProvider(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public static bool CanHandleUrl(string url)
    {
        if (!Uri.TryCreate((url ?? string.Empty).Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        return uri.Host.Equals("music.youtube.com", StringComparison.OrdinalIgnoreCase) ||
               uri.Host.Equals("www.music.youtube.com", StringComparison.OrdinalIgnoreCase);
    }

    public static (string Kind, string Id) ExtractIdFromUrl(string itemIdOrUrl)
    {
        var raw = (itemIdOrUrl ?? string.Empty).Trim();
        if (!raw.Contains("://", StringComparison.Ordinal))
        {
            if (raw.StartsWith("MPREb_", StringComparison.Ordinal))
            {
                return ("album", raw);
            }
            return ("playlist", raw.StartsWith("VL", StringComparison.Ordinal) ? raw[2..] : raw);
        }

        var uri = new Uri(raw);
        var listId = ExtractQueryParam(uri.Query, "list");
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length >= 2 && segments[0].Equals("browse", StringComparison.OrdinalIgnoreCase))
        {
            var bid = segments[1].Trim();
            if (bid.StartsWith("MPREb_", StringComparison.Ordinal))
            {
                return ("album", bid);
            }
            return ("playlist", bid.StartsWith("VL", StringComparison.Ordinal) ? bid[2..] : bid);
        }

        if (!string.IsNullOrEmpty(listId))
        {
            return ("playlist", listId);
        }

        return (raw.StartsWith("MPREb_", StringComparison.Ordinal) ? "album" : "playlist", raw);
    }

    public async Task<MusicSearchResponse> SearchAsync(
        string query,
        string searchType = "album",
        int limit = 20,
        CancellationToken cancellationToken = default)
    {
        var cleanQuery = (query ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(cleanQuery))
        {
            return new MusicSearchResponse(Array.Empty<AlbumSearchResult>(), Array.Empty<ArtistSearchResult>());
        }

        if (searchType.Equals("artist", StringComparison.OrdinalIgnoreCase))
        {
            using var doc = await PostInnerTubeAsync(SearchEndpoint, new
            {
                context = BuildContext(),
                query = cleanQuery,
                @params = ArtistsFilterParam
            }, cancellationToken);

            var artists = ParseArtistSearchResults(doc.RootElement, Math.Min(15, limit));
            return new MusicSearchResponse(Array.Empty<AlbumSearchResult>(), artists);
        }

        if (searchType.Equals("playlist", StringComparison.OrdinalIgnoreCase))
        {
            using var doc = await PostInnerTubeAsync(SearchEndpoint, new
            {
                context = BuildContext(),
                query = cleanQuery,
                @params = PlaylistsFilterParam
            }, cancellationToken);

            var playlists = ParsePlaylistSearchResults(doc.RootElement, limit);
            return new MusicSearchResponse(playlists, Array.Empty<ArtistSearchResult>());
        }

        using var albumDoc = await PostInnerTubeAsync(SearchEndpoint, new
        {
            context = BuildContext(),
            query = cleanQuery,
            @params = AlbumsFilterParam
        }, cancellationToken);

        var albums = ParseAlbumSearchResults(albumDoc.RootElement, limit);

        // Optional quick top-3 artist suggestions alongside album search (matching desktop v1 UX)
        IReadOnlyList<ArtistSearchResult> topArtists = Array.Empty<ArtistSearchResult>();
        try
        {
            using var artistDoc = await PostInnerTubeAsync(SearchEndpoint, new
            {
                context = BuildContext(),
                query = cleanQuery,
                @params = ArtistsFilterParam
            }, cancellationToken);
            topArtists = ParseArtistSearchResults(artistDoc.RootElement, 3);
        }
        catch
        {
            // Optional artist lookup
        }

        return new MusicSearchResponse(albums, topArtists);
    }

    public async Task<IReadOnlyList<AlbumSearchResult>> GetArtistAlbumsAsync(
        string artistId,
        bool includeSingles = true,
        CancellationToken cancellationToken = default)
    {
        var cleanId = (artistId ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(cleanId)) return Array.Empty<AlbumSearchResult>();

        using var doc = await PostInnerTubeAsync(BrowseEndpoint, new
        {
            context = BuildContext(),
            browseId = cleanId
        }, cancellationToken);

        var (inlineResults, moreEndpoints, defaultArtist) = ParseArtistDiscographyWithMore(doc.RootElement, includeSingles);
        if (moreEndpoints.Count == 0)
        {
            return inlineResults;
        }

        var merged = new List<AlbumSearchResult>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (browseId, browseParams, isSingleSec) in moreEndpoints)
        {
            try
            {
                object payload = string.IsNullOrEmpty(browseParams)
                    ? new { context = BuildContext(), browseId }
                    : new { context = BuildContext(), browseId, @params = browseParams };

                using var moreDoc = await PostInnerTubeAsync(BrowseEndpoint, payload, cancellationToken);
                foreach (var card in FindAllByPropertyName(moreDoc.RootElement, "musicTwoRowItemRenderer"))
                {
                    var item = MapTwoRowAlbumCard(card, defaultArtist, isSingleSec, badgeOverride: null);
                    if (item is not null && seen.Add(item.ItemId))
                    {
                        merged.Add(item);
                    }
                }
            }
            catch
            {
                // Fall back to inline items below
            }
        }

        foreach (var inline in inlineResults)
        {
            if (seen.Add(inline.ItemId))
            {
                merged.Add(inline);
            }
        }

        return merged;
    }

    public async Task<AlbumDetail> GetAlbumDetailAsync(string itemIdOrUrl, CancellationToken cancellationToken = default)
    {
        var (kind, id) = ExtractIdFromUrl(itemIdOrUrl);
        if (string.IsNullOrEmpty(id))
        {
            throw new InvalidOperationException("Ungültige YouTube-Music-Album- oder Playlist-ID.");
        }

        var browseId = kind == "album"
            ? id
            : (id.StartsWith("VL", StringComparison.Ordinal) ? id : $"VL{id}");

        using var doc = await PostInnerTubeAsync(BrowseEndpoint, new
        {
            context = BuildContext(),
            browseId
        }, cancellationToken);

        return ParseAlbumOrPlaylistBrowse(doc.RootElement, kind, id);
    }

    public static IReadOnlyList<AlbumSearchResult> ParseAlbumSearchResults(JsonElement root, int limit)
    {
        var results = new List<AlbumSearchResult>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var renderer in FindAllByPropertyName(root, "musicResponsiveListItemRenderer"))
        {
            var browseId = ExtractBrowseId(renderer);
            if (string.IsNullOrEmpty(browseId) || !seen.Add(browseId)) continue;

            var columns = ExtractFlexColumnRuns(renderer);
            var title = columns.Count > 0 ? JoinRuns(columns[0]) : string.Empty;
            if (string.IsNullOrEmpty(title)) continue;

            var subRuns = columns.Count > 1 ? columns[1] : new List<(string Text, string? BrowseId)>();
            var (artist, year, itemType) = ParseSubtitleMeta(subRuns);
            var cover = ExtractBestThumbnail(renderer, 300);

            results.Add(new AlbumSearchResult
            {
                ProviderId = "ytmusic",
                ItemId = browseId,
                SourceUrl = $"https://music.youtube.com/browse/{browseId}",
                Title = title,
                Artist = artist,
                ItemType = itemType,
                Year = year,
                CoverUrl = cover,
                AudiobookDefault = false,
                BadgeLabel = itemType == "single" ? "YT Music • Single/EP" : "YT Music"
            });

            if (results.Count >= limit) break;
        }

        return results;
    }

    public static IReadOnlyList<ArtistSearchResult> ParseArtistSearchResults(JsonElement root, int limit)
    {
        var results = new List<ArtistSearchResult>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var renderer in FindAllByPropertyName(root, "musicResponsiveListItemRenderer"))
        {
            var browseId = ExtractBrowseId(renderer);
            if (string.IsNullOrEmpty(browseId) || !browseId.StartsWith("UC", StringComparison.Ordinal) || !seen.Add(browseId))
            {
                continue;
            }

            var columns = ExtractFlexColumnRuns(renderer);
            var name = columns.Count > 0 ? JoinRuns(columns[0]) : string.Empty;
            if (string.IsNullOrEmpty(name)) continue;

            var subtitle = columns.Count > 1 ? JoinRuns(columns[1]) : "Künstler";
            results.Add(new ArtistSearchResult
            {
                ProviderId = "ytmusic",
                ArtistId = browseId,
                Name = name,
                Subtitle = string.IsNullOrWhiteSpace(subtitle) ? "Künstler" : subtitle,
                ThumbnailUrl = ExtractBestThumbnail(renderer, 180)
            });

            if (results.Count >= limit) break;
        }

        return results;
    }

    public static IReadOnlyList<AlbumSearchResult> ParsePlaylistSearchResults(JsonElement root, int limit)
    {
        var results = new List<AlbumSearchResult>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var renderer in FindAllByPropertyName(root, "musicResponsiveListItemRenderer"))
        {
            var browseId = ExtractBrowseId(renderer);
            if (string.IsNullOrEmpty(browseId)) continue;
            var cleanPid = browseId.StartsWith("VL", StringComparison.Ordinal) ? browseId[2..] : browseId;
            if (!seen.Add(cleanPid)) continue;

            var columns = ExtractFlexColumnRuns(renderer);
            var title = columns.Count > 0 ? JoinRuns(columns[0]) : string.Empty;
            if (string.IsNullOrEmpty(title)) continue;

            var subRuns = columns.Count > 1 ? columns[1] : new List<(string Text, string? BrowseId)>();
            var artist = subRuns.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.Text) && r.Text != "•" && !NonArtistTokenRegex().IsMatch(r.Text)).Text;
            if (string.IsNullOrWhiteSpace(artist)) artist = "YouTube Music Playlist";

            results.Add(new AlbumSearchResult
            {
                ProviderId = "ytmusic",
                ItemId = cleanPid,
                SourceUrl = $"https://music.youtube.com/playlist?list={cleanPid}",
                Title = title,
                Artist = artist,
                ItemType = "playlist",
                CoverUrl = ExtractBestThumbnail(renderer, 300),
                AudiobookDefault = false,
                BadgeLabel = "YT Music • Playlist"
            });

            if (results.Count >= limit) break;
        }

        return results;
    }

    public static IReadOnlyList<AlbumSearchResult> ParseArtistDiscography(JsonElement root, bool includeSingles)
    {
        return ParseArtistDiscographyWithMore(root, includeSingles).Albums;
    }

    private static (
        IReadOnlyList<AlbumSearchResult> Albums,
        List<(string BrowseId, string? Params, bool IsSingle)> MoreEndpoints,
        string DefaultArtist) ParseArtistDiscographyWithMore(JsonElement root, bool includeSingles)
    {
        var results = new List<AlbumSearchResult>();
        var moreEndpoints = new List<(string BrowseId, string? Params, bool IsSingle)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // Extract artist name from header if available
        var defaultArtist = string.Empty;
        foreach (var header in FindAllByPropertyName(root, "musicImmersiveHeaderRenderer"))
        {
            defaultArtist = ExtractRunsText(header, "title");
            if (!string.IsNullOrEmpty(defaultArtist)) break;
        }

        foreach (var shelf in FindAllByPropertyName(root, "musicCarouselShelfRenderer"))
        {
            var headerText = string.Empty;
            string? moreBrowseId = null;
            string? moreParams = null;

            if (shelf.TryGetProperty("header", out var hdr))
            {
                foreach (var basic in FindAllByPropertyName(hdr, "musicCarouselShelfBasicHeaderRenderer"))
                {
                    headerText = ExtractRunsText(basic, "title").ToLowerInvariant();
                    if (basic.TryGetProperty("moreContentButton", out var mcb))
                    {
                        foreach (var be in FindAllByPropertyName(mcb, "browseEndpoint"))
                        {
                            if (be.TryGetProperty("browseId", out var bid) && bid.ValueKind == JsonValueKind.String)
                            {
                                moreBrowseId = bid.GetString();
                                if (be.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.String)
                                {
                                    moreParams = p.GetString();
                                }
                                break;
                            }
                        }
                    }
                    break;
                }
            }

            var isAlbumSec = headerText.Contains("album") || headerText.Contains("audiobook") || headerText.Contains("show");
            var isSingleSec = headerText.Contains("single") || headerText.Contains("ep");
            if (!isAlbumSec && !(includeSingles && isSingleSec)) continue;

            if (!string.IsNullOrWhiteSpace(moreBrowseId))
            {
                moreEndpoints.Add((moreBrowseId, moreParams, isSingleSec));
            }

            foreach (var card in FindAllByPropertyName(shelf, "musicTwoRowItemRenderer"))
            {
                var mapped = MapTwoRowAlbumCard(card, defaultArtist, isSingleSec, badgeOverride: null);
                if (mapped is not null && seen.Add(mapped.ItemId))
                {
                    results.Add(mapped);
                }
            }
        }

        return (results, moreEndpoints, defaultArtist);
    }

    private static AlbumSearchResult? MapTwoRowAlbumCard(
        JsonElement card,
        string defaultArtist,
        bool isSingleSec,
        string? badgeOverride)
    {
        var browseId = ExtractBrowseId(card);
        if (string.IsNullOrEmpty(browseId)) return null;

        var title = ExtractRunsText(card, "title");
        if (string.IsNullOrEmpty(title)) return null;

        var subRuns = ExtractRunsList(card, "subtitle");
        var (subArtist, year, subType) = ParseSubtitleMeta(subRuns);
        var effectiveArtist = subArtist != "Unbekannter Künstler"
            ? subArtist
            : (string.IsNullOrEmpty(defaultArtist) ? "Unbekannter Künstler" : defaultArtist);
        var effectiveType = isSingleSec ? "single" : subType;

        return new AlbumSearchResult
        {
            ProviderId = "ytmusic",
            ItemId = browseId,
            SourceUrl = $"https://music.youtube.com/browse/{browseId}",
            Title = title,
            Artist = effectiveArtist,
            ItemType = effectiveType,
            Year = year,
            CoverUrl = ExtractBestThumbnail(card, 300),
            AudiobookDefault = false,
            BadgeLabel = badgeOverride ?? (effectiveType == "single" ? "YT Music • Single/EP" : "YT Music")
        };
    }

    public static AlbumDetail ParseAlbumOrPlaylistBrowse(JsonElement root, string kind, string id)
    {
        var title = string.Empty;
        var artist = string.Empty;
        string? year = null;
        string? coverUrl = null;

        // Modern YouTube Music uses musicResponsiveHeaderRenderer; older responses use musicDetailHeaderRenderer
        foreach (var headerName in new[] { "musicResponsiveHeaderRenderer", "musicDetailHeaderRenderer" })
        {
            foreach (var header in FindAllByPropertyName(root, headerName))
            {
                title = ExtractRunsText(header, "title");
                coverUrl = ExtractBestThumbnail(header, 600);

                var strapline = ExtractRunsText(header, "straplineTextOne");
                var subRuns = ExtractRunsList(header, "subtitle");
                var (subArtist, subYear, _) = ParseSubtitleMeta(subRuns);

                artist = !string.IsNullOrEmpty(strapline) ? strapline : subArtist;
                year = subYear;
                if (!string.IsNullOrEmpty(title)) break;
            }
            if (!string.IsNullOrEmpty(title)) break;
        }

        if (string.IsNullOrEmpty(title))
        {
            throw new InvalidOperationException("Keine Album- oder Playlist-Metadaten auf YouTube Music gefunden.");
        }

        if (string.IsNullOrEmpty(artist))
        {
            artist = kind == "playlist" ? "YouTube Music Playlist" : "Unbekannter Künstler";
        }

        var tracks = new List<TrackItem>();
        var idx = 0;

        foreach (var item in FindAllByPropertyName(root, "musicResponsiveListItemRenderer"))
        {
            var videoId = ExtractVideoId(item);
            var cols = ExtractFlexColumnRuns(item);
            var trackTitle = cols.Count > 0 ? JoinRuns(cols[0]) : string.Empty;
            if (string.IsNullOrEmpty(trackTitle)) continue;

            idx++;
            var trackArtist = cols.Count > 1 ? JoinRuns(cols[1]) : artist;
            if (string.IsNullOrWhiteSpace(trackArtist)) trackArtist = artist;

            var durationSec = ExtractDurationFromFixedColumns(item);

            // Detect greyed-out / pre-release / locked tracks accurately:
            // YouTube Music still populates playlistItemData.videoId on locked pre-release tracks,
            // but marks them with MUSIC_ITEM_RENDERER_DISPLAY_POLICY_GREY_OUT and omits watchEndpoints.
            var displayPolicy = item.TryGetProperty("musicItemRendererDisplayPolicy", out var dpEl) &&
                                dpEl.ValueKind == JsonValueKind.String
                ? dpEl.GetString() ?? string.Empty
                : string.Empty;
            var isGreyedOut = displayPolicy.Contains("GREY_OUT", StringComparison.OrdinalIgnoreCase) ||
                              displayPolicy.Contains("UNAVAILABLE", StringComparison.OrdinalIgnoreCase);
            var hasOverlay = item.TryGetProperty("overlay", out _);
            var hasWatchEndpoint = FindAllByPropertyName(item, "watchEndpoint").Any();

            var available = !string.IsNullOrEmpty(videoId) && !isGreyedOut && (!hasOverlay || hasWatchEndpoint);
            var reason = available
                ? string.Empty
                : (isGreyedOut ? "Gesperrt oder noch nicht veröffentlicht" : "Auf YouTube Music nicht verfügbar");

            tracks.Add(new TrackItem
            {
                TrackNumber = idx,
                Title = trackTitle,
                Artist = trackArtist,
                DurationSeconds = durationSec,
                DownloadRef = available ? videoId : string.Empty,
                IsAvailable = available,
                AvailabilityReason = reason
            });
        }

        // Extract "Other versions" / alternative editions carousel (e.g. Standard vs Deluxe edition)
        var otherVersions = new List<AlbumSearchResult>();
        var seenVersions = new HashSet<string>(StringComparer.Ordinal) { id };

        foreach (var shelf in FindAllByPropertyName(root, "musicCarouselShelfRenderer"))
        {
            var shelfTitle = string.Empty;
            if (shelf.TryGetProperty("header", out var hdr))
            {
                foreach (var basic in FindAllByPropertyName(hdr, "musicCarouselShelfBasicHeaderRenderer"))
                {
                    shelfTitle = ExtractRunsText(basic, "title").ToLowerInvariant();
                    break;
                }
            }

            var isOtherVersionsShelf = shelfTitle.Contains("other version") ||
                                       shelfTitle.Contains("andere version") ||
                                       shelfTitle.Contains("weitere version");
            if (!isOtherVersionsShelf) continue;

            foreach (var card in FindAllByPropertyName(shelf, "musicTwoRowItemRenderer"))
            {
                var mapped = MapTwoRowAlbumCard(card, artist, isSingleSec: false, badgeOverride: "Alternative Version");
                if (mapped is not null && seenVersions.Add(mapped.ItemId))
                {
                    otherVersions.Add(mapped);
                }
            }
        }

        return new AlbumDetail
        {
            ProviderId = "ytmusic",
            ItemId = id,
            SourceUrl = kind == "album"
                ? $"https://music.youtube.com/browse/{id}"
                : $"https://music.youtube.com/playlist?list={id}",
            Title = title,
            Artist = artist,
            ItemType = kind,
            Year = year,
            CoverUrl = coverUrl,
            Tracks = tracks,
            OtherVersions = otherVersions,
            AudiobookDefault = false
        };
    }

    private async Task<JsonDocument> PostInnerTubeAsync(string url, object payload, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(15));

        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        req.Headers.TryAddWithoutValidation("Origin", "https://music.youtube.com");
        req.Headers.TryAddWithoutValidation("Referer", "https://music.youtube.com/");
        req.Headers.TryAddWithoutValidation("X-YouTube-Client-Name", "67");
        req.Headers.TryAddWithoutValidation("X-YouTube-Client-Version", "1.20250101.01.00");
        req.Content = JsonContent.Create(payload);

        using var resp = await _httpClient.SendAsync(req, cts.Token);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"YouTube Music HTTP {(int)resp.StatusCode}");
        }

        var body = await resp.Content.ReadAsStringAsync(cts.Token);
        return JsonDocument.Parse(body);
    }

    private static object BuildContext() => new
    {
        client = new
        {
            clientName = "WEB_REMIX",
            clientVersion = "1.20250101.01.00",
            hl = "en",
            gl = "DE"
        }
    };

    private static IEnumerable<JsonElement> FindAllByPropertyName(JsonElement element, string propertyName)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in element.EnumerateObject())
            {
                if (prop.Name.Equals(propertyName, StringComparison.Ordinal))
                {
                    yield return prop.Value;
                }
                else
                {
                    foreach (var child in FindAllByPropertyName(prop.Value, propertyName))
                    {
                        yield return child;
                    }
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                foreach (var child in FindAllByPropertyName(item, propertyName))
                {
                    yield return child;
                }
            }
        }
    }

    private static string ExtractBrowseId(JsonElement obj)
    {
        if (obj.TryGetProperty("navigationEndpoint", out var nav) &&
            nav.TryGetProperty("browseEndpoint", out var be) &&
            be.TryGetProperty("browseId", out var bid) &&
            bid.ValueKind == JsonValueKind.String)
        {
            return (bid.GetString() ?? string.Empty).Trim();
        }

        foreach (var beNested in FindAllByPropertyName(obj, "browseEndpoint"))
        {
            if (beNested.TryGetProperty("browseId", out var bid2) && bid2.ValueKind == JsonValueKind.String)
            {
                var val = (bid2.GetString() ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(val)) return val;
            }
        }

        return string.Empty;
    }

    private static string ExtractVideoId(JsonElement obj)
    {
        if (obj.TryGetProperty("playlistItemData", out var pid) &&
            pid.TryGetProperty("videoId", out var vid) &&
            vid.ValueKind == JsonValueKind.String)
        {
            return (vid.GetString() ?? string.Empty).Trim();
        }

        foreach (var we in FindAllByPropertyName(obj, "watchEndpoint"))
        {
            if (we.TryGetProperty("videoId", out var vid2) && vid2.ValueKind == JsonValueKind.String)
            {
                var val = (vid2.GetString() ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(val)) return val;
            }
        }

        return string.Empty;
    }

    private static List<List<(string Text, string? BrowseId)>> ExtractFlexColumnRuns(JsonElement renderer)
    {
        var columns = new List<List<(string Text, string? BrowseId)>>();
        if (!renderer.TryGetProperty("flexColumns", out var flexCols) || flexCols.ValueKind != JsonValueKind.Array)
        {
            return columns;
        }

        foreach (var col in flexCols.EnumerateArray())
        {
            if (col.TryGetProperty("musicResponsiveListItemFlexColumnRenderer", out var fcr) &&
                fcr.TryGetProperty("text", out var textObj))
            {
                columns.Add(ParseRunsArray(textObj));
            }
        }

        return columns;
    }

    private static List<(string Text, string? BrowseId)> ExtractRunsList(JsonElement parent, string propName)
    {
        return parent.TryGetProperty(propName, out var el) ? ParseRunsArray(el) : new();
    }

    private static string ExtractRunsText(JsonElement parent, string propName)
    {
        return JoinRuns(ExtractRunsList(parent, propName));
    }

    private static List<(string Text, string? BrowseId)> ParseRunsArray(JsonElement textContainer)
    {
        var list = new List<(string Text, string? BrowseId)>();
        if (textContainer.ValueKind != JsonValueKind.Object ||
            !textContainer.TryGetProperty("runs", out var runs) ||
            runs.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var run in runs.EnumerateArray())
        {
            if (run.ValueKind != JsonValueKind.Object) continue;
            var txt = run.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String
                ? (t.GetString() ?? string.Empty).Trim()
                : string.Empty;
            if (string.IsNullOrEmpty(txt)) continue;

            string? browseId = null;
            if (run.TryGetProperty("navigationEndpoint", out var nav) &&
                nav.TryGetProperty("browseEndpoint", out var be) &&
                be.TryGetProperty("browseId", out var bid) &&
                bid.ValueKind == JsonValueKind.String)
            {
                browseId = bid.GetString();
            }

            list.Add((txt, browseId));
        }

        return list;
    }

    private static string JoinRuns(List<(string Text, string? BrowseId)> runs) =>
        string.Join("", runs.Select(r => r.Text)).Trim();

    private static (string Artist, string? Year, string ItemType) ParseSubtitleMeta(List<(string Text, string? BrowseId)> runs)
    {
        var artist = string.Empty;
        string? year = null;
        var itemType = "album";

        foreach (var (text, browseId) in runs)
        {
            var clean = text.Trim();
            if (string.IsNullOrEmpty(clean) || clean == "•") continue;
            if (clean.Equals("Single", StringComparison.OrdinalIgnoreCase) || clean.Equals("EP", StringComparison.OrdinalIgnoreCase))
            {
                itemType = "single";
            }
            if (year is null && YearRegex().IsMatch(clean))
            {
                year = clean;
            }
            if (string.IsNullOrEmpty(artist) && !string.IsNullOrEmpty(browseId))
            {
                artist = clean;
            }
        }

        if (string.IsNullOrEmpty(artist))
        {
            var candidate = runs
                .Select(r => r.Text.Trim())
                .FirstOrDefault(t => !string.IsNullOrEmpty(t) && t != "•" && !NonArtistTokenRegex().IsMatch(t));
            if (!string.IsNullOrEmpty(candidate)) artist = candidate;
        }

        return (string.IsNullOrEmpty(artist) ? "Unbekannter Künstler" : artist, year, itemType);
    }

    private static int ExtractDurationFromFixedColumns(JsonElement renderer)
    {
        if (!renderer.TryGetProperty("fixedColumns", out var fixedCols) || fixedCols.ValueKind != JsonValueKind.Array)
        {
            return 0;
        }

        foreach (var col in fixedCols.EnumerateArray())
        {
            if (col.TryGetProperty("musicResponsiveListItemFixedColumnRenderer", out var fcr) &&
                fcr.TryGetProperty("text", out var textObj))
            {
                var raw = JoinRuns(ParseRunsArray(textObj));
                var sec = PodcastProvider.ParseItunesDuration(raw);
                if (sec > 0) return sec;
            }
        }

        return 0;
    }

    private static string? ExtractBestThumbnail(JsonElement container, int targetSize)
    {
        string? bestUrl = null;
        var bestWidth = -1;

        foreach (var thumbArray in FindAllByPropertyName(container, "thumbnails"))
        {
            if (thumbArray.ValueKind != JsonValueKind.Array) continue;
            foreach (var thumb in thumbArray.EnumerateArray())
            {
                if (thumb.ValueKind != JsonValueKind.Object) continue;
                var url = thumb.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String
                    ? u.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(url)) continue;
                var width = thumb.TryGetProperty("width", out var w) && w.ValueKind == JsonValueKind.Number && w.TryGetInt32(out var wi)
                    ? wi
                    : 0;
                if (width >= bestWidth)
                {
                    bestWidth = width;
                    bestUrl = url.Trim();
                }
            }
            if (!string.IsNullOrEmpty(bestUrl)) break;
        }

        if (string.IsNullOrEmpty(bestUrl)) return null;
        return ThumbSizeRegex().Replace(bestUrl, $"=w{targetSize}-h{targetSize}-l90-rj");
    }

    private static string ExtractQueryParam(string query, string key)
    {
        if (string.IsNullOrEmpty(query)) return string.Empty;
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = pair.IndexOf('=');
            if (idx <= 0) continue;
            if (pair[..idx].Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                return Uri.UnescapeDataString(pair[(idx + 1)..]).Trim();
            }
        }
        return string.Empty;
    }
}
