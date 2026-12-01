namespace JukePI.Pi.UI;

/// <summary>
/// Centralized German user-facing UI strings for the Pi touchscreen interface.
/// </summary>
public static class PiUiStrings
{
    public const string MoonIcon = "🌙";
    public const string SleepTimerTitle = "Schlummer-Timer";
    public const string SleepTimerSubtitle = "Wiedergabe wird sanft ausgeblendet und pausiert";
    public const string SleepTimerInactiveStatus = "Kein Timer aktiv";
    public const string SleepTimerBackButton = "✕  Zurück";
    public const string SleepTimerExtend15Label = "+15 Min";
    public const string SleepTimerCancelLabel = "Timer aus";

    public static string FormatSleepTimerPreset(int minutes) => $"{minutes} Min";
    public static string FormatSleepTimerButtonCountdown(string formattedRemaining) => $"{MoonIcon} {formattedRemaining}";
    public static string FormatSleepTimerOverlayCountdown(string formattedRemaining) => $"Noch {formattedRemaining} aktiv";
}
