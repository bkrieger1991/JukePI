namespace JukePI.WebApp.Services;

/// <summary>
/// Centralized German user-facing UI strings for Sleep Trainer settings, live preview, and dashboard status.
/// </summary>
public static class SleepTrainerUiStrings
{
    public const string CardTitle = "Schlaftrainer & Nachtlicht";
    public const string CardSubtitle = "Aufwach-Ampel („OK-to-Wake“) und sanftes Nachtlicht konfigurieren";
    public const string EnabledSwitchLabel = "Schlaftrainer & Nachtlicht aktivieren";
    public const string EnabledHelperText = "Wenn deaktiviert, verhält sich der Bildschirm im Ruhe- und Schlafenszeit-Modus wie gewohnt.";

    public const string ScheduleCardTitle = "Zeiten & Phasen";
    public const string ScheduleCardSubtitle = "Nachtlicht-Beginn und Aufstehzeit für Wochentage und Wochenende";
    public const string WeekdayNightStartLabel = "Mo–Fr Nachtlicht ab";
    public const string WeekdayWakeTimeLabel = "Mo–Fr Aufstehen ab";
    public const string WeekendNightStartLabel = "Sa–So Nachtlicht ab";
    public const string WeekendWakeTimeLabel = "Sa–So Aufstehen ab";
    public const string PreWakeMinutesLabel = "Vorbereitungsphase („Gleich soweit“, Min.)";
    public const string PreWakeMinutesHelper = "0 = Vorbereitungsphase deaktiviert.";
    public const string GreenDurationMinutesLabel = "Aufsteh-Anzeige Dauer (Min.)";

    public const string ColorsCardTitle = "Farben & Darstellung";
    public const string ColorsCardSubtitle = "Farben für jede Phase und Nachthelligkeit festlegen";
    public const string NightColorLabel = "Nachtlicht-Farbe";
    public const string PreWakeColorLabel = "Vorbereitungs-Farbe (optional)";
    public const string WakeColorLabel = "Aufsteh-Farbe („Du darfst aufstehen“)";
    public const string NightBrightnessLabel = "Nachtlicht-Helligkeit";
    public const string ShowClockSwitchLabel = "Uhrzeit anzeigen";
    public const string ShowMascotSwitchLabel = "Symbol (Mond / Sonne) anzeigen";

    public const string PreviewCardTitle = "Vorschau & Box-Test";
    public const string PreviewCardSubtitle = "Darstellung vorab ansehen oder direkt auf der gekoppelten JukePI testen";
    public const string PreviewPhaseNight = "Nachtlicht";
    public const string PreviewPhasePreWake = "Gleich soweit";
    public const string PreviewPhaseWakeOk = "Aufstehen";
    public const string PreviewNightText = "Schlaf gut! Es ist noch Nacht.";
    public const string PreviewPreWakeText = "Noch kurz liegen bleiben – bald darfst du aufstehen.";
    public const string PreviewWakeText = "Guten Morgen! Du darfst jetzt aufstehen.";
    public const string TestOnBoxButton = "Jetzt auf Box testen (15 Sek.)";
    public const string StopPreviewOnBoxButton = "Vorschau beenden";
    public const string SaveButtonLabel = "Einstellungen speichern";
    public const string SavingButtonLabel = "Wird gespeichert …";

    public const string InvalidPhaseMessage = "Ungültige Schlaftrainer-Phase.";
    public const string PreviewStoppedMessage = "Schlaftrainer-Vorschau auf der JukePI beendet.";

    public const string DashboardNightLabel = "Nachtlicht";
    public const string DashboardPreWakeLabel = "Gleich aufstehen";
    public const string DashboardWakeOkLabel = "Aufstehzeit";
    public const string DashboardDefaultLabel = "Schlaftrainer";

    public static string FormatPreviewStartedMessage(string phase, int durationSeconds)
    {
        var phaseLabel = phase switch
        {
            "pre_wake" => PreviewPhasePreWake,
            "wake_ok" => PreviewPhaseWakeOk,
            _ => PreviewPhaseNight
        };
        return $"Schlaftrainer-Vorschau („{phaseLabel}“, {durationSeconds} Sek.) auf der JukePI gestartet.";
    }
}
