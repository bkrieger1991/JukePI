namespace JukePI.WebApp.Services;

/// <summary>
/// Centralized German user-facing UI strings for Spotify settings and tile creation.
/// </summary>
public static class SpotifyUiStrings
{
    public const string SettingsCardTitle = "Spotify-Streaming (optional)";
    public const string SettingsCardSubtitle = "Alben und Playlists über ein verknüpftes Spotify-Premium-Konto abspielen";
    public const string EnabledSwitchLabel = "Spotify auf dieser Box aktivieren";
    public const string EnabledHelperText = "Standardmäßig ausgeschaltet. Im deaktivierten Zustand startet kein Spotify-Dienst und es werden keine zusätzlichen Netzwerkports geöffnet.";

    public const string RequirementsNoticeTitle = "Voraussetzungen & Netzwerk";
    public const string RequirementsNoticeBody =
        "Für Spotify-Streaming wird ein Spotify-Premium-Konto sowie go-librespot (--with-spotify bei der Box-Installation) benötigt. " +
        "Nur während des einmaligen Verbindens öffnet die Box im lokalen WLAN kurzzeitig die Ports UDP 5353 (mDNS) und TCP {0} (Zeroconf). " +
        "Im Normalbetrieb laufen nur ausgehende Verbindungen zu Spotify; die lokale Steuerung bindet ausschließlich an 127.0.0.1.";

    public const string LegalDisclaimer =
        "Hinweis: Nur für den privaten Eigengebrauch. JukePI ist ein unabhängiges Open-Source-Projekt und steht in keiner Verbindung zu Spotify AB.";

    public const string LinkStatusCardTitle = "Konto-Verknüpfung";
    public const string LinkStatusCardSubtitle = "Zugangsdaten werden ausschließlich lokal auf dieser Box gespeichert (nie in der Cloud).";
    public const string BinaryMissingWarning = "go-librespot ist auf dieser Box nicht installiert. Führe das Setup mit „--with-spotify“ aus, um Spotify zu nutzen.";
    public const string LinkStateLinked = "Verbunden";
    public const string LinkStateLinking = "Verbindungsmodus aktiv";
    public const string LinkStateUnlinked = "Nicht verbunden";
    public const string StartLinkingButton = "Mit Spotify verbinden";
    public const string CancelLinkingButton = "Verbinden abbrechen";
    public const string DisconnectButton = "Spotify trennen";
    public const string LinkingInstructions = "Öffne jetzt die Spotify-App auf deinem Smartphone im selben WLAN, starte einen Titel und wähle unter „Geräte“ diese JukePI aus.";

    public const string AdvancedTitle = "Erweiterte Spotify-Einstellungen";
    public const string DeviceNameLabel = "Anzeigename in Spotify Connect (optional)";
    public const string DeviceNameHelper = "Leer lassen, um den Box-Namen zu verwenden.";
    public const string BitrateLabel = "Audio-Bitrate";
    public const string NormalisationLabel = "Spotify-Lautstärkeangleichung aktivieren";
    public const string ZeroconfPortLabel = "Zeroconf-Port (nur beim Verbinden)";
    public const string ApiPortLabel = "Lokaler API-Port (nur 127.0.0.1)";
    public const string LinkingTimeoutLabel = "Verbindungs-Timeout (Sekunden)";

    public const string SaveButtonLabel = "Spotify-Einstellungen speichern";
    public const string SavingButtonLabel = "Speichert …";

    public const string UploadTabLabel = "Spotify-Kachel";
    public const string BuilderCardTitle = "Spotify-Kachel anlegen";
    public const string BuilderCardSubtitle = "Spotify-Album- oder Playlist-Link einfügen und einer Kachel zuweisen (benötigt 0 Byte Audio-Speicher).";
    public const string LinkFieldLabel = "Spotify-Link oder URI";
    public const string LinkFieldPlaceholder = "https://open.spotify.com/album/... oder spotify:playlist:...";
    public const string LoadPreviewButton = "Vorschau laden";
    public const string LoadingPreviewButton = "Lädt …";
    public const string TitleLabel = "Titel";
    public const string ArtistLabel = "Interpret / Ersteller";
    public const string SaveTileButton = "Spotify-Kachel speichern";
    public const string SavingTileButton = "Speichert …";
    public const string LibraryBadgeLabel = "Spotify";
}
