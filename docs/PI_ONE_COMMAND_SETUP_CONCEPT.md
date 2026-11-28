# JoniBox – Vereinfachte Raspberry-Pi-Installation (1-Befehl-Setup)

> **Status:** Geplant & abgestimmt (bereit zur Umsetzung)  
> **Ziel-Komponenten:** `cloud/` (.NET 10 Blazor + Minimal APIs + Docker), `scripts/` (Bootstrap- & Bundle-Skripte), `jonibox-install.sh`, `jonibox/config_manager.py`, `INSTALL.md`  
> **Bezug:** Ergänzung zu [`docs/CLOUD_WEBAPP_CONCEPT.md`](CLOUD_WEBAPP_CONCEPT.md) (Phasen `C1`–`C8`)  
> **Zielsetzung:** Ein frisch geflashter Raspberry Pi (Raspberry Pi OS with desktop, Bookworm) wird mit **einem einzigen, aus der Cloud-WebApp kopierten Terminal-Befehl** vollständig installiert, konfiguriert (Kiosk-Mode, Silent Boot, Plymouth, Piper TTS) und automatisch mit dem Haushalt gekoppelt.

---

## 0. Verbindliche Leitplanken & Design-Entscheidungen

Jeder KI-Agent, der diese Erweiterung umsetzt, **muss** folgende verbindliche Entscheidungen einhalten:

1. **App-Distribution direkt über den Cloud-Server (Self-Contained):**
   - Der Raspberry Pi lädt das JoniBox-App-Paket (`jonibox-pi-bundle.tar.gz`) **direkt von der eigenen JoniBox-Cloud-Instanz** herunter – kein GitHub-Zugriff, kein `git` auf dem Pi, keine öffentlichen Repos erforderlich, 100 % Versionssynchronität zwischen Cloud und Pi.
   - Das Bundle wird beim Docker-Build in `cloud/Dockerfile` automatisch aus dem Repository erzeugt und im Runtime-Image unter `/app/pi-bundle/` abgelegt.
2. **Bestehendes „Box koppeln“ (Code / QR) bleibt vollständig erhalten:**
   - Die bestehende Seite `/pair` wird um Tabs erweitert:
     - **Tab 1:** *„Neue Box einrichten“* (neues 1-Befehl-Setup).
     - **Tab 2:** *„Code / QR eingeben“* (unverändertes bisheriges Pairing für Neukopplungen / bereits installierte Boxen).
   - Deep-Links mit Query-Parameter `/pair?code=482917` (QR-Code auf dem Pi-Display) öffnen **automatisch Tab 2** mit vorbefülltem Code.
   - `POST /api/device/pairing/init`, `POST /api/device/pairing/poll` und `PairingScreen` auf dem Pi bleiben unverändert funktionsfähig.
3. **Piper TTS standardmäßig inklusive (abwählbar):**
   - Das 1-Befehl-Setup installiert standardmäßig Piper TTS inkl. `de_DE-thorsten-medium` (~65 MB) über `scripts/setup_piper.sh`.
   - In der WebApp kann Piper per Switch abgewählt werden (fügt `--skip-piper` zum kopierbaren Befehl hinzu).
   - **Fehler-Resilienz:** Scheitert der Piper-Download (z. B. HuggingFace/GitHub kurz nicht erreichbar), gibt das Skript eine deutliche Warnung aus, **bricht das Setup aber nicht ab** (Fallback: `espeak-ng` / Gong).
4. **Automatischer Neustart mit 10-Sekunden-Countdown:**
   - Erfordert die Einrichtung einen Reboot (`NEEDS_REBOOT=1`, z. B. SPI, Benutzergruppen, `cmdline.txt`, Plymouth), zählt das Skript 10 Sekunden herunter (mit `Ctrl+C` abbrechbar) und startet den Pi automatisch neu.
   - Über Switch in der WebApp / Flag `--no-reboot` deaktivierbar.
5. **Sprachrichtlinie & Code-Qualität:**
   - **Code, Kommentare, Identifiers, Logs, JSON-API-Keys (`snake_case`), CLI-Flags:** Strikt **Englisch**.
   - **WebApp-UI-Texte & nutzerrelevante Fehlermeldungen in der WebApp:** Strikt **Deutsch**.
   - **Shell-Skripte (`jonibox-install.sh`, `scripts/*.sh`):** Strikt Unix-Zeilenenden (`LF`, niemals `CRLF`), `set -euo pipefail`, `bash -n`-geprüft.
6. **Sicherheit & Geheimnis-Hygiene:**
   - Das Provisioning-Token (`jb_prov_...`) ist **zeitlich begrenzt (Standard: 60 Min.)**, **einmalig einlösbar** und wird in der Datenbank ausschließlich als **SHA-256-Hash** gespeichert.
   - Tokens werden **niemals in URL-Query-Parametern** übertragen (kein Leak in Caddy-/Reverse-Proxy-Logs), sondern ausschließlich im HTTP-Header `Authorization: Bearer jb_prov_...`.
   - Das endgültige `device_token` (`jb_dev_...`) wird erst beim finalen `POST /api/setup/claim` erzeugt und direkt mit `chmod 0600` in `device_credentials.json` gespeichert. Danach ist das `jb_prov_...`-Token aus dem kopierten Befehl sofort serverseitig verbraucht und dauerhaft wertlos.
7. Regelmäßige commits im conventional commit style, bspw. mit "feat: <message>".

---

## 1. Ist-Zustand im Repository (Kompakt-Referenz)

Dieses Kapitel fasst alle bestehenden Dateien zusammen, auf denen die Erweiterung aufbaut, sodass kein erneutes Durchsuchen des gesamten Repositories nötig ist.

### 1.1 Cloud-Server (`cloud/src/JoniBox.Cloud.Web/`)

| Datei | Relevante bestehende Logik |
|---|---|
| `Program.cs` | Registriert Options (`CloudOptions`, `StorageOptions`, …), `IDbContextFactory<AppDbContext>`, Services (`IPairingService`, `ICompanionTokenService`, `IHouseholdContext`, `IDeviceEventBus`), `AddRateLimiter(...)` (`device-pairing`), `StorageCleanupWorker`, Minimal APIs (`MapDeviceGatewayEndpoints`, …). |
| `Options/CloudOptions.cs` | Enthält `CloudOptions` (`PublicBaseUrl`), `DatabaseOptions`, `KeycloakOptions`, `StorageOptions`, `MediaOptions`. Hier wird `SetupOptions` ergänzt. |
| `Auth/TokenCrypto.cs` | `TokenCrypto.GenerateSecureToken(int numBytes = 32)` (URL-safe Base64) und `TokenCrypto.Sha256Hex(string input)` (lowercase hex). |
| `Auth/HouseholdContext.cs` | `IHouseholdContext` liefert `ResolveAsync()`, `HouseholdId`, `HouseholdName`, `UserId`, `SelectDevice(Guid?)`, `NotifyStateChanged()`. |
| `Data/AppDbContext.cs` | EF Core 10 (`Npgsql` in Prod, `Sqlite` in Tests). Alle `DbSet<>` und Fluent-Konfigurationen. |
| `Data/Entities/DeviceEntities.cs` | Enthält `Device`, `Alarm`, `PairingSession`, `EphemeralBlob`. Hier wird `DeviceProvisioningToken` ergänzt. |
| `Services/PairingService.cs` | Vorlage für `TokenCrypto`-Nutzung, `FixedTimeEquals`, `Device`-Erstellung (`jb_dev_...`), `IDeviceEventBus.Publish(new DevicePairedEvent(...))`. |
| `Realtime/DeviceEventBus.cs` | In-Process Pub/Sub pro `HouseholdId`. Relevante Events: `DevicePairedEvent(HouseholdId, DeviceId, DeviceName, OccurredAt)` und `DevicePresenceChangedEvent(HouseholdId, DeviceId, IsOnline, OccurredAt)`. |
| `Workers/StorageCleanupWorker.cs` | Läuft alle 5 Minuten (`IStorageCleanupService.CleanupOnceAsync`). Bereinigt abgelaufene `EphemeralBlobs`, `UploadSessions`, `PairingSessions` (Purge nach 24 h). Muss um `DeviceProvisioningTokens` erweitert werden. |
| `Components/Pages/Pair.razor` | Bestehende Blazor-Seite (`/pair`, `[Authorize]`, `[SupplyParameterFromQuery(Name = "code")]`). |
| `Components/Pages/Settings.razor` | Referenz für `MudTabs`, `IJSRuntime` (`navigator.clipboard.writeText`), `IDeviceEventBus`-Subscription + `IDisposable` und Widerrufs-Listen. |
| `cloud/Dockerfile` & `cloud/docker-compose.yml` | Multi-Stage `.NET 10` Build. Aktuell `context: .` innerhalb `cloud/`. Muss für das Pi-Bundle auf Repo-Root (`context: ..`, `dockerfile: cloud/Dockerfile`) umgestellt werden. |

### 1.2 Raspberry Pi Runtime & Install-Skripte

| Datei | Relevante bestehende Logik |
|---|---|
| `jonibox-install.sh` | Idempotentes 8-Schritte-Provisioning für Raspberry Pi OS (Debian 12 Bookworm): `[1/8]` `apt` (`mpv`, `python3-pygame`, `python3-pil`, `fonts-noto-color-emoji`, `python3-spidev`, `python3-rpi.gpio`, `python3-lgpio`, `pipewire*`, `wlopm`, `wlr-randr`, `plymouth*`, optional `espeak-ng`), `[2/8]` SPI/Audio + User-Gruppen, `[3/8]` `pip3` (`mfrc522`, `httpx`, `websockets`, `segno`), `[4/8]` Verzeichnisse, Kopie aus `$SCRIPT_DIR`, `config.json`, `/etc/sudoers.d/jonibox`, `[5/8]` Silent Boot (`config.txt`, `cmdline.txt`, `getty@tty1`), `[6/8]` Plymouth Theme `jonibox`, `[7/8]` Desktop-Strip-Down (Wayfire/Labwc/LXDE-pi + Splash-Wallpaper), `[8/8]` `jonibox.service`. |
| `scripts/setup_piper.sh` | Idempotenter Installer für Piper-Binary (`2023.11.14-2`, `aarch64`/`armv7l`) nach `/opt/piper` + Symlink `/usr/local/bin/piper` + deutsche ONNX-Stimme (`de_DE-thorsten-medium` / `kerstin`, Rev `v1.0.0`) + Smoke-Test. Respektiert `JONIBOX_USER` und `JONIBOX_PIPER_DIR`. |
| `deploy.ps1` | Definiert bereits die kanonische Dateiliste für den Pi: `jonibox/`, `assets/`, `Alarms/`, `scripts/`, `requirements.txt`, `jonibox-install.sh`, `music/idle_mascot_day.jpg`, `music/idle_mascot_evening.jpg`, `music/bedtime_mascot.jpg` (ohne `__pycache__`, `*.pyc`, `*.pyo`, `*.onnx`, `*.onnx.json`). |
| `jonibox/cloud/credentials.py` | `get_hardware_id()` (liest `/sys/firmware/devicetree/base/serial-number` → `rpi-<serial>`, Fallback `/proc/cpuinfo` → `dev-<mac>`), `DeviceCredentials(device_id, device_token, server_url, paired_at)`, `CredentialsStore.save()` (atomar, `chmod 0600`). |
| `jonibox/cloud/cloud_client.py` | Enthält `SOFTWARE_VERSION = "3.1.0"`. Prüft beim Start `credentials_store.load()`: **Liegt eine gültige `device_credentials.json` vor, wird der `PairingScreen` komplett übersprungen** und sofort die WSS-Verbindung zu `/ws/device` aufgebaut! |
| `jonibox/config_manager.py` | Lädt `config.json` inkl. `cloud.server_url` und `announcement.piper_model`. **Achtung (wichtiger Befund):** `resolve_config_path()` & Co. prüfen `if os.path.isdir("/home/jonibox")`, fallen aber bei anderem Benutzernamen (z. B. `/home/pi`) automatisch auf `_REPO_ROOT` zurück. `DEFAULT_PIPER_MODEL_PATH` ist noch statisch `/home/jonibox/assets/piper/...` – muss sauber mit `resolve_piper_dir()` / `JONIBOX_DIR` harmonieren. |
| `tests/test_milestone6.py` | Testet `jonibox-install.sh` (LF-Endings, `bash -n`, Pflicht- & Verbots-Tokens, Idempotenz der Bash-Helper). Darf nicht gebrochen werden! |

---

## 2. End-to-End Ablauf (Sequenzdiagramm)

```mermaid
sequenceDiagram
    actor Parent as Elternteil (Browser)
    participant Web as Cloud-WebApp (/pair + API)
    participant DB as PostgreSQL
    participant Pi as Frischer Raspberry Pi (SSH/Terminal)

    Parent->>Web: Öffnet /pair -> Tab "Neue Box einrichten"
    Parent->>Web: Gibt Box-Name ein (z.B. "Kinderzimmer") & klickt "Befehl generieren"
    Web->>DB: Speichert DeviceProvisioningToken (SHA-256 Hash, TTL 60 Min)
    Web-->>Parent: Zeigt 1-Zeilen-Command + "Kopieren" + Live-Wartestatus

    Parent->>Pi: Fügt Command einmalig ein & startet es
    Pi->>Web: GET /api/setup/bootstrap.sh (anonym)
    Web-->>Pi: Bash-Bootstrap-Skript (LF)

    Note over Pi: Schritt 1: Pre-Flight (OS, sudo, Disk)
    Pi->>Web: POST /api/setup/validate (Bearer jb_prov_...)
    Web->>DB: Prüft Token (gültig, nicht widerrufen/verbraucht/abgelaufen)
    Web-->>Pi: 200 OK (device_name, household_name, bundle_sha256, bundle_version)

    Pi->>Web: GET /api/setup/bundle.tar.gz (Bearer jb_prov_...)
    Web-->>Pi: App-Bundle (tar.gz)
    Note over Pi: Schritt 3: SHA-256 Verifikation + Entpacken
    Note over Pi: Schritt 4: jonibox-install.sh --no-restart<br/>(apt, SPI, pip3, App-Dateien, config.json, Silent Boot, Plymouth, Kiosk, systemd)
    Note over Pi: Schritt 5: setup_piper.sh (Standard; Warnung bei Netzwerkfehler)

    Pi->>Web: POST /api/setup/claim (Bearer jb_prov_..., hardware_id, software_version)
    Web->>DB: Atomarer Claim: Token -> ConsumedAt, erstellt Device (jb_dev_...)
    Web-->>Parent: DeviceEventBus: DevicePairedEvent -> UI zeigt Erfolg live!
    Web-->>Pi: 200 OK (device_id, device_name, device_token, server_url)

    Note over Pi: Schritt 6: Schreibt device_credentials.json (chmod 600) & config.json
    Note over Pi: Schritt 7: 10s Countdown -> sudo reboot
    Pi->>Web: (Nach Neustart) WSS /ws/device (Bearer jb_dev_...) + DEVICE_HELLO
    Web-->>Parent: DeviceEventBus: DevicePresenceChangedEvent -> UI zeigt "● Online"!
```

---

## 3. Datenmodell & Konfiguration (Cloud-Server)

### 3.1 Neue Configuration-Optionen (`Options/CloudOptions.cs`)

```csharp
public sealed class SetupOptions
{
    public const string SectionName = "Setup";

    /// <summary>Directory containing jonibox-pi-bundle.tar.gz, .sha256, and bundle-manifest.json.</summary>
    public string BundleDirectory { get; set; } = string.Empty;

    /// <summary>Lifetime of a generated one-time Pi provisioning token in minutes (default: 60).</summary>
    public int TokenTtlMinutes { get; set; } = 60;

    /// <summary>Maximum number of concurrent active (unconsumed, unrevoked, unexpired) tokens per household.</summary>
    public int MaxActiveTokensPerHousehold { get; set; } = 5;
}
```

- In `Program.cs`: `builder.Services.Configure<SetupOptions>(builder.Configuration.GetSection(SetupOptions.SectionName));`
- Fallback-Pfad in `PiBundleProvider`, wenn `BundleDirectory` leer ist: `Path.Combine(AppContext.BaseDirectory, "pi-bundle")`.
- Im `cloud/Dockerfile` wird `ENV Setup__BundleDirectory=/app/pi-bundle` gesetzt.
- `TokenTtlMinutes` wird im Service sicher geclampt (`Math.Clamp(options.TokenTtlMinutes, 5, 1440)`).
- Warum **60 Minuten TTL**? Auf einem Raspberry Pi 3B dauern `apt-get update && install`, `pip3 install`, `plymouth-set-default-theme -R` (initramfs) und der ~65-MB-Piper-Download realistisch 10–20 Minuten. 60 Minuten erlauben zudem einen sorgenfreien zweiten Versuch, falls das WLAN während `apt` kurz abbricht – denn das Token wird erst beim finalen `claim` verbraucht!

### 3.2 Neue EF-Core-Entity (`Data/Entities/DeviceEntities.cs`)

```csharp
public sealed class DeviceProvisioningToken
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid HouseholdId { get; set; }
    public Guid? CreatedByUserId { get; set; }
    public required string DeviceName { get; set; }
    public required string TokenHash { get; set; }
    public bool InstallPiper { get; set; } = true;
    public bool AutoReboot { get; set; } = true;
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public Guid? DeviceId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public Household Household { get; set; } = null!;
    public User? CreatedByUser { get; set; }
    public Device? Device { get; set; }
}
```

### 3.3 `AppDbContext.cs` & Migration

- `public DbSet<DeviceProvisioningToken> DeviceProvisioningTokens => Set<DeviceProvisioningToken>();`
- `ConfigureDeviceProvisioningToken`:
  - `HasKey(e => e.Id)`
  - `Property(e => e.DeviceName).IsRequired().HasMaxLength(200)`
  - `Property(e => e.TokenHash).IsRequired().HasMaxLength(128)`
  - `HasIndex(e => e.TokenHash).IsUnique()`
  - `HasIndex(e => e.HouseholdId)`
  - `HasIndex(e => e.ExpiresAt)`
  - `HasOne(e => e.Household).WithMany().HasForeignKey(e => e.HouseholdId).OnDelete(DeleteBehavior.Cascade)`
  - `HasOne(e => e.CreatedByUser).WithMany().HasForeignKey(e => e.CreatedByUserId).OnDelete(DeleteBehavior.SetNull)`
  - `HasOne(e => e.Device).WithMany().HasForeignKey(e => e.DeviceId).OnDelete(DeleteBehavior.SetNull)`
- Neue EF-Core-Migration erzeugen:
  ```powershell
  dotnet ef migrations add AddDeviceProvisioningTokens --project cloud/src/JoniBox.Cloud.Web
  ```

### 3.4 Erweiterung `StorageCleanupWorker.cs`

- `StorageCleanupReport` erweitern um `int PurgedProvisioningTokens`.
- In `CleanupOnceAsync`: Alle `DeviceProvisioningTokens` entfernen, die älter als das `StaleRetentionWindow` (24 h) nach Ablauf, Verbrauch oder Widerruf sind:
  - `(t.ExpiresAt <= purgeCutoff) || (t.ConsumedAt != null && t.ConsumedAt <= purgeCutoff) || (t.RevokedAt != null && t.RevokedAt <= purgeCutoff)`

---

## 4. API-Spezifikation (Cloud ↔ Raspberry Pi Setup)

Alle JSON-Payloads verwenden strikt **`snake_case`**.

### 4.1 Übersicht der Endpoints (`Endpoints/SetupEndpoints.cs`)

| Methode & Pfad | Auth | Rate-Limit-Policy | Beschreibung |
|---|---|---|---|
| `GET /api/setup/bootstrap.sh` | `AllowAnonymous` | `setup-bootstrap` (30 req/min/IP) | Liefert das generische Bash-Bootstrap-Skript (`text/x-shellscript; charset=utf-8`, `Cache-Control: no-store`, strikt `LF`). |
| `POST /api/setup/validate` | `Authorization: Bearer jb_prov_...` | `device-setup` (20 req/min/IP) | Prüft Token-Gültigkeit **ohne Verbrauch** (Fail-Fast am Anfang des Setups) + liefert Bundle-Metadaten. |
| `GET /api/setup/bundle.tar.gz` | `Authorization: Bearer jb_prov_...` oder `jb_dev_...` | `device-setup` | Streamt `jonibox-pi-bundle.tar.gz` (`application/gzip`, `EnableRangeProcessing = true`, Header `X-Bundle-Sha256`, `X-Bundle-Version`). |
| `GET /api/setup/bundle.sha256` | `Authorization: Bearer jb_prov_...` oder `jb_dev_...` | `device-setup` | Liefert die Hex-SHA-256-Prüfsumme des Bundles (`text/plain; charset=utf-8`). |
| `POST /api/setup/claim` | `Authorization: Bearer jb_prov_...` | `device-setup` | Löst Provisioning-Token **einmalig & atomar** ein, legt `Device` an, sendet `DevicePairedEvent` und liefert `device_token`. |

*Hinweis zu Auth auf `bundle.tar.gz` / `bundle.sha256`:*
Ein kleiner Helper extrahiert das Bearer-Token. Beginnt es mit `jb_prov_`, wird es gegen `DeviceProvisioningTokens` (aktiv, nicht abgelaufen/widerrufen/verbraucht) geprüft; beginnt es mit `jb_dev_`, wird es gegen `Devices` (`TokenHash`) geprüft (ermöglicht perspektivisch auch spätere App-Updates bestehender Boxen). Ohne gültiges Token: `401 Unauthorized`.

### 4.2 Exakte Request-/Response-Contracts

#### 1. `POST /api/setup/validate`
- **Header:** `Authorization: Bearer jb_prov_<...>`
- **Response `200 OK`:**
  ```json
  {
    "valid": true,
    "device_name": "Kinderzimmer",
    "household_name": "Familie Muster",
    "server_url": "https://jonibox.example.com",
    "expires_at": "2026-11-27T14:30:00Z",
    "bundle_available": true,
    "bundle_version": "3.1.0",
    "bundle_sha256": "a1b2c3d4...",
    "bundle_size_bytes": 1843200
  }
  ```
- **Fehler-Responses:**
  - `401 Unauthorized`: Token fehlt, ungültig, abgelaufen, widerrufen oder bereits verbraucht → `{ "error": "invalid_or_expired_token", "message": "..." }`
  - `503 Service Unavailable`: Pi-App-Bundle fehlt auf dem Server → `{ "error": "bundle_unavailable", "message": "..." }`

#### 2. `POST /api/setup/claim`
- **Header:** `Authorization: Bearer jb_prov_<...>`
- **Request Body:**
  ```json
  {
    "hardware_id": "rpi-10000000a1b2c3d4",
    "software_version": "3.1.0"
  }
  ```
- **Validierung & Atomarität:**
  - `hardware_id` ist Pflicht (trim, max. 128 Zeichen).
  - `software_version` optional (trim, max. 64 Zeichen).
  - **Atomarer Einmal-Verbrauch:** In einer DB-Transaktion wird zuerst atomar versucht, die Zeile zu beanspruchen (`UPDATE DeviceProvisioningTokens SET ConsumedAt = @now WHERE Id = @id AND ConsumedAt IS NULL AND RevokedAt IS NULL AND ExpiresAt > @now` via `ExecuteUpdateAsync`). Nur wenn `affectedRows == 1` ist, wird das neue `Device` (`jb_dev_<32-byte-token>`) angelegt, `token.DeviceId = device.Id` gesetzt und die Transaktion committed! Bei `affectedRows == 0` → Rollback + `401 Unauthorized` (schützt zuverlässig gegen parallele Doppel-Claims, funktioniert auf PostgreSQL **und** SQLite!).
  - Nach erfolgreichem Commit: `_eventBus.Publish(new DevicePairedEvent(householdId, device.Id, device.Name, now))`.
- **Response `200 OK`:**
  ```json
  {
    "device_id": "0195a901-...",
    "device_name": "Kinderzimmer",
    "device_token": "jb_dev_9xK2...",
    "server_url": "https://jonibox.example.com"
  }
  ```
- **Fehler-Responses:**
  - `400 Bad Request`: `hardware_id` fehlt.
  - `401 Unauthorized`: Token ungültig, abgelaufen, widerrufen oder bereits eingelöst.

### 4.3 `IProvisioningService` (`Services/ProvisioningService.cs`)

```csharp
public sealed record CreateProvisioningTokenResult(
    bool Succeeded,
    string Message,
    string? RawToken = null,
    ProvisioningTokenSummaryDto? Token = null);

public sealed record ProvisioningTokenSummaryDto(
    Guid Id,
    string DeviceName,
    string CreatedByName,
    bool InstallPiper,
    bool AutoReboot,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? ConsumedAt,
    DateTimeOffset? RevokedAt,
    Guid? DeviceId);

public sealed record ValidateProvisioningTokenResult(
    bool IsValid,
    string? ErrorCode = null,
    string? DeviceName = null,
    string? HouseholdName = null,
    DateTimeOffset? ExpiresAt = null);

public sealed record ClaimProvisioningTokenResult(
    bool Succeeded,
    string? ErrorCode = null,
    Guid? DeviceId = null,
    string? DeviceName = null,
    string? DeviceToken = null,
    string? ServerUrl = null);

public interface IProvisioningService
{
    Task<CreateProvisioningTokenResult> CreateTokenAsync(
        Guid householdId, Guid userId, string deviceName,
        bool installPiper, bool autoReboot, CancellationToken ct = default);

    Task<IReadOnlyList<ProvisioningTokenSummaryDto>> ListActiveTokensAsync(
        Guid householdId, CancellationToken ct = default);

    Task<bool> RevokeTokenAsync(
        Guid householdId, Guid tokenId, CancellationToken ct = default);

    Task<ValidateProvisioningTokenResult> ValidateTokenAsync(
        string rawToken, CancellationToken ct = default);

    Task<bool> IsAuthorizedForBundleAsync(
        string rawBearerToken, CancellationToken ct = default);

    Task<ClaimProvisioningTokenResult> ClaimTokenAsync(
        string rawToken, string hardwareId, string softwareVersion, CancellationToken ct = default);
}
```

- **Token-Format:** `jb_prov_{TokenCrypto.GenerateSecureToken(32)}` (Präfix-Konstante `TokenPrefix = "jb_prov_"`).
- **Mitgliedschafts-Check beim Erstellen:** Prüft `db.HouseholdMembers.AnyAsync(m => m.HouseholdId == householdId && m.UserId == userId)` (identisch zu `CompanionTokenService`).
- **Limit aktiver Tokens:** Prüft gegen `SetupOptions.MaxActiveTokensPerHousehold` (nur unconsumed, unrevoked, unexpired Tokens zählen). Bei Überschreitung klare deutsche Meldung: *„Es sind bereits {N} aktive Installations-Befehle offen. Bitte widerrufe zuerst einen nicht mehr benötigten Befehl.“*

---

## 5. Pi-App-Bundle-Pipeline & Docker-Build

### 5.1 Kanonisches Bundle-Skript (`scripts/build_pi_bundle.sh`)

Ein einziges, portables Bash-Skript (genutzt im `Dockerfile` **und** optional lokal für Entwickler) baut das Pi-Bundle aus dem Repo-Root:

- **Eingaben:** `<repo_root>` (Default: `.`) und `<output_dir>` (Default: `cloud/pi-bundle`).
- **Enthaltene Dateien (identisch zur Runtime-Liste in `deploy.ps1` + `config.json`):**
  - `jonibox/` (ohne `__pycache__`, `*.pyc`, `*.pyo`)
  - `assets/` (ohne `*.onnx`, `*.onnx.json`)
  - `Alarms/`
  - `scripts/setup_piper.sh`
  - `requirements.txt`
  - `jonibox-install.sh`
  - `config.json`
  - `music/idle_mascot_day.jpg`, `music/idle_mascot_evening.jpg`, `music/bedtime_mascot.jpg`
- **Normalisierung beim Packen:**
  - Stellt sicher, dass `jonibox-install.sh` und `scripts/setup_piper.sh` strikt `LF`-Zeilenenden (`sed -i 's/\r$//'`) und `+x`-Rechte im Archiv haben.
  - Liest `SOFTWARE_VERSION` aus `jonibox/cloud/cloud_client.py` (z. B. `3.1.0`).
- **Ausgabedateien im `<output_dir>`:**
  1. `jonibox-pi-bundle.tar.gz` (ca. 1–3 MB groß)
  2. `jonibox-pi-bundle.sha256` (reiner 64-stelliger Lowercase-SHA-256-Hex-String)
  3. `bundle-manifest.json`:
     ```json
     {
       "version": "3.1.0",
       "sha256": "...",
       "size_bytes": 1843200,
       "built_at_utc": "2026-11-27T12:30:00Z"
     }
     ```
  4. Kopiert zudem `scripts/bootstrap-pi.sh` (mit garantierten `LF`-Zeilenenden) als `bootstrap-pi.sh` ins `<output_dir>`, damit `SetupEndpoints` es direkt von Disk servieren kann!

### 5.2 Anpassungen für Docker (`cloud/Dockerfile`, `cloud/docker-compose.yml`, `.dockerignore`)

1. **Root-`.dockerignore` anlegen** (im Repository-Root `JoniBox/.dockerignore`):
   - Schließt alles aus, was der Cloud-Build nicht benötigt:
     ```gitignore
     .git/
     .venv/
     .vs/
     desktop-v2/
     docs/
     tests/
     cloud/tests/
     cloud/data/
     **/bin/
     **/obj/
     **/__pycache__/
     **/*.pyc
     **/*.pyo
     **/*.onnx
     **/*.onnx.json
     *.docx
     *.log
     .env
     .env.*
     cloud/.env
     cloud/.env.*
     !cloud/.env.example
     cloud/src/JoniBox.Cloud.Web/appsettings.Development.json
     cloud/src/JoniBox.Cloud.Web/appsettings.Local.json
     # Exclude local sample album directories, keep mascot images in music/
     music/*/
     ```
2. **`cloud/docker-compose.yml` anpassen:**
   ```yaml
   web:
     build:
       context: ..
       dockerfile: cloud/Dockerfile
   ```
   *(Alle relativen Volume-/Env-Pfade in `cloud/docker-compose.yml` wie `./Caddyfile` bleiben unverändert, da Compose sie weiterhin relativ zur `docker-compose.yml` auflöst!)*
3. **`cloud/Dockerfile` anpassen (Repo-Root als Build-Context):**
   - **Stage 1 (`build` – `mcr.microsoft.com/dotnet/sdk:10.0`):**
     - `COPY cloud/src/JoniBox.Cloud.Web/JoniBox.Cloud.Web.csproj src/JoniBox.Cloud.Web/`
     - `RUN dotnet restore src/JoniBox.Cloud.Web/JoniBox.Cloud.Web.csproj`
     - `COPY cloud/src/JoniBox.Cloud.Web/ src/JoniBox.Cloud.Web/`
     - `RUN dotnet publish ... -o /app/publish`
   - **Stage 2 (`pi-bundle` – `debian:bookworm-slim` oder direkt im `sdk`-Stage mit `bash`/`tar`/`sha256sum`):**
     - Kopiert `jonibox/`, `assets/`, `Alarms/`, `scripts/`, `requirements.txt`, `jonibox-install.sh`, `config.json`, `music/*.jpg` nach `/pi-src/`.
     - Führt `bash /pi-src/scripts/build_pi_bundle.sh /pi-src /app/pi-bundle` aus.
   - **Stage 3 (`runtime` – `mcr.microsoft.com/dotnet/aspnet:10.0`):**
     - Kopiert `/app/publish` nach `./` und `/app/pi-bundle` nach `/app/pi-bundle`.
     - Setzt `ENV Setup__BundleDirectory=/app/pi-bundle`.
     - `chown -R $APP_UID:$APP_UID /data /app`.

### 5.3 `IPiBundleProvider` (`Services/PiBundleProvider.cs`)

- Singleton-Service, der beim Zugriff die Dateien in `SetupOptions.BundleDirectory` (bzw. Fallback `AppContext.BaseDirectory/pi-bundle` und im Dev-Modus optional `<repoRoot>/scripts/bootstrap-pi.sh`) prüft:
  - `PiBundleInfo? GetBundleInfo()` (`BundlePath`, `Sha256`, `Version`, `SizeBytes`, `BuiltAtUtc`).
  - `string? GetBootstrapScriptContent()` (liest `bootstrap-pi.sh` mit normalisierten `LF`-Zeilenenden).
  - Cached das Ergebnis oder prüft `LastWriteTimeUtc`, damit Updates sofort erkannt werden und das Dateisystem nicht bei jedem Request gescannt wird.
  - Gibt `null` zurück (kein Absturz!), wenn lokal ohne vorheriges Bundle-Build entwickelt wird.

---

## 6. Bootstrap-Skript & Raspberry-Pi-Anpassungen

### 6.1 Das generierte Installations-Command

Standard-Command (mit Piper TTS + Auto-Reboot):
```bash
curl -fsSL https://jonibox.example.com/api/setup/bootstrap.sh | bash -s -- --token jb_prov_XXXX --server https://jonibox.example.com
```

Optionale Flags, falls in der WebApp abgewählt:
- Piper abgewählt → `--skip-piper`
- Auto-Reboot abgewählt → `--no-reboot`

Unterstützte CLI-Flags von `scripts/bootstrap-pi.sh`:
| Flag | Standard | Funktion |
|---|---|---|
| `--token <token>` | *(Pflicht)* | Einmaliges `jb_prov_...` Provisioning-Token. |
| `--server <url>` | *(Pflicht)* | Basis-URL der Cloud-WebApp (trailing `/` wird entfernt). |
| `--skip-piper` | aus | Überspringt die Piper-TTS-Installation (`espeak-ng` bleibt als Fallback). |
| `--piper-voice <name>` | `thorsten` | Stimme für `setup_piper.sh`: `thorsten`, `kerstin` oder `both`. |
| `--no-reboot` | aus | Deaktiviert den automatischen Neustart-Countdown am Ende. |
| `--user <name>` | Auto (`$SUDO_USER` / `$USER` / `jonibox`) | Ziel-Linux-Benutzer auf dem Pi. |
| `--dir <path>` | `/home/<user>` | Ziel-Installationsverzeichnis. |

### 6.2 Detaillierter Ablauf von `scripts/bootstrap-pi.sh`

1. **Umgebungs- & Pre-Flight-Prüfung (Fail-Fast):**
   - Prüft Pflichtargumente (`--token`, `--server`), lehnt ungültige URLs (nicht `http://`/`https://`) ab.
   - Ermittelt Zielbenutzer (`TARGET_USER`): `JONIBOX_USER` → `--user` → `$SUDO_USER` → `$(id -un)`. Falls `root`, prüft ob Benutzer `jonibox` existiert, sonst ersten Benutzer mit UID `1000` (`getent passwd 1000`).
   - Prüft `sudo`-Berechtigung (`sudo -n true`); falls Passwort erforderlich und `/dev/tty` verfügbar: `sudo -v </dev/tty` (weil `stdin` durch `curl | bash` belegt ist!).
   - Prüft Tools (`curl`, `tar`, `sha256sum`, `python3` – falls `python3` auf einem extrem minimalen System fehlen sollte, erfolgt die JSON-Auswertung erst nach Schritt 4 oder per minimalem Fallback; auf Raspberry Pi OS Bookworm ist `python3` standardmäßig vorinstalliert).
   - Prüft freien Speicherplatz auf `/` (Warnung unter 1024 MB, Abbruch unter 300 MB).
   - Prüft ob eine grafische Session vorhanden ist (`dpkg-query` auf `lightdm` / `wayfire` / `labwc` / `lxsession`): Falls nicht (Raspberry Pi OS Lite), klare Warnung ausgeben, dass Kiosk-UI „Raspberry Pi OS with desktop“ benötigt.
2. **Token vorab validieren (`POST $SERVER_URL/api/setup/validate`):**
   - Header: `Authorization: Bearer $TOKEN`.
   - Bei HTTP `401`: Klare Meldung („Installations-Befehl ist ungültig, abgelaufen oder wurde bereits verwendet. Bitte in der WebApp einen neuen Befehl generieren.“) → `exit 1`.
   - Liest `device_name`, `household_name`, `bundle_sha256`, `bundle_version`, `server_url` aus der JSON-Antwort.
3. **App-Bundle laden & verifizieren:**
   - Erstellt `TMP_DIR="$(mktemp -d)"` mit `trap 'rm -rf "$TMP_DIR"' EXIT`.
   - Lädt `GET $SERVER_URL/api/setup/bundle.tar.gz` mit `Authorization: Bearer $TOKEN`.
   - Berechnet `sha256sum "$TMP_DIR/bundle.tar.gz"` und vergleicht exakt mit `bundle_sha256`. Bei Abweichung → Abbruch!
   - Entpackt nach `$TMP_DIR/stage`.
4. **System-, Paket-, App- & Kiosk-Einrichtung (`jonibox-install.sh`):**
   - Ruft auf:
     ```bash
     sudo env \
       JONIBOX_USER="$TARGET_USER" \
       JONIBOX_DIR="$TARGET_DIR" \
       JONIBOX_CLOUD_URL="$SERVER_URL" \
       JONIBOX_DEVICE_NAME="$DEVICE_NAME" \
       bash "$TMP_DIR/stage/jonibox-install.sh" --no-restart
     ```
   - Merkt sich, ob ein Neustart erforderlich ist (z. B. durch Marker-Datei `JONIBOX_REBOOT_MARKER="$TMP_DIR/needs_reboot"` oder Exit-Info von `jonibox-install.sh`!).
5. **Piper TTS installieren (wenn `--skip-piper` nicht gesetzt):**
   - Führt `sudo env JONIBOX_USER="$TARGET_USER" JONIBOX_PIPER_DIR="$TARGET_DIR/assets/piper" bash "$TARGET_DIR/scripts/setup_piper.sh" --voice "$PIPER_VOICE"` aus.
   - Bei Fehler (`||`): Warnung loggen („Piper TTS konnte nicht installiert werden – espeak-ng/Gong werden als Fallback verwendet. Nachinstallierbar via: sudo $TARGET_DIR/scripts/setup_piper.sh“), aber **Setup erfolgreich fortsetzen**.
6. **Hardware-ID bestimmen & Box automatisch koppeln (`POST $SERVER_URL/api/setup/claim`):**
   - Liest `hardware_id` & `software_version` direkt über das installierte Python-Paket (`jonibox.cloud.credentials.get_hardware_id()` und `jonibox.cloud.cloud_client.SOFTWARE_VERSION`).
   - Sendet `POST $SERVER_URL/api/setup/claim` mit `Authorization: Bearer $TOKEN` und JSON `{ "hardware_id": "...", "software_version": "..." }`.
   - Schreibt die erhaltenen Zugangsdaten über `CredentialsStore(path="$TARGET_DIR/device_credentials.json").save(DeviceCredentials(...))` als `$TARGET_USER` (garantiert exakt das erwartete Schema, atomares Schreiben und `chmod 0600`!).
   - Stellt Besitzer `chown "$TARGET_USER:$TARGET_GROUP" "$TARGET_DIR/device_credentials.json"` und Rechte `chmod 0600` sicher.
7. **Abschluss & Neustart-Logik:**
   - Zeigt kompakte Zusammenfassung (Box-Name, Server-URL, Device-ID, Service-Log-Befehl `journalctl -u jonibox.service -f`).
   - Wenn `NEEDS_REBOOT == 0`: startet `sudo systemctl restart jonibox.service` direkt (sofort online ohne Reboot!).
   - Wenn `NEEDS_REBOOT == 1`:
     - Bei `--no-reboot`: deutlicher Hinweis `Bitte jetzt neu starten: sudo reboot`.
     - Sonst: **10-Sekunden-Countdown** (`10... 9... ... 1...`, mit `Ctrl+C` abbrechbar) und danach `sudo systemctl reboot`.

### 6.3 Gezielte Erweiterungen an `jonibox-install.sh` & `jonibox/config_manager.py`

1. **`jonibox-install.sh` (voll abwärtskompatibel zu `deploy.ps1` & `tests/test_milestone6.py`!):**
   - **Neue optionale Env-Vars:**
     - `JONIBOX_CLOUD_URL` (falls gesetzt: trägt `cloud.server_url` in `$JONIBOX_DIR/config.json` ein – sowohl bei neuer als auch bei bereits vorhandener `config.json`, ohne andere Einstellungen zu überschreiben).
     - `JONIBOX_DEVICE_NAME` (falls gesetzt: trägt `device_name` in `$JONIBOX_DIR/config.json` ein).
     - `JONIBOX_REBOOT_MARKER` (optionaler Dateipfad: wird geschrieben, wenn `NEEDS_REBOOT=1`, damit `bootstrap-pi.sh` zuverlässig erfährt, ob ein Reboot nötig ist).
   - **Dynamischer Piper-Modellpfad:** Bei Erstellung einer neuen `config.json` wird `"piper_model"` auf `"${JONIBOX_DIR}/assets/piper/de_DE-thorsten-medium.onnx"` statt hartcodiertem `/home/jonibox/...` gesetzt.
   - **Desktop-Autologin absichern (optional idempotent):** Wenn `raspi-config` vorhanden ist und `lightdm.service` existiert, sicherstellen, dass Desktop-Autologin aktiv ist (falls nicht, `raspi-config nonint do_boot_behaviour B4` + `NEEDS_REBOOT=1`).
   - **Systemd-Service `jonibox.service`:** Zusätzlich `Environment=JONIBOX_HOME=${JONIBOX_DIR}` (oder `WorkingDirectory` nutzen – siehe nächster Punkt).
2. **`jonibox/config_manager.py` (Unterstützung beliebiger Pi-Benutzernamen wie `pi` oder `jonibox`):**
   - Aktuell prüfen `resolve_config_path()`, `resolve_music_dir()`, `resolve_alarms_dir()`, `resolve_alarms_file()`, `resolve_credentials_path()`, `resolve_piper_dir()` zuerst `if os.path.isdir("/home/jonibox")`.
   - **Verbesserung:** Wenn `_REPO_ROOT` selbst ein reguläres Installationsverzeichnis mit `config.json` oder `device_credentials.json` ist (oder `os.environ.get("JONIBOX_HOME")` gesetzt ist), hat dieses Vorrang vor `/home/jonibox`. Dadurch funktionieren auch Installationen unter `/home/pi` oder `/home/max` selbst dann, wenn auf dem System zusätzlich ein Verzeichnis `/home/jonibox` existieren sollte.
   - `DEFAULT_PIPER_MODEL_PATH` bleibt als Konstante erhalten (Kompatibilität mit bestehenden Tests), `AnnouncementManager` löst fehlende Pfade ohnehin über `self.piper_dir` auf (`resolve_piper_dir()`).

---

## 7. WebApp-UI-Konzept (`Components/Pages/Pair.razor`)

### 7.1 Layout & Tab-Struktur

- Container: `<MudContainer MaxWidth="MaxWidth.Medium" Class="px-0">`
- `<MudTabs @bind-ActivePanelIndex="_activeTabIndex" Elevation="1" Rounded="true" ApplyEffectsToContainer="true" TabPanelsClass="pt-4" Style="border: 1px solid #2E374A; background: #161A23;">`
- **Tab 0 – „Neue Box einrichten“** (`Icons.Material.Rounded.Terminal`):
  - **Kompakte Kurzanleitung** (3 Schritte):
    1. Raspberry Pi OS (*with desktop*, Bookworm) mit dem Raspberry Pi Imager auf SD-Karte flashen (WLAN & SSH aktivieren).
    2. Unten Namen vergeben & Installations-Befehl generieren.
    3. Befehl einmalig per SSH (oder Terminal) auf dem Pi ausführen – Pakete, App, Kiosk-Modus & Kopplung laufen vollautomatisch.
  - **Konfigurationsformular:**
    - `MudTextField` **„Name der JoniBox“** (Default `"JoniBox"`, MaxLength `100`, Placeholder `"z. B. Kinderzimmer"`).
    - `MudSwitch` **„Piper TTS mitinstallieren“** (Default `true`, Beschreibung: *„Natürliche deutsche Offline-Stimme für Eltern-Durchsagen (~65 MB)“*).
    - `MudSwitch` **„Nach Einrichtung automatisch neu starten“** (Default `true`, Beschreibung: *„Startet nach 10s Countdown automatisch in den Kiosk-Modus“*).
    - Hinweis auf Ziel-Haushalt (`HouseholdContext.HouseholdName`).
    - Falls `PiBundleProvider.GetBundleInfo() is null`: `MudAlert Severity.Warning` (*„Das Pi-Installationspaket ist auf diesem Server aktuell nicht verfügbar (nur im Docker-/Release-Build enthalten).“*) + Button deaktiviert.
    - `MudButton` (Primary, Large, FullWidth): **„Installations-Befehl generieren“**.
  - **Ansicht nach Generierung:**
    - Monospace-Code-Block (`#12151C`, Border `#2E374A`) mit dem vollständigen Einzeiler.
    - Großer **„Befehl kopieren“**-Button (`navigator.clipboard.writeText` + Snackbar).
    - **Live-Fortschrittskarte** (via `IDeviceEventBus`):
      - Zustand 1 (*Wartend*): Indeterminate `MudProgressLinear` + *„Warte auf Einrichtung auf dem Raspberry Pi … (gültig bis HH:MM Uhr)“*.
      - Zustand 2 (*Gekoppelt, wartet auf Neustart* – nach `DevicePairedEvent` mit passender `DeviceId` oder `DeviceName`): Grüne `MudPaper` (`border: 1px solid #22C55E`) + *„JoniBox ‚Kinderzimmer‘ erfolgreich eingerichtet & gekoppelt! Warte auf Verbindung nach Neustart …“* + Button **„Zur Übersicht“**.
      - Zustand 3 (*Online* – nach `DevicePresenceChangedEvent(IsOnline = true)`): Status-Chip **„● Online“** + *„Deine JoniBox ist jetzt betriebsbereit!“* + Buttons **„Zur Übersicht“** & **„Weitere Box einrichten“**.
    - Button **„Neuen Befehl erstellen“** (um das Formular zurückzusetzen).
  - **Offene Installations-Befehle (falls vorhanden):**
    - Kompakte Liste aktiver `DeviceProvisioningTokens` des Haushalts (Box-Name, gültig bis `dd.MM. HH:mm`, `DeleteOutline`-Icon zum sofortigen Widerrufen).
- **Tab 1 – „Vorhandene Box koppeln (Code / QR)“** (`Icons.Material.Rounded.QrCode2`):
  - **100 % unverändertes bisheriges Formular** (`_codeInput`, `_deviceName`, `ApprovePairingAsync`, Erfolgskarte).
  - Wenn `/pair?code=...` geöffnet wird, setzt `OnParametersSetAsync` automatisch `_activeTabIndex = 1`!

### 7.2 Server-URL für das kopierbare Command

- Priorität:
  1. `CloudOptions.PublicBaseUrl` (wenn gesetzt und kein Platzhalter-Default `https://jonibox.example.com`, oder wenn in Produktion konfiguriert).
  2. Fallback: `Navigation.BaseUri.TrimEnd('/')` (praktisch für lokale Entwicklung / Tests).
- **Konkrete Regel:** Wenn `CloudOptions.PublicBaseUrl` ungleich leer ist und `Navigation.BaseUri` genutzt wird, ist `Navigation.BaseUri.TrimEnd('/')` in Blazor sogar automatisch die exakt vom Nutzer im Browser aufgerufene URL (hinter `UseForwardedHeaders()` bereits `https://<echte-domain>`!) – daher bevorzugt `CloudOptions.PublicBaseUrl` nur dann verwenden, wenn es nicht der unkonfigurierte Beispielwert `https://jonibox.example.com` ist, sonst `Navigation.BaseUri.TrimEnd('/')`.

---

## 8. Sequenzieller Umsetzungsplan (Phasen S1 – S4)

Die Umsetzung erfolgt in **4 klar abgegrenzten Phasen**. Nach jeder Phase werden alle relevanten Builds & Tests ausgeführt und der Status auf `[DONE]` gesetzt.

### Phase S1: Cloud-Datenmodell, `ProvisioningService` & Cleanup `[DONE]`
- **Aufgaben:**
  1. `SetupOptions` in `cloud/src/JoniBox.Cloud.Web/Options/CloudOptions.cs` anlegen und in `Program.cs` registrieren.
  2. `DeviceProvisioningToken` in `Data/Entities/DeviceEntities.cs` ergänzen, in `AppDbContext.cs` konfigurieren und EF-Core-Migration `AddDeviceProvisioningTokens` erstellen.
  3. `Services/ProvisioningService.cs` (`IProvisioningService` / `ProvisioningService`) implementieren:
     - `CreateTokenAsync` (Membership-Check, Max-Active-Limit, `jb_prov_...`, SHA-256-Hash)
     - `ListActiveTokensAsync`, `RevokeTokenAsync` (strikte `HouseholdId`-Isolation)
     - `ValidateTokenAsync`, `IsAuthorizedForBundleAsync`
     - `ClaimTokenAsync` (atomare Einmal-Einlösung via `ExecuteUpdateAsync` in Transaktion, `Device`-Anlage mit `jb_dev_...`, `DevicePairedEvent` auf `IDeviceEventBus`)
  4. `Workers/StorageCleanupWorker.cs` um automatisches Bereinigen alter `DeviceProvisioningTokens` erweitern.
  5. xUnit-Tests (`cloud/tests/JoniBox.Cloud.Tests/PhaseS1ProvisioningServiceTests.cs`):
     - Erstellen, Auflisten, Widerrufen, Mandanten-Isolation (fremder Haushalt kann nicht widerrufen)
     - Validate vor Claim, Claim erstellt Device + publiziert `DevicePairedEvent`
     - Zweiter Claim / abgelaufenes Token / widerrufenes Token schlägt mit `Unauthorized` fehl
     - Parallele Concurrent-Claims → genau einer gewinnt
     - Max-Active-Token-Limit & CleanupWorker-Purge
- **Exit Criteria:** `dotnet build cloud/JoniBox.Cloud.sln` und `dotnet test cloud/JoniBox.Cloud.sln` vollständig grün.

### Phase S2: Pi-Bundle-Pipeline, Docker-Build & Setup-Endpoints `[PLANNED]`
- **Aufgaben:**
  1. `scripts/build_pi_bundle.sh` erstellen (packt Runtime-Dateien mit LF-Normalisierung, berechnet `.sha256`, erzeugt `bundle-manifest.json`, kopiert `bootstrap-pi.sh`).
  2. `Services/PiBundleProvider.cs` (`IPiBundleProvider` / `PiBundleProvider`) implementieren und als Singleton in `Program.cs` registrieren.
  3. `Endpoints/SetupEndpoints.cs` (`MapSetupEndpoints()`) implementieren:
     - `GET /api/setup/bootstrap.sh` (anonym, `text/x-shellscript; charset=utf-8`, LF)
     - `POST /api/setup/validate` (Bearer `jb_prov_...`)
     - `GET /api/setup/bundle.tar.gz` & `GET /api/setup/bundle.sha256` (Bearer `jb_prov_...` oder `jb_dev_...`)
     - `POST /api/setup/claim` (Bearer `jb_prov_...`)
  4. Rate-Limiting-Policies (`setup-bootstrap`, `device-setup`) und `app.MapSetupEndpoints()` in `Program.cs` registrieren.
  5. Root-`.dockerignore`, `cloud/Dockerfile` (inkl. Bundle-Build-Stage + `/app/pi-bundle`), `cloud/docker-compose.yml` (`context: ..`, `dockerfile: cloud/Dockerfile`) und `cloud/.env.example` aktualisieren.
  6. xUnit-Integrationstests (`cloud/tests/JoniBox.Cloud.Tests/PhaseS2SetupEndpointsTests.cs`):
     - `GET /api/setup/bootstrap.sh` liefert 200, `#!/usr/bin/env bash`, keine `\r\n`
     - `POST /api/setup/validate` (200 mit gültigem Token, 401 ohne/ungültigem Token)
     - `GET /api/setup/bundle.tar.gz` & `.sha256` (401 anonym, 200 mit `jb_prov_...` und mit `jb_dev_...`, SHA-256 passt zum Payload)
     - `POST /api/setup/claim` Ende-zu-Ende: liefert `device_token`, sofortige WSS-Verbindung zu `/ws/device` mit diesem Token funktioniert, zweiter Claim gibt 401.
- **Exit Criteria:** `dotnet test cloud/JoniBox.Cloud.sln` grün; `scripts/build_pi_bundle.sh` baut ein valides Archiv; `docker build -f cloud/Dockerfile .` (falls Docker lokal verfügbar) baut fehlerfrei.

### Phase S3: Bootstrap-Skript & Härtung von `jonibox-install.sh` / `config_manager.py` `[PLANNED]`
- **Aufgaben:**
  1. `scripts/bootstrap-pi.sh` vollständig implementieren (alle 7 Schritte aus Abschnitt 6.2, strikt LF, `set -euo pipefail`, saubere deutsche/englische Statusausgaben, `sudo`-Handling bei `curl | bash`, Fail-Fast-Validate, SHA-256-Check, Piper-Resilienz, Claim + `device_credentials.json` `0600`, 10s-Reboot-Countdown).
  2. `jonibox-install.sh` erweitern:
     - `JONIBOX_CLOUD_URL` und `JONIBOX_DEVICE_NAME` sauber in `config.json` übernehmen (neu & bestehend).
     - `piper_model` dynamisch auf `${JONIBOX_DIR}/assets/piper/de_DE-thorsten-medium.onnx` setzen.
     - Optionales `JONIBOX_REBOOT_MARKER`-File schreiben, wenn `NEEDS_REBOOT=1`.
     - Optional `raspi-config nonint do_boot_behaviour B4` idempotent absichern (nur wenn `raspi-config` & `lightdm` vorhanden).
     - `Environment=JONIBOX_HOME=${JONIBOX_DIR}` in `jonibox.service` ergänzen.
  3. `jonibox/config_manager.py` um `JONIBOX_HOME`-Priorisierung in den `resolve_*`-Funktionen erweitern, damit beliebige Pi-Benutzernamen (`pi`, `jonibox`, eigener Name) zuverlässig funktionieren.
  4. Automatisierte Tests erweitern/anlegen:
     - `tests/test_milestone6.py` prüfen & um Tests für `JONIBOX_CLOUD_URL`/`JONIBOX_DEVICE_NAME`/`JONIBOX_REBOOT_MARKER` ergänzen.
     - Neue Testdatei `tests/test_pi_setup_bootstrap.py`: LF-Check & `bash -n` für `scripts/bootstrap-pi.sh` und `scripts/build_pi_bundle.sh`, CLI-Argument-Parsing-Tests, lokaler Mock-HTTP-Server-Test für Validate → Bundle-SHA-256-Check → Claim-Payload, sowie `JONIBOX_HOME`-Pfadauflösungs-Tests in Python.
- **Exit Criteria:** `python -m unittest discover -s tests -v` vollständig grün; `bash -n` für alle Skripte erfolgreich.

### Phase S4: Blazor-UI (`/pair`) mit Live-Feedback & Dokumentation `[PLANNED]`
- **Aufgaben:**
  1. `cloud/src/JoniBox.Cloud.Web/Components/Pages/Pair.razor` um `MudTabs` erweitern:
     - Tab 0: *„Neue Box einrichten“* (Formular, Generator, Copy-Box, Live-Status via `IDeviceEventBus` inkl. `IDisposable`, Liste offener Setup-Tokens + Widerrufen).
     - Tab 1: *„Vorhandene Box koppeln (Code / QR)“* (bestehendes Formular, automatisch aktiv bei `?code=...`).
  2. `INSTALL.md` aktualisieren:
     - Neues Kapitel **„1. Raspberry Pi Setup – Schnellstart (1-Befehl-Installation aus der Cloud-WebApp)“** an den Anfang stellen (Raspberry Pi Imager → Befehl aus `/pair` kopieren → ausführen → fertig).
     - Bestehende manuelle/SSH-Developer-Deployment-Wege (`deploy.ps1`) als Entwickler-Abschnitt klar abgrenzen.
     - VPS-Docker-Build-Hinweis (`docker compose up -d --build` aus `cloud/` nutzt jetzt automatisch Repo-Root als Context für das Pi-Bundle).
  3. Abschluss-Verifikation:
     - `dotnet test cloud/JoniBox.Cloud.sln`
     - `python -m unittest discover -s tests -v`
     - Manuelle End-to-End-Checkliste (auf echtem Raspberry Pi / frischer SD-Karte).
- **Exit Criteria:** Alle .NET- und Python-Tests grün; `/pair` rendert beide Tabs sauber (Desktop & Mobile); `?code=...` öffnet direkt Tab 2; Live-Update beim Claim & Online-Gehen verifiziert.

---

## 9. Randfälle & Verifikations-Checkliste

Vor Abschluss der Erweiterung sollten folgende Randfälle explizit getestet sein:

| Szenario | Erwartetes Verhalten |
|---|---|
| Frischer Pi mit User `jonibox` (Standard) | Läuft komplett durch, installiert alle Pakete + Piper + Kiosk + koppelt + Reboot nach 10 s → startet direkt im Kiosk & ist online (kein PairingScreen!). |
| Frischer Pi mit anderem User (z. B. `pi`) | Erkennt `$USER`/`$SUDO_USER` automatisch, installiert nach `/home/pi`, setzt `JONIBOX_HOME=/home/pi`, `piper_model=/home/pi/assets/piper/...`, funktioniert identisch. |
| Abgelaufenes / falsches / bereits benutztes Token | Bricht in Schritt 2 (`POST /api/setup/validate`) nach < 1 s mit klarer Meldung ab (kein vergeblicher 15-Minuten-`apt`-Lauf). |
| Netzwerkabbruch während `apt-get` oder `pip3` | Da das Token erst in Schritt 6 (`claim`) verbraucht wird, kann derselbe Befehl innerhalb der 60-Minuten-Frist einfach erneut ausgeführt werden (alles idempotent). |
| HuggingFace/GitHub bei Piper-Download nicht erreichbar | Warnung wird ausgegeben, Setup läuft trotzdem sauber bis zum Claim + Kiosk-Start durch (`espeak-ng`/Gong als Fallback). |
| QR-Code-Scan auf bereits installierter/entkoppelter Box (`/pair?code=123456`) | Öffnet automatisch Tab 2 (*„Code / QR eingeben“*) mit vorausgefülltem Code `123-456` – 100 % kompatibel zum bisherigen Flow. |
| Zwei parallele `claim`-Requests mit demselben Token | Genau einer erhält `200 OK` + `device_token`, der zweite erhält `401 Unauthorized` (atomarer DB-Update). |
| Entkoppeln einer per 1-Befehl-Setup eingerichteten Box | Box schließt WSS mit `4001`, löscht `device_credentials.json` und zeigt den gewohnten `PairingScreen` (QR + Code) für erneute Kopplung über Tab 2. |
