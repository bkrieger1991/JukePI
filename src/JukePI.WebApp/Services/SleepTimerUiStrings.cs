namespace JukePI.WebApp.Services;

/// <summary>
/// Centralized German user-facing UI strings for WebApp sleep timer controls and feedback.
/// </summary>
public static class SleepTimerUiStrings
{
    public const string SectionLabel = "Schlummer-Timer";
    public const string CancelLabel = "Timer aus";
    public const string CancelledMessage = "Schlummer-Timer wurde beendet.";
    public const string InvalidMinutesMessage = "Ungültige Timer-Dauer (erlaubt sind 1 bis 240 Minuten).";

    public static string FormatPresetLabel(int minutes) => $"{minutes} Min";

    public static string FormatRemainingBadge(string formattedDuration)
        => $"Timer: {formattedDuration}";

    public static string FormatStartedMessage(int minutes, bool extend)
        => extend
            ? $"Schlummer-Timer um {minutes} Minuten verlängert."
            : $"Schlummer-Timer auf {minutes} Minuten gestellt.";
}
