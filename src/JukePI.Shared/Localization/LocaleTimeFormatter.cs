using System.Globalization;

namespace JukePI.Shared.Localization;

/// <summary>
/// Formats times and dates for UI display according to the configured time format ("24h" / "12h") and culture.
/// Persisted storage and wire payloads remain strictly 24-hour "HH:mm".
/// </summary>
public static class LocaleTimeFormatter
{
    private static readonly string[] AcceptedTimeFormats =
    [
        "HH:mm",
        "H:mm",
        "HH:mm:ss",
        "H:mm:ss",
        "HH:mm:ss.fff",
        "H:mm:ss.fff"
    ];

    public static string NormalizeTimeFormat(string? value, string defaultMode = TimeFormatMode.Default)
        => TimeFormatMode.Normalize(value, defaultMode);

    public static string FormatTime(TimeOnly time, string? timeFormat, CultureInfo? culture = null)
    {
        if (TimeFormatMode.Is12Hour(timeFormat))
        {
            var effectiveCulture = culture ?? CultureInfo.InvariantCulture;
            // Some cultures (e.g. de-DE) have empty AM/PM designators; fall back to InvariantCulture so AM/PM is always shown in 12h mode.
            if (string.IsNullOrEmpty(effectiveCulture.DateTimeFormat.AMDesignator) ||
                string.IsNullOrEmpty(effectiveCulture.DateTimeFormat.PMDesignator))
            {
                effectiveCulture = CultureInfo.InvariantCulture;
            }

            return time.ToString("h:mm tt", effectiveCulture);
        }

        return time.ToString("HH:mm", CultureInfo.InvariantCulture);
    }

    public static string FormatTime(string? hhmm, string? timeFormat, CultureInfo? culture = null)
    {
        if (string.IsNullOrWhiteSpace(hhmm))
            return string.Empty;

        var trimmed = hhmm.Trim();
        if (TimeOnly.TryParseExact(trimmed, AcceptedTimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            return FormatTime(parsed, timeFormat, culture);

        return trimmed;
    }

    public static string FormatClock(DateTime dateTime, string? timeFormat, CultureInfo? culture = null)
        => FormatTime(TimeOnly.FromDateTime(dateTime), timeFormat, culture);

    public static string FormatClock(DateTimeOffset dateTime, string? timeFormat, CultureInfo? culture = null)
        => FormatTime(TimeOnly.FromDateTime(dateTime.LocalDateTime), timeFormat, culture);

    public static string FormatDateLong(DateTime date, CultureInfo? culture = null)
        => date.ToString("D", culture ?? CultureInfo.InvariantCulture);

    public static string FormatDateTime(DateTime dateTime, string? timeFormat, CultureInfo? culture = null)
    {
        var effectiveCulture = culture ?? CultureInfo.InvariantCulture;
        return $"{dateTime.ToString("d", effectiveCulture)} {FormatClock(dateTime, timeFormat, effectiveCulture)}";
    }

    public static string FormatDateTime(DateTimeOffset dateTime, string? timeFormat, CultureInfo? culture = null)
        => FormatDateTime(dateTime.LocalDateTime, timeFormat, culture);
}
