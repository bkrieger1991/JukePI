# JoniBox Installation & Setup Guide

This document describes the complete setup procedures for both the **JoniBox Raspberry Pi 3B Player** (Milestone 1 Core) and the **Windows Admin PC** development/companion environment.

---

## 1. Raspberry Pi Setup (JoniBox Core)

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

Update the system and install `mpv`, Pygame, SPI/GPIO libraries, PipeWire audio, and Samba:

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

Install the `mfrc522` RC522 driver package into the system Python environment:

```bash
pip3 install mfrc522 --break-system-packages
```

### 1.6 Audio Subsystem & Display Configuration

- Route audio to the Raspberry Pi onboard 3.5mm headphone jack via `raspi-config` or PipeWire (`wpctl`) rather than `vc4-hdmi`.
- **Mandatory Pygame rule:** `SDL_AUDIODRIVER=dummy` is enforced inside `jonibox/main.py` and `jonibox/ui/renderer.py` so Pygame never opens a conflicting PipeWire/ALSA audio stream. Audio is played exclusively by `mpv` over `/tmp/mpvsocket`.
- Ensure the display USB touch cable is plugged into the data-capable Micro-USB port on the 5-inch LCD.

### 1.7 Directory Layout & Sample Album Structure

Deploy the repository under `/home/jonibox/` with the following layout:

```text
/home/jonibox/
├── jonibox/                  # Python package from this repository
├── config.json               # Persistent device configuration
├── music/                    # Media root (Samba share)
│   ├── idle_mascot.jpg       # Optional 250x250+ mascot graphic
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

### 1.8 Running JoniBox Manually

Run directly as the `jonibox` user with the display active:

```bash
cd /home/jonibox
DISPLAY=:0 SDL_AUDIODRIVER=dummy python3 /home/jonibox/jonibox/main.py
```

Press `ESC` or send `SIGTERM`/`SIGINT` (`Ctrl+C`) for graceful shutdown of the RFID thread, GPIO, `mpv`, and Pygame.

### 1.9 Systemd Service Setup (`jonibox.service`)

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
Environment=SDL_AUDIODRIVER=dummy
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

---

## 2. Windows Admin PC Setup (Development & Companion App Environment)

### 2.1 Python Environment

Install Python 3.10 or newer on Windows (ensure **"Add python.exe to PATH"** is checked) and create a virtual environment in the repository root:

```powershell
python -m venv .venv
.\.venv\Scripts\Activate.ps1
```

### 2.2 Running Automated Unit Tests (Milestone 1)

Install `pygame` (optional if running full UI locally on Windows; all core unit tests run with standard library `unittest`):

```powershell
python -m unittest discover -s tests -v
python -m compileall jonibox tests
```

### 2.3 Semi-Manual Raspberry Pi Deployment (`deploy.ps1`)

With SSH key authentication configured between Windows and the Raspberry Pi, deploy local changes in one command from PowerShell:

```powershell
.\deploy.ps1
```

Default target is `jonibox@musikbox.local` (`/home/jonibox`). You can override host, user, or flags as needed:

```powershell
# Deploy to a specific IP or hostname
.\deploy.ps1 -TargetHost 192.168.178.50 -User jonibox

# Or persist defaults in your environment
$env:JONIBOX_SSH_HOST = "192.168.178.50"
$env:JONIBOX_SSH_USER = "jonibox"
.\deploy.ps1

# Also overwrite the Pi's config.json with the local template
.\deploy.ps1 -OverwriteConfig

# Sync files without restarting the player process
.\deploy.ps1 -SkipRestart
```

Existing album folders under `/home/jonibox/music/` and existing `/home/jonibox/config.json` settings are preserved by default.

### 2.4 Companion App & SpotDL Dependencies (Preparation for Milestones 4 & 5)

Install FFmpeg (required by `spotdl`) and the Windows Companion App Python dependencies:

```powershell
winget install Gyan.FFmpeg
pip install customtkinter spotdl requests zeroconf pyinstaller
```

When the Windows Companion App is built in Milestones 4–5, standalone `.exe` packaging will use:

```powershell
pyinstaller --noconsole --onefile --name "JoniBoxManager" ...
```
