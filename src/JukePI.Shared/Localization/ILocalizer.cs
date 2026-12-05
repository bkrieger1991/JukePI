using System.Globalization;

namespace JukePI.Shared.Localization;

/// <summary>
/// Per-app localization interface backed by JSON catalogs.
/// </summary>
public interface ILocalizer
{
    string Language { get; }
    CultureInfo Culture { get; }
    string this[string key] { get; }
    string Get(string key);
    string Format(string key, params object?[] args);
    string Plural(string baseKey, long count, params object?[] extraArgs);
}
