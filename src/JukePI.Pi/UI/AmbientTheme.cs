using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace JukePI.Pi.UI;

/// <summary>
/// Dynamic background, card tint, accent, and cover glow palette derived from album art.
/// Mirrors jukepi/ui/ambient_theme.py.
/// </summary>
public sealed record AmbientPalette(
    Color BgTop,
    Color BgBottom,
    Color CardTint,
    Color AccentColor,
    Color CoverGlow)
{
    public static readonly AmbientPalette Default = new(
        BgTop: Color.FromRgb(16, 20, 26),       // #10141A
        BgBottom: Color.FromRgb(12, 16, 22),    // #0C1016
        CardTint: Color.FromRgb(22, 26, 35),    // #161A23
        AccentColor: Color.FromRgb(0, 210, 210),// #00D2D2
        CoverGlow: Color.FromRgb(0, 140, 255)); // #008CFF
}

public static class AmbientTheme
{
    private const int SampleSize = 24;
    private const int HueBins = 12;
    private const int MaxCacheEntries = 12;

    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, AmbientPalette> PaletteCache = new(StringComparer.Ordinal);
    private static readonly LinkedList<string> CacheOrder = new();

    public static Color LerpColor(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return Color.FromArgb(
            (byte)Math.Round(a.A + (b.A - a.A) * t),
            (byte)Math.Round(a.R + (b.R - a.R) * t),
            (byte)Math.Round(a.G + (b.G - a.G) * t),
            (byte)Math.Round(a.B + (b.B - a.B) * t));
    }

    public static AmbientPalette BlendPalettes(AmbientPalette from, AmbientPalette to, double t)
    {
        return new AmbientPalette(
            LerpColor(from.BgTop, to.BgTop, t),
            LerpColor(from.BgBottom, to.BgBottom, t),
            LerpColor(from.CardTint, to.CardTint, t),
            LerpColor(from.AccentColor, to.AccentColor, t),
            LerpColor(from.CoverGlow, to.CoverGlow, t));
    }

    public static double RelativeLuminance(Color c)
    {
        static double Linearize(byte v)
        {
            var s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Linearize(c.R) + 0.7152 * Linearize(c.G) + 0.0722 * Linearize(c.B);
    }

    public static double ContrastRatio(Color c1, Color c2)
    {
        var l1 = RelativeLuminance(c1);
        var l2 = RelativeLuminance(c2);
        var lighter = Math.Max(l1, l2);
        var darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    public static AmbientPalette ExtractAmbientPalette(string? coverPath)
    {
        if (string.IsNullOrWhiteSpace(coverPath) || !File.Exists(coverPath))
            return AmbientPalette.Default;

        string cacheKey;
        try
        {
            var mtime = File.GetLastWriteTimeUtc(coverPath).Ticks;
            cacheKey = $"{coverPath}:{mtime}";
        }
        catch
        {
            return AmbientPalette.Default;
        }

        lock (CacheLock)
        {
            if (PaletteCache.TryGetValue(cacheKey, out var cached))
                return cached;
        }

        var palette = ComputePaletteFromFile(coverPath);

        lock (CacheLock)
        {
            if (!PaletteCache.ContainsKey(cacheKey))
            {
                if (CacheOrder.Count >= MaxCacheEntries && CacheOrder.First is { } oldest)
                {
                    PaletteCache.Remove(oldest.Value);
                    CacheOrder.RemoveFirst();
                }

                PaletteCache[cacheKey] = palette;
                CacheOrder.AddLast(cacheKey);
            }
        }

        return palette;
    }

    public static AmbientPalette ExtractAmbientPaletteFromRgbPixels(ReadOnlySpan<(byte R, byte G, byte B)> pixels)
    {
        if (pixels.IsEmpty)
            return AmbientPalette.Default;

        var binWeights = new double[HueBins];
        var binHueSum = new double[HueBins];
        var binSatSum = new double[HueBins];
        var binValSum = new double[HueBins];
        var binCounts = new int[HueBins];

        foreach (var (r, g, b) in pixels)
        {
            RgbToHsv(r, g, b, out var h, out var s, out var v);

            if (v < 0.12)
                continue;
            if (v > 0.94 && s < 0.15)
                continue;
            if (s < 0.12)
                continue;

            var binIdx = Math.Clamp((int)(h * HueBins), 0, HueBins - 1);
            var weight = s * (0.4 + 0.6 * v);

            binWeights[binIdx] += weight;
            binHueSum[binIdx] += h * weight;
            binSatSum[binIdx] += s * weight;
            binValSum[binIdx] += v * weight;
            binCounts[binIdx] += 1;
        }

        var bestBin = -1;
        var bestWeight = 0.0;
        for (var i = 0; i < HueBins; i++)
        {
            if (binWeights[i] > bestWeight)
            {
                bestWeight = binWeights[i];
                bestBin = i;
            }
        }

        if (bestBin < 0 || binWeights[bestBin] <= 0.0 || binCounts[bestBin] == 0)
            return AmbientPalette.Default;

        var domHue = binHueSum[bestBin] / binWeights[bestBin];
        var domSat = binSatSum[bestBin] / binWeights[bestBin];

        // 1. Background top & bottom (dark, rich tint, clamped by relative luminance)
        var bgTop = HsvToColor(domHue, Math.Clamp(domSat * 0.65, 0.25, 0.62), 0.19);
        bgTop = ClampDarkLuminance(bgTop, 0.045);

        var bgBottom = HsvToColor(domHue, Math.Clamp(domSat * 0.72, 0.28, 0.68), 0.12);
        bgBottom = ClampDarkLuminance(bgBottom, 0.030);

        // 2. Card tint
        var cardTint = HsvToColor(domHue, Math.Clamp(domSat * 0.50, 0.18, 0.45), 0.21);
        cardTint = ClampDarkLuminance(cardTint, 0.055);

        // 3. Accent color (bright, readable on bgTop)
        var accent = HsvToColor(domHue, Math.Clamp(domSat * 0.95, 0.55, 0.95), 0.90);
        if (ContrastRatio(accent, bgTop) < 4.5)
            accent = HsvToColor(domHue, Math.Clamp(domSat * 0.75, 0.40, 0.80), 0.96);

        // 4. Cover glow
        var coverGlow = HsvToColor(domHue, Math.Clamp(domSat * 0.90, 0.45, 0.90), 0.85);

        return new AmbientPalette(bgTop, bgBottom, cardTint, accent, coverGlow);
    }

    private static AmbientPalette ComputePaletteFromFile(string coverPath)
    {
        try
        {
            using var stream = File.OpenRead(coverPath);
            using var bitmap = Bitmap.DecodeToWidth(stream, SampleSize);
            if (bitmap.PixelSize.Width <= 0 || bitmap.PixelSize.Height <= 0)
                return AmbientPalette.Default;

            using var writeable = new WriteableBitmap(
                new PixelSize(SampleSize, SampleSize),
                new Vector(96, 96),
                PixelFormat.Bgra8888,
                AlphaFormat.Unpremul);

            using (var rtb = new RenderTargetBitmap(new PixelSize(SampleSize, SampleSize)))
            {
                using (var ctx = rtb.CreateDrawingContext(true))
                {
                    ctx.DrawImage(
                        bitmap,
                        new Rect(0, 0, bitmap.PixelSize.Width, bitmap.PixelSize.Height),
                        new Rect(0, 0, SampleSize, SampleSize));
                }

                using var fb = writeable.Lock();
                rtb.CopyPixels(new PixelRect(0, 0, SampleSize, SampleSize), fb.Address, fb.RowBytes * SampleSize, fb.RowBytes);

                var bytes = new byte[fb.RowBytes * SampleSize];
                Marshal.Copy(fb.Address, bytes, 0, bytes.Length);

                var pixels = new (byte R, byte G, byte B)[SampleSize * SampleSize];
                var idx = 0;
                for (var y = 0; y < SampleSize; y++)
                {
                    var rowOffset = y * fb.RowBytes;
                    for (var x = 0; x < SampleSize; x++)
                    {
                        var offset = rowOffset + x * 4;
                        var b = bytes[offset];
                        var g = bytes[offset + 1];
                        var r = bytes[offset + 2];
                        pixels[idx++] = (r, g, b);
                    }
                }

                return ExtractAmbientPaletteFromRgbPixels(pixels);
            }
        }
        catch
        {
            return AmbientPalette.Default;
        }
    }

    private static Color ClampDarkLuminance(Color c, double maxLuminance)
    {
        var lum = RelativeLuminance(c);
        if (lum <= maxLuminance || lum <= 0.0)
            return c;

        var factor = Math.Sqrt(maxLuminance / lum);
        return Color.FromRgb(
            (byte)Math.Clamp((int)Math.Round(c.R * factor), 0, 255),
            (byte)Math.Clamp((int)Math.Round(c.G * factor), 0, 255),
            (byte)Math.Clamp((int)Math.Round(c.B * factor), 0, 255));
    }

    private static void RgbToHsv(byte rByte, byte gByte, byte bByte, out double h, out double s, out double v)
    {
        var r = rByte / 255.0;
        var g = gByte / 255.0;
        var b = bByte / 255.0;

        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;

        v = max;
        s = max <= 0.0 ? 0.0 : delta / max;

        if (delta <= 0.0)
        {
            h = 0.0;
            return;
        }

        if (Math.Abs(max - r) < 1e-9)
            h = ((g - b) / delta) % 6.0;
        else if (Math.Abs(max - g) < 1e-9)
            h = (b - r) / delta + 2.0;
        else
            h = (r - g) / delta + 4.0;

        h /= 6.0;
        if (h < 0.0)
            h += 1.0;
    }

    private static Color HsvToColor(double h, double s, double v)
    {
        h = ((h % 1.0) + 1.0) % 1.0;
        s = Math.Clamp(s, 0.0, 1.0);
        v = Math.Clamp(v, 0.0, 1.0);

        var c = v * s;
        var sector = h * 6.0;
        var x = c * (1.0 - Math.Abs(sector % 2.0 - 1.0));
        var m = v - c;

        double r, g, b;
        if (sector < 1) (r, g, b) = (c, x, 0.0);
        else if (sector < 2) (r, g, b) = (x, c, 0.0);
        else if (sector < 3) (r, g, b) = (0.0, c, x);
        else if (sector < 4) (r, g, b) = (0.0, x, c);
        else if (sector < 5) (r, g, b) = (x, 0.0, c);
        else (r, g, b) = (c, 0.0, x);

        return Color.FromRgb(
            (byte)Math.Clamp((int)Math.Round((r + m) * 255.0), 0, 255),
            (byte)Math.Clamp((int)Math.Round((g + m) * 255.0), 0, 255),
            (byte)Math.Clamp((int)Math.Round((b + m) * 255.0), 0, 255));
    }
}
