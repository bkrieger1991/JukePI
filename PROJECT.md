# JukePI — Technical Architecture & System Specification

> **Document Purpose:** Authoritative, AI-agent-optimized technical reference for the **current (as-built) state** of the **JukePI** software product. Covers system architecture, hardware contracts, data schemas, API/WebSocket protocols, implementation details, and engineering invariants. For step-by-step installation and deployment procedures, see [INSTALL.md](INSTALL.md). For planned open-source extensions, see [docs/PLANNED_EXTENSIONS.md](docs/PLANNED_EXTENSIONS.md).

---

## 1. Product Overview & Architectural Decisions

**JukePI** is a kid-friendly, cloud-managed RFID/NFC music, audiobook, and web-radio player appliance built on a **Raspberry Pi 3B** with a 5-inch `800×480` touchscreen. Children operate the box exclusively by placing NFC tiles on top and tapping oversized touch controls; parents manage libraries, settings, alarms, announcements, custom screens, and software updates from a multi-tenant **Cloud WebApp** (desktop & smartphone PWA) and import online media from a lightweight **Windows Desktop Media-Importer**.

### System Topology (Three Decoupled Components + Shared Contracts)

```text
┌─────────────────────────────────────┐         ┌─────────────────────────────────────────────────┐
│  Windows Desktop Media-Importer     │         │  Parent Browsers & Smartphones (PWA)            │
│  (src/JukePI.DesktopImporter        │         │  Desktop + iOS Safari + Android Chrome Web NFC  │
│   + .Core, .NET 10 WPF)             │         └────────────────────────┬────────────────────────┘
│  • YT Music, ARD, Podcasts,         │                                  │ HTTPS + Blazor Server
│    LibriVox, Direct Links           │                                  │ (Local Cookie or OIDC)
│  • Local yt-dlp/ffmpeg/ReplayGain   │  HTTPS Bearer jb_imp_...         ▼
│  • 5 MiB Chunked Upload             ├──────────────────┐   ┌────────────────────────────────────┐
└─────────────────────────────────────┘                  ▼   │  JukePI Cloud Server (VPS)         │
                                             ┌───────────────┴──  src/JukePI.WebApp (.NET 10       │
                                             │  ASP.NET Core + Blazor Server + MudBlazor 9)       │
                                             │  • SQLite default (/data/jukepi.db) / Postgres opt.│
                                             │  • Local Auth default / Optional OIDC (5 GiB HH)   │
                                             │  • Bundled /app/pi-bundle (Setup + OTA)            │
                                             │  • NO yt-dlp / NO deno / NO python3                │
                                             └───────────────▲────────────────────────────────────┘
                                                             │ Outbound WSS (/ws/device)
                                                             │ + Outbound HTTPS (Bearer jb_dev_...)
                                                             │ (Zero open ports on Pi)
                                             ┌───────────────┴────────────────────────────────────┐
                                             │  Raspberry Pi 3B Appliance (src/JukePI.Pi)         │
                                             │  • .NET 10 + Avalonia 11.2.5 800×480 Kiosk UI      │
                                             │  • Self-contained linux-arm64 + mpv IPC Audio      │
                                             │  • Iot.Device.Bindings MFRC522 SPI RFID            │
                                             │  • Offline Alarms & Piper TTS + Atomic OTA Updater │
                                             └────────────────────────────────────────────────────┘
```

All shared DTOs, JSON serializer conventions, WebSocket protocol constants (`DeviceProtocol`), NFC UID normalization (`NfcUtils`), and formatting helpers (`ByteSizeFormatter`) live in `src/JukePI.Shared`.

### Core Architectural Decisions

| Decision | Implementation & Rationale |
|---|---|
| **Offline-First Playback** | All synced albums, audiobooks, covers, `config.json`, `alarms.json`, custom mascots, and Piper ONNX voice models live on the Pi SD card (`/opt/jukepi` + `/var/lib/jukepi`). Playback, alarms, bedtime locks, and touch controls work 100% offline. |
| **Zero Open Ports on Pi** | In default operation the Raspberry Pi runs **no listening server reachable from the network**. Cloud communication uses outbound HTTPS and persistent outbound `WSS /ws/device`. **Documented exceptions for optional Spotify (`F1`, `spotify.enabled = false` by default):** (1) loopback-only (`127.0.0.1:3678`) `go-librespot` HTTP/WS control API (never reachable from LAN), and (2) temporary LAN-only Zeroconf (`UDP 5353` mDNS + pinned `TCP 5354`) **only** while `spotify.enabled = true` and explicit linking mode is active (auto-timeout after `300 s`, closed immediately once credentials are stored). |
| **No Media Scraping on VPS** | The root `Dockerfile` runtime image contains only `.NET 10`, `ffmpeg`/`ffprobe`, and fonts (`SkiaSharp`). Online media discovery/downloads (`yt-dlp`, `deno`, `ffmpeg`) run exclusively on the parent's Windows PC (`src/JukePI.DesktopImporter`) to avoid datacenter IP blocks and legal/CPU overhead on the VPS. |
| **Strict Multi-Tenant Isolation** | Every user belongs to a `Household` (created via `/setup` first-run wizard, `AllowRegistration`, OIDC JIT-provisioning, or 24h single-use invite). Every database query, file access, WebSocket event, and backup export is strictly scoped by `HouseholdId`. |
| **5 GiB Household Storage Quota** | Default `5_368_709_120` bytes per household, enforced atomically across `Albums.TotalBytes` plus active `UploadSessions.TotalExpectedBytes`. Radio tiles consume `0` audio bytes. |
| **Hardware Volume Protection** | Virtual UI volume (`0–100%`) is always scaled through `VolumeScaler.VirtualToRealVolume` with `max_hardware_limit` before reaching `IPlaybackBackend` (`mpv`). ReplayGain 2.0 (`-18.0 LUFS`) operates upstream with anti-clipping enabled. |
| **Single Version Source of Truth** | Pi software version lives solely in `<Version>` of [`src/JukePI.Pi/JukePI.Pi.csproj`](src/JukePI.Pi/JukePI.Pi.csproj), read at runtime from assembly metadata by `PiVersion.Current`, and extracted into `version.txt` + `bundle-manifest.json` by `scripts/build_pi_bundle.sh`. |

---

## 2. Repository Map & Module Index

```text
JukePI/                                    # Solution: JukePI.slnx (product name: JukePI)
├── src/
│   ├── JukePI.Pi/                         # Raspberry Pi .NET 10 + Avalonia 11.2.5 Kiosk App
│   │   ├── JukePI.Pi.csproj               # <Version>3.8.0</Version> (single source of truth)
│   │   ├── Program.cs                     # Entry point (--windowed, --sim/--mock-rfid, --no-sim)
│   │   ├── App.axaml(.cs)                 # Composition root: services, hardware/sim RFID, UI lifetime
│   │   ├── Core/
│   │   │   ├── PiPaths.cs                 # PiVersion, FHS path resolution (/opt/jukepi, /var/lib/jukepi), WriteTextAtomic
│   │   │   ├── ConfigManager.cs           # Validated DeviceConfigDto, deep-merge updates, atomic config.json save
│   │   │   ├── StateMachine.cs            # Deterministic ScreenMode FSM, playback/browse/bedtime/sleep-trainer/sleep-timer/alarm/announcement lifecycle
│   │   │   ├── SleepTrainerScheduler.cs   # ISleepTrainerScheduler: weekday/weekend phase evaluation (Off/Night/PreWake/WakeOk), color & dim math
│   │   │   ├── SleepTimerService.cs       # ISleepTimerService: in-memory wall-clock countdown + linear fade-out
│   │   │   ├── IPlaybackBackend.cs        # Backend-agnostic playback contract + PlaybackStatus record
│   │   │   ├── MpvPlaybackBackend.cs      # mpv Unix IPC backend (ReplayGain, radio leveling, StateChanged)
│   │   │   ├── SpotifyPlaybackBackend.cs  # ISpotifyPlaybackBackend: go-librespot loopback control, VolumeScaler cap, Zeroconf linking & stored creds
│   │   │   ├── SpotifyProcessManager.cs   # ISpotifyProcessManager: 0700/0600 spotify/ dir, config.yml generator, daemon supervision
│   │   │   ├── GoLibrespotClient.cs       # ISpotifyDaemonClient: loopback-only (127.0.0.1) REST client for go-librespot
│   │   │   ├── WindowsPlaybackBackend.cs  # NAudio (MediaFoundation + WASAPI) backend for local Windows development
│   │   │   ├── VolumeScaler.cs            # Shared VirtualToRealVolume / RealToVirtualVolume hardware cap math
│   │   │   ├── RfidService.cs             # IRfidReader (SupportsRemovalDetection), IRfidService, Mfrc522HardwareReader
│   │   │   ├── RfidTagParser.cs           # RfidTagParser (auto/hex/reverse_hex/decimal), EvdevKeyDecoder, SerialTagStreamParser
│   │   │   ├── UsbHidRfidReader.cs        # Exclusive EVIOCGRAB Linux evdev USB HID reader + sysfs discovery
│   │   │   ├── UsbSerialRfidReader.cs     # System.IO.Ports USB serial/CDC reader + /dev/serial/by-id discovery
│   │   │   ├── RfidReaderFactory.cs       # Selects UsbHid -> UsbSerial -> RC522 -> Simulated via rfid.reader config
│   │   │   ├── SimulatedRfidReader.cs     # Software RFID simulator for desktop/dev testing
│   │   │   ├── LibraryScanner.cs          # Dual-index (tag_id + folder + album_id) scanner, .staging/ ignore
│   │   │   ├── LibraryModels.cs           # Album, TrackEntry, RadioStationEntry local models
│   │   │   ├── AlarmManager.cs            # Local alarms.json persistence + /var/lib/jukepi/alarms/*.mp3 discovery
│   │   │   ├── AnnouncementManager.cs     # Offline TTS (Piper -> pico2wave -> espeak-ng -> chime) + WAV cache
│   │   │   ├── DisplayManager.cs          # IDisplayManager: idle timeout + Wayland/X11/vcgencmd sleep/wake
│   │   │   └── StatisticsManager.cs       # Per-album statistics.json tracking + Cloud delta export
│   │   ├── Cloud/
│   │   │   ├── CredentialsStore.cs        # device_credentials.json (0600) + deterministic hardware ID
│   │   │   ├── PairingClient.cs           # POST /api/device/pairing/init + /poll
│   │   │   ├── CloudClient.cs             # Persistent WSS /ws/device, 20s ping, 1-60s backoff, 4001 revoke
│   │   │   ├── CommandHandler.cs          # Dispatches Cloud COMMAND envelopes to Pi subsystems
│   │   │   ├── SyncManager.cs             # Job queue runner: Range downloads, delta sync, mascots, Box->Cloud upload, OTA
│   │   │   ├── OtaUpdater.cs              # Atomic SHA-256 bundle verification, SafeExtractTarGz, swap & rollback
│   │   │   ├── OtaMigrationRunner.cs      # Idempotent versioned OTA & on-demand migration runner (.applied_ota_migrations.json)
│   │   │   └── WifiInfoProvider.cs        # WiFi SSID/signal/IP telemetry helper
│   │   └── UI/                            # Avalonia 800×480 Fullscreen Touch UI
│   │       ├── AmbientTheme.cs            # HSV cover color extraction, luminance clamping, palette cache & blending
│   │       ├── DragScrollController.cs    # Touch drag-scrolling helper for track lists
│   │       ├── PiUiStrings.cs             # Centralized German UI strings for Pi views
│   │       ├── ViewModels/                # MainViewModel, LibraryBrowserViewModel, RfidSimulatorViewModel
│   │       └── Views/                     # MainWindow, PairingView, IdleView, LibraryBrowserView, PlayerView,
│   │                                      # SleepTrainerView, UnknownTagView, ErrorView, AlarmOverlayView,
│   │                                      # AnnouncementOverlayView, TrackListOverlayView, SleepTimerOverlayView,
│   │                                      # SpotifyLinkingOverlayView, RfidSimulatorWindow
│   ├── JukePI.Shared/                     # Shared .NET 10 Contracts & Utilities
│   │   ├── Dtos/                          # DeviceConfigDtos, ImporterDtos, LibraryDtos
│   │   ├── Json/JukePIJsonOptions.cs      # Shared snake_case JSON serializer options
│   │   ├── Protocol/DeviceProtocol.cs     # Envelope v1 (DeviceEnvelope), DeviceActions, DeviceMessageTypes, close codes
│   │   └── Utils/                         # NfcUtils (canonical UID normalization), SpotifyUtils, ByteSizeFormatter
│   ├── JukePI.WebApp/                     # .NET 10 Cloud Server & Blazor WebApp
│   │   ├── Program.cs                     # DI, auth schemes, rate limiters, forwarded headers, endpoints
│   │   ├── Options/CloudOptions.cs        # Cloud, Database, Auth (Local/Oidc), Storage, Media, Setup, Spotify options
│   │   ├── Auth/                          # AuthConstants, AuthUiStrings, AuthProviders (IAuthProvider),
│   │   │                                  # AuthServiceCollectionExtensions, LocalAuthService (PBKDF2),
│   │   │                                  # HouseholdContext, UserProvisioningService, DeviceTokenAuthHandler,
│   │   │                                  # CompanionTokenAuthHandler, TokenCrypto
│   │   ├── Data/                          # AppDbContext, SqliteAppDbContext, AppDbContextFactory,
│   │   │                                  # SqliteAppDbContextFactory, SqlitePragmaConnectionInterceptor,
│   │   │                                  # DatabaseServiceCollectionExtensions, DatabaseTransactionHelper,
│   │   │                                  # Entities/ (15 tables), Migrations/ (Postgres), Migrations/Sqlite/
│   │   ├── Realtime/                      # DeviceConnectionManager, DeviceWebSocketHandler, DeviceEventBus
│   │   ├── Endpoints/                     # Auth, Setup, DevicePairing, DeviceSync, DeviceImport, DeviceBackground,
│   │   │                                  # Announcement, Media, Upload, Importer, Backup
│   │   ├── Services/                      # Pairing, Provisioning, Quota, SyncQueue, DeviceCommand, Alarm,
│   │   │                                  # Announcement, Library, DeviceMediaImport, DeviceOta, DeviceBackground,
│   │   │                                  # PiBundleProvider, CompanionToken, HouseholdInvite, Backup,
│   │   │                                  # SleepTimerUiStrings, DeviceSettingsUiStrings, SleepTrainerUiStrings, SpotifyUiStrings
│   │   ├── Media/                         # RadioBrowserProvider, SpotifyMetadataService, UploadInspectService, MediaPackagerService,
│   │   │                                  # CoverImageProcessor, CoverLookupService, ReplayGainService
│   │   ├── Workers/StorageCleanupWorker.cs# Periodic cleanup (5 min) of expired blobs/sessions/tokens
│   │   ├── Components/
│   │   │   ├── Layout/                    # MainLayout, DeviceSelector, LoginPrompt, QuotaBar, JukePITheme (Theme/)
│   │   │   ├── Pages/                     # Dashboard, Library, UploadAndRadio, Announce, Alarms, Pair,
│   │   │   │                              # Invite, Setup, Login, Register, Error,
│   │   │   │                              # Settings/{SettingsShell,BoxSettings,SleepTrainerSettings,SpotifySettings,BackgroundsSettings,DeviceSettings,HouseholdSettings,ImporterSettings,BackupSettings}
│   │   │   ├── Dialogs/                   # AlbumEditorDialog, TrackListEditor, RadioBuilder, SpotifyBuilder, NfcTagDialog,
│   │   │   │                              # AlarmEditorDialog, BoxMediaImportDialog
│   │   │   └── Shared/ImporterApiDocs.razor
│   │   └── wwwroot/                       # manifest.webmanifest, sw.js, offline.html, icons/,
│   │                                      # js/{chunkedUploader,webNfc,voiceRecorder,backupManager}.js
│   ├── JukePI.DesktopImporter.Core/       # Windows Desktop Media-Importer Core (.NET 10)
│   │   ├── Models/                        # LocalQueueModels, MediaModels
│   │   ├── Providers/                     # MediaDiscoveryService, YtMusic, ArdAudiothek, Podcast, LibriVox, UniversalLink
│   │   └── Services/                      # ImportOrchestrator, MediaDownloader, CoverProcessor, ReplayGainService,
│   │                                      # AudioMetadataWriter, AlbumPackager, SecretStore (DPAPI), CloudTransportClient, BinaryLocator
│   └── JukePI.DesktopImporter/            # Windows Desktop Media-Importer WPF UI (.NET 10, AssemblyName: JukePIMediaImporter)
│       ├── Views/                         # MainWindow, DiscoveryView, AlbumDetailView, QueueView, ConnectionDialog
│       ├── ViewModels/                    # MainViewModel, DiscoveryViewModel, AlbumDetailViewModel, QueueViewModel, CloudConnectionViewModel
│       ├── Converters/ValueConverters.cs
│       ├── Helpers/WindowDarkModeHelper.cs
│       └── Themes/DarkTheme.xaml
├── test/                                  # xUnit Test Suites (247 tests total)
│   ├── JukePI.Pi.Test/                    # 98 tests (FSM, IPlaybackBackend/SpotifyPlaybackBackend/VolumeScaler/WASAPI, SleepTimer, SleepTrainer, LibraryBrowser, config, USB/SPI RFID, OTA + migrations, sync, announcements, alarms)
│   ├── JukePI.WebApp.Test/                # 131 tests (SqliteDbFixture, multi-provider & concurrency, LocalAuth/OIDC, SleepTimer, SleepTrainer, Spotify, TileToggle/Settings/RFID, Postgres CI suite)
│   └── JukePI.DesktopImporter.Test/       # 18 tests (discovery providers, packaging, DPAPI/transport)
├── scripts/
│   ├── ota-migrations/                    # Versioned idempotent OTA post-update / on-demand scripts (001_ensure_spotify_if_enabled.sh, 002_ensure_piper_if_enabled.sh)
│   ├── bootstrap-pi.sh                    # 1-command Raspberry Pi installer fetched from Cloud /api/setup/bootstrap.sh
│   ├── build_pi_bundle.sh                 # Builds jukepi-pi-bundle.tar.gz + .sha256 + bundle-manifest.json
│   ├── setup_piper.sh                     # Offline German Piper TTS binary + ONNX model installer
│   └── uninstall.sh                       # Cleanly removes JukePI from the Pi and restores stock OS config
├── Dockerfile                             # Root 3-stage build: WebApp + linux-arm64 Pi publish -> pi-bundle -> aspnet:10.0 runtime
├── docker-compose.yml                     # web + optional caddy (profile: caddy) + optional postgres (profile: local-db)
├── Caddyfile / .env.example               # Reverse proxy template & environment configuration template
├── jukepi-install.sh                      # Idempotent 7-step Pi OS/kiosk/systemd installer (LF only)
├── deploy.ps1                             # Developer SSH deploy helper (publishes linux-arm64 JukePI.Pi + alarms + scripts)
├── config.json                            # Default Pi config.json template bundled into Pi installs
├── alarms/                                # Bundled local MP3 alarm ringtones deployed to /var/lib/jukepi/alarms/
├── assets/                                # Default splash & screen artwork (idle-screen-day.jpg, idle-screen-evening.jpg,
│                                          # locked-screen.jpg, splash-screen.jpg)
├── docs/PLANNED_EXTENSIONS.md             # Completed open-source roadmap (Phases 0–9)
├── .github/                               # ISSUE_TEMPLATE/, PULL_REQUEST_TEMPLATE.md, workflows/build-and-release.yml
├── LICENSE / THIRD_PARTY_NOTICES.md       # MIT License & third-party redistribution notices
├── README.md / CHANGELOG.md               # Project overview, quick start, and release history
├── CONTRIBUTING.md / CODE_OF_CONDUCT.md   # Contributor guidelines & Code of Conduct
├── SECURITY.md                            # Vulnerability disclosure & security model
├── INSTALL.md                             # Operational deployment & setup guide
└── PROJECT.md                             # This architecture & technical specification
```

---

## 3. Hardware Platform, Pinouts & Pi Kiosk Appliance

### Target Hardware Specifications

| Subsystem | Hardware / OS Specification |
|---|---|
| **SBC** | Raspberry Pi 3 Model B (64-bit ARM64, self-contained `linux-arm64` .NET 10 binary) |
| **OS** | Raspberry Pi OS Bookworm (Debian 12, **64-bit**) with desktop/autologin kiosk session |
| **Display** | 5-inch IPS LCD (`800×480` native), HDMI video + USB capacitive touch |
| **RFID Reader** | MFRC522 (`RC522`) 13.56 MHz SPI module **or** USB HID (`EVIOCGRAB` `/dev/input/event*`) / USB Serial (`/dev/ttyUSB*`, `/dev/ttyACM*`) readers (`NTAG213` / `NTAG215` / MIFARE NFC tiles) |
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

### FHS Layout & Kiosk OS Hardening

* **Filesystem Hierarchy on the Raspberry Pi:**
  * **Application & Config Directory (`/opt/jukepi`, `JUKEPI_APP_DIR`):** Self-contained `JukePI.Pi` binary (symlinked at `/usr/local/bin/jukepi`), `config.json`, `alarms.json`, `device_credentials.json` (`0600`), `.installed_bundle_sha256`, `.applied_ota_migrations.json`, `assets/` (including `assets/piper/`), `scripts/` (including `scripts/ota-migrations/`), `spotify/` (`0700`), and `uninstall.sh` (symlink to `scripts/uninstall.sh`).
  * **Persistent Media Data Directory (`/var/lib/jukepi`, `JUKEPI_DATA_DIR`):** `music/` (synced albums and `.staging/`), `alarms/` (`.mp3` ringtones), and `.ota_backup/`.
* **Idempotent 7-Step Appliance Setup (`jukepi-install.sh`, supports `--kiosk-only`, `--force-packages`, `--no-restart`, `--with-spotify`):**
  1. Installs native `apt` runtime packages (`mpv`, `ffmpeg`, `jq`, `fonts-noto-color-emoji`, `fonts-dejavu-core`, `libfontconfig1`, `libice6`, `libsm6`, `libx11-6`, `pipewire`, `pipewire-pulse`, `wireplumber`, `wlopm`, `wlr-randr`, `x11-xserver-utils`, `wireless-tools`, `plymouth`, `plymouth-themes`, plus optional `plymouth-label`, `unclutter`, `espeak-ng`, `libttspico-utils`) — no Python or pip dependencies.
  2. Enables SPI and audio (`dtparam=spi=on`, `dtparam=audio=on`) and adds the service user to `spi,gpio,audio,input,video,render,netdev,tty`.
  3. Populates `/opt/jukepi` and `/var/lib/jukepi`, writes default `config.json` (only if missing), creates `/usr/local/bin/jukepi`, `/opt/jukepi/uninstall.sh`, installs the root-owned helper `/usr/local/sbin/jukepi-run-ota-migration` (`0755`), and writes least-privilege `/etc/sudoers.d/jukepi` (`0440`) allowing only `systemctl reboot`, `systemctl poweroff`, `systemctl restart jukepi.service`, and `/usr/local/sbin/jukepi-run-ota-migration`. When `--with-spotify` is passed, also installs `/usr/local/bin/go-librespot` and `/opt/jukepi/spotify/` (`0700`).
  4. Configures silent boot in `/boot/firmware/config.txt` (`disable_splash=1`, `avoid_warnings=1`) and `/boot/firmware/cmdline.txt` (`console=tty3 quiet splash loglevel=3 logo.nologo vt.global_cursor_default=0 plymouth.ignore-serial-consoles`) and disables `getty@tty1.service`.
  5. Installs custom Plymouth boot theme `jukepi` from `/opt/jukepi/assets/splash-screen.jpg` (cropped/scaled to `800×480` PNG in `/usr/share/plymouth/themes/jukepi/splash.png`) and activates it via `plymouth-set-default-theme -R jukepi`.
  6. Strips desktop chrome (`pcmanfm`, `wayfire.ini`, `labwc/autostart`, `lxsession/LXDE-pi/autostart`, sets splash wallpaper, ensures LightDM desktop autologin).
  7. Installs and enables `jukepi.service` (`systemd`, `Restart=always`, `WorkingDirectory=/opt/jukepi`, `ExecStart=/opt/jukepi/JukePI.Pi`, `Environment=JUKEPI_APP_DIR=/opt/jukepi`, `Environment=JUKEPI_DATA_DIR=/var/lib/jukepi`).
* **Uninstallation (`scripts/uninstall.sh` / `/opt/jukepi/uninstall.sh`):** Cleanly stops/removes `jukepi.service`, sudoers entry, Plymouth theme, kiosk desktop overrides, and restores stock boot settings (`--keep-data`, `--keep-piper`, `--reboot`).
* **One-Command Cloud Provisioning (`scripts/bootstrap-pi.sh`):**
  * Generated in Cloud WebApp (`/pair` → Tab 1): `curl -fsSL https://<cloud>/api/setup/bootstrap.sh | bash -s -- --server https://<cloud> --token jb_prov_...`
  * Flow: preflight checks → validates provisioning token (`POST /api/setup/validate`) → downloads `jukepi-pi-bundle.tar.gz` + `.sha256` from Cloud → verifies SHA-256 → stages into `/opt/jukepi` and `/var/lib/jukepi` and records `.installed_bundle_sha256` → runs `jukepi-install.sh` + optional `setup_piper.sh` → atomically claims token (`POST /api/setup/claim`) → writes `/opt/jukepi/device_credentials.json` (`0600`) & `config.json` → restarts `jukepi.service`. The box boots directly into `Idle` already paired to the household.

---

## 4. Raspberry Pi Software (`src/JukePI.Pi/`)

### 4.1 Path Resolution & Configuration (`Core/PiPaths.cs`, `Core/ConfigManager.cs`)

`PiPaths` resolves application and data locations independently for FHS Linux deployments and local development:
* `ResolveAppDir()`: `JUKEPI_APP_DIR` env → `/opt/jukepi` (on non-Windows when not running from repo root and `/opt/jukepi` exists) → `AppContext.BaseDirectory`.
* `ResolveDataDir()`: `JUKEPI_DATA_DIR` env → `/var/lib/jukepi` (on non-Windows when `/var/lib/jukepi` exists or outside repo root) → `ResolveJukePiHome()`.
* `ResolveAssetsDir()`: `JUKEPI_ASSETS_DIR` env → `<AppDir>/assets`.
* Individual path overrides: `JUKEPI_CONFIG_PATH`, `JUKEPI_MUSIC_DIR`, `JUKEPI_MPV_SOCKET`, `JUKEPI_ALARMS_DIR`, `JUKEPI_ALARMS_FILE`, `JUKEPI_CREDENTIALS_PATH`, `JUKEPI_PIPER_DIR`.
* All local JSON/file writes use `PiPaths.WriteTextAtomic()` (temp file in target directory + `Flush(flushToDisk: true)` + atomic `File.Move(..., overwrite: true)` + POSIX permissions).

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
    "seek_step_seconds": 15,
    "sleep_timer_presets_minutes": [15, 30, 45, 60],
    "sleep_timer_fade_out_seconds": 30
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
    "display_hold_seconds": 6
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
  },
  "ui": {
    "tiles_enabled": true,
    "language": "de",
    "time_format": "24h"
  },
  "sleep_trainer": {
    "enabled": false,
    "night_start": "20:00",
    "wake_time": "07:00",
    "weekend_night_start": "21:00",
    "weekend_wake_time": "08:00",
    "pre_wake_minutes": 0,
    "green_duration_minutes": 60,
    "night_color": "#D95B26",
    "pre_wake_color": "#F5B041",
    "wake_color": "#43B56C",
    "night_brightness_percent": 25,
    "show_clock": true,
    "show_mascot": true
  },
  "spotify": {
    "enabled": false,
    "api_port": 3678,
    "zeroconf_port": 5354,
    "linking_timeout_seconds": 300,
    "bitrate": 160,
    "normalisation_enabled": true
  }
}
```

### 4.2 Playback Backends & Normalization (`Core/IPlaybackBackend.cs`, `Core/MpvPlaybackBackend.cs`, `Core/SpotifyPlaybackBackend.cs`, `Core/WindowsPlaybackBackend.cs`, `Core/VolumeScaler.cs`)

* `StateMachine` and UI components depend solely on `IPlaybackBackend` (and optional `ISpotifyPlaybackBackend`). On Linux/Raspberry Pi, `MpvPlaybackBackend` (`BackendName = "mpv"`) manages a persistent headless `mpv` child process (`--idle=yes --no-video --input-ipc-server=/tmp/mpvsocket`). On Windows (unless `JUKEPI_PLAYBACK_BACKEND=mpv`), `WindowsPlaybackBackend` (`BackendName = "windows-wasapi"`) plays local audio and HTTP/HTTPS streams natively via `NAudio.Wasapi` (`MediaFoundationReader` + `WasapiOut`) without external binaries.
* **Optional Spotify Streaming (`SpotifyPlaybackBackend`, `SpotifyProcessManager`, `GoLibrespotClient`):** Disabled by default (`spotify.enabled = false`). When enabled and linked, supervises an isolated `go-librespot` process (`-config_dir /opt/jukepi/spotify`), binds its control API strictly to `127.0.0.1:<api_port>`, enforces audio device arbitration with `mpv` (pausing/stopping the inactive backend before starting the other), and passes every volume command through `VolumeScaler.VirtualToRealVolume`. Uses Spotify's own normalization (`normalisation_enabled`) instead of ReplayGain. Initial Zeroconf linking opens `UDP 5353` + `TCP <zeroconf_port>` (default `5354`) with an automatic timeout (`linking_timeout_seconds`, default `300 s`), then switches to `credentials.type: stored` in `/opt/jukepi/spotify/` (`0700`/`0600`).
* **Volume Safety Formula (`VolumeScaler.VirtualToRealVolume`):** `Math.Round(Math.Clamp(virtualVolume, 0.0, 100.0) * (Math.Clamp(maxHardwareLimit, 1, 100) / 100.0), 2)`.
* **Local Media Normalization (ReplayGain 2.0):** Configured dynamically via `mpv` IPC (`replaygain` = `"album"` / `"track"` / `"no"`, `replaygain-preamp`, `replaygain-fallback` default `-3.0 dB`, `replaygain-clip="no"`). Zero dynamic range compression on audiobooks/albums; ~0% extra CPU.
* **Web Radio Leveling:** Only when playing a live radio stream, applies a mild `mpv` `af` chain (`lavfi=[volume=...dB,dynaudnorm=f=500:g=31:p=0.9:m=6.0:s=12.0]`, default `radio_gain_db = -4.0`) and clears `af` immediately when switching back to local files.
* **Radio Metadata & Resilience:** Reads `media-title` / ICY stream tags for live track display; reconnects automatically up to `reconnect_attempts` with `reconnect_delay_seconds`.

### 4.3 Local Library Layout & `album.json` Schema (`Core/LibraryScanner.cs`, `Core/LibraryModels.cs`)

Each item under `<DATA_DIR>/music/<folder_slug>/` (e.g. `/var/lib/jukepi/music/<folder_slug>/`) contains `album.json`, optional `cover.jpg` (`600×600`), optional `statistics.json`, and (for albums/audiobooks) sequentially named audio files (`.mp3`, `.ogg`, `.flac`, `.wav`, `.m4a`). Hidden directories (e.g., `.staging/`) are ignored by `LibraryScanner`.

`LibraryScanner` maintains dual indexes: `_library[tagId]` (O(1) RFID lookup for assigned non-empty tags) and `_albumsByFolder[folder]` (all albums, including unassigned `tag_id: ""`), plus lookup by `albumId` (`_albumsById`).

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

For web radio tiles (`"media_type": "radio"`), `tracks` is omitted and `"stations"` holds one or more validated `http://`/`https://` entries (`[{"name": "Radio Teddy", "stream_url": "https://...", "subtitle": "Kinderlieder"}]`), with optional legacy single-station `"stream_url"` fallback. For Spotify tiles (`"media_type": "spotify"`), `"spotify_uri"` holds a normalized `spotify:album:<id>` or `spotify:playlist:<id>` URI (`0` audio bytes).

### 4.4 Deterministic State Machine & RFID (`Core/StateMachine.cs`, `Core/RfidService.cs`, `Core/SimulatedRfidReader.cs`)

`ScreenMode` enum values: `Idle`, `LibraryBrowser`, `Playing`, `TagRemovedGrace`, `UnknownTag`, `Bedtime`, `SleepTrainer`, `Pairing`, `Error`.

* **Unpaired Startup:** If `device_credentials.json` is absent (or revoked), enters `Pairing` and displays the 6-digit code + QR code (`PairingView`).
* **Tile Mode vs. On-Device Browsing (`ui.tiles_enabled`):**
  * Default `tiles_enabled: true`: standard NFC-tile driven operation (`Idle` / `UnknownTag` / `TagRemovedGrace`).
  * When `ui.tiles_enabled: false`: `Idle` becomes `LibraryBrowser` (`LibraryBrowserView` + `LibraryBrowserViewModel`), showing all locally synced albums, audiobooks, and web radio tiles — including unassigned items (`tag_id: ""`) — with category filters and touch drag-scrolling. Tapping an item calls `StateMachine.StartItem(album)`, applying the same audiobook rewind/checkpointing, volume cap, statistics, sleep-timer, bedtime, alarm, and announcement rules without RFID grace/pause (`StopAndReturnToBrowser` returns to the grid via the `← Mediathek` button on `PlayerView`). RFID scans are ignored while `tiles_enabled` is `false`.
* **RFID Reader Abstraction (`IRfidReader` / `IRfidService` / `RfidReaderFactory`):** Selected via `rfid.reader` (`auto` default: `usb-hid` → `usb-serial` → `rc522`; or explicit `rc522` | `usb-hid` | `usb-serial` | `simulated`). `Mfrc522HardwareReader` uses `Iot.Device.Bindings` (`MfRc522`) over SPI0 CE0 (`PinReset = 25`). `UsbHidRfidReader` grabs `/dev/input/event*` exclusively with `EVIOCGRAB` (`0x40044590`) and decodes 32/64-bit kernel `input_event` structs via `EvdevKeyDecoder`; `UsbSerialRfidReader` reads 8N1 serial streams via `SerialTagStreamParser` (newline ASCII + 14-byte XOR-verified RDM6300 frames). `RfidTagParser` normalizes `auto`/`hex`/`reverse_hex`/`decimal` UIDs to the canonical `SimpleMFRC522` decimal format. Readers without continuous presence sensing (`SupportsRemovalDetection = false`) use `RfidService`'s configurable `rfid.removal_timeout_seconds` heuristic (`0` = keep tile active until another tile or UI stop). `SimulatedRfidReader` provides software tag simulation when `--sim` / `--mock-rfid` is enabled.
* **RFID Debounce & Grace Period:**
  * Known tag placed → loads tracks (resuming `saved_track_index` / `saved_time_pos` with a `10 s` rewind (`AudiobookResumeRewindSeconds`) if `audiobook: true`) or starts radio station → `Playing`.
  * Tag removed while `Playing` → pauses playback and enters `TagRemovedGrace` for `grace_period_seconds` (default `10 s`). Placing the **same** tag back within grace resumes immediately without restart; timeout saves audiobook progress and returns to `Idle`.
  * Unknown tag placed → records `last_unknown_tag`, emits `UNKNOWN_TAG_SCANNED` to Cloud (so parents can one-tap assign it in the WebApp or Desktop Importer), and renders `UnknownTagView` with the normalized UID.
* **Audiobook Checkpoints & Statistics:** Persists audiobook position every `5 s` (`AudiobookAutosaveIntervalSeconds = 5.0`), on pause/stop/track change, and resets to `(0, 0.0)` on natural album completion. `StatisticsManager` tracks play counts and listening duration in `statistics.json` and emits `STATISTICS_DELTA` / `PROGRESS_UPDATED` to Cloud.
* **Bedtime (`usage_limits`):** Outside configured weekday/weekend windows, blocks playback, pauses active audio, and renders `Bedtime` (`assets/locked-screen.jpg`) — or `SleepTrainer` when `sleep_trainer.enabled = true` and a phase is active. Alarms with `bypass_bedtime: true` and parent announcements override bedtime and the sleep trainer (`alarm > announcement > sleep trainer > bedtime`).
* **Sleep Trainer / OK-to-Wake (`Core/SleepTrainerScheduler.cs`, `sleep_trainer`):** Disabled by default (`sleep_trainer.enabled = false`). Evaluates `Off` → `Night` → `PreWake` (optional) → `WakeOk` → `Off` across midnight using weekday/weekend schedules and configured `#RRGGBB` colors, plus temporary live previews triggered via `SLEEP_TRAINER_PREVIEW`. Reports `sleep_trainer_phase` and `sleep_trainer_preview_active` in `STATUS_SNAPSHOT`.
* **Display Sleep (`Core/DisplayManager.cs`):** Turns off display after `idle_timeout_seconds` when idle/bedtime via `wlopm`, `wlr-randr`, `xset dpms`, or `vcgencmd display_power`; wakes immediately on any touch/pointer event (`/dev/input/mice` or UI), RFID read, alarm, or announcement. When Sleep Trainer is in an active phase (`Night`, `PreWake`, `WakeOk`, or preview), `DisplayManager` keeps the display awake so the night light remains visible instead of entering DPMS sleep.

### 4.5 Offline Alarms & Parent Announcements (`Core/AlarmManager.cs`, `Core/AnnouncementManager.cs`)

* **Alarms (`AlarmManager`, `/opt/jukepi/alarms.json`):** Arbitrary number of alarms (`id`, `label`, `enabled`, `time` `HH:MM`, `weekdays` `0=Mon..6=Sun` or `[]` one-shot, `sound` basename from `/var/lib/jukepi/alarms/*.mp3`, `target_volume`, `fade_in_seconds`, `snooze_minutes`, `max_snooze_count`, `auto_stop_minutes`, `bypass_bedtime`). Polled with `(alarm_id, YYYY-MM-DD HH:MM)` deduplication. Loops the local `.mp3` with linear volume fade-in (`5%` → `target_volume`, capped at `max_hardware_limit`), falls back to synthesized chime if `.mp3` missing, and renders fullscreen `AlarmOverlayView` (`☀️ Aufstehen / Aus`, `💤 Noch X Min`).
* **Sleep Timer (`SleepTimerService`):** In-memory wall-clock countdown (keeps ticking even when playback is paused; reset on reboot) configured with presets (`playback.sleep_timer_presets_minutes`, default `[15, 30, 45, 60]`) and fade duration (`playback.sleep_timer_fade_out_seconds`, default `30 s`). Ramps virtual volume linearly to zero (always passed through `VolumeScaler`), pauses playback, persists audiobook checkpoints, restores the user's virtual volume, and suppresses "same tag present" auto-resume until the tile is lifted and re-placed or Play is tapped. Alarms and parent announcements take precedence over the sleep timer; remaining seconds are exposed via `STATUS_SNAPSHOT.sleep_timer_remaining_seconds`.
* **Announcements (`AnnouncementManager`):**
  * **Chime + Visual Text (`ANNOUNCE_TTS`, language-agnostic):** Plays the synthesized two-tone WAV chime (`C5 → G5`, when `chime_enabled = true`) and displays the large emoji + localized message text on the `800×480` `AnnouncementOverlayView` for `display_hold_seconds` (no synthetic offline TTS binaries or voice models required).
  * **Voice Clips (`ANNOUNCE_AUDIO`):** Downloads ephemeral parent voice recordings from Cloud to `<Temp>/jukepi_announce/` and cleans up after playback.
  * **Interrupt & Resume Lifecycle:** Snapshots active playback `(tag_id, track_index, time_pos / radio_station_index)` and volume → wakes display → boosts volume to `max(current, announcement.min_volume)` (capped by `max_hardware_limit`) → plays optional chime + audio → holds fullscreen `AnnouncementOverlayView` for `display_hold_seconds` (or until dismiss tap / remote dismiss) → restores volume and resumes interrupted playback.

### 4.6 Avalonia Touch UI (`src/JukePI.Pi/UI/`)

* Built with **Avalonia 11.2.5**, `CommunityToolkit.Mvvm`, and `QRCoder`, `800×480` fullscreen on Linux (or `800×480` desktop preview window on Windows or with `--windowed`), minimum touch target `60×60 px` (alarm buttons `≥ 80 px`). All UI copy is localized via `PiTranslationSource` (`Locales/de.json`, `Locales/en.json`) with live language and `24h`/`12h` clock-format switching via `LocaleTimeFormatter`.
* **Views (`UI/Views/`):**
  * `MainWindow`: Hosts active view and overlays; supports keyboard shortcuts and `F12` / `--sim` to open `RfidSimulatorWindow` during desktop testing.
  * `PairingView`: QR code (`QRCoder`), formatted 6-digit code `XXX-XXX`, `↻ Neuen Code` button, WiFi status.
  * `IdleView`: Time-of-day background (`assets/idle-screen-day.jpg` during `[day_mascot_start, day_mascot_end)`, else `assets/idle-screen-evening.jpg`), clock/status badge (active when `ui.tiles_enabled = true`).
  * `LibraryBrowserView`: `800×480` touch cover grid with type filter buttons (`Alle`, `Alben`, `Hörbücher`, `Radio`), `DragScrollController` drag-scroll, and Page Up/Down rail (active when `ui.tiles_enabled = false`).
  * `PlayerView`: `340×340` album/station cover with dual-layer ambient glow, title/artist/ICY info, chapter/track progress bar, play/pause, prev/next (`±seek_step_seconds` or track/station switch), volume controls, moon sleep-timer button/badge (`SleepTimerOverlayView`), `TrackListOverlayView` trigger (`DragScrollController`), and `← Mediathek` back button (`CanReturnToBrowser`).
  * `SleepTrainerView`: Fullscreen `800×480` color/motif screen (`Night` / `PreWake` / `WakeOk`) with portable Avalonia software dimming overlay (`night_brightness_percent`), optional large clock (`show_clock`) and icon (`show_mascot`), and `≥ 60 px` dismiss/browser buttons when previewing or in `WakeOk`.
  * `UnknownTagView` / `ErrorView` / `AlarmOverlayView` / `AnnouncementOverlayView` / `SleepTimerOverlayView`: Kid-friendly German prompts, normalized tag UID display, and fullscreen touch overlays (`≥ 60×60 px` targets).
* **Dynamic Cover Colors (`UI/AmbientTheme.cs`):** Downscales cover to `24×24`, bins HSV hues (12 bins) weighted by saturation/value, clamps luminance and preserves high contrast (`BgTop`, `BgBottom`, `CardTint`, `AccentColor`, `CoverGlow`), caches palettes (LRU up to 12 entries), and smoothly blends transitions.

### 4.7 Cloud Device Agent, Sync Engine & Atomic OTA (`src/JukePI.Pi/Cloud/`)

* **Credentials (`CredentialsStore.cs`):** Persists `device_id`, `device_token` (`jb_dev_...`), `household_id`, `cloud_url` in `device_credentials.json` (`0600` on POSIX). Derives deterministic `hardware_id` from `/proc/cpuinfo` serial (fallback: MAC address).
* **WebSocket Transport (`CloudClient.cs`, `JukePI.Shared/Protocol/DeviceProtocol.cs`):**
  * Connects outbound to `wss://<cloud>/ws/device` with `Authorization: Bearer jb_dev_...`.
  * Protocol v1 JSON envelope (`snake_case`, `DeviceEnvelope`): `{ "v": 1, "id": "<uuid>", "type": "COMMAND|EVENT|ACK", "action": "...", "ts": "<iso-utc>", "reply_to": null, "ok": true, "error": null, "payload": {} }`.
  * **Events (Pi → Cloud):** `DEVICE_HELLO` (includes `software_version`, `installed_bundle_sha256`, `alarm_sounds`, disk/WiFi stats, and `installed_albums` inventory), `STATUS_SNAPSHOT`, `HEARTBEAT`, `UNKNOWN_TAG_SCANNED`, `SYNC_PROGRESS`, `SYNC_JOB_RESULT`, `PROGRESS_UPDATED`, `STATISTICS_DELTA`, `ANNOUNCEMENT_REPLY`, `LOCAL_LIBRARY_INVENTORY`.
  * **Commands (Cloud → Pi):** `SYNC_WAKEUP`, `SET_VOLUME`, `SET_SLEEP_TIMER`, `CANCEL_SLEEP_TIMER`, `SLEEP_TRAINER_PREVIEW`, `SPOTIFY_START_LINKING`, `SPOTIFY_CANCEL_LINKING`, `SPOTIFY_DISCONNECT`, `APPLY_CONFIG`, `APPLY_ALARMS`, `ALARM_TEST`, `ALARM_SNOZE`, `ALARM_DISMISS`, `ANNOUNCE_TTS`, `ANNOUNCE_AUDIO`, `ANNOUNCE_DISMISS`, `RESET_ALBUM_PROGRESS`, `RESET_ALBUM_STATS`, `RESCAN_LIBRARY`, `SYSTEM_REBOOT`, `SYSTEM_RESTART_PLAYER`, `SYSTEM_SHUTDOWN`.
  * Reconnects with exponential backoff (`1 s → 60 s`) and 20 s keepalive ping/pong. Receiving WebSocket close `4001` or HTTP `401` deletes `device_credentials.json` and transitions immediately to `PairingView`.
* **Sync Manager (`SyncManager.cs`):**
  * Triggered on `DEVICE_HELLO` and `SYNC_WAKEUP`; polls `GET /api/device/sync/jobs` and processes jobs sequentially in server priority order.
  * **Resumable Album Download (`download_album`):** Fetches manifest → checks `min_free_disk_mb` → downloads each file into `music/.staging/<album_id>/` using HTTP `Range` resume and optional bandwidth throttling (`max_download_rate_kbps`) → verifies SHA-256 → writes `album.json` → atomically moves into `music/<folder_slug>/` → rescans library → sends `SYNC_JOB_RESULT`.
  * **Delta Jobs:** `update_meta` (rewrites `album.json`, preserves progress/stats), `update_cover` (downloads `cover.jpg`), `delete_album` (stops playback if active, removes folder), `sync_config`, `sync_alarms`, `reset_progress`, `reset_stats`.
  * **Mascot / Background Sync (`sync_mascots`):** Downloads changed `800×480` slots into `<AppDir>/assets/` (`idle_day` → `idle-screen-day.jpg`, `idle_evening` → `idle-screen-evening.jpg`, `bedtime` → `locked-screen.jpg`, `kiosk` → `splash-screen.jpg` + converts to PNG and copies atomically to `/usr/share/plymouth/themes/jukepi/splash.png`), skipping unchanged SHA-256 files, and signals UI reload.
  * **Box-to-Cloud Media Upload (`upload_album`):** Reads local folder matching `folder`/`album_id` → `POST /api/device/import/init` → streams audio tracks + `cover.jpg` in `5 MiB` chunks via `PUT /api/device/import/{sessionId}/files/{fileIndex}/chunks/{chunkIndex}` (with throttled `SYNC_PROGRESS`) → `POST /api/device/import/{sessionId}/commit` → updates local `album.json` with Cloud `album_id`, `meta_version`, `content_version` → rescans library & emits updated `LOCAL_LIBRARY_INVENTORY`.
* **Atomic OTA Updater (`OtaUpdater.cs`) & Post-Update Migrations (`OtaMigrationRunner.cs`):**
  * Handles `ota_update` sync jobs (priority `5`): downloads bundle tar.gz from `/api/setup/bundle.tar.gz` using Device Bearer auth (up to 3 attempts) → verifies SHA-256 against expected manifest hash → extracts via `System.Formats.Tar` (`SafeExtractTarGz`) while rejecting path traversal, rooted paths, symlinks, hardlinks, FIFOs, and device nodes → verifies bundle contains `bin/` → backs up replaceable entries into `<DataDir>/.ota_backup/` → atomically swaps binary/runtime entries inside `/opt/jukepi` while **strictly preserving** `config.json`, `alarms.json`, `device_credentials.json`, `.installed_bundle_sha256`, `.applied_ota_migrations.json`, `uninstall.sh`, `spotify/` (stored `go-librespot` credentials & config), `assets/` (add-only merge, preserving `assets/piper/` and custom screens), and `scripts/` (non-destructive atomic copy), plus preserving `music/` and add-only `alarms/` under `/var/lib/jukepi` → writes `.installed_bundle_sha256` → executes pending `scripts/ota-migrations/NNN_<slug>.sh` migrations via `OtaMigrationRunner` → rolls back binary swap automatically on install error → reports `SYNC_JOB_RESULT` to Cloud before triggering a delayed `sudo systemctl restart jukepi.service`.
  * **OTA Migration Scripts (`scripts/ota-migrations/`):** `scripts/build_pi_bundle.sh` packs all `NNN_*.sh` scripts (LF-normalized, `0755`) into `scripts/ota-migrations/`. `OtaMigrationRunner` runs them in ordinal order, records SHA-256 + status atomically in `.applied_ota_migrations.json` (idempotent skip when unchanged; exit `75` marks `"deferred"` and failed/timed-out scripts stay unapplied so they retry on future OTAs or on-demand), and supports `# jukepi-migration: requires-root` (delegated through `/usr/local/sbin/jukepi-run-ota-migration` in `/etc/sudoers.d/jukepi`) and `# jukepi-migration: timeout=<seconds>` (clamped `10–600s`). `CommandHandler.ApplyConfigPayload` also triggers `001_ensure_spotify_if_enabled.sh` and `002_ensure_piper_if_enabled.sh` automatically on-demand when Spotify (`spotify.enabled = true`) or Piper TTS (`tts_engine = "piper"`) is enabled later via WebApp settings (`chime_only` is the default announcement mode, with Piper opt-in via `--with-piper`). Boxes provisioned before this helper was added skip root-requiring scripts safely with a warning until `jukepi-install.sh` is run once locally.

---

## 5. Cloud Server & WebApp (`src/JukePI.WebApp/`)

### 5.1 Tech Stack, Configuration & Docker Packaging

* **Runtime:** `.NET 10 LTS`, ASP.NET Core Minimal APIs + Blazor InteractiveServer (`/_blazor`) + MudBlazor 9 Dark-Theme (`JukePITheme.cs`), **SQLite by default** (`/data/jukepi.db`, WAL mode + `PRAGMA foreign_keys=ON` + `busy_timeout`) or optional **PostgreSQL 16** via EF Core 10 (`Microsoft.EntityFrameworkCore.Sqlite` / `Npgsql`), `SkiaSharp` (image processing), `TagLibSharp` (ID3/MP4/ReplayGain tags), `ffmpeg`/`ffprobe` (EBU R128 loudness analysis + `.m4b` chapter split).
* **Configuration Sections (`Options/CloudOptions.cs`):**
  * `Cloud`: `PublicBaseUrl`
  * `Database`: `Provider` (`Sqlite` default \| `Postgres`), `AutoMigrate` (default `true`; applies EF Core migrations on startup for both `SqliteAppDbContext` and PostgreSQL), `SqliteBusyTimeoutMs` (default `5000`)
  * `ConnectionStrings`: `Default` (default `Data Source=/data/jukepi.db` for SQLite)
  * `Auth`:
    * `Mode` (`Local` default \| `Oidc`)
    * `Local`: `AllowRegistration` (`false` default), `MinPasswordLength` (`8`), `MaxFailedLoginAttempts` (`5`), `LockoutMinutes` (`15`), `EmergencyResetEmail`, `EmergencyResetPassword`
    * `Oidc`: `Authority`, `ClientId`, `ClientSecret`, `Scopes` (`"openid profile email"`), `RequireHttpsMetadata` (`true`), `MetadataAddress`
  * `Storage`: `RootPath` (`/data/storage`), `DataProtectionKeysPath` (`/data/dpkeys`), `DefaultQuotaBytes` (`5 GiB`), `MaxSingleFileBytes` (`150 MiB`), `MaxUploadSessionBytes` (`2 GiB`), `UploadChunkMaxBytes` (`16 MiB`), `EphemeralBlobTtlMinutes` (`5`)
  * `Media`: `FfmpegPath`, `FfprobePath`
  * `Setup`: `BundleDirectory` (`/app/pi-bundle`), `TokenTtlMinutes` (`60`), `MaxActiveTokensPerHousehold` (`5`)
  * `Spotify`: optional `ClientId`, `ClientSecret` (only needed if enriching oEmbed metadata with Web API artist/owner names)
* **Multi-Stage Root `Dockerfile` (build context = repo root):**
  1. `build` (`mcr.microsoft.com/dotnet/sdk:10.0`): publishes `src/JukePI.WebApp/JukePI.WebApp.csproj` and self-contained `linux-arm64` `src/JukePI.Pi/JukePI.Pi.csproj`.
  2. `pi-bundle` (`debian:bookworm-slim`): runs `scripts/build_pi_bundle.sh ... --prebuilt-bin` to package `jukepi-pi-bundle.tar.gz`, `.sha256`, `bundle-manifest.json`, and `bootstrap-pi.sh` (reading `<Version>` from `src/JukePI.Pi/JukePI.Pi.csproj`).
  3. `runtime` (`mcr.microsoft.com/dotnet/aspnet:10.0`, non-root `$APP_UID`): installs `ca-certificates`, `curl`, `ffmpeg`, `fonts-dejavu-core`, `libfontconfig1`; exposes `:8080` with `HEALTHCHECK` on `GET /health`; runs `dotnet JukePI.WebApp.dll`. Uses `UseForwardedHeaders()` (`XForwardedFor | XForwardedProto`) and persisted `DataProtection` keys in `/data/dpkeys`.

### 5.2 Authentication Schemes & Token Contracts

| Actor | Auth Scheme | Token Format / Storage | Lifecycle & Scoping |
|---|---|---|---|
| **Parent Browser / PWA (`Local`, default)** | `LocalAuthProvider` + `LocalAuthService` + Cookie (`HttpOnly`, `SameSite=Lax`) | PBKDF2 (`PasswordHasher<LocalCredential>`), lockout, CSRF (`IAntiforgery`), `"auth-login"` rate limit | First-run `/setup` creates admin + 5 GiB `Household`; additional users join via 24h invite links (or `/register` when `AllowRegistration=true`). Owners/Admins can reset member passwords in `/settings`; emergency reset via env vars. |
| **Parent Browser / PWA (`Oidc`, optional)** | `OidcAuthProvider` (Auth Code + PKCE) + Cookie (`HttpOnly`, `SameSite=Lax`) | Session cookie protected by `/data/dpkeys` | Configured via `Auth:Oidc:*`. `OnTokenValidated` JIT-provisions `User` and default 5 GiB `Household` (or redeems `PendingInvite` cookie). Scoped via `IHouseholdContext`. |
| **Raspberry Pi Device** | `DeviceTokenAuthHandler` (`Bearer`) | `jb_dev_<random>` (SHA-256 hashed in `Devices.TokenHash`) | Long-lived until unpaired/revoked; revoke closes WSS with code `4001`. |
| **Pi 1-Command Setup** | `ProvisioningService` (`Bearer`) | `jb_prov_<random>` (SHA-256 hashed in `DeviceProvisioningTokens.TokenHash`) | `60 min` TTL, max `5` active/household, single-use atomic claim exchanges it for a `Device` + `jb_dev_...` token. |
| **Desktop Importer** | `CompanionTokenAuthHandler` (`Bearer`) | `jb_imp_<random>` (SHA-256 hashed in `CompanionTokens.TokenHash`) | Created/revoked in `Settings → Desktop-Importer`; scoped strictly to its `HouseholdId`. |

### 5.3 Multi-Provider EF Core Schema (`Data/AppDbContext.cs` — 15 Entities)

`AppDbContext` serves PostgreSQL (`Data/Migrations/`), while `SqliteAppDbContext` (`Data/Migrations/Sqlite/`) targets SQLite and applies `DateTimeOffsetToBinaryConverter` so `ORDER BY` and range predicates on `DateTimeOffset` translate natively in SQLite. Both providers enforce partial unique indexes (`WHERE Status = 'Pending'`, `WHERE TagId <> ''`). Write-critical operations (`QuotaService`, `ProvisioningService`) use `DatabaseTransactionHelper.BeginWriteTransactionAsync` (`BEGIN IMMEDIATE` on SQLite; `FOR UPDATE` / conditional `ExecuteUpdateAsync` on PostgreSQL). `SqlitePragmaConnectionInterceptor` enables `PRAGMA foreign_keys = ON`, `PRAGMA busy_timeout`, and `PRAGMA journal_mode = WAL` (file-backed DBs) on every opened SQLite connection.

Adding EF Core migrations for both providers:
```powershell
dotnet ef migrations add <Name> --context AppDbContext --output-dir Data/Migrations --project src/JukePI.WebApp
dotnet ef migrations add <Name> --context SqliteAppDbContext --output-dir Data/Migrations/Sqlite --project src/JukePI.WebApp
```

| Entity (`DbSet`) | Primary Key | Key Columns & JSONB Fields | Critical Indexes & Constraints |
|---|---|---|---|
| `Users` | `Id` (Guid) | `AuthProvider` (`local`\|`oidc`), `AuthSubject`, `Email`, `DisplayName`, `IsAdmin`, `PreferredLanguage` (`string?`), `PreferredTimeFormat` (`string?`) | `UNIQUE(AuthProvider, AuthSubject)` |
| `LocalCredentials` | `UserId` (Guid, PK/FK) | `NormalizedUsername`, `PasswordHash` (PBKDF2), `FailedLoginAttempts`, `LockoutEnd`, `UpdatedAt` | `UNIQUE(NormalizedUsername)`, Cascade delete from `Users` |
| `Households` | `Id` (Guid) | `Name`, `StorageQuotaBytes` (default `5 GiB`), `DefaultLanguage` (default `"de"`), `TimeFormat` (default `"24h"`) | — |
| `HouseholdMembers` | `(HouseholdId, UserId)` | `Role` (`Owner` \| `Member`) | Cascade delete from Household/User |
| `HouseholdInvites` | `Id` (Guid) | `HouseholdId`, `TokenHash`, `ExpiresAt` (24h), `UsedByUserId` | `UNIQUE(TokenHash)`, `INDEX(ExpiresAt)` |
| `Devices` | `Id` (Guid) | `HouseholdId`, `Name`, `HardwareId`, `TokenHash`, `SoftwareVersion`, `InstalledBundleSha256`, `DesiredConfigJson` (`jsonb`), `ReportedStatusJson` (`jsonb`), `AlarmSoundsJson` (`jsonb`), `ReportedLibraryJson` (`jsonb`), `LastSeenAt` | `UNIQUE(TokenHash)`, `INDEX(HouseholdId)` |
| `Alarms` | `Id` (Guid) | `DeviceId`, `Time`, `Label`, `Enabled`, `WeekdaysJson` (`jsonb`), `Sound`, `TargetVolume`, `FadeInSeconds`, `SnoozeMinutes`, `MaxSnoozeCount`, `AutoStopMinutes`, `BypassBedtime` | `INDEX(DeviceId)` |
| `PairingSessions` | `Id` (Guid) | `Code`, `HardwareId`, `PollSecretHash`, `Status` (`Pending`\|`Claimed`\|`Consumed`\|`Expired`), `ExpiresAt` (10m), `OneTimeTokenProtected`, `ClaimedByUserId`, `HouseholdId`, `DeviceId` | Partial `UNIQUE(Code) WHERE Status = 'Pending'`, `INDEX(ExpiresAt)` |
| `DeviceProvisioningTokens` | `Id` (Guid) | `HouseholdId`, `CreatedByUserId`, `DeviceName`, `TokenHash`, `ExpiresAt` (60m), `ConsumedAt`, `RevokedAt`, `DeviceId` | `UNIQUE(TokenHash)`, `INDEX(HouseholdId)`, `INDEX(ExpiresAt)` |
| `EphemeralBlobs` | `Id` (Guid) | `DeviceId`, `Purpose`, `StorageKey`, `MimeType`, `SizeBytes`, `ExpiresAt` (5m) | `INDEX(ExpiresAt)`, `INDEX(DeviceId)` |
| `Albums` | `Id` (Guid) | `HouseholdId`, `FolderSlug`, `MediaType` (`Album`\|`Radio`\|`Spotify`), `Title`, `Artist`, `Audiobook`, `StreamUrl`, `SpotifyUri`, `StationsJson` (`jsonb`), `TracksJson` (`jsonb`), `CoverStorageKey`, `ManifestJson` (`jsonb`), `TotalBytes`, `MetaVersion`, `ContentVersion` | `UNIQUE(HouseholdId, FolderSlug)` |
| `DeviceAlbums` | `(DeviceId, AlbumId)` | `TagId`, `SyncStatus` (`Pending`\|`Syncing`\|`Synced`\|`PendingDelete`\|`Error`), `SyncedMetaVersion`, `SyncedContentVersion`, `SyncProgressPercent`, `LastError`, `SavedTrackIndex`, `SavedTimePos`, `StatsJson` (`jsonb`) | Partial `UNIQUE(DeviceId, TagId) WHERE TagId <> ''` |
| `SyncJobs` | `Id` (Guid) | `DeviceId`, `AlbumId?`, `JobType`, `Priority`, `Status` (`Pending`\|`InProgress`\|`Completed`\|`Failed`\|`Cancelled`), `ProgressPercent`, `PayloadJson` (`jsonb`), `ErrorMessage`, `Attempts` | `INDEX(DeviceId, Status, Priority, CreatedAt)` |
| `CompanionTokens` | `Id` (Guid) | `HouseholdId`, `CreatedByUserId`, `Name`, `TokenHash`, `LastUsedAt`, `RevokedAt` | `UNIQUE(TokenHash)`, `INDEX(HouseholdId)` |
| `UploadSessions` | `Id` (Guid) | `HouseholdId`, `TotalExpectedBytes`, `ReceivedBytes`, `TempPath`, `Status`, `ExpiresAt` | `INDEX(HouseholdId, Status)`, `INDEX(ExpiresAt)` |

### 5.4 Storage Layout, Quota & Cleanup Worker

```text
/data/
├── jukepi.db                              # Default SQLite database (WAL: jukepi.db-wal / jukepi.db-shm)
├── dpkeys/                                # Persisted ASP.NET Core DataProtection XML keys
└── storage/
    ├── households/{householdId}/
    │   ├── albums/{albumId}/              # Audio files + 600×600 cover.jpg
    │   └── mascots/{deviceId}/            # Custom 800×480 slots (idle-screen-day.jpg, idle-screen-evening.jpg, locked-screen.jpg, splash-screen.png)
    ├── uploads/{sessionId}/               # Temporary chunked upload staging (Browser, Desktop Importer, Box Import)
    └── ephemeral/{blobId}                 # Temporary voice announcement clips (5 min TTL)
```

* **`QuotaService`:** Computes `UsedBytes = SUM(Albums.TotalBytes) + SUM(active UploadSessions.TotalExpectedBytes)` and atomically checks capacity before every browser upload, desktop import, or Box-to-Cloud import.
* **`StorageCleanupWorker`:** Background `HostedService` running every `5 minutes` to delete expired `EphemeralBlobs`, expired `UploadSessions` (and their temp directories), expired `PairingSessions`, and expired `DeviceProvisioningTokens`.

### 5.5 Sync Job Priorities (`Services/SyncQueueService.cs`)

| Priority | `SyncJobType` | Wire `job_type` | Description |
|---:|---|---|---|
| `5` | `OtaUpdate` | `ota_update` | Atomic Pi software bundle update & service restart |
| `10` | `SyncConfig` | `sync_config` | Push `DesiredConfigJson` to `config.json` |
| `10` | `SyncAlarms` | `sync_alarms` | Push full alarm list to `alarms.json` |
| `15` | `SyncMascots` | `sync_mascots` | Sync custom/default 800×480 screen & kiosk splash slots |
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
| | `GET /account/login`, `GET\|POST /account/logout` | `IAuthProvider` / Cookie | Mode-dispatched login (`/setup` \| `/login` \| OIDC) and logout |
| | `POST /account/setup`, `POST /account/login`, `POST /account/register` | Public (`10/min/IP` + CSRF) | Local first-run admin setup, credential login + lockout, invite/open registration |
| **Pi Setup & OTA** | `GET /api/setup/bootstrap.sh` | Public (`30/min/IP`) | Serves LF-normalized `scripts/bootstrap-pi.sh` |
| | `POST /api/setup/validate` | `jb_prov_...` (`20/min/IP`) | Validates provisioning token before download |
| | `GET /api/setup/bundle.tar.gz`, `.../bundle.sha256` | `jb_prov_...` OR `jb_dev_...` (`20/min/IP`) | Serves Pi bundle + SHA-256 (used by 1-command setup & OTA) |
| | `POST /api/setup/claim` | `jb_prov_...` (`20/min/IP`) | Atomically creates `Device` & returns `jb_dev_...` token |
| **Pairing & Gateway** | `POST /api/device/pairing/init`, `.../poll` | Public (`60/min/IP`) | 6-digit code pairing & one-time credential delivery |
| | `WSS /ws/device` | `jb_dev_...` | Persistent bidirectional Pi ↔ Cloud WebSocket |
| **Device Sync** | `GET /api/device/sync/jobs` | `jb_dev_...` | Returns ordered pending sync jobs |
| | `GET /api/device/sync/jobs/{jobId}/manifest` | `jb_dev_...` | Returns file list + SHA-256 + `album.json` template |
| | `GET /api/device/files/{albumId}/{fileName}` | `jb_dev_...` | Streams album audio/cover (`EnableRangeProcessing = true`) |
| | `GET /api/device/mascots/{slot}` | `jb_dev_...` | Downloads custom or default 800×480 screen/kiosk asset (`DeviceBackgroundEndpoints`) |
| **Box→Cloud Import** | `POST /api/device/import/init` | `jb_dev_...` | Starts chunked upload session from Pi with quota check |
| | `PUT /api/device/import/{sessionId}/files/{fileIndex}/chunks/{chunkIndex}` | `jb_dev_...` | Receives `5 MiB` chunk from Pi |
| | `POST /api/device/import/{sessionId}/commit`, `DELETE /api/device/import/{sessionId}` | `jb_dev_...` | Finalizes imported `Album` + `DeviceAlbum` (or aborts) |
| **Announcements** | `POST /api/devices/{deviceId}/announce/audio` | Cookie | Uploads voice clip (`EphemeralBlob`, 5m TTL) & sends `ANNOUNCE_AUDIO` |
| | `GET /api/device/ephemeral/{blobId}` | `jb_dev_...` | Pi downloads temporary voice announcement clip |
| **Covers & Mascots** | `GET /api/media/covers/{albumId}`, `POST /api/media/covers/{albumId}` | Cookie | Serves (`ETag`) or updates (`600×600` SkiaSharp) album cover |
| | `GET/POST/DELETE /api/devices/{deviceId}/mascots/{slot}` | Cookie | Preview, upload (center-crop `800×480`), or reset slot (`idle_day`, `idle_evening`, `bedtime`, `kiosk`) via `DeviceBackgroundEndpoints` / `DeviceBackgroundService` |
| **Browser Uploads** | `POST /api/uploads/init`, `PUT /api/uploads/{id}/files/{f}/chunks/{c}`, `POST .../complete`, `DELETE /api/uploads/{id}`, `GET .../preview-cover` | Cookie | Chunked local MP3/M4B browser upload, `TagLibSharp`/`ffprobe` inspect, `.m4b` chapter split, ReplayGain, packaging |
| **Desktop Importer** | `GET /api/importer/me` | `jb_imp_...` | Returns household info, 5 GiB quota, devices, `last_unknown_tag` |
| | `POST /api/importer/uploads/init`, `PUT .../chunks/{c}`, `POST .../commit`, `DELETE .../uploads/{id}` | `jb_imp_...` | Receives pre-packaged albums from `src/JukePI.DesktopImporter` + triggers `DownloadAlbum` |
| **Backup** | `GET /api/backup/export`, `POST /api/backup/import` | Cookie | Compact household/device metadata ZIP export & import (config, alarms, albums, covers, tags, progress, stats; supports device mapping) |

### 5.7 Blazor Pages, Dialogs & Client JS-Interop

* **Pages (`Components/Pages/`):**
  * `/` (`Dashboard.razor`): Live player card (including sleep timer presets & active countdown badge), volume slider, next alarm, WiFi/SD telemetry, listening statistics charts, and proactive OTA update banner when a newer Pi bundle is available.
  * `/library` (`Library.razor`): 5 GiB quota bar, search & filters (`Alle`, `Auf dieser Box`, `Ohne Kachel`, `Alben`, `Hörbücher`, `Radio`), live sync progress bars, multi-box assignment, quick actions, and **„Von Box importieren“** banner/button whenever `ReportedLibraryJson` contains local Pi folders not yet linked to the household (`BoxMediaImportDialog.razor`).
  * `/upload` (`UploadAndRadio.razor`): Tab 1 local folder/multi-file chunked upload (`chunkedUploader.js`) with Stage-2 preview/cover lookup/M4B chapter split; Tab 2 curated German kids radio presets + `radio-browser.info` search + server-side stream test (`RadioBuilder.razor`); Tab 3 (`SpotifyBuilder.razor`, shown only when at least one household box has `spotify.enabled = true`) creates Spotify album/playlist tiles via oEmbed metadata.
  * `/announce` (`Announce.razor`): 5 German quick presets, custom TTS text, and browser voice recorder (`voiceRecorder.js`) with live announcement status & dismiss.
  * `/alarms` (`Alarms.razor` + `AlarmEditorDialog.razor`): Multi-alarm CRUD, weekday pills, sound selector (populated from `Device.AlarmSoundsJson`), live test/snooze/dismiss.
  * `/settings` & `/settings/*` (`Settings/SettingsShell.razor` secondary left vertical menu + 8 routed subpages):
    * `/settings` (`BoxSettings.razor`): Pi device config (`config.json`, including `ui.tiles_enabled` and `rfid` reader config).
    * `/settings/sleep-trainer` (`SleepTrainerSettings.razor`): Sleep trainer / OK-to-Wake & night light settings (enable switch, weekday/weekend times, `MudColorPicker` phase colors, brightness slider, live visual preview, and `SLEEP_TRAINER_PREVIEW` box test).
    * `/settings/spotify` (`SpotifySettings.razor`): Opt-in Spotify toggle (default `false`), Spotify Premium & Zeroconf port notice, live link status, Zeroconf linking/cancel/disconnect buttons, and `go-librespot` parameters.
    * `/settings/backgrounds` (`BackgroundsSettings.razor`): Custom `800×480` background & kiosk splash editor (`DeviceBackgroundService`).
    * `/settings/device` (`DeviceSettings.razor`): Device rename, library rescan, **OTA Software-Update** card (single box, all outdated boxes, force reinstall, cancel pending job, live progress), power/player controls, and unpair.
    * `/settings/household` (`HouseholdSettings.razor`): Household members, 24h invite links, quota bar, and local auth password change/reset.
    * `/settings/importer` (`ImporterSettings.razor`): Importer API token management + setup guide (`ImporterApiDocs.razor`).
    * `/settings/backup` (`BackupSettings.razor`): Backup ZIP export/import (`backupManager.js`).
  * `/pair` (`Pair.razor`): Tab 1 one-command Pi setup (`jb_prov_...` generator + copyable `curl | bash` command + active token list); Tab 2 classic 6-digit code / QR deep-link (`?code=...`) pairing.
  * `/invite/{token}` (`Invite.razor`): Household invitation redemption.
* **Key Cloud Workflows:**
  * **Box-to-Cloud Media Import (`DeviceMediaImportService.cs`):** When an unpaired box with existing media pairs into a household, it reports its full local inventory via `DEVICE_HELLO` / `LOCAL_LIBRARY_INVENTORY`. In `BoxMediaImportDialog.razor`, parents pick local albums/audiobooks/radios to import: if an identical `album_id` already exists in the household, it performs an instant **re-link** (preserving tag/progress); otherwise it validates 5 GiB quota and queues `SyncJobType.UploadAlbum` (handling NFC tag collisions via `PreserveTag`/`ClearTag`/`ForceReassign`).
  * **Pi OTA Updates (`DeviceOtaService.cs`):** Compares `Device.SoftwareVersion` and `Device.InstalledBundleSha256` against `/app/pi-bundle/bundle-manifest.json` (`PiBundleProvider`). Detects both higher SemVer versions and newer bundle builds of the same version, queues `SyncJobType.OtaUpdate` (priority `5`), tracks live progress via `IDeviceEventBus`, and reflects updated version/hash upon Pi reconnect.
  * **NFC Tagging (`NfcTagDialog.razor`, `webNfc.js`):** Android Chrome HTTPS uses native Web NFC (`NDEFReader`); iOS Safari & desktop browsers use real-time **`⚡ Zuletzt gescannte Kachel übernehmen`** (pushed via `UNKNOWN_TAG_SCANNED` over WSS) or manual input. All inputs normalize through `NfcUtils.NormalizeTagId()` (in `JukePI.Shared`).

---

## 6. Windows Desktop Media-Importer (`src/JukePI.DesktopImporter` + `.Core`)

Lightweight `.NET 10` WPF companion dedicated solely to online media discovery, local transcoding/normalization, and chunked upload to JukePI Cloud.

* **`JukePI.DesktopImporter.Core` (`net10.0`):**
  * **Discovery Providers (`Providers/`):** `YtMusicProvider` (YouTube Music albums/playlists/tracks via `yt-dlp`), `ArdAudiothekProvider` (ARD Audiothek kids radio plays), `PodcastProvider` (iTunes Search + RSS feeds), `LibriVoxProvider` (public-domain audiobooks), `UniversalLinkProvider` (direct URL fallback), orchestrated by `MediaDiscoveryService`.
  * **Local Packaging Pipeline (`Services/`):** `ImportOrchestrator`, `MediaDownloader` (`192 kbps` MP3 for music, `128 kbps` MP3 for audiobooks, automatic chapter splitting), `CoverProcessor` (`SkiaSharp` `600×600` RGB + iTunes/MusicBrainz lookup), `ReplayGainService` (`ffmpeg` `ebur128` `-18.0 LUFS` + `AudioMetadataWriter`), `AlbumPackager` (local staging queue + `album.json` + SHA-256 manifest), `BinaryLocator` (resolves bundled `yt-dlp.exe`, `ffmpeg.exe`, `ffprobe.exe`, `deno.exe` from `resources/bin/`). Canonical NFC UID normalization uses `JukePI.Shared.Utils.NfcUtils`.
  * **Cloud Integration:** `SecretStore` encrypts Cloud URL + `jb_imp_...` token via **Windows DPAPI** (`CurrentUser`); `CloudTransportClient` queries `GET /api/importer/me` (quota, devices, `last_unknown_tag`) and uploads albums in `5 MiB` chunks with retry & cancellation to `/api/importer/uploads/*`.
* **`JukePI.DesktopImporter` (`net10.0-windows`, `AssemblyName: JukePIMediaImporter`):**
  * Dark theme (`Themes/DarkTheme.xaml`, `#12151C` / `#161A23` / `#1B202B` / `#2B7DE9`) with native Windows 11 dark titlebar (`Helpers/WindowDarkModeHelper.cs`).
  * Views (`Views/` + `ViewModels/`): `DiscoveryView` (search tabs + curated German kids recommendations + direct link), `AlbumDetailView` (cover editor, track editor, target boxes, **`⚡ Letzte Kachel übernehmen`**, live download/upload progress), `QueueView` (offline staging queue), `ConnectionDialog` (Cloud URL + `jb_imp_...` pairing).

---

## 7. Build, Test & Release Workflows

### Local Verification Commands

```powershell
# 1. Run entire solution test suite (247 tests total)
dotnet test JukePI.slnx

# Or run individual xUnit test suites:
dotnet test test/JukePI.Pi.Test                  # 98 tests
dotnet test test/JukePI.WebApp.Test              # 131 tests (SQLite/unit/integration; Postgres test skips unless JUKEPI_TEST_POSTGRES_CONNECTION is set)
dotnet test test/JukePI.DesktopImporter.Test     # 18 tests

# 2. Build Windows Desktop Media-Importer WPF app
dotnet build src/JukePI.DesktopImporter/JukePI.DesktopImporter.csproj

# 3. Docker image build (must run from repository root)
docker build -t jukepi-cloud:local .
```

### Releasing a New Raspberry Pi OTA Version

1. Bump `<Version>` in [`src/JukePI.Pi/JukePI.Pi.csproj`](src/JukePI.Pi/JukePI.Pi.csproj) (e.g., `<Version>3.3.2</Version>`).
2. Commit and push to `main` (or tag `vX.Y.Z`).
3. CI builds the Cloud Docker image (publishing `JukePI.Pi` for `linux-arm64` and packing `jukepi-pi-bundle.tar.gz` + `.sha256` + `bundle-manifest.json`), pushes to GHCR, and triggers the Dokploy deploy webhook.
4. Once the Cloud server restarts with the new image, connected Raspberry Pis immediately show an available OTA update in `Dashboard` and `Settings`.

### CI/CD Pipeline (`.github/workflows/build-and-release.yml`)

* **`docker-webapp` (`ubuntu-latest`):** Runs `JukePI.Pi.Test` and `JukePI.WebApp.Test` (`-c Release`) → builds & pushes multi-stage Docker image (root `Dockerfile`, `linux/amd64`) to `ghcr.io/<owner>/<repo>` → triggers `DOKPLOY_DEPLOY_URI` webhook on non-PR builds (when configured).
* **`postgres-tests` (`ubuntu-latest` + `postgres:16-alpine` service):** Runs `JukePI.WebApp.Test --filter "Category=Postgres"` against a live PostgreSQL 16 container (`JUKEPI_TEST_POSTGRES_CONNECTION`).
* **`desktop-windows` (`windows-latest`):** Runs `dotnet test test/JukePI.DesktopImporter.Test/JukePI.DesktopImporter.Test.csproj -c Release` → publishes self-contained `win-x64` WPF app (`src/JukePI.DesktopImporter/JukePI.DesktopImporter.csproj`) → downloads and bundles `yt-dlp.exe`, `ffmpeg.exe`, `ffprobe.exe`, `deno.exe` into `resources/bin/` → outputs `JukePIMediaImporter-<version>-win-x64.zip` + `.sha256`.
* **`release`:** Triggered on `v*` tag pushes (or `workflow_dispatch` with `release_tag`) to publish a GitHub Release with Docker pull reference and Windows ZIP assets.

---

## 8. AI Agent Engineering Rules & Invariants

1. **Strict Language & Localization Rules:**
   * **English only:** Source code, identifiers, docstrings, XML docs, comments, logs, test names, commit messages, config keys, and technical documentation (`PROJECT.md`, `INSTALL.md`, `docs/*`).
   * **Localized UI (`Locales/<lang>.json`):** All user-facing strings (Pi `800×480` UI, Cloud Blazor WebApp, Desktop Importer WPF UI) must be localized via embedded `Locales/<lang>.json` catalogs (`de` and `en` required with 1:1 key & placeholder parity verified by `LocaleCatalogValidator`; technical fallback `en`); never hardcode inline UI copy. Time-of-day strings remain strictly 24-hour `HH:mm` on disk/DB/wire and are formatted to `24h` / `12h` exclusively at the UI layer via `LocaleTimeFormatter`.
2. **Pi Hardware & Runtime Invariants:**
   * Every playback path (music, audiobook, radio, alarm, announcement, **and Spotify**) **must** pass through `VolumeScaler.VirtualToRealVolume(..., maxHardwareLimit)`.
   * Never open listening TCP/UDP ports reachable from the network on the Raspberry Pi, except for the documented optional Spotify (`spotify.enabled = true`) exceptions: loopback-only (`127.0.0.1:3678`) `go-librespot` control API and temporary LAN-only Zeroconf (`UDP 5353` + `TCP 5354`) while explicit linking mode is active (auto-timeout).
   * Keep touch targets on the `800×480` screen at `≥ 60×60 px` (`≥ 80 px` for alarm dismissal/snooze).
   * Persist local Pi JSON files (`config.json`, `alarms.json`, `album.json`, `statistics.json`, `device_credentials.json`) atomically via `PiPaths.WriteTextAtomic` (temp file + `Flush(flushToDisk: true)` + atomic `File.Move`).
   * Keep `.sh` scripts strictly LF (`\n`, no `\r\n`).
3. **Cloud & Security Invariants:**
   * Never store plaintext tokens (`jb_dev_...`, `jb_prov_...`, `jb_imp_...`) in the database (SQLite/PostgreSQL); store SHA-256 hashes only (`TokenCrypto`) and display raw tokens once at creation. Never store Spotify account credentials in the Cloud DB, logs, or backup ZIPs.
   * Enforce `HouseholdId` scoping on every Cloud service query, file download, WebSocket event, and backup operation.
   * Keep the root `Dockerfile` runtime image free of `yt-dlp`, `deno`, and `python3`.
   * Never commit credentials, `.env`, `appsettings.Development.json`, or real user media.
4. **OTA & Provisioning Preservation Invariants:**
   * OTA updates (`OtaUpdater.cs`) must validate SHA-256, block tar path traversal/symlinks/hardlinks/device nodes via `SafeExtractTarGz`, verify the bundle structure (`bin/`), and **never** overwrite `config.json`, `device_credentials.json`, `alarms.json`, `.installed_bundle_sha256`, `.applied_ota_migrations.json`, `uninstall.sh`, `spotify/`, `assets/` (including `assets/piper/`), `scripts/`, `music/`, or existing files in `alarms/`.
   * Whenever changing the Pi version, edit only `<Version>` in [`src/JukePI.Pi/JukePI.Pi.csproj`](src/JukePI.Pi/JukePI.Pi.csproj) — never hardcode version strings elsewhere.
5. **Documentation & Verification Discipline:**
   * Any change to setup scripts, Docker/VPS deployment, Auth/OIDC config, or hardware setup must also update [INSTALL.md](INSTALL.md).
   * Follow Conventional Commits (`feat:`, `fix:`, `refactor:`, `docs:`, `chore:`) and run the relevant .NET xUnit test suites (`test/JukePI.Pi.Test`, `test/JukePI.WebApp.Test`, `test/JukePI.DesktopImporter.Test`) before committing.
