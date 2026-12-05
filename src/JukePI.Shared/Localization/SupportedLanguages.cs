using System.Globalization;

namespace JukePI.Shared.Localization;

/// <summary>
/// Central registry of supported UI languages and BCP-47 resolution helpers.
/// </summary>
public static class SupportedLanguages
{
    /// <summary>
    /// Technical fallback language used when a key or language is unknown.
    /// </summary>
    public const string DefaultLanguage = "en";

    /// <summary>
    /// Default language for legacy configs and migrated households without an explicit language setting.
    /// </summary>
    public const string LegacyDefaultLanguage = "de";

    public static readonly IReadOnlyList<LanguageInfo> All =
    [
        new("de", "Deutsch", "German", "de-DE"),
        new("en", "English", "English", "en-US")
    ];

    private static readonly Dictionary<string, LanguageInfo> ByCode =
        All.ToDictionary(l => l.Code, StringComparer.OrdinalIgnoreCase);

    public static bool IsSupported(string? code)
        => TryResolveExactOrPrimary(code, out _);

    public static LanguageInfo Get(string? code, string defaultCode = DefaultLanguage)
    {
        var normalized = NormalizeOrFallback(code, defaultCode);
        return ByCode[normalized];
    }

    public static CultureInfo GetCulture(string? code, string defaultCode = DefaultLanguage)
        => Get(code, defaultCode).Culture;

    /// <summary>
    /// Normalizes a language tag (e.g. "en-GB", "de_DE", "DE") to a supported language code.
    /// Resolution order: exact tag match -> primary subtag -> defaultCode -> "en".
    /// </summary>
    public static string NormalizeOrFallback(string? code, string defaultCode = DefaultLanguage)
    {
        if (TryResolveExactOrPrimary(code, out var resolved))
            return resolved;

        if (TryResolveExactOrPrimary(defaultCode, out var fallback))
            return fallback;

        return DefaultLanguage;
    }

    /// <summary>
    /// Selects the highest-priority supported language from an HTTP Accept-Language header.
    /// </summary>
    public static string ResolveFromAcceptLanguage(string? acceptLanguageHeader, string defaultCode = DefaultLanguage)
    {
        if (string.IsNullOrWhiteSpace(acceptLanguageHeader))
            return NormalizeOrFallback(null, defaultCode);

        var candidates = new List<(string Tag, double Quality, int Index)>();
        var parts = acceptLanguageHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        for (var i = 0; i < parts.Length; i++)
        {
            var segments = parts[i].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (segments.Length == 0 || string.IsNullOrWhiteSpace(segments[0]))
                continue;

            var tag = segments[0];
            var quality = 1.0;

            for (var s = 1; s < segments.Length; s++)
            {
                if (segments[s].StartsWith("q=", StringComparison.OrdinalIgnoreCase) &&
                    double.TryParse(segments[s][2..], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsedQ))
                {
                    quality = Math.Clamp(parsedQ, 0.0, 1.0);
                }
            }

            if (quality > 0.0)
                candidates.Add((tag, quality, i));
        }

        foreach (var candidate in candidates.OrderByDescending(c => c.Quality).ThenBy(c => c.Index))
        {
            if (TryResolveExactOrPrimary(candidate.Tag, out var resolved))
                return resolved;
        }

        return NormalizeOrFallback(null, defaultCode);
    }

    private static bool TryResolveExactOrPrimary(string? raw, out string resolved)
    {
        resolved = DefaultLanguage;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var clean = raw.Trim().Replace('_', '-');
        if (ByCode.TryGetValue(clean, out var exact))
        {
            resolved = exact.Code;
            return true;
        }

        var dashIndex = clean.IndexOf('-');
        if (dashIndex > 0)
        {
            var primary = clean[..dashIndex];
            if (ByCode.TryGetValue(primary, out var primaryMatch))
            {
                resolved = primaryMatch.Code;
                return true;
            }
        }

        return false;
    }
}
