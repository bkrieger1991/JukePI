using System.Reflection;
using System.Text.RegularExpressions;

namespace JukePI.Shared.Localization;

/// <summary>
/// Automated parity validator for per-app embedded JSON translation catalogs.
/// Verifies 1:1 key parity, matching format placeholders, and non-empty values.
/// </summary>
public static partial class LocaleCatalogValidator
{
    [GeneratedRegex(@"(?<!\{)\{(\d+)(?:[^}]*)\}(?!\})")]
    private static partial Regex PlaceholderRegex();

    public static IReadOnlyList<string> ValidateAssemblyCatalogs(
        Assembly assembly,
        string referenceLanguage = SupportedLanguages.DefaultLanguage,
        IEnumerable<string>? requiredLanguages = null)
    {
        var catalogs = JsonCatalogLoader.LoadFromAssembly(assembly);
        return ValidateCatalogs(catalogs, referenceLanguage, requiredLanguages);
    }

    public static IReadOnlyList<string> ValidateCatalogs(
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> catalogs,
        string referenceLanguage = SupportedLanguages.DefaultLanguage,
        IEnumerable<string>? requiredLanguages = null)
    {
        var errors = new List<string>();
        var languages = (requiredLanguages ?? SupportedLanguages.All.Select(l => l.Code))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (!catalogs.TryGetValue(referenceLanguage, out var referenceCatalog) || referenceCatalog.Count == 0)
        {
            errors.Add($"Reference catalog '{referenceLanguage}.json' is missing or empty.");
            return errors;
        }

        foreach (var (key, value) in referenceCatalog)
        {
            if (string.IsNullOrWhiteSpace(value))
                errors.Add($"[{referenceLanguage}] Key '{key}' has an empty or whitespace-only translation.");
        }

        foreach (var lang in languages)
        {
            if (!catalogs.TryGetValue(lang, out var catalog) || catalog.Count == 0)
            {
                errors.Add($"Required catalog '{lang}.json' is missing or empty.");
                continue;
            }

            if (string.Equals(lang, referenceLanguage, StringComparison.OrdinalIgnoreCase))
                continue;

            foreach (var refKey in referenceCatalog.Keys.OrderBy(k => k, StringComparer.Ordinal))
            {
                if (!catalog.TryGetValue(refKey, out var translated))
                {
                    errors.Add($"[{lang}] Missing key '{refKey}' (present in '{referenceLanguage}').");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(translated))
                {
                    errors.Add($"[{lang}] Key '{refKey}' has an empty or whitespace-only translation.");
                    continue;
                }

                var refPlaceholders = ExtractPlaceholders(referenceCatalog[refKey]);
                var langPlaceholders = ExtractPlaceholders(translated);
                if (!refPlaceholders.SetEquals(langPlaceholders))
                {
                    errors.Add(
                        $"[{lang}] Key '{refKey}' placeholder mismatch: expected {{{string.Join(", ", refPlaceholders)}}} from '{referenceLanguage}', got {{{string.Join(", ", langPlaceholders)}}}.");
                }
            }

            foreach (var extraKey in catalog.Keys.OrderBy(k => k, StringComparer.Ordinal))
            {
                if (!referenceCatalog.ContainsKey(extraKey))
                    errors.Add($"[{lang}] Orphan key '{extraKey}' not present in '{referenceLanguage}'.");
            }
        }

        return errors;
    }

    private static SortedSet<string> ExtractPlaceholders(string template)
    {
        var set = new SortedSet<string>(StringComparer.Ordinal);
        foreach (Match match in PlaceholderRegex().Matches(template))
        {
            set.Add(match.Groups[1].Value);
        }
        return set;
    }
}
