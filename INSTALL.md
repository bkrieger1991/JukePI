# JoniBox Installation & Setup Guide

This document describes the complete setup procedures for both the **JoniBox Raspberry Pi 3B Player** (Milestones 1–3 & 6) and the **Windows Admin PC** development/companion environment (`JoniBox Manager`, Milestones 4–5, including the "All-in-One" Spotify Importer).

---

## 1. Raspberry Pi Setup (JoniBox Core)

### Quick Automated Setup (`jonibox-install.sh`)

#### Fresh SD Card Installation (Step-by-Step)

1. **Flash the SD Card with Raspberry Pi Imager:**
   - **OS:** Select **Raspberry Pi OS (with desktop)** — Debian 12 Bookworm (32-bit or 64-bit).
   - **OS Customisation Settings:**
     - **Hostname:** `jonibox`
     - **Username & Password:** `jonibox` (Raspberry Pi OS configures passwordless `sudo` via `/etc/sudoers.d/010_pi-nopasswd` by default, allowing automated remote provisioning on first boot; if using an image without `010_pi-nopasswd`, run `./jonibox-install.sh` once via interactive SSH so `sudo` can prompt for the password).
     - **Wireless LAN:** Enter your Wi-Fi credentials and set country code (e.g., `DE`).
     - **Services:** Enable **SSH** (preferably **Allow public-key authentication only** with your Windows SSH public key).
   - Boot the Pi with the flashed SD card and wait ~1–2 minutes for initial expansion and network startup.

2. **Provision from Windows in One Command (Recommended):**
   From the repository root on your Windows PC, run **without** `-KioskOnly` so all system packages, Python libraries, hardware interfaces, Samba, silent boot, Plymouth splash, and kiosk services are installed:
   ```powershell
   .\deploy.ps1 -Provision

   # If mDNS (jonibox.local) does not resolve yet on first boot, pass the Pi's IP:
   .\deploy.ps1 -TargetHost 192.168.178.50 -Provision
   ```
   *(Alternative directly on the Pi via SSH after copying the repository to `/home/jonibox`):*
   ```bash
   chmod +x /home/jonibox/jonibox-install.sh
   /home/jonibox/jonibox-install.sh

   # Fast re-run on an already provisioned Pi (skips apt/pip checks, applies kiosk/boot polish):
   /home/jonibox/jonibox-install.sh --kiosk-only
   ```

3. **Reboot Once After Initial Setup:**
   When `jonibox-install.sh` finishes a fresh setup, it reports `REBOOT REQUIRED` because SPI, group memberships, `config.txt`/`cmdline.txt`, and the Plymouth initramfs were updated. Reboot once via SSH (`ssh jonibox@jonibox "sudo reboot"`): after rebooting, the device displays the custom JoniBox boot splash and enters the full-screen kiosk automatically.

The script idempotently installs missing `apt` and `pip3` packages (`mpv`, `pygame`, `wlopm`, `wlr-randr`, `plymouth`, `plymouth-themes`, `mfrc522`, `fastapi`, `uvicorn`, `python-multipart`), enables SPI/audio, configures user groups (`spi`, `gpio`, `audio`, `input`, `video`, `render`, `netdev`, `tty`), sets up passwordless maintenance (`/etc/sudoers.d/jonibox`), configures **Silent Boot**, installs the custom **Plymouth boot splash (`jonibox`)**, strips the desktop taskbar/icons while setting the splash image as desktop wallpaper, configures the Samba `[Musik]` share, and installs/enables `jonibox.service` (including `WAYLAND_DISPLAY=wayland-0`).

### 1.1 Supported Hardware & OS
- **Board:** Raspberry Pi 3B
- **Operating System:** Raspberry Pi OS (Debian 12 Bookworm, 32-bit or 64-bit)
- **Display:** 5-inch IPS Capacitive Touchscreen (800x480 via HDMI + USB Touch)
- **NFC Reader:** RC522 (13.56 MHz SPI) with NTAG213 / NTAG215 tiles
- **Audio Output:** Onboard 3.5mm jack -> Ground Loop Isolator -> PAM8403 Amp -> Speakers

### 1.2 RC522 Hardware Wiring (GPIO Pins 17–24)

> **Warning:** Always connect the RC522 `VCC` pin to **3.3V (Pin 17)**. Connecting to 5V will permanently damage the module.

| RPi Physical Pin | RPi Function | RC522 Pin |
|---|---|---|
| Pin 17 | 3.3V Power | 3.3V (VCC) |
| Pin 18 | GPIO 24 | *Unconnected* |
| Pin 19 | GPIO 10 (SPI0 MOSI) | MOSI |
| Pin 20 | Ground (GND) | GND |
| Pin 21 | GPIO 9 (SPI0 MISO) | MISO |
| Pin 22 | GPIO 25 | RST |
| Pin 23 | GPIO 11 (SPI0 SCLK) | SCK |
| Pin 24 | GPIO 8 (SPI0 CE0) | SDA / NSS |

*The `IRQ` pin on the RC522 remains unconnected.*

### 1.3 System Packages & Audio Dependencies

Update the system and install `mpv`, Pygame, SPI/GPIO libraries, PipeWire audio, display power tools (`wlopm`, `x11-xserver-utils`), and Samba:

```bash
sudo apt update && sudo apt upgrade -y
sudo apt install -y \
  mpv \
  python3-pygame \
  python3-pip \
  python3-spidev \
  python3-rpi.gpio \
  python3-lgpio \
  pipewire \
  pipewire-pulse \
  wlopm \
  x11-xserver-utils \
  samba
```

### 1.4 Enable SPI & Configure Permissions

Enable the SPI0 hardware interface and ensure the `jonibox` user belongs to the `spi`, `gpio`, and `audio` groups:

```bash
sudo raspi-config nonint do_spi 0
sudo usermod -aG spi,gpio,audio jonibox
```

Verify that the SPI device node is present (after rebooting if SPI was newly enabled):

```bash
ls -l /dev/spidev0.*
```

Expected output includes `/dev/spidev0.0`.

### 1.5 Python Library Installation

Install the `mfrc522` RC522 driver package and the FastAPI/Uvicorn REST backend dependencies into the system Python environment:

```bash
pip3 install mfrc522 fastapi uvicorn python-multipart --break-system-packages
```

### 1.6 Audio Subsystem & Display Configuration

- Route audio to the Raspberry Pi onboard 3.5mm headphone jack via `raspi-config` or PipeWire (`wpctl`) rather than `vc4-hdmi`.
- **Mandatory Pygame rule:** `SDL_AUDIODRIVER=dummy` is enforced inside `jonibox/main.py` and `jonibox/ui/renderer.py` so Pygame never opens a conflicting PipeWire/ALSA audio stream. Audio is played exclusively by `mpv` over `/tmp/mpvsocket`.
- Ensure the display USB touch cable is plugged into the data-capable Micro-USB port on the 5-inch LCD.
- **Display Sleep Backlight Control:** `DisplayManager` automatically tries `wlopm` (Wayland), `vcgencmd display_power` (Raspberry Pi firmware), and `xset dpms` (X11) when entering or waking from inactivity sleep.

### 1.7 Directory Layout & Sample Album Structure

Deploy the repository under `/home/jonibox/` with the following layout:

```text
/home/jonibox/
├── jonibox/                  # Python package from this repository
├── config.json               # Persistent device configuration
├── music/                    # Media root (Samba share)
│   ├── idle_mascot_day.jpg   # Optional daytime idle mascot graphic
│   ├── idle_mascot_evening.jpg # Optional evening idle mascot graphic
│   ├── bedtime_mascot.jpg    # Optional bedtime mascot graphic
│   └── Beispiel_Album/
│       ├── album.json
│       ├── cover.jpg
│       └── 01 - Track.mp3
└── assets/
```

Create the directories if they do not exist yet:

```bash
mkdir -p /home/jonibox/music /home/jonibox/assets
```

Example `/home/jonibox/music/Beispiel_Album/album.json`:

```json
{
  "tag_id": "123456789012",
  "titel": "Die drei ??? - Das Gespensterschloss",
  "interpret": "Die drei ???"
}
```

### 1.8 Milestone 2 Settings (`config.json`)

The settings engine in `/home/jonibox/config.json` controls parental limits and playback behavior:

- `volume.max_hardware_limit`: Maximum real `mpv` percentage (1–100). The child's UI always shows 0–100% virtual volume scaled linearly onto this ceiling.
- `playback.grace_period_seconds`: Seconds to keep the locked player view visible after removing a tile before transitioning to `IDLE` while retaining the exact resume position.
- `display.idle_timeout_seconds` & `display.sleep_mode_enabled`: Inactivity duration without playback or touch before powering off the screen backlight (woken immediately by any tap or NFC tile).
- `display.day_mascot_start` & `display.day_mascot_end`: 24-hour `HH:MM` window (default `08:00`–`17:00`) during which `idle_mascot_day.jpg` is shown on the idle screen instead of `idle_mascot_evening.jpg`.
- `usage_limits`: Set `enabled: true` to enforce weekday (`morning_start` / `evening_end`) and weekend (`weekend_morning_start` / `weekend_evening_end`) listening windows, blocking playback and showing the German bedtime screen outside allowed hours.

### 1.9 Running JoniBox Manually

Run directly as the `jonibox` user with the display active:

```bash
cd /home/jonibox
DISPLAY=:0 SDL_AUDIODRIVER=dummy python3 /home/jonibox/jonibox/main.py
```

Press `ESC` or send `SIGTERM`/`SIGINT` (`Ctrl+C`) for graceful shutdown of the RFID thread, GPIO, `mpv`, and Pygame.

### 1.10 Systemd Service Setup (`jonibox.service`)

Create `/etc/systemd/system/jonibox.service`:

```ini
[Unit]
Description=JoniBox Jukebox Kiosk Application
After=network.target sound.target pipewire.service systemd-user-sessions.service graphical.target lightdm.service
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
ExecStartPre=-/usr/bin/pkill -f wf-panel-pi
ExecStartPre=-/usr/bin/pkill -f lxpanel
ExecStart=/usr/bin/python3 /home/jonibox/jonibox/main.py
Restart=always
RestartSec=2
StandardOutput=journal
StandardError=journal

[Install]
WantedBy=graphical.target
```

Reload and enable the service:

```bash
sudo systemctl daemon-reload
sudo systemctl enable jonibox.service
sudo systemctl start jonibox.service
```

Check live logs:

```bash
journalctl -u jonibox.service -f
```

### 1.11 REST Backend API & Maintenance Permissions (Milestone 3)

JoniBox automatically starts an asynchronous FastAPI/Uvicorn REST server in a background thread alongside the Pygame kiosk and `mpv` player (default port `8080` configured via `network.api_port` in `/home/jonibox/config.json`).

- **Optional API Token Authentication:** By default, `network.api_token` is `""` (open LAN access). If you configure a non-empty token string in `config.json`, clients must send either `Authorization: Bearer <token>` or `X-API-Token: <token>`.
- **Passwordless System Maintenance (`sudoers`):** To allow `POST /api/system/reboot`, `POST /api/system/shutdown`, and `POST /api/system/restart-player` to run `systemctl` as the `jonibox` user without a password prompt, create `/etc/sudoers.d/jonibox`:

```bash
sudo tee /etc/sudoers.d/jonibox >/dev/null <<'EOF'
jonibox ALL=(ALL) NOPASSWD: /usr/bin/systemctl reboot, /usr/bin/systemctl poweroff, /usr/bin/systemctl restart jonibox.service
EOF
sudo chmod 0440 /etc/sudoers.d/jonibox
sudo visudo -c
```

- **Verify REST Endpoints via `curl`:**

```bash
curl -s http://localhost:8080/api/status | python3 -m json.tool
curl -s http://localhost:8080/api/status/last-unknown-tag
curl -s http://localhost:8080/api/settings | python3 -m json.tool
curl -s http://localhost:8080/api/library | python3 -m json.tool
curl -s -X POST http://localhost:8080/api/library/rescan
```

### 1.12 Appliance Polish, Silent Boot & Kiosk Mode (Milestone 6)

All Milestone 6 appliance steps are automated idempotently by `./jonibox-install.sh` (or remotely from Windows via `.\deploy.ps1 -Provision -KioskOnly`). Re-running the script checks current system state and only applies missing changes.

1. **Silent Boot (`config.txt` & `cmdline.txt`):**
   - `/boot/firmware/config.txt` (or `/boot/config.txt`): Sets `disable_splash=1` (removes GPU rainbow square) and `avoid_warnings=1` (suppresses on-screen firmware warnings). A one-time backup `*.bak.jonibox` is created before the first edit.
   - `/boot/firmware/cmdline.txt` (single-line preserved): Replaces `console=tty1` with `console=tty3` and ensures `quiet splash loglevel=3 logo.nologo vt.global_cursor_default=0 plymouth.ignore-serial-consoles`.
   - `getty@tty1.service` is disabled so no Linux login prompt flickers before the display session starts.

2. **Custom Plymouth Boot Splash (`jonibox`):**
   - Installs `plymouth` and `plymouth-themes`.
   - Normalizes `assets/jonibox_splash.png` to 800×480 (`splash.png`) inside `/usr/share/plymouth/themes/jonibox/` together with `jonibox.plymouth` and `jonibox.script`.
   - Runs `plymouth-set-default-theme -R jonibox` only when the theme files changed or `jonibox` is not yet the active theme.

3. **Desktop Strip-Down & Seamless Splash Wallpaper:**
   - Configures `pcmanfm` (`desktop-items-0.conf`, `desktop-items-HDMI-A-1.conf`, `default/desktop-items-0.conf`) to hide all desktop icons (`show_trash=0`, `show_mounts=0`, `show_documents=0`, `show_wm_menu=0`) and display `assets/jonibox_splash_800x480.png` as a stretched full-screen wallpaper.
   - Suppresses the taskbar/panel across Bookworm compositors/sessions (`~/.config/wayfire.ini`, `~/.config/labwc/autostart`, `~/.config/lxsession/LXDE-pi/autostart`) while keeping `pcmanfm --desktop` and `wlopm`/`wlr-randr` display sleep intact.
   - `UIRenderer` renders `jonibox_splash.png` immediately upon creating the Pygame fullscreen window so Plymouth -> Desktop -> Pygame transitions share the exact same image without black flicker.

4. **Appliance Verification Checklist:**
   ```bash
   # 1. Verify silent boot parameters (must be one single line)
   cat /boot/firmware/cmdline.txt
   grep -E '^(disable_splash|avoid_warnings|dtparam=(spi|audio))=' /boot/firmware/config.txt

   # 2. Verify active Plymouth theme
   plymouth-set-default-theme

   # 3. Verify SPI, groups, sudoers & service health
   ls -l /dev/spidev0.*
   id jonibox
   sudo -n systemctl status jonibox.service --no-pager

   # 4. Reboot and confirm: custom JoniBox splash -> seamless JoniBox Pygame UI, zero Linux text/taskbar
   sudo reboot
   ```

---

## 2. Windows Admin PC Setup (Development & Companion App Environment)

### 2.1 Python Environment

Install Python 3.10 or newer on Windows (ensure **"Add python.exe to PATH"** is checked) and create a virtual environment in the repository root:

```powershell
python -m venv .venv
.\.venv\Scripts\Activate.ps1
```

### 2.2 Running Automated Unit & Integration Tests (Milestones 1–6)

Install the REST API and Companion App dependencies inside your virtual environment (plus `pygame` if running the full Pi UI locally on Windows):

```powershell
pip install fastapi uvicorn python-multipart httpx customtkinter requests zeroconf pillow mutagen spotdl
python -m unittest discover -s tests -v
python -m compileall jonibox jonibox_manager tests
```

### 2.3 Semi-Manual Raspberry Pi Deployment (`deploy.ps1`)

With SSH key authentication configured between Windows and the Raspberry Pi, deploy local changes in one command from PowerShell:

```powershell
.\deploy.ps1
```

Default target is `jonibox@jonibox.local` (`/home/jonibox`). You can override host, user, or flags as needed:

```powershell
# Deploy to a specific IP or hostname
.\deploy.ps1 -TargetHost 192.168.178.50 -User jonibox

# Or persist defaults in your environment
$env:JONIBOX_SSH_HOST = "192.168.178.50"
$env:JONIBOX_SSH_USER = "jonibox"
.\deploy.ps1

# Deploy AND run the idempotent jonibox-install.sh provisioning script on the Pi
.\deploy.ps1 -Provision

# Deploy AND quickly apply Milestone 6 kiosk/boot polish (skipping apt/pip checks)
.\deploy.ps1 -Provision -KioskOnly

# Also overwrite the Pi's config.json with the local template
.\deploy.ps1 -OverwriteConfig

# Sync files without restarting the player process
.\deploy.ps1 -SkipRestart
```

Existing album folders under `/home/jonibox/music/` and existing `/home/jonibox/config.json` settings are preserved by default.

### 2.4 Windows Companion App (`JoniBox Manager`) & SpotDL Dependencies

Install FFmpeg (required by `spotdl` in Milestone 5) and the Windows Companion App Python dependencies:

```powershell
winget install Gyan.FFmpeg
pip install customtkinter spotdl pillow mutagen requests zeroconf pyinstaller
```

Verify that FFmpeg and `spotdl` are available on the terminal (if FFmpeg is missing after installing via `winget`, reopen PowerShell or let `spotdl` download a local FFmpeg binary):

```powershell
ffmpeg -version
spotdl --version
# Optional fallback if FFmpeg is not on PATH:
spotdl --download-ffmpeg
```

#### Launching `JoniBox Manager` from Python

Run the desktop admin client from the repository root (uses mDNS auto-discovery for `jonibox.local:8080` by default):

```powershell
python -m jonibox_manager
```

Or specify target host, port, and optional API token explicitly:

```powershell
python jonibox_manager/main.py --host 192.168.178.50 --port 8080 --token "<api-token>"
```

#### "All-in-One" Spotify Importer Workflow (Milestone 5)

Switch to the **„🎵 Spotify-Album-Importer“** tab in `JoniBox Manager` (or click **„🎵 Spotify-Album importieren“** on the dashboard):

1. **Spotify-Quelle & Vorschau:** Paste a Spotify album or playlist URL (`https://open.spotify.com/album/...` or `playlist/...`) and click **„🔍 Metadaten laden“** to inspect the cover artwork, title, artist, and track list.
2. **NFC-Kachel zuweisen:** Place a new unassigned resin tile on the JoniBox and click **„⚡ Letzte gescannte Kachel von Box übernehmen“** (`GET /api/status/last-unknown-tag`) or type the UID manually.
3. **Download & Bereitstellung:** Choose the transfer mode (**Automatisch**, **REST-API Upload (HTTP ZIP)** via `POST /api/library/upload`, or **Direkter SMB-Transfer** to `\\jonibox\Musik`) and click **„🚀 Album herunterladen & auf JoniBox übertragen“**. The app downloads MP3 tracks via `spotdl` with a live progress bar, normalizes `cover.jpg` (>= 500x500 px) and `album.json`, deploys the folder, and triggers `POST /api/library/rescan`.

#### Building the Self-Contained All-in-One Windows Executable (`build_windows.ps1`)

Build a single standalone `dist\JoniBoxManager.exe` containing Python, all dependencies (`customtkinter`, `spotdl`, `yt-dlp`, `pillow`, `mutagen`, `zeroconf`), and `ffmpeg.exe` / `ffprobe.exe` so it runs on non-developer Windows PCs without installing Python or FFmpeg:

```powershell
.\build_windows.ps1
```

Optional flags:
- `-OneDir`: Builds an unpacked folder bundle (`dist\JoniBoxManager\JoniBoxManager.exe`) for faster startup.
- `-SkipTests`: Skips running the `unittest` suite before packaging.
