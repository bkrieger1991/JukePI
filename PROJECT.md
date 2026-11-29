# JukePI — Technical Architecture & System Specification

> **Document Purpose:** Authoritative, AI-agent-optimized technical reference for the **current (as-built) state** of the **JukePI** software product. Covers system architecture, hardware contracts, data schemas, API/WebSocket protocols, implementation details, and engineering invariants. For step-by-step installation and deployment procedures, see [INSTALL.md](INSTALL.md).

---

## 1. Product Overview & Architectural Decisions

**JukePI** is a kid-friendly, cloud-managed RFID/NFC music, audiobook, and web-radio player appliance built on a **Raspberry Pi 3B** with a 5-inch `800×480` touchscreen. Children operate the box exclusively by placing NFC tiles on top and tapping oversized touch controls; parents manage libraries, settings, alarms, announcements, custom screens, and software updates from a multi-tenant **Cloud WebApp** (desktop & smartphone PWA) and import online media from a lightweight **Windows Desktop Media-Importer**.

### System Topology (Three Decoupled Components)

```text
┌─────────────────────────────────────┐         ┌─────────────────────────────────────────────────┐
│  Windows Desktop Media-Importer     │         │  Parent Browsers & Smartphones (PWA)            │
│  (desktop-v2/, .NET 10 WPF)         │         │  Desktop + iOS Safari + Android Chrome Web NFC  │
│  • YT Music, ARD, Podcasts,         │         └────────────────────────┬────────────────────────┘
│    LibriVox, Direct Links           │                                  │ HTTPS + Blazor Server
│  • Local yt-dlp/ffmpeg/ReplayGain   │  HTTPS Bearer jb_imp_...         │ (Keycloak OIDC + Cookie)
│  • 5 MiB Chunked Upload             ├──────────────────┐               ▼
└─────────────────────────────────────┘                  ▼   ┌────────────────────────────────────┐
                                             ┌───────────────┴──  JukePI Cloud Server (VPS)       │
                                             │  cloud/ (.NET 10 ASP.NET Core + Blazor + MudBlazor)│
                                             │  • PostgreSQL 16 (EF Core) + /data/storage         │
                                             │  • Keycloak OIDC + Multi-Tenant Households (5 GiB) │
                                             │  • Bundled /app/pi-bundle (Setup + OTA)            │
                                             │  • NO yt-dlp / NO deno / NO online scraping        │
                                             └───────────────▲────────────────────────────────────┘
                                                             │ Outbound WSS (/ws/device)
                                                             │ + Outbound HTTPS (Bearer jb_dev_...)
                                                             │ (Zero open ports on Pi)
                                             ┌───────────────┴────────────────────────────────────┐
                                             │  Raspberry Pi 3B Appliance (jukepi/, Python 3)     │
                                             │  • Pygame 800×480 Kiosk UI + mpv IPC Audio         │
                                             │  • RC522 SPI RFID + Offline Alarms & Piper TTS     │
                                             │  • Local SD Card Cache + Atomic OTA Updater        │
                                             └────────────────────────────────────────────────────┘
```

### Core Architectural Decisions

| Decision | Implementation & Rationale |
|---|---|
| **Offline-First Playback** | All synced albums, audiobooks, covers, `config.json`, `alarms.json`, custom mascots, and Piper ONNX voice models live on the Pi SD card. Playback, alarms, bedtime locks, and touch controls work 100% offline. |
| **Zero Open Ports on Pi** | The Raspberry Pi runs **no local HTTP server, no SMB share, and no reverse proxy**. All Cloud communication uses outbound HTTPS and a single persistent outbound `WSS /ws/device` connection. |
| **No Media Scraping on VPS** | The Cloud Docker image contains only `.NET 10`, `ffmpeg`/`ffprobe`, and fonts (`SkiaSharp`). Online media discovery/downloads (`yt-dlp`, `deno`, `ffmpeg`) run exclusively on the parent's Windows PC (`desktop-v2/`) to avoid datacenter IP blocks and legal/CPU overhead on the VPS. |
| **Strict Multi-Tenant Isolation** | Every user belongs to a `Household` (JIT-provisioned via Keycloak OIDC or joined via 24h single-use invite). Every database query, file access, WebSocket event, and backup export is strictly scoped by `HouseholdId`. |
| **5 GiB Household Storage Quota** | Default `5_368_709_120` bytes per household, enforced atomically across `Albums.TotalBytes` plus active `UploadSessions.TotalExpectedBytes`. Radio tiles consume `0` audio bytes. |
| **Hardware Volume Protection** | Virtual UI volume (`0–100%`) is always scaled through `max_hardware_limit` before reaching `mpv`. ReplayGain 2.0 (`-18.0 LUFS`) operates upstream with anti-clipping enabled. |
| **Single Version Source of Truth** | Pi software version lives solely in `<Version>` of [`src/JukePI.Pi/JukePI.Pi.csproj`](src/JukePI.Pi/JukePI.Pi.csproj), read at runtime from assembly metadata by `PiVersion.Current`, and extracted into `version.txt` + `bundle-manifest.json` by `scripts/build_pi_bundle.sh`. |

---

## 2. Repository Map & Module Index

```text
JukePI/
├── jukepi/                                # Raspberry Pi Python 3 Player & Cloud Agent
│   ├── version.txt                        # Single source of truth for Pi SemVer (LF)
│   ├── __init__.py                        # Reads version.txt -> __version__
│   ├── main.py                            # Composition root: Pygame loop, hardware, CloudClient, SyncManager
│   ├── config_manager.py                  # Validated dataclasses, JUKEPI_* path resolution, atomic save
│   ├── state_machine.py                   # Deterministic ScreenMode FSM, playback/bedtime/alarm/announcement lifecycle
│   ├── audio_engine.py                    # mpv subprocess + Unix IPC (/tmp/mpvsocket), volume cap, ReplayGain, radio
│   ├── rfid_service.py                    # RC522 SPI reader thread + debounce + mock fallback
│   ├── library_scanner.py                 # Dual-index (tag_id + folder) scanner, .staging/ ignore, album.json I/O
│   ├── alarm_manager.py                   # Local alarms.json persistence + Alarms/*.mp3 sound discovery
│   ├── announcement_manager.py            # Offline TTS (Piper -> pico2wave -> espeak-ng -> chime) + WAV cache
│   ├── display_manager.py                 # Display idle timeout + xset DPMS sleep/wake
│   ├── statistics_manager.py              # Per-album statistics.json tracking + Cloud delta export
│   ├── nfc_utils.py                       # Canonical NFC UID normalization (hex/Web NFC -> decimal RC522 UID)
│   ├── backup_manager.py                  # Local metadata snapshot helper
│   ├── cloud/                             # Outbound Cloud Device Agent
│   │   ├── credentials.py                 # device_credentials.json (chmod 600) + deterministic hardware ID
│   │   ├── pairing_client.py              # POST /api/device/pairing/init + /poll
│   │   ├── protocol.py                    # Envelope v1, action constants, build_installed_albums_inventory()
│   │   ├── cloud_client.py                # Persistent WSS /ws/device, 20s ping, 1-60s backoff, 4001 revoke
│   │   ├── command_handler.py             # Dispatches Cloud COMMAND envelopes to Pi subsystems
│   │   ├── sync_manager.py                # Job queue runner: Range downloads, delta sync, mascots, Box->Cloud upload, OTA
│   │   ├── ota_updater.py                 # Atomic bundle verification, tar security, py_compile, swap & rollback
│   │   ├── wifi_info.py                   # WiFi SSID/signal/IP telemetry helper
│   │   └── unpair.py                      # CLI: python3 -m jukepi.cloud.unpair
│   └── ui/                                # Pygame 800×480 Fullscreen Touch UI
│       ├── renderer.py                    # Master 30 FPS renderer, screens, overlays, touch hit-testing
│       ├── ambient_theme.py               # HSV cover color extraction, luminance clamping, surface cache, crossfade
│       ├── emoji_text.py                  # Mixed text + emoji rendering
│       ├── screens/                       # pairing_screen, idle_screen, player_screen, unknown_tag_screen, error_screen
│       └── widgets/                       # alarm_overlay, announcement_overlay, track_list_overlay,
│                                          # progress_bar, touch_button, volume_control
├── cloud/                                 # .NET 10 Cloud Server & Blazor WebApp
│   ├── JukePI.Cloud.sln
│   ├── Dockerfile                         # 3-stage build: .NET 10 publish -> pi-bundle -> minimal aspnet:10.0 runtime
│   ├── docker-compose.yml                 # web + caddy + optional local postgres (profile: local-db)
│   ├── Caddyfile / .env.example
│   ├── src/JukePI.Cloud.Web/
│   │   ├── Program.cs                     # DI, auth schemes, rate limiters, forwarded headers, endpoints
│   │   ├── Options/CloudOptions.cs        # Cloud, Database, Keycloak, Storage, Media, Setup options
│   │   ├── Auth/                          # HouseholdContext, UserProvisioningService, DeviceTokenAuthHandler,
│   │   │                                  # CompanionTokenAuthHandler, TokenCrypto
│   │   ├── Data/                          # AppDbContext, Entities/ (14 tables), Migrations/
│   │   ├── Realtime/                      # DeviceConnectionManager, DeviceWebSocketHandler, DeviceEventBus
│   │   ├── Endpoints/                     # Auth, Setup, DevicePairing, DeviceSync, DeviceImport, DeviceMascot,
│   │   │                                  # Announcement, Media, Upload, Importer, Backup
│   │   ├── Services/                      # Pairing, Provisioning, Quota, SyncQueue, DeviceCommand, Alarm,
│   │   │                                  # Announcement, Library, DeviceMediaImport, DeviceOta, DeviceMascot,
│   │   │                                  # PiBundleProvider, CompanionToken, HouseholdInvite, Backup
│   │   ├── Media/                         # RadioBrowserProvider, UploadInspectService, MediaPackagerService,
│   │   │                                  # CoverImageProcessor, CoverLookupService, ReplayGainService, NfcUtils
│   │   ├── Workers/StorageCleanupWorker.cs# Periodic cleanup (5 min) of expired blobs/sessions/tokens
│   │   ├── Components/
│   │   │   ├── Layout/                    # MainLayout, DeviceSelector, LoginPrompt, JukePITheme
│   │   │   ├── Pages/                     # Dashboard, Library, UploadAndRadio, Announce, Alarms, Settings, Pair, Invite
│   │   │   └── Dialogs/                   # AlbumEditorDialog, TrackListEditor, RadioBuilder, NfcTagDialog,
│   │   │                                  # AlarmEditorDialog, BoxMediaImportDialog
│   │   └── wwwroot/                       # manifest.webmanifest, sw.js, offline.html, defaults/mascots/,
│   │                                      # js/{chunkedUploader,webNfc,voiceRecorder,backupManager}.js
│   └── tests/JukePI.Cloud.Tests/          # xUnit test suite (88 tests)
├── desktop-v2/                            # Windows Desktop Media-Importer (.NET 10 WPF)
│   ├── JukePI.Importer.sln
│   ├── src/JukePI.Importer.Core/          # Providers (YT Music, ARD, Podcast, LibriVox, Link), MediaDownloader,
│   │                                      # CoverProcessor, ReplayGainService, AlbumPackager, SecretStore (DPAPI),
│   │                                      # CloudTransportClient, BinaryLocator, NfcUtils
│   ├── src/JukePI.Importer.Wpf/           # Dark-Theme WPF UI (Discovery, AlbumDetail, Queue, ConnectionDialog)
│   └── tests/JukePI.Importer.Tests/       # xUnit test suite (18 tests)
├── scripts/
│   ├── bootstrap-pi.sh                    # 1-command Raspberry Pi installer fetched from Cloud /api/setup/bootstrap.sh
│   ├── build_pi_bundle.sh                 # Builds jukepi-pi-bundle.tar.gz + .sha256 + bundle-manifest.json
│   └── setup_piper.sh                     # Offline German Piper TTS binary + ONNX model installer
├── jukepi-install.sh                      # Idempotent 8-step Pi OS/kiosk/systemd installer (LF)
├── deploy.ps1                             # Developer SSH deploy helper for Pi Python code + Alarms
├── Alarms/                                # Bundled local MP3 alarm ringtones deployed to Pi
├── assets/                                # Default splash & mascot artwork (jukepi_splash.png, etc.)
├── tests/                                 # Python unittest suite (151 tests)
├── .github/workflows/build-and-release.yml# CI/CD: Cloud tests + GHCR + Dokploy, Desktop win-x64 ZIP, GitHub Release
├── INSTALL.md                             # Operational deployment & setup guide
└── PROJECT.md                             # This architecture & technical specification
```

---

## 3. Hardware Platform, Pinouts & Pi Kiosk Appliance

### Target Hardware Specifications

| Subsystem | Hardware / OS Specification |
|---|---|
| **SBC** | Raspberry Pi 3 Model B (ARMv7 / ARM64) |
| **OS** | Raspberry Pi OS Bookworm (Debian 12) with LightDM/X11 or autologin kiosk session |
| **Display** | 5-inch IPS LCD (`800×480` native), HDMI video + USB capacitive touch |
| **RFID Reader** | MFRC522 (`RC522`) 13.56 MHz SPI module (`NTAG213` / `NTAG215` / MIFARE NFC tiles) |
| **Audio Path** | 3.5 mm jack → `PipeWire` / `ALSA` → PAM8403 stereo amplifier → 2× 3 W speakers (`mpv` audio output) |
| **Storage** | 32 GB+ MicroSD card (OS + synced local album cache + Piper ONNX voice model) |

### RC522 SPI GPIO Pinout

| RC522 Pin | Function | RPi GPIO (BCM) | RPi Physical Pin |
|---|---|---|---|
| `3.3V` | Power (**strictly 3.3 V**) | — | **Pin 17** |
| `RST` | Reset | GPIO 25 | **Pin 22** |
| `GND` | Ground | — | **Pin 20** |
| `MISO` | SPI0 MISO | GPIO 9 | **Pin 21** |
| `MOSI` | SPI0 MOSI | GPIO 10 | **Pin 19** |
| `SCK` | SPI0 SCLK | GPIO 11 | **Pin 23** |
| `SDA` | SPI0 CE0 (`CS`) | GPIO 8 | **Pin 24** |

### Kiosk OS Hardening & Provisioning

* **Idempotent Appliance Setup (`jukepi-install.sh`, supports `--kiosk-only`):**
  1. Enables SPI (`dtparam=spi=on`) and disables WiFi power management (`iw wlan0 set power_save off` / NetworkManager rule).
  2. Installs OS dependencies (`mpv`, `python3-pygame`, `python3-pip`, `python3-pil`, `plymouth`, `unclutter`, `x11-xserver-utils`, `espeak-ng`, etc.) and Python packages (`requirements.txt`: `Pillow`, `httpx`, `websockets`, `segno`, `mfrc522`).
  3. Configures silent boot in `/boot/firmware/config.txt` (`disable_splash=1`, `hdmi_force_hotplug=1`, `hdmi_cvt 800 480`) and `/boot/firmware/cmdline.txt` (`quiet splash loglevel=0 plymouth.ignore-serial-consoles logo.nologo vt.global_cursor_default=0`).
  4. Installs custom Plymouth boot theme `jukepi` using `jukepi_splash_800x480.png` (`plymouth-set-default-theme -R jukepi`).
  5. Strips desktop chrome (`wf-panel-pi` / `lxpanel`, screen blanking, mouse cursor via `unclutter`, black wallpaper fallback) and installs `jukepi.service` (`systemd`, `Restart=always`, `Environment=JUKEPI_HOME=...`, `Environment=SDL_AUDIODRIVER=dummy`).
  6. Writes least-privilege `/etc/sudoers.d/jukepi` (`0440`) allowing only: `systemctl restart jukepi.service`, `reboot`, `poweroff`, and atomic Plymouth kiosk splash update (`install -m 0644 ... /usr/share/plymouth/themes/jukepi/splash.png` + `update-initramfs -u`).
* **One-Command Cloud Provisioning (`scripts/bootstrap-pi.sh`):**
  * Generated in Cloud WebApp (`/pair` → Tab 1): `curl -fsSL https://<cloud>/api/setup/bootstrap.sh | bash -s -- --server https://<cloud> --token jb_prov_...`
  * Flow: preflight checks → validates provisioning token (`POST /api/setup/validate`) → downloads `jukepi-pi-bundle.tar.gz` + `.sha256` from Cloud → verifies SHA-256 → extracts to `$HOME/jukepi` and records `.installed_bundle_sha256` → runs `jukepi-install.sh` + optional `setup_piper.sh` → atomically claims token (`POST /api/setup/claim`) → writes `device_credentials.json` (`0600`) & `config.json` → starts `jukepi.service`. The box boots directly into `IDLE` already paired to the household.

---

## 4. Raspberry Pi Software (`jukepi/`)

### 4.1 Path Resolution & Configuration (`config_manager.py`)

`resolve_jukepi_home()` resolves in priority order: `JUKEPI_HOME` env → repo root (if `config.json` or `device_credentials.json` exists there) → `/home/jukepi` (if directory exists) → repo root fallback. Individual paths support overrides via `JUKEPI_CONFIG_PATH`, `JUKEPI_MUSIC_DIR`, `JUKEPI_MPV_SOCKET`, `JUKEPI_ALARMS_DIR`, `JUKEPI_ALARMS_FILE`, `JUKEPI_CREDENTIALS_PATH`, and `JUKEPI_PIPER_DIR`. All config writes are atomic (`tempfile.mkstemp` + `fsync` + `os.replace`).

```json
{
  "version": 1,
  "device_name": "JukePI",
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
  "cloud": {
    "server_url": "https://jukepi.example.com",
    "heartbeat_interval_seconds": 30,
    "max_download_rate_kbps": 0,
    "min_free_disk_mb": 500
  },
  "radio": {
    "enabled": true,
    "reconnect_attempts": 3,
    "reconnect_delay_seconds": 3,
    "connect_timeout_seconds": 10
  },
  "announcement": {
    "enabled": true,
    "min_volume": 60,
    "chime_enabled": true,
    "display_hold_seconds": 6,
    "tts_engine": "auto",
    "piper_model": "/home/jukepi/assets/piper/de_DE-thorsten-medium.onnx",
    "piper_length_scale": 1.0
  },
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

### 4.2 Audio Engine & Normalization (`audio_engine.py`)

* Manages a persistent headless `mpv` child process (`--idle=yes --no-video --input-ipc-server=/tmp/mpvsocket`).
* **Volume Safety Formula:** `real_volume = round((clamp(virtual_volume, 0, 100) / 100.0) * clamp(max_hardware_limit, 1, 100))`.
* **Local Media Normalization (ReplayGain 2.0):** Configured dynamically via `mpv` IPC (`replaygain` = `"album"` / `"track"` / `"no"`, `replaygain-preamp`, `replaygain-fallback` default `-3.0 dB`, `replaygain-clip="no"`). Zero dynamic range compression on audiobooks/albums; ~0% extra CPU.
* **Web Radio Leveling:** Only when playing a live radio stream, applies a mild `mpv` `af` chain (`dynaudnorm` + fixed `volume` attenuation `radio_gain_db`, default `-4.0 dB`) and clears `af` immediately when switching back to local files.
* **Radio Metadata & Resilience:** Reads `media-title` / ICY stream tags for live track display; reconnects automatically up to `reconnect_attempts` with `reconnect_delay_seconds`.

### 4.3 Local Library Layout & `album.json` Schema (`library_scanner.py`)

Each item under `<JUKEPI_HOME>/music/<folder_slug>/` contains `album.json`, optional `cover.jpg` (`600×600`), optional `statistics.json`, and (for albums/audiobooks) sequentially named audio files (`.mp3`, `.m4a`, `.flac`, `.ogg`, `.wav`). Hidden directories (e.g., `.staging/`) are ignored by `LibraryScanner`.

`LibraryScanner` maintains dual indexes: `_library[tag_id]` (O(1) RFID lookup for assigned non-empty tags) and `_albums_by_folder[folder]` (all albums, including unassigned `tag_id: ""`), plus lookup by `album_id`.

```json
{
  "album_id": "5f9c2b10-1234-4abc-9def-0123456789ab",
  "tag_id": "123456789012",
  "media_type": "album",
  "titel": "Die drei ??? Kids - Folge 1",
  "interpret": "Europa",
  "audiobook": true,
  "meta_version": 2,
  "content_version": 1,
  "saved_track_index": 2,
  "saved_time_pos": 143.5,
  "tracks": [
    { "file": "01_kapitel.mp3", "title": "Kapitel 1 – Ein seltsamer Fund" }
  ]
}
```

For web radio tiles (`"media_type": "radio"`), `tracks` is omitted and `"stations"` holds one or more validated `http://`/`https://` entries (`[{"name": "Radio Teddy", "stream_url": "https://...", "subtitle": "Kinderlieder"}]`), with optional legacy single-station `"stream_url"` fallback.

### 4.4 Deterministic State Machine (`state_machine.py`)

`ScreenMode` states: `PAIRING`, `IDLE`, `PLAYING`, `TAG_REMOVED_GRACE`, `UNKNOWN_TAG`, `BEDTIME`, `ERROR`.

* **Unpaired Startup:** If `device_credentials.json` is absent (or revoked), enters `PAIRING` and displays the 6-digit code + QR code (`PairingScreen`).
* **RFID Debounce & Grace Period:**
  * Known tag placed → loads tracks (resuming `saved_track_index` / `saved_time_pos` if `audiobook: true`) or starts radio station → `PLAYING`.
  * Tag removed while `PLAYING` → pauses playback and enters `TAG_REMOVED_GRACE` for `grace_period_seconds` (default `10 s`). Placing the **same** tag back within grace resumes immediately without restart; timeout saves audiobook progress and returns to `IDLE`.
  * Unknown tag placed → records `last_unknown_tag`, emits `UNKNOWN_TAG_SCANNED` to Cloud (so parents can one-tap assign it in the WebApp or Desktop Importer), and renders `UNKNOWN_TAG` screen with the normalized UID.
* **Audiobook Checkpoints & Statistics:** Persists audiobook position every 15 s, on pause/stop/track change, and resets to `(0, 0.0)` on natural album completion. `StatisticsManager` tracks play counts and listening duration in `statistics.json` and emits `STATISTICS_DELTA` / `PROGRESS_UPDATED` to Cloud.
* **Bedtime (`usage_limits`):** Outside configured weekday/weekend windows, blocks playback, pauses active audio, and renders `BEDTIME` (`bedtime_mascot.jpg`). Alarms with `bypass_bedtime: true` and parent announcements override bedtime.
* **Display Sleep (`display_manager.py`):** Turns off display after `idle_timeout_seconds` when idle/bedtime; wakes immediately on any touch event, RFID read, alarm, or announcement.

### 4.5 Offline Alarms & Parent Announcements

* **Alarms (`alarm_manager.py`, `alarms.json`):** Arbitrary number of alarms (`id`, `label`, `enabled`, `time` `HH:MM`, `weekdays` `0=Mon..6=Sun` or `[]` one-shot, `sound` basename from `Alarms/*.mp3`, `target_volume`, `fade_in_seconds`, `snooze_minutes`, `max_snooze_count`, `auto_stop_minutes`, `bypass_bedtime`). Polled once per second with `(alarm_id, YYYY-MM-DD HH:MM)` deduplication. Loops the local `.mp3` with linear volume fade-in (`5%` → `target_volume`, capped at `max_hardware_limit`), falls back to synthesized chime if `.mp3` missing, and renders fullscreen `AlarmOverlay` (`☀️ Aufstehen / Aus`, `💤 Noch X Min`).
* **Announcements (`announcement_manager.py`):**
  * **TTS Fallback Chain (`tts_engine: "auto"`):** Piper neural German TTS (`de_DE-thorsten-medium.onnx`, configurable `piper_length_scale`) → `pico2wave -l de-DE` → `espeak-ng -v de` → pure-Python two-tone sine chime (`C5 → G5`). Pre-caches preset WAVs for instant playback.
  * **Voice Clips:** Downloads ephemeral audio blob from Cloud to `/tmp/jukepi_announce/` and cleans up after playback.
  * **Interrupt & Resume Lifecycle:** Snapshots active playback `(tag_id, track_index, time_pos / radio_station_index)` and volume → wakes display → boosts volume to `max(current, announcement.min_volume)` (capped by `max_hardware_limit`) → plays optional chime + audio → holds fullscreen `AnnouncementOverlay` for `display_hold_seconds` (or until **`✓ Verstanden`** tap / remote dismiss) → restores volume and resumes interrupted playback from the exact second.

### 4.6 Pygame Touch UI (`jukepi/ui/`)

* `800×480` fullscreen (`SDL_AUDIODRIVER=dummy` so SDL never competes with `mpv` for ALSA/PipeWire), 30 FPS main loop, minimum touch target `60×60 px` (alarm buttons `≥ 80 px`), all UI copy strictly in German.
* **Screens:**
  * `PairingScreen`: QR code (`segno` + `Pillow`), formatted 6-digit code `XXX-XXX`, `↻ Neuen Code` button, WiFi status.
  * `IdleScreen`: Time-of-day mascot (`idle_mascot_day.jpg` during `[day_mascot_start, day_mascot_end)`, else `idle_mascot_evening.jpg`), clock/status badge.
  * `PlayerScreen`: `340×340` album/station cover (`COVER_BOX`), title/artist/ICY info, chapter/track progress bar (`ProgressBar`), play/pause, prev/next (`±seek_step_seconds` or track/station switch), `VolumeControl`, and `TrackListOverlay` trigger.
  * `UnknownTagScreen` / `ErrorScreen`: Kid-friendly German prompts and normalized tag UID display.
* **Dynamic Cover Colors (`ambient_theme.py`):** Downscales cover to `24×24`, bins HSV hues weighted by saturation/value, clamps luminance (`bg_top` `V ∈ [0.10, 0.18]`, `bg_bottom` `V ∈ [0.06, 0.11]`, `accent` `V ∈ [0.55, 0.85]`) to preserve `≥ 7:1` text contrast, caches `800×480` gradient surfaces by `(cover_path, mtime)`, and crossfades over `350 ms`.
* **Emoji Support (`emoji_text.py`):** Renders mixed German prose and Unicode emojis cleanly across titles, presets, and overlays.

### 4.7 Cloud Device Agent, Sync Engine & Atomic OTA (`jukepi/cloud/`)

* **Credentials (`credentials.py`):** Persists `device_id`, `device_token` (`jb_dev_...`), `household_id`, `cloud_url` in `device_credentials.json` (`0600` on POSIX). Derives deterministic `hardware_id` from `/proc/cpuinfo` serial (fallback: MAC address).
* **WebSocket Transport (`cloud_client.py`, `protocol.py`):**
  * Connects outbound to `wss://<cloud>/ws/device` with `Authorization: Bearer jb_dev_...`.
  * Protocol v1 JSON envelope (`snake_case`): `{ "v": 1, "id": "<uuid>", "type": "COMMAND|EVENT|ACK", "action": "...", "ts": "<iso-utc>", "reply_to": null, "ok": true, "error": null, "payload": {} }`.
  * **Events (Pi → Cloud):** `DEVICE_HELLO` (includes `software_version`, `installed_bundle_sha256`, `alarm_sounds`, disk/WiFi stats, and `installed_albums` inventory), `STATUS_SNAPSHOT`, `HEARTBEAT`, `UNKNOWN_TAG_SCANNED`, `SYNC_PROGRESS`, `SYNC_JOB_RESULT`, `PROGRESS_UPDATED`, `STATISTICS_DELTA`, `ANNOUNCEMENT_REPLY`, `LOCAL_LIBRARY_INVENTORY`.
  * **Commands (Cloud → Pi):** `SYNC_WAKEUP`, `SET_VOLUME`, `APPLY_CONFIG`, `APPLY_ALARMS`, `ALARM_TEST`, `ALARM_SNOOZE`, `ALARM_DISMISS`, `ANNOUNCE_TTS`, `ANNOUNCE_AUDIO`, `ANNOUNCE_DISMISS`, `RESET_ALBUM_PROGRESS`, `RESET_ALBUM_STATS`, `RESCAN_LIBRARY`, `SYSTEM_REBOOT`, `SYSTEM_RESTART_PLAYER`, `SYSTEM_SHUTDOWN`.
  * Reconnects with exponential backoff (`1 s → 60 s`) and 20 s keepalive ping/pong. Receiving WebSocket close `4001` or HTTP `401` deletes `device_credentials.json` and transitions immediately to `PairingScreen`.
* **Sync Manager (`sync_manager.py`):**
  * Triggered on `DEVICE_HELLO` and `SYNC_WAKEUP`; polls `GET /api/device/sync/jobs` and processes jobs sequentially in server priority order.
  * **Resumable Album Download (`download_album`):** Fetches manifest → checks `min_free_disk_mb` → downloads each file into `music/.staging/<album_id>/` using HTTP `Range` resume and optional bandwidth throttling (`max_download_rate_kbps`) → verifies SHA-256 → writes `album.json` → atomically moves into `music/<folder_slug>/` → rescans library → sends `SYNC_JOB_RESULT`.
  * **Delta Jobs:** `update_meta` (rewrites `album.json`, preserves progress/stats), `update_cover` (downloads `cover.jpg`), `delete_album` (stops playback if active, removes folder), `sync_config`, `sync_alarms`, `reset_progress`, `reset_stats`.
  * **Mascot Sync (`sync_mascots`):** Downloads changed 800×480 slots (`idle_day`, `idle_evening`, `bedtime` → `music/<target>.jpg`; `kiosk` → `assets/jukepi_splash_800x480.png` + updates Plymouth splash via `sudo` helper) skipping unchanged SHA-256 files, and signals UI reload.
  * **Box-to-Cloud Media Upload (`upload_album`):** Reads local folder matching `folder`/`album_id` → `POST /api/device/import/init` → streams audio tracks + `cover.jpg` in `5 MiB` chunks via `PUT /api/device/import/{sessionId}/files/{fileIndex}/chunks/{chunkIndex}` (with throttled `SYNC_PROGRESS`) → `POST /api/device/import/{sessionId}/commit` → updates local `album.json` with Cloud `album_id`, `meta_version`, `content_version` → rescans library & emits updated `LOCAL_LIBRARY_INVENTORY`.
* **Atomic OTA Updater (`ota_updater.py`):**
  * Handles `ota_update` sync jobs (priority `5`): downloads bundle tar.gz + `.sha256` from `/api/setup/bundle.tar.gz` using Device Bearer auth → verifies SHA-256 against expected manifest hash → validates every tar member against path traversal, absolute paths, symlinks, hardlinks, and device nodes → extracts into staging dir → compiles all Python files (`py_compile`) to catch syntax errors before swap → backs up replaceable code/assets into `.ota_backup/` → atomically swaps `jukepi/`, `scripts/`, `assets/` (excluding `assets/piper/`), `Alarms/`, `jukepi-install.sh`, `requirements.txt` while **strictly preserving** `config.json`, `device_credentials.json`, `alarms.json`, `music/` (including custom mascots), and `assets/piper/` → updates `.installed_bundle_sha256` → rolls back automatically on any error → reports `SYNC_JOB_RESULT` to Cloud before triggering a delayed `sudo systemctl restart jukepi.service`.

---

## 5. Cloud Server & WebApp (`cloud/`)

### 5.1 Tech Stack, Configuration & Docker Packaging

* **Runtime:** `.NET 10 LTS`, ASP.NET Core Minimal APIs + Blazor InteractiveServer (`/_blazor`) + MudBlazor Dark-Theme (`JukePITheme.cs`), PostgreSQL 16 via EF Core (`Npgsql`), `SkiaSharp` (image processing), `TagLibSharp` (ID3/MP4/ReplayGain tags), `ffmpeg`/`ffprobe` (EBU R128 loudness analysis + `.m4b` chapter split).
* **Configuration Sections (`CloudOptions.cs`):**
  * `Cloud`: `PublicBaseUrl`
  * `Database`: `AutoMigrate` (default `true`; applies EF Core migrations on startup for Npgsql)
  * `Keycloak`: `Authority`, `ClientId`, `ClientSecret`, `RequireHttpsMetadata`, `MetadataAddress`
  * `Storage`: `RootPath` (`/data/storage`), `DataProtectionKeysPath` (`/data/dpkeys`), `DefaultQuotaBytes` (`5 GiB`), `MaxSingleFileBytes` (`150 MiB`), `MaxUploadSessionBytes` (`2 GiB`), `UploadChunkMaxBytes` (`16 MiB`), `EphemeralBlobTtlMinutes` (`5`)
  * `Media`: `FfmpegPath`, `FfprobePath`
  * `Setup`: `BundleDirectory` (`/app/pi-bundle`), `TokenTtlMinutes` (`60`), `MaxActiveTokensPerHousehold` (`5`)
* **Multi-Stage `cloud/Dockerfile` (build context = repo root):**
  1. `build` (`mcr.microsoft.com/dotnet/sdk:10.0`): publishes `JukePI.Cloud.Web`.
  2. `pi-bundle` (`debian:bookworm-slim`): runs `scripts/build_pi_bundle.sh` to package `jukepi-pi-bundle.tar.gz`, `.sha256`, and `bundle-manifest.json` (reading `<Version>` from `src/JukePI.Pi/JukePI.Pi.csproj`).
  3. `runtime` (`mcr.microsoft.com/dotnet/aspnet:10.0`, non-root `$APP_UID`): installs `ca-certificates`, `curl`, `ffmpeg`, `fonts-dejavu-core`, `libfontconfig1`; exposes `:8080` with `HEALTHCHECK` on `GET /health`. Uses `UseForwardedHeaders()` (`XForwardedFor | XForwardedProto`) and persisted `DataProtection` keys in `/data/dpkeys`.

### 5.2 Authentication Schemes & Token Contracts

| Actor | Auth Scheme | Token Format / Storage | Lifecycle & Scoping |
|---|---|---|---|
| **Parent Browser / PWA** | Keycloak OIDC (Auth Code + PKCE) + Cookie (`HttpOnly`, `SameSite=Lax`) | Session cookie protected by `/data/dpkeys` | `OnTokenValidated` JIT-provisions `User` and default 5 GiB `Household` (or redeems `PendingInvite` cookie). Scoped via `IHouseholdContext`. |
| **Raspberry Pi Device** | `DeviceTokenAuthHandler` (`Bearer`) | `jb_dev_<random>` (SHA-256 hashed in `Devices.TokenHash`) | Long-lived until unpaired/revoked; revoke closes WSS with code `4001`. |
| **Pi 1-Command Setup** | `ProvisioningService` (`Bearer`) | `jb_prov_<random>` (SHA-256 hashed in `DeviceProvisioningTokens.TokenHash`) | `60 min` TTL, max `5` active/household, single-use atomic claim exchanges it for a `Device` + `jb_dev_...` token. |
| **Desktop Importer** | `CompanionTokenAuthHandler` (`Bearer`) | `jb_imp_<random>` (SHA-256 hashed in `CompanionTokens.TokenHash`) | Created/revoked in `Settings → Desktop-Importer`; scoped strictly to its `HouseholdId`. |

### 5.3 PostgreSQL / EF Core Schema (`AppDbContext.cs` — 14 Entities)

| Entity (`DbSet`) | Primary Key | Key Columns & JSONB Fields | Critical Indexes & Constraints |
|---|---|---|---|
| `Users` | `Id` (Guid) | `OidcSub`, `Email`, `DisplayName` | `UNIQUE(OidcSub)` |
| `Households` | `Id` (Guid) | `Name`, `StorageQuotaBytes` (default `5 GiB`) | — |
| `HouseholdMembers` | `(HouseholdId, UserId)` | `Role` (`Owner` \| `Member`) | Cascade delete from Household/User |
| `HouseholdInvites` | `Id` (Guid) | `HouseholdId`, `TokenHash`, `ExpiresAt` (24h), `UsedByUserId` | `UNIQUE(TokenHash)`, `INDEX(ExpiresAt)` |
| `Devices` | `Id` (Guid) | `HouseholdId`, `Name`, `HardwareId`, `TokenHash`, `SoftwareVersion`, `InstalledBundleSha256`, `DesiredConfigJson` (`jsonb`), `ReportedStatusJson` (`jsonb`), `AlarmSoundsJson` (`jsonb`), `ReportedLibraryJson` (`jsonb`), `LastSeenAt` | `UNIQUE(TokenHash)`, `INDEX(HouseholdId)` |
| `Alarms` | `Id` (Guid) | `DeviceId`, `Time`, `Label`, `Enabled`, `WeekdaysJson` (`jsonb`), `Sound`, `TargetVolume`, `FadeInSeconds`, `SnoozeMinutes`, `MaxSnoozeCount`, `AutoStopMinutes`, `BypassBedtime` | `INDEX(DeviceId)` |
| `PairingSessions` | `Id` (Guid) | `Code`, `HardwareId`, `PollSecretHash`, `Status` (`Pending`\|`Claimed`\|`Consumed`\|`Expired`), `ExpiresAt` (10m), `OneTimeTokenProtected`, `ClaimedByUserId`, `HouseholdId`, `DeviceId` | Partial `UNIQUE(Code) WHERE Status = 'Pending'`, `INDEX(ExpiresAt)` |
| `DeviceProvisioningTokens` | `Id` (Guid) | `HouseholdId`, `CreatedByUserId`, `DeviceName`, `TokenHash`, `ExpiresAt` (60m), `ConsumedAt`, `RevokedAt`, `DeviceId` | `UNIQUE(TokenHash)`, `INDEX(HouseholdId)`, `INDEX(ExpiresAt)` |
| `EphemeralBlobs` | `Id` (Guid) | `DeviceId`, `Purpose`, `StorageKey`, `MimeType`, `SizeBytes`, `ExpiresAt` (5m) | `INDEX(ExpiresAt)`, `INDEX(DeviceId)` |
| `Albums` | `Id` (Guid) | `HouseholdId`, `FolderSlug`, `MediaType` (`Album`\|`Radio`), `Title`, `Artist`, `Audiobook`, `StreamUrl`, `StationsJson` (`jsonb`), `TracksJson` (`jsonb`), `CoverStorageKey`, `ManifestJson` (`jsonb`), `TotalBytes`, `MetaVersion`, `ContentVersion` | `UNIQUE(HouseholdId, FolderSlug)` |
| `DeviceAlbums` | `(DeviceId, AlbumId)` | `TagId`, `SyncStatus` (`Pending`\|`Syncing`\|`Synced`\|`PendingDelete`\|`Error`), `SyncedMetaVersion`, `SyncedContentVersion`, `SyncProgressPercent`, `LastError`, `SavedTrackIndex`, `SavedTimePos`, `StatsJson` (`jsonb`) | Partial `UNIQUE(DeviceId, TagId) WHERE TagId <> ''` |
| `SyncJobs` | `Id` (Guid) | `DeviceId`, `AlbumId?`, `JobType`, `Priority`, `Status` (`Pending`\|`InProgress`\|`Completed`\|`Failed`\|`Cancelled`), `ProgressPercent`, `PayloadJson` (`jsonb`), `ErrorMessage`, `Attempts` | `INDEX(DeviceId, Status, Priority, CreatedAt)` |
| `CompanionTokens` | `Id` (Guid) | `HouseholdId`, `CreatedByUserId`, `Name`, `TokenHash`, `LastUsedAt`, `RevokedAt` | `UNIQUE(TokenHash)`, `INDEX(HouseholdId)` |
| `UploadSessions` | `Id` (Guid) | `HouseholdId`, `TotalExpectedBytes`, `ReceivedBytes`, `TempPath`, `Status`, `ExpiresAt` | `INDEX(HouseholdId, Status)`, `INDEX(ExpiresAt)` |

### 5.4 Storage Layout, Quota & Cleanup Worker

```text
/data/
├── dpkeys/                                # Persisted ASP.NET Core DataProtection XML keys
└── storage/
    ├── households/{householdId}/
    │   ├── albums/{albumId}/              # Audio files + 600×600 cover.jpg
    │   └── mascots/{deviceId}/            # Custom 800×480 slots (idle_day.jpg, idle_evening.jpg, bedtime.jpg, kiosk.png)
    ├── uploads/{sessionId}/               # Temporary chunked upload staging (Browser, Desktop Importer, Box Import)
    └── ephemeral/{blobId}                 # Temporary voice announcement clips (5 min TTL)
```

* **`QuotaService`:** Computes `UsedBytes = SUM(Albums.TotalBytes) + SUM(active UploadSessions.TotalExpectedBytes)` and atomically checks capacity before every browser upload, desktop import, or Box-to-Cloud import.
* **`StorageCleanupWorker`:** Background `HostedService` running every `5 minutes` to delete expired `EphemeralBlobs`, expired `UploadSessions` (and their temp directories), expired `PairingSessions`, and expired `DeviceProvisioningTokens`.

### 5.5 Sync Job Priorities (`SyncQueueService.cs`)

| Priority | `SyncJobType` | Wire `job_type` | Description |
|---:|---|---|---|
| `5` | `OtaUpdate` | `ota_update` | Atomic Pi software bundle update & service restart |
| `10` | `SyncConfig` | `sync_config` | Push `DesiredConfigJson` to `config.json` |
| `10` | `SyncAlarms` | `sync_alarms` | Push full alarm list to `alarms.json` |
| `15` | `SyncMascots` | `sync_mascots` | Sync custom/default 800×480 mascot & kiosk splash slots |
| `20` | `UpdateMeta` | `update_meta` | Fast `album.json` delta (title, artist, tag_id, tracks, stations) |
| `20` | `UpdateCover` | `update_cover` | Replace `cover.jpg` without re-downloading audio |
| `20` | `ResetProgress` | `reset_progress` | Reset audiobook position to `(0, 0.0)` |
| `20` | `ResetStats` | `reset_stats` | Clear `statistics.json` for an album |
| `30` | `DeleteAlbum` | `delete_album` | Unassign & delete album directory on Pi |
| `35` | `UploadAlbum` | `upload_album` | Box-to-Cloud chunked media import for a local Pi folder |
| `40` | `DownloadAlbum` | `download_album` | Resumable full album/radio sync to Pi |

### 5.6 Complete HTTP & WebSocket API Catalog

| Area | Method & Route | Auth / Rate Limit | Purpose |
|---|---|---|---|
| **Health & Auth** | `GET /health` | Public | Container health check |
| | `GET /account/login`, `GET /account/logout` | OIDC / Cookie | Keycloak login/logout + pending invite handling |
| **Pi Setup & OTA** | `GET /api/setup/bootstrap.sh` | Public (`30/min/IP`) | Serves LF-normalized `scripts/bootstrap-pi.sh` |
| | `POST /api/setup/validate` | `jb_prov_...` (`20/min/IP`) | Validates provisioning token before download |
| | `GET /api/setup/bundle.tar.gz`, `.../bundle.sha256` | `jb_prov_...` OR `jb_dev_...` (`20/min/IP`) | Serves Pi bundle + SHA-256 (used by 1-command setup & OTA) |
| | `POST /api/setup/claim` | `jb_prov_...` (`20/min/IP`) | Atomically creates `Device` & returns `jb_dev_...` token |
| **Pairing & Gateway** | `POST /api/device/pairing/init`, `.../poll` | Public (`60/min/IP`) | 6-digit code pairing & one-time credential delivery |
| | `WSS /ws/device` | `jb_dev_...` | Persistent bidirectional Pi ↔ Cloud WebSocket |
| **Device Sync** | `GET /api/device/sync/jobs` | `jb_dev_...` | Returns ordered pending sync jobs |
| | `GET /api/device/sync/jobs/{jobId}/manifest` | `jb_dev_...` | Returns file list + SHA-256 + `album.json` template |
| | `GET /api/device/files/{albumId}/{fileName}` | `jb_dev_...` | Streams album audio/cover (`EnableRangeProcessing = true`) |
| | `GET /api/device/mascots/{slot}` | `jb_dev_...` | Downloads custom or default 800×480 mascot image |
| **Box→Cloud Import** | `POST /api/device/import/init` | `jb_dev_...` | Starts chunked upload session from Pi with quota check |
| | `PUT /api/device/import/{sessionId}/files/{fileIndex}/chunks/{chunkIndex}` | `jb_dev_...` | Receives `5 MiB` chunk from Pi |
| | `POST /api/device/import/{sessionId}/commit`, `DELETE /api/device/import/{sessionId}` | `jb_dev_...` | Finalizes imported `Album` + `DeviceAlbum` (or aborts) |
| **Announcements** | `POST /api/devices/{deviceId}/announce/audio` | Cookie | Uploads voice clip (`EphemeralBlob`, 5m TTL) & sends `ANNOUNCE_AUDIO` |
| | `GET /api/device/ephemeral/{blobId}` | `jb_dev_...` | Pi downloads temporary voice announcement clip |
| **Covers & Mascots** | `GET /api/media/covers/{albumId}`, `POST /api/media/covers/{albumId}` | Cookie | Serves (`ETag`) or updates (`600×600` SkiaSharp) album cover |
| | `GET/POST/DELETE /api/devices/{deviceId}/mascots/{slot}` | Cookie | Preview, upload (center-crop `800×480`), or reset slot (`idle_day`, `idle_evening`, `bedtime`, `kiosk`) |
| **Browser Uploads** | `POST /api/uploads/init`, `PUT /api/uploads/{id}/files/{f}/chunks/{c}`, `POST .../complete`, `DELETE /api/uploads/{id}`, `GET .../preview-cover` | Cookie | Chunked local MP3/M4B browser upload, `TagLibSharp`/`ffprobe` inspect, `.m4b` chapter split, ReplayGain, packaging |
| **Desktop Importer** | `GET /api/importer/me` | `jb_imp_...` | Returns household info, 5 GiB quota, devices, `last_unknown_tag` |
| | `POST /api/importer/uploads/init`, `PUT .../chunks/{c}`, `POST .../commit`, `DELETE .../uploads/{id}` | `jb_imp_...` | Receives pre-packaged albums from `desktop-v2/` + triggers `DownloadAlbum` |
| **Backup** | `GET /api/backup/export`, `POST /api/backup/import` | Cookie | Compact household/device metadata ZIP export & import (config, alarms, albums, covers, tags, progress, stats; supports device mapping) |

### 5.7 Blazor Pages, Dialogs & Client JS-Interop

* **Pages (`Components/Pages/`):**
  * `/` (`Dashboard.razor`): Live player card, volume slider, next alarm, WiFi/SD telemetry, listening statistics charts, and proactive OTA update banner when a newer Pi bundle is available.
  * `/library` (`Library.razor`): 5 GiB quota bar, search & filters (`Alle`, `Auf dieser Box`, `Ohne Kachel`, `Alben`, `Hörbücher`, `Radio`), live sync progress bars, multi-box assignment, quick actions, and **„Von Box importieren“** banner/button whenever `ReportedLibraryJson` contains local Pi folders not yet linked to the household (`BoxMediaImportDialog.razor`).
  * `/upload` (`UploadAndRadio.razor`): Tab 1 local folder/multi-file chunked upload (`chunkedUploader.js`) with Stage-2 preview/cover lookup/M4B chapter split; Tab 2 curated German kids radio presets + `radio-browser.info` search + server-side stream test (`RadioBuilder.razor`).
  * `/announce` (`Announce.razor`): 5 German quick presets, custom TTS text, and browser voice recorder (`voiceRecorder.js`) with live announcement status & dismiss.
  * `/alarms` (`Alarms.razor` + `AlarmEditorDialog.razor`): Multi-alarm CRUD, weekday pills, sound selector (populated from `Device.AlarmSoundsJson`), live test/snooze/dismiss.
  * `/settings` (`Settings.razor`): Pi device config (`config.json`), custom `800×480` mascots & kiosk splash editor, device management + **OTA Software-Update** card (single box, all outdated boxes, force reinstall, cancel pending job, live progress), household members & 24h invite links, Desktop-Importer token management + setup guide, and Backup ZIP export/import (`backupManager.js`).
  * `/pair` (`Pair.razor`): Tab 1 one-command Pi setup (`jb_prov_...` generator + copyable `curl | bash` command + active token list); Tab 2 classic 6-digit code / QR deep-link (`?code=...`) pairing.
  * `/invite/{token}` (`Invite.razor`): Household invitation redemption.
* **Key Cloud Workflows:**
  * **Box-to-Cloud Media Import (`DeviceMediaImportService.cs`):** When an unpaired box with existing media pairs into a household, it reports its full local inventory via `DEVICE_HELLO` / `LOCAL_LIBRARY_INVENTORY`. In `BoxMediaImportDialog.razor`, parents pick local albums/audiobooks/radios to import: if an identical `album_id` already exists in the household, it performs an instant **re-link** (preserving tag/progress); otherwise it validates 5 GiB quota and queues `SyncJobType.UploadAlbum` (handling NFC tag collisions via `PreserveTag`/`ClearTag`/`ForceReassign`).
  * **Pi OTA Updates (`DeviceOtaService.cs`):** Compares `Device.SoftwareVersion` and `Device.InstalledBundleSha256` against `/app/pi-bundle/bundle-manifest.json` (`PiBundleProvider`). Detects both higher SemVer versions and newer bundle builds of the same version, queues `SyncJobType.OtaUpdate` (priority `5`), tracks live progress via `IDeviceEventBus`, and reflects updated version/hash upon Pi reconnect.
  * **NFC Tagging (`NfcTagDialog.razor`, `webNfc.js`):** Android Chrome HTTPS uses native Web NFC (`NDEFReader`); iOS Safari & desktop browsers use real-time **`⚡ Zuletzt gescannte Kachel übernehmen`** (pushed via `UNKNOWN_TAG_SCANNED` over WSS) or manual input. All inputs normalize through `NfcUtils.NormalizeTagId()`.

---

## 6. Windows Desktop Media-Importer (`desktop-v2/`)

Lightweight `.NET 10` WPF companion dedicated solely to online media discovery, local transcoding/normalization, and chunked upload to JukePI Cloud.

* **`JukePI.Importer.Core` (`net10.0`):**
  * **Discovery Providers (`Providers/`):** `YtMusicProvider` (YouTube Music albums/playlists/tracks via `yt-dlp`), `ArdAudiothekProvider` (ARD Audiothek kids radio plays), `PodcastProvider` (iTunes Search + RSS feeds), `LibriVoxProvider` (public-domain audiobooks), `UniversalLinkProvider` (direct URL fallback), orchestrated by `MediaDiscoveryService`.
  * **Local Packaging Pipeline (`Services/`):** `MediaDownloader` (`192 kbps` MP3 for music, `128 kbps` MP3 for audiobooks, automatic chapter splitting), `CoverProcessor` (`SkiaSharp` `600×600` RGB + iTunes/MusicBrainz lookup), `ReplayGainService` (`ffmpeg` `ebur128` `-18.0 LUFS` + `AudioMetadataWriter`), `AlbumPackager` (local staging queue + `album.json` + SHA-256 manifest), `NfcUtils`, `BinaryLocator` (resolves bundled `yt-dlp.exe`, `ffmpeg.exe`, `ffprobe.exe`, `deno.exe` from `resources/bin/`).
  * **Cloud Integration:** `SecretStore` encrypts Cloud URL + `jb_imp_...` token via **Windows DPAPI** (`CurrentUser`); `CloudTransportClient` queries `GET /api/importer/me` (quota, devices, `last_unknown_tag`) and uploads albums in `5 MiB` chunks with retry & cancellation to `/api/importer/uploads/*`.
* **`JukePI.Importer.Wpf` (`net10.0-windows`):**
  * Dark theme (`#12151C` / `#161A23` / `#1B202B` / `#2B7DE9`) with native Windows 11 dark titlebar (`WindowDarkModeHelper`).
  * Views: `DiscoveryView` (search tabs + curated German kids recommendations + direct link), `AlbumDetailView` (cover editor, track editor, target boxes, **`⚡ Letzte Kachel übernehmen`**, live download/upload progress), `QueueView` (offline staging queue), `ConnectionDialog` (Cloud URL + `jb_imp_...` pairing).

---

## 7. Build, Test & Release Workflows

### Local Verification Commands

```powershell
# 1. Raspberry Pi Python test suite (151 tests)
.\.venv\Scripts\python.exe -m unittest discover -s tests -p "test_*.py" -v

# 2. Cloud Server .NET 10 test suite (88 tests)
dotnet test cloud/JukePI.Cloud.sln

# 3. Windows Desktop Media-Importer .NET 10 test suite (18 tests) & WPF build
dotnet test desktop-v2/JukePI.Importer.sln
dotnet build desktop-v2/src/JukePI.Importer.Wpf/JukePI.Importer.Wpf.csproj

# 4. Docker image build (must run from repository root so Pi bundle stage can copy jukepi/)
docker build -f cloud/Dockerfile -t jukepi-cloud:local .
```

### Releasing a New Raspberry Pi OTA Version

1. Bump `<Version>` in [`src/JukePI.Pi/JukePI.Pi.csproj`](src/JukePI.Pi/JukePI.Pi.csproj) (e.g., `<Version>3.3.0</Version>`).
2. Commit and push to `main` (or tag `vX.Y.Z`).
3. CI builds the Cloud Docker image (packing the new `jukepi-pi-bundle.tar.gz` + `.sha256` + `bundle-manifest.json`), pushes to GHCR, and triggers the Dokploy deploy webhook.
4. Once the Cloud server restarts with the new image, connected Raspberry Pis immediately show an available OTA update in `Dashboard` and `Settings`.

### CI/CD Pipeline (`.github/workflows/build-and-release.yml`)

* **`docker-webapp` (`ubuntu-latest`):** Runs `dotnet test cloud/JukePI.Cloud.sln -c Release` → builds & pushes multi-stage Docker image (`linux/amd64`) to `ghcr.io/<owner>/<repo>` → triggers `DOKPLOY_DEPLOY_URI` webhook on non-PR builds.
* **`desktop-windows` (`windows-latest`):** Runs `dotnet test desktop-v2/JukePI.Importer.sln -c Release` → publishes self-contained `win-x64` WPF app → bundles `yt-dlp.exe`, `ffmpeg.exe`, `ffprobe.exe`, `deno.exe` into `resources/bin/` → outputs `JukePIMediaImporter-<version>-win-x64.zip` + `.sha256`.
* **`release`:** Triggered on `v*` tag pushes (or `workflow_dispatch` with `release_tag`) to publish a GitHub Release with Docker pull reference and Windows ZIP assets.

---

## 8. AI Agent Engineering Rules & Invariants

1. **Strict Language Separation:**
   * **English only:** Source code, identifiers, docstrings, comments, logs, test names, commit messages, and technical documentation (`PROJECT.md`, `INSTALL.md`).
   * **German only:** Every user-facing string (Pi 800×480 UI, Cloud Blazor WebApp, Desktop Importer WPF UI, TTS announcements, user-visible error messages).
2. **Pi Hardware & Runtime Invariants:**
   * Always set `SDL_AUDIODRIVER=dummy` before initializing Pygame so SDL never locks ALSA/PipeWire away from `mpv`.
   * Every playback path (music, audiobook, radio, alarm, announcement) **must** pass through `AudioEngine.virtual_to_real_volume(..., max_hardware_limit)`.
   * Never open listening TCP/UDP ports on the Raspberry Pi.
   * Keep touch targets on the `800×480` screen at `≥ 60×60 px` (`≥ 80 px` for alarm dismissal/snooze).
   * Persist local Pi JSON files (`config.json`, `alarms.json`, `album.json`, `statistics.json`, `device_credentials.json`) atomically via temp file + `fsync` + `os.replace`.
   * Keep `.sh` scripts strictly LF (`\n`, no `\r\n`).
3. **Cloud & Security Invariants:**
   * Never store plaintext tokens (`jb_dev_...`, `jb_prov_...`, `jb_imp_...`) in PostgreSQL; store SHA-256 hashes only (`TokenCrypto`) and display raw tokens once at creation.
   * Enforce `HouseholdId` scoping on every Cloud service query, file download, WebSocket event, and backup operation.
   * Keep `cloud/Dockerfile` free of `yt-dlp`, `deno`, and `python3`.
   * Never commit credentials, `.env`, `appsettings.Development.json`, or real user media.
4. **OTA & Provisioning Preservation Invariants:**
   * OTA updates (`ota_updater.py`) must validate SHA-256, block tar path traversal/symlinks, pass `py_compile` before swapping, and **never** overwrite `config.json`, `device_credentials.json`, `alarms.json`, `music/`, or `assets/piper/`.
   * Whenever changing Pi version, edit only `<Version>` in [`src/JukePI.Pi/JukePI.Pi.csproj`](src/JukePI.Pi/JukePI.Pi.csproj) — never hardcode version strings elsewhere.
5. **Documentation & Verification Discipline:**
   * Any change to setup scripts, Docker/VPS deployment, Keycloak config, or hardware setup must also update [INSTALL.md](INSTALL.md).
   * Follow Conventional Commits (`feat:`, `fix:`, `refactor:`, `docs:`, `chore:`) and run the relevant Python / Cloud .NET / Desktop Importer .NET test suites before committing.
