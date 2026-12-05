namespace JukePI.Shared.Localization;

/// <summary>
/// Supported UI clock/time display formats.
/// Persisted config and alarm times always remain 24-hour "HH:mm".
/// </summary>
public static class TimeFormatMode
{
    public const string Hour24 = "24h";
    public const string Hour12 = "12h";
    public const string Default = Hour24;

    public static string Normalize(string? value, string defaultMode = Default)
    {
        var clean = (value ?? string.Empty).Trim().ToLowerInvariant();
        if (clean == Hour12)
            return Hour12;
        if (clean == Hour24)
            return Hour24;

        var fallback = (defaultMode ?? Default).Trim().ToLowerInvariant();
        return fallback == Hour12 ? Hour12 : Hour24;
    }

    public static bool Is12Hour(string? value)
        => string.Equals(Normalize(value), Hour12, StringComparison.Ordinal);
}
