# JoniBox Cloud-WebApp – Architekturkonzept & Agent-Umsetzungsplan (.NET 10 / Blazor)

> **Status:** Finalisiert & freigegeben zur Umsetzung (unabhängig von `PROJECT.md`)  
> **Architektur-Stack:** **.NET 10 LTS (`net10.0`, ASP.NET Core + Blazor InteractiveServer + MudBlazor)**, **PostgreSQL 16 + EF Core**, **Auth0 (OIDC)**, **Docker auf VPS** + schlanker **Python Device Agent** auf dem Raspberry Pi 3B  
> **Speicher- & Mandantenmodell:** Persistente Cloud-Mediathek pro Account/Haushalt mit **5 GiB Speicherlimit** (Mandanten- & Multi-Box-fähig von Tag 1)  
> **Migrationsstrategie:** **Clean Break – keine Rückwärtskompatibilität, kein Dual-Mode, keine Erstmigration lokaler Alben!** Der vorherige Stand ist auf dem alten Branch gesichert; der Umbau erfolgt direkt und konsequent.

---

## 0. Agent-Arbeitsregeln & Verbindliche Leitplanken

Jeder KI-Agent, der dieses Dokument umsetzt, **muss** folgende Regeln einhalten:

1. **Kein Kompatibilitäts-Ballast (Clean Break):**
   - Kein Parallelbetrieb zwischen lokaler Pi-API und Cloud-Agent. `jonibox/api/`, `jonibox/web/`, `scripts/setup_https.sh` und `scripts/setup_smb.sh` werden in Phase `C2` direkt entfernt.
   - Kein *Initial Inventory Sync* für bestehende lokale Pi-Alben – Alben werden frisch über die Cloud angelegt/hochgeladen und synchronisiert.
   - `desktop/` und `pwa/` bleiben während `C1`–`C7` ausschließlich als **Read-Only-Referenz** (für ARD-GraphQL-Queries, Radio-Presets, NFC-Normalisierung, ReplayGain-Frames & UI-Details) im Repo und werden in Phase `C8` vollständig gelöscht.
2. **Sprachrichtlinie (identisch zu `PROJECT.md`):**
   - **Code, Kommentare, Identifiers, Logs, JSON-Protokoll-Keys:** Strikt **Englisch** (C# PascalCase/camelCase intern; Pi↔Cloud-Protokoll einheitlich **`snake_case`**!).
   - **Alle UI-Texte, Meldungen, Fehlermeldungen & Pi-Bildschirme:** Strikt **Deutsch**.
3. **Raspberry Pi Hardware-/OS-Regeln (niemals brechen!):**
   - `os.environ["SDL_AUDIODRIVER"] = "dummy"` muss vor jedem `pygame`-Import in `jonibox/main.py` erhalten bleiben.
   - Touch-UI läuft auf **800×480 Fullscreen**; alle Touch-Buttons (auch im neuen `PairingScreen`) mindestens **60×60 px**.
   - Audio-Steuerung ausschließlich über `mpv` IPC; RFID-Polling non-blocking (`>= 150 ms` Sleep).
   - `LibraryScanner` ignoriert versteckte Verzeichnisse (`.`-Präfix, insbesondere `/home/jonibox/music/.staging/`).
   - Lokales `album.json`-Format bleibt für den Pi-Player erhalten und wird um das optionale Feld `"album_id": "<guid>"` erweitert, damit Sync-Updates und Fortschritts-/Statistik-Events eindeutig zugeordnet sind.
4. **Sequenzielle Meilensteine & Verifikation:**
   - Umsetzung strikt in der Reihenfolge **`C1` → `C8`**.
   - Nach jedem Meilenstein: `dotnet build` / `dotnet test` (und ab `C2` zusätzlich `python -m unittest discover -s tests`) ausführen, Exit Criteria prüfen und den Status im Dokument von `[PLANNED]` auf `[DONE]` setzen.
5. **Konfigurations- und Geheimnis-Hygiene:**
   - Niemals Secrets (`Auth0:ClientSecret`, `ConnectionStrings`, `device_token`) ins Git committen. Immer `.env.example` / `appsettings.Development.json.example` bereitstellen.
   - Auf dem Pi liegt `device_token` ausschließlich in `/home/jonibox/device_credentials.json` (`chmod 600`), niemals in `config.json`.
6. **Referenz-Dateien im bestehenden Repo (vor Portierung in `C5`–`C7` einsehen):**
   - `desktop/src/shared/nfcUtils.ts` & `jonibox/nfc_utils.py` → NFC-UID-Normalisierung
   - `desktop/src/main/services/media/ard.ts` → ARD Audiothek GraphQL-Queries & Kinder-Kategorien
   - `desktop/src/main/services/media/podcast.ts` & `librivox.ts` & `link.ts` → Podcast/LibriVox/Kapitel-Split-Logik
   - `desktop/src/main/services/radioBrowser.ts` → Kuratierte deutsche Kinder-Radiosender & Stream-Check
   - `desktop/src/main/services/audioNormalizer.ts` → Exakte ReplayGain-2.0-Tags (`-18.0 LUFS`, `TXXX` / MP4 / Vorbis)
   - `jonibox/state_machine.py`, `jonibox/alarm_manager.py`, `jonibox/announcement_manager.py`, `jonibox/statistics_manager.py` → Pi-Kernmethoden für `command_handler.py`
7. Regelmäßige commits im conventional commit style, bspw. mit "feat: <message>".
---

## 1. Architektur-Überblick (High-Level)

```text
┌──────────────────────────────────────────────────────────────────────────────┐
│           Eltern-Geräte (Smartphone PWA / Tablet / Desktop Browser)          │
│      Responsive Blazor InteractiveServer WebApp (.NET 10 + MudBlazor)        │
│  • Auth0 Login (OIDC Cookie)    • Media Discovery & Chunked MP3/M4B Upload   │
│  • Live Dashboard & Stats       • Android Web NFC & Box-Tap Tagging (JS)     │
│  • Durchsagen (TTS & Voice)     • Multi-Box Verwaltung & 5 GiB Quota         │
└───────────────────┬───────────────────────────────────────┬──────────────────┘
                    │ Blazor SignalR Circuit (WSS)          │ HTTPS (Auth0 Cookie)
                    │ (UI-Aktionen & Live-State-Push)       │ • Chunked Upload (5 MB)
                    ▼                                       │ • Voice-Clip Upload
┌───────────────────────────────────────────────────────────▼──────────────────┐
│                JoniBox Cloud Server (.NET 10 LTS / Docker auf VPS)           │
│                                                                              │
│  ┌────────────────────────┐   ┌───────────────────────┐   ┌───────────────┐  │
│  │ Blazor Server UI +     │   │ In-Process EventBus   │   │ Background    │  │
│  │ Application Services   │◄─►│ (IDeviceEventBus)     │◄─►│ Workers       │  │
│  │ • Auth0 OIDC Cookie    │   │ • Live Telemetry Push │   │ (Channels +   │  │
│  │ • Household/QuotaGuard │   │ • Sync Progress Push  │   │  IHostedSvc)  │  │
│  │ • Library & Alarms     │   │ • Unknown NFC Push    │   │ • YTMusic/ARD │  │
│  └───────────┬────────────┘   └──────────▲────────────┘   │ • Podcast/LV  │  │
│              │                           │                │ • yt-dlp/ffmp │  │
│              ▼                           ▼                │ • TagLibSharp │  │
│  ┌────────────────────────┐   ┌───────────────────────┐   │ • SkiaSharp   │  │
│  │ PostgreSQL 16 (EF Core)│   │ Device Gateway        │   └───────┬───────┘  │
│  │ • Users & Households   │   │ • WSS /ws/device      │           │          │
│  │ • Devices & Pairing    │   │ • Pairing Endpoints   │           ▼          │
│  │ • Albums & DeviceAlbums│   │ • Range File Download │  ┌────────────────┐  │
│  │ • SyncJobs & Alarms    │   │ • Ephemeral Voice DL  │  │ Persistent Vol │  │
│  └────────────────────────┘   └──────────▲────────────┘  │ (/data/storage)│  │
│                                          │               │ • Audio (5 GiB │  │
│  Optional Sidecar: bgutil-pot-provider   │               │   / Household) │  │
│  (YouTube PO-Tokens für VPS yt-dlp)      │               │ • Covers/DPKey │  │
└──────────────────────────────────────────┼───────────────┴────────────────┘──┘
                                           │ Ausgehend WSS + HTTPS Range-DL
                                           │ (Authorization: Bearer jb_dev_...)
┌──────────────────────────────────────────┴───────────────────────────────────┐
│                 JoniBox (Raspberry Pi 3B – Keine eigene API!)                │
│                                                                              │
│  ┌────────────────────────────────────────────────────────────────────────┐  │
│  │                    jonibox/cloud/ (Python Device Agent)                │  │
│  │  • PairingClient (Code/QR)       • CloudClient (WSS + Reconnect)       │  │
│  │  • CommandHandler                • SyncManager (Range-DL + SHA-256)    │  │
│  └───────────────────────────────────┬────────────────────────────────────┘  │
│                                      ▼                                       │
│  ┌────────────────┐   ┌─────────────────────────┐   ┌─────────────────────┐  │
│  │  RFID Service  ├──►│   State Machine Core    │◄──┤ Config & Alarm Mgr  │  │
│  │  (RC522 SPI)   │   │   + Announcement Mgr    │   │ (lokal offline!)    │  │
│  └────────────────┘   └──────────┬───┬──────────┘   └─────────────────────┘  │
│                                  ▼   ▼                                       │
│                    ┌─────────────────┐ ┌────────────────┐                    │
│                    │ Pygame Touch UI │ │ MPV Audio      │                    │
│                    │ (+ PairingView) │ │ (Lokale SD)    │                    │
│                    └─────────────────┘ └────────────────┘                    │
└──────────────────────────────────────────────────────────────────────────────┘
```

**Kernvorteile:**
- **100 % Offline-First-Playback auf dem Pi:** Alle synchronisierten Alben, Cover, `album.json`, Wecker (`alarms.json`) und `config.json` liegen lokal auf der Pi-SD-Karte.
- **Kein offener Port / keine lokale API / kein lokales CA-Zertifikat auf dem Pi:** Öffentliches HTTPS über den VPS schaltet PWA-Installation, `MediaRecorder` und **Android Chrome Web NFC (`NDEFReader`)** sofort frei.
- **Online-Mediathek als Backup & Multi-Box-Basis:** Alle hochgeladenen/heruntergeladenen Alben bleiben online gespeichert (5 GiB Limit pro Haushalt) und können flexibel auf 1..N Boxen synchronisiert werden.

---

## 2. Technologie-Stack & Verbindliche NuGet-/Python-Pakete

### 2.1 Server & WebApp (`cloud/src/JoniBox.Cloud.Web`, TargetFramework: `net10.0`)

| Paket / Technologie | Exakte NuGet Package ID | Verwendung |
|---|---|---|
| Runtime & Web | `Microsoft.NET.Sdk.Web` (`net10.0`) | ASP.NET Core 10, Blazor InteractiveServer, Minimal APIs, Native WebSockets |
| UI-Komponenten | `MudBlazor` | Responsives Dark-Mode-Theme, `MudLayout` (Desktop-Drawer + Mobile-Bottom-Nav), Dialoge, Slider, Charts, Snackbars |
| Auth0 OIDC | `Auth0.AspNetCore.Authentication` | Server-seitiges OIDC + Secure Cookie (Regular Web Application in Auth0) |
| Datenbank | `Npgsql.EntityFrameworkCore.PostgreSQL` | PostgreSQL 16 + JSONB-Spalten |
| EF Tools | `Microsoft.EntityFrameworkCore.Design` | Code-First Migrationen (`dotnet ef migrations add`) |
| YouTube Music | `YouTubeMusicAPI` | Album-/Künstler-/Playlist-Suche & Track-Verfügbarkeit |
| CLI-Wrapper | `CliWrap` | Typsichere, abbrechbare Ausführung von `yt-dlp`, `ffmpeg`, `ffprobe` |
| Audio-Tags | `TagLibSharp` | Lesen/Schreiben von ID3v2/MP4/FLAC/OGG & **ReplayGain-2.0-Tags** |
| Bildverarbeitung | `SkiaSharp` + `SkiaSharp.NativeAssets.Linux.NoDependencies` | Quadratisches `600×600` JPEG Center-Crop & Fallback-Cover (MIT-Lizenz) |
| ARD / Podcast / LibriVox / Radio | `HttpClient`, `System.Text.Json`, `System.Xml.Linq` | Eingebaut in .NET 10 (keine Drittanbieter-Pakete nötig) |
| Background Jobs | `System.Threading.Channels` + `BackgroundService` | Persistente Media-Download-Queue & Cleanup-Worker ohne Redis |
| Unit-/Integrationstests | `xunit`, `xunit.runner.visualstudio`, `Microsoft.NET.Test.Sdk`, `Microsoft.AspNetCore.Mvc.Testing`, `Microsoft.EntityFrameworkCore.Sqlite` (oder `Testcontainers.PostgreSql`) | Automatisierte Testsuite in `cloud/tests/JoniBox.Cloud.Tests` |

### 2.2 Raspberry Pi Runtime (`requirements.txt`)

- **Behalten:** `Pillow>=10.0.0`, `httpx>=0.27.0` (plus Systempakete `pygame`, `mfrc522`, `mpv`, `piper`).
- **Neu hinzufügen:**
  - `websockets>=13.0` (leichtgewichtiger `asyncio` WSS-Client)
  - `segno>=1.6.0` (pure-Python QR-Code-Generator ohne C-Dependencies für `PairingScreen`)
- **Entfernen:** `fastapi`, `uvicorn`, `python-multipart`.

---

## 3. Mandantenmodell, Auth0 & 5-GiB-Quota-System

### 3.1 Auth0-Konfiguration (Regular Web Application)

- **Auth0 Dashboard Setup:**
  - Application Type: **Regular Web Application**
  - Allowed Callback URLs: `https://<domain>/callback`, `https://localhost:5001/callback`
  - Allowed Logout URLs: `https://<domain>/`, `https://localhost:5001/`
  - **Disable Sign Ups** aktivieren (vorerst nur manuell angelegte/eingeladene Benutzer; später für Multi-User-Betrieb einfach aktivierbar).
- **ASP.NET Core Integration (`Program.cs`):**
  - `AddAuth0WebAppAuthentication(...)` mit Cookie-Auth + `PersistKeysToFileSystem("/data/dpkeys")`.
  - Minimal Endpoints: `GET /account/login`, `GET /account/logout`.
  - **Just-in-Time Provisioning:** Beim ersten Login (`sub`-Claim) wird automatisch ein `User`-Datensatz und – falls kein Invite-Token vorliegt – ein eigener `Household` (`Role = Owner`, `StorageQuotaBytes = 5_368_709_120`) erzeugt.
  - **Haushalts-Einladung:** Ein `Owner` erzeugt einen 24 h gültigen Einmal-Link (`/invite/{token}`), über den ein zweiter Elternteil dem bestehenden Haushalt als `Member` beitritt.
- **Mandanten-Isolation:** Jeder Service-Aufruf und jeder HTTP-Endpoint (Uploads, Covers, Voice) prüft strikt über `IHouseholdContext`, dass das Zielobjekt (`Device`, `Album`, `Alarm`, `MediaJob`) zur `HouseholdId` des eingeloggten Users gehört.

### 3.2 Haushalts-Mediathek (`Albums`) ↔ Multi-Box-Zuweisung (`DeviceAlbums`)

```text
Household (StorageQuotaBytes = 5 GiB, strikt isoliert)
 ├── Members:   Mama (Owner), Papa (Member)
 ├── Albums:    Persistente Cloud-Mediathek (Dateien 1× im Storage unter /data/storage/households/{id}/albums/{albumId}/)
 └── Devices:   1..N gekoppelte JoniBoxen
                 └── DeviceAlbums (N:M):
                      • eigene TagId (NFC-Kachel je Box, Unique pro Device!)
                      • eigener SyncStatus & SyncProgressPercent
                      • eigener Hörbuch-Fortschritt (SavedTrackIndex, SavedTimePos)
                      • eigene Hörstatistiken (StatsJson)
```

- **UX-Optimierung für 1-Box-Haushalte:** Existiert genau eine Box im Haushalt, wird beim Import/Upload die Checkbox *„Direkt auf ‚<BoxName>‘ synchronisieren“* automatisch vorselektiert.

### 3.3 5-GiB-Storage-Quota-Regeln (`QuotaService`)

- **Default:** `5 GiB = 5_368_709_120` Bytes pro Haushalt (in DB pro `Household.StorageQuotaBytes` konfigurierbar).
- **Berechnung:**
  $$\text{UsedBytes} = \sum \text{Albums.TotalBytes} \quad (\text{alle Alben des Haushalts})$$
  $$\text{ReservedBytes} = \sum \text{ActiveMediaJobs.ReservedBytes} + \sum \text{ActiveUploadSessions.TotalExpectedBytes}$$
  $$\text{AvailableBytes} = \max(0,\; \text{StorageQuotaBytes} - \text{UsedBytes} - \text{ReservedBytes})$$
- **Durchsetzung:** Atomare Prüfung vor Start jedes Media-Downloads und vor `/api/uploads/init`. Bei Überschreitung Abbruch mit klarer deutscher Meldung.
- **Audio-Komprimierung zur Quota-Schonung:** Konfigurierbare Ziel-Bitrate bei Transkodierung (`Media:MusicBitrateKbps = 192`, `Media:AudiobookBitrateKbps = 128`).
- **Lösch-Optionen in der UI:**
  1. *„Von dieser Box entfernen“* → `DeviceAlbum` wird auf `PendingDelete` gesetzt, `DELETE_ALBUM`-Sync-Job wird erzeugt; Album bleibt in der Cloud-Mediathek.
  2. *„Endgültig aus Cloud & von allen Boxen löschen“* → erzeugt `DELETE_ALBUM`-Jobs für alle verknüpften Boxen, löscht Storage-Dateien und gibt Cloud-Quota sofort frei.

---

## 4. Konfigurationsschema (`appsettings.json` / Environment)

```json
{
  "ConnectionStrings": {
    "Default": "Host=localhost;Port=5432;Database=jonibox;Username=jonibox;Password=changeme"
  },
  "Cloud": {
    "PublicBaseUrl": "https://jonibox.example.com"
  },
  "Auth0": {
    "Domain": "your-tenant.eu.auth0.com",
    "ClientId": "...",
    "ClientSecret": "..."
  },
  "Storage": {
    "RootPath": "/data/storage",
    "DataProtectionKeysPath": "/data/dpkeys",
    "DefaultQuotaBytes": 5368709120,
    "MaxSingleFileBytes": 157286400,
    "MaxUploadSessionBytes": 2147483648,
    "UploadChunkMaxBytes": 16777216,
    "EphemeralBlobTtlMinutes": 5
  },
  "Media": {
    "YtDlpPath": "yt-dlp",
    "FfmpegPath": "ffmpeg",
    "FfprobePath": "ffprobe",
    "PotProviderUrl": "",
    "YtDlpCookiesPath": "",
    "YtDlpProxy": "",
    "MusicBitrateKbps": 192,
    "AudiobookBitrateKbps": 128,
    "MaxConcurrentJobs": 2
  }
}
```

---

## 5. Pi ↔ Cloud Protokoll-Spezifikation (Exakte Contracts)

Alle JSON-Payloads zwischen Python-Pi und ASP.NET-Core-Server nutzen konsequent **`snake_case`**.

### 5.1 Pairing Endpoints (Unauthentifiziert, Rate-Limited)

1. **`POST /api/device/pairing/init`**
   - Request: `{ "hardware_id": "rpi-10000000a1b2c3d4", "software_version": "3.0.0" }`
   - Response `200`:
     ```json
     {
       "pairing_id": "0195a8f2-...",
       "code": "482-917",
       "poll_secret": "ps_...",
       "expires_in_seconds": 600,
       "verify_url": "https://jonibox.example.com/pair?code=482917"
     }
     ```
2. **`POST /api/device/pairing/poll`**
   - Request: `{ "pairing_id": "0195a8f2-...", "poll_secret": "ps_..." }`
   - Response `200` (solange offen): `{ "status": "pending" }`
   - Response `200` (abgelaufen): `{ "status": "expired" }`
   - Response `200` (einmalig nach Bestätigung in Blazor `/pair`):
     ```json
     {
       "status": "approved",
       "device_id": "0195a901-...",
       "device_token": "jb_dev_9xK2..."
     }
     ```
   - *Sicherheit:* `OneTimeToken` wird verschlüsselt (ASP.NET Core Data Protection) in `PairingSession` zwischengespeichert und unmittelbar nach einmaliger Auslieferung auf `null` gesetzt (`Status = Consumed`). `Device.TokenHash` speichert ausschließlich `SHA-256(device_token)`.

### 5.2 Authentifizierte Device-HTTP-Endpoints (`Authorization: Bearer jb_dev_...`)

| Methode & Pfad | Zweck |
|---|---|
| `GET /api/device/sync/jobs` | Liefert ausstehende Sync-Jobs (`pending` / `in_progress`) geordnet nach `priority ASC, created_at ASC`. |
| `GET /api/device/sync/jobs/{jobId}/manifest` | Liefert Manifest für `download_album` / `update_meta` / `update_cover` inkl. `album_json`, `total_bytes` und Dateiliste (`name`, `size`, `sha256`, `url`). |
| `GET /api/device/files/{albumId}/{fileName}` | Streamt Audio-/Cover-Datei mit **`EnableRangeProcessing = true`** (`Accept-Ranges: bytes`, HTTP `206 Partial Content`). Prüft strikt, dass `albumId` dem authentifizierten `device_id` zugewiesen ist! |
| `GET /api/device/ephemeral/{blobId}` | Streamt kurzlebige Sprachdurchsage (prüft `device_id` + `ExpiresAt > UtcNow`). |

### 5.3 Persistenter Device WebSocket (`WSS /ws/device`)

- **Auth:** HTTP-Header `Authorization: Bearer jb_dev_...` beim Handshake. Ungültiges/widerrufenes Token → HTTP `401` (bzw. bei aktivem Socket Close-Code **`4001`** → Pi löscht `device_credentials.json` und wechselt in `PairingScreen`).
- **Keepalive & Reconnect:** Ping/Pong alle 20 s; Exponential Backoff + Jitter (`1s → 2s → 5s → 10s → 30s → max 60s`).
- **JSON-Envelope:**
  ```json
  {
    "v": 1,
    "id": "msg_uuid",
    "type": "COMMAND | EVENT | ACK",
    "action": "STATUS_SNAPSHOT",
    "ts": "2026-11-26T20:30:00Z",
    "reply_to": null,
    "ok": true,
    "error": null,
    "payload": { }
  }
  ```

#### Events (Pi → Cloud)

| `action` | Payload (wesentliche Felder) |
|---|---|
| `DEVICE_HELLO` | `software_version`, `disk_free_bytes`, `disk_total_bytes`, `config_version`, `alarms_version`, `alarm_sounds` (`[{id, name, filename}]`), `installed_albums` (`[{album_id, folder, meta_version, content_version}]`), `status` (`DeviceStatus`) |
| `STATUS_SNAPSHOT` | Vollständiges `DeviceStatus` (Playback, Volume, WiFi, Alarm, Announcement, Radio-ICY, Bedtime, Sleep, `current_tag`, `last_unknown_tag`) |
| `HEARTBEAT` | `wifi` (`connected`, `ssid`, `signal_dbm`, `signal_percent`, `ip_address`), `uptime_seconds`, `disk_free_bytes`, `disk_total_bytes` |
| `UNKNOWN_TAG_SCANNED` | `tag_id` (normalisierte dezimale ID), `scanned_at` |
| `SYNC_PROGRESS` | `job_id`, `album_id`, `stage`, `current_file`, `completed_files`, `total_files`, `bytes_downloaded`, `bytes_total`, `percent` (gedrosselt auf max. 2/s) |
| `SYNC_JOB_RESULT` | `job_id`, `album_id`, `status` (`completed` \| `failed`), `error_code`, `error_message`, `meta_version`, `content_version` |
| `PROGRESS_UPDATED` | `album_id`, `saved_track_index`, `saved_time_pos` |
| `STATISTICS_DELTA` | `albums`: `[{ album_id, album_stats, tracks }]` |
| `ANNOUNCEMENT_REPLY` | *(Vorbereitet für Quick-Replies)* `announcement_id`, `reply_id`, `reply_text`, `dismissed_by` |

#### Commands (Cloud → Pi, jeweils mit `ACK`)

| `action` | Payload | Offline-Verhalten |
|---|---|---|
| `SYNC_WAKEUP` | `{}` | Persistent in `SyncJobs`, bei Connect automatisch getriggert |
| `SET_VOLUME` | `{ "virtual_volume": 45 }` | Nur live |
| `APPLY_CONFIG` | Vollständiges `config`-Objekt + `version` | Auch als `SyncConfig`-Job in `SyncJobs` |
| `APPLY_ALARMS` | `{ "alarms": [...] }` | Auch als `SyncAlarms`-Job in `SyncJobs` |
| `ALARM_TEST` / `ALARM_SNOOZE` / `ALARM_DISMISS` | `{ "alarm_id": "..." }` (bei Test) | Nur live |
| `ANNOUNCE_TTS` | `{ "text": "...", "icon": "🍽️", "resume_playback": true }` | Nur live |
| `ANNOUNCE_AUDIO` | `{ "blob_id": "...", "download_url": "/api/device/ephemeral/...", "text": "...", "icon": "🎙️", "resume_playback": true }` | Nur live |
| `ANNOUNCE_DISMISS` | `{}` | Nur live |
| `RESET_ALBUM_PROGRESS` / `RESET_ALBUM_STATS` | `{ "album_id": "..." }` | Auch als Sync-Job in `SyncJobs` |
| `RESCAN_LIBRARY` / `SYSTEM_REBOOT` / `SYSTEM_RESTART_PLAYER` / `SYSTEM_SHUTDOWN` | `{}` | Nur live |

---

## 6. Synchronisations-Pipeline (Cloud → Pi)

1. **Prioritäten in `SyncJobs`:**
   - `10`: `SyncConfig`, `SyncAlarms`
   - `20`: `UpdateMeta`, `UpdateCover`, `ResetProgress`, `ResetStats`
   - `30`: `DeleteAlbum`
   - `40`: `DownloadAlbum` (große Audio-Downloads)
2. **Download-Ablauf auf dem Pi (`jonibox/cloud/sync_manager.py`):**
   - Prüft vorab `disk_free_bytes > total_bytes + (config.cloud.min_free_disk_mb * 1024 * 1024)`. Bei Mangel → `SYNC_JOB_RESULT(failed, error_code="INSUFFICIENT_STORAGE")`.
   - Lädt Dateien sequenziell (`concurrency = 1`, 64-KB-Chunks, optionales `max_download_rate_kbps`-Throttling) in `/home/jonibox/music/.staging/<album_id>/`.
   - **Range-Resume:** Existiert `<file>.part`, sendet Pi `Range: bytes=<existing_size>-` (bei `206` anhängen, bei `200` neu starten).
   - **Integrität:** Nach Download jeder Datei `SHA-256`-Prüfung; bei Mismatch Datei löschen und bis zu 3× neu versuchen.
   - **Atomarer Commit:** Schreibt `album.json` (inkl. `"album_id"`) atomar, verschiebt `.staging/<album_id>` atomar nach `/home/jonibox/music/<folder_slug>/` (bei Update eines bestehenden Ordners: `statistics.json` sichern & übernehmen), ruft `library_scanner.scan()` auf, sendet `SYNC_JOB_RESULT(completed)`.
3. **Delta-Sync:**
   - `UpdateMeta`: Aktualisiert ausschließlich `album.json` im Zielordner (`album_id`-Lookup über `LibraryScanner`), rescannt.
   - `UpdateCover`: Lädt nur `cover.jpg` nach `.staging/`, verifiziert `SHA-256`, ersetzt `cover.jpg` atomar.
   - `DeleteAlbum`: Stoppt Wiedergabe falls das zu löschende Album gerade aktiv ist, löscht Ordner rekursiv, rescannt.

---

## 7. Blazor InteractiveServer: JS-Interop & Minimal-API-Brücken

Um die Vorteile von Blazor InteractiveServer (kein REST-Boilerplate für UI-Logik, sofortiger State-Push via `IDeviceEventBus`) voll zu nutzen, ohne den SignalR-Circuit zu überlasten, gelten folgende feste Grenzen:

1. **Chunked Browser-Upload (`wwwroot/js/chunkedUploader.js` + `/api/uploads/*`):**
   - **Verboten:** Große MP3-/M4B-Dateien über Blazor `<InputFile>` durch SignalR schicken!
   - **Umsetzung:** Drag-&-Drop-Zone für Ordner (`webkitdirectory` / `webkitGetAsEntry`) oder Dateien → JS lädt Dateien in **5-MB-Chunks** (bis zu 3 parallel, Retry bei Netzwerkfehler) per `fetch()` mit Auth0-Cookie an:
     - `POST /api/uploads/init` (prüft 5-GiB-Quota & reserviert `TotalExpectedBytes`)
     - `PUT /api/uploads/{sessionId}/files/{fileIndex}/chunks/{chunkIndex}`
     - `POST /api/uploads/{sessionId}/complete` (analysiert Tags/Cover via `TagLibSharp` & `.m4b`-Kapitel via `ffprobe`, gibt `UploadInspectResult` zurück)
   - Live-Fortschritt ruft per `DotNetObjectReference` die Blazor-Komponente auf; nach `complete` öffnet sich direkt die Stage-2-Album-Detail-Ansicht.
2. **Android Chrome Web NFC (`wwwroot/js/webNfc.js`):**
   - Feature-Detection `'NDEFReader' in window`; startet Scan und liefert `serialNumber` per `DotNetObjectReference` an C# `NfcUtils.NormalizeTagId()`.
   - Fallback auf iOS/Desktop: Live-Button **`⚡ Zuletzt gescannte Kachel übernehmen`** (gespeist durch `UNKNOWN_TAG_SCANNED` über `IDeviceEventBus`).
3. **Sprachdurchsagen (`wwwroot/js/voiceRecorder.js` + `POST /api/devices/{deviceId}/announce/audio`):**
   - Aufzeichnung über `MediaRecorder`, Upload per `fetch()` (Auth0-Cookie) als `multipart/form-data` → Server speichert `EphemeralBlob` (TTL 5 Min.) und schickt `COMMAND: ANNOUNCE_AUDIO` an den Pi.
4. **Cover-Auslieferung (`GET /api/media/covers/{albumId}`):**
   - Auth0-Cookie + Haushalts-Check + `ETag` / `Cache-Control: private, max-age=86400` (niemals Covers als Base64 über SignalR schicken!).
5. **PWA (`wwwroot/manifest.webmanifest` + `wwwroot/sw.js`):**
   - Icons (`192`, `512`, `maskable`), schlanker Service Worker (cached nur statische Assets + deutsche Offline-Fallback-Seite, niemals `/_blazor`, `/account/*` oder `/api/*`), benutzerdefinierter deutscher Blazor-Reconnect-Banner.

---

## 8. Persistenz-Entscheidung & Datenbankschema (PostgreSQL 16 + EF Core)

### 8.1 Auswahl der Datenbank-Engine (PostgreSQL vs. SQLite vs. MongoDB)

Auf dem VPS stehen PostgreSQL, MongoDB und lokales SQLite zur Auswahl. **Verbindliche Wahl: PostgreSQL** (Anbindung an die bestehende VPS-PostgreSQL-Instanz mit eigener Datenbank `jonibox` und dediziertem DB-User; für lokale Entwicklung optionaler `postgres`-Container via Docker-Compose-Profil `local-db`):

| Kriterium | **PostgreSQL (Gewählt)** | SQLite (gemountetes Volume) | MongoDB |
|---|---|---|---|
| **Datenmodell** | Perfekt für strikte Relationen (`Users` ↔ `Households` ↔ `Devices` ↔ `DeviceAlbums` ↔ `Albums`) **plus** natives `JSONB` für flexible Payloads (`Tracks`, `Stations`, `Stats`, `ReportedStatus`). | Relational ok, aber eingeschränkte Nebenläufigkeit & kein echtes `JSONB`/Row-Locking. | Dokumentenmodell passt schlecht zu strengen N:M-Constraints, Foreign Keys & Unique-Tag-Regeln. |
| **Nebenläufigkeit** | Problemlos bei parallelem Blazor-SignalR-Traffic, Pi-WebSocket-Events (`HEARTBEAT`, `SYNC_PROGRESS`), Chunked-Uploads & Background-Workern. | Risiko von Write-Lock-Konflikten (`SQLITE_BUSY`) bei parallelen Writes & mehreren Boxen/Usern. | Gut, aber unnötig komplex für ACID-Quota-Transaktionen. |
| **5-GiB-Quota & Multi-User** | Echte ACID-Transaktionen (`FOR UPDATE`) für atomare Quota-Prüfung & zukunftssicher für spätere Multi-User-Skalierung. | Für reinen Einzelbetrieb ok, limitiert aber spätere Multi-User-/Container-Skalierung. | Mehr Aufwand für konsistente Relationen + Quota-Guards. |
| **.NET 10 / EF Core** | Erstklassiger Provider (`Npgsql.EntityFrameworkCore.PostgreSQL`), partielle Unique-Indizes out-of-the-box. | Gut (wird weiter als schneller Test-Provider in xUnit genutzt). | EF-Core-Provider deutlich eingeschränkter. |
| **VPS-Betrieb** | **Bereits auf dem VPS vorhanden** – kein zusätzlicher DB-Container in Produktion nötig. | Einfach, aber manueller Backup-Locking-Aufwand (`VACUUM`/WAL). | Zusätzliche Infrastruktur ohne fachlichen Mehrwert. |

### 8.2 Relationales Schema

```text
Users (Id, Auth0Sub [UNIQUE], Email, DisplayName, CreatedAt)
  └── HouseholdMembers (HouseholdId, UserId, Role [Owner|Member], JoinedAt)  [PK: HouseholdId, UserId]
        └── Households (Id, Name, StorageQuotaBytes [Default 5 GiB], CreatedAt)
              ├── HouseholdInvites (Id, HouseholdId, TokenHash, ExpiresAt, UsedByUserId, UsedAt)
              ├── Devices (Id, HouseholdId, Name, HardwareId, TokenHash [UNIQUE], IsOnline,
              │            LastSeenAt, SoftwareVersion, DiskFreeBytes, DiskTotalBytes,
              │            DesiredConfigJson, DesiredConfigVersion, ReportedStatusJson,
              │            AlarmSoundsJson, CreatedAt)
              │     ├── Alarms (Id, DeviceId, Time, Label, Enabled, WeekdaysJson, Sound,
              │     │           Volume, FadeInSeconds, SnoozeMinutes, MaxSnoozeCount, UpdatedAt)
              │     ├── SyncJobs (Id, DeviceId, AlbumId?, JobType, Priority, Status,
              │     │             ProgressPercent, PayloadJson, ErrorMessage, Attempts,
              │     │             CreatedAt, UpdatedAt)
              │     └── EphemeralBlobs (Id, DeviceId, Purpose, StorageKey, MimeType, SizeBytes, ExpiresAt)
              ├── Albums (Id, HouseholdId, FolderSlug, MediaType [album|radio], Titel, Interpret,
              │           Audiobook, StreamUrl, StationsJson, TracksJson, CoverStorageKey,
              │           ManifestJson, TotalBytes, MetaVersion, ContentVersion, CreatedAt, UpdatedAt)
              ├── DeviceAlbums (DeviceId, AlbumId, TagId, SyncStatus, SyncedMetaVersion,
              │                 SyncedContentVersion, SyncProgressPercent, LastError,
              │                 SavedTrackIndex, SavedTimePos, StatsJson, UpdatedAt)
              │                 [PK: DeviceId, AlbumId; Partial UNIQUE Index on (DeviceId, TagId) WHERE TagId <> '']
              ├── MediaJobs (Id, HouseholdId, TargetDeviceIdsJson, ProviderId, RequestJson,
              │              ReservedBytes, Status, Stage, ProgressPercent, Message,
              │              ResultAlbumId?, ErrorMessage, CreatedAt, UpdatedAt)
              └── UploadSessions (Id, HouseholdId, TotalExpectedBytes, ReceivedBytes, TempPath,
                                  Status, ExpiresAt, CreatedAt)

PairingSessions (Id, Code [UNIQUE while Pending], HardwareId, PollSecretHash, Status,
                 ExpiresAt, ClaimedByUserId, HouseholdId, DeviceId, OneTimeTokenProtected, CreatedAt)
```

---

## 9. Ziel-Repository-Struktur

```text
JoniBox/
├── jonibox/                              # Raspberry Pi Python Core (Clean Break!)
│   ├── main.py                           # Startet CloudAgent statt APIServer
│   ├── config_manager.py                 # cloud-Section (statt network-Section)
│   ├── state_machine.py                  # + Cloud-Event-Callbacks & Pairing-Modus
│   ├── audio_engine.py                   # Unverändert
│   ├── rfid_service.py                   # Unverändert
│   ├── alarm_manager.py                  # Unverändert (lokal offline)
│   ├── announcement_manager.py           # Unverändert (lokales Piper TTS + Voice-Clips)
│   ├── library_scanner.py                # Ignoriert .staging/, kennt album_id
│   ├── statistics_manager.py             # Delta-Export für Cloud-Sync
│   ├── nfc_utils.py                      # Unverändert
│   ├── cloud/                            # NEU: Python Device Agent
│   │   ├── __init__.py
│   │   ├── credentials.py                # device_credentials.json (chmod 600)
│   │   ├── pairing_client.py             # /api/device/pairing/init + /poll
│   │   ├── protocol.py                   # JSON-Envelope & Action-Konstanten
│   │   ├── cloud_client.py               # Persistenter WSS-Client + Reconnect + Heartbeat
│   │   ├── command_handler.py            # Dispatcht Cloud-Commands auf Pi-Subsysteme
│   │   ├── sync_manager.py               # Range-Downloads, SHA-256, .staging/, Delta-Sync
│   │   └── unpair.py                     # CLI-Helper: python3 -m jonibox.cloud.unpair
│   └── ui/
│       └── screens/
│           └── pairing_screen.py         # NEU: 800×480 QR-Code (segno) + 6-stelliger Code
│   # ENTFERNT IN C2: jonibox/api/ und jonibox/web/
├── cloud/                                # NEU: .NET 10 Solution
│   ├── JoniBox.Cloud.sln
│   ├── Dockerfile                        # mcr.microsoft.com/dotnet/sdk:10.0 -> aspnet:10.0 + ffmpeg + yt-dlp + deno
│   ├── docker-compose.yml                # postgres + web + caddy + optional pot-provider
│   ├── Caddyfile
│   ├── .env.example
│   ├── src/
│   │   └── JoniBox.Cloud.Web/
│   │       ├── JoniBox.Cloud.Web.csproj  # <TargetFramework>net10.0</TargetFramework>
│   │       ├── Program.cs
│   │       ├── appsettings.json
│   │       ├── Auth/                     # Auth0 OIDC, IHouseholdContext, DeviceTokenAuthHandler
│   │       ├── Data/                     # AppDbContext, Entities/, Migrations/
│   │       ├── Realtime/                 # IDeviceEventBus, DeviceConnectionManager, DeviceWebSocketHandler
│   │       ├── Endpoints/                # DevicePairing, DeviceSync, DeviceFiles, Uploads, Covers, Voice
│   │       ├── Services/                 # PairingService, QuotaService, SyncQueueService, LibraryService,
│   │       │                             # AlarmService, AnnouncementService, DeviceCommandService, BackupService
│   │       ├── Media/                    # IMediaProvider, YouTubeMusicProvider, ArdAudiothekProvider,
│   │       │                             # PodcastProvider, LibriVoxProvider, UniversalLinkProvider,
│   │       │                             # RadioBrowserProvider, YtDlpRunner, MediaPackagerService,
│   │       │                             # ReplayGainService, NfcUtils
│   │       ├── Workers/                  # MediaJobWorker, StorageCleanupWorker
│   │       ├── Components/
│   │       │   ├── Layout/               # MainLayout (MudLayout Desktop+Mobile), DeviceSelector, QuotaBar
│   │       │   ├── Pages/                # Dashboard, Discover, Library, Announce, Alarms, Settings, Pair, Invite
│   │       │   └── Dialogs/              # AlbumEditorDialog, TrackListEditor, RadioBuilder, NfcTagDialog
│   │       └── wwwroot/
│   │           ├── manifest.webmanifest
│   │           ├── sw.js
│   │           ├── icons/
│   │           └── js/                   # chunkedUploader.js, webNfc.js, voiceRecorder.js
│   └── tests/
│       └── JoniBox.Cloud.Tests/          # xUnit Testprojekt
├── Alarms/                               # Lokale Wecktöne für Pi
├── assets/                               # Pi-Assets & Mascots
├── docs/
│   ├── MEDIA_DISCOVERY_UI_REDESIGN.md
│   └── CLOUD_WEBAPP_CONCEPT.md           # Dieses Dokument
├── tests/                                # Python-Tests (Pi Core + Cloud Agent)
├── deploy.ps1                            # Vereinfacht in C8: nur noch Pi-Code + Alarms
└── requirements.txt                      # Pillow, httpx, websockets, segno
```

---

## 10. VPS-Deployment (`cloud/Dockerfile` & `cloud/docker-compose.yml`)

- **All-in-One Docker-Container (Multi-Stage `cloud/Dockerfile`, alle Dependencies vorinstalliert):**
  - **Build-Stage:** `mcr.microsoft.com/dotnet/sdk:10.0` (`dotnet restore` + `dotnet publish -c Release`)
  - **Runtime-Stage:** `mcr.microsoft.com/dotnet/aspnet:10.0` mit allen benötigten System- & Media-Dependencies fest im Image:
    - `ffmpeg` (inkl. `ffprobe` für EBU-R128-ReplayGain, Transkodierung & `.m4b`/YouTube-Kapitel-Split)
    - `yt-dlp` (aktuelles Linux-Standalone-Binary, inkl. `python3` falls benötigt)
    - `deno` (JS-Runtime für `yt-dlp` YouTube-JS-Challenges)
    - `libfontconfig1` & `fonts-dejavu-core` (für `SkiaSharp` Text-Rendering auf Fallback-Covern unter Linux)
    - `ca-certificates`, `curl` (HTTPS & Docker-`HEALTHCHECK` gegen `GET /health`)
    - Non-Root-User (`app`), beschreibbare Mount-Punkte `/data/storage` und `/data/dpkeys`
- **Docker Compose Services:**
  - `postgres` (`postgres:16-alpine`, Volume `pg_data`, **`profiles: ["local-db"]`** – nur für lokale Entwicklung; auf dem VPS wird direkt die **bereits vorhandene PostgreSQL-Instanz** über `ConnectionStrings__Default` mit eigener DB `jonibox` & eigenem DB-User angebunden!)
  - `pot-provider` (`brainicism/bgutil-ytdlp-pot-provider:latest`, optional via Docker-Profil oder aktiv als Schutz gegen VPS-YouTube-Bot-Checks)
  - `web` (Volumes `storage_data:/data/storage`, `dp_keys:/data/dpkeys`)
  - `caddy` (`caddy:2-alpine`, Ports `80`/`443`, automatisches Let's Encrypt HTTPS + WebSocket-Forwarding für `/_blazor` und `/ws/device` – optional, falls auf dem VPS bereits ein Reverse Proxy läuft)
- **ASP.NET Core Pflicht-Middleware für VPS hinter Reverse Proxy:**
  - `UseForwardedHeaders()` (`XForwardedFor | XForwardedProto`, `KnownNetworks`/`KnownProxies` konfiguriert)
  - `AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(dpKeysPath))`
  - Automatische EF-Core-Migration beim Start (konfigurierbar)

---

## 11. Detaillierter Umsetzungsplan (Milestones C1 – C8)

### Phase C1: .NET 10 Cloud-Fundament, Auth0, EF Core & MudBlazor-Shell `[DONE]`
- **Aufgaben:**
  1. Solution `cloud/JoniBox.Cloud.sln`, Web-Projekt `JoniBox.Cloud.Web` (`net10.0`) und xUnit-Projekt `JoniBox.Cloud.Tests` anlegen.
  2. Alle EF-Core-Entities (`User`, `Household`, `HouseholdMember`, `HouseholdInvite`, `Device`, `PairingSession`, `Album`, `DeviceAlbum`, `SyncJob`, `Alarm`, `MediaJob`, `UploadSession`, `EphemeralBlob`), Indizes (inkl. partiellem Unique-Index auf `(DeviceId, TagId)`), `AppDbContext` und Initial-Migration erstellen.
  3. `Auth0.AspNetCore.Authentication` (OIDC + Cookie), `/account/login`, `/account/logout`, Just-in-Time Provisioning, `IHouseholdContext` (strikte Mandantentrennung) und `/invite/{token}`-Flow implementieren.
  4. `QuotaService` (`5 GiB` Default-Limit, atomare Prüfung/Reservierung) inkl. xUnit-Tests umsetzen.
  5. Responsive MudBlazor-Shell (`MainLayout`, Dark-Theme, Desktop-Drawer, Mobile-Bottom-Nav, Geräte-Umschalter, Quota-Balken, PWA `manifest.webmanifest`, `sw.js`, deutscher Blazor-Reconnect-Banner) bauen.
  6. `Dockerfile`, `docker-compose.yml`, `Caddyfile` und `.env.example` anlegen.
- **Exit Criteria:** `dotnet build` & `dotnet test` grün; Login über Auth0 funktioniert; neuer User erhält automatisch einen 5-GiB-Haushalt; Einladung eines 2. Elternteils funktioniert; Mandanten-Isolation durch xUnit-Tests nachgewiesen.

### Phase C2: Device-Pairing, WSS-Gateway & Direkter Pi-Umbau (Clean Break!) `[PLANNED]`
- **Aufgaben (Cloud):**
  1. `PairingService` & Minimal-API-Endpoints `POST /api/device/pairing/init`, `POST /api/device/pairing/poll` (Rate-Limited, 6-stelliger Code, 10 Min. TTL, Einmal-Auslieferung via Data Protection).
  2. Blazor-Seite `/pair` (unterstützt `?code=...` QR-Deep-Link & manuelle Eingabe, Geräte-Name, Haushalts-Zuordnung).
  3. `DeviceTokenAuthHandler` (`Authorization: Bearer jb_dev_...`, SHA-256-Hash-Vergleich), `DeviceConnectionManager`, `IDeviceEventBus` und `DeviceWebSocketHandler` (`WSS /ws/device`, JSON-Envelope, Ping/Pong, Close-Code `4001` bei Revoke).
- **Aufgaben (Raspberry Pi – Clean Break ohne Rückwärtskompatibilität!):**
  1. **Löschen:** `jonibox/api/`, `jonibox/web/`, `scripts/setup_https.sh`, `scripts/setup_smb.sh`; `fastapi`, `uvicorn`, `python-multipart` aus `requirements.txt` entfernen und durch `websockets`, `segno` ersetzen.
  2. `jonibox/config_manager.py`: `network`-Section direkt durch `cloud`-Section (`server_url`, `heartbeat_interval_seconds`, `max_download_rate_kbps`, `min_free_disk_mb`) ersetzen.
  3. `jonibox/cloud/` implementieren: `credentials.py` (`chmod 600`), `pairing_client.py`, `protocol.py`, `cloud_client.py` (WSS + Exponential Backoff Reconnect + Heartbeat + `4001`-Revoke-Handling), `unpair.py`.
  4. `jonibox/ui/screens/pairing_screen.py` bauen (800×480, großer QR-Code via `segno` + `Pillow`, klarer Code `XXX-XXX`, `↻ Neuen Code`-Touch-Button ≥ 60×60 px, WLAN-Fehlerhinweis) und in `StateMachine` + `UIRenderer` integrieren.
  5. `jonibox/main.py` direkt auf `CloudClient`/`PairingClient` statt `APIServer` umstellen.
  6. Veraltete FastAPI/PWA-Tests in `tests/` entfernen und neue Unit-Tests (`tests/test_cloud_pairing.py`, `tests/test_cloud_client.py`) schreiben.
- **Exit Criteria:** Pi startet ohne API/offene Ports, zeigt QR & Code auf dem Display, koppelt sich über `/pair`, speichert `device_credentials.json`, verbindet sich per WSS und erscheint live als **Online** im Blazor-Header; Entkoppeln aus der WebApp setzt den Pi sofort zurück in den `PairingScreen`.

### Phase C3: Live-Dashboard, Fernsteuerung, Wecker, Settings & Statistiken `[PLANNED]`
- **Aufgaben (Pi):**
  1. `jonibox/cloud/command_handler.py`: Implementiert `SET_VOLUME`, `APPLY_CONFIG`, `APPLY_ALARMS`, `ALARM_TEST`/`SNOOZE`/`DISMISS`, `RESCAN_LIBRARY`, `RESET_ALBUM_PROGRESS`, `RESET_ALBUM_STATS`, `SYSTEM_REBOOT`/`RESTART_PLAYER`/`SHUTDOWN`.
  2. `StateMachine`-Event-Hooks an `CloudClient`: sendet `DEVICE_HELLO` (inkl. `alarm_sounds` & SD-Speicher), `STATUS_SNAPSHOT` (bei Zustandsänderungen), `HEARTBEAT`, `UNKNOWN_TAG_SCANNED`, `PROGRESS_UPDATED`, `STATISTICS_DELTA`.
  3. `jonibox/cloud/sync_manager.py` (Teil 1): Verarbeitet `SyncConfig`, `SyncAlarms`, `ResetProgress`, `ResetStats` aus `GET /api/device/sync/jobs`.
- **Aufgaben (Cloud & Blazor UI):**
  1. `DeviceCommandService`, `AlarmService`, `SyncQueueService` (Basis) mit Offline-Queueing für Config & Wecker.
  2. `Dashboard.razor`: Live-Player-Karte (Track/Kapitel, Play-Status, Radio-ICY), Lautstärke-Slider, nächster Wecker, WiFi/SD-Speicher-Karten, Online/Offline-Banner, Hörstatistiken-Charts (aus `DeviceAlbum.StatsJson`, auch offline sichtbar).
  3. `Alarms.razor`: Wecker CRUD, Wochentage, Klingelton-Auswahl (aus `Device.AlarmSoundsJson`), Test/Snooze/Dismiss.
  4. `Settings.razor`: Alle `config.json`-Einstellungen (Volume Cap, Schlafenszeit, Display/Ambient UI, Webradio, Piper TTS, ReplayGain), Geräte-Verwaltung (Umbenennen, Neustart, Herunterfahren, Entkoppeln), Haushalts-Mitglieder & Einladungslinks.
- **Exit Criteria:** Live-Status, Lautstärke, Wecker, Einstellungen und Statistiken laufen Ende-zu-Ende über Blazor Server ↔ WSS ↔ Pi; offline geänderte Wecker/Settings syncen sich automatisch beim Reconnect.

### Phase C4: Eltern-Durchsagen (TTS & Sprachaufnahme) `[PLANNED]`
- **Aufgaben (Cloud & JS-Interop):**
  1. `AnnouncementService`: Curated German Presets, Freitext-TTS (`COMMAND: ANNOUNCE_TTS`), Dismiss (`COMMAND: ANNOUNCE_DISMISS`).
  2. Minimal API `POST /api/devices/{deviceId}/announce/audio` (Cookie-Auth + Haushalts-Check, speichert `EphemeralBlob` mit TTL 5 Min., sendet `COMMAND: ANNOUNCE_AUDIO`), `GET /api/device/ephemeral/{blobId}` (Device-Auth) sowie `StorageCleanupWorker` (bereinigt abgelaufene Blobs/Upload-Sessions/Pairing-Sessions).
  3. `wwwroot/js/voiceRecorder.js` (`MediaRecorder` → `fetch()` Upload) + `Announce.razor` (Presets, Freitext, Sprachaufnahme mit Aufnahme-Timer, Live-Statusanzeige).
- **Aufgaben (Pi):**
  1. `command_handler.py`: `ANNOUNCE_TTS` (lokales Piper TTS), `ANNOUNCE_AUDIO` (Download via `httpx` nach `/tmp/jonibox_announce/`, Übergabe an `AnnouncementManager`, Cleanup), `ANNOUNCE_DISMISS`.
- **Exit Criteria:** Presets, Freitext-TTS und Smartphone-Sprachaufnahmen spielen zuverlässig auf der JoniBox (inkl. Unterbrechen & Auto-Resume der Wiedergabe) und Temp-Blobs werden automatisch bereinigt.

### Phase C5: Cloud-Mediathek, Resumable Album-Sync, Editor & Android Web NFC `[PLANNED]`
- **Aufgaben (Cloud):**
  1. `LibraryService` & `SyncQueueService` (vollständig): N:M Zuweisung (`DeviceAlbums`), Manifest-Erstellung (SHA-256 pro Datei), `GET /api/device/sync/jobs/{jobId}/manifest`, `GET /api/device/files/{albumId}/{fileName}` (`EnableRangeProcessing = true`), `GET /api/media/covers/{albumId}` (`ETag` + Cookie-Auth).
  2. Delta-Endpunkte/Services: Metadaten-Update (`UpdateMeta`), Cover-Upload (`SkiaSharp` 600×600 → `UpdateCover`), NFC-Tag-Zuweisung (mit Duplikat-Schutz pro Box + `ForceReassign`), Entfernen von Box (`DeleteAlbum`) vs. endgültiges Löschen aus Cloud (Quota-Freigabe).
- **Aufgaben (Pi):**
  1. `jonibox/library_scanner.py`: Versteckte `.`-Ordner (`.staging`) sicher ignorieren; `album_id` aus `album.json` parsen & per `album_id` lookupbar machen.
  2. `jonibox/cloud/sync_manager.py` (vollständig): Resumable Einzeldatei-Download (`Range: bytes=...` in `.staging/<album_id>/`), `SHA-256`-Prüfung + Retry, SD-Speicher-Check, atomarer Move, `UpdateMeta`, `UpdateCover`, `DeleteAlbum`, gedrosselte `SYNC_PROGRESS`-Events & `SYNC_JOB_RESULT`.
  3. Python-Unit-Tests (`tests/test_cloud_sync.py`) für Resume nach Abbruch, SHA-256-Fehler, Disk-Full, atomares Update & Delete.
- **Aufgaben (Blazor UI & JS-Interop):**
  1. `wwwroot/js/webNfc.js` (**Android Web NFC `NDEFReader`**).
  2. `Library.razor` + `AlbumEditorDialog.razor` + `TrackListEditor.razor` + `NfcTagDialog.razor`: 5-GiB-Quota-Balken, Sortierung nach Größe, Filter (`Alle`, `Auf dieser Box`, `Ohne Kachel`, `Alben`, `Hörbücher`, `Radio`), Live-Sync-%-Balken, Box-Zuweisungen, Web NFC + Echtzeit-**`⚡ Zuletzt gescannte Kachel übernehmen`**.
- **Exit Criteria:** Alben synchronisieren verlustfrei inkl. Range-Resume nach WLAN-Abbruch; Metadaten/Cover/NFC-Tags aktualisieren sich in < 1 s ohne Audio-Re-Download; Multi-Box-Zuweisung und 5-GiB-Quota funktionieren exakt.

### Phase C6: Server-seitige Media-Discovery & Background Worker (Entdecken-Tab) `[PLANNED]`
- **Aufgaben (Cloud `Media/` & `Workers/`):**
  1. `IMediaProvider` + alle 6 Online-Provider in C# (orientiert an den Referenzdateien in `desktop/src/main/services/media/`):
     - `YouTubeMusicProvider` (`YouTubeMusicAPI` + `YtDlpRunner` mit VPS-PO-Token/Cookie/Proxy-Option)
     - `ArdAudiothekProvider` (GraphQL + kuratierte Kinder-Kategorien + direkter HTTP-MP3-Download)
     - `PodcastProvider` (iTunes Search + `XDocument` RSS/Atom)
     - `LibriVoxProvider` (deutsche gemeinfreie Hörbücher)
     - `UniversalLinkProvider` (`yt-dlp` + automatischer `ffprobe`/`ffmpeg`-Kapitel-Split + RSS-URLs)
     - `RadioBrowserProvider` (kuratierte deutsche Kinder-Presets + `radio-browser.info` + Stream-Tester)
  2. `MediaPackagerService` (`SkiaSharp` 600×600 Cover + Fallback-Generator) & `ReplayGainService` (`ffmpeg` `ebur128` `-18.0 LUFS` + `TagLibSharp` Tags) + SHA-256-Manifest + exakte Quota-Verbuchung.
  3. `MediaJobWorker` (`Channel<Guid>` + `BackgroundService`, Abbruch via `CancellationToken`, Live-Fortschritt über `IDeviceEventBus`).
- **Aufgaben (Blazor UI):**
  1. `Discover.razor` (2-stufiges responsives Layout: Such-/Karten-Raster → Album-Detail mit Track-Auswahl, Hörbuch-Toggle, Ziel-Box-Auswahl & NFC-Tag) + `RadioBuilder.razor` + Live-Job-Drawer.
- **Exit Criteria:** Suche, Download, ReplayGain-Normalisierung, Speicherung im 5-GiB-Quota und automatischer Pi-Sync funktionieren Ende-zu-Ende für alle Quellen (YTMusic, ARD, Podcasts, LibriVox, Link, Webradio).

### Phase C7: Chunked Browser-Upload für lokale MP3 / M4B Alben `[PLANNED]`
- **Aufgaben (Cloud):**
  1. Minimal-API-Endpoints `/api/uploads/init` (Quota-Vorabprüfung + Reservierung), `/api/uploads/{sessionId}/files/{fileIndex}/chunks/{chunkIndex}` (5-MB-Chunks), `/api/uploads/{sessionId}/complete`, `DELETE /api/uploads/{sessionId}` (Abbruch).
  2. Serverseitige Analyse via `TagLibSharp` (ID3/MP4-Tags, Dauern, eingebettetes Cover), `album.json`-Erkennung, `.m4b`-Kapitelerkennung (`ffprobe`) + optionaler `ffmpeg`-Kapitel-Split, Online-Cover-Lookup (iTunes / MusicBrainz).
- **Aufgaben (Blazor UI & JS-Interop):**
  1. `wwwroot/js/chunkedUploader.js` (Drag-&-Drop ganzer Ordner + Dateiauswahl, 5-MB-Chunks, Retry, Fortschritts-Callback).
  2. Integration als Upload-Tab in `Discover.razor` mit nahtlosem Übergang in Stage 2 (Album-Detail-Vorschau → Finalisierung via `MediaPackagerService` → Auto-Sync auf gewählte Box(en)).
- **Exit Criteria:** Ein lokales 400-MB-MP3- oder `.m4b`-Hörbuch lässt sich im Browser zuverlässig (auch hinter Proxy-Größenlimits) hochladen, prüfen, normalisieren, im 5-GiB-Quota verbuchen und auf die JoniBox synchronisieren.

### Phase C8: Legacy-Entfernung, Backup/Export, Tests & VPS-Go-Live `[PLANNED]`
- **Aufgaben:**
  1. **Legacy komplett entfernen:** `desktop/` und `pwa/` löschen; `deploy.ps1` auf reinen Pi-Python- + `Alarms/`-Sync vereinfachen.
  2. **Cloud-Backup:** `BackupService` (Export/Import eines kompakten Metadaten-/Config-/Wecker-/Cover-/Statistik-ZIPs pro Haushalt/Box für volle Datenhoheit).
  3. **Test-Härtung:** Vollständige xUnit-Suite (`cloud/tests/JoniBox.Cloud.Tests`) und Python-Suite (`tests/`) ausführen und sicherstellen, dass keine Alt-Referenzen auf `jonibox/api`, `desktop/`, `pwa/` oder `fastapi` verbleiben.
  4. **Dokumentation:** `INSTALL.md` (VPS Docker-Deployment inkl. Auth0-Setup & `bgutil-pot-provider` + neues, stark vereinfachtes Raspberry-Pi-Setup ohne Caddy/CA/Samba) und `PROJECT.md` auf den neuen Zielzustand aktualisieren.
- **Exit Criteria:** Alle .NET- und Python-Tests sind grün; VPS-Docker-Stack startet sauber über HTTPS; End-to-End-Abnahme (Auth0 Login, Pi-Pairing, Discovery, MP3-Upload, Android Web NFC, Voice-Durchsage mobil, Offline-Wiedergabe ohne WLAN) erfolgreich abgeschlossen.
