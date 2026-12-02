namespace JukePI.WebApp.Services;

/// <summary>
/// Centralized German user-facing UI strings for settings pages, tile-mode configuration, and browser status display.
/// </summary>
public static class DeviceSettingsUiStrings
{
    public const string PageHeading = "Einstellungen";
    public const string NavAriaLabel = "Einstellungen-Navigation";
    public const string NavBoxSettings = "Box-Einstellungen";
    public const string NavBackgrounds = "Hintergrundbilder";
    public const string NavDevice = "Gerät & Updates";
    public const string NavHousehold = "Haushalt & Speicher";
    public const string NavImporter = "Importer-API";
    public const string NavBackup = "Backup & Export";

    public const string TilesEnabledSwitchLabel = "NFC-Kachel-Modus verwenden";
    public const string TilesEnabledHelperText = "Wenn deaktiviert, wird die Mediathek direkt auf dem Touchscreen ausgewählt (ohne NFC-Kacheln).";
    public const string DashboardBrowserModeLabel = "Mediathek (Touchscreen)";
    public const string DashboardBrowserModeMessage = "Der Kachel-Modus ist deaktiviert – Alben werden direkt über das Display der JukePI ausgewählt.";
}
