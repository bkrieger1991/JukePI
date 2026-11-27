# JoniBox - Technical Project Specification & Agent Blueprint

> **Status:** POC Completed & Validated  
> **Target Audience:** 9-year-old child (Client/End User), Parents (Administrators)  
> **Hardware Platform:** Raspberry Pi 3B (Debian 12 Bookworm, 32/64-bit)  
> **Display:** 5-inch IPS Capacitive Touchscreen (800x480, HDMI + USB Touch)  
> **Audio Subsystem:** PipeWire / ALSA -> Onboard 3.5mm -> Ground Loop Isolator -> PAM8403 Class D Amp -> 2x 40mm 4Ω 5W Speakers  
> **NFC Subsystem:** RC522 Reader (13.56 MHz SPI) -> NTAG213 / NTAG215 Tiles  

---

## 1. Project Mission & High-Level Architecture

The **JoniBox** is a modern, screen-enabled, haptic audio player replacing commercial closed-ecosystem toys (e.g., Toniebox) for older kids who do not yet own a personal smartphone. 

Physical album tokens (4x4 cm resin tiles containing printed cover art and an embedded NFC tag) are placed into a shallow recess on the wooden enclosure. Placing a token triggers immediate, seamless playback of localized albums/audiobooks, displaying high-resolution cover art, track information, and interactive touch controls on an embedded 5-inch screen.

### System Diagram

```
┌───────────────────────────────────────────┐   ┌───────────────────────────────────┐
│   JoniBox Manager (desktop/ — Windows)    │   │ Mobile Parent PWA (pwa/ -> /web)  │
│  Electron + React + TypeScript + Mantine  │   │ React + TypeScript + Mantine UI   │
│  - Multi-Source Discovery & Local Import  │   │ - Live Status, Vol, Bedtime       │
│    (YTMusic, ARD, Podcasts, LibriVox,     │   │ - Announcements & Voice Recording │
│     Radio, Local Folders, ReplayGain 2.0) │   │ - Alarms & Smartphone Web NFC Tag │
│  - Library, Alarms, Stats, Backup & SMB   │   │ - Snapshot Backup & Settings      │
└─────────────────────┬─────────────────────┘   └─────────────────┬─────────────────┘
                      │ Local Network (HTTP/HTTPS REST + SMB)     │ HTTPS (:443) / HTTP (:8080)
                      └─────────────────────┬─────────────────────┘
                                            ▼
┌────────────────────────────────────────────────────────────────────────────────────┐
│                               JoniBox (Raspberry Pi 3B)                            │
│                                                                                    │
│   ┌────────────────────┐      ┌────────────────────┐      ┌────────────────────┐   │
│   │   FastAPI Server   │      │    RFID Service    │      │   Config Manager   │   │
│   │ (REST API + /web)  │      │   (RC522 Polling)  │      │   (config.json)    │   │
│   └─────────┬──────────┘      └─────────┬──────────┘      └─────────┬──────────┘   │
│             │                           │                           │              │
│             └───────────────────┐       │       ┌───────────────────┘              │
│                                 ▼       ▼       ▼                                  │
│                            ┌─────────────────────────┐                             │
│                            │   State Machine Core    │                             │
│                            └────────────┬────────────┘                             │
│                                         │                                          │
│                    ┌────────────────────┴────────────────────┐                     │
│                    ▼                                         ▼                     │
│      ┌───────────────────────────┐             ┌──────────────────────┐            │
│      │   Pygame Touch UI (Kiosk) │             │  MPV Audio Engine    │            │
│      │ - 800x480 Fullscreen      │             │ - IPC Unix Socket    │            │
│      │ - Idle Mascot / Player    │             │ - PipeWire / ALSA    │            │
│      │ - Ambient UI & Overlays   │             │ - ReplayGain & Track │            │
│      └───────────────────────────┘             └──────────────────────┘            │
└────────────────────────────────────────────────────────────────────────────────────┘
```

---

## 2. Hardware Specifications & Validated Pinouts

All pinouts and electrical characteristics below have been tested and verified during the Proof-of-Concept (POC) stage.

### 2.1 Raspberry Pi 3B GPIO Pin Mapping

The RC522 NFC Reader connects via a **contiguous 2x4 pin block (Pins 17–24)** on the Raspberry Pi 40-pin header:

| Pin Number | Header Row | RPi Function | RC522 Pin | Notes |
|---|---|---|---|---|
| **Pin 17** | Inner (Odd) | **3.3V Power** | **3.3V (VCC)** | ⚠️ Never connect RC522 to 5V! |
| **Pin 18** | Outer (Even) | GPIO 24 | *Unused* | Left unconnected |
| **Pin 19** | Inner (Odd) | GPIO 10 (SPI0 MOSI) | **MOSI** | Data In |
| **Pin 20** | Outer (Even) | **Ground (GND)** | **GND** | Ground reference |
| **Pin 21** | Inner (Odd) | GPIO 9 (SPI0 MISO) | **MISO** | Data Out |
| **Pin 22** | Outer (Even) | GPIO 25 | **RST** | Reset line |
| **Pin 23** | Inner (Odd) | GPIO 11 (SPI0 SCLK) | **SCK** | SPI Clock |
| **Pin 24** | Outer (Even) | GPIO 8 (SPI0 CE0) | **SDA / NSS** | Chip Select |

*The `IRQ` pin on the RC522 remains unconnected.*

### 2.2 Display & Touch Interface
* **Model:** 5-inch IPS LCD Display (800x480 resolution).
* **Video:** Full-size HDMI port -> RPi HDMI.
* **Touch & Display Power:** Micro-USB connected to RPi USB Type-A. (Must be plugged into the data-capable Micro-USB port, leaving the auxiliary power port empty).
* **Linux Setting:** Environment variable `SDL_AUDIODRIVER=dummy` must be set before initializing Pygame to prevent Pygame Mixer from opening rogue audio streams.

### 2.3 Audio Signal Path & Grounding
* **Audio Source:** Raspberry Pi 3.5mm onboard audio jack (driven via PipeWire / ALSA).
* **Ground Isolation:** Passive 3.5mm Ground Loop Isolator (Trenntrafo) placed between Pi audio output and PAM8403 input to prevent ground loop noise from the shared 5V supply.
* **Amplifier:** PAM8403 2x 3W Class D Stereo Amplifier (powered from 5V rail).
* **Speakers:** 2x Grobo 40mm 4Ω 5W Full-Range Neodymium Drivers.
* **Acoustic Enclosure:** Symmetrical 3D-printed isolated chambers (approx. 0.4L each) with integrated curved bass-reflex tubes (Inner Diameter: 15 mm, Physical Length: 50 mm, flared port radius: 3 mm).

---

## 3. JoniBox Core Software Architecture (Raspberry Pi)

The Raspberry Pi application is implemented in Python 3, structured into loosely coupled, single-responsibility modules.

### 3.1 Directory Structure

```text
/home/jonibox/
├── jonibox/
│   ├── __init__.py
│   ├── main.py                     # Entry point & thread coordinator
│   ├── config_manager.py           # Loads, validates & updates config.json
│   ├── state_machine.py            # Central playback & screen state machine
│   ├── rfid_service.py             # Background NFC reader polling & debouncing
│   ├── audio_engine.py             # MPV IPC controller, ReplayGain & volume mapper
│   ├── alarm_manager.py            # Alarm persistence, scheduling & ringtone lookup
│   ├── announcement_manager.py     # Piper/espeak/pico2wave TTS & chime synthesizer
│   ├── display_manager.py          # Backlight power & sleep timeout handler
│   ├── library_scanner.py          # Dual-index scanner for /home/jonibox/music
│   ├── nfc_utils.py                # Shared Web NFC / hex-serial normalization
│   ├── statistics_manager.py       # Per-album & per-track listening statistics
│   ├── web/                        # Compiled React PWA assets (Vite build from pwa/)
│   ├── ui/
│   │   ├── __init__.py
│   │   ├── renderer.py             # Pygame main loop (800x480 fullscreen)
│   │   ├── ambient_theme.py        # Cover palette extractor & gradient cache
│   │   ├── screens/
│   │   │   ├── player_screen.py    # Active playback view (Cover, scrubbing, buttons)
│   │   │   ├── idle_screen.py      # Mascot cartoon view & bedtime notification
│   │   │   ├── unknown_tag_screen.py# Prompts user with new UID for assignment
│   │   │   └── error_screen.py     # Kid-friendly visual error presentation
│   │   └── widgets/
│   │       ├── alarm_overlay.py    # Fullscreen alarm ring & snooze touch overlay
│   │       ├── announcement_overlay.py # Fullscreen parent announcement banner
│   │       ├── progress_bar.py     # Interactive scrubbing slider / live radio bar
│   │       ├── touch_button.py     # Responsive tactile button component
│   │       ├── track_list_overlay.py# Scrollable fullscreen track/chapter/station picker
│   │       └── volume_control.py   # Discreet touch volume adjustments
│   └── api/
│       ├── __init__.py
│       ├── server.py               # FastAPI app, TLS/setup & static PWA serving
│       └── routes/
│           ├── alarms.py           # Alarm CRUD, sounds, test, snooze, dismiss
│           ├── announce.py         # Presets, TTS, voice clip upload, dismiss
│           ├── backup.py           # Lightweight ZIP snapshot export & restore
│           ├── library.py          # Album/radio list, cover, PATCH editor, upload
│           ├── settings.py         # GET/POST configuration
│           ├── status.py           # Health, WiFi, current track, volume, radio, alarm
│           └── system.py           # Reboot, shutdown, service restart
├── Alarms/                         # Local .mp3 alarm ringtones synced by deploy.ps1
├── music/                          # Samba share root (\\jonibox\Musik)
│   ├── idle_mascot_day.jpg         # Daytime idle mascot illustration
│   ├── idle_mascot_evening.jpg     # Evening/night idle mascot illustration
│   ├── bedtime_mascot.jpg          # Bedtime mascot illustration
│   └── <album_folders>/
│       ├── album.json              # Tag assignment, metadata, optional tracks/stations
│       ├── statistics.json         # Album & track listening counters
│       ├── cover.jpg               # High-res square cover
│       └── *.mp3                   # Audio tracks
├── alarms.json                     # Persistent alarm definitions
├── config.json                     # Persistent configuration
└── assets/                         # System icons, fonts, splash, Piper models
```

#### Repository Workspace Overview (Development Root)
```text
JoniBox/
├── jonibox/                        # Raspberry Pi Python core, Pygame UI & FastAPI server
├── desktop/                        # Windows Desktop App (Electron + React + TS + Mantine UI)
├── pwa/                            # Mobile Parent PWA source (React + TS + Mantine UI -> jonibox/web/)
├── Alarms/                         # Curated local .mp3 alarm ringtones
├── assets/                         # Pi splash & system assets
├── scripts/                        # Pi setup helpers (setup_https.sh, setup_piper.sh, setup_smb.sh)
├── tests/                          # Python unittest suite (Pi core, API, kiosk, PWA bundle checks)
├── requirements.txt                # Pi core & Python test dependencies only
└── deploy.ps1                      # Builds pwa/ into jonibox/web/ & deploys Pi runtime via SSH
```
*(The legacy Python/CustomTkinter desktop app `jonibox_manager/`, `build_windows.ps1`, `JoniBoxManager.spec`, and standalone vanilla JS PWA source files have been completely removed.)*

---

## 4. Configuration Schema (`config.json`)

The device configuration is stored in `/home/jonibox/config.json`. The `config_manager.py` enforces validation and fallback defaults.

```json
{
  "version": 1,
  "device_name": "JoniBox",
  "volume": {
    "max_hardware_limit": 60,
    "current_virtual_volume": 40,
    "startup_volume": 35
  },
  "playback": {
    "grace_period_seconds": 10,
    "seek_step_seconds": 15
  },
  "display": {
    "idle_timeout_seconds": 300,
    "sleep_mode_enabled": true,
    "day_mascot_start": "08:00",
    "day_mascot_end": "17:00",
    "ambient_ui_enabled": true
  },
  "usage_limits": {
    "enabled": false,
    "morning_start": "07:00",
    "evening_end": "20:00",
    "weekend_morning_start": "08:00",
    "weekend_evening_end": "21:00"
  },
  "network": {
    "api_port": 8080,
    "api_token": ""
  },
  "radio": {
    "enabled": true,
    "reconnect_attempts": 3,
    "reconnect_delay_seconds": 3,
    "connect_timeout_seconds": 10
  }
}
```

### Volume Mapping Logic
To protect the child's hearing while preserving an intuitive user experience:
* The UI displays a virtual volume scale from **0% to 100%**.
* The audio engine maps virtual volume linearly onto the physical hardware limit:
  $$\text{Real Volume} = \text{Virtual Volume} \times \left(\frac{\text{max\_hardware\_limit}}{100}\right)$$
* Example: With `max_hardware_limit = 60`, a UI setting of 100% applies 60% real volume to `mpv`.

---

## 5. State Machine & Behavior Rules

The device runs a deterministic finite state machine (`state_machine.py`) handling all edge cases:

```
                  ┌───────────────────────────────┐
                  │             IDLE              │
                  │ (Mascot Screen / Backlight On)│
                  └──────┬─────────────────▲──────┘
    NFC Tag Placed       │                 │ Timeout > 10s
    (within hours)       ▼                 │
                  ┌───────────────┐        │
                  │    PLAYING    │        │
                  └──────┬────────┴────────┘
     NFC Tag Removed     │                 ▲ Tag Placed Back
                         ▼                 │ (within 10s)
                  ┌────────────────────────┴──────┐
                  │      TAG_REMOVED_GRACE        │
                  │ (Paused, Screen On, Controls  │
                  │  LOCKED, 10s Countdown)       │
                  └───────────────────────────────┘
```

### Detailed Transition Rules

1. **Tag Placed (New Tag):**
   * Resets any previous playback session.
   * Loads album from `/home/jonibox/music/<folder>/`.
   * If the tag has a remembered position from earlier, resumes from that position; otherwise starts at track 1, 00:00.
   * Transitions state to `PLAYING`. Screen activates if sleeping.
2. **Tag Removed:**
   * Audio pauses immediately.
   * Player screen remains visible for **10 seconds**.
   * Status displays: `❚❚ PAUSIERT (KACHEL FEHLT - Xs)`.
   * **Controls are locked:** Touch events on buttons and the progress bar are ignored.
3. **Grace Period Expiry (10 Seconds Elapsed):**
   * Screen transitions to `IDLE` (Mascot screen).
   * Exact track index and second position (`time-pos`) are committed to in-memory state / disk.
4. **Tag Returned After Expiry:**
   * If the **same tag** is replaced: Resumes immediately at the exact second.
   * If a **different tag** is placed: Discards previous session and begins the new album.
5. **Idle Display Sleep:**
   * After `idle_timeout_seconds` without playback or touch, the display backlight is powered down (`wlopm --off \*` or `vcgencmd display_power 0`).
   * Wakes instantly on any screen tap or NFC tag detection.
6. **Usage Hours (Bedtime Restriction):**
   * If `usage_limits.enabled == true` and current time is outside allowed hours:
   * Placing a tag does not start audio.
   * The screen displays a friendly bedtime screen (e.g. Mascot sleeping in bed with moon/stars and caption: *„Gute Nacht! Zeit zum Schlafen.“*).

---

## 6. HTTP REST API Specification (Pi Backend)

A lightweight FastAPI service runs on `http://jonibox.local:8080`.

| Method | Endpoint | Description | Request Payload / Params |
|---|---|---|---|
| `GET` | `/api/status` | Current system health, player state, WiFi status, and live radio telemetry (see Section 12.5) | None |
| `GET` | `/api/settings` | Read current `config.json` | None |
| `POST` | `/api/settings` | Update configuration settings | JSON object (partial or complete) |
| `GET` | `/api/library` | List all available albums/radio tiles and tag assignments (see Section 12.5 & 17.3) | None |
| `GET` | `/api/library/{id}/cover` | Serve album/station cover image with `ETag` caching | None |
| `PATCH` | `/api/library/{id}` | Update metadata, track titles, radio stations, or NFC `tag_id` (409 on tag collision) | JSON (`titel`, `interpret`, `audiobook`, `tag_id`, `force_reassign`, `tracks`, `stations`) |
| `PUT` | `/api/library/{id}/cover` | Upload and center-crop replacement cover art (`600×600` JPEG) | Multipart image (`file` or `cover`, max 10 MB) |
| `POST` | `/api/library/{id}/reset-progress` | Reset saved audiobook track index and position to `00:00` | None |
| `POST` | `/api/library/{id}/reset-statistics` | Reset playback statistics for a single album | None |
| `POST` | `/api/library/rescan`| Force rescan of the music directory | None |
| `POST` | `/api/library/upload`| Upload new album or audio-less radio bundle (optional/empty `tag_id` supported) | Multipart form (`album.json`, cover, optional audio) |
| `DELETE`| `/api/library/{id}` | Delete an album from disk | None |
| `POST` | `/api/system/reboot` | Safely reboot the Raspberry Pi | None |
| `POST` | `/api/system/restart-player` | Restart the JoniBox Python UI process | None |

---

## 7. Windows Desktop Companion Application (`JoniBox Manager` — `desktop/`)

The Windows desktop application (`desktop/`) is the full-featured administration and offline media-production tool for parents. Following the elimination of the lag-prone legacy Python/CustomTkinter codebase (`jonibox_manager/`), `JoniBox Manager` v2.0 runs on **Electron + React + TypeScript + Mantine UI v9**, compiling into a single portable Windows executable without requiring Python or SpotDL on the parent PC.

### 7.1 Architecture & Framework Selection

* **Application Stack (`desktop/`):**
  * **Runtime & Build:** **Electron (`^45.5.0`)** + **`electron-vite` (`^6.0.0`)**, **React (`^19.2.0`)**, **TypeScript (`^5.9.0`)**.
  * **UI Layer:** **Mantine UI v9** (`@mantine/core`, `@mantine/charts`, `@mantine/hooks`, `@mantine/modals`, `@mantine/notifications`), `lucide-react`, `recharts`, `qrcode.react`.
  * **State & Data Fetching:** **TanStack Query (`@tanstack/react-query`)** + **Zustand** (`connectionStore.ts`) over a typed `window.jonibox` contextBridge preload API (`desktop/src/preload/index.ts`).
  * **Packaging (Windows-Only Portable `.exe`):** `npm run dist:win` runs `electron-vite build && electron-builder --win portable` using `electron-builder.yml` (`asarUnpack` for `sharp`/`@img` native bindings and optional bundled helper executables under `resources/bin`) to produce a single portable `desktop/dist/JoniBoxManager.exe`.
* **Main-Process Services (`desktop/src/main/services/`):**
  * **`discovery.ts`:** mDNS / Zeroconf browsing via `bonjour-service` resolving `jonibox.local` / `_jonibox._tcp` plus manual host/IP/HTTPS support.
  * **`transport.ts`:** Typed `LocalNetworkTransport` (`fetch`-based REST client, `archiver` ZIP packaging, SMB copy support, backup snapshot download/restore).
  * **`audioNormalizer.ts`:** EBU R128 loudness analysis via `ffmpeg` (`-18.0 LUFS` ReplayGain 2.0 target) and lossless tag writing via `node-taglib-sharp`, supporting both import-time tagging and retroactive library normalization.
  * **`radioBrowser.ts` & `media/`:** Multi-source offline media discovery & packaging using `youtubei.js` (YouTube Music albums/playlists & YouTube search), ARD Audiothek GraphQL API, Apple iTunes/Podcast RSS (`fast-xml-parser`), LibriVox/Internet Archive, external `yt-dlp`/`ffmpeg` binaries (`binaries.ts`), `music-metadata` local scanning, `sharp` square `cover.jpg` processing, and `packager.ts`.

### 7.2 Multi-Source Offline Album Import Pipeline & Local Staging

The core parent workflow decouples blind cross-catalog matching (`spotdl` removed) by searching direct audio origins alongside local audio directories, web radio streams, and an offline staging queue:

```
┌────────────────────────────────────────────────────────────────────────────────────┐
│                    JoniBox Manager (desktop/ — Electron + Mantine)                 │
│  Verbindung: ● Verbunden (jonibox.local:8080)                                      │
├────────────────────────────────────────────────────────────────────────────────────┤
│  Navigation: [ 📊 Dashboard | 🔍 Entdecken | 📚 Bibliothek | ⏰ Wecker | ⚙️ Einst. ]│
├────────────────────────────────────────────────────────────────────────────────────┤
│ 1. Quelle wählen:                                                                  │
│    [ 🎵 YouTube Music | 📻 ARD Audiothek | 🎙️ Podcasts | 📖 LibriVox |              │
│      🔗 Direkt-Link | 📁 Lokaler Ordner | 📡 Webradio ]                            │
│    ──► Stage 1 (Karten-Raster) ──► Stage 2 (Cover, Titel, Hörbuch, Track-Auswahl) │
│                                                                                    │
│ 2. NFC-Kachel & Vorbereitung:                                                      │
│    [ 04A23B5C (optional) ]  [ ⚡ Letzte Kachel von Box ]   [ ☑ Als Hörbuch ]        │
│    Automatisch: Cover via sharp (>=500x500), zero-padded Tracks & ReplayGain 2.0   │
│                                                                                    │
│ 3. Bereitstellung & Offline-Vorrat:                                                │
│    [ 🚀 Auf JoniBox übertragen (SMB / REST) ]   [ 💾 Lokal vorbereiten ]           │
└────────────────────────────────────────────────────────────────────────────────────┘
```

#### Detailed Pipeline Execution:
1. **Source Selection & Two-Stage Discovery (`MediaDiscoveryView.tsx` + `desktop/src/main/services/media/`):**
   * **YouTube Music (`ytmusic.ts`):** Uses `youtubei.js` for album-centric search, artist discography browsing, playlist inspection, and per-track `isAvailable` checks prior to download via `yt-dlp`.
   * **ARD Audiothek (`ard.ts`):** Searches German kids' radio plays and knowledge shows via ARD's public GraphQL API with direct HTTP MP3 downloads (`audiobook_default = true`).
   * **Podcasts & RSS (`podcast.ts`), LibriVox (`librivox.ts`), Universal Link (`link.ts`):** Supports iTunes/RSS feeds (`fast-xml-parser`), public-domain audiobooks, YouTube long-video / `.m4b` chapter splitting via `ffmpeg`, and direct media links.
   * **Local Directory (`local.ts`):** Parses audio tags and durations with `music-metadata` (`.mp3`, `.ogg`, `.flac`, `.wav`, `.m4a`, `.m4b`), extracts embedded or folder covers, reads existing `album.json`, and supports selective track checkboxes.
   * **Web Radio (`RadioBuilderPanel.tsx` + `radioBrowser.ts`):** Curated German kids' presets, `radio-browser.info` search, single/multi-station builder, and async `▶ Stream testen` playlist/ICY validation.
2. **NFC Tag Assignment (`desktop/src/shared/nfcUtils.ts`):**
   * Supports optional empty `tag_id` (upload now, tag later from the Smartphone PWA), one-click **"⚡ Letzte gescannte Kachel übernehmen"** (`GET /api/status/last-unknown-tag`), decimal UIDs, and NFC Tools hex serial normalization.
3. **Download, Packaging & ReplayGain 2.0 (`downloader.ts`, `packager.ts`, `audioNormalizer.ts`):**
   * Tracks download asynchronously with progress IPC events (`downloader.ts`).
   * `packager.ts` normalizes filenames with zero-padded prefixes, crops/scales artwork into square `cover.jpg` via `sharp` (with generated fallback covers), calculates ReplayGain 2.0 loudness (`-18.0 LUFS`) via `ffmpeg` + `node-taglib-sharp`, and writes `album.json` including enriched `tracks` metadata.
4. **Offline Staging & Deployment:**
   * **Offline Staging:** Stages packages locally under `app.getPath('userData')/prepared_albums` (`LibraryView.tsx` allows reloading, tagging, deploying, or deleting staged albums).
   * **Transfer Options:** Copies directly to SMB share (`\\jonibox\Musik\<album_slug>\`) or uploads compressed archives via `POST /api/library/upload` (`archiver`), followed by `POST /api/library/rescan`.

### 7.3 Parent Admin Views & Controls

Beyond media discovery and packaging, the 5-tab renderer (`desktop/src/renderer/views/`) covers full device administration:
1. **`DashboardView.tsx` & `StatisticsPanel.tsx`:** Live player telemetry, volume slider, announcement presets/TTS/smartphone QR modal (`SmartphoneQrModal.tsx`), radio ICY status, next alarm card, and interactive per-album/per-track listening charts (`@mantine/charts` / `recharts`).
2. **`LibraryView.tsx` & `AlbumEditorModal.tsx`:** Searchable library grid (`Alle`, `Ohne Kachel`, `Alben`, `Hörbücher`, `Radio`), offline prepared albums, cover upload, progress/statistics reset, `TrackListEditor.tsx`, and multi-station radio editor.
3. **`AlarmsView.tsx`:** Create, toggle, test, snooze, and dismiss alarms backed by `/api/alarms` and `/api/alarms/sounds`.
4. **`SettingsView.tsx` & `BackupRestoreModal.tsx`:** Hardware volume cap (`max_hardware_limit`), usage hours, display sleep & Ambient UI toggles, web radio toggle, Piper TTS controls, ReplayGain settings + retroactive normalization scan, snapshot backup/restore (`dry_run` preview), and device reboot/restart controls.

### 7.4 Network Transport Abstraction (`desktop/src/main/services/transport.ts`)

All communication between Electron main services and the Raspberry Pi runs through a dedicated TypeScript transport class (`LocalNetworkTransport`), keeping HTTP/HTTPS REST, multipart ZIP upload, backup snapshots, and SMB deployment isolated from React UI components:

```typescript
export class LocalNetworkTransport {
  readonly baseUrl: string
  getStatus(): Promise<DeviceStatus>
  updateSettings(partial: Partial<JoniBoxConfig>): Promise<JoniBoxConfig>
  uploadAlbumZip(folderPath: string, tagId: string): Promise<LibraryAlbum>
  deployViaSmb(folderPath: string, targetFolderName: string): Promise<void>
}
```
* Current implementation: `LocalNetworkTransport` (HTTP/HTTPS REST + `archiver` multipart upload + SMB copy).
* Future extension: Adding a remote relay (e.g., encrypted WebSocket or MQTT) only requires implementing the same transport contract behind main-process IPC without touching renderer views.


---

## 8. UX, UI & Localization Guidelines

1. **Language Policy:**
   * **Code & Comments:** Strictly **English** across all repositories and modules.
   * **UI Text & User Messages:** Strictly **German** (e.g. *„Wiedergabe“*, *„Pausiert“*, *„Neuer Chip erkannt“*).
2. **Kid-Friendly Tone & Visuals:**
   * Keep on-screen text to a minimum; favor clear icons and large touch targets (minimum 60x60 px touch targets).
   * No technical jargon (e.g. use *„Kachel fehlt“* instead of *„NFC connection lost“*).
   * All error screens must be visually illustrated and understandable by a 9-year-old (e.g. an icon of a musical note with a band-aid if a file cannot be read).

---

## 9. AI Agent Development Rules (`AGENTS.md`)

When an autonomous AI agent implements or modifies this repository, it must adhere to the following directives:

1. **Modularity & Scope Containment:**
   * Never combine UI rendering, RFID polling, and MPV socket handling into one file.
   * Maintain the modular boundaries outlined in Section 3.
2. **No AI Fluff:**
   * Do not generate placeholder boilerplate, empty filler docstrings, or chatty commentary.
   * Implement concrete, robust, production-ready code with explicit exception handling.
3. **Raspberry Pi OS Specific Quirks:**
   * Always keep `os.environ["SDL_AUDIODRIVER"] = "dummy"` active in the UI thread.
   * Never invoke raw ALSA hardware pause on `vc4-hdmi`. Audio control must go through `mpv` IPC.
   * When handling the RC522, always perform non-blocking reads (`read_no_block()`) with an asynchronous loop sleep (minimum 150 ms) to avoid CPU pegging.
4. **Clean Code:**
   * Use Python `dataclasses` or `pydantic` models for metadata and configuration structures.
   * Type hints are mandatory on all function signatures.
   * Ensure graceful shutdown handlers (catching `SIGTERM`, `SIGINT`) to clean up GPIO and child processes cleanly.
5. **Installation Documentation (`INSTALL.md` Mandatory):**
   * Whenever a milestone introduces system dependencies, packages (`apt`, `pip`), OS configurations, or manual setup steps, the agent **MUST** document the exact terminal commands and procedures in a dedicated `INSTALL.md` at the project root.
   * Separate sections must exist for:
     - **Raspberry Pi Setup:** OS packages, audio config, GPIO permissions, systemd services.
     - **Windows Admin PC Setup:** Node.js / npm setup for `desktop/` (Electron + React portable `.exe` build via `npm run dist:win`) and `pwa/` (Vite build into `jonibox/web/`), plus external media tools (`ffmpeg`, `yt-dlp`).

---

## 10. Appliance Deployment, Silent Boot & Kiosk Mode

The device must present itself as a finished, dedicated consumer appliance. Operating system details (Linux boot text, flashing cursors, desktop taskbars, and login prompts) must be completely invisible to the child.

### 10.1 Silent Boot Configuration (Hiding Boot Logs & Rainbow Screen)

To achieve a pitch-black, silent startup sequence:

1. **Disable Raspberry Pi Rainbow Splash:**
   In `/boot/firmware/config.txt` (or `/boot/config.txt`):
   ```ini
   # Disable the initial GPU rainbow splash square
   disable_splash=1
   # Suppress under-voltage warning overlay on screen
   avoid_warnings=1
   ```

2. **Suppress Linux Kernel Boot Text & Blinking Cursor:**
   In `/boot/firmware/cmdline.txt` (append parameters to the single existing line):
   ```text
   quiet loglevel=3 logo.nologo console=tty3 vt.global_cursor_default=0 plymouth.ignore-serial-consoles
   ```
   * `quiet loglevel=3`: Suppresses non-critical kernel messages.
   * `logo.nologo`: Disables the Raspberry Pi berry logos in the top-left corner.
   * `console=tty3`: Redirects boot messages to virtual terminal 3 away from the display.
   * `vt.global_cursor_default=0`: Hides the blinking text cursor.

### 10.2 Custom Boot Splash Screen (Plymouth)

Instead of a black screen or scrolling code, show a custom branded boot image:
* Install the splash engine: `sudo apt install -y plymouth plymouth-themes`
* Place the custom splash graphic (e.g. `jonibox_splash.png` matching the 800x480 resolution) into a dedicated Plymouth theme.
* The splash renders instantly during early boot and seamlessly transitions directly into the Pygame full-screen kiosk without displaying any intermediate desktop.

### 10.3 Desktop Elimination (Dedicated Kiosk Session)

The standard Raspberry Pi OS Desktop (LXDE / PIXEL / Wayfire panel) must never load or flash on screen:

* **Option A: Pure Standalone Kiosk (Recommended):**
  * Configure system to boot into Console Auto-login (User `jonibox`):
    `sudo raspi-config nonint do_boot_behaviour B2`
  * Run the Pygame application directly on top of the Linux DRM/KMS framebuffer or via a minimal, borderless Wayland compositor like `cage` or minimal X11 (`xinit /home/jonibox/jonibox.py -- -nocursor`).
* **Option B: Windowed Desktop Strip-Down:**
  * If running under the standard X11 session:
    Remove the panel autostart (`/etc/xdg/lxsession/LXDE-pi/autostart`) and disable the desktop manager (`@pcmanfm --desktop --profile LXDE-pi`), running only the full-screen Python process with `@python3 /home/jonibox/jonibox.py`.

### 10.4 Systemd Kiosk Autostart Service (`jonibox.service`)

The application runs as a managed, auto-restarting systemd service:

Create `/etc/systemd/system/jonibox.service`:
```ini
[Unit]
Description=JoniBox Jukebox Kiosk Application
After=network.target sound.target pipewire.service
Wants=sound.target

[Service]
Type=simple
User=jonibox
Group=jonibox
WorkingDirectory=/home/jonibox
Environment=DISPLAY=:0
Environment=XDG_RUNTIME_DIR=/run/user/1000
Environment=WAYLAND_DISPLAY=wayland-0
Environment=SDL_AUDIODRIVER=dummy
ExecStart=/usr/bin/python3 /home/jonibox/jonibox/main.py
Restart=always
RestartSec=2
StandardOutput=journal
StandardError=journal

[Install]
WantedBy=graphical.target
```

Enable and activate:
```bash
sudo systemctl daemon-reload
sudo systemctl enable jonibox.service
```

---

## 11. Implementation Milestones & Execution Roadmap

To ensure maximum code quality, prevent AI context exhaustion, and allow rigorous manual verification at each phase, execution MUST proceed through sequential milestones:

### Milestone 1: JoniBox Core Modularization (Raspberry Pi) [DONE]
* Refactor the validated prototype into clean, single-responsibility modules:
  - `config_manager.py`: Configuration loading, validation, and defaults.
  - `rfid_service.py`: Non-blocking RC522 polling thread with debouncing.
  - `audio_engine.py`: MPV IPC client handling playback, seek, and real-time state.
  - `library_scanner.py`: Recursive scanner parsing `album.json` and audio files.
  - `ui/renderer.py`: Fullscreen 800x480 Pygame display loop with modular screen rendering.
* Document all dependencies and setup steps in `INSTALL.md`.
* **Exit Criteria:** Core player runs identically to the validated POC with clean modular code.

### Milestone 2: Advanced Playback Logic & Settings Engine [DONE]
* Implement the state machine and parental control logic:
  - Virtual volume mapping (child sees 0–100%, clamped to `max_hardware_limit`).
  - Grace period state machine: 10-second pause window with locked controls on tag removal.
  - Idle state transition: After 10 seconds, return to mascot idle screen while preserving exact playback position.
  - Usage limits: Time-of-day enforcement (bedtime screen when outside allowed hours).
  - Display power management: Inactivity sleep timeout and wake on touch/RFID.
* **Exit Criteria:** All state transitions, volume caps, bedtime locks, and resume positions function reliably.

### Milestone 3: Pi REST Backend API (FastAPI) [DONE]
* Implement the lightweight asynchronous API server running on port 8080:
  - Endpoints: `GET /api/status`, `GET /POST /api/settings`, `GET /api/library`.
  - Special endpoint: `GET /api/status/last-unknown-tag` (returns the most recently scanned unassigned UID).
  - Maintenance actions: `POST /api/system/reboot`, `POST /api/system/restart-player`, `POST /api/library/rescan`.
  - Multipart upload handler: `POST /api/library/upload`.
* **Exit Criteria:** API runs alongside the player without audio stutter; endpoints verified via curl or automated tests.

### Milestone 4: Windows Companion App - Core Admin Client (`JoniBox Manager`) [DONE]
* Build the CustomTkinter desktop application on Windows:
  - Auto-discovery of JoniBox via mDNS (`jonibox.local:8080`) with connection health indicator.
  - Settings manager: Visual sliders for volume limits, time-pickers for usage hours, and sleep timeout.
  - Live status dashboard: Displays currently playing track, virtual volume, and WiFi strength.
  - One-click actions: Remote reboot, service restart.
* Document Windows setup and PyInstaller build steps in `INSTALL.md`.
* **Exit Criteria:** Windows app connects over LAN, reads and updates `config.json` seamlessly via the REST API.

### Milestone 5: Windows Companion App - "All-in-One" Album Importer (Spotify, Local & Offline) [DONE]
* Build the automated album provisioning pipeline inside the Windows app:
  - Source modes: Spotify album/playlist/track URLs (`spotdl`) **and** existing local audio directories (`.mp3`, `.ogg`, `.flac`, `.wav`, `.m4a`) with `mutagen` tag and embedded cover extraction.
  - Preview & customization: Editable album title/artist, audiobook toggle (`audiobook`), cover art preview, and interactive per-track selection checkboxes.
  - Tag assignment: One-click **"⚡ Letzte gescannte Kachel von Box übernehmen"** fetching from the Pi API, plus automatic normalization of NFC Tools 7-byte/4-byte hex serials (`normalize_tag_id()`).
  - Downloader & packager: Asynchronous `spotdl` CLI execution with real-time progress and retries (Spotify) or selective file copy (local), zero-padded filename normalization, `album.json` generation, and standardized `cover.jpg`.
  - Offline staging & deployment: Local preparation queue (*„💾 Lokal vorbereiten (ohne Box)“*) for staging albums without a box connection, plus direct SMB copy (`\\jonibox\Musik\<folder>\`) or REST upload followed by rescan trigger.
* **Exit Criteria:** Pasting a Spotify link or selecting a local MP3 folder and clicking deploy (directly or from the offline queue) produces a fully functional, playable album on the JoniBox.

### Milestone 6: Final Appliance Polish & Kiosk Deployment (Raspberry Pi) [DONE]
* Configure the Raspberry Pi as a dedicated, silent consumer appliance:
  - Setup `jonibox.service` with auto-restart on boot. (was already done - but check the service anyway)
  - Configure silent boot in `cmdline.txt` and `config.txt` (disable rainbow screen, kernel logs, blinking cursor).
  - Install and configure custom Plymouth boot splash screen.
  - Disable standard desktop taskbar/desktop environment (direct boot into kiosk).
* Complete the full setup checklist in `INSTALL.md`.
* **Exit Criteria:** Powering on the device shows only the custom boot logo before directly entering the JoniBox full-screen kiosk; zero Linux text visible.

### Milestone 7: Web Radio Tiles (Radio-Kacheln) [DONE]
* Extend the Pi Core (`library_scanner.py`, `audio_engine.py`, `state_machine.py`, `statistics_manager.py`, `config_manager.py`) to support `type: "radio"` tiles with strict `http://`/`https://` URL validation, `mpv` stream playback + ICY metadata polling, auto-reconnect, and live-compatible statistics.
* Adapt the Pi Touch UI (`player_screen.py`, `progress_bar.py`, `touch_button.py`) for live radio mode (`● LIVE` status pill, non-scrubbable live bar, hiding Prev/Next buttons on single-station tiles, station zapping on multi-station tiles, and kid-friendly reconnect/error handling).
* Extend the Pi REST API (`/api/library`, `/api/library/upload`, `/api/status`) for audio-less radio bundles and live radio telemetry.
* Extend the Windows Companion App (`JoniBox Manager`):
  - Add 3rd source mode (`📻 Webradio`) inside the existing Importer tab (`spotify_importer_view.py`) featuring curated German kids' presets, `radio-browser.info` search, manual stream URL entry, optional multi-station list, and a `▶ Stream testen` pre-flight check.
  - Update the library list badges, Live Status Dashboard (`status_dashboard.py`), Statistics Dashboard (`statistics_view.py`), and Settings View (`settings_view.py` toggle for `radio.enabled`).
* Add automated unit tests (`tests/test_radio.py`) and verify whether `INSTALL.md` requires any updates.
* **Exit Criteria:** Placing a radio tile starts live stream playback with station logo and ICY track info, hides Prev/Next on single-station tiles (while allowing zapping on multi-station tiles), handles disconnects and bedtime locks gracefully, and can be authored/deployed end-to-end from `JoniBox Manager`.

### Milestone 8: Interactive Track & Station List (Interaktive Track-Liste) [DONE]
* Extend the Pi Core (`audio_engine.py`, `state_machine.py`, `library_scanner.py`, `statistics_manager.py`):
  - Add `AudioEngine.select_track(index)` to jump directly to any playlist track via `mpv` IPC (`playlist-pos`) and ensure playback is active.
  - Add `StateMachine.select_track(index)` supporting albums, audiobooks (immediately persisting updated progress), and multi-station radio tiles (switching station via `_start_radio_station()`), while respecting lock/bedtime states and reporting manual track skips to `StatisticsManager`.
  - Extend `library_scanner.py` with clean filename-to-title parsing (zero new Pi dependencies, 100% backward compatible with existing albums) and optional parsing of a `"tracks"` metadata array in `album.json`.
* Implement the Pi Touch UI (`jonibox/ui/widgets/track_list_overlay.py`, `jonibox/ui/screens/player_screen.py`, `jonibox/ui/renderer.py`):
  - Add a dedicated large button below the album cover on `PlayerScreen` (`Rect(30, 396, 340, 56)`, ≥ 60 px touch hitbox) labeled `≡ Titel (X / Y)`, `≡ Kapitel (X / Y)`, or `≡ Sender (X / Y)` depending on tile type; hide it whenever the tile has `<= 1` item.
  - Build the fullscreen 800×480 `TrackListOverlay` with header (48×48 cover thumbnail, album/tile title, large `✕ Zurück` button), 5–6 large touch rows (~62 px height each), active-item `▶` highlight with auto-scroll on open, combined touch-drag scrolling (~14 px drag-vs-tap threshold) + right-edge `▲`/`▼` page buttons (≥ 64×64 px) + scrollbar, auto-close on selection / tag removal / tag switch / bedtime, and display-wake activity reporting.
* Optionally enrich `JoniBox Manager` (`spotify_importer.py`) to write optional `"tracks"` metadata (filename, clean title, duration) into `album.json` on future imports without requiring re-upload of existing albums.
* Add automated unit tests (`tests/test_track_list.py`) covering metadata parsing, `AudioEngine.select_track()`, `StateMachine.select_track()` (albums, audiobooks, multi-station radio, bedtime lock), and `TrackListOverlay` touch/drag/paging interactions (with mocked `pygame`).
* **Exit Criteria:** Tapping the list button on multi-track albums, audiobooks, or multi-station radio tiles opens a responsive fullscreen list pre-scrolled to the active item; tapping any row starts that track/chapter/station immediately and returns to `PlayerScreen`, while single-track and single-station tiles keep the button hidden.

### Milestone 9: Parent Smartphone Announcements (Eltern-Durchsage vom Smartphone & PC) [DONE]
* Extend the Pi Core (`config_manager.py`, `announcement_manager.py`, `audio_engine.py`, `state_machine.py`):
  - Add `AnnouncementConfig` (`announcement` section in `config.json` with `enabled`, `min_volume`, `chime_enabled`, `display_hold_seconds`).
  - Implement `AnnouncementManager` (`jonibox/announcement_manager.py`) providing curated German household presets, pure-Python two-tone WAV chime generation, local German TTS synthesis (`espeak-ng` / `pico2wave` with graceful chime-only visual fallback if no TTS binary is installed), and uploaded smartphone voice-clip handling (`.wav`, `.mp3`, `.ogg`, `.webm`, `.m4a`).
  - Extend `StateMachine` and `AudioEngine` to interrupt active playback (Album, Audiobook, or Web Radio), wake the display, snapshot the exact playback state (`track_index`, `time_pos`, `radio_station_index`, `is_playing`, and current virtual volume), apply at least `announcement.min_volume` (capped by `volume.max_hardware_limit`), play the chime + announcement audio (bypassing `BEDTIME` lock), hold the fullscreen banner for `display_hold_seconds`, restore the previous virtual volume, and automatically resume the interrupted playback at the exact saved position.
* Implement the Pi Touch UI (`jonibox/ui/widgets/announcement_overlay.py`, `jonibox/ui/renderer.py`):
  - Render a high-contrast fullscreen 800×480 `AnnouncementOverlay` on top of any active screen mode (`IDLE`, `PLAYING`, `TAG_REMOVED_GRACE`, `BEDTIME`, etc.) showing `📢 Durchsage von Mama & Papa`, a large icon/emoji, wrapped announcement text (e.g., `🍽️ Essen ist fertig!`), and a large `✓ Verstanden` button (≥ 60×60 px) to dismiss the banner early once audio completes.
* Extend the Pi FastAPI Server (`jonibox/api/routes/announce.py`, `jonibox/api/server.py`, `jonibox/api/routes/status.py`):
  - Serve a zero-install, mobile-first German Web-App at `GET /announce` (`http://jonibox.local:8080/announce`) with one-tap Quick-Buttons, custom Freitext-TTS input, smartphone voice recording / upload (`MediaRecorder` + HTTP-compatible `<input type="file" accept="audio/*" capture>`), and seamless API token handling (`?token=...` stored in `localStorage`).
  - Expose `GET /api/announce/presets`, `POST /api/announce/tts`, `POST /api/announce/audio`, and `POST /api/announce/dismiss`, and include `"announcement"` status telemetry in `GET /api/status`.
* Extend the Windows Companion App (`JoniBox Manager` — `status_dashboard.py`, `settings_view.py`, `transport.py`):
  - Add a `📢 Durchsage senden` card in `status_dashboard.py` with Quick-Preset buttons, custom text input, and a Smartphone Web-App URL / QR-Code dialog (`http://<pi-ip>:8080/announce`).
  - Add announcement configuration controls (`Durchsagen erlauben`, `Mindest-Lautstärke für Durchsagen`, `Gong vor Durchsage`) in `settings_view.py`.
* Add automated unit tests (`tests/test_announcements.py`) and document optional `espeak-ng` installation in `INSTALL.md`.
* **Exit Criteria:** Parents can open `http://<pi-ip>:8080/announce` on their smartphone (or use `JoniBox Manager`) to send a one-tap preset, custom TTS text, or recorded voice message; JoniBox wakes its display, shows the fullscreen announcement banner, pauses active music/audiobook/radio, plays the chime + announcement at audible volume (even during bedtime), and automatically resumes the previous playback at the exact position afterward.

### Milestone 10: Dynamic Cover Colors (Ambient UI) [DONE]
* Create `jonibox/ui/ambient_theme.py` (pure Pygame + `colorsys`, zero new Pi dependencies) extracting a dominant dark-mode palette (`bg_top`, `bg_bottom`, `card_tint`, `accent_color`, `cover_glow`) from downscaled `24×24` cover artwork with strict contrast clamping and neutral fallback.
* Pre-render and cache 800×480 gradient surfaces per `(cover_path, mtime)` in `PlayerScreen` / `UIRenderer` for zero per-frame CPU overhead on Raspberry Pi 3B, with ~350 ms crossfade on album switch and subtle header tinting in `TrackListOverlay`.
* Add `display.ambient_ui_enabled` (`true` by default) in `config_manager.py`, `JoniBox Manager` (`settings_view.py`), and Mobile Web-App settings.
* Add automated unit tests (`tests/test_ambient_ui.py`).
* **Exit Criteria:** Placing any album or radio tile tints the `PlayerScreen` with a harmonious, high-contrast dark gradient derived from `cover.jpg` at steady 30 FPS; monochrome or missing covers fall back cleanly and toggling the setting restores the static dark theme.

### Milestone 11: Mobile Parent PWA, Trusted Local HTTPS & Alarm Clock (Weckerfunktion) [DONE]
* Replace `jonibox/api/announce_webapp.py` cleanly (no `/announce` legacy redirect or backward-compatibility debt) with the unified, extensible **JoniBox Parent Mobile Web-App (PWA)** served at root `/` (`http://jonibox:8080/` and `https://jonibox/`), updating `JoniBox Manager`'s QR/URL dialog (`smartphone_announce_dialog.py`) to point directly to `/`.
* Implement a mobile bottom-navigation shell (`🏠 Start`, `📢 Durchsage`, `⏰ Wecker`, `📚 Bibliothek`, `⚙️ Mehr`), `manifest.webmanifest`, app icons, and root-scoped Service Worker (`sw.js`).
* Implement **Trusted Local HTTPS** (eliminating browser *"Unsicher"* warnings and unlocking PWA installation, Service Workers, native `MediaRecorder`, and Android **Web NFC (`NDEFReader`)** for Milestone 12):
  - Primary LAN blueprint using a dedicated **JoniBox Local Root CA** (`scripts/setup_https.sh` / `mkcert`) + leaf certificate with SANs (`jonibox`, `jonibox.local`, static LAN IP) served via Caddy reverse proxy on `:443` (or Uvicorn TLS on `:8443`) + one-time CA onboarding page (`GET /setup`, `GET /setup/ca.crt`).
  - Document **Let's Encrypt DNS-01** as a zero-client-setup alternative for parents with a custom domain and local DNS override.
* Implement **Alarm Clock (`Weckerfunktion`)**: new `jonibox/alarm_manager.py` (persisted in `/home/jonibox/alarms.json`) supporting **unlimited (`X`) smartphone-style alarms** (time `HH:MM`, repeat modes: one-shot, daily, or specific weekdays `Mo–So`, quick On/Off toggle per alarm), alarm sounds restricted strictly to local `.mp3` files placed in the repository's `Alarms/` directory (deployed to `/home/jonibox/Alarms/` via `deploy.ps1`, looped via `mpv` with a built-in pure-Python chime fallback only if `Alarms/` is empty or a file is missing), configurable target volume (clamped to `max_hardware_limit`), gentle fade-in ramp, configurable snooze duration & max snooze count, auto-stop safety timeout, and bedtime bypass.
* Implement fullscreen 800×480 `AlarmOverlay` (`jonibox/ui/widgets/alarm_overlay.py`) with large `☀️ Aufstehen / Aus` and `💤 Noch X Min` buttons, `/api/alarms` + `/api/alarms/sounds` REST routes, `GET /api/status` alarm telemetry, Web-App `⏰ Wecker` tab, and `JoniBox Manager` integration.
* Add automated unit tests (`tests/test_alarms.py`, `tests/test_pwa_webapp.py`) and document HTTPS/CA setup in `INSTALL.md`.
* **Exit Criteria:** Parents can install JoniBox as a trusted HTTPS PWA on iOS/Android without certificate warnings, create/manage multiple daily or weekday alarms with curated local `.mp3` ringtones from `Alarms/` via `⏰ Wecker`, and JoniBox reliably wakes the child with fade-in audio, snooze/dismiss touch controls, and chime fallback.

### Milestone 12: Library Editor & Smartphone PWA NFC Tagging [DONE]
* Support **Desktop Upload (without `tag_id`) → Smartphone PWA NFC Tagging**:
  - Refactor `LibraryScanner` to maintain dual indexes (`_albums_by_folder` for all valid folders including unassigned `tag_id: ""`, alongside `_library` for assigned RFID playback) and allow empty/omitted `tag_id` in `POST /api/library/upload` and `JoniBox Manager` deploy.
  - Move `normalize_tag_id()` into a shared `jonibox/nfc_utils.py` module used by both Raspberry Pi backend and `JoniBox Manager`.
  - Add Smartphone PWA **`📡 Kachel zuweisen`** flow supporting native **Android Chrome Web NFC (`NDEFReader`)** (`event.serialNumber` -> backend `normalize_tag_id()` -> `SimpleMFRC522` decimal ID) plus automatic **iOS Safari / Universal Fallback** (live-polling `/api/status/last-unknown-tag` while tapping the tile onto the JoniBox + hex paste).
* Add Pi REST API endpoints in `jonibox/api/routes/library.py`: `GET /api/library/{id}/cover` (ETag-cached cover serving), `PATCH /api/library/{id}` (atomic `album.json` metadata & NFC tag reassignment with duplicate-tag HTTP `409` protection + optional `force_reassign`), `PUT /api/library/{id}/cover` (cover upload & square normalization), and `POST /api/library/{id}/reset-progress`.
* Implement a **two-tier editing UX**:
  - **Mobile Web-App (`📚 Bibliothek` tab — Lightweight Quick-Editor):** Filter by `⚠️ Noch ohne Kachel`, search/filter library with cover thumbnails, quick edit of `titel`, `interpret`, `audiobook`, NFC `tag_id` (via Web NFC or `⚡ Letzte Kachel übernehmen`), cover photo upload, reset audiobook progress, and delete album.
  - **Windows `JoniBox Manager` (Full Library Editor):** Everything above plus multi-station radio list editing/testing, track display-title editing (`album.json["tracks"]`), and per-album statistics inspection/reset, while keeping heavy audio workflows (Spotify downloads, local MP3 folder imports, offline staging) desktop-only.
* Add automated unit tests (`tests/test_library_editor.py`).
* **Exit Criteria:** Parents can upload albums from the Windows PC without assigning an NFC tag yet, scan and bind the physical NFC tile directly via the Smartphone PWA (Android Web NFC or iOS/box-tap fallback), and edit metadata, covers, or progress from either PWA or `JoniBox Manager` without re-uploading audio files.

### Milestone 13: Lean Local Metadata & State Backup / Restore [DONE]
* Implement a lean **Local Metadata & State Snapshot Backup & Restore** pipeline keeping backup archives compact (`~2–15 MB`, `< 5 s`) by excluding multi-GB audio files:
  - `GET /api/backup/snapshot` streams a ZIP containing `config.json` (with `api_token` redacted by default), `alarms.json`, all `music/*/album.json`, `music/*/statistics.json`, all `music/*/cover.jpg`, mascot images, and a `manifest.json` audio file inventory (filenames, sizes, mtimes).
  - `POST /api/backup/restore` supports `dry_run` preview and selective restore flags (`restore_config`, `restore_alarms`, `restore_library_metadata`, `restore_statistics`), flagging any albums whose audio folders are not yet present on disk.
* Integrate snapshot export/restore directly into the Mobile PWA (`⚙️ Mehr` tab) and Windows `JoniBox Manager` (including an optional local backup folder with rolling snapshot retention).
* Keep `manifest.json` structured cleanly so full-media incremental sync or self-hosted S3/MinIO uploads can be layered on in a future milestone if needed (explicitly out of scope for Milestone 13).
* Add automated unit tests (`tests/test_backup.py`).
* **Exit Criteria:** Parents can export and restore lightweight metadata, cover, tag-mapping, alarm, config, and statistics snapshots in seconds from either their smartphone PWA or Windows `JoniBox Manager`.

### Milestone 14: Automatic Volume Normalization (ReplayGain / Loudnorm) [DONE]
* Extend `config_manager.py` (`AudioNormalizationConfig` / `audio_normalization` section) and `AudioEngine` (`jonibox/audio_engine.py`) with native zero-CPU `mpv` ReplayGain (`--replaygain=album|track`, `--replaygain-preamp`, `--replaygain-fallback`, `--replaygain-clip=no`) for local albums and audiobooks, plus conservative real-time leveling (`dynaudnorm` + `radio_gain_db`) exclusively for live Web Radio streams (automatically cleared on local/announcement playback).
* Extend `JoniBox Manager` (`spotify_importer.py`) to run lossless EBU R128 loudness analysis (`ffmpeg` `ebur128` / `rsgain`) during Spotify and local folder imports and write standard ReplayGain 2.0 tags via `mutagen` without re-encoding, plus a one-click retroactive library scan button for existing albums on the box.
* Add normalization settings in `JoniBox Manager` (`settings_view.py`) and Mobile PWA (`⚙️ Mehr`), plus unit tests (`tests/test_audio_normalization.py`).
* **Exit Criteria:** Newly imported and retroactively tagged albums/audiobooks play at consistent perceived loudness via zero-CPU `mpv` ReplayGain, live radio streams are leveled to match local content without clipping, and `volume.max_hardware_limit` remains strictly enforced.

### Milestone 15: Natural Announcement Voice (Piper TTS) on Raspberry Pi [DONE]
* Upgrade `AnnouncementManager` (`jonibox/announcement_manager.py`) with offline neural **Piper TTS** (`piper` CLI + local German `.onnx` voice model under `/home/jonibox/assets/piper/`, e.g., `de_DE-thorsten-medium` or `de_DE-kerstin-low`), using the priority fallback chain `piper` → `pico2wave` → `espeak-ng` → chime-only visual fallback, plus local WAV caching for curated `DEFAULT_ANNOUNCEMENT_PRESETS` (instant `< 50 ms` playback on Raspberry Pi 3B).
* Extend `config.json` (`announcement` section) with `tts_engine` (`"auto" | "piper" | "pico2wave" | "espeak-ng" | "chime_only"`), `piper_model`, and `piper_length_scale`, and expose TTS engine + speech-rate controls in both the Mobile PWA (`⚙️ Mehr`) and Windows `JoniBox Manager` (`settings_view.py`).
* Provide an idempotent Pi setup script (`scripts/setup_piper.sh`) and document Piper binary + German `.onnx` voice installation in `INSTALL.md` (keeping large `.onnx` models out of git and routine `deploy.ps1` syncs).
* Add automated unit tests (`tests/test_piper_tts.py`).
* **Exit Criteria:** Preset and custom announcements play with a natural offline German Piper voice (falling back cleanly down `piper` → `pico2wave` → `espeak-ng` → chime-only if Piper or its `.onnx` model is absent), and curated presets play instantaneously from cache.

### Milestone 16: Kid Quick-Reply Buttons & Live Reply Feedback (Teil 2 — Rückantwort) [PLANNED]
* Extend `config.json` (`announcement` section) with `quick_replies_enabled` (`true` by default).
* Upgrade `AnnouncementOverlay` (`jonibox/ui/widgets/announcement_overlay.py`) and `StateMachine` (`jonibox/state_machine.py`) with **3 large Kid Quick-Reply buttons** (`👍 Komme gleich!`, `⏳ Noch 5 Min!`, `✓ Okay!`, each `~224×68 px`) that record the child's response, dismiss the banner, and auto-resume playback.
* Extend `GET /api/status` (`announcement` + `last_announcement` with `announcement_id`, `reply`, `dismissed_by`) and add `GET /api/announce/history` (in-memory ring buffer of the last 5 announcements + replies) so both the Smartphone PWA (`📢 Durchsage` tab, with optional `navigator.vibrate`) and Windows `JoniBox Manager` (`status_dashboard.py`) display live child-reply feedback.
* Add automated unit tests (`tests/test_quick_replies.py`).
* **Exit Criteria:** Tapping any quick-reply button on the JoniBox touchscreen dismisses the banner, resumes playback, and displays the child's reply live in the parent PWA and `JoniBox Manager`.

### Milestone 17: Album-Centric Media Discovery, Multi-Source Offline Importer & UI Redesign [DONE]
* Remove `spotdl` and replace cross-catalog blind matching with direct-origin offline media discovery providers (`youtubei.js` + `yt-dlp` for YouTube Music/YouTube, ARD Audiothek GraphQL API, Apple iTunes Search + RSS/Atom Podcasts, LibriVox/Internet Archive, Universal Link chapter splitting, and local directory inspection).
* Structure `JoniBox Manager` around a 5-tab top navigation (`📊 Dashboard`, `🔍 Entdecken`, `📚 Bibliothek`, `⏰ Wecker`, `⚙️ Einstellungen`), a 2-stage discovery workflow (responsive card grid -> album detail & track selection), and a dedicated library/offline-staging view.
* **Exit Criteria:** Parents can browse cohesive albums/radio plays/podcasts/audiobooks across direct sources, verify track availability upfront, and deploy normalized ReplayGain-tagged packages offline or to the box.

### Milestone 18: Electron + React + Mantine Desktop Rewrite, React Mobile PWA & Legacy Removal [DONE]
* Rewrite `JoniBox Manager` completely from Python/CustomTkinter to **Electron (`^45.5.0`) + React (`^19.2.0`) + TypeScript (`^5.9.0`) + Mantine UI v9** in `desktop/` with Vitest unit tests (`npm test`) and a single portable Windows `.exe` build (`desktop/dist/JoniBoxManager.exe` via `electron-builder --win portable`).
* Rewrite the Mobile Parent PWA in `pwa/` using **React 19 + TypeScript + Mantine UI v9 + TanStack Query + Vite**, outputting directly to `jonibox/web/` and integrated automatically into `deploy.ps1` (Step 1/5, `-SkipWebBuild` to bypass).
* Upgrade `pwa/public/sw.js` (`jonibox-pwa-v5`) to **Network-First** for HTML navigation (`/`, `navigate`, `/manifest.webmanifest`) so updated deployments apply cleanly, keeping Cache-First for hashed Vite bundles and icons.
* Remove all legacy artifacts: `jonibox_manager/`, `build_windows.ps1`, `JoniBoxManager.spec`, legacy `build/`/`dist/`, standalone vanilla JS PWA source files, desktop-only tests (`test_media_discovery.py`, `test_milestone4.py`, `test_milestone5.py`), and desktop-only entries in `requirements.txt`.
* **Exit Criteria:** Desktop `.exe`, desktop Vitest suite, React PWA Vite build (`jonibox/web/`), and all remaining Pi Core / FastAPI / Kiosk Python tests pass cleanly with zero legacy `jonibox_manager` or `customtkinter` references.

---

## 12. Feature Extension Specification: Web Radio Tiles (Radio-Kacheln)

### 12.1 Overview, Scope & Extensibility
Web Radio Tiles allow children to listen to parent-approved internet radio stations (e.g., German kids' radio stations) simply by placing a physical NFC tile on the JoniBox, while maintaining the closed, child-safe appliance philosophy.

* **Scope (Live Web Radio Only):** Initial implementation focuses strictly on live internet radio streams (`type: "radio"`). Podcasts / RSS feeds are intentionally excluded for now to keep playback and UI lean and robust.
* **Extensible Discriminator:** Introducing a `type` field on tile manifests (`"album"` as the implicit default when omitted, `"radio"` for live streams) keeps the schema cleanly extensible for future content types (e.g., `"podcast"`).
* **Parent-Curated Whitelist:** Children can never browse or enter arbitrary URLs on the JoniBox; only stations explicitly configured by parents via `JoniBox Manager` and assigned to an NFC tag can be played.

### 12.2 Data Model & `album.json` Schema (`library_scanner.py`)
Radio tiles reuse the existing folder structure under `/home/jonibox/music/<station_slug>/` containing `album.json` and an optional `cover.jpg` (station logo), **without local audio files**.

* **Backward Compatibility:** If `type` is omitted in `album.json`, the entry defaults to `"album"`. For `type: "radio"`, `audiobook` is always forced to `false`.
* **Flexible Single/Multi-Station Model:**
  * **Default (Single Station):** A single `stream_url` (or a 1-element `stations` array) defines one station per physical tile.
  * **Optional (Multi-Station):** Parents may optionally configure multiple stations in `stations` on a single tile, enabling channel zapping via the Prev/Next buttons.

```json
{
  "tag_id": "04A23B5C",
  "type": "radio",
  "titel": "Radio TEDDY",
  "interpret": "Kinderradio",
  "stream_url": "https://stream.radioteddy.de/live/mp3-192/direktlink/",
  "stations": [
    {
      "name": "Radio TEDDY",
      "stream_url": "https://stream.radioteddy.de/live/mp3-192/direktlink/",
      "subtitle": "Hits für Kids"
    }
  ]
}
```

* **Validation Rules:**
  * `library_scanner.py` extends `Album` with `media_type: str = "album"`, `stream_url: Optional[str] = None`, and `stations: list[RadioStation] = field(default_factory=list)`.
  * When `type == "radio"`, no local `.mp3`/`.ogg`/`.flac`/`.wav`/`.m4a` files are required. Instead, at least one valid stream URL must be present.
  * **Strict URL Scheme Validation:** Only `http://` and `https://` stream URLs are accepted; `file://`, `ftp://`, or malformed URLs are rejected during scanning and upload.
  * If `radio.enabled` is `false` in `config.json`, placing a radio tile displays a kid-friendly notice (e.g., *„Webradio ist gerade ausgeschaltet.“*) without starting playback.

### 12.3 Audio Engine (`audio_engine.py`) & State Machine (`state_machine.py`)
Live streams differ fundamentally from local files (infinite duration, network buffering, no seeking):

* **MPV Stream Playback (`audio_engine.py`):**
  * Add `load_stream(url: str)` using `mpv` IPC (`loadfile` with stream-friendly options such as `--cache=yes`, `--demuxer-max-bytes`, and bounded network timeouts from `config.radio.connect_timeout_seconds` so poor WiFi never freezes the UI thread).
  * Support direct audio streams (MP3, AAC, Ogg, Opus) as well as playlist stream formats (`.m3u`, `.pls`, `.m3u8`).
  * **Live Metadata (ICY):** `poll_status()` reads `metadata/by-key/icy-title` (falling back to `media-title`) so the currently playing song or show name appears live on screen.
  * **Connection & Buffering State:** Inspect `paused-for-cache`, `core-idle`, and `idle-active` to report a clear radio connection state: `"connecting"`, `"buffering"`, `"live"`, `"paused"`, or `"error"`.
* **State Machine Behavior (`state_machine.py`):**
  * **Pause / Tag Removal / Grace Period:** Pausing a radio tile or removing it stops the live stream immediately instead of buffering silently in the background. Resuming or replacing the tile reconnects **freshly to the live stream** (no `seek`, no persisted `saved_time_pos`).
  * **No Seeking:** Touch scrubbing and `seek()` calls are ignored (`no-op`) while `media_type == "radio"`.
  * **Prev / Next Handling:** On single-station tiles (`len(stations) <= 1`), `prev_track()` and `next_track()` are `no-op`s. On multi-station tiles, they cycle through the configured `stations` list (`(index ± 1) % len(stations)`) and trigger `load_stream(...)` for the selected station.
  * **Auto-Reconnect:** On unexpected stream drops while the tag is present and playback is active, the state machine attempts up to `radio.reconnect_attempts` retries spaced by `radio.reconnect_delay_seconds` before transitioning to the kid-friendly error state.
  * **Parental Controls:** `max_hardware_limit` volume mapping and `usage_limits` (bedtime lock) apply identically to radio playback.
  * **Statistics (`statistics_manager.py`):** Tracks `play_count` and `total_listen_seconds` for radio tiles, while skipping track-completion and skip/abort distortion caused by `duration == 0`.

### 12.4 Kid-Friendly Touch UI (`player_screen.py`, `progress_bar.py`, `touch_button.py`)
When `current_album.media_type == "radio"`, the 800×480 `PlayerScreen` switches seamlessly into Live Radio Mode:

* **Cover Box (Left):** Displays the station logo (`cover.jpg`) or a clean radio fallback graphic.
* **Header & Live Info (Right):**
  * Station name (plus subtle `Sender X von Y` indicator only when `len(stations) > 1`).
  * Live song/show title from ICY metadata (falling back to the station subtitle or *„Livestream“*).
  * **Status Pill:**
    * Red **`● LIVE`** during active stream playback
    * Amber **`◌ VERBINDE…`** during initial connect or rebuffering
    * **`❚❚ PAUSIERT`** when paused (or `❚❚ PAUSIERT (Kachel fehlt - Xs)` during the 10-second grace period)
* **Live Progress Bar (`progress_bar.py`):** Renders a non-interactive, non-scrubbable live indicator bar showing elapsed session listening time (`● LIVE • MM:SS`) rather than `00:00 / 00:00`.
* **Transport Buttons (`touch_button.py`):**
  * **Single-Station Tile (`len(stations) <= 1`):** The Prev and Next buttons are **hidden completely**, leaving only a large, centered **Play/Pause** button (minimum 60×60 px touch target).
  * **Multi-Station Tile (`len(stations) > 1`):** Prev, Play/Pause, and Next buttons are shown so the child can zap between the configured stations.
* **Error Handling:** If the stream cannot connect (no WiFi or station offline after retries), display a kid-friendly German message (e.g., *„Sender schläft gerade oder kein WLAN.“*) alongside a large **`↻ Nochmal versuchen`** touch button.

### 12.5 Pi REST API Extensions
* **`GET /api/library`:** Includes `"type": "album" | "radio"`, `"stream_url"`, and `"stations"` for each entry so `JoniBox Manager` renders appropriate badges and station counts.
* **`GET /api/status`:** Adds `"media_type": "album" | "radio"`, `"is_live": bool`, `"radio_state"` (`"connecting" | "buffering" | "live" | "paused" | "error" | null`), `"station_index"`, and `"station_count"` (plus live ICY title inside `playback.track_title`).
* **`POST /api/library/upload`:** Accepts audio-less bundles when `album.json` specifies `"type": "radio"` and contains valid `http://`/`https://` stream URL(s), rejecting invalid URL schemes with HTTP `400`.

### 12.6 Parent Companion App (`JoniBox Manager`) Integration
* **3rd Source Mode in Importer Tab (`spotify_importer_view.py`):**
  * Extend `_SOURCE_MODE_LABELS` in the existing **„🎵 Alben-Upload“** tab with **`"📻 Webradio": "radio"`** (no new top-level navigation tab required).
  * Switching to `"📻 Webradio"` adapts the form to display:
    1. **Curated German Kids' Presets:** Quick-pick list of verified children's stations (e.g., *Die Maus zum Hören / WDR MausLive*, *Radio TEDDY*, *TOGGO Radio*, *WDR KIRAKA*, *NDR Info Mikado*) with prefilled name, stream URL, and logo.
    2. **Online Station Search (`radio-browser.info`):** Search input querying the public `radio-browser.info` API (filtered/sorted by station name, country/language, codec/bitrate) with one-click adoption into the form (including favicon/logo download when available).
    3. **Manual Stream Entry & Cover Picker:** Editable fields for Station Name, Subtitle/Genre, Stream URL, and Cover Image (`cover.jpg` upload or generated radio fallback).
    4. **Optional Multi-Station List:** Defaults to a single station; includes an optional **`+ Weiteren Sender hinzufügen`** control to add/reorder/remove extra stations on the same tile.
    5. **`▶ Stream testen` Pre-Flight Button:** Validates the stream URL asynchronously before deployment (checks HTTP reachability, resolves `.m3u`/`.pls` playlists, verifies audio/ICY content-type, and shows bitrate/ICY title feedback).
  * Reuses the existing **`⚡ Übernehmen`** (adopt last unknown NFC tag), **`💾 Lokal vorbereiten`** (offline staging), and **SMB / REST-API Deploy + Rescan** workflow (`< 1 s` upload because no MP3 files are transferred).
* **Library List (`spotify_importer_view.py`):** Displays clear type badges (**`🎵 Album`**, **`📖 Hörbuch`**, **`📻 Radio`**) and shows `LIVE` or `X Sender` instead of `0 Tracks`.
* **Live Status Dashboard (`status_dashboard.py`):** Displays a **`🔴 LIVE`** pill, station name, and current ICY track/show title when playing radio, hiding the duration-based `00:00 / 00:00` progress formatting.
* **Statistics Dashboard (`statistics_view.py`):** Marks radio tiles with a `📻` badge, showing `play_count` and `total_listen_seconds` while displaying `–` for inapplicable track completion/skip metrics.
* **Settings View (`settings_view.py`):** Adds a **`"Webradio erlauben"`** switch mapped to `config.radio.enabled` alongside optional reconnect/timeout tuning.

---

## 13. Feature Extension Specification: Interactive Track & Station List (Interaktive Track-Liste)

### 13.1 Overview & Scope
The Interactive Track & Station List lets children browse and jump directly to a specific song, audiobook chapter, or radio station on the JoniBox touchscreen instead of repeatedly tapping the Next button.

* **Supported Tile Types:** Applies uniformly to **music albums** (track list), **audiobooks** (chapter list), and **multi-station radio tiles** (station list) whenever `len(items) > 1`.
* **Automatic Hiding for Single-Item Tiles:** For single-track albums (`len(tracks) <= 1`) and single-station radio tiles (`len(stations) <= 1`), the list trigger button is hidden completely to keep the interface clean.
* **On-Device Scope:** Implemented on the JoniBox Pi Core and Pygame Touch UI (plus optional `"tracks"` metadata enrichment in `JoniBox Manager` during future uploads). Remote parent track selection via REST API is intentionally deferred as an optional future extension.

### 13.2 Entry Point & Fullscreen Overlay UX (`player_screen.py`, `track_list_overlay.py`)
* **Trigger Button on `PlayerScreen` (`player_screen.py`):**
  * Placed in the unused area directly beneath `COVER_BOX` (`Rect(30, 40, 340, 340)`) at `Rect(30, 396, 340, 56)`, aligning horizontally with `VolumeControl` (`y=400..450`) and providing a ≥ 60 px effective touch hitbox.
  * This dedicated button is the sole entry point (no hidden cover-tap gesture, avoiding accidental opens).
  * **Context-Aware German Labels:**
    * Album: **`≡ Titel (X / Y)`**
    * Audiobook: **`≡ Kapitel (X / Y)`**
    * Multi-station Radio: **`≡ Sender (X / Y)`**
  * Hidden whenever `Y <= 1` or when playback is in an error or disabled state.
* **Fullscreen 800×480 Overlay (`jonibox/ui/widgets/track_list_overlay.py`):**
  * **Header Bar (~76 px height):** Shows a 48×48 px album/station cover thumbnail, the album or tile title (cleanly truncated with ellipsis if needed), and a large **`✕ Zurück`** button (≥ 60×60 px) on the top-right.
  * **List Viewport (~404 px height):** Renders full-width rows (~62 px height each, fitting 5–6 large touch targets simultaneously) with zero-padded item number (`01`, `02`, ...), clean track/chapter/station title, and optional duration (`MM:SS` when known) or station subtitle on radio tiles.
  * **Active Item Highlight & Auto-Scroll:** The currently playing item is highlighted with an accent border/background and a **`▶`** indicator. Opening the overlay automatically scrolls so the active item is visible/centered in the viewport.
  * **Combined Touch Navigation (5" 800×480 Display):**
    * **Touch-Drag Scrolling:** Supports vertical finger drag with a ~14 px movement threshold (`DRAG_THRESHOLD_PX`) so scrolling glides smoothly without triggering accidental row selections.
    * **Dedicated Page Buttons & Scrollbar:** Along a right-edge rail (~76 px width), large **`▲` / `▼` page buttons** (≥ 64×64 px) and a visual scrollbar indicator allow fast, fatigue-free paging through long audiobooks (40–60+ chapters) without requiring fine-motor drags.
  * **Auto-Close & Screen Wake Behavior:**
    * Tapping any row starts playback of that track/chapter/station immediately and **automatically closes the overlay** back to `PlayerScreen`.
    * Any NFC tag removal (grace period/idle), NFC tag switch, or bedtime lock activation closes the overlay automatically.
    * Every touch, scroll, or page tap inside the overlay calls `state_machine.notify_user_activity()` so the display never dims or sleeps mid-browse.

### 13.3 Track Metadata & Backward Compatibility (`library_scanner.py`, `album.json`)
* **Zero New Pi Dependencies:** The Pi never parses ID3/MP4 tags dynamically at library-scan or UI-open time (no `mutagen` required on the Raspberry Pi, guaranteeing instant overlay opening even on 60-chapter audiobooks on Raspberry Pi 3B).
* **Filename Fallback (100% Backward Compatible):** For all existing albums without explicit track metadata, `library_scanner.py` derives clean display titles directly from sorted filenames (e.g., `01 - Die Reise beginnt.mp3` -> `#01`, `"Die Reise beginnt"`), stripping leading track prefixes (`01 - `, `01_`, `01.`) and file extensions.
* **Optional `"tracks"` Array in `album.json`:** `Album` optionally parses a `"tracks"` array mapping filenames to rich titles and durations (in seconds), preferring those values over filename fallback when present:

```json
{
  "tag_id": "04A1B2C3",
  "titel": "Die drei ??? - Folge 01",
  "interpret": "Europa",
  "audiobook": true,
  "tracks": [
    {
      "file": "01 - Ein rätselhafter Fund.mp3",
      "title": "Ein rätselhafter Fund",
      "duration": 225
    },
    {
      "file": "02 - Die alte Villa.mp3",
      "title": "Die alte Villa",
      "duration": 310
    }
  ]
}
```

* **Multi-Station Radio Items:** Populated directly from `Album.stations` (`station.name` as primary title, `station.subtitle` as secondary label).

### 13.4 Audio Engine, State Machine & Statistics (`audio_engine.py`, `state_machine.py`, `statistics_manager.py`)
* **`AudioEngine.select_track(index: int)`:** Clamps `index` to valid playlist bounds, sets `mpv` IPC property `playlist-pos` to `index`, and ensures playback is active (`play()`, unpausing if paused).
* **`StateMachine.select_track(index: int)`:**
  * Acts as a `no-op` when `current_album` is `None`, state is `IDLE` / `UNKNOWN_TAG` / `BEDTIME`, or controls are locked.
  * **Albums & Audiobooks:** Clamps `index` against `len(current_album.tracks)`, reports a manual track skip to `StatisticsManager` when changing away from a different playing track, calls `audio_engine.select_track(index)`, resets track position to `0.0`, and—for audiobooks—immediately persists the new `(track_index, 0.0)` state via `ProgressManager`.
  * **Multi-Station Radio Tiles:** Clamps `index` against `len(current_album.stations)`. If already tuned to that station and actively live, leaves the stream uninterrupted (or reconnects if paused/error); otherwise updates `current_station_index` and calls `_start_radio_station(index)`.
  * Calls `notify_user_activity()` and triggers an immediate UI refresh.

### 13.5 Optional Parent Enrichment & Future Remote Extension
* **Future Import Enrichment (Optional):** `JoniBox Manager` (`spotify_importer.py`) may write the optional `"tracks"` metadata array into `album.json` on future Spotify and local MP3 imports so newly uploaded albums carry exact titles and durations automatically; already-deployed albums continue working unchanged via filename fallback.
* **Deferred Remote Control Extension:** Remote parent track selection (`POST /api/playback/select-track` and a track picker in `JoniBox Manager`'s Live Status Dashboard) is deferred for now and can be layered directly onto `StateMachine.select_track(index)` later without architectural changes.

---

## 14. Feature Extension Specification: Parent Smartphone Announcements (Eltern-Durchsage)

### 14.1 Overview & Design Goals
The Parent Smartphone Announcement feature turns the JoniBox into a kid-friendly family intercom, allowing parents to send spoken or text-based announcements straight into the child's room from a smartphone or PC.

* **Zero-Install Smartphone Experience:** Served directly from the Raspberry Pi's existing FastAPI server (`http://jonibox.local:8080/announce` / `http://<pi-ip>:8080/announce`) as a responsive mobile Web-App that can be pinned to the iOS/Android Home Screen, complemented by a quick-announce card and Smartphone QR/URL helper inside the Windows `JoniBox Manager`.
* **Non-Destructive Playback Interruption:** Automatically pauses any active album, audiobook, or live web radio stream, plays a gentle chime and the announcement, and seamlessly resumes playback at the exact saved position afterward.
* **Parent Priority:** Wakes the sleeping 5" display, guarantees audible playback via a configurable minimum announcement volume, and works even when `BEDTIME` (`usage_limits`) is active.

### 14.2 Announcement Modes & Audio Pipeline (`announcement_manager.py`, `config_manager.py`)
* **Three Supported Announcement Modes:**
  1. **One-Tap Quick Presets (`Schnell-Buttons`):** Instant household messages with matching emoji and German text:
     * `🍽️ Essen ist fertig!`
     * `🦷 Zeit zum Zähneputzen!`
     * `🛏️ Gleich ist Schlafenszeit!`
     * `👋 Komm bitte kurz zu Mama & Papa!`
     * `🧥 Wir müssen los – bitte Schuhe anziehen!`
  2. **Custom Text-to-Speech (`Freitext-Vorlesen`):** Parents type any free-form German message (up to 200 characters, e.g., *„Oma und Opa sind da!“*), which is displayed on the 5" screen and read aloud.
  3. **Smartphone Voice Recording / Audio Upload (`Sprachaufnahme`):** Parents record or select a short voice clip (up to 30 seconds / 10 MB in `.wav`, `.mp3`, `.ogg`, `.webm`, or `.m4a` format, playable directly by `mpv` / `ffmpeg`) with an optional display caption (defaulting to *„🎙️ Sprachnachricht von Mama & Papa“*).
* **Chime & Offline TTS Pipeline (`jonibox/announcement_manager.py`):**
  * **Pure-Python Notification Gong (`chime.wav`):** Synthesizes a warm, pleasant two-tone sine-wave chime (e.g., `C5 -> G5` with soft envelope) in `/tmp/jonibox_announce/` using Python's standard `wave` + `math` modules—requiring zero external audio assets.
  * **Offline German TTS:** Invokes `espeak-ng -v de` (or `pico2wave -l de-DE` when available) to render a local `.wav` file into `/tmp/jonibox_announce/`. If no TTS binary is installed (e.g., on a Windows development PC or minimal image), gracefully falls back to playing the notification chime while still displaying the fullscreen visual text banner.
* **Configuration Schema Extension (`config.json`):**

```json
{
  "announcement": {
    "enabled": true,
    "min_volume": 60,
    "chime_enabled": true,
    "display_hold_seconds": 6
  }
}
```

### 14.3 Playback Interruption, Volume Boost & Auto-Resume Lifecycle (`state_machine.py`, `audio_engine.py`)
1. **Snapshot Interrupted State:** When `state_machine.trigger_announcement(...)` is called:
   * If an album or audiobook is currently loaded, records `was_playing`, `current_album`, `saved_track_index`, and the exact `time_pos` (and persists audiobook progress if applicable).
   * If a live web radio tile is loaded, records `was_playing`, `current_album`, and `radio_station_index`.
   * Records the child's current virtual volume (`previous_virtual_volume = self.volume_val`).
2. **Wake Display & Boost Volume:**
   * Calls `display_manager.notify_activity()` to wake the 5" screen immediately.
   * Sets temporary announcement virtual volume to `max(self.volume_val, config.announcement.min_volume)` (still respecting `volume.max_hardware_limit` for hardware speaker protection).
3. **Play Chime + Announcement Audio:**
   * Loads the generated `[chime_path, speech_or_voice_path]` playlist into `AudioEngine` via `mpv` IPC (`load_album_files(...)`).
   * Bypasses `is_bedtime()` restrictions so parents can always send announcements during evening/morning lock windows.
4. **Completion, Display Hold & Automatic Resume:**
   * `StateMachine.update()` monitors `mpv` playback completion (`eof_reached` / `idle_active`) while `announcement_active` is true.
   * Once audio finishes, keeps the visual banner visible until `display_hold_seconds` has elapsed (or until the child taps **`✓ Verstanden`** or a parent sends `POST /api/announce/dismiss`).
   * Restores `self.volume_val = previous_virtual_volume` on `AudioEngine`.
   * If `was_playing` was `True` (and `resume_playback` is `True` and `tag_present` is still `True` and not `is_bedtime()`):
     * **Albums & Audiobooks:** Reloads `current_album.tracks` at `(saved_track_index, saved_time_pos)` so playback continues seamlessly from the exact second it was interrupted.
     * **Web Radio:** Reconnects the active radio station via `_start_radio_station(radio_station_index)`.

### 14.4 Kid-Friendly Fullscreen Display Banner (`announcement_overlay.py`, `renderer.py`)
* **Global Top-Level Overlay:** `UIRenderer` renders `AnnouncementOverlay` on top of whichever screen mode is currently active (`IDLE`, `PLAYING`, `TAG_REMOVED_GRACE`, `BEDTIME`, `UNKNOWN_TAG`, `ERROR`) whenever `state_machine.is_announcement_active()` is `True`.
* **800×480 Visual Layout:**
  * Warm, high-contrast card filling the 800×480 screen with a glowing accent border.
  * Header badge: **`📢 Durchsage von Mama & Papa`**.
  * Central hero area: Large emoji/icon (e.g., `🍽️`, `🦷`, `🛏️`, `🎙️`) and auto-wrapped, high-legibility German message text (`huge` / `title` font).
  * Footer area: Shows **`🔊 Durchsage läuft …`** while audio is playing, and a large **`✓ Verstanden`** touch button (≥ 60×60 px) to dismiss the overlay early and immediately trigger auto-resume.

### 14.5 Pi REST API & Zero-Install Smartphone Web-App (`jonibox/api/routes/announce.py`)
* **`GET /announce` (Public HTML Entry Point):**
  * Serves a self-contained, responsive mobile HTML5/CSS/JS Web-App (dark child-friendly theme, large touch buttons).
  * The HTML page itself is served without requiring a custom HTTP header so any smartphone browser can open `http://jonibox.local:8080/announce` (or `http://<pi-ip>:8080/announce?token=<api_token>`) directly; the page JavaScript reads `?token=` on first visit, persists it in `localStorage`, and attaches `X-API-Token` to all `/api/announce/*` requests.
  * **Voice Recording over HTTP & HTTPS:** Combines in-browser `MediaRecorder` (when available) with a mobile-native `<input type="file" accept="audio/*" capture>` fallback so voice recording works reliably on iOS Safari and Android Chrome even over plain local `http://`.
* **`GET /api/announce/presets`:** Returns the list of curated German quick-announcement presets (`id`, `icon`, `text`, `label`).
* **`POST /api/announce/tts`:** Triggers a preset or custom text announcement:

```json
{
  "text": "Essen ist fertig!",
  "icon": "🍽️",
  "resume_playback": true
}
```

* **`POST /api/announce/audio`:** `multipart/form-data` endpoint accepting an uploaded audio clip (`file`), optional `text` caption, `icon`, and `resume_playback` flag.
* **`POST /api/announce/dismiss`:** Immediately stops/dismisses an active announcement and triggers playback restoration.
* **`GET /api/status` Extension:** Includes `"announcement": {"active": false, "text": "", "icon": "", "phase": null}` so both the smartphone Web-App and `JoniBox Manager` show live feedback while an announcement is playing.

### 14.6 Windows Companion App (`JoniBox Manager`) Integration
* **Live Status Dashboard (`status_dashboard.py`):**
  * Adds a **`📢 Durchsage senden`** section with one-click preset buttons, a custom text entry + **`📢 Vorlesen`** button, and a **`📱 Smartphone-App`** button displaying the direct mobile URL (`http://<pi-ip>:8080/announce`) and QR code for instant phone pairing.
* **Settings View (`settings_view.py`):**
  * Adds controls for **`"Durchsagen erlauben"`** (`announcement.enabled`), **`"Mindest-Lautstärke für Durchsagen (%)"`** (`announcement.min_volume`), **`"Gong vor Durchsage abspielen"`** (`announcement.chime_enabled`), and **`"Anzeigedauer nach Durchsage (s)"`** (`announcement.display_hold_seconds`).

---

## 15. Feature Extension Specification: Dynamic Cover Colors (Ambient UI)

### 15.1 Overview & Design Goals
Dynamic Cover Colors (*Ambient UI*) give the 5-inch 800×480 IPS display a polished, modern consumer-appliance aesthetic by adapting the `PlayerScreen` background gradient and subtle highlight accents to each album or radio station cover.

* **Strict Readability First:** Every derived background color is clamped in lightness so white/light-gray typography, progress bars, and touch buttons always retain high contrast ($\ge 7:1$ contrast ratio against primary text).
* **Zero New Pi Dependencies:** Implemented purely with `pygame` + Python's standard `colorsys` module (no Pillow, NumPy, or ColorThief dependency required on the Raspberry Pi).
* **Steady 30 FPS on Raspberry Pi 3B:** Color extraction and 800×480 gradient rendering run **once per cover change**, never per frame.

### 15.2 Color Extraction & Contrast Algorithm (`jonibox/ui/ambient_theme.py`)
* **`AmbientPalette` Dataclass:**
  * `bg_top: tuple[int, int, int]` — Upper gradient color (deep, desaturated cover tone).
  * `bg_bottom: tuple[int, int, int]` — Lower gradient color (even darker anchor tone for grounded bottom controls).
  * `card_tint: tuple[int, int, int]` — Subtle surface tint for `TrackListOverlay` header and status pills.
  * `accent_color: tuple[int, int, int]` — Harmonious, higher-saturation accent for active progress bar fill and subtle borders.
  * `cover_glow: tuple[int, int, int]` — Soft outer halo behind `COVER_BOX`.
* **Sampling & Scoring Pipeline (`extract_ambient_palette(surface)`):**
  1. Downscale the loaded cover `pygame.Surface` to `24×24` (`576` pixels) via `pygame.transform.smoothscale()`.
  2. Convert pixels to HSV (`colorsys.rgb_to_hsv`) and ignore near-black (`V < 0.12`), near-white (`V > 0.94, S < 0.15`), and washed-out gray (`S < 0.12`) pixels when saturated colors are available.
  3. Bucket hues into 12 histogram bins (30° each) weighted by `saturation * (0.4 + 0.6 * value)` so vivid cover motifs win over neutral borders.
  4. **Monochrome / Grayscale Fallback:** If no pixel meets minimum saturation, fall back cleanly to the standard dark slate palette (`bg_top = (18, 24, 34)`, `bg_bottom = (12, 15, 20)`, `accent_color = (74, 144, 226)`).
  5. **Luminance Clamping:** Clamp background HSV value to `bg_top` `V ∈ [0.10, 0.18]` and `bg_bottom` `V ∈ [0.06, 0.11]`, capping saturation at `0.55` so neon covers never overwhelm the screen. Clamp `accent_color` to `V ∈ [0.55, 0.85]` and `S ∈ [0.45, 0.85]` for crisp readability.

### 15.3 Caching, Rendering & Crossfade (`player_screen.py`, `renderer.py`, `track_list_overlay.py`)
* **Surface Caching:** `AmbientThemeCache` keys pre-rendered `800×480` vertical gradient `pygame.Surface` objects by `(cover_path, file_mtime)` (single `screen.blit(bg_surface, (0, 0))` per frame).
* **Smooth Cover Transitions:** When switching tiles, `PlayerScreen` blends from the previous cached gradient surface to the new one over **~350 ms** (`alpha` interpolation), avoiding jarring color snaps.
* **Subtle Cover Glow & Overlay Synergy:** Renders a soft 2-layer rounded border/glow behind `COVER_BOX` (`Rect(30, 40, 340, 340)`) using `cover_glow`, tints the `ProgressBar` active segment with `accent_color`, and passes `card_tint` / `accent_color` into `TrackListOverlay`'s header bar.
* **Non-Player Screens:** `IDLE`, `BEDTIME`, `UNKNOWN_TAG`, `ERROR`, and `AnnouncementOverlay` continue using their dedicated high-contrast palettes unchanged.

### 15.4 Configuration (`config.json`)
* Extend `display` in `config.json` and `DisplayConfig` (`config_manager.py`):
  ```json
  {
    "display": {
      "idle_timeout_seconds": 300,
      "sleep_mode_enabled": true,
      "day_mascot_start": "08:00",
      "day_mascot_end": "17:00",
      "ambient_ui_enabled": true
    }
  }
  ```
* Toggleable from both `JoniBox Manager` (`settings_view.py` — *„Dynamische Cover-Farben (Ambient UI)“*) and the Mobile Web-App (`⚙️ Mehr`).

---

## 16. Feature Extension Specification: Mobile Parent PWA, Trusted Local HTTPS & Alarm Clock (Weckerfunktion)

### 16.1 Unified Mobile Parent Web-App (`GET /`) & Extensible Navigation Shell
To turn the JoniBox into a smartphone-friendly family hub without requiring a PC, Milestone 9's temporary `jonibox/api/announce_webapp.py` is cleanly replaced (no legacy `/announce` route or redirect debt) by a modular **Mobile Parent Web-App** hosted directly at root `/` (`http://jonibox:8080/` and `https://jonibox/`).

```text
┌─────────────────────────────────────────────┐
│ 🎵 JoniBox  ● Verbunden   [▶ Die drei ??? ] │  ← Persistent Mini-Player Bar
├─────────────────────────────────────────────┤
│                                             │
│   Active View Container (scrollable)        │
│   - 🏠 Start: Live player, vol, bedtime     │
│   - 📢 Durchsage: Presets, TTS, Voice Rec   │
│   - ⏰ Wecker: Schedules, Snooze, Test      │
│   - 📚 Bibliothek: Search, Quick-Edit, NFC  │
│   - ⚙️ Mehr: Settings, Backup, Setup        │
│                                             │
├─────────────────────────────────────────────┤
│  🏠 Start │ 📢 Durchs. │ ⏰ Wecker │ 📚 Bib. │ ⚙️ Mehr │  ← Bottom Nav Bar
└─────────────────────────────────────────────┘
```

* **Clean Root Entry Point & QR Update:**
  * `GET /` serves the unified Mobile Parent PWA built into `jonibox/web/index.html`.
  * `JoniBox Manager`'s QR/URL modal (`SmartphoneQrModal.tsx`) points directly to `https://jonibox/` (or `http://<pi-ip>:8080/`).
* **Compiled React + Mantine Frontend Architecture (`pwa/` -> `jonibox/web/`):**
  * Authored in `pwa/` using **React (`^19.2.0`) + TypeScript (`^5.9.0`) + Mantine UI v9** (`@mantine/core`, `@mantine/hooks`, `@mantine/modals`, `@mantine/notifications`, `lucide-react`) + **TanStack Query** and compiled via Vite (`npm run build`) directly into `jonibox/web/` — **no Node.js, npm, or bundler is required on the Raspberry Pi itself**.
  * `deploy.ps1` runs Step 1/5 (`cd pwa && npm run build`, pass `-SkipWebBuild` to skip) automatically before packaging `jonibox/` and uploading to the Pi.
  * Modular typed client & views under `pwa/src/`: `api.ts`, `types.ts`, `theme.ts`, `App.tsx`, and views (`HomeView.tsx`, `AnnounceView.tsx`, `AlarmsView.tsx`, `LibraryView.tsx`, `SettingsView.tsx`), served statically by FastAPI (`jonibox/api/server.py`).
* **Token Handling (`?token=...`):**
  * Visiting `https://jonibox/?token=<api_token>` (or scanning the QR code shown in `JoniBox Manager`) stores the token in `localStorage`, strips it from the browser URL via `history.replaceState`, and attaches `X-API-Token` to every `/api/*` `fetch()` call.

### 16.2 Progressive Web App (PWA) Architecture
* **`GET /manifest.webmanifest`:**
  * `name`: `"JoniBox Eltern-App"`, `short_name`: `"JoniBox"`, `start_url`: `"/"`, `scope`: `"/"`, `display`: `"standalone"`, `background_color`: `"#10141a"`, `theme_color`: `"#1a2332"`, plus `192×192` and `512×512` PNG app icons (including `maskable` variant).
* **Service Worker (`GET /sw.js`, `pwa/public/sw.js` -> `jonibox-pwa-v5`, root scope `/`):**
  * **Root Shell & Manifest (`Network-First`):** Handles `navigate` requests, `/`, and `/manifest.webmanifest` network-first (falling back to cache when offline) so updated Vite index/asset hashes take effect immediately after `.\deploy.ps1` without being masked by stale cached HTML.
  * **Hashed Assets & Icons (`Cache-First` + background revalidation):** Serves `/web/assets/*` and `/web/icons/*` from cache with background updates for instant cold-starts when pinned to iOS/Android Home Screens.
  * **API & Onboarding Endpoints (Bypassed):** `/api/*` and `/setup*` always bypass Service Worker caching so live playback telemetry, mutations, and certificate onboarding are never stale.
  * **Offline Fallback:** Displays a clear German notice (*„JoniBox ist gerade nicht erreichbar – bist du im Heim-WLAN?“*) with a retry button when outside the home network.
* **HTTPS Feature Unlocks:** Serving the PWA over trusted HTTPS unlocks native `navigator.mediaDevices.getUserMedia` + `MediaRecorder` directly in iOS Safari and Android Chrome (for voice announcements) **as well as** Android Chrome **Web NFC (`NDEFReader`)** for direct smartphone NFC tile tagging (Section 17.1).

### 16.3 Trusted Local HTTPS Strategy (Eliminating Browser "Unsicher" Warnings)
Modern mobile browsers (iOS Safari, Android Chrome) **refuse** to install a PWA, register a Service Worker, or allow microphone access (`MediaRecorder`) over insecure `http://` (outside `localhost`) or untrusted self-signed certificates. Public CAs like Let's Encrypt HTTP-01 cannot issue certificates for `.local` hostnames or private LAN IPs (`192.168.x.x`).

#### Primary Recommended Blueprint: Dedicated JoniBox Local Root CA + Caddy Reverse Proxy
This works **100% offline in any home LAN**, requires no external domain, and produces zero browser warnings once installed on each parent phone:

1. **Dedicated Local Root CA & Automated Leaf Renewal (`scripts/setup_https.sh`):**
   * Generates a **JoniBox Local Root CA** (`jonibox-rootCA.crt`, ECDSA P-256, 10-year validity, stored in `/etc/jonibox/certs/rootCA.key` with `0600` permissions — private key **never** downloadable).
   * Issues a leaf certificate (`jonibox.crt` / `jonibox.key`) with strict modern browser compliance (**397-day validity** $\le 398$ days required by Apple iOS/macOS, `keyUsage = digitalSignature, keyEncipherment`, `extendedKeyUsage = serverAuth`) and full **Subject Alternative Names (SANs)**:
     * `DNS:jonibox`
     * `DNS:jonibox.local`
     * `IP:<static-pi-lan-ip>` (detected or configured during setup)
   * Note: Prefer `mkcert` or a clean idempotent `openssl` script + a monthly `systemd` timer (`jonibox-cert-renew.timer`) that automatically renews the leaf certificate before expiry (and re-runs if the Pi's LAN IP changes).
2. **Reverse Proxy Architecture (Port `443` → FastAPI `127.0.0.1:8080`):**
   * **Caddy** (recommended; single lightweight static binary on ARM/Bookworm, or `nginx` as alternative) terminates TLS on port `443` (`https://jonibox/` and `https://jonibox.local/`) and proxies traffic cleanly to Uvicorn on `8080`.
   * Port `80` serves a lightweight redirect to `https://jonibox/` (except `/setup` and `/setup/ca.crt`, which remain reachable over HTTP `80` / `8080` so a new phone can download the Root CA certificate before trusting HTTPS).
   * FastAPI continues listening on `:8080` (or via Caddy) so existing `JoniBox Manager` LAN discovery continues working seamlessly, while `LocalNetworkTransport` gains optional `use_https` + custom CA trust bundle support.
3. **One-Time Parent Onboarding (`GET /setup` & `GET /setup/ca.crt`):**
   * Opening `http://jonibox:8080/setup` (or scanning the QR code from `JoniBox Manager`) serves a German step-by-step wizard with a one-tap **`📜 JoniBox Zertifikat laden (.crt)`** download button and platform instructions:
     * **iOS / iPadOS:** Tip *„Zulassen“* → *Einstellungen → Allgemein → VPN & Geräteverwaltung → JoniBox Root CA installieren* → *Einstellungen → Allgemein → Info → Zertifikatsvertrauenseinstellungen → Vollständiges Vertrauen aktivieren*.
     * **Android:** *Einstellungen → Sicherheit → Verschlüsselung & Anmeldedaten → Zertifikat installieren → CA-Zertifikat* → `jonibox-rootCA.crt` wählen.
     * **Windows:** Doppelklick auf `jonibox-rootCA.crt` → *Zertifikat installieren → Lokaler Computer → Vertrauenswürdige Stammzertifizierungsstellen* (optional automatisiert via `JoniBox Manager`).
   * Once trusted, `https://jonibox/` shows a clean lock icon with zero warnings and enables **"Zum Home-Bildschirm hinzufügen"** / PWA install.

#### Alternative Blueprint: Let's Encrypt DNS-01 (Zero Client CA Setup)
For advanced home networks where parents already own a domain and run local DNS (e.g., Fritz!Box DNS rebind / Pi-hole / AdGuard Home):
* Configure a subdomain such as `jonibox.meinedomain.de` pointing **exclusively** to the Pi's private LAN IP (`192.168.x.x`) — **no router port forwarding required**.
* Caddy obtains and auto-renews a publicly trusted Let's Encrypt certificate via the **DNS-01 challenge** (Cloudflare, Hetzner, Route53, etc.).
* **Benefit:** Zero certificate installation on any smartphone or PC; **Trade-off:** Requires owning a domain and DNS API token, so the Local Root CA remains the default zero-cost blueprint.

### 16.4 Alarm Clock Data Model, Local `Alarms/` Directory & Persistence (`jonibox/alarm_manager.py`, `/home/jonibox/alarms.json`)
To keep the alarm clock simple, deterministic, and 100% independent of WiFi or library albums, alarm ringtones are restricted exclusively to local `.mp3` files stored in a dedicated `Alarms/` directory at the repository root (deployed automatically to `/home/jonibox/Alarms/` via `deploy.ps1`).

* **Curated `Alarms/` Directory & Sound Discovery:**
  * Parents drop a small collection of `.mp3` ringtones into `Alarms/` (e.g., `Alarms/vogelgezwitscher.mp3`, `Alarms/sanfter_gong.mp3`, `Alarms/guten_morgen.mp3`).
  * `deploy.ps1` packages `"Alarms"` alongside `jonibox/` and `assets/` so every deployment keeps `/home/jonibox/Alarms/` in sync on the Raspberry Pi.
  * `AlarmManager.list_available_sounds()` scans `/home/jonibox/Alarms/` (sorted alphabetically) for `.mp3` files and derives clean display labels from filenames while enforcing strict single-basename validation (no subdirectories or path traversal).
* **Multi-Alarm Data Model (`/home/jonibox/alarms.json`):**
  * Supports creating and managing an **arbitrary number (`X`) of independent alarms** stored atomically (`os.replace`) in `/home/jonibox/alarms.json`:

```json
{
  "version": 1,
  "alarms": [
    {
      "id": "schultag-wecker",
      "label": "Schultag",
      "enabled": true,
      "time": "06:45",
      "weekdays": [0, 1, 2, 3, 4],
      "sound": "vogelgezwitscher.mp3",
      "target_volume": 55,
      "fade_in_seconds": 30,
      "snooze_minutes": 5,
      "max_snooze_count": 3,
      "auto_stop_minutes": 15,
      "bypass_bedtime": true
    },
    {
      "id": "wochenende-wecker",
      "label": "Wochenende",
      "enabled": false,
      "time": "08:30",
      "weekdays": [5, 6],
      "sound": "sanfter_gong.mp3",
      "target_volume": 45,
      "fade_in_seconds": 45,
      "snooze_minutes": 10,
      "max_snooze_count": 2,
      "auto_stop_minutes": 15,
      "bypass_bedtime": true
    }
  ]
}
```

* **Smartphone-Style Repeat Semantics (`weekdays`):**
  * `0 = Monday .. 6 = Sunday`.
  * `weekdays: []` → **Einmalig** (fires once at the next matching `HH:MM` and automatically sets `enabled = false` afterward).
  * `weekdays: [0, 1, 2, 3, 4, 5, 6]` → **Täglich** (rings every day).
  * Any subset of `0..6` (e.g., `[0, 1, 2, 3, 4]` for *Mo–Fr*, `[2]` for *Jeden Mittwoch*) → **Wöchentlich** on the selected days.

### 16.5 Alarm Playback, Fade-In, Snooze & Safety Fallback (`state_machine.py`, `alarm_overlay.py`)
1. **Scheduler & De-duplication:** `StateMachine.update()` checks `AlarmManager.get_due_alarm(now)` once per second, tracking `(alarm_id, YYYY-MM-DD HH:MM)` so an alarm never fires twice within the same minute.
2. **Wakeup & Precedence:**
   * Wakes the sleeping display immediately via `display_manager.notify_activity()`.
   * Bypasses `BEDTIME` lock when `bypass_bedtime == true` (default `true` so a `06:45` alarm still rings if `morning_start` is `07:00`).
   * Interrupts any currently active playback cleanly; if an announcement is actively playing, defers alarm audio by a few seconds until the announcement finishes.
3. **Looped MP3 Playback, Gentle Fade-In & Hardware Cap:**
   * Loads `/home/jonibox/Alarms/<sound>` into `mpv` with `loop-file=inf` (reset back to `"no"` once the alarm stops) so short ringtone clips play continuously until dismissed or snoozed.
   * Starts playback at `5%` virtual volume and interpolates linearly up to `target_volume` over `fade_in_seconds` (`0–120 s`), always respecting `volume.max_hardware_limit`.
4. **Missing-File Chime Fallback:**
   * Because alarm sounds are strictly local `.mp3` files in `Alarms/`, there is zero network or library-album failure surface; only if `Alarms/` is empty or the configured `.mp3` file is missing on disk does `StateMachine` fall back automatically to the built-in pure-Python notification chime so an alarm never fails silently.
5. **Fullscreen `AlarmOverlay` (`jonibox/ui/widgets/alarm_overlay.py`):**
   * Top-level 800×480 overlay featuring a warm sunrise backdrop, large digital clock (`06:45`), alarm label + icon (`⏰ Schultag`), snooze badge when snoozed (`💤 Schlummern (1/3) – klingelt um 06:50`), and two oversized touch buttons ($\ge 80\text{ px}$ height):
     * **`☀️ Aufstehen / Aus`:** Stops alarm playback immediately and transitions cleanly back to `IDLE` (or `BEDTIME` if still outside usage hours).
     * **`💤 Noch X Min`:** Pauses alarm audio, schedules `snooze_until = now + snooze_minutes * 60`, increments `snooze_count`, and hides/minimizes when `snooze_count >= max_snooze_count`.
   * **Safety Auto-Stop:** If unanswered for `auto_stop_minutes`, stops audio automatically to avoid endless ringing when the room is empty.

### 16.6 Alarm REST API Endpoints (`/api/alarms`), Status Telemetry & Smartphone Alarm UX

| Method | Endpoint | Description |
|---|---|---|
| `GET` | `/api/alarms` | List all configured alarms and current ringing/snoozed runtime state |
| `GET` | `/api/alarms/sounds` | List available local `.mp3` alarm sounds from `Alarms/` with display labels |
| `POST` | `/api/alarms` | Create a new alarm (validated `HH:MM`, weekdays, local `sound`, volume `5..100`) |
| `PUT` | `/api/alarms/{id}` | Update an existing alarm |
| `DELETE` | `/api/alarms/{id}` | Delete an alarm |
| `POST` | `/api/alarms/{id}/toggle` | Quick enable/disable switch (`enabled: true/false`) |
| `POST` | `/api/alarms/{id}/test` | Trigger a short live test ring on the JoniBox |
| `POST` | `/api/alarms/snooze` | Remotely snooze an actively ringing alarm |
| `POST` | `/api/alarms/dismiss` | Remotely stop an actively ringing or snoozed alarm |

* **Smartphone-Style `⏰ Wecker` Tab UX (PWA):**
  * Clean list of all `X` configured alarms showing large `HH:MM` time, optional label, human-readable repeat summary (*„Einmalig“*, *„Täglich“*, *„Mo–Fr“*, *„Sa, So“*, or *„Mi“*), selected `.mp3` sound name, and an instant On/Off toggle switch—mirroring native iOS/Android clock apps.
  * **`+ Neuer Wecker`** button opens a compact editor with native time picker (`<input type="time">`), quick repeat presets (*„Einmalig“*, *„Täglich“*, *„Mo–Fr“*, *„Wochenende“*) plus individual `Mo Di Mi Do Fr Sa So` pills, `Alarms/` sound selector + **`▶ Anhören`** test trigger, and sliders for volume, fade-in, and snooze minutes.
* **`GET /api/status` Extension:** Adds `"alarm": {"state": "idle" | "ringing" | "snoozed", "active_alarm_id": null, "label": "", "snooze_count": 0, "snooze_until": null, "next_alarm": {"id": "...", "label": "...", "time": "06:45", "in_seconds": 31200} | null}`.
* **`JoniBox Manager` Integration:** Displays the next scheduled alarm in `status_dashboard.py` and provides an alarm overview/editor alongside the primary smartphone `⏰ Wecker` tab.

---

## 17. Feature Extension Specification: Library Editor & Smartphone PWA NFC Tagging

### 17.1 Seamless "PC Upload → Smartphone NFC Tagging" Workflow
Parents often prepare or download multiple albums in `JoniBox Manager` on their PC before physically crafting or labeling the resin NFC tiles. To eliminate walking back and forth with blank tiles between the PC and the child's room, albums can be uploaded **without an NFC tag (`tag_id: ""`)** and tagged afterward directly from the Smartphone PWA.

```text
┌───────────────────────────┐     1. Upload without tag_id     ┌───────────────────────────┐
│   JoniBox Manager (PC)    │ ───────────────────────────────► │  JoniBox (Raspberry Pi)   │
│ Spotify / MP3 / Webradio  │   album.json ("tag_id": "")      │ Stored as unassigned      │
└───────────────────────────┘                                  │ (assigned: false)         │
                                                               └─────────────▲─────────────┘
                                                                             │ 3. PATCH /api/library/{id}
┌───────────────────────────┐     2. Scan physical tile                      │    tag_id: "04:A2:3B:5C:..."
│   Smartphone PWA (HTTPS)  │ ◄───────────────────────────────  [NFC Tile] ──┘
│ • Android: Web NFC Reader │   (or tap tile on JoniBox for iOS fallback)
│ • iOS: Live Box-Tap Poll  │
└───────────────────────────┘
```

1. **Tag-Free Upload (`JoniBox Manager` & `POST /api/library/upload`):**
   * `tag_id` becomes optional during upload/deploy. If omitted or empty, `album.json` is written with `"tag_id": ""` and the folder is indexed on the Raspberry Pi as an unassigned album (`assigned: false`) without being reachable via RFID playback yet.
2. **Smartphone PWA Discovery (`📚 Bibliothek`):**
   * Displays a dedicated **`⚠️ Noch ohne Kachel (X)`** filter chip and banner badge listing newly uploaded albums waiting for a physical tile.
3. **Platform-Adaptive NFC Scanning (`📡 Kachel zuweisen`):**
   * **Android Chrome (HTTPS PWA — Primary):** Checks `if ("NDEFReader" in window)` and offers a one-tap **`📱 Kachel ans Handy halten`** scan button. Holding the blank NTAG213/215 tile to the back of the smartphone reads `event.serialNumber` (e.g., `04:a2:3b:5c:12:34:56`) directly in the browser—no external app (like NFC Tools) and no touching the JoniBox hardware required.
   * **iOS Safari & Universal Fallback:** Because Apple WebKit/iOS Safari does not expose the Web NFC API (`NDEFReader`), the PWA automatically displays **`⚡ Kachel auf JoniBox legen`** (live-polling `GET /api/status/last-unknown-tag` every 800 ms while the modal is open, capturing the UID the moment the child/parent places the tile onto the JoniBox) alongside a manual hex/decimal input field.
4. **Shared Backend Normalization (`jonibox/nfc_utils.py`):**
   * `normalize_tag_id()` is extracted from `jonibox_manager/spotify_importer.py` into a shared `jonibox/nfc_utils.py` module imported by both the Pi backend and `JoniBox Manager`.
   * Both Web NFC serials (`04:a2:3b:5c:12:34:56`) and direct `SimpleMFRC522` decimal IDs are normalized deterministically into the exact integer UID format produced by the Pi's RC522 reader (`SimpleMFRC522`).

### 17.2 Responsibility Split: Mobile Web-App vs. Windows `JoniBox Manager`
Rather than making the Mobile Web-App read-only, JoniBox uses a **two-tier editor model**: quick everyday fixes and NFC tile tagging happen directly on the parent's phone, while heavy media/audio operations stay on the Windows desktop app.

| Capability | Mobile Web-App (`📚 Bibliothek`) | Windows `JoniBox Manager` | Rationale |
|---|---|---|---|
| Browse, search & filter (`Alle`, `⚠️ Ohne Kachel`, `🎵`/`📖`/`📻`) | ✅ Yes | ✅ Yes | Instant overview of unassigned uploads and existing tiles |
| Smartphone NFC Scan (`NDEFReader` on Android) + Box-Tap Poll | ✅ Yes | Box-Tap Poll only | Phones already have an integrated NFC reader |
| Edit `titel`, `interpret`, `audiobook` flag | ✅ Yes (Quick-Edit) | ✅ Yes | Fixing typos or toggling audiobook resume on the fly |
| Reassign NFC `tag_id` (e.g. lost tile replacement) | ✅ Yes | ✅ Yes | Parent holds new blank tile to phone or box and taps *Assign* |
| Replace cover image (`cover.jpg`) | ✅ Yes (Phone photo/gallery) | ✅ Yes (File picker / URL) | Quick photo of a CD cover or physical book |
| Reset audiobook progress (`track 0, 00:00`) | ✅ Yes | ✅ Yes | Child wants to re-listen to a finished audiobook from the beginning |
| Delete album / radio tile | ✅ Yes (with confirmation) | ✅ Yes (with confirmation) | Freeing SD card space or removing broken tiles |
| Edit individual track titles (`album.json["tracks"]`) | ❌ No | ✅ Yes | Too fiddly on a small phone screen |
| Edit multi-station radio URLs & run `▶ Stream testen` | ❌ No (Title/cover/tag only) | ✅ Yes | Stream validation & multi-station ordering belong on desktop |
| Spotify import, local MP3 folder import, offline staging | ❌ No | ✅ Yes | Requires `spotdl`, `ffmpeg`, `mutagen`, and local disk staging |
| Per-album playback statistics & reset | ❌ Summary only | ✅ Full dashboard + reset | Detailed analytics suited for larger desktop view |

### 17.3 Pi Core & REST API Extensions (`library_scanner.py`, `jonibox/api/routes/library.py`)
* **Dual-Index `LibraryScanner`:**
  * `LibraryScanner` maintains `_library: dict[str, Album]` (keyed by non-empty `tag_id` for O(1) RFID lookup) **and** `_albums_by_folder: dict[str, Album]` (keyed by folder name, containing **all** valid albums including unassigned `tag_id == ""` uploads).
  * `LibraryScanner.get_all_albums()` (or `get_library_entries()`) exposes all folders so unassigned albums appear in `GET /api/library` with `"assigned": false`, while never matching an empty RFID read during playback.
* **`POST /api/library/upload` Update:**
  * Accepts omitted or empty `tag_id` (`tag_id: ""`), writing a valid unassigned `album.json` and indexing it in `_albums_by_folder`.
* **`GET /api/library/{id}/cover`:**
  * Serves the album's `cover.jpg` directly over HTTP with `ETag` (based on file size + `mtime`) and `Cache-Control` headers so the Mobile Web-App and `JoniBox Manager` render cover thumbnails without SMB access. Returns `404` when no cover exists.
* **`PATCH /api/library/{id}`:**
  * Performs a partial, atomic update of `album.json` (`titel`, `interpret`, `audiobook`, `tag_id`, and optionally `tracks` / `stations` / `stream_url` when supplied by `JoniBox Manager`).
  * Runs `jonibox.nfc_utils.normalize_tag_id()` on `tag_id` so Android Web NFC serials and NFC Tools hex strings are converted consistently on the backend.
  * **Tag Collision Protection:** If a non-empty `tag_id` is already assigned to another album, returns `HTTP 409 Conflict` including the conflicting album's `id` and `titel`. Passing `"force_reassign": true` clears `tag_id` (`""`) on the previous owner before assigning the target album.
  * **State Preservation:** Preserves `saved_track_index`, `saved_time_pos`, and `statistics.json` intact across metadata edits, then triggers `library_scanner.scan()` immediately.
  * **Active Playback Guard:** If the edited album is currently playing and `tag_id` was changed or cleared, updates `current_album` metadata cleanly (or stops playback gracefully if its tag no longer matches).
* **`PUT /api/library/{id}/cover`:**
  * Accepts `multipart/form-data` image upload (`.jpg`, `.png`, `.webp`; max 10 MB), center-crops/resizes to a square `600×600` RGB `cover.jpg` (updating `mtime` so `PlayerScreen` and `AmbientThemeCache` invalidate automatically).
* **`POST /api/library/{id}/reset-progress`:**
  * Resets `saved_track_index = 0` and `saved_time_pos = 0.0` in `album.json` (and live `StateMachine` state if that album is currently loaded).

### 17.4 UX Specification (Mobile Web-App `📚 Bibliothek` & Windows Manager Editor)
* **Mobile Web-App (`📚 Bibliothek`):**
  * Top search bar + filter chips (**`Alle`**, **`⚠️ Ohne Kachel`**, **`🎵 Alben`**, **`📖 Hörbücher`**, **`📻 Radio`**).
  * Album cards showing `56×56` cover thumbnail (`/api/library/{id}/cover`), title, artist, type badge, NFC tag badge (or amber `⚠️ Keine Kachel` badge with a quick **`📡 Zuweisen`** button), and audiobook progress indicator.
  * Tapping a card opens a clean **„Kachel bearbeiten“** bottom sheet/drawer with editable fields, **`📱 Kachel ans Handy halten`** (when Web NFC is supported), **`⚡ Letzte gescannte Kachel übernehmen`** (live-polling fallback), **`📷 Cover ändern`**, **`↺ Hörbuch-Fortschritt zurücksetzen`**, and **`🗑️ Kachel löschen`** (with explicit confirmation prompt).
* **Windows `JoniBox Manager` (`spotify_importer_view.py` / Library List):**
  * Allows leaving `tag_id` empty during Spotify/local/radio deployment (*„Ohne Kachel hochladen (später per Handy zuweisen)“*).
  * Adds an **`✏️ Bearbeiten`** action button next to each deployed library row opening a modal editor supporting full metadata, track display-title editing, multi-station radio editing, cover swap, progress reset, and NFC tag reassignment.

---

## 18. Feature Extension Specification: Lean Local Metadata & State Backup & Restore

### 18.1 Design Goal & Scope
A mature JoniBox library easily grows to **5–25+ GB** of `.mp3`/`.m4a` audio files. Creating monolithic multi-GB ZIP backups on a Raspberry Pi 3B would stress RAM, wear out the SD card, and cause HTTP timeouts.

Milestone 13 intentionally stays lean and practical: it focuses strictly on **local Lightweight Metadata & State Snapshots** (**~2–15 MB**, **< 5 seconds**), backing up 100% of irreproducible configuration and library curation while excluding raw audio blobs:

* **Included in Snapshot:**
  * `config.json` (settings, volume limits, bedtime schedule, normalization settings)
  * `alarms.json` (all configured alarms)
  * Every `music/*/album.json` (NFC `tag_id` mappings, titles, artists, radio stream URLs, track titles, saved audiobook positions)
  * Every `music/*/statistics.json` (listening history & play counts)
  * Every `music/*/cover.jpg` and custom idle/bedtime mascot illustrations
  * `manifest.json` (inventory of all album folders and audio filenames with `size_bytes` and `mtime_epoch`)

### 18.2 Snapshot Archive Structure & Pi REST API (`/api/backup/*`)
* **Snapshot ZIP Layout (`jonibox-snapshot-YYYY-MM-DD_HHMM.zip`):**
  ```text
  jonibox-snapshot-2026-11-25_2130.zip
  ├── snapshot_meta.json         # Schema version, created_at, device_name, pi_hostname
  ├── config.json                # Sensitive secrets (api_token) redacted by default
  ├── alarms.json                # All configured alarms
  ├── manifest.json              # Inventory of all music folders & audio files (path, size, mtime)
  ├── mascots/                   # Custom day/evening/bedtime mascot JPGs if present
  └── library/
      └── <album_folder>/
          ├── album.json         # Tag ID, title, artist, radio stations, track metadata, audiobook pos
          ├── statistics.json    # Listening stats
          └── cover.jpg          # Album/station cover art
  ```
* **Pi REST Endpoints (`jonibox/api/routes/backup.py`):**
  * **`GET /api/backup/snapshot`:** Generates and streams the compact snapshot ZIP directly using Python `zipfile` (`ZIP_DEFLATED` on JSONs, `ZIP_STORED` on already-compressed JPEGs for minimal Pi CPU usage) without buffering the entire archive in RAM.
  * **`POST /api/backup/restore`:** Accepts a snapshot ZIP plus granular flags (`restore_config`, `restore_alarms`, `restore_library_metadata`, `restore_statistics`, `dry_run`).
    * When `dry_run=true`, returns a clean preview summary (matched albums on disk, radio tiles that can be restored immediately without audio files, albums whose audio folders are missing on disk, and config/alarm diffs).
    * Restores selected files atomically (`os.replace`) and triggers `library_scanner.scan()`.
* **Credential Safety Rule:** Exported `config.json` snapshots redact `network.api_token` by default (`include_secrets=false`) so snapshots can be stored safely on smartphones or local PC folders.

### 18.3 Parent Client UX (Mobile PWA & `JoniBox Manager`)
* **Mobile PWA (`⚙️ Mehr` tab):**
  * One-tap **`💾 Snapshot herunterladen`** button saving the `.zip` snapshot directly onto the parent's phone (iOS Files / Android Downloads).
  * **`♻️ Snapshot wiederherstellen`** upload picker running `dry_run=true` first to display a German confirmation summary before applying changes.
* **Windows `JoniBox Manager`:**
  * One-click **`💾 Backup-Snapshot speichern`** into a configurable local backup folder (with optional rolling retention, e.g., keep last `10` snapshots) and a simple **Restore Wizard** (`dry_run` preview + selective checkboxes).

### 18.4 Future Extensibility (Out of Scope for Milestone 13)
Full multi-GB audio backups and remote cloud/object-storage uploads (e.g., to a self-hosted **MinIO / S3** server) are **deliberately deferred** out of Milestone 13 to keep implementation lean. Because `manifest.json` already records `(relative_path, size_bytes, mtime_epoch)` for every track, an incremental media sync engine can later build directly on top of the same snapshot format without breaking changes.

---

## 19. Feature Extension Specification: Automatic Volume Normalization (ReplayGain / Loudnorm)

### 19.1 Overview & Design Goals
Audio sources on JoniBox vary drastically in mastered loudness: commercial Spotify pop tracks, quiet children's audiobooks, legacy local MP3s, and broadcast-compressed web radio stations can easily differ by **10–18 dB**. Automatic Volume Normalization prevents sudden volume jumps when the child switches NFC tiles.

* **Zero Audible Pumping on Audiobooks:** Spoken-word audiobooks contain natural pauses and quiet passages; aggressive dynamic range compression (`loudnorm` / `dynaudnorm`) must **never** be applied to local audiobooks or music albums.
* **Negligible Pi 3B CPU Overhead:** Local playback uses **`mpv`'s built-in ReplayGain metadata engine** (pure scalar gain adjustment, ~0% extra CPU).
* **Strict Hearing Protection:** All normalization gain operates upstream of `AudioEngine.virtual_to_real_volume(..., max_hardware_limit)` with anti-clipping enabled, so `max_hardware_limit` is never exceeded.

### 19.2 Hybrid Normalization Architecture

#### A. Local Albums & Audiobooks: Lossless ReplayGain 2.0 + Native `mpv` Playback
1. **Playback Engine (`jonibox/audio_engine.py`):**
   * Configures `mpv` both at startup and dynamically at runtime via IPC `set_property` (no `mpv` restart required when parents toggle settings):
     * `replaygain`: `"album"` (default — preserves intended quiet-vs-loud track dynamics inside an album/audiobook) or `"track"`, or `"no"` when disabled.
     * `replaygain-preamp`: Configurable offset in dB (default `0.0`).
     * `replaygain-fallback`: Safety gain applied to **untagged** local files (default `-3.0` dB so legacy loud MP3s without tags don't blast louder than ReplayGain-normalized `-18 LUFS` albums).
     * `replaygain-clip`: `"no"` (always prevents positive ReplayGain boost from digitally clipping peaks).
2. **Lossless Tagging on Import (`jonibox_manager/spotify_importer.py`):**
   * During both **Spotify imports** (`spotdl`) and **Local Directory imports**, `JoniBox Manager` runs an EBU R128 loudness pass (`ffmpeg -af ebur128` / `rsgain`) targeting **`-18.0 LUFS`** (ReplayGain 2.0 reference).
   * Writes standard ReplayGain 2.0 tags (`REPLAYGAIN_ALBUM_GAIN`, `REPLAYGAIN_ALBUM_PEAK`, `REPLAYGAIN_TRACK_GAIN`, `REPLAYGAIN_TRACK_PEAK`) directly into `.mp3` (ID3v2 `TXXX`), `.ogg`/`.flac` (Vorbis comments), and `.m4a` (MP4 freeform atoms) via `mutagen` — **zero audio re-encoding, zero quality loss**.
3. **Retroactive Batch Analysis (`JoniBox Manager`):**
   * Optional maintenance button (*„🔊 Bestehende Bibliothek normalisieren (ReplayGain)“*) scans already-deployed albums over SMB (`\\jonibox\Musik\`) and adds missing ReplayGain tags in-place without re-uploading files.

#### B. Live Web Radio Streams: Conservative Real-Time Leveling (`dynaudnorm`)
* Live internet radio streams carry no ReplayGain tags and are typically broadcast-mastered much louder than `-18 LUFS`.
* When `AudioEngine.load_stream()` starts a radio stream and `radio_leveling_enabled == true`:
  * Applies a lightweight single-pass `mpv` audio filter chain via IPC `set_property("af", ...)` combining a gentle attenuation offset (`radio_gain_db`, e.g., `-4.0 dB`) with conservative `dynaudnorm` smoothing (long frame window + slow gain changes so music and speech stay natural).
* **Clean Filter Reset:** Whenever `AudioEngine` switches back to local files (`load_album_files(...)`) or plays a parent announcement / alarm chime, `af` is explicitly reset to `""` so local albums/audiobooks stay 100% pure ReplayGain.

### 19.3 Configuration Schema (`config.json`)
Extend `config.json` and `ConfigManager` with an `audio_normalization` section:

```json
{
  "audio_normalization": {
    "enabled": true,
    "mode": "album",
    "target_lufs": -18.0,
    "preamp_db": 0.0,
    "untagged_fallback_db": -3.0,
    "radio_leveling_enabled": true,
    "radio_gain_db": -4.0,
    "prevent_clipping": true
  }
}
```

### 19.4 UI Controls & Verification
* **Settings Controls (`JoniBox Manager` `settings_view.py` & Mobile PWA `⚙️ Mehr`):**
  * Toggle: **`"Automatische Lautstärke-Anpassung (ReplayGain)"`** (`audio_normalization.enabled`)
  * Mode selector: **`"Album-Lautstärke erhalten"`** (`album`) vs. **`"Jeder Titel gleich laut"`** (`track`)
  * Toggle: **`"Webradio-Lautstärke angleichen"`** (`audio_normalization.radio_leveling_enabled`)
* **Automated Tests (`tests/test_audio_normalization.py`):**
  * Verify `AudioEngine` sends exact `replaygain*` IPC properties on startup/settings update, applies `af` leveling on `load_stream()`, clears `af` on `load_album_files()`, and preserves `max_hardware_limit` clamping.
  * Verify `spotify_importer.py` writes valid ReplayGain 2.0 tags and computes correct gain offsets relative to `-18.0 LUFS`.

---

## 20. Feature Extension Specification: Natural Announcement Voice (Piper TTS)

### 20.1 Overview & Design Goals
Milestone 9 established the parent announcement pipeline using `espeak-ng` / `pico2wave`. While reliable, robotic formant speech lacks warmth for everyday family communication.

* **Natural 100%-Offline German Voice:** Integrate **Piper TTS** (fast, lightweight neural VITS ONNX inference running locally on the Raspberry Pi 3B ARM CPU) for clear, friendly German speech without cloud APIs or latency.

### 20.2 Piper TTS Pipeline, Preset Caching & Fallback Chain (`jonibox/announcement_manager.py`)
* **TTS Engine Priority Chain (`tts_engine == "auto"`):**
  1. **`piper`** (preferred when binary + `.onnx` model exist)
  2. **`pico2wave`** (`-l de-DE`)
  3. **`espeak-ng`** (`-v de`)
  4. **Chime-only visual fallback** (plays notification gong while displaying the fullscreen text banner)
* **Raspberry Pi 3B Voice Models (`/home/jonibox/assets/piper/`):**
  * Recommended German models: `de_DE-thorsten-medium.onnx` (balanced naturalness & speed) or `de_DE-kerstin-low.onnx` (ultra-fast synthesis on RPi 3B).
  * Large `.onnx` / `.onnx.json` model files live under `/home/jonibox/assets/piper/` and are installed via `scripts/setup_piper.sh` / documented in `INSTALL.md` (excluded from the git repository to keep it lean).
* **Subprocess Execution:**
  * Invokes `piper --model <onnx_path> --length_scale <scale> --output_file <wav_path>` passing UTF-8 text via `stdin` with a bounded `12 s` timeout, falling back transparently down the priority chain if `piper` fails or times out.
* **Preset WAV Cache (`/tmp/jonibox_announce/cache/`):**
  * Curated quick-announcement presets (`DEFAULT_ANNOUNCEMENT_PRESETS`) are synthesized once and cached keyed by `(backend, voice_model, length_scale, preset_id, text)` so repeated household announcements (*„Essen ist fertig!“*, *„Zeit zum Zähneputzen!“*) start playing in `< 50 ms`.

### 20.3 Configuration Schema Extension (`config.json`)
Extend the `announcement` section in `config.json` and `AnnouncementConfig` (`config_manager.py`):

```json
{
  "announcement": {
    "enabled": true,
    "min_volume": 60,
    "chime_enabled": true,
    "display_hold_seconds": 6,
    "tts_engine": "auto",
    "piper_model": "/home/jonibox/assets/piper/de_DE-thorsten-medium.onnx",
    "piper_length_scale": 1.0
  }
}
```

### 20.4 REST API & Settings UI Integration
* **`POST /api/announce/tts`:** Reads `announcement.tts_engine`, `announcement.piper_model`, and `announcement.piper_length_scale` from `config_manager` and returns `"tts_backend"` (`"piper" | "pico2wave" | "espeak-ng" | "chime_only"`).
* **`GET /api/announce/presets`:** Returns the preset catalog alongside `"tts"` diagnostics (`configured_engine`, `active_backend`, `available_backends`, `piper_binary_found`, `piper_model_path`, `piper_model_found`).
* **Mobile PWA (`⚙️ Mehr`) & `JoniBox Manager` (`settings_view.py`):** Expose German controls for selecting `tts_engine` and adjusting `piper_length_scale`.

---

## 21. Feature Extension Specification: Kid Quick-Reply Buttons & Live Reply Feedback [PLANNED — Milestone 16]

### 21.1 Overview & Design Goals
* **Lightweight Two-Way Family Intercom (No Microphone Required):** Add oversized, kid-friendly quick-reply buttons on `AnnouncementOverlay` so the child can answer with one tap—and parents see the reply live on their smartphone or PC.

### 21.2 Kid Quick-Reply Buttons on `AnnouncementOverlay` (`announcement_overlay.py`, `state_machine.py`)
* **3 Oversized Touch Buttons Across Bottom Row (`CARD_RECT = Rect(24, 20, 752, 440)`):**
  * Each button measures `~224×68 px` (exceeding the `60×60 px` kid-friendly touch minimum) with clear emoji + German label:
    1. **`👍 Komme gleich!`** (`id: "coming"`, green accent)
    2. **`⏳ Noch 5 Min!`** (`id: "five_more_min"`, amber accent)
    3. **`✓ Okay!`** (`id: "ok"`, blue/neutral accent)
* **Configurable Fallback:** When `announcement.quick_replies_enabled == false`, `AnnouncementOverlay` renders the original single **`✓ Verstanden`** button unchanged.
* **Reply Lifecycle (`StateMachine.reply_to_announcement(reply_id)`):**
  * Records `(announcement_id, reply_id, icon, label, replied_at)` on the active/last announcement entry.
  * Displays a brief visual confirmation (`„✓ Antwort gesendet!“`), stops announcement audio cleanly, restores the child's previous virtual volume, and triggers automatic playback resumption of the interrupted album, audiobook, or radio stream.

### 21.3 Planned Configuration Schema Extension (`config.json`)
```json
{
  "announcement": {
    "quick_replies_enabled": true
  }
}
```

### 21.4 REST API & Live Parent Feedback (Smartphone PWA & `JoniBox Manager`)
* **Announcement IDs:** `POST /api/announce/tts` and `POST /api/announce/audio` return a unique `announcement_id` (e.g., `"ann_20261125_234500_a1b2"`).
* **`GET /api/status` Extension:**
  * Extends `"announcement"` with `"id"` and adds `"last_announcement"`:
    ```json
    {
      "last_announcement": {
        "id": "ann_20261125_234500_a1b2",
        "text": "Essen ist fertig!",
        "icon": "🍽️",
        "sent_at": "2026-11-25T23:45:00",
        "dismissed_by": "child",
        "reply": {
          "id": "coming",
          "icon": "👍",
          "label": "Komme gleich!",
          "replied_at": "2026-11-25T23:45:08"
        }
      }
    }
    ```
  * `"dismissed_by"` values: `"child"` (quick-reply or dismiss tap), `"parent"` (`POST /api/announce/dismiss`), or `"timeout"` (`display_hold_seconds` elapsed).
* **`GET /api/announce/history`:** Returns the last `5` announcements and any child replies from an in-memory ring buffer (zero extra SD card writes).
* **Live Parent UI Feedback:**
  * **Smartphone PWA (`📢 Durchsage` tab) & `JoniBox Manager` (`status_dashboard.py`):** Show live status after sending (*`⏳ Wartet auf Antwort …`* → *`👍 Antwort: „Komme gleich!“`* or *`✓ Gesehen / abgelaufen`*), with optional subtle haptic vibration (`navigator.vibrate(100)`) in the PWA when a reply arrives.

---

## 22. Feature Extension Specification: Album-Centric Media Discovery, Multi-Source Offline Importer & UI Redesign [DONE — Milestone 17]

> **Historical Design Blueprint:** See [docs/MEDIA_DISCOVERY_UI_REDESIGN.md](docs/MEDIA_DISCOVERY_UI_REDESIGN.md) for the initial wireframes and provider matrix (originally prototyped in `jonibox_manager/` and now implemented natively in TypeScript inside `desktop/`).

### 22.1 Architectural Motivation (Removing `spotdl`)
* **Eliminating Cross-Catalog Mismatches:** The original Python importer relied on `spotdl`, which queried Spotify metadata and attempted blind text matching against YouTube Music/YouTube via `yt-dlp`. Commercial German audiobooks/radio plays frequently failed to match or failed mid-download.
* **Strict Offline-First Guarantee:** The Raspberry Pi playback runtime (`jonibox/`) remains **100% local and WiFi-independent** (except explicit live Webradio tiles). Every downloaded album/audiobook still produces standard local `.mp3`/`.m4a` tracks, `cover.jpg` (`>= 500x500`), `album.json`, and lossless ReplayGain 2.0 tags (`-18.0 LUFS`).
* **Source = Download Origin:** Only catalogs that directly serve the underlying audio are searched, exposing pre-download track availability (`isAvailable`) before starting any download.

### 22.2 Unified Multi-Source Offline Provider Layer (`desktop/src/main/services/media/`)
* **Music & Commercial Albums (`ytmusic.ts` + `downloader.ts`):** `youtubei.js` + `yt-dlp` defaulting to album-level search plus artist discography drill-down and playlists; downloads directly by `videoId`.
* **German Kids' Radio Plays & Knowledge Shows (`ard.ts`):** **ARD Audiothek** public JSON/GraphQL API searching cohesive `ProgramSets` with direct HTTP MP3 downloads (`audiobook_default = true`).
* **Podcasts & RSS Feeds (`podcast.ts`):** **Apple iTunes Search API + RSS/Atom XML (`fast-xml-parser`)** with direct MP3/M4A enclosure downloads and quick episode selection helpers.
* **Public-Domain Audiobooks (`librivox.ts`):** **LibriVox / Internet Archive** JSON API for German classics & fairy tales.
* **Universal Link Import & Local Folder Upgrades (`link.ts`, `local.ts`):** Direct link inspection (YouTube Music albums/playlists, YouTube playlists, long YouTube audiobook videos with automatic `ffmpeg` chapter splitting, RSS feeds via `yt-dlp`) plus `music-metadata` inspection, `.m4b` chapter splitting, and ReplayGain 2.0 tagging (`audioNormalizer.ts`) for local directories.

### 22.3 `JoniBox Manager` UI Redesign (`desktop/src/renderer/`)
* **5-Tab Top Navigation (`App.tsx`):**
  * `📊 Dashboard` | `🔍 Entdecken` | `📚 Bibliothek` | `⏰ Wecker` | `⚙️ Einstellungen`
* **2-Stage Discovery Workflow (`MediaDiscoveryView.tsx`):**
  * **Stage 1 (Search & Browse):** Responsive album-card grid (`AlbumCard.tsx`) with cached covers and source badges.
  * **Stage 2 (Album Detail & Import):** Preserves search state via back navigation, displays editable metadata, cover picker, pre-download availability flags, track selection, NFC tag adoption, and SMB/REST deployment.
* **Decoupled Library View (`LibraryView.tsx` & `AlbumEditorModal.tsx`):** Separates installed Pi library management and local PC offline staging (`prepared_albums`) out of the import wizard.

---

## 23. Modern Web-Stack Architecture (`desktop/` Electron App & `pwa/` React Mobile App) [DONE — Milestone 18]

### 23.1 Windows Desktop App (`desktop/` — Electron + React + TypeScript + Mantine UI)
To eliminate UI lags, thread stalls, and CustomTkinter rendering glitches, the entire Windows companion app was ported cleanly from Python (`jonibox_manager/`) to a typed Electron architecture:

* **Process Separation:**
  * **Main Process (`desktop/src/main/`):** Entry point (`index.ts`), typed IPC handlers (`ipc/registerIpc.ts`), mDNS discovery (`discovery.ts`), HTTP/HTTPS & SMB transport (`transport.ts`), ReplayGain analyzer/tagger (`audioNormalizer.ts`), radio browser (`radioBrowser.ts`), binary locator (`binaries.ts`), and media providers (`media/*.ts`).
  * **Preload Bridge (`desktop/src/preload/`):** Exposes typed APIs safely over `contextBridge` (`index.ts`, `index.d.ts`).
  * **Renderer UI (`desktop/src/renderer/`):** Mantine v9 dark theme (`theme.ts`), TanStack Query + Zustand (`connectionStore.ts`), `ConnectionBar.tsx`, and views/modals (`DashboardView.tsx`, `MediaDiscoveryView.tsx`, `LibraryView.tsx`, `AlarmsView.tsx`, `SettingsView.tsx`, `AlbumEditorModal.tsx`, `BackupRestoreModal.tsx`, `RadioBuilderPanel.tsx`, `SmartphoneQrModal.tsx`, `StatisticsPanel.tsx`, `TrackListEditor.tsx`).
* **Development, Verification & Build Commands (`desktop/package.json`):**
  * `npm run dev` — Starts Vite dev server + Electron app (`electron-vite dev`).
  * `npm run typecheck` — TypeScript check for both node and renderer configs.
  * `npm test` — Runs the Vitest unit suite (`desktop/tests/*.test.ts`: `formatters`, `nfcUtils`, `audioNormalizer`, `transport`, `packager`).
  * `npm run dist:win` — Builds production bundles and packages a portable Windows single `.exe` (`desktop/dist/JoniBoxManager.exe` via `electron-builder --win portable`).

### 23.2 Mobile Parent PWA (`pwa/` -> `jonibox/web/` — React + TypeScript + Mantine UI)
* **Source & Build Output:** Authored in `pwa/src/` (`App.tsx`, `api.ts`, `types.ts`, `theme.ts`, `HomeView.tsx`, `AnnounceView.tsx`, `AlarmsView.tsx`, `LibraryView.tsx`, `SettingsView.tsx`) using React 19, Mantine UI v9, and TanStack Query, compiling via `npm run build` (`tsc --noEmit && vite build`) directly into `jonibox/web/`.
* **Deployment Automation (`deploy.ps1`):** Step 1/5 runs `npm run build` in `pwa/` automatically before packaging and uploading `jonibox/` to the Raspberry Pi (`-SkipWebBuild` available when skipping frontend rebuilds).
* **Service Worker Caching (`pwa/public/sw.js` -> `jonibox-pwa-v5`):** Uses **Network-First** for HTML navigations (`navigate`, `/`, `/manifest.webmanifest`) so browser clients pick up new builds immediately after `.\deploy.ps1`, **Cache-First** for hashed Vite `/web/assets/*` and `/web/icons/*`, and bypasses caching for `/api/*` and `/setup*`.

### 23.3 Legacy Codebase Cleanup
* Removed `jonibox_manager/`, Windows PyInstaller specs (`build_windows.ps1`, `JoniBoxManager.spec`, legacy `build/`/`dist/`), and desktop-only Python tests (`test_media_discovery.py`, `test_milestone4.py`, `test_milestone5.py`).
* Removed the legacy standalone vanilla JS files (`app.js`, `api.js`, `views/*.js`) in favor of `pwa/` compiling into `jonibox/web/`.
* Cleaned `requirements.txt` down to Raspberry Pi core, FastAPI backend, and Python test dependencies (`Pillow`, `fastapi`, `uvicorn`, `python-multipart`, `httpx`), updating mixed Python tests in `tests/` so zero `jonibox_manager` or `customtkinter` references remain.




