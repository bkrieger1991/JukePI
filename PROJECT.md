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
┌────────────────────────────────────────────────────────────────────────┐
│                          Windows Desktop App                           │
│  - Parent Admin GUI (Settings, Usage Limits, Status, Maintenance)     │
│  - Spotify & Local MP3 Importer, Offline Staging & Tag Provisioning    │
│  - Network Transfer Engine (REST API / SMB Upload)                     │
└───────────────────────────────────┬────────────────────────────────────┘
                                    │ Local Network (HTTP API / SMB)
                                    ▼
┌────────────────────────────────────────────────────────────────────────┐
│                        JoniBox (Raspberry Pi 3B)                       │
│                                                                        │
│   ┌───────────────────┐    ┌───────────────────┐   ┌───────────────┐   │
│   │   FastAPI Server  │    │   RFID Service    │   │ Config Manager│   │
│   │ (HTTP REST API)   │    │  (RC522 Polling)  │   │ (config.json) │   │
│   └─────────┬─────────┘    └─────────┬─────────┘   └───────┬───────┘   │
│             │                        │                     │           │
│             └────────────────┐       │       ┌─────────────┘           │
│                              ▼       ▼       ▼                         │
│                         ┌─────────────────────────┐                    │
│                         │   State Machine Core    │                    │
│                         └────────────┬────────────┘                    │
│                                      │                                 │
│                 ┌────────────────────┴────────────────────┐            │
│                 ▼                                         ▼            │
│   ┌───────────────────────────┐             ┌──────────────────────┐   │
│   │   Pygame Touch UI (Kiosk) │             │  MPV Audio Engine    │   │
│   │ - 800x480 Fullscreen      │             │ - IPC Unix Socket    │   │
│   │ - Idle Mascot / Player    │             │ - PipeWire / ALSA    │   │
│   │ - Touch Scrubbing Bar     │             │ - Position Tracking  │   │
│   └───────────────────────────┘             └──────────────────────┘   │
└────────────────────────────────────────────────────────────────────────┘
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
│   ├── audio_engine.py             # MPV IPC controller & volume mapper
│   ├── display_manager.py          # Backlight power & sleep timeout handler
│   ├── library_scanner.py          # Scans /home/jonibox/music for albums
│   ├── ui/
│   │   ├── __init__.py
│   │   ├── renderer.py             # Pygame main loop (800x480 fullscreen)
│   │   ├── screens/
│   │   │   ├── player_screen.py    # Active playback view (Cover, scrubbing, buttons)
│   │   │   ├── idle_screen.py      # Mascot cartoon view & bedtime notification
│   │   │   ├── unknown_tag_screen.py# Prompts user with new UID for assignment
│   │   │   └── error_screen.py     # Kid-friendly visual error presentation
│   │   └── widgets/
│   │       ├── progress_bar.py     # Interactive scrubbing slider
│   │       ├── touch_button.py     # Responsive tactile button component
│   │       └── volume_control.py   # Discreet touch volume adjustments
│   └── api/
│       ├── __init__.py
│       ├── server.py               # FastAPI application definition
│       └── routes/
│           ├── settings.py         # GET/POST configuration
│           ├── system.py           # Reboot, shutdown, service restart
│           ├── library.py          # Album list, metadata, upload handler
│           └── status.py           # Health, WiFi, current track, volume
├── music/                          # Samba share root (\\jonibox\Musik)
│   ├── idle_mascot_day.jpg         # Daytime idle mascot illustration
│   ├── idle_mascot_evening.jpg     # Evening/night idle mascot illustration
│   ├── bedtime_mascot.jpg          # Bedtime mascot illustration
│   └── <album_folders>/
│       ├── album.json              # Tag assignment & metadata
│       ├── cover.jpg               # High-res square cover
│       └── *.mp3                   # Audio tracks
├── config.json                     # Persistent configuration
└── assets/                         # System icons, fonts, fallback images
```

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
    "day_mascot_end": "17:00"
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
| `GET` | `/api/library` | List all available albums/radio tiles and tag assignments (see Section 12.5) | None |
| `POST` | `/api/library/rescan`| Force rescan of the music directory | None |
| `POST` | `/api/library/upload`| Upload new album or audio-less radio bundle (multipart ZIP or files; see Section 12.5) | Multipart form (`album.json`, cover, optional audio) |
| `DELETE`| `/api/library/{id}` | Delete an album from disk | None |
| `POST` | `/api/system/reboot` | Safely reboot the Raspberry Pi | None |
| `POST` | `/api/system/restart-player` | Restart the JoniBox Python UI process | None |

---

## 7. Windows Desktop Companion Application (`JoniBox Manager`)

The Windows application serves as the primary administration and content-management tool for parents. It eliminates all manual file-shuffling, terminal interaction, and hex-code typing through a unified "All-in-One" import pipeline.

### 7.1 Architecture & Framework Selection

* **Primary Framework:** **Python with CustomTkinter**
  * **Zero Language Bridge:** Native Python implementation allows direct synergy with `spotdl` and shared data models from the Raspberry Pi core.
  * **Modern Aesthetics:** Native dark-mode appearance matching contemporary audio software (rounded corners, smooth sliders, high-DPI scaling).
  * **Packaging:** Compiles into a single, standalone Windows `.exe` using `PyInstaller` (`--noconsole --onefile`).
* **Alternative Option:** `PySide6` (Qt for Python) if native OS styling or complex multi-threading (`QThread`) is preferred.
* **Network Protocol:** HTTP/REST to the JoniBox API on port 8080 + optional SMB direct file access (`\\jonibox\Musik`).
* **Auto-Discovery:** mDNS / Zeroconf resolving `http://jonibox.local:8080` or manual IP fallback.

### 7.2 The "All-in-One" Album Import Pipeline (Spotify, Local Directories & Offline Staging)

The core parent workflow supports both **Spotify sources** and **existing local audio directories** (with optional offline staging when the JoniBox is not currently on the network):

```
┌────────────────────────────────────────────────────────────────────────┐
│                          JoniBox Manager (Windows)                     │
│  Connection Status: ● JoniBox Connected (192.168.178.50)               │
├────────────────────────────────────────────────────────────────────────┤
│ 1. Quelle: [ 🎵 Spotify-Link | 📁 Lokales Verzeichnis ]                │
│    [ https://open.spotify.com/...  oder  C:\Musik\MeinAlbum          ] │
│    [ Metadaten laden ] ──► Cover, Titel, Interpret, Hörbuch & Tracks   │
│                                                                        │
│ 2. NFC-Kachel-Zuweisung:                                               │
│    [ 04A23B5C  (oder 7-Byte NFC-Tools Hex-Seriennummer)              ] │
│    [ ⚡ Letzte gescannte Kachel von Box übernehmen ]                   │
│                                                                        │
│ 3. Bereitstellung & Offline-Vorrat:                                    │
│    [ 🚀 Auf JoniBox übertragen ]  [ 💾 Lokal vorbereiten (ohne Box) ]  │
│    Progress: [████████████████████████░░░░] 78% (Downloading Track 9)  │
└────────────────────────────────────────────────────────────────────────┘
```

#### Detailed Pipeline Execution:
1. **Source Selection & Metadata Preview (`Spotify` or `Local Directory`):**
   * **Spotify Mode (`🎵 Spotify-Link`):** Accepts Spotify Album, Playlist, or Track URLs/URIs, fetches metadata via `spotdl` (with oEmbed fallback), and previews cover art, editable title/artist, the audiobook switch (*„📖 Als Hörbuch markieren“*), and an interactive track list with per-track selection/exclusion checkboxes (*„☑ Alle auswählen“* / *„☐ Auswahl aufheben“*).
   * **Local Directory Mode (`📁 Lokales Verzeichnis`, `scan_local_album_metadata()` / `run_local_import_pipeline()`):** Parents select an existing local folder containing `.mp3`, `.ogg`, `.flac`, `.wav`, or `.m4a` files (*„📂 Ordner wählen …“* / *„🔍 Metadaten einlesen“*). The importer:
     * Reads an existing `album.json` if present (pre-filling `tag_id`, `titel`, `interpret`, and `audiobook`).
     * Extracts ID3/Vorbis/MP4 tags and track durations via `mutagen` (falling back to filename/leading track-number parsing).
     * Resolves cover art from folder image files (`cover.jpg`, `cover.png`, `folder.jpg`, `Cover.jpg`) or embedded audio artwork (`APIC`, `covr`, Vorbis pictures).
     * Allows per-track inclusion/exclusion before copying so bonus/unwanted files can be skipped.
2. **NFC Tag Assignment (`normalize_tag_id()`):**
   * Supports one-click **"⚡ Letzte gescannte Kachel von Box übernehmen"** (`GET /api/status/last-unknown-tag`), direct JoniBox decimal IDs, and automatic conversion of **NFC Tools 7-byte or separated 4-byte hex serials** (e.g., `04:A2:3B:5C:12:34:56`) into `SimpleMFRC522` decimal IDs.
   * When staging offline (*„💾 Lokal vorbereiten“*), the tag ID is optional and can be assigned later upon deployment.
3. **Audio Acquisition & File Preparation:**
   * **Spotify:** Invokes `spotdl` as an asynchronous background subprocess with real-time stdout progress parsing, automatic per-track retries for rate-limited/failed tracks, and filtering of excluded tracks:
     ```bash
     spotdl download "<spotify_url>" --output "<temp_dir>/<album_slug>/{track-number} - {title}.{output-ext}"
     ```
   * **Local Directory:** Copies only the selected local audio files into the target package folder (`_copy_local_album_files()`) without re-downloading.
   * **Normalization (Both Modes):** Zero-pads/normalizes track filenames for deterministic `LibraryScanner` ordering (`normalize_track_filenames()`) and normalizes cover artwork into a square ≥500×500 RGB JPEG (`cover.jpg`), generating a clean fallback cover via `generate_fallback_cover_image()` if no artwork is present.
4. **Automated Package Assembly, Offline Staging & Deployment:**
   * Writes the compliant `album.json` into the package folder:
     ```json
     {
       "tag_id": "04A23B5C",
       "titel": "Die drei ??? - Das Gespensterschloss",
       "interpret": "Die drei ???",
       "audiobook": true
     }
     ```
   * **Offline Staging (*„💾 Lokal vorbereiten (ohne Box)“*):** Stages complete packages locally under `%LOCALAPPDATA%\JoniBoxManager\prepared_albums` (`~/.jonibox_manager/prepared_albums` on non-Windows) via `prepare_album_locally()` / `prepare_local_folder_locally()`. Prepared albums are listed in the **"Lokal vorbereitete Alben (Offline-Vorrat auf diesem PC)"** card (`list_prepared_albums()`), where they can be reloaded into the editor, assigned a tag and deployed (`deploy_prepared_album()`), or deleted (`delete_prepared_album()`).
   * **Transfer Options:**
     * *Direct SMB Transfer (Fastest):* Copies the completed folder directly to the mounted network share `\\jonibox\Musik\<album_slug>\`.
     * *REST API Upload:* Packages the folder into a zip payload and posts to `POST /api/library/upload`.
   * **Rescan Trigger:** Sends `POST /api/library/rescan` to the Pi. The new album is immediately playable.

### 7.3 Parent Admin Dashboard & Controls

Beyond album downloads, the Windows application controls all settings exposed by `config.json`:
1. **Volume Limiter:** Sets `max_hardware_limit` (e.g. 50% or 60%), capping the physical volume ceiling while keeping 0-100% visible on the child's screen.
2. **Bedtime / Usage Hours:** Configures allowed time windows (weekday vs. weekend morning/evening cutoffs) or disables restrictions entirely.
3. **Display Sleep Timeout:** Configures the inactivity duration (e.g. 5, 10, 15 minutes) before the screen turns off.
4. **Maintenance Actions:** One-click remote reboot, service restart, and live connection latency checks.

### 7.4 Cloud Relay Architecture Interface

To allow future remote administration (e.g., uploading new audiobooks from outside the home LAN):
* The network communication layer must be abstracted behind an interface / base class:
  ```python
  class IBoxTransport(ABC):
      @abstractmethod
      def get_status(self) -> dict: ...
      @abstractmethod
      def update_settings(self, settings: dict) -> bool: ...
      @abstractmethod
      def upload_album(self, folder_path: str, tag_id: str) -> bool: ...
  ```
* Initial implementation: `LocalNetworkTransport` (HTTP API + SMB).
* Future implementation: `CloudRelayTransport` (Encrypted WebSocket or secure MQTT relay).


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
     - **Windows Admin PC Setup:** Python environment, SpotDL dependencies (ffmpeg), PyInstaller build instructions.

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




