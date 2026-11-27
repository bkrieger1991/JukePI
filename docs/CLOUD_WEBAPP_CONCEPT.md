# JoniBox Cloud-WebApp – Architekturkonzept & Umsetzungsplan (.NET / Blazor)

> **Status:** Abgestimmtes Zielkonzept (unabhängig von `PROJECT.md`)  
> **Architektur-Stack:** **.NET 9 (ASP.NET Core + Blazor InteractiveServer + MudBlazor)**, **PostgreSQL + EF Core**, **Auth0 (OIDC)**, **Docker auf VPS** + schlanker **Python Device Agent** auf dem Raspberry Pi 3B  
> **Speicher- & Mandantenmodell:** Persistente Cloud-Mediathek pro Account/Haushalt mit **5 GB Speicherlimit** (erweiterbar für Multi-User & Multi-Box)  
> **Migrationsstrategie:** **Clean Break – keine Rückwärtskompatibilität, keine Erstmigration lokaler Alben!** Der bisherige Stand ist auf dem Hauptbranch gesichert; der Umbau erfolgt direkt und ohne Altlasten.

---

## 1. Leitentscheidungen & Paradigmenwechsel

### 1.1 Fixierte Rahmenbedingungen

| Entscheidung | Festlegung | Konsequenz für das Design |
|---|---|---|
| **Web- & Backend-Stack** | **.NET 9 / ASP.NET Core + Blazor InteractiveServer + MudBlazor** | UI-Logik, State-Management, Media-Discovery und Device-Steuerung laufen zentral auf dem Server; Live-Updates pushen nahtlos über den Blazor-SignalR-Circuit in den Browser – kein doppelter REST-Layer zwischen Frontend und Backend nötig. |
| **Hosting** | **Eigener VPS** (Docker Compose + Reverse Proxy mit Let's Encrypt) | Echtes öffentliches HTTPS out-of-the-box → PWA-Installierbarkeit, `MediaRecorder` und **Android Web NFC (`NDEFReader`)** funktionieren ohne lokale Root-CA. Für `yt-dlp` werden VPS-Schutzmechanismen (PO-Token-Sidecar / Cookies / Proxy) direkt vorgesehen. |
| **Authentifizierung** | **Auth0** (Registrierung vorerst deaktiviert, später freischaltbar) | Klassisches serverseitiges **OIDC + Secure Cookie** (`Auth0.AspNetCore.Authentication`). Keine Tokens im Browser-`localStorage`. |
| **Speicher & Mandanten** | **Online-Mediathek dauerhaft gespeichert, 5 GB Quota pro Account/Haushalt** | Strikte User-/Haushaltstrennung und **1:N Boxen** + **N:M Alben-zu-Box-Zuweisung** von Tag 1 an. Ein Album belegt im 5-GB-Quota nur einmal Platz, auch wenn es auf mehrere Boxen synchronisiert wird – und dient gleichzeitig als vollständiges Online-Backup. |
| **Repository & Umbau** | Neues Verzeichnis `cloud/` im bestehenden Repo (neuer Feature-Branch) | **Kein Dual-Mode, keine Erstmigration bestehender Pi-Alben, keine Kompatibilitätsschicht.** Der Pi wird direkt auf den Cloud-Agent umgebaut; `desktop/`, `pwa/`, `jonibox/api/` und `jonibox/web/` werden nach Abschluss restlos entfernt. |
| **Offline-First-Wiedergabe** | **100 % unverändert auf dem Pi** | Alle zugewiesenen Alben, Cover, `album.json`, Wecker (`alarms.json`) und `config.json` landen lokal auf der Pi-SD-Karte. Die Box spielt jederzeit offline. |

### 1.2 Was entfällt komplett?

- **Keine eingehende API auf dem Raspberry Pi:** `jonibox/api/` (FastAPI/Uvicorn), `jonibox/web/`, offene Ports, Caddy + Local Root CA (`scripts/setup_https.sh`) und Samba (`scripts/setup_smb.sh`) fallen ersatzlos weg.
- **Kein hybrider Desktop/PWA-Split:** `desktop/` (Electron) und `pwa/` werden vollständig durch eine einzige responsive Blazor-WebApp abgelöst.
- **Keine Erstmigration (`Initial Inventory Sync`):** Bestehende Test-Alben auf dem Pi müssen nicht rückwärts in die Cloud importiert werden; Alben werden sauber über die Cloud-WebApp angelegt/hochgeladen und auf die Box(en) synchronisiert.

---

## 2. Ziel-Architektur (High-Level)

```text
┌──────────────────────────────────────────────────────────────────────────────┐
│           Eltern-Geräte (Smartphone PWA / Tablet / Desktop Browser)          │
│      Responsive Blazor InteractiveServer WebApp (MudBlazor Dark Theme)       │
│  • Auth0 Login (OIDC Cookie)    • Media Discovery & Chunked MP3/M4B Upload   │
│  • Live Dashboard & Stats       • Android Web NFC & Box-Tap Tagging (JS)     │
│  • Durchsagen (TTS & Voice)     • Multi-Box Verwaltung & 5 GB Quota-Anzeige  │
└───────────────────┬───────────────────────────────────────┬──────────────────┘
                    │ Blazor SignalR Circuit (WSS)          │ HTTPS (Auth0 Cookie)
                    │ (UI-Aktionen & Live-State-Push)       │ • Chunked Upload (5 MB)
                    ▼                                       │ • Voice-Clip Upload
┌───────────────────────────────────────────────────────────▼──────────────────┐
│                 JoniBox Cloud Server (.NET 9 / Docker auf VPS)               │
│                                                                              │
│  ┌────────────────────────┐   ┌───────────────────────┐   ┌───────────────┐  │
│  │ Blazor Server UI +     │   │ In-Process EventBus   │   │ Background    │  │
│  │ Application Services   │◄─►│ (IDeviceEventBus)     │◄─►│ Media Worker  │  │
│  │ • Auth0 OIDC Cookie    │   │ • Live Telemetry Push │   │ (Channels +   │  │
│  │ • Tenant / Quota Guard │   │ • Sync Progress Push  │   │  IHostedSvc)  │  │
│  │ • Library & Alarms     │   │ • Unknown NFC Push    │   │ • YTMusic/ARD │  │
│  └───────────┬────────────┘   └──────────▲────────────┘   │ • Podcast/LV  │  │
│              │                           │                │ • yt-dlp/ffmp │  │
│              ▼                           ▼                │ • TagLibSharp │  │
│  ┌────────────────────────┐   ┌───────────────────────┐   │ • SkiaSharp   │  │
│  │ PostgreSQL (EF Core)   │   │ Device Gateway        │   └───────┬───────┘  │
│  │ • Users & Households   │   │ • WSS /ws/device      │           │          │
│  │ • Devices & Pairing    │   │ • Pairing Endpoints   │           ▼          │
│  │ • Albums & DeviceAlbums│   │ • Range File Download │  ┌────────────────┐  │
│  │ • SyncJobs & Alarms    │   │ • Ephemeral Voice DL  │  │ Persistent Vol │  │
│  └────────────────────────┘   └──────────▲────────────┘  │ (/data/storage)│  │
│                                          │               │ • Audio (5 GB/ │  │
│  Optional Sidecar: bgutil-pot-provider   │               │   Account)     │  │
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

---

## 3. .NET 9 Technologie-Stack & NuGet-Paket-Mapping

Alle bisherigen Node.js/TypeScript-Funktionen lassen sich sauber und typsicher in **.NET 9 (C#)** abbilden (lokal bereits mit SDK `9.0.321` kompatibel; späteres Upgrade auf `.NET 10 LTS` problemlos möglich):

| Bereich | Empfohlenes .NET-Paket / Technologie | Aufgaben & Hinweise |
|---|---|---|
| **Web / UI** | **Blazor InteractiveServer** (`.NET 9`) + **`MudBlazor`** | Responsive Dark-Mode-UI (Desktop-Sidebar/AppBar + Mobile-Bottom-Nav), Dialoge, Slider, Snackbars, Tabellen, Charts (`MudChart` / `Blazor-ApexCharts`). |
| **Auth0 Login** | **`Auth0.AspNetCore.Authentication`** | Offizielles Auth0 SDK für ASP.NET Core (OIDC + Cookie-Session, Refresh Tokens, automatische Claims). |
| **Datenbank & ORM** | **PostgreSQL 16** + **`Npgsql.EntityFrameworkCore.PostgreSQL`** | Code-First Migrationen, starke Mandanten-Queries, JSONB-Support für `Tracks` / `Stations` / `ReportedStatus`. |
| **Device-Echtzeit** | **ASP.NET Core Native WebSockets (`app.UseWebSockets()`)** | Bewusst **Standard-WSS mit JSON-Envelope** zwischen Server und Python-Pi! Python `websockets` ist auf dem Pi 3B deutlich stabiler und schlanker als inoffizielle Python-SignalR-Clients – während der Browser den nativen **Blazor-SignalR-Circuit** nutzt! |
| **YouTube Music Suche** | **`YouTubeMusicAPI`** (NuGet) | Album-zentrierte Suche, Künstler-Diskografie, Community-Playlists, Tracklisten inkl. Verfügbarkeitsprüfung. |
| **YouTube / Link Download** | **`CliWrap`** + **`yt-dlp`** Binary (+ `deno` JS-Runtime) | Saubere, abbrechbare Prozess-Ausführung mit Echtzeit-Fortschritts-Parsing in C#. |
| **ARD Audiothek** | `HttpClient` + `System.Text.Json` | Direkte GraphQL-Abfragen & schneller HTTP-MP3-Download (keine Extra-Library nötig). |
| **Podcasts & RSS** | `HttpClient` + `System.Xml.Linq` (`XDocument`) | Apple iTunes Search API (JSON) + robustes RSS/Atom- & `itunes:duration`-Parsing. |
| **LibriVox & Webradio** | `HttpClient` + `System.Text.Json` | LibriVox-JSON-API, `radio-browser.info`, kuratierte Kinder-Presets & Stream-Pre-Flight-Check (inkl. `.m3u`/`.pls` + ICY-Header). |
| **Audio-Verarbeitung & ReplayGain 2.0** | **`CliWrap`** + **`ffmpeg` / `ffprobe`** + **`TagLibSharp`** | EBU R128 Loudness-Analyse (`-18.0 LUFS`), `.m4b`- & YouTube-Kapitel-Split, MP3-Transkodierung, verlustfreies Lesen/Schreiben von ID3v2/MP4/FLAC/OGG & **ReplayGain-2.0-Tags** (`TagLibSharp` ist das Original hinter `node-taglib-sharp`!). |
| **Cover-Verarbeitung** | **`SkiaSharp`** (MIT-Lizenz, inkl. `SkiaSharp.NativeAssets.Linux.NoDependencies`) | Center-Crop & Skalierung auf quadratisches `600×600` JPEG sowie Fallback-Cover-Generierung ohne kommerzielle Lizenz-Einschränkungen (Alternative: `SixLabors.ImageSharp`). |
| **Job-Queue / Worker** | **`System.Threading.Channels`** + **`BackgroundService`** + DB-Persistenz | Asynchrone Media-Downloads & Upload-Verarbeitung mit Status-Persistenz in PostgreSQL und Live-Push in die UI – **kein Redis erforderlich**. |
| **Data Protection (Docker)** | `PersistKeysToFileSystem("/data/dpkeys")` | Verhindert Session-/Cookie-Verlust bei Container-Neustarts auf dem VPS. |

---

## 4. Mandantenmodell, Auth0 & 5-GB-Quota-System

### 4.1 Auth0-Integration (Blazor InteractiveServer)

- **Auth0 Application Type:** **Regular Web Application** (kein SPA-PKCE nötig, da ASP.NET Core das `ClientSecret` sicher serverseitig hält!).
- **Endpoints:** `/account/login`, `/account/logout`, `/callback` via `Auth0.AspNetCore.Authentication`.
- **Zugangskontrolle (Privat → später skalierbar):**
  - **Phase 1 (Jetzt):** In der Auth0-Instanz wird **Disable Sign Ups** aktiviert (nur manuell angelegte/eingeladene Accounts können sich anmelden).
  - **Später (Erweiterbar):** Durch Aktivieren der Registrierung in Auth0 + konfigurierbares `DefaultStorageQuotaBytes` (`5 GiB`) ist das System architektonisch sofort mehrbenutzerfähig!
- **Just-in-Time Provisioning:** Beim ersten Login eines Auth0-Users (`sub`-Claim) legt der Server automatisch einen `User` und einen zugehörigen `Household` (`role = Owner`, `StorageQuotaBytes = 5 GiB`) an.

### 4.2 Haushalts-, Multi-Box- & Bibliotheks-Modell

Um sowohl **Mama + Papa im selben Haushalt** als auch **mehrere JoniBoxen pro Account** (und spätere **Multi-User-Trennung** auf demselben VPS) sauber abzubilden, wird die Bibliothek **auf Haushalts-Ebene** gespeichert und den einzelnen Boxen zugewiesen:

```text
Household (5 GB Quota, strikt isoliert)
 ├── Members:   Mama (Owner), Papa (Member via Einladungslink)
 ├── Library:   Albums (Dateien 1× im Server-Storage gespeichert!)
 │               ├── Album A ("Die drei ??? – Folge 01", 85 MB)
 │               ├── Album B ("Sabaton – Legends", 62 MB)
 │               └── Radio C ("Radio TEDDY", 0 MB Audio + Cover)
 └── Devices:   Box 1 ("Jonis Box")  ──► DeviceAlbums: [A (Tag 04A1...), B (Tag 04B2...), C (Tag 04C3...)]
                Box 2 ("Zweit-Box")  ──► DeviceAlbums: [A (Tag 04F9...), C (Tag 04E8...)]
```

**Vorteile dieser Trennung (`Albums` vs. `DeviceAlbums`):**
1. **Kein doppelter Speicherverbrauch:** Dasselbe Hörbuch auf zwei Geschwister-Boxen zählt nur **1×** gegen das **5-GB-Quota**.
2. **Box-spezifische NFC-Kacheln & Hörfortschritte:** Jede Box hat in `DeviceAlbums` ihre eigene `TagId`, ihren eigenen `SyncStatus`, ihren eigenen Hörbuch-Fortschritt (`SavedTrackIndex`, `SavedTimePos`) und ihre eigenen Hörstatistiken.
3. **Echtes Online-Backup:** Geht eine SD-Karte kaputt oder wird ein neuer Raspberry Pi gekoppelt, sind alle Alben noch in der Cloud-Mediathek vorhanden → Box koppeln, Alben zuweisen, fertig!
4. **Einfache UX bei nur 1 Box:** Hat ein Haushalt genau eine Box (Standardfall), wird jedes neu importierte/hochgeladene Album per voreingestelltem Haken *„Direkt auf ‚Jonis Box‘ synchronisieren“* automatisch zugewiesen – kein zusätzlicher Klick!

### 4.3 5-GB-Storage-Quota-Regeln

- **Limit:** Standard `5 GiB` (`5.368.709.120` Bytes) pro `Household` (in der DB als `StorageQuotaBytes` konfigurierbar, z. B. für Admin-Override oder spätere Stufen).
- **Was zählt zum Quota?** Alle gespeicherten Audio-Dateien + Cover-Dateien der `Albums` dieses Haushalts **plus** temporär reservierter Speicher laufender Upload-/Download-Jobs (`ReservedBytes`), damit parallele Jobs das Limit nicht überziehen.
- **Prüfung vor Aktion:**
  - *Browser-Upload:* Client sendet vor Upload-Start `totalBytes` → Server prüft `(UsedBytes + ReservedBytes + totalBytes) <= StorageQuotaBytes`. Bei Überschreitung sofort klare Meldung in der UI (*„Nicht genug Cloud-Speicher (noch 420 MB frei, Upload benötigt 510 MB)“*).
  - *Media-Discovery (YTMusic/ARD/Podcast/LibriVox):* Geschätzte Zielgröße (aus Gesamtdauer × Ziel-Bitrate, z. B. 128 kbps bei Hörbüchern, 192 kbps bei Musik) wird vor Start geprüft und nach Finalisierung auf die exakte Dateigröße aktualisiert.
- **Speicher-Komfort in der UI:**
  - Kompakte Fortschrittsanzeige im Menü/Bibliotheks-Header (`2,1 GB / 5,0 GB belegt`).
  - Sortierung der Cloud-Mediathek nach *„Größte Alben“* und klare Unterscheidung beim Löschen:
    - **„Nur von dieser Box entfernen“** (gibt Platz auf der Pi-SD-Karte frei, behält Album in der Cloud).
    - **„Endgültig aus Cloud & von allen Boxen löschen“** (löst `DELETE_ALBUM` auf den Boxen aus und gibt sofort Cloud-Quota frei).
- **Dateisystem-Isolation auf dem VPS:**
  ```text
  /data/storage/
   ├── households/{household_id}/albums/{album_id}/
   │    ├── cover.jpg
   │    └── 01 - Track.mp3 ...
   ├── uploads/{upload_session_id}/     # Temporäre Chunks (Auto-Cleanup > 24 h)
   └── ephemeral/{blob_id}.audio        # Sprachdurchsagen (Auto-Cleanup TTL 5 Min.)
  ```

---

## 5. Device-Authentifizierung & Kopplung (Pairing-Flow)

### 5.1 Device Credentials (Pi ↔ Cloud)

- Der Raspberry Pi nutzt **keinen** Auth0-Benutzerlogin, sondern ein kryptografisches **Device Secret** (32 Bytes / 256 Bit, Präfix `jb_dev_...`).
- **Cloud-DB:** Speichert ausschließlich den **SHA-256-Hash** (`TokenHash`).
- **Pi lokal:** `/home/jonibox/device_credentials.json` (`chmod 600`):
  ```json
  {
    "cloud_url": "https://jonibox.example.com",
    "device_id": "0195a8f2-...",
    "device_token": "jb_dev_9xK2...",
    "paired_at": "2026-11-26T20:00:00Z"
  }
  ```
- **Sofortiger Widerruf:** Entkoppeln in der WebApp löscht den Hash, trennt den offenen WebSocket mit Close-Code `4001 (DEVICE_REVOKED)` → Pi löscht `device_credentials.json` und zeigt sofort wieder den `PairingScreen`.

### 5.2 Kopplungs-Ablauf über den 800×480 Pi-Touchscreen

```text
JoniBox (Pi)                        ASP.NET Core Cloud                  Blazor WebApp (Auth0)
     │                                      │                                     │
     │ (keine device_credentials.json)      │                                     │
     │ 1. POST /api/device/pairing/init     │                                     │
     │    { hardware_id, sw_version }       │                                     │
     │─────────────────────────────────────►│                                     │
     │ 2. { pairing_id, code: "482-917",    │                                     │
     │      poll_secret, expires_in: 600,   │                                     │
     │      verify_url }                    │                                     │
     │◄─────────────────────────────────────│                                     │
     │                                      │                                     │
     │ [Zeigt großen QR-Code + "482-917"    │                                     │
     │  auf dem 800x480 Touchscreen]        │                                     │
     │                                      │                                     │
     │ 3. Poll alle 3s:                     │                                     │
     │    POST /api/device/pairing/poll     │                                     │
     │    { pairing_id, poll_secret }       │                                     │
     │─────────────────────────────────────►│                                     │
     │    { status: "pending" }             │                                     │
     │◄─────────────────────────────────────│                                     │
     │                                      │   4. Eltern scannen QR / tippen Code│
     │                                      │      in /pair ein & vergeben Namen  │
     │                                      │      (direkt im Blazor-Service!)    │
     │                                      │◄────────────────────────────────────│
     │                                      │   5. Device anlegen + Token erzeugen│
     │ 6. Nächster Poll:                    │                                     │
     │    POST /api/device/pairing/poll     │                                     │
     │─────────────────────────────────────►│                                     │
     │    { status: "approved",             │ (Einmal-Auslieferung, danach        │
     │      device_id, device_token }       │  aus pairing_sessions gelöscht!)    │
     │◄─────────────────────────────────────│                                     │
     │                                      │                                     │
     │ 7. Speichert device_credentials      │                                     │
     │    Wechselt zu IDLE-Screen           │                                     │
     │ 8. Öffnet WSS /ws/device ───────────►│ (Online-Badge in Blazor sofort grün)│
```

- **Schutzmaßnahmen:** 6-stelliger Code (10 Min. gültig, Rate-Limit max. 5 Fehlversuche), Auto-Refresh auf dem Pi-Display nach Ablauf, manueller Reset am Pi per CLI (`python3 -m jonibox.cloud.unpair`) oder versteckter Eltern-Touch-Geste.
- **Hinweis WLAN:** Die WLAN-Konfiguration des Pi bleibt unverändert auf OS-Ebene (Raspberry Pi Imager / `nmcli`). Ohne WLAN zeigt der `PairingScreen` einen klaren Statushinweis.

---

## 6. Echtzeit-Kommunikation (Pi ↔ Cloud ↔ Blazor)

### 6.1 Zwei saubere Echtzeit-Kanäle

1. **Browser ↔ Server:** Eingebauter **Blazor InteractiveServer SignalR-Circuit** (`/_blazor`). UI-Komponenten abonnieren den serverseitigen `IDeviceEventBus` für ihren `HouseholdId` / ihre ausgewählte `DeviceId` und rufen bei Events `InvokeAsync(StateHasChanged)` auf.
2. **Raspberry Pi ↔ Server:** Persistenter **Raw-WebSocket (`WSS /ws/device`)** mit leichtgewichtigem JSON-Envelope (Python `asyncio` + `websockets`).

```json
{
  "v": 1,
  "id": "msg_0195a...",
  "type": "COMMAND | EVENT | ACK | PING | PONG",
  "action": "ANNOUNCE_TTS",
  "ts": "2026-11-26T20:15:00.123Z",
  "payload": { }
}
```

- **Reconnect & Keepalive (Pi):** Ping/Pong alle 20 s, automatischer Reconnect mit Exponential Backoff + Jitter (`1s → 2s → 5s → 10s → 30s → max 60s`), komplett im Hintergrund ohne Einfluss auf Audio-Playback oder 30-FPS-UI.
- **On-Connect-Abgleich:** Direkt nach dem Verbindungsaufbau sendet der Pi `EVENT: DEVICE_HELLO` (Software-Version, lokaler Config-/Alarm-Hash, freier SD-Speicher, Liste lokaler Album-IDs + Versionen, aktueller Status). Der Server vergleicht mit dem Desired State und weckt bei Bedarf sofort die Sync-Queue (`COMMAND: SYNC_WAKEUP`).

### 6.2 Nachrichten-Übersicht

#### Pi → Cloud (`EVENT`)
- `DEVICE_HELLO` – Handshake + lokaler Zustand / SD-Speicher (`disk_free_bytes`, `disk_total_bytes`) + vorhandene Wecktöne (`Alarms/*.mp3`)
- `STATUS_SNAPSHOT` – Live-Wiedergabe, Track/Position, Radio-ICY, Lautstärke, Bedtime, Sleep, aktiver Alarm, aktive Durchsage
- `HEARTBEAT` – Alle 30 s: WiFi-SSID/Signal, Uptime, freier SD-Speicher, CPU-Temperatur
- `UNKNOWN_TAG_SCANNED` – Sofortiger Push einer neu aufgelegten, unbekannten NFC-Kachel → erscheint live in der Blazor-UI als **`⚡ Kachel übernehmen`**
- `SYNC_PROGRESS` – Live-Download-Fortschritt (max. 2×/s: Datei X/Y, Bytes, %)
- `SYNC_JOB_RESULT` – `completed` oder `failed` (+ Fehlergrund, z. B. `INSUFFICIENT_STORAGE`)
- `PROGRESS_UPDATED` – Aktueller Hörbuch-Fortschritt (`album_id`, `saved_track_index`, `saved_time_pos`)
- `STATISTICS_DELTA` – Gebündelte Hörstatistiken (alle 60 s / bei Session-Ende)
- `ANNOUNCEMENT_REPLY` – *(Vorbereitet für Milestone 16 Quick-Replies)*

#### Cloud → Pi (`COMMAND`, jeweils mit `ACK`)
- `SYNC_WAKEUP` – Signalisiert neue Einträge in der Sync-Queue (`GET /api/device/sync/jobs`)
- `SET_VOLUME` – Live-Lautstärke (`virtual_volume`)
- `APPLY_CONFIG` / `APPLY_ALARMS` – Konfigurations- und Wecker-Sync (bei Offline-Box zusätzlich als Sync-Job gequeued)
- `ALARM_TEST` / `ALARM_SNOOZE` / `ALARM_DISMISS` – Live-Weckersteuerung
- `ANNOUNCE_TTS` – Preset- oder Freitext-Durchsage (lokale Synthese per Piper TTS auf dem Pi)
- `ANNOUNCE_AUDIO` – Sprachaufnahme: enthält Download-URL (`/api/device/ephemeral/{blobId}`), Caption & Icon
- `ANNOUNCE_DISMISS` – Aktive Durchsage beenden
- `RESET_ALBUM_PROGRESS` / `RESET_ALBUM_STATS` – Hörbuch-Fortschritt bzw. Statistik zurücksetzen (auch offline queuebar)
- `RESCAN_LIBRARY` / `SYSTEM_REBOOT` / `SYSTEM_RESTART_PLAYER` / `SYSTEM_SHUTDOWN` – Wartungsaktionen

---

## 7. Synchronisations-Architektur (Cloud → Pi)

### 7.1 Manifest-basierter Einzeldatei-Download mit HTTP Range-Resume

Statt riesiger ZIP-Archive (die bei WLAN-Abbrüchen neu starten und den doppelten SD-Speicher benötigen) synchronisiert der Pi dateiweise über ASP.NET Core File-Streaming (`EnableRangeProcessing = true` → natives HTTP `206 Partial Content`):

1. Pi fragt `GET /api/device/sync/jobs` ab (geordnet nach Priorität: `SYNC_CONFIG`, `SYNC_ALARMS`, `UPDATE_META`, `UPDATE_COVER`, `DELETE_ALBUM` vor großen `DOWNLOAD_ALBUM`-Jobs).
2. Für `DOWNLOAD_ALBUM` ruft der Pi `GET /api/device/sync/jobs/{jobId}/manifest` ab:
   ```json
   {
     "job_id": "...",
     "album_id": "...",
     "folder_slug": "die_drei_fragezeichen_01",
     "content_version": 1,
     "meta_version": 2,
     "total_bytes": 89124510,
     "album_json": { "album_id": "...", "tag_id": "04A23B5C", "titel": "...", "interpret": "...", "audiobook": true, "tracks": [...] },
     "files": [
       { "name": "cover.jpg", "size": 78420, "sha256": "...", "url": "/api/device/files/.../cover.jpg" },
       { "name": "01 - Kapitel 1.mp3", "size": 6421900, "sha256": "...", "url": "/api/device/files/.../01%20-%20Kapitel%201.mp3" }
     ]
   }
   ```
3. **SD-Speicher-Check:** Pi prüft vorab `disk_free_bytes > total_bytes + 250 MB`.
4. **Resumable Download in `.staging/`:**
   - Ziel: `/home/jonibox/music/.staging/<album_id>/` (vom `LibraryScanner` ignoriert).
   - Teilweise geladene `.part`-Dateien setzen exakt per `Range: bytes=<offset>-` fort.
   - Bereits vollständige Dateien mit passendem `sha256` werden übersprungen.
   - Sequenziell (`concurrency = 1`, 64-KB-Chunks, optionales Bandbreitenlimit), damit Audio-Wiedergabe und 30-FPS-UI auf dem Pi 3B absolut flüssig bleiben.
5. **Atomarer Commit:** Nach erfolgreicher SHA-256-Prüfung aller Dateien schreibt der Pi `album.json` atomar, verschiebt den Ordner nach `/home/jonibox/music/<folder_slug>/`, ruft `library_scanner.scan()` auf und meldet `SYNC_JOB_RESULT(completed)`.
6. **Online-Dateien bleiben erhalten:** Im Gegensatz zu einem flüchtigen Cache löscht der Server die Audio-Dateien nach dem Sync **nicht**, sondern behält sie im 5-GB-Speicher des Haushalts (für Zweit-Boxen & Restore).

### 7.2 Schnelle Delta-Updates

- **Metadaten / NFC-Tag / Track-Titel / Radio-Sender geändert:** Job `UPDATE_META` → Pi aktualisiert ausschließlich `album.json` (~2 KB, < 200 ms).
- **Cover getauscht:** Job `UPDATE_COVER` → Pi lädt nur `cover.jpg` (~80 KB).
- **Webradio-Kachel zugewiesen:** Audio-freier `DOWNLOAD_ALBUM` (nur `album.json` + `cover.jpg`, < 1 s).
- **Album von Box entfernt:** Job `DELETE_ALBUM` → Pi löscht Ordner und rescannt.

---

## 8. Medien-Pipeline & Blazor-Besonderheiten (VPS-Betrieb)

### 8.1 Server-seitige Media-Discovery (alle 7 Quellen in C#)

Alle aus `desktop/src/main/services/media/` bekannten Quellen werden sauber als `IMediaProvider`-Implementierungen in `JoniBox.Cloud.Server` umgesetzt:

1. **YouTube Music (`YouTubeMusicProvider`):** `YouTubeMusicAPI` für Album-/Künstler-/Playlist-Suche + Vorab-Verfügbarkeitsprüfung; Download per `yt-dlp` (`CliWrap`) → MP3 + ReplayGain 2.0.
2. **ARD Audiothek (`ArdAudiothekProvider`):** GraphQL-Suche & kuratierte Kinder-Kategorien, direkter HTTP-MP3-Download (`audiobook_default = true`).
3. **Podcasts & RSS (`PodcastProvider`):** Apple iTunes Search + `XDocument` RSS/Atom-Parsing, Schnellauswahl (`Neueste 10`, `Alle`, Sortierung).
4. **LibriVox (`LibriVoxProvider`):** Gemeinfreie deutsche Hörbücher & Märchen.
5. **Universeller Link (`UniversalLinkProvider`):** YT-Music, YouTube-Playlist, langes YouTube-Video inkl. automatischem **Kapitel-Split** via `ffprobe`/`ffmpeg`, direkte RSS-URLs, Bandcamp/SoundCloud.
6. **Webradio (`RadioBrowserProvider`):** Kuratierte deutsche Kinder-Presets + `radio-browser.info`-Suche + serverseitiger Stream-Tester + Multi-Sender-Builder.
7. **Post-Processing (`MediaPackagerService`):**
   - `SkiaSharp`: Quadratisches `600×600` `cover.jpg` (+ Fallback-Cover-Generator)
   - `ffmpeg` (`ebur128`) + `TagLibSharp`: Verlustfreie **ReplayGain-2.0-Normalisierung** (`-18.0 LUFS`)
   - SHA-256-Manifest-Berechnung + exakte Quota-Verbuchung

### 8.2 VPS-Strategie für `yt-dlp` (YouTube-Bot-Schutz)

> [!WARNING]
> Auf externen VPS-IPs prüft YouTube regelmäßig auf Bots (*„Sign in to confirm you're not a bot“*).

Deshalb wird der `YtDlpRunner` von Anfang an VPS-tauglich konfiguriert:
- Optionaler **`bgutil-ytdlp-pot-provider`** Sidecar-Container im `docker-compose.yml` (erzeugt automatisch YouTube PO-Tokens für `yt-dlp`).
- Konfigurierbare Options in `appsettings.json` / Environment: `Media:YtDlpCookiesPath` (Netscape-Cookies im Volume), `Media:YtDlpProxy` (optionaler Proxy), `Media:AudioBitrateKbps` (Default `192` Musik / `128` Hörbuch zur Schonung des 5-GB-Quotas).
- Klare Fehler-Meldungen in der UI, falls YouTube ein Video blockiert (ARD, Podcasts, LibriVox, Webradio und Browser-Upload sind davon völlig unberührt).

### 8.3 Blazor InteractiveServer: Was über SignalR läuft – und was per Minimal API + JS-Interop

Blazor InteractiveServer ist perfekt für UI-State, aber **große Binärdateien und Browser-Hardware-APIs** brauchen drei schlanke, gezielte Brücken (`wwwroot/js/`):

1. **Chunked Browser-Upload für lokale MP3/M4B-Alben (`wwwroot/js/chunkedUploader.js`):**
   - *Wichtig:* Niemals 400 MB über Blazor `<InputFile>` / SignalR schicken!
   - Stattdessen: Drag-&-Drop-Zone für Ordner (`webkitdirectory` / `webkitGetAsEntry`) oder Dateien → JS teilt jede Datei in **5-MB-Chunks** und sendet sie per `fetch()` (mit dem bestehenden Auth0-Cookie!) an die Minimal API (`/api/uploads/init`, `/api/uploads/{sessionId}/chunk`, `/api/uploads/{sessionId}/complete`), mit Retry und Fortschritts-Callback an die Blazor-Komponente.
   - Nach Abschluss analysiert der Server die Dateien mit `TagLibSharp` & `ffprobe` (inkl. `.m4b`-Kapitelerkennung) und öffnet direkt die gewohnte Blazor-Detail-Ansicht vor dem finalen Speichern & Sync.
2. **Android Chrome Web NFC (`wwwroot/js/webNfc.js`):**
   - Ruft `new NDEFReader().scan()` auf (funktioniert dank öffentlichem VPS-HTTPS nativ!) und übergibt `event.serialNumber` per `DotNetObjectReference` an Blazor → serverseitige `NfcUtils.NormalizeTagId()`.
   - Auf iOS/Desktop wird automatisch der Echtzeit-Box-Tap-Button (**`⚡ Zuletzt gescannte Kachel übernehmen`**) angezeigt.
3. **Sprachdurchsagen (`wwwroot/js/voiceRecorder.js`):**
   - Nutzt `navigator.mediaDevices.getUserMedia` + `MediaRecorder` (über HTTPS zuverlässig auf iOS & Android) und lädt den kurzen Audio-Clip per `fetch()` an `POST /api/devices/{deviceId}/announce/audio` (Auth0-Cookie) → Server speichert kurzlebigen Temp-Blob (TTL 5 Min.) und schickt `COMMAND: ANNOUNCE_AUDIO` an den Pi.
4. **Cover-Auslieferung:** Über gecachte HTTP-Route `GET /api/media/covers/{albumId}` (`ETag` + Auth0-Cookie + Haushalts-Check), statt Bilder als Base64 über SignalR zu senden.

### 8.4 PWA-Konfiguration bei Blazor InteractiveServer

- `wwwroot/manifest.webmanifest` + App-Icons (`192×192`, `512×512`, `maskable`) → auf iOS & Android voll als Home-Screen-App installierbar.
- `wwwroot/sw.js`: Bewusst schlank (nur Caching statischer Assets/Icons + freundliche deutsche Offline-Fallback-Seite, niemals `/_blazor` oder `/account/*` cachen).
- Benutzerdefinierter deutscher Blazor-Reconnect-Banner (*„Verbindung zum Server wird wiederhergestellt…“*), damit kurze Mobilfunk-Wechsel auf dem Smartphone sauber abgefangen werden.

---

## 9. Konkrete Änderungen am Repository

### 9.1 Ziel-Verzeichnisstruktur

```text
JoniBox/
├── jonibox/                              # Raspberry Pi Python Core (DIREKT UMGEBAUT!)
│   ├── main.py                           # Startet CloudAgent statt APIServer
│   ├── config_manager.py                 # Ersetzt network-Section durch cloud-Section
│   ├── state_machine.py                  # + Cloud-Event-Callbacks & Pairing-State
│   ├── audio_engine.py                   # Unverändert (MPV IPC, ReplayGain)
│   ├── rfid_service.py                   # Unverändert (RC522)
│   ├── alarm_manager.py                  # Unverändert (lokale Offline-Wecker)
│   ├── announcement_manager.py           # Unverändert (lokales Piper TTS + Voice-Clips)
│   ├── library_scanner.py                # Ignoriert .staging/, unterstützt album_id
│   ├── statistics_manager.py             # Delta-Export für Cloud-Sync
│   ├── cloud/                            # NEU: Ausgehender Cloud Device Agent
│   │   ├── __init__.py
│   │   ├── credentials.py                # device_credentials.json (chmod 600)
│   │   ├── pairing_client.py             # POST /api/device/pairing/init + /poll
│   │   ├── protocol.py                   # JSON-Envelope & Konstanten
│   │   ├── cloud_client.py               # Persistenter WSS-Client + Reconnect + Heartbeat
│   │   ├── command_handler.py            # Dispatcht Cloud-Commands auf Pi-Core
│   │   ├── sync_manager.py               # Range-Downloads, SHA-256, .staging/, Delta-Sync
│   │   └── unpair.py                     # CLI-Helper zum Entkoppeln am Pi
│   └── ui/
│       └── screens/
│           └── pairing_screen.py         # NEU: 800×480 QR-Code (segno) & Kopplungscode
│   # DIREKT ENTFERNT: jonibox/api/ und jonibox/web/
├── cloud/                                # NEU: .NET 9 Solution
│   ├── JoniBox.Cloud.sln
│   ├── docker-compose.yml                # app + postgres + caddy + optional pot-provider
│   ├── Dockerfile                        # .NET 9 Runtime + ffmpeg + yt-dlp + deno
│   ├── src/
│   │   └── JoniBox.Cloud.Web/            # Blazor InteractiveServer + Device Gateway + Worker
│   │       ├── Program.cs
│   │       ├── Auth/                     # Auth0 OIDC + HouseholdAuthorization + DeviceAuth
│   │       ├── Data/                     # EF Core DbContext, Entities, Migrations
│   │       ├── Realtime/                 # IDeviceEventBus, DeviceWebSocketHandler, Presence
│   │       ├── Endpoints/                # Device API (/api/device/*), Uploads, Covers, Voice
│   │       ├── Services/                 # Pairing, SyncQueue, Quota, Alarms, Announcements
│   │       ├── Media/                    # YTMusic, ARD, Podcast, LibriVox, Link, Radio,
│   │       │                             # YtDlpRunner, Packager (SkiaSharp), ReplayGain (TagLibSharp)
│   │       ├── Workers/                  # MediaJobWorker, StorageCleanupWorker
│   │       ├── Components/               # MudBlazor Layout, Pages, Dialogs (Dashboard,
│   │       │                             # Entdecken, Bibliothek, Durchsage, Wecker, Einst., Pair)
│   │       └── wwwroot/
│   │           ├── manifest.webmanifest
│   │           ├── sw.js
│   │           └── js/                   # chunkedUploader.js, webNfc.js, voiceRecorder.js
│   └── tests/
│       └── JoniBox.Cloud.Tests/          # xUnit Tests (Quota, Auth, Pairing, Sync, Media)
├── Alarms/                               # Lokale Wecktöne für Pi
├── assets/                               # Pi-Assets & Mascots
├── docs/
│   ├── MEDIA_DISCOVERY_UI_REDESIGN.md
│   └── CLOUD_WEBAPP_CONCEPT.md           # Dieses Konzept
├── tests/                                # Python-Tests (Pi Core + neue Cloud-Agent-Tests)
├── deploy.ps1                            # Vereinfacht: nur noch Pi-Code + Alarms syncen
└── requirements.txt                      # Pillow, httpx, websockets, segno (kein fastapi/uvicorn!)
```

### 9.2 Direkter Rückbau (Clean Break)

- **Auf dem Pi (`jonibox/`):** `jonibox/api/` und `jonibox/web/` werden beim Pi-Umbau **direkt entfernt** (kein Dual-Mode!). Ebenso entfallen `fastapi`, `uvicorn`, `python-multipart` aus `requirements.txt` sowie `scripts/setup_https.sh` und `scripts/setup_smb.sh`.
- **Legacy-Frontends:** `desktop/` und `pwa/` werden nach Abschluss der Portierung in der letzten Phase komplett gelöscht.
- **`config.json` auf dem Pi:** `network` wird direkt durch `cloud` ersetzt:
  ```json
  {
    "cloud": {
      "server_url": "https://jonibox.example.com",
      "heartbeat_interval_seconds": 30,
      "max_download_rate_kbps": 0,
      "min_free_disk_mb": 250
    }
  }
  ```

---

## 10. Datenbankschema (PostgreSQL + EF Core)

| Entity / Tabelle | Zentrale Felder | Zweck |
|---|---|---|
| `User` | `Id (Guid)`, `Auth0Sub (UNIQUE)`, `Email`, `DisplayName`, `CreatedAt` | Auth0-Benutzerprofil |
| `Household` | `Id`, `Name`, `StorageQuotaBytes` (Default `5 GiB`), `CreatedAt` | Mandanten- & Quota-Einheit |
| `HouseholdMember` | `HouseholdId`, `UserId`, `Role` (`Owner`\|`Member`), `JoinedAt` | Mehreltern-Zugriff |
| `HouseholdInvite` | `Id`, `HouseholdId`, `TokenHash`, `ExpiresAt`, `UsedByUserId`, `UsedAt` | Einladung für 2. Elternteil |
| `Device` | `Id`, `HouseholdId`, `Name`, `HardwareId`, `TokenHash`, `IsOnline`, `LastSeenAt`, `SoftwareVersion`, `DiskFreeBytes`, `DiskTotalBytes`, `DesiredConfigJson`, `DesiredConfigVersion`, `ReportedStatusJson`, `AlarmSoundsJson`, `CreatedAt` | Gekoppelte JoniBox(en) |
| `PairingSession` | `Id`, `Code`, `HardwareId`, `PollSecretHash`, `Status`, `ExpiresAt`, `ClaimedByUserId`, `HouseholdId`, `DeviceId`, `OneTimeTokenProtected` | Temporärer Kopplungs-Flow |
| `Album` | `Id`, `HouseholdId`, `FolderSlug`, `MediaType` (`album`\|`radio`), `Titel`, `Interpret`, `Audiobook`, `StreamUrl`, `StationsJson`, `TracksJson`, `CoverStorageKey`, `ManifestJson`, `TotalBytes`, `MetaVersion`, `ContentVersion`, `CreatedAt`, `UpdatedAt` | Persistente Cloud-Mediathek (zählt gegen 5-GB-Quota!) |
| `DeviceAlbum` | `DeviceId`, `AlbumId`, `TagId`, `SyncStatus` (`Pending`\|`Downloading`\|`Synced`\|`Error`\|`PendingDelete`), `SyncedMetaVersion`, `SyncedContentVersion`, `SyncProgressPercent`, `LastError`, `SavedTrackIndex`, `SavedTimePos`, `StatsJson`, `UpdatedAt` | **N:M Zuweisung** Album ↔ Box (eigene Kachel, Fortschritt & Stats je Box!) |
| `SyncJob` | `Id`, `DeviceId`, `AlbumId?`, `JobType` (`DownloadAlbum`\|`UpdateMeta`\|`UpdateCover`\|`DeleteAlbum`\|`SyncConfig`\|`SyncAlarms`\|`ResetProgress`\|`ResetStats`), `Priority`, `Status`, `ProgressPercent`, `PayloadJson`, `ErrorMessage`, `Attempts`, `CreatedAt`, `UpdatedAt` | Persistente Auftrags-Queue |
| `Alarm` | `Id`, `DeviceId`, `Time`, `Label`, `Enabled`, `WeekdaysJson`, `Sound`, `Volume`, `FadeInSeconds`, `SnoozeMinutes`, `MaxSnoozeCount`, `UpdatedAt` | Wecker je Box |
| `MediaJob` | `Id`, `HouseholdId`, `TargetDeviceIdsJson`, `ProviderId`, `RequestJson`, `ReservedBytes`, `Status`, `Stage`, `ProgressPercent`, `Message`, `ResultAlbumId?`, `ErrorMessage`, `CreatedAt` | Server-seitige Download-/Upload-Jobs |
| `UploadSession` | `Id`, `HouseholdId`, `TotalExpectedBytes`, `ReceivedBytes`, `TempPath`, `Status`, `ExpiresAt` | Chunked-Upload-Tracking (Quota-Reservierung) |
| `EphemeralBlob` | `Id`, `DeviceId`, `Purpose`, `StorageKey`, `MimeType`, `SizeBytes`, `ExpiresAt` | Kurzlebige Voice-Durchsagen (TTL 5 Min.) |

---

## 11. VPS-Deployment (Docker Compose)

```yaml
# Zielbild: cloud/docker-compose.yml
services:
  postgres:
    image: postgres:16-alpine
    restart: unless-stopped
    volumes:
      - pg_data:/var/lib/postgresql/data

  pot-provider: # Optionaler Sidecar für YouTube PO-Tokens auf VPS-IPs
    image: brainicism/bgutil-ytdlp-pot-provider:latest
    restart: unless-stopped

  web:
    build: .
    restart: unless-stopped
    depends_on: [postgres]
    environment:
      - ConnectionStrings__Default=Host=postgres;Database=jonibox;Username=...;Password=...
      - Auth0__Domain=...
      - Auth0__ClientId=...
      - Auth0__ClientSecret=...
      - Storage__RootPath=/data/storage
      - Storage__DefaultQuotaBytes=5368709120
      - Media__PotProviderUrl=http://pot-provider:4416
    volumes:
      - storage_data:/data/storage
      - dp_keys:/data/dpkeys

  caddy: # Automatisches Let's Encrypt HTTPS + WebSocket-Forwarding
    image: caddy:2-alpine
    restart: unless-stopped
    ports: ["80:80", "443:443"]
    volumes:
      - ./Caddyfile:/etc/caddy/Caddyfile:ro
      - caddy_data:/data
```

**Wichtige ASP.NET Core VPS-Einstellungen (`Program.cs`):**
- `UseForwardedHeaders()` (`X-Forwarded-For`, `X-Forwarded-Proto`) für korrekte HTTPS-Redirect-URIs gegenüber Auth0 hinter Caddy/Nginx.
- `PersistKeysToFileSystem("/data/dpkeys")` für dauerhafte Login-Cookies über Deployments hinweg.
- `EnableRangeProcessing = true` auf dem Device-File-Download-Endpoint.
- `Kestrel.Limits.MaxRequestBodySize` passend für 5-MB-Chunks (z. B. 16 MB).

---

## 12. Umsetzungsplan (Clean-Break Milestones C1 – C8)

Da keine Rückwärtskompatibilität benötigt wird, gehen wir direkt, gradlinig und ohne Dual-Mode-Ballast vor:

### Phase C1: .NET 9 Cloud-Fundament, Auth0, EF Core & MudBlazor-Shell
- Solution `cloud/JoniBox.Cloud.sln` + Projekt `JoniBox.Cloud.Web` (`.NET 9`, Blazor InteractiveServer, `MudBlazor`, `Auth0.AspNetCore.Authentication`, `Npgsql.EntityFrameworkCore.PostgreSQL`).
- Komplettes EF-Core-Datenmodell + Initial-Migration (inkl. `Household`, `StorageQuotaBytes = 5 GiB`, `Device`, `Album`, `DeviceAlbum`, `SyncJob`, `Alarm`, `MediaJob`, `UploadSession`, `EphemeralBlob`).
- Auth0 OIDC Login/Logout, Just-in-Time User-/Haushalts-Provisioning, Haushalts-Einladungslink, strikter Tenant-Guard (`IHouseholdContext`).
- Responsive `MudLayout`-Shell (Desktop-Drawer + Mobile-Bottom-Nav, Dark Theme, Geräte-Umschalter im Header, Quota-Anzeige, PWA-Manifest + `sw.js` + deutscher Reconnect-Overlay).
- `Dockerfile` (inkl. `ffmpeg`, `yt-dlp`, `deno`) + `docker-compose.yml` + `Caddyfile`.
- **Exit Criteria:** Auth0-Login funktioniert lokal & per Docker, Mandantentrennung & Einladung funktionieren, App ist als PWA installierbar.

### Phase C2: Device-Pairing, WSS-Gateway & Direkter Pi-Umbau (Clean Break!)
- **Cloud:** Pairing-Endpoints (`/api/device/pairing/init`, `/poll`), Blazor-Seite `/pair` (QR-Deep-Link `?code=...` & manuelle Eingabe), Device-Token-Auth (`Authorization: Bearer jb_dev_...`), Device-Revoke, Raw-WebSocket-Gateway (`/ws/device`) + `IDeviceEventBus` + Presence-Tracking.
- **Raspberry Pi (Direkter Umbau ohne Kompatibilität):**
  - **Entfernen:** `jonibox/api/`, `jonibox/web/`, `scripts/setup_https.sh`, `scripts/setup_smb.sh`, `fastapi`/`uvicorn`/`python-multipart` aus `requirements.txt`.
  - **Neu:** `jonibox/cloud/` (`credentials.py`, `pairing_client.py`, `protocol.py`, `cloud_client.py`, `command_handler.py`, `unpair.py`), `jonibox/ui/screens/pairing_screen.py` (QR via `segno` + großer 6-stelliger Code auf 800×480), `config_manager.py` direkt auf `cloud`-Section umstellen, `main.py` auf `CloudAgent` umstellen.
- **Exit Criteria:** Pi startet ohne eigene API, zeigt Code + QR auf dem Display, koppelt sich über `/pair`, verbindet sich per WSS und erscheint in Echtzeit als **Online** in der Blazor-App; Entkoppeln setzt den Pi sofort auf den Pairing-Screen zurück.

### Phase C3: Live-Dashboard, Fernsteuerung, Wecker, Settings & Statistiken
- **Pi (`command_handler.py` & `sync_manager.py` Basis):**
  - `DEVICE_HELLO` (inkl. `Alarms/*.mp3`-Liste & SD-Speicher), `STATUS_SNAPSHOT`, `HEARTBEAT`, `UNKNOWN_TAG_SCANNED`, `PROGRESS_UPDATED`, `STATISTICS_DELTA`.
  - Commands: `SET_VOLUME`, `APPLY_CONFIG`, `APPLY_ALARMS`, `ALARM_*`, `SYSTEM_*`, `RESCAN_LIBRARY`, `RESET_ALBUM_PROGRESS`, `RESET_ALBUM_STATS`.
- **Blazor UI:**
  - `DashboardPage`: Live-Wiedergabe, Lautstärke-Slider, Radio-ICY, WiFi/SD-Speicher, nächster Wecker, Online/Offline-Banner, Hörstatistiken-Charts.
  - `AlarmsPage`: Wecker CRUD, Test, Snooze, Dismiss (Offline-Änderungen landen automatisch in `SyncJobs`).
  - `SettingsPage`: Alle `config.json`-Einstellungen, Geräte-Verwaltung (Umbenennen, Neustart, Entkoppeln), Haushalts-Mitglieder & Einladungen.
- **Exit Criteria:** Komplette Live-Steuerung, Wecker, Einstellungen und Statistiken laufen nahtlos über den Blazor-Server-Circuit & Pi-WSS; offline geänderte Wecker/Settings synchronisieren automatisch beim nächsten Reconnect.

### Phase C4: Eltern-Durchsagen (TTS & Sprachaufnahme via JS-Interop)
- **Cloud:** `AnnouncementService` (Presets + Freitext-TTS via `ANNOUNCE_TTS`), `POST /api/devices/{id}/announce/audio` (Cookie-geschützt, speichert Temp-Blob in `EphemeralBlob` mit TTL 5 Min.), `GET /api/device/ephemeral/{blobId}` (Device-Token-geschützt), `CleanupWorker`.
- **Browser JS-Interop:** `wwwroot/js/voiceRecorder.js` (`MediaRecorder` → `fetch()` Upload).
- **Pi:** `ANNOUNCE_TTS`, `ANNOUNCE_AUDIO` (Download + Abspielen + Temp-Cleanup), `ANNOUNCE_DISMISS` (inkl. Vorbereitung für Quick-Reply-Event).
- **Blazor UI:** `AnnouncePage` mit Quick-Buttons, Freitext-TTS, Sprachaufnahme-Button & Live-Status.
- **Exit Criteria:** Presets, Freitext-TTS und aufgenommene Sprachnachrichten funktionieren von unterwegs (Smartphone) direkt auf der JoniBox.

### Phase C5: Persistente Cloud-Mediathek, Sync-Pipeline, Bibliotheks-Editor & Android Web NFC
- **Cloud:**
  - `SyncQueueService`, Manifest-Generator (SHA-256), `GET /api/device/files/{albumId}/{fileName}` (`EnableRangeProcessing = true`), `GET /api/media/covers/{albumId}` (`ETag` + Cookie-Auth).
  - `QuotaService` (strikte 5-GB-Prüfung, Berechnung & Freigabe).
  - Volle N:M Zuweisung (`DeviceAlbums`): Album einer/mehreren Boxen zuweisen, von Box entfernen oder endgültig aus Cloud löschen; Delta-Updates (`UPDATE_META`, `UPDATE_COVER`, `DELETE_ALBUM`).
- **Pi (`sync_manager.py` vollständig):**
  - Resumable Einzeldatei-Download in `music/.staging/<album_id>/`, SHA-256-Verifizierung, SD-Speicher-Check, atomarer Move, `SYNC_PROGRESS` & `SYNC_JOB_RESULT`, Delta-Handler (`UPDATE_META`, `UPDATE_COVER`, `DELETE_ALBUM`).
- **Blazor UI + JS-Interop:**
  - `LibraryPage` mit 5-GB-Quota-Anzeige, Filtern (`Alle`, `Auf dieser Box`, `Ohne Kachel`, `Alben`, `Hörbücher`, `Radio`), Live-Sync-%-Balken, vollem Editor-Dialog (Metadaten, Trackliste, Cover-Upload mit `SkiaSharp`, Multi-Sender-Radio, Box-Zuweisungen, Fortschritt/Stats-Reset).
  - `wwwroot/js/webNfc.js` (**Android Web NFC `NDEFReader`**) + Echtzeit-**`⚡ Zuletzt gescannte Kachel übernehmen`** (via `UNKNOWN_TAG_SCANNED`-Push).
- **Exit Criteria:** Alben synchronisieren robust inkl. Resume nach WLAN-Abbruch; Metadaten-/Cover-/NFC-Tag-Updates landen in < 1 s auf dem Pi; Multi-Box-Zuweisung und 5-GB-Quota-Rechnung funktionieren fehlerfrei.

### Phase C6: Server-seitige Media-Discovery & Background Worker (Entdecken-Tab)
- **Cloud (`Media/` + `MediaJobWorker`):**
  - Implementierung aller Provider in C#: `YouTubeMusicProvider` (`YouTubeMusicAPI` + `yt-dlp`), `ArdAudiothekProvider`, `PodcastProvider`, `LibriVoxProvider`, `UniversalLinkProvider` (inkl. Kapitel-Split), `RadioBrowserProvider` (inkl. Stream-Test).
  - `MediaPackagerService`: `SkiaSharp` (`600×600` Cover), `ffmpeg` + `TagLibSharp` (ReplayGain 2.0 `-18.0 LUFS`), Quota-Reservierung & -Abrechnung, Abbruch-Support (`CancellationToken`).
  - VPS-Konfiguration für `yt-dlp` (PO-Token-Sidecar, optional Cookies/Proxy, konfigurierbare Bitrate).
- **Blazor UI:** 2-stufige responsive `DiscoverPage` (Karten-Raster → Album-Detail mit Track-Auswahl, Hörbuch-Toggle, Ziel-Box-Auswahl & NFC-Tag) + `RadioBuilderPanel` + Live-Job-Fortschritts-Drawer.
- **Exit Criteria:** Alben/Hörspiele/Podcasts/Webradio lassen sich vom Smartphone & Desktop suchen, serverseitig mit ReplayGain 2.0 aufbereiten, im 5-GB-Speicher ablegen und automatisch auf die JoniBox synchronisieren.

### Phase C7: Chunked Browser-Upload für lokale MP3 / M4B Alben
- **Cloud:** Minimal-API-Endpoints `/api/uploads/init`, `/api/uploads/{id}/chunk` (5-MB-Blöcke), `/api/uploads/{id}/complete` mit Quota-Vorabprüfung, `TagLibSharp`-Tag-/Cover-Analyse, `ffprobe`-`.m4b`-Kapitelerkennung + `ffmpeg`-Kapitel-Split, Online-Cover-Lookup.
- **Browser JS-Interop:** `wwwroot/js/chunkedUploader.js` (Ordner-Drag-&-Drop, paralleler Chunk-Upload mit Retry & Live-%-Callback).
- **Blazor UI:** Upload-Tab in `DiscoverPage` mit Übergang in die identische Stage-2-Album-Detail-Ansicht.
- **Exit Criteria:** Große lokale MP3-/M4B-Hörbücher (z. B. 400 MB) lassen sich zuverlässig über den Browser auf den VPS hochladen, prüfen, normalisieren, im 5-GB-Quota verbuchen und auf die JoniBox synchronisieren.

### Phase C8: Legacy-Aufräumen, Tests, Backup & Produktions-Go-Live
- **Aufräumen:** `desktop/` und `pwa/` komplett aus dem Repository entfernen; `deploy.ps1` auf schlanken Pi-Sync bereinigen; `INSTALL.md` (VPS Docker + schlankes Pi-Setup) und `PROJECT.md` aktualisieren.
- **Export/Backup:** Metadaten-/Config-/Wecker-Export als ZIP für volle Datenhoheit.
- **Automatisierte Tests:**
  - `cloud/tests/JoniBox.Cloud.Tests/` (xUnit): Mandanten-Isolation, 5-GB-Quota-Grenzen & Reservierungen, Pairing & Revoke, Sync-Queue & Manifest, Media-Provider & Packager.
  - `tests/` (Python unittest): Pairing, WSS-Reconnect, Range-Resume-Download, SHA-256-Mismatch, Disk-Full, Command-Dispatch (alte FastAPI/PWA-Tests ersetzt).
- **Produktions-Abnahme auf VPS:** End-to-End-Test über echte HTTPS-Domain (Auth0 Login, Pi-Pairing, Media-Download, MP3-Upload, Android Web NFC, Voice-Durchsage aus Mobilfunknetz, Offline-Wiedergabetest ohne WLAN).
