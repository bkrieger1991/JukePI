using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace JukePI.WebApp.Media;

public sealed record RadioStationPreset(
    string StationUuid,
    string Name,
    string StreamUrl,
    string Country,
    string Tags,
    string Codec,
    int Bitrate,
    string Favicon,
    int Votes,
    string Homepage,
    string Language = "de");

public sealed record StreamCheckResult(
    bool Ok,
    string ResolvedUrl,
    string ContentType,
    int? StatusCode,
    string ErrorMessage);

public interface IRadioBrowserProvider
{
    IReadOnlyList<RadioStationPreset> GetCuratedKidsPresets();

    Task<IReadOnlyList<RadioStationPreset>> SearchStationsAsync(
        string query,
        string countryCode = "DE",
        int limit = 15,
        CancellationToken cancellationToken = default);

    Task<StreamCheckResult> TestStreamAsync(
        string rawUrl,
        CancellationToken cancellationToken = default);
}

public sealed partial class RadioBrowserProvider : IRadioBrowserProvider
{
    public const string HttpClientName = "RadioBrowser";

    private static readonly string[] RadioBrowserEndpoints =
    [
        "https://de1.api.radio-browser.info/json/stations/search",
        "https://all.api.radio-browser.info/json/stations/search"
    ];

    [GeneratedRegex(@"^File\d+\s*=\s*(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex PlsFileRegex();

    private static readonly IReadOnlyList<RadioStationPreset> CuratedKidsPresets =
    [
        new(
            StationUuid: "curated-maus",
            Name: "Die Maus zum Hören (WDR MausLive)",
            StreamUrl: "https://wdr-diemaus-live.icecastssl.wdr.de/wdr/diemaus/live/mp3/128/stream.mp3",
            Country: "DE",
            Tags: "WDR Kinderradio",
            Codec: "MP3",
            Bitrate: 128,
            Favicon: string.Empty,
            Votes: 1000,
            Homepage: string.Empty),
        new(
            StationUuid: "curated-teddy",
            Name: "Radio TEDDY",
            StreamUrl: "https://streamtdy.ir-media-tec.com/live/mp3-192/web/play.mp3",
            Country: "DE",
            Tags: "Kinderradio & Hits",
            Codec: "MP3",
            Bitrate: 192,
            Favicon: string.Empty,
            Votes: 950,
            Homepage: string.Empty),
        new(
            StationUuid: "curated-toggo",
            Name: "TOGGO Radio",
            StreamUrl: "https://radio.toggo.de/live/mp3-192",
            Country: "DE",
            Tags: "Musik & Wissen für Kinder",
            Codec: "MP3",
            Bitrate: 192,
            Favicon: string.Empty,
            Votes: 900,
            Homepage: string.Empty),
        new(
            StationUuid: "curated-teddy-lieder",
            Name: "Radio TEDDY Kinderlieder",
            StreamUrl: "https://streamtdy.ir-media-tec.com/kinderlieder/mp3-192/web/play.mp3",
            Country: "DE",
            Tags: "Lieder zum Mitsingen",
            Codec: "MP3",
            Bitrate: 192,
            Favicon: string.Empty,
            Votes: 850,
            Homepage: string.Empty),
        new(
            StationUuid: "curated-mikado",
            Name: "NDR Info Spezial (Mikado)",
            StreamUrl: "https://icecast.ndr.de/ndr/ndrinfospezial/live/mp3/128/stream.mp3",
            Country: "DE",
            Tags: "NDR Kinderprogramm",
            Codec: "MP3",
            Bitrate: 128,
            Favicon: string.Empty,
            Votes: 800,
            Homepage: string.Empty,
            Language: "de"),
        new(
            StationUuid: "curated-funkids-uk",
            Name: "Fun Kids UK",
            StreamUrl: "https://stream-mz.planetradio.co.uk/funkids.mp3",
            Country: "GB",
            Tags: "Kids Radio, Stories & Pop",
            Codec: "MP3",
            Bitrate: 128,
            Favicon: string.Empty,
            Votes: 950,
            Homepage: "https://www.funkidslive.com/",
            Language: "en"),
        new(
            StationUuid: "curated-funkids-junior",
            Name: "Fun Kids Junior",
            StreamUrl: "https://stream-mz.planetradio.co.uk/funkidsjunior.mp3",
            Country: "GB",
            Tags: "Nursery Rhymes & Preschool",
            Codec: "MP3",
            Bitrate: 128,
            Favicon: string.Empty,
            Votes: 900,
            Homepage: "https://www.funkidslive.com/",
            Language: "en"),
        new(
            StationUuid: "curated-abc-kids-listen",
            Name: "ABC Kids listen",
            StreamUrl: "https://live-radio01.mediahubaustralia.com/XTDW/mp3/",
            Country: "AU",
            Tags: "Stories, Lullabies & Play",
            Codec: "MP3",
            Bitrate: 128,
            Favicon: string.Empty,
            Votes: 880,
            Homepage: "https://www.abc.net.au/kidslisten",
            Language: "en")
    ];

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<RadioBrowserProvider> _logger;

    public RadioBrowserProvider(
        IHttpClientFactory httpClientFactory,
        ILogger<RadioBrowserProvider> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public IReadOnlyList<RadioStationPreset> GetCuratedKidsPresets() => CuratedKidsPresets;

    public static bool IsValidStreamUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var trimmed = url.Trim();
        if (trimmed.Any(ch => char.IsWhiteSpace(ch) || ch < 32))
        {
            return false;
        }

        return Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed) &&
               (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps) &&
               !string.IsNullOrWhiteSpace(parsed.Host);
    }

    public static string? ResolvePlaylistUrl(string baseUrl, string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        foreach (var rawLine in body.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#') || line.StartsWith('['))
            {
                continue;
            }

            var plsMatch = PlsFileRegex().Match(line);
            var candidate = plsMatch.Success ? plsMatch.Groups[1].Value.Trim() : line;
            if (candidate.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                candidate.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                if (IsValidStreamUrl(candidate))
                {
                    return candidate;
                }
            }
            else if (candidate.Contains('/') && !candidate.Contains('=') &&
                     Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri) &&
                     Uri.TryCreate(baseUri, candidate, out var joined) &&
                     IsValidStreamUrl(joined.ToString()))
            {
                return joined.ToString();
            }
        }

        return null;
    }

    public async Task<IReadOnlyList<RadioStationPreset>> SearchStationsAsync(
        string query,
        string countryCode = "DE",
        int limit = 15,
        CancellationToken cancellationToken = default)
    {
        var cleanQuery = (query ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(cleanQuery))
        {
            return CuratedKidsPresets;
        }

        var clampedLimit = Math.Clamp(limit, 1, 50);
        var cleanCountry = (countryCode ?? string.Empty).Trim().ToUpperInvariant();
        var queryString = $"name={Uri.EscapeDataString(cleanQuery)}&limit={clampedLimit}&hidebroken=true&order=clickcount&reverse=true";
        if (!string.IsNullOrEmpty(cleanCountry))
        {
            queryString += $"&countrycode={Uri.EscapeDataString(cleanCountry)}";
        }

        var client = _httpClientFactory.CreateClient(HttpClientName);
        Exception? lastException = null;

        foreach (var endpoint in RadioBrowserEndpoints)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(6));

                using var request = new HttpRequestMessage(HttpMethod.Get, $"{endpoint}?{queryString}");
                request.Headers.UserAgent.ParseAdd("JukePICloud/3.0");

                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                if (!response.IsSuccessStatusCode)
                {
                    throw new HttpRequestException($"HTTP {(int)response.StatusCode}");
                }

                await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token);
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var results = new List<RadioStationPreset>();

                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var rawUrl = GetStringProp(item, "url_resolved");
                    if (string.IsNullOrEmpty(rawUrl))
                    {
                        rawUrl = GetStringProp(item, "url");
                    }

                    if (!IsValidStreamUrl(rawUrl) || !seenUrls.Add(rawUrl))
                    {
                        continue;
                    }

                    var favicon = GetStringProp(item, "favicon");
                    results.Add(new RadioStationPreset(
                        StationUuid: GetStringProp(item, "stationuuid") is { Length: > 0 } uuid ? uuid : rawUrl,
                        Name: GetStringProp(item, "name") is { Length: > 0 } name ? name : "Webradio",
                        StreamUrl: rawUrl,
                        Country: GetStringProp(item, "countrycode") is { Length: > 0 } cc ? cc : cleanCountry,
                        Tags: GetStringProp(item, "tags"),
                        Codec: GetStringProp(item, "codec").ToUpperInvariant(),
                        Bitrate: Math.Max(0, GetIntProp(item, "bitrate")),
                        Favicon: IsValidStreamUrl(favicon) ? favicon : string.Empty,
                        Votes: Math.Max(0, GetIntProp(item, "votes")),
                        Homepage: GetStringProp(item, "homepage")));
                }

                return results;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                lastException = ex;
                _logger.LogDebug(ex, "radio-browser endpoint {Endpoint} failed", endpoint);
            }
        }

        throw new InvalidOperationException(
            "Sendersuche fehlgeschlagen. Bitte versuche es später erneut.",
            lastException);
    }

    public Task<StreamCheckResult> TestStreamAsync(
        string rawUrl,
        CancellationToken cancellationToken = default) =>
        TestStreamInternalAsync(rawUrl, depth: 0, cancellationToken);

    private async Task<StreamCheckResult> TestStreamInternalAsync(
        string rawUrl,
        int depth,
        CancellationToken cancellationToken)
    {
        var url = (rawUrl ?? string.Empty).Trim();
        if (!IsValidStreamUrl(url))
        {
            return new StreamCheckResult(
                Ok: false,
                ResolvedUrl: url,
                ContentType: string.Empty,
                StatusCode: null,
                ErrorMessage: "Bitte eine gültige Internetadresse (http:// oder https://) angeben.");
        }

        if (IsDisallowedLocalHost(url))
        {
            return new StreamCheckResult(
                Ok: false,
                ResolvedUrl: url,
                ContentType: string.Empty,
                StatusCode: null,
                ErrorMessage: "Lokale Netzwerkadressen sind als Webradio nicht zulässig.");
        }

        var client = _httpClientFactory.CreateClient(HttpClientName);

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(7));

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("JukePICloud/3.0");
            request.Headers.TryAddWithoutValidation("Icy-MetaData", "1");

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            var statusCode = (int)response.StatusCode;
            var contentType = (response.Content.Headers.ContentType?.MediaType ?? string.Empty).Trim().ToLowerInvariant();
            var resolvedUrl = response.RequestMessage?.RequestUri?.ToString() ?? url;

            if (!response.IsSuccessStatusCode)
            {
                return new StreamCheckResult(
                    Ok: false,
                    ResolvedUrl: resolvedUrl,
                    ContentType: contentType,
                    StatusCode: statusCode,
                    ErrorMessage: "Der Sender antwortet nicht.");
            }

            var isPlaylist =
                contentType.Contains("mpegurl", StringComparison.Ordinal) ||
                contentType.Contains("scpls", StringComparison.Ordinal) ||
                resolvedUrl.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase) ||
                resolvedUrl.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                resolvedUrl.EndsWith(".pls", StringComparison.OrdinalIgnoreCase);

            if (isPlaylist && depth < 2)
            {
                var body = await ReadBoundedTextAsync(response.Content, maxBytes: 64 * 1024, cts.Token);
                var nested = ResolvePlaylistUrl(resolvedUrl, body);
                if (!string.IsNullOrEmpty(nested) && !string.Equals(nested, url, StringComparison.OrdinalIgnoreCase))
                {
                    return await TestStreamInternalAsync(nested, depth + 1, cancellationToken);
                }
            }

            return new StreamCheckResult(
                Ok: true,
                ResolvedUrl: resolvedUrl,
                ContentType: string.IsNullOrEmpty(contentType) ? "audio/mpeg" : contentType,
                StatusCode: statusCode,
                ErrorMessage: string.Empty);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new StreamCheckResult(
                Ok: false,
                ResolvedUrl: url,
                ContentType: string.Empty,
                StatusCode: null,
                ErrorMessage: "Der Sender antwortet nicht rechtzeitig.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new StreamCheckResult(
                Ok: false,
                ResolvedUrl: url,
                ContentType: string.Empty,
                StatusCode: null,
                ErrorMessage: "Sender nicht erreichbar.");
        }
    }

    private static bool IsDisallowedLocalHost(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return true;
        }

        var host = uri.Host.Trim().ToLowerInvariant();
        if (host is "localhost" or "127.0.0.1" or "::1" or "0.0.0.0" ||
            host.EndsWith(".local", StringComparison.Ordinal) ||
            host.EndsWith(".internal", StringComparison.Ordinal))
        {
            return true;
        }

        if (IPAddress.TryParse(host, out var ip))
        {
            return IsPrivateOrLoopbackIp(ip);
        }

        return false;
    }

    private static bool IsPrivateOrLoopbackIp(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip))
        {
            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = ip.GetAddressBytes();
            return bytes[0] == 10 ||
                   bytes[0] == 127 ||
                   (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||
                   (bytes[0] == 192 && bytes[1] == 168) ||
                   (bytes[0] == 169 && bytes[1] == 254);
        }

        return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal;
    }

    private static async Task<string> ReadBoundedTextAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        var buffer = new byte[maxBytes];
        var total = 0;
        while (total < maxBytes)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, maxBytes - total), ct);
            if (read == 0)
            {
                break;
            }
            total += read;
        }

        return System.Text.Encoding.UTF8.GetString(buffer, 0, total);
    }

    private static string GetStringProp(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String
            ? (el.GetString() ?? string.Empty).Trim()
            : string.Empty;

    private static int GetIntProp(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var val)
            ? val
            : 0;
}
