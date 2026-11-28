using System.Security.Cryptography;
using SkiaSharp;

namespace JoniBox.Cloud.Web.Media;

public sealed record ProcessedCoverImage(
    byte[] JpegBytes,
    string Sha256Hex,
    int Width,
    int Height);

public static class CoverImageProcessor
{
    public const int TargetSize = 600;
    public const int JpegQuality = 88;
    public const long MaxInputBytes = 10L * 1024 * 1024; // 10 MiB

    /// <summary>
    /// Decodes an uploaded cover image (JPEG/PNG/WebP/BMP), center-crops it to a square,
    /// scales to 600x600, and encodes as JPEG.
    /// </summary>
    public static async Task<ProcessedCoverImage> ProcessToSquareJpegAsync(
        Stream imageStream,
        CancellationToken cancellationToken = default)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[64 * 1024];
        long total = 0;
        int read;
        while ((read = await imageStream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            total += read;
            if (total > MaxInputBytes)
            {
                throw new InvalidDataException("Die Cover-Datei ist zu groß (maximal 10 MB erlaubt).");
            }
            ms.Write(buffer, 0, read);
        }

        if (total == 0)
        {
            throw new InvalidDataException("Die hochgeladene Cover-Datei ist leer.");
        }

        return ProcessToSquareJpeg(ms.ToArray());
    }

    public static ProcessedCoverImage ProcessToSquareJpeg(byte[] rawImageBytes)
    {
        if (rawImageBytes.Length == 0)
        {
            throw new InvalidDataException("Die hochgeladene Cover-Datei ist leer.");
        }

        using var sourceBitmap = SKBitmap.Decode(rawImageBytes);
        if (sourceBitmap is null || sourceBitmap.Width <= 0 || sourceBitmap.Height <= 0)
        {
            throw new InvalidDataException("Ungültiges Bildformat. Bitte lade ein JPG-, PNG- oder WebP-Bild hoch.");
        }

        var cropSide = Math.Min(sourceBitmap.Width, sourceBitmap.Height);
        var cropLeft = (sourceBitmap.Width - cropSide) / 2;
        var cropTop = (sourceBitmap.Height - cropSide) / 2;
        var srcRect = new SKRect(cropLeft, cropTop, cropLeft + cropSide, cropTop + cropSide);
        var dstRect = new SKRect(0, 0, TargetSize, TargetSize);

        var info = new SKImageInfo(TargetSize, TargetSize, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using var surface = SKSurface.Create(info);
        if (surface is null)
        {
            throw new InvalidOperationException("SkiaSharp surface could not be allocated.");
        }

        var canvas = surface.Canvas;
        canvas.Clear(new SKColor(22, 26, 35));

        using var sourceImage = SKImage.FromBitmap(sourceBitmap);
        using var paint = new SKPaint { IsAntialias = true };
        var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
        canvas.DrawImage(sourceImage, srcRect, dstRect, sampling, paint);
        canvas.Flush();

        using var outputImage = surface.Snapshot();
        using var encoded = outputImage.Encode(SKEncodedImageFormat.Jpeg, JpegQuality);
        if (encoded is null)
        {
            throw new InvalidOperationException("Failed to encode normalized cover image as JPEG.");
        }

        var jpegBytes = encoded.ToArray();
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(jpegBytes));
        return new ProcessedCoverImage(jpegBytes, sha256, TargetSize, TargetSize);
    }

    /// <summary>
    /// Generates a deterministic dark-mode 600x600 JPEG fallback cover when no artwork is provided.
    /// </summary>
    public static ProcessedCoverImage GenerateFallbackCover(string title, string artist, bool isRadio)
    {
        var cleanTitle = string.IsNullOrWhiteSpace(title) ? "JoniBox" : title.Trim();
        var cleanArtist = (artist ?? string.Empty).Trim();

        var info = new SKImageInfo(TargetSize, TargetSize, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using var surface = SKSurface.Create(info);
        if (surface is null)
        {
            throw new InvalidOperationException("SkiaSharp surface could not be allocated.");
        }

        var canvas = surface.Canvas;

        var startColor = isRadio ? new SKColor(24, 58, 92) : new SKColor(34, 48, 86);
        var endColor = isRadio ? new SKColor(15, 23, 42) : new SKColor(18, 21, 28);
        using (var bgPaint = new SKPaint
        {
            IsAntialias = true,
            Shader = SKShader.CreateLinearGradient(
                new SKPoint(0, 0),
                new SKPoint(TargetSize, TargetSize),
                [startColor, endColor],
                SKShaderTileMode.Clamp)
        })
        {
            canvas.DrawRect(0, 0, TargetSize, TargetSize, bgPaint);
        }

        // Accent circle
        using (var circlePaint = new SKPaint
        {
            IsAntialias = true,
            Color = isRadio ? new SKColor(56, 189, 248, 46) : new SKColor(43, 125, 233, 52)
        })
        {
            canvas.DrawCircle(TargetSize / 2f, 215f, 110f, circlePaint);
        }

        var initial = char.ToUpperInvariant(cleanTitle[0]).ToString();
        using var typeface = SKTypeface.FromFamilyName("DejaVu Sans") ?? SKTypeface.Default;
        using var initialFont = new SKFont(typeface, 112f);
        using var initialPaint = new SKPaint { IsAntialias = true, Color = new SKColor(241, 245, 249) };
        canvas.DrawText(initial, TargetSize / 2f, 255f, SKTextAlign.Center, initialFont, initialPaint);

        var displayTitle = cleanTitle.Length > 26 ? cleanTitle[..25] + "…" : cleanTitle;
        using var titleFont = new SKFont(typeface, 32f);
        using var titlePaint = new SKPaint { IsAntialias = true, Color = new SKColor(241, 245, 249) };
        canvas.DrawText(displayTitle, TargetSize / 2f, 430f, SKTextAlign.Center, titleFont, titlePaint);

        if (!string.IsNullOrEmpty(cleanArtist))
        {
            var displayArtist = cleanArtist.Length > 34 ? cleanArtist[..33] + "…" : cleanArtist;
            using var artistFont = new SKFont(typeface, 22f);
            using var artistPaint = new SKPaint { IsAntialias = true, Color = new SKColor(148, 163, 184) };
            canvas.DrawText(displayArtist, TargetSize / 2f, 476f, SKTextAlign.Center, artistFont, artistPaint);
        }

        canvas.Flush();
        using var snapshot = surface.Snapshot();
        using var encoded = snapshot.Encode(SKEncodedImageFormat.Jpeg, JpegQuality);
        var jpegBytes = encoded.ToArray();
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(jpegBytes));
        return new ProcessedCoverImage(jpegBytes, sha256, TargetSize, TargetSize);
    }
}
