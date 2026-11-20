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
│  - Spotify Album Downloader & Tag Provisioning                         │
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
| `GET` | `/api/status` | Current system health, player state, WiFi status | None |
| `GET` | `/api/settings` | Read current `config.json` | None |
| `POST` | `/api/settings` | Update configuration settings | JSON object (partial or complete) |
| `GET` | `/api/library` | List all available albums and tag assignments | None |
| `POST` | `/api/library/rescan`| Force rescan of the music directory | None |
| `POST` | `/api/library/upload`| Upload new album bundle (multipart ZIP or files) | Multipart form (`album.json`, cover, audio) |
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

### 7.2 The "All-in-One" Spotify Import Pipeline

The core parent workflow is executed in three frictionless steps:

```
┌────────────────────────────────────────────────────────────────────────┐
│                          JoniBox Manager (Windows)                     │
│  Connection Status: ● JoniBox Connected (192.168.178.50)               │
├────────────────────────────────────────────────────────────────────────┤
│ 1. Spotify Source:                                                     │
│    [ https://open.spotify.com/album/4xK1...                          ] │
│    [ Load Metadata ] ──► Displays Cover, Title, Artist & Track List    │
│                                                                        │
│ 2. NFC Tag Assignment:                                                 │
│    [ 04A23B5C                                                        ] │
│    [ ⚡ Adopt Last Scanned Tag from Box ]  <-- One-Click Auto-Fill     │
│                                                                        │
│ 3. Automated Processing:                                               │
│    [ 🚀 Download Album & Deploy to JoniBox ]                           │
│    Progress: [████████████████████████░░░░] 78% (Downloading Track 9)  │
└────────────────────────────────────────────────────────────────────────┘
```

#### Detailed Pipeline Execution:
1. **Metadata Preview & Validation:**
   * Parent pastes a Spotify Album or Playlist URL.
   * The app fetches album metadata (Title, Artist, Track count, high-res 600x600 cover artwork) for visual confirmation.
2. **NFC Tag Assignment ("Adopt Last Scanned Tag" Feature):**
   * Eliminates manual typing of hex UIDs.
   * The parent taps a new resin album tile onto the JoniBox in the room; the box registers the unassigned UID in memory.
   * In the Windows App, clicking **"Adopt Last Scanned Tag"** queries `GET /api/status/last-unknown-tag` from the Pi and automatically populates the input field.
3. **Download Execution via SpotDL CLI Subprocess:**
   * The app invokes `spotdl` as an asynchronous background subprocess:
     ```bash
     spotdl download "<spotify_url>" --output "<temp_dir>/<album_slug>/{track-number} - {title}.{output-ext}"
     ```
   * The stdout stream is parsed in real time to drive the GUI progress bar without locking the UI thread.
   * Cover image is normalized and saved as `cover.jpg` (minimum 500x500 px).
4. **Automated Package Assembly & Deployment:**
   * The app writes the compliant `album.json` directly into the album folder:
     ```json
     {
       "tag_id": "04A23B5C",
       "titel": "Die drei ??? - Das Gespensterschloss",
       "interpret": "Die drei ???"
     }
     ```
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

### Milestone 5: Windows Companion App - "All-in-One" Spotify Importer [DONE]
* Build the automated album provisioning pipeline inside the Windows app:
  - Input: Spotify album/playlist URL.
  - Preview: Fetches album title, artist, track count, and cover art.
  - Tag assignment: Manual UID input or one-click **"⚡ Adopt Last Scanned Tag"** fetching from the Pi API.
  - Downloader: Asynchronous background execution of `spotdl` CLI with real-time progress bar.
  - Package assembly: Automatically writes `album.json` and standardizes `cover.jpg`.
  - Deployment: Direct copy to SMB share `\\jonibox\Musik\<folder>\` (or REST upload) followed by rescan trigger.
* **Exit Criteria:** Pasting a Spotify link and clicking deploy produces a fully functional, playable album on the JoniBox.

### Milestone 6: Final Appliance Polish & Kiosk Deployment (Raspberry Pi) [DONE]
* Configure the Raspberry Pi as a dedicated, silent consumer appliance:
  - Setup `jonibox.service` with auto-restart on boot. (was already done - but check the service anyway)
  - Configure silent boot in `cmdline.txt` and `config.txt` (disable rainbow screen, kernel logs, blinking cursor).
  - Install and configure custom Plymouth boot splash screen.
  - Disable standard desktop taskbar/desktop environment (direct boot into kiosk).
* Complete the full setup checklist in `INSTALL.md`.
* **Exit Criteria:** Powering on the device shows only the custom boot logo before directly entering the JoniBox full-screen kiosk; zero Linux text visible.


