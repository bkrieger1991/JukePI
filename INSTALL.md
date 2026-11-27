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

The script idempotently installs missing `apt` and `pip3` packages (`mpv`, `pygame`, `pillow`, `fonts-noto-color-emoji`, `wlopm`, `wlr-randr`, `plymouth`, `plymouth-themes`, `mfrc522`, `fastapi`, `uvicorn`, `python-multipart`), enables SPI/audio, configures user groups (`spi`, `gpio`, `audio`, `input`, `video`, `render`, `netdev`, `tty`), sets up passwordless maintenance (`/etc/sudoers.d/jonibox`), configures **Silent Boot**, installs the custom **Plymouth boot splash (`jonibox`)**, strips the desktop taskbar/icons while setting the splash image as desktop wallpaper, configures the Samba `[Musik]` share, and installs/enables `jonibox.service` (including `WAYLAND_DISPLAY=wayland-0`).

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
  python3-pil \
  python3-pygame \
  fonts-noto-color-emoji \
  python3-pip \
  python3-spidev \
  python3-rpi.gpio \
  python3-lgpio \
  pipewire \
  pipewire-pulse \
  wlopm \
  x11-xserver-utils \
  samba \
  espeak-ng
```

*(Note: `espeak-ng` is optional and provides a lightweight fallback TTS engine for parent announcements; for natural neural German announcements on Raspberry Pi, install **Piper TTS** as described in Section 1.16. If no TTS engine is installed, JoniBox plays the notification chime and displays the fullscreen text banner cleanly.)*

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
- **Windows 10/11 SMB Music Share (`\\jonibox\Musik` / `\\<Pi-IP>\Musik`):** Modern Windows 10/11 blocks unauthenticated SMB2/3 guest logons (`AllowInsecureGuestAuth=0`) and Debian `/home/jonibox` defaults to `0700` permissions, causing Windows Explorer to prompt for credentials even when `guest ok = yes` is set. `jonibox-install.sh` and `scripts/setup_smb.sh` (`.\deploy.ps1 -FixSmb` from Windows, or `sudo /home/jonibox/scripts/setup_smb.sh` on the Pi) fix `/home/jonibox` (`0755`), configure `[global]` (`map to guest = Bad User`, `server min protocol = SMB2`) and `[Musik]`, and provision Samba account `jonibox` (default LAN password `jonibox`, override via `JONIBOX_SMB_PASSWORD`). When Windows Explorer prompts, enter username `jonibox` / password `jonibox` with **"Remember my credentials"**; `JoniBox Manager` connects automatically using these credentials.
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
curl -s http://localhost:8080/api/announce/presets | python3 -m json.tool
```

- **Smartphone Parent PWA (Milestones 9 & 11):**
  Parents can open `http://jonibox.local:8080/` (or `https://jonibox/` once Trusted Local HTTPS is enabled) directly in any smartphone browser—or open the QR pairing dialog via **„📱 Smartphone-App“** in `JoniBox Manager`. If `network.api_token` is configured, append `?token=<api_token>` on the first visit (saved automatically in browser `localStorage`).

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

### 1.13 Mobile Parent PWA, Trusted Local HTTPS & Alarm Clock (Milestone 11)

1. **Local Alarm Ringtones (`Alarms/`):**
   - Place `.mp3` ringtone files into `Alarms/` in the repository root. Running `.\deploy.ps1` synchronizes them automatically into `/home/jonibox/Alarms/` on the Raspberry Pi.
   - Alarms are persisted in `/home/jonibox/alarms.json`. If `Alarms/` is empty or an `.mp3` file is missing, JoniBox falls back to its built-in pure-Python chime automatically.

2. **Primary Blueprint: Trusted Local HTTPS (Local Root CA + Caddy Reverse Proxy):**
   Serving the PWA over trusted HTTPS unlocks Home Screen installation (`manifest.webmanifest` + root Service Worker `/sw.js`), native browser microphone recording (`MediaRecorder`), and Android Chrome Web NFC (`NDEFReader`).

   Run the idempotent setup script once on the Raspberry Pi:
   ```bash
   sudo /home/jonibox/scripts/setup_https.sh
   ```
   This installs `openssl` + `caddy`, creates `/etc/jonibox/certs/rootCA.crt` (ECDSA P-256, 10 years, private key `0600` never exposed), issues a **397-day** leaf certificate with SANs (`DNS:jonibox`, `DNS:jonibox.local`, and the Pi's LAN IP), configures Caddy on `:443 -> 127.0.0.1:8080` (keeping `/setup` reachable on `:80`), and enables `jonibox-cert-renew.timer` for monthly automatic renewal.

   **Parent Device Onboarding (One-Time per Phone/PC):**
   Open `http://jonibox.local/setup` (or `http://<pi-ip>:8080/setup`), download `jonibox-rootCA.crt`, and trust it once:
   - **iOS / iPadOS:** Tap *Allow* → *Settings → General → VPN & Device Management* (install profile) → *Settings → General → About → Certificate Trust Settings* (enable full trust). Then open `https://jonibox/` in Safari and tap *Share → Add to Home Screen*.
   - **Android (Chrome):** *Settings → Security → Encryption & credentials → Install a certificate → CA certificate* → choose `jonibox-rootCA.crt`. Then open `https://jonibox/` in Chrome and tap *Install app*.
   - **Windows:** Double-click `jonibox-rootCA.crt` → *Install Certificate → Local Machine → Trusted Root Certification Authorities*.

3. **Alternative Blueprint: Let's Encrypt DNS-01 (Zero Client CA Setup):**
   If you own a public domain (e.g. `jonibox.yourdomain.de`) and operate local DNS overrides (Fritz!Box DNS rebind / Pi-hole / AdGuard Home) pointing `jonibox.yourdomain.de` exclusively to the Pi's private LAN IP (no router port-forwarding needed), you can use Caddy with a DNS-01 provider module (e.g., Cloudflare/Hetzner) instead of the Local Root CA:
   ```caddyfile
   jonibox.yourdomain.de {
       tls {
           dns cloudflare {env.CF_API_TOKEN}
       }
       reverse_proxy 127.0.0.1:8080
   }
   ```
   Publicly trusted Let's Encrypt certificates then work immediately on all phones without installing any CA profile.

### 1.14 Library Editor & Smartphone PWA NFC Tagging (Milestone 12)

- **Optional `python3-pil` on Raspberry Pi:** `jonibox-install.sh` installs `python3-pil` so `PUT /api/library/{id}/cover` can crop and normalize uploaded smartphone cover photos to `600×600` RGB JPEGs directly (with a built-in Pygame fallback if Pillow is absent).
- **Tag-Free Upload → Smartphone NFC Tagging:** Parents can upload albums, audiobooks, or radio tiles from `JoniBox Manager` without entering a `tag_id`. Unassigned uploads appear in the PWA (`📚 Bibliothek` → **`⚠️ Ohne Kachel`**) and can be tagged via:
  - **Android Chrome (HTTPS PWA):** Tap **`📱 Kachel ans Handy halten`** (`NDEFReader`) and hold a blank NTAG213/215 tile to the phone's back.
  - **iOS Safari / Universal Fallback:** Tap **`⚡ Kachel auf JoniBox legen`** and place the tile onto the JoniBox reader (or paste a serial manually).
- **Full Desktop Library Editor (`JoniBox Manager`):** Click **`✏️ Bearbeiten`** next to any album in the library list to edit titles, artists, audiobook flags, cover artwork, NFC tag assignment, per-track display names, multi-station radio URLs, and saved progress/statistics.

### 1.15 Automatic Volume Normalization (Milestone 14)

- **Zero Additional Pi Dependencies:** Local album and audiobook normalization uses `mpv`'s built-in ReplayGain engine (`--replaygain`, `--replaygain-preamp`, `--replaygain-fallback`, `--replaygain-clip=no`) and live web radio leveling uses `mpv`'s built-in `lavfi` `dynaudnorm` filter chain. No additional `apt` or `pip` packages are required on the Raspberry Pi.
- **Configuration (`config.json`):** Settings live under `audio_normalization` (`enabled`, `mode`, `target_lufs`, `preamp_db`, `untagged_fallback_db`, `radio_leveling_enabled`, `radio_gain_db`, `prevent_clipping`) and take effect immediately without restarting `mpv`.

### 1.16 Natural Offline Voice Announcements with Piper TTS (Milestone 15)

Parent announcements use a local neural **Piper TTS** voice on the Raspberry Pi with automatic fallback (`piper` → `pico2wave` → `espeak-ng` → chime-only visual banner) and disk WAV caching for curated quick-announcement presets (`/tmp/jonibox_announce/cache/`). Large `.onnx` model files are kept out of git and routine `deploy.ps1` syncs.

1. **Automated One-Command Installation on Raspberry Pi:**
   Run the idempotent setup script after deploying (`.\deploy.ps1` copies `scripts/setup_piper.sh` to `/home/jonibox/scripts/`):
   ```bash
   # Installs Piper binary (aarch64 or armv7l) + de_DE-thorsten-medium.onnx:
   sudo /home/jonibox/scripts/setup_piper.sh

   # Optional: faster low-footprint voice for Raspberry Pi 3B, or install both:
   sudo /home/jonibox/scripts/setup_piper.sh --voice kerstin
   sudo /home/jonibox/scripts/setup_piper.sh --voice both
   ```

2. **Manual Installation (Alternative):**
   ```bash
   # 1. Download precompiled Piper binary for your Pi OS architecture:
   #    64-bit Bookworm: piper_linux_aarch64.tar.gz
   #    32-bit Bookworm: piper_linux_armv7l.tar.gz
   ARCH="$(uname -m)"
   if [ "$ARCH" = "aarch64" ]; then PKG="piper_linux_aarch64.tar.gz"; else PKG="piper_linux_armv7l.tar.gz"; fi
   sudo mkdir -p /opt/piper
   curl -fsSL "https://github.com/rhasspy/piper/releases/download/2023.11.14-2/${PKG}" | sudo tar -xz --strip-components=1 -C /opt/piper
   sudo ln -sf /opt/piper/piper /usr/local/bin/piper

   # 2. Download German voice model (.onnx + .onnx.json, v1.0.0 single-codepoint release) into /home/jonibox/assets/piper/:
   mkdir -p /home/jonibox/assets/piper
   curl -fsSL -o /home/jonibox/assets/piper/de_DE-thorsten-medium.onnx \
     https://huggingface.co/rhasspy/piper-voices/resolve/v1.0.0/de/de_DE/thorsten/medium/de_DE-thorsten-medium.onnx
   curl -fsSL -o /home/jonibox/assets/piper/de_DE-thorsten-medium.onnx.json \
     https://huggingface.co/rhasspy/piper-voices/resolve/v1.0.0/de/de_DE/thorsten/medium/de_DE-thorsten-medium.onnx.json

   # 3. Verify offline synthesis:
   printf 'Essen ist fertig!\n' | /usr/local/bin/piper \
     --model /home/jonibox/assets/piper/de_DE-thorsten-medium.onnx \
     --output_file /tmp/piper_test.wav && rm -f /tmp/piper_test.wav
   ```

3. **Troubleshooting (`Phonemes must be one codepoint`):**
   - C++ Piper (`2023.11.14-2`) requires the `v1.0.0` voice exports from `rhasspy/piper-voices`. Models downloaded from `main` (`piper 1.5.0`) contain multi-codepoint diphthong keys like `"aɪ"` in `phoneme_id_map` and fail with `Phonemes must be one codepoint (phoneme id map)`.
   - Re-running `sudo /home/jonibox/scripts/setup_piper.sh` automatically detects incompatible `.onnx.json` files on disk and replaces both `.onnx` and `.onnx.json` with the `v1.0.0` release (and `AnnouncementManager` also sanitizes multi-codepoint sidecar configs at runtime as a safeguard).

4. **Configuration (`config.json` & UI Settings):**
   - `announcement.tts_engine`: `"auto"` (default: `piper` → `pico2wave` → `espeak-ng` → chime-only), `"piper"`, `"pico2wave"`, `"espeak-ng"`, or `"chime_only"`.
   - `announcement.piper_model`: Path or filename under `/home/jonibox/assets/piper/` (defaults to `/home/jonibox/assets/piper/de_DE-thorsten-medium.onnx`; automatically falls back to another `.onnx` model such as `de_DE-kerstin-low.onnx` in that folder if present).
   - `announcement.piper_length_scale`: Speech rate (`0.5`–`2.0`, default `1.0`; smaller values speak slightly faster). Both engine selection and speech rate are adjustable in the Mobile PWA (`⚙️ Mehr`) and `JoniBox Manager`.

---

## 2. Windows Admin PC Setup (Development & Companion App Environment)

### 2.1 Python Environment

Install Python 3.10 or newer on Windows (ensure **"Add python.exe to PATH"** is checked) and create a virtual environment in the repository root:

```powershell
python -m venv .venv
.\.venv\Scripts\Activate.ps1
```

### 2.2 Installing Dependencies & Running Automated Tests (Milestones 1–6)

Install all Companion App, REST API, build, and test dependencies from [`requirements.txt`](requirements.txt) inside your virtual environment:

```powershell
pip install -r requirements.txt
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

# Repair/configure Samba [Musik] share & Windows 10/11 SMB credentials on an existing Pi
.\deploy.ps1 -FixSmb

# Also overwrite the Pi's config.json with the local template
.\deploy.ps1 -OverwriteConfig

# Sync files without restarting the player process
.\deploy.ps1 -SkipRestart
```

Existing album folders under `/home/jonibox/music/` and existing `/home/jonibox/config.json` settings are preserved by default.

### 2.4 Windows Companion App (`JoniBox Manager`) & SpotDL Dependencies

Install FFmpeg (required by `spotdl` in Milestone 5) and ensure the Python dependencies from [`requirements.txt`](requirements.txt) are installed in your virtual environment:

```powershell
winget install Gyan.FFmpeg
pip install -r requirements.txt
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

#### "All-in-One" Album, Local Folder & Web Radio Importer Workflow (Milestones 5 & 7)

Switch to the **„🎵 Alben-Upload“** tab in `JoniBox Manager` (or click **„🎵 Spotify-Album importieren“** on the dashboard):

1. **Spotify / Lokale Ordner:** Choose **„🎵 Spotify-Link“** (URL + `spotdl`) or **„📁 Lokales Verzeichnis“** (existing `.mp3`/`.ogg`/`.flac`/`.wav`/`.m4a` folder), inspect cover/metadata/tracks, optionally enable **„📖 Als Hörbuch markieren“**, assign or adopt the NFC tag, and deploy or stage locally. Newly imported albums are automatically analyzed via `ffmpeg` (`ebur128`) and losslessly tagged with ReplayGain 2.0 metadata via `mutagen` (target `-18.0 LUFS`, zero re-encoding). Use **„🔊 Bestehende Bibliothek normalisieren (ReplayGain)“** in the **„⚙️ Einstellungen“** tab to scan existing albums over SMB (`\\jonibox\Musik`).
2. **Webradio-Kacheln (Milestone 7):** Switch the source selector to **„📻 Webradio“**. Select a curated German kids' preset, search stations via `radio-browser.info`, or enter a direct `http://`/`https://` stream URL (`.mp3`, `.aac`, `.m3u`, `.pls`, `.m3u8`), test reachability via **„▶ Testen“**, optionally add additional stations for Prev/Next zapping, and deploy or stage locally. No additional Raspberry Pi OS or Windows pip dependencies are required beyond `mpv`, `requests`, and `Pillow`.

#### Building the Self-Contained All-in-One Windows Executable (`build_windows.ps1`)

Build a single standalone `dist\JoniBoxManager.exe` containing Python, all dependencies (`customtkinter`, `spotdl`, `yt-dlp`, `pillow`, `mutagen`, `zeroconf`), and `ffmpeg.exe` / `ffprobe.exe` so it runs on non-developer Windows PCs without installing Python or FFmpeg:

```powershell
.\build_windows.ps1
```

Optional flags:
- `-OneDir`: Builds an unpacked folder bundle (`dist\JoniBoxManager\JoniBoxManager.exe`) for faster startup.
- `-SkipTests`: Skips running the `unittest` suite before packaging.
