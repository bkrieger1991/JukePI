namespace JukePI.WebApp.Services;

/// <summary>
/// Centralized German user-facing UI strings for settings pages, tile-mode configuration, and browser status display.
/// </summary>
public static class DeviceSettingsUiStrings
{
    public const string PageHeading = "Einstellungen";
    public const string NavAriaLabel = "Einstellungen-Navigation";
    public const string NavBoxSettings = "Box-Einstellungen";
    public const string NavGeneralGroup = "Allgemein";
    public const string NavPlayback = "Wiedergabe";
    public const string NavBedtime = "Schlafenszeit";
    public const string NavDisplay = "Anzeige & Sprache";
    public const string NavRfid = "RFID";
    public const string NavOther = "Sonstiges";
    public const string NavSleepTrainer = "Schlaftrainer & Nachtlicht";
    public const string NavSpotify = "Spotify";
    public const string NavBackgrounds = "Hintergrundbilder";
    public const string NavDevice = "Gerät & Updates";
    public const string NavHousehold = "Haushalt & Speicher";
    public const string NavImporter = "Importer-API";
    public const string NavBackup = "Backup & Export";

    public const string TilesEnabledSwitchLabel = "NFC-Kachel-Modus verwenden";
    public const string TilesEnabledHelperText = "Wenn deaktiviert, wird die Mediathek direkt auf dem Touchscreen ausgewählt (ohne NFC-Kacheln).";
    public const string DashboardBrowserModeLabel = "Mediathek (Touchscreen)";
    public const string DashboardBrowserModeMessage = "Der Kachel-Modus ist deaktiviert – Alben werden direkt über das Display der JukePI ausgewählt.";

    public const string RfidCardTitle = "RFID-Leser";
    public const string RfidReaderLabel = "Lesertyp";
    public const string RfidReaderAuto = "Automatisch (empfohlen)";
    public const string RfidReaderRc522 = "RC522 (SPI GPIO)";
    public const string RfidReaderUsbHid = "USB HID (Tastatur-Emulation)";
    public const string RfidReaderUsbSerial = "USB Seriell (CDC / UART)";
    public const string RfidReaderSimulated = "Simuliert (kein physischer Leser)";
    public const string RfidUidFormatLabel = "UID-Format";
    public const string RfidUidFormatAuto = "Automatisch (empfohlen)";
    public const string RfidUidFormatHex = "Hexadezimal (Big-Endian)";
    public const string RfidUidFormatReverseHex = "Hexadezimal umgekehrt (Little-Endian)";
    public const string RfidUidFormatDecimal = "Dezimal";
    public const string RfidDevicePathLabel = "Gerätepfad (optional)";
    public const string RfidDevicePathHelper = "Leer lassen für automatische Erkennung (z. B. /dev/input/event3 oder /dev/ttyUSB0)";
    public const string RfidVendorIdLabel = "Vendor-ID (Hex, optional)";
    public const string RfidProductIdLabel = "Product-ID (Hex, optional)";
    public const string RfidBaudRateLabel = "Baudrate (Seriell)";
    public const string RfidRemovalTimeoutLabel = "Auto-Entfernung (Sek.)";
    public const string RfidRemovalTimeoutHelper = "0 = Kachel bleibt aktiv, bis eine neue Kachel aufgelegt wird (empfohlen für USB-Leser).";
}
