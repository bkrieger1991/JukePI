using System.Globalization;

namespace JukePI.Shared.Utils;

public static class ByteSizeFormatter
{
    private static readonly CultureInfo GermanCulture = CultureInfo.GetCultureInfo("de-DE");

    public static string FormatBytes(long bytes)
    {
        const double kib = 1024.0;
        const double mib = kib * 1024.0;
        const double gib = mib * 1024.0;

        if (bytes >= gib)
            return $"{(bytes / gib).ToString("0.00", GermanCulture)} GiB";
        if (bytes >= mib)
            return $"{(bytes / mib).ToString("0.0", GermanCulture)} MiB";
        if (bytes >= kib)
            return $"{(bytes / kib).ToString("0.0", GermanCulture)} KiB";
        return $"{bytes} B";
    }

    public static string FormatDuration(int totalSeconds)
    {
        if (totalSeconds <= 0)
            return "–";
        var ts = TimeSpan.FromSeconds(totalSeconds);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes}:{ts.Seconds:D2}";
    }
}
