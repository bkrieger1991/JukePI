using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;

namespace JukePI.Shared.Localization;

/// <summary>
/// Loads embedded UTF-8 JSON translation catalogs (Locales/&lt;lang&gt;.json) from an assembly.
/// Supports both flat dotted keys and nested JSON objects.
/// </summary>
public static class JsonCatalogLoader
{
    private static readonly ConcurrentDictionary<Assembly, IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>> AssemblyCache = new();

    public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> LoadFromAssembly(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        return AssemblyCache.GetOrAdd(assembly, LoadFromAssemblyUncached);
    }

    public static IReadOnlyDictionary<string, string> ParseJson(string json)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json))
            return result;

        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        });

        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new JsonException("Locale catalog root must be a JSON object.");

        FlattenObject(doc.RootElement, prefix: string.Empty, result);
        return result;
    }

    private static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> LoadFromAssemblyUncached(Assembly assembly)
    {
        var catalogs = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var resourceName in assembly.GetManifestResourceNames())
        {
            if (!TryExtractLanguageCode(resourceName, out var langCode))
                continue;

            using var stream = assembly.GetManifestResourceStream(resourceName);
            if (stream is null)
                continue;

            using var reader = new StreamReader(stream);
            var json = reader.ReadToEnd();
            catalogs[langCode] = ParseJson(json);
        }

        return catalogs;
    }

    private static bool TryExtractLanguageCode(string resourceName, out string langCode)
    {
        langCode = string.Empty;
        if (!resourceName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            return false;

        const string marker = ".Locales.";
        var idx = resourceName.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
        string filePart;
        if (idx >= 0)
        {
            filePart = resourceName[(idx + marker.Length)..^5];
        }
        else if (resourceName.StartsWith("Locales.", StringComparison.OrdinalIgnoreCase))
        {
            filePart = resourceName["Locales.".Length..^5];
        }
        else
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(filePart) || filePart.Contains('.'))
            return false;

        langCode = filePart.Replace('_', '-').ToLowerInvariant();
        return true;
    }

    private static void FlattenObject(JsonElement element, string prefix, Dictionary<string, string> target)
    {
        foreach (var property in element.EnumerateObject())
        {
            var key = string.IsNullOrEmpty(prefix) ? property.Name : $"{prefix}.{property.Name}";
            switch (property.Value.ValueKind)
            {
                case JsonValueKind.Object:
                    FlattenObject(property.Value, key, target);
                    break;
                case JsonValueKind.String:
                    target[key] = property.Value.GetString() ?? string.Empty;
                    break;
                default:
                    target[key] = property.Value.ToString();
                    break;
            }
        }
    }
}
