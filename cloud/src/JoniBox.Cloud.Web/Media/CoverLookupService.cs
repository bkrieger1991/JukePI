using System.Text.Json;

namespace JoniBox.Cloud.Web.Media;

public sealed record CoverSearchCandidate(
    string Source,
    string Title,
    string Artist,
    string ThumbnailUrl,
    string FullImageUrl);

public interface ICoverLookupService
{
    Task<IReadOnlyList<CoverSearchCandidate>> SearchCoversAsync(
        string title,
        string? artist = null,
        CancellationToken cancellationToken = default);

    Task<ProcessedCoverImage?> DownloadAndNormalizeCoverAsync(
        string imageUrl,
        CancellationToken cancellationToken = default);
}

public sealed class CoverLookupService : ICoverLookupService
{
    public const string HttpClientName = "CoverLookup";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<CoverLookupService> _logger;

    public CoverLookupService(
        IHttpClientFactory httpClientFactory,
        ILogger<CoverLookupService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public async Task<IReadOnlyList<CoverSearchCandidate>> SearchCoversAsync(
        string title,
        string? artist = null,
        CancellationToken cancellationToken = default)
    {
        var term = string.Join(" ", new[] { artist?.Trim(), title?.Trim() }.Where(s => !string.IsNullOrEmpty(s)));
        if (string.IsNullOrWhiteSpace(term))
        {
            return Array.Empty<CoverSearchCandidate>();
        }

        var results = new List<CoverSearchCandidate>();
        var client = _httpClientFactory.CreateClient(HttpClientName);

        // 1. iTunes Search API (fast, reliable 600x600 square covers)
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(6));

            var url = $"https://itunes.apple.com/search?term={Uri.EscapeDataString(term)}&entity=album&country=de&limit=6";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd("JoniBoxCloud/3.0");

            using var resp = await client.SendAsync(req, cts.Token);
            if (resp.IsSuccessStatusCode)
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token);
                if (doc.RootElement.TryGetProperty("results", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in arr.EnumerateArray())
                    {
                        var thumb = item.TryGetProperty("artworkUrl100", out var artEl) ? artEl.GetString() : null;
                        if (string.IsNullOrWhiteSpace(thumb) || !RadioBrowserProvider.IsValidStreamUrl(thumb))
                        {
                            continue;
                        }

                        var full = thumb.Replace("100x100bb", "600x600bb", StringComparison.OrdinalIgnoreCase);
                        var colName = item.TryGetProperty("collectionName", out var cn) ? cn.GetString() ?? title : title;
                        var artName = item.TryGetProperty("artistName", out var an) ? an.GetString() ?? string.Empty : string.Empty;

                        results.Add(new CoverSearchCandidate("iTunes", colName ?? string.Empty, artName, thumb, full));
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "iTunes cover lookup failed for query '{Term}'", term);
        }

        // 2. MusicBrainz + Cover Art Archive fallback when iTunes returned few results
        if (results.Count < 3)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(6));

                var mbUrl = $"https://musicbrainz.org/ws/2/release-group/?query={Uri.EscapeDataString(term)}&fmt=json&limit=4";
                using var req = new HttpRequestMessage(HttpMethod.Get, mbUrl);
                req.Headers.UserAgent.ParseAdd("JoniBoxCloud/3.0 (https://github.com/jonibox)");

                using var resp = await client.SendAsync(req, cts.Token);
                if (resp.IsSuccessStatusCode)
                {
                    await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
                    using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token);
                    if (doc.RootElement.TryGetProperty("release-groups", out var groups) && groups.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var grp in groups.EnumerateArray())
                        {
                            var mbid = grp.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                            if (string.IsNullOrWhiteSpace(mbid))
                            {
                                continue;
                            }

                            var rgTitle = grp.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? title : title;
                            var rgArtist = string.Empty;
                            if (grp.TryGetProperty("artist-credit", out var credits) &&
                                credits.ValueKind == JsonValueKind.Array &&
                                credits.GetArrayLength() > 0 &&
                                credits[0].TryGetProperty("name", out var nameEl))
                            {
                                rgArtist = nameEl.GetString() ?? string.Empty;
                            }

                            var thumb = $"https://coverartarchive.org/release-group/{mbid}/front-250";
                            var full = $"https://coverartarchive.org/release-group/{mbid}/front-500";
                            results.Add(new CoverSearchCandidate("MusicBrainz", rgTitle ?? string.Empty, rgArtist, thumb, full));
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "MusicBrainz cover lookup failed for query '{Term}'", term);
            }
        }

        return results;
    }

    public async Task<ProcessedCoverImage?> DownloadAndNormalizeCoverAsync(
        string imageUrl,
        CancellationToken cancellationToken = default)
    {
        if (!RadioBrowserProvider.IsValidStreamUrl(imageUrl))
        {
            return null;
        }

        var client = _httpClientFactory.CreateClient(HttpClientName);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(10));

            using var req = new HttpRequestMessage(HttpMethod.Get, imageUrl.Trim());
            req.Headers.UserAgent.ParseAdd("JoniBoxCloud/3.0");

            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
            return await CoverImageProcessor.ProcessToSquareJpegAsync(stream, cts.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Failed to download cover image from {Url}", imageUrl);
            return null;
        }
    }
}
