using System.Globalization;
using System.Reflection;

namespace JukePI.Shared.Localization;

/// <summary>
/// Thread-safe JSON-backed localizer with BCP-47 fallback chain:
/// exact tag -> primary subtag -> "en" -> "[key]" sentinel.
/// </summary>
public sealed class JsonLocalizer : ILocalizer
{
    private readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> _catalogs;
    private readonly object _lock = new();
    private string _requestedTag;
    private string _language;
    private CultureInfo _culture;

    public JsonLocalizer(Assembly catalogAssembly, string? initialLanguage = null)
        : this(JsonCatalogLoader.LoadFromAssembly(catalogAssembly), initialLanguage)
    {
    }

    public JsonLocalizer(
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> catalogs,
        string? initialLanguage = null)
    {
        _catalogs = catalogs ?? throw new ArgumentNullException(nameof(catalogs));
        _requestedTag = NormalizeTag(initialLanguage);
        _language = SupportedLanguages.NormalizeOrFallback(initialLanguage, SupportedLanguages.DefaultLanguage);
        _culture = ResolveCulture(_requestedTag, _language);
    }

    public string Language
    {
        get
        {
            lock (_lock) return _language;
        }
    }

    public CultureInfo Culture
    {
        get
        {
            lock (_lock) return _culture;
        }
    }

    public string this[string key] => Get(key);

    public bool SetLanguage(string? languageTag)
    {
        var nextTag = NormalizeTag(languageTag);
        var nextLang = SupportedLanguages.NormalizeOrFallback(languageTag, SupportedLanguages.DefaultLanguage);
        var nextCulture = ResolveCulture(nextTag, nextLang);

        lock (_lock)
        {
            if (string.Equals(_requestedTag, nextTag, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(_language, nextLang, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            _requestedTag = nextTag;
            _language = nextLang;
            _culture = nextCulture;
            return true;
        }
    }

    public string Get(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return string.Empty;

        string requestedTag;
        string activeLanguage;
        lock (_lock)
        {
            requestedTag = _requestedTag;
            activeLanguage = _language;
        }

        if (TryLookup(requestedTag, key, out var value))
            return value;

        var dashIndex = requestedTag.IndexOf('-');
        if (dashIndex > 0)
        {
            var primary = requestedTag[..dashIndex];
            if (TryLookup(primary, key, out value))
                return value;
        }

        if (!string.Equals(activeLanguage, requestedTag, StringComparison.OrdinalIgnoreCase) &&
            TryLookup(activeLanguage, key, out value))
        {
            return value;
        }

        if (!string.Equals(activeLanguage, SupportedLanguages.DefaultLanguage, StringComparison.OrdinalIgnoreCase) &&
            TryLookup(SupportedLanguages.DefaultLanguage, key, out value))
        {
            return value;
        }

        return $"[{key}]";
    }

    public string Format(string key, params object?[] args)
    {
        var template = Get(key);
        if (args.Length == 0 || (template.StartsWith('[') && template.EndsWith(']') && template.Length == key.Length + 2))
            return template;

        try
        {
            return string.Format(Culture, template, args);
        }
        catch (FormatException)
        {
            return template;
        }
    }

    public string Plural(string baseKey, long count, params object?[] extraArgs)
    {
        var key = Math.Abs(count) == 1 ? $"{baseKey}.one" : $"{baseKey}.other";
        if (extraArgs.Length == 0)
            return Format(key, count);

        var allArgs = new object?[extraArgs.Length + 1];
        allArgs[0] = count;
        Array.Copy(extraArgs, 0, allArgs, 1, extraArgs.Length);
        return Format(key, allArgs);
    }

    private bool TryLookup(string langTag, string key, out string value)
    {
        value = string.Empty;
        if (string.IsNullOrWhiteSpace(langTag))
            return false;

        if (_catalogs.TryGetValue(langTag, out var catalog) &&
            catalog.TryGetValue(key, out var found) &&
            !string.IsNullOrEmpty(found))
        {
            value = found;
            return true;
        }

        return false;
    }

    private static string NormalizeTag(string? raw)
        => string.IsNullOrWhiteSpace(raw) ? SupportedLanguages.DefaultLanguage : raw.Trim().Replace('_', '-').ToLowerInvariant();

    private static CultureInfo ResolveCulture(string requestedTag, string normalizedLanguage)
    {
        if (!string.IsNullOrWhiteSpace(requestedTag) && requestedTag.Contains('-'))
        {
            try
            {
                return CultureInfo.GetCultureInfo(requestedTag);
            }
            catch (CultureNotFoundException)
            {
                // Fall back to registered culture
            }
        }

        return SupportedLanguages.GetCulture(normalizedLanguage);
    }
}
