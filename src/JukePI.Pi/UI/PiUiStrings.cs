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
    public const string BrowserFilterSpotify = "Spotify";
    public const string BrowserEmptyLibrary = "Noch keine Inhalte auf der Box.";
    public const string BrowserEmptyFilter = "Keine Inhalte in dieser Kategorie.";
    public const string BrowserBackButton = "←  Mediathek";
    public const string BrowserBadgeAlbum = "Album";
    public const string BrowserBadgeAudiobook = "Hörbuch";
    public const string BrowserBadgeRadio = "Radio";
    public const string BrowserBadgeSpotify = "Spotify";

    public const string SpotifyDisabledError = "Spotify ist in den Einstellungen ausgeschaltet.";
    public const string SpotifyNotLinkedError = "Spotify ist noch nicht mit einem Konto verbunden. Bitte in der App verbinden.";
    public const string SpotifyOfflineError = "Spotify konnte nicht gestartet werden. Besteht eine Internetverbindung?";
    public const string SpotifyLinkingTitle = "Mit Spotify verbinden";
    public const string SpotifyLinkingCancelButton = "Abbrechen";

    public static string FormatSpotifyLinkingInstruction(string deviceName)
        => $"Öffne die Spotify-App auf deinem Smartphone, spiele etwas ab und wähle bei „Geräte“ die Box „{deviceName}“ aus.";

    public static string FormatSpotifyLinkingCountdown(string formattedRemaining)
        => $"Verbindungsmodus noch {formattedRemaining} aktiv";

    public const string SleepTrainerNightTitle = "Schlafenszeit";
    public const string SleepTrainerNightSubtitle = "Schlaf gut! Es ist noch Nacht.";
    public const string SleepTrainerPreWakeTitle = "Gleich ist es soweit";
    public const string SleepTrainerPreWakeSubtitle = "Noch kurz liegen bleiben – bald darfst du aufstehen.";
    public const string SleepTrainerWakeTitle = "Guten Morgen!";
    public const string SleepTrainerWakeSubtitle = "Du darfst jetzt aufstehen.";
    public const string SleepTrainerPreviewBadge = "Vorschau";
    public const string SleepTrainerDismissPreviewButton = "Vorschau beenden";
    public const string SleepTrainerOpenBrowserButton = "Mediathek öffnen";
    public const string ErrorCloseButton = "Schließen";
}
