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

    public const string BrowserTitle = "Mediathek";
    public const string BrowserFilterAll = "Alle";
    public const string BrowserFilterAlbums = "Alben";
    public const string BrowserFilterAudiobooks = "Hörbücher";
    public const string BrowserFilterRadio = "Radio";
    public const string BrowserEmptyLibrary = "Noch keine Inhalte auf der Box.";
    public const string BrowserEmptyFilter = "Keine Inhalte in dieser Kategorie.";
    public const string BrowserBackButton = "←  Mediathek";
    public const string BrowserBadgeAlbum = "Album";
    public const string BrowserBadgeAudiobook = "Hörbuch";
    public const string BrowserBadgeRadio = "Radio";
}
