using System.Text.Json;
using SkiaSharp;

namespace JukePI.DesktopImporter.Core.Services;

public sealed class CoverProcessor
{
    public const int TargetSize = 600;
    public const int JpegQuality = 90;

    private readonly HttpClient _httpClient;

    public CoverProcessor(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public static byte[] ProcessToSquareJpeg(byte[] rawImageBytes, int targetSize = TargetSize)
    {
        if (rawImageBytes is null || rawImageBytes.Length == 0)
        {
            throw new InvalidDataException("Cover-Bilddaten sind leer.");
        }

        using var sourceBitmap = SKBitmap.Decode(rawImageBytes);
        if (sourceBitmap is null || sourceBitmap.Width <= 0 || sourceBitmap.Height <= 0)
        {
            throw new InvalidDataException("Ungültiges Bildformat. Unterstützt werden JPG, PNG und WebP.");
        }

        var cropSide = Math.Min(sourceBitmap.Width, sourceBitmap.Height);
        var cropLeft = (sourceBitmap.Width - cropSide) / 2;
        var cropTop = (sourceBitmap.Height - cropSide) / 2;
        var srcRect = new SKRect(cropLeft, cropTop, cropLeft + cropSide, cropTop + cropSide);
        var dstRect = new SKRect(0, 0, targetSize, targetSize);

        var info = new SKImageInfo(targetSize, targetSize, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using var surface = SKSurface.Create(info)
            ?? throw new InvalidOperationException("SkiaSharp-Zeichenfläche konnte nicht erstellt werden.");

        var canvas = surface.Canvas;
        canvas.Clear(new SKColor(22, 26, 35));

        using var sourceImage = SKImage.FromBitmap(sourceBitmap);
        using var paint = new SKPaint { IsAntialias = true };
        var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
        canvas.DrawImage(sourceImage, srcRect, dstRect, sampling, paint);
        canvas.Flush();

        using var output = surface.Snapshot();
        using var encoded = output.Encode(SKEncodedImageFormat.Jpeg, JpegQuality)
            ?? throw new InvalidOperationException("Cover-JPEG konnte nicht kodiert werden.");
        return encoded.ToArray();
    }

    public static byte[] GenerateFallbackCover(string title, string artist, int size = TargetSize)
    {
        var cleanTitle = string.IsNullOrWhiteSpace(title) ? "JukePI" : title.Trim();
        var cleanArtist = (artist ?? string.Empty).Trim();

        var info = new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using var surface = SKSurface.Create(info)
            ?? throw new InvalidOperationException("SkiaSharp-Zeichenfläche konnte nicht erstellt werden.");

        var canvas = surface.Canvas;
        using (var bgPaint = new SKPaint
        {
            IsAntialias = true,
            Shader = SKShader.CreateLinearGradient(
                new SKPoint(0, 0),
                new SKPoint(size, size),
                [new SKColor(34, 48, 86), new SKColor(18, 21, 28)],
                SKShaderTileMode.Clamp)
        })
        {
            canvas.DrawRect(0, 0, size, size, bgPaint);
        }

        using (var outerRing = new SKPaint { IsAntialias = true, Color = new SKColor(43, 125, 233, 56) })
        {
            canvas.DrawCircle(size / 2f, size * 0.36f, size * 0.19f, outerRing);
        }

        var initial = char.ToUpperInvariant(cleanTitle[0]).ToString();
        using var typeface = SKTypeface.FromFamilyName("Segoe UI") ?? SKTypeface.Default;
        using var initialFont = new SKFont(typeface, size * 0.19f);
        using var textPaint = new SKPaint { IsAntialias = true, Color = new SKColor(241, 245, 249) };
        canvas.DrawText(initial, size / 2f, size * 0.43f, SKTextAlign.Center, initialFont, textPaint);

        var displayTitle = cleanTitle.Length > 26 ? cleanTitle[..25] + "…" : cleanTitle;
        using var titleFont = new SKFont(typeface, size * 0.055f);
        canvas.DrawText(displayTitle, size / 2f, size * 0.72f, SKTextAlign.Center, titleFont, textPaint);

        if (!string.IsNullOrEmpty(cleanArtist))
        {
            var displayArtist = cleanArtist.Length > 34 ? cleanArtist[..33] + "…" : cleanArtist;
            using var artistFont = new SKFont(typeface, size * 0.038f);
            using var subPaint = new SKPaint { IsAntialias = true, Color = new SKColor(148, 163, 184) };
            canvas.DrawText(displayArtist, size / 2f, size * 0.80f, SKTextAlign.Center, artistFont, subPaint);
        }

        canvas.Flush();
        using var snap = surface.Snapshot();
        using var encoded = snap.Encode(SKEncodedImageFormat.Jpeg, JpegQuality);
        return encoded.ToArray();
    }

    public async Task<byte[]?> DownloadImageBytesAsync(string? imageUrl, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(imageUrl)) return null;
        if (!Uri.TryCreate(imageUrl.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.UserAgent.ParseAdd("JukePIMediaImporter/2.0");
            using var resp = await _httpClient.SendAsync(req, cts.Token);
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadAsByteArrayAsync(cts.Token);
        }
        catch
        {
            return null;
        }
    }

    public async Task<byte[]?> LookupCoverOnlineAsync(
        string title,
        string? artist,
        CancellationToken cancellationToken = default)
    {
        var term = string.Join(" ", new[] { artist?.Trim(), title?.Trim() }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (string.IsNullOrWhiteSpace(term)) return null;

        // 1. iTunes Search API (DE, 600x600 square)
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(8));

            var url = $"https://itunes.apple.com/search?term={Uri.EscapeDataString(term)}&entity=album&country=de&limit=4";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd("JukePIMediaImporter/2.0");
            using var resp = await _httpClient.SendAsync(req, cts.Token);
            if (resp.IsSuccessStatusCode)
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token);
                if (doc.RootElement.TryGetProperty("results", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in arr.EnumerateArray())
                    {
                        var artUrl = item.TryGetProperty("artworkUrl100", out var a) ? a.GetString() : null;
                        if (string.IsNullOrWhiteSpace(artUrl)) continue;
                        var highRes = artUrl.Replace("100x100bb", "600x600bb", StringComparison.OrdinalIgnoreCase);
                        var bytes = await DownloadImageBytesAsync(highRes, cts.Token);
                        if (bytes is { Length: > 0 })
                        {
                            return ProcessToSquareJpeg(bytes);
                        }
                    }
                }
            }
        }
        catch
        {
            // Fallback to MusicBrainz below
        }

        // 2. MusicBrainz + Cover Art Archive
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(8));

            var mbUrl = $"https://musicbrainz.org/ws/2/release-group/?query={Uri.EscapeDataString(term)}&fmt=json&limit=3";
            using var req = new HttpRequestMessage(HttpMethod.Get, mbUrl);
            req.Headers.UserAgent.ParseAdd("JukePIMediaImporter/2.0 (https://github.com/jukepi)");
            using var resp = await _httpClient.SendAsync(req, cts.Token);
            if (resp.IsSuccessStatusCode)
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token);
                if (doc.RootElement.TryGetProperty("release-groups", out var groups) && groups.ValueKind == JsonValueKind.Array)
                {
                    foreach (var grp in groups.EnumerateArray())
                    {
                        var mbid = grp.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                        if (string.IsNullOrWhiteSpace(mbid)) continue;
                        var bytes = await DownloadImageBytesAsync($"https://coverartarchive.org/release-group/{mbid}/front-500", cts.Token);
                        if (bytes is { Length: > 0 })
                        {
                            return ProcessToSquareJpeg(bytes);
                        }
                    }
                }
            }
        }
        catch
        {
            // No cover found online
        }

        return null;
    }
}
