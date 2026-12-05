using JukePI.Shared.Localization;

namespace JukePI.Pi.UI;

/// <summary>
/// Backwards-compatible facade over <see cref="PiTranslationSource"/> for localized Pi UI strings.
/// New code should bind to <c>L[key]</c> or inject <see cref="ILocalizer"/> directly.
/// </summary>
public static class PiUiStrings
{
    public const string MoonIcon = "🌙";

    private static ILocalizer Default => PiTranslationSource.Default;

    public static string SleepTimerTitle => Default["SleepTimer.Title"];
    public static string SleepTimerSubtitle => Default["SleepTimer.Subtitle"];
    public static string SleepTimerInactiveStatus => Default["SleepTimer.InactiveStatus"];
    public static string SleepTimerBackButton => Default["Common.Back"];
    public static string SleepTimerExtend15Label => Default["SleepTimer.Extend15Label"];
    public static string SleepTimerCancelLabel => Default["SleepTimer.CancelLabel"];

    public static string FormatSleepTimerPreset(int minutes, ILocalizer? localizer = null)
        => (localizer ?? Default).Format("SleepTimer.PresetFormat", minutes);

    public static string FormatSleepTimerButtonCountdown(string formattedRemaining)
        => $"{MoonIcon} {formattedRemaining}";

    public static string FormatSleepTimerOverlayCountdown(string formattedRemaining, ILocalizer? localizer = null)
        => (localizer ?? Default).Format("SleepTimer.OverlayCountdown", formattedRemaining);

    public static string BrowserTitle => Default["Browser.Title"];
    public static string BrowserFilterAll => Default["Browser.FilterAll"];
    public static string BrowserFilterAlbums => Default["Browser.FilterAlbums"];
    public static string BrowserFilterAudiobooks => Default["Browser.FilterAudiobooks"];
    public static string BrowserFilterRadio => Default["Browser.FilterRadio"];
    public static string BrowserFilterSpotify => Default["Browser.FilterSpotify"];
    public static string BrowserEmptyLibrary => Default["Browser.EmptyLibrary"];
    public static string BrowserEmptyFilter => Default["Browser.EmptyFilter"];
    public static string BrowserBackButton => Default["Player.BrowserBackButton"];
    public static string BrowserBadgeAlbum => Default["Browser.BadgeAlbum"];
    public static string BrowserBadgeAudiobook => Default["Browser.BadgeAudiobook"];
    public static string BrowserBadgeRadio => Default["Browser.BadgeRadio"];
    public static string BrowserBadgeSpotify => Default["Browser.BadgeSpotify"];

    public static string SpotifyDisabledError => Default["Error.SpotifyDisabled"];
    public static string SpotifyNotLinkedError => Default["Error.SpotifyNotLinked"];
    public static string SpotifyOfflineError => Default["Error.SpotifyOffline"];
    public static string SpotifyLinkingTitle => Default["Spotify.LinkingTitle"];
    public static string SpotifyLinkingCancelButton => Default["Common.Cancel"];

    public static string FormatSpotifyLinkingInstruction(string deviceName, ILocalizer? localizer = null)
        => (localizer ?? Default).Format("Spotify.LinkingInstruction", deviceName);

    public static string FormatSpotifyLinkingCountdown(string formattedRemaining, ILocalizer? localizer = null)
        => (localizer ?? Default).Format("Spotify.LinkingCountdown", formattedRemaining);

    public static string SleepTrainerNightTitle => Default["SleepTrainer.NightTitle"];
    public static string SleepTrainerNightSubtitle => Default["SleepTrainer.NightSubtitle"];
    public static string SleepTrainerPreWakeTitle => Default["SleepTrainer.PreWakeTitle"];
    public static string SleepTrainerPreWakeSubtitle => Default["SleepTrainer.PreWakeSubtitle"];
    public static string SleepTrainerWakeTitle => Default["SleepTrainer.WakeTitle"];
    public static string SleepTrainerWakeSubtitle => Default["SleepTrainer.WakeSubtitle"];
    public static string SleepTrainerPreviewBadge => Default["SleepTrainer.PreviewBadge"];
    public static string SleepTrainerDismissPreviewButton => Default["SleepTrainer.DismissPreviewButton"];
    public static string SleepTrainerOpenBrowserButton => Default["SleepTrainer.OpenBrowserButton"];
    public static string ErrorCloseButton => Default["Common.Close"];
}
