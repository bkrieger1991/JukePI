# JoniBox Installation & Setup Guide

This guide covers the complete production and development setup for the **3-part JoniBox Cloud Architecture**:

1. **JoniBox Cloud Server (`cloud/`)** — `.NET 10 LTS` ASP.NET Core + Blazor InteractiveServer + MudBlazor, PostgreSQL 16, Keycloak (OIDC), Docker on VPS (handles local uploads, web radio, live control, alarms, voice announcements, 5 GiB household library, cloud backups, and resumable Pi sync).
2. **JoniBox Raspberry Pi 3B Player (`jonibox/`)** — Offline-first Python kiosk with a slim outgoing `WSS` + `HTTPS` Device Agent (**no FastAPI, no open ports, no Samba, no local Caddy/CA certificates**).
3. **JoniBox Media Importer (`desktop-v2/`)** — Slim `.NET 10` WPF Windows companion app for online media discovery & local downloading (YouTube Music, ARD Audiothek, Podcasts, LibriVox, Direct Links using your home IP) with local ReplayGain 2.0 normalization and chunked upload to the Cloud Server.

---

## 1. Raspberry Pi Setup – Schnellstart (1-Befehl-Installation aus der Cloud-WebApp)

Ein frisch geflashter Raspberry Pi 3B wird mit **einem einzigen Terminal-Befehl aus deiner JoniBox Cloud WebApp** vollständig eingerichtet (Systempakete, App-Paket direkt vom eigenen Cloud-Server, Kiosk-Modus, Silent Boot, Plymouth, Piper TTS) und automatisch mit deinem Haushalt gekoppelt – **kein GitHub-Zugriff, kein `git` und kein manuelles Kopieren auf dem Pi erforderlich**.

### 1.1 SD-Karte flashen (Raspberry Pi Imager)
1. **OS wählen:** **Raspberry Pi OS (with desktop)** — Debian 12 Bookworm (32-bit oder 64-bit).
2. **OS-Anpassungen (Customisation):**
   - **Hostname:** z. B. `jonibox`
   - **Benutzername & Passwort:** z. B. `jonibox` *(jeder beliebige Benutzername wie `pi` wird ebenfalls automatisch erkannt)*
   - **WLAN:** Heimnetzwerk & Länderkennung (z. B. `DE`) eintragen
   - **Dienste:** **SSH aktivieren**
3. SD-Karte einlegen, Raspberry Pi starten und ~1–2 Minuten auf den Erststart warten.

### 1.2 Installations-Befehl in der Cloud-WebApp erzeugen
1. Öffne deine JoniBox Cloud WebApp im Browser und gehe auf **Box koppeln** (`/pair`).
2. Wähle den Tab **„Neue Box einrichten“**.
3. Vergib einen Namen (z. B. *„Kinderzimmer“*), belasse optional **Piper TTS** und **Automatischer Neustart** aktiviert und klicke **„Installations-Befehl generieren“**.
4. Kopiere den angezeigten Einzeiler:
   ```bash
   curl -fsSL https://jonibox.example.com/api/setup/bootstrap.sh | bash -s -- --token jb_prov_XXXX --server https://jonibox.example.com
   ```
   *(Das einmalige Provisioning-Token `jb_prov_...` ist standardmäßig 60 Minuten gültig, wird erst beim finalen Claim verbraucht und niemals in URL-Query-Parametern übertragen.)*

### 1.3 Einmalig auf dem Raspberry Pi ausführen
1. Verbinde dich per SSH mit dem Pi (z. B. `ssh jonibox@jonibox.local`) und füge den kopierten Befehl ein.
2. Das Bootstrap-Skript führt vollautomatisch alle Schritte aus:
   - Pre-Flight-Prüfung & Fail-Fast-Validierung des Tokens (`POST /api/setup/validate`)
   - Download & SHA-256-Verifikation des App-Pakets direkt vom eigenen Cloud-Server (`GET /api/setup/bundle.tar.gz`)
   - Idempotentes System-, Hardware- (SPI/Audio), Silent-Boot-, Plymouth-, Kiosk- & `systemd`-Setup (`jonibox-install.sh`)
   - Installation von Piper TTS inkl. deutscher Stimme `de_DE-thorsten-medium` (bei Netzwerkproblemen Fallback auf `espeak-ng`/Gong ohne Abbruch)
   - Automatische Kopplung (`POST /api/setup/claim`) und Speicherung von `device_credentials.json` (`chmod 0600`)
   - 10-Sekunden-Countdown (mit `Ctrl+C` abbrechbar) und automatischer Neustart direkt in den Kiosk-Modus
3. Die WebApp-Seite `/pair` zeigt den Fortschritt live an (*Gekoppelt* → **● Online**). Eine bereits installierte oder entkoppelte Box lässt sich jederzeit weiterhin über Tab 2 (**„Vorhandene Box koppeln (Code / QR)“**) bzw. QR-Scan (`/pair?code=...`) neu koppeln.

---

## 2. JoniBox Cloud Server Setup (VPS Docker + PostgreSQL + Keycloak)

### 2.1 Architecture & Prerequisites
- **VPS / Linux Server** with Docker Engine + Docker Compose v2 (`docker compose`).
- **PostgreSQL 16** (either an existing PostgreSQL instance on the VPS — recommended — or the built-in `postgres` Docker service via `--profile local-db` for local dev).
- **Keycloak** realm with an OpenID Connect (OIDC) client.
- **Public HTTPS Domain** (e.g., `https://jonibox.example.com`). Public HTTPS automatically enables PWA installation, mobile `MediaRecorder` voice announcements, and Android Chrome Web NFC (`NDEFReader`) without installing custom CA certificates.

> **Important architectural boundary:** The Cloud Server intentionally does **not** include `yt-dlp`, `deno`, or `python3`. Only `ffmpeg`/`ffprobe` (for ReplayGain 2.0 and `.m4b` chapter splitting on local browser uploads) and `libfontconfig1`/`fonts-dejavu-core` (for `SkiaSharp` fallback covers) are installed in the slim Docker runtime image.

### 2.2 PostgreSQL Setup on Existing VPS
Create a dedicated database and user in your existing VPS PostgreSQL instance:

```sql
CREATE USER jonibox WITH PASSWORD 'replace-with-strong-password';
CREATE DATABASE jonibox OWNER jonibox;
GRANT ALL PRIVILEGES ON DATABASE jonibox TO jonibox;
```

Ensure PostgreSQL accepts connections from the Docker bridge (`host.docker.internal` / Docker subnet) in `postgresql.conf` (`listen_addresses`) and `pg_hba.conf`. EF Core applies all database migrations automatically on startup when `Database__AutoMigrate=true`.

### 2.3 Keycloak OpenID Connect Client Setup
In your Keycloak Admin Console (target realm, e.g. `jonibox`):

1. **Create Client:**
   - **Client type:** `OpenID Connect`
   - **Client ID:** `jonibox-cloud`
   - **Client authentication:** `On` (Confidential Client — copy the generated Client Secret) or `Off` (Public Client with PKCE)
   - **Standard flow:** `Enabled` (Authorization Code + PKCE)
   - **Valid redirect URIs:**
     - `https://jonibox.example.com/signin-oidc`
     - `https://localhost:5001/signin-oidc` *(optional, for local development)*
   - **Valid post logout redirect URIs:**
     - `https://jonibox.example.com/signout-callback-oidc`
     - `https://localhost:5001/signout-callback-oidc` *(optional, for local development)*
2. **Realm Settings → Login:** Disable **User registration** so only manually created or invited parent accounts can sign in.
3. **Household Provisioning:** The first login automatically provisions a `User` and a `Household` with a **5 GiB** default storage quota (`Storage__DefaultQuotaBytes=5368709120`). To add a second parent to the same household, generate a one-time 24h invite link (`/invite/{token}`) under **Einstellungen → Haushalt & Speicher**.

### 2.4 Configure `cloud/.env`
Copy the template and fill in your real production values (**never commit `cloud/.env` to Git**):

```bash
cd cloud
cp .env.example .env
chmod 600 .env
```

Key environment variables in `cloud/.env`:

```dotenv
JONIBOX_DOMAIN=jonibox.example.com
Cloud__PublicBaseUrl=https://jonibox.example.com
WEB_HTTP_PORT=8080
ASPNETCORE_ENVIRONMENT=Production

# Production VPS PostgreSQL via host-gateway:
ConnectionStrings__Default=Host=host.docker.internal;Port=5432;Database=jonibox;Username=jonibox;Password=replace-with-strong-password
Database__AutoMigrate=true

# Keycloak OIDC:
Keycloak__Authority=https://auth.example.com/realms/jonibox
Keycloak__ClientId=jonibox-cloud
Keycloak__ClientSecret=replace-with-keycloak-client-secret
Keycloak__RequireHttpsMetadata=true

# Default 5 GiB household storage quota:
Storage__DefaultQuotaBytes=5368709120
```

### 2.5 Start the Docker Stack
> **Pi Bundle Packaging:** `cloud/docker-compose.yml` uses the repository root (`context: ..`, `dockerfile: cloud/Dockerfile`) as Docker build context. Every `docker compose up -d --build` run inside `cloud/` automatically builds the self-contained Pi application bundle (`jonibox-pi-bundle.tar.gz`, `.sha256`, `bundle-manifest.json`, and `bootstrap-pi.sh`) into `/app/pi-bundle` inside the runtime container so `/pair` and `/api/setup/*` serve the exact matching Pi release automatically.

- **Production behind an existing VPS Reverse Proxy (Nginx / Traefik / Caddy):**
  ```bash
  cd cloud
  docker compose up -d --build
  ```
  Proxy `https://jonibox.example.com` to `http://127.0.0.1:8080` with:
  - `X-Forwarded-For` and `X-Forwarded-Proto` headers enabled
  - **WebSocket Upgrade support** (`Upgrade` / `Connection` headers + long read timeout `>= 3600s`) for Blazor (`/_blazor`) and the Pi Device Gateway (`/ws/device`)
  - Request body limit `>= 64 MB` (for 5 MiB chunked uploads, voice recordings, and backup ZIP imports)

- **Production using the bundled Caddy container (automatic Let's Encrypt HTTPS):**
  ```bash
  cd cloud
  docker compose --profile caddy up -d --build
  ```

- **Local Development (with bundled PostgreSQL 16 container):**
  ```bash
  cd cloud
  docker compose --profile local-db up -d postgres
  dotnet run --project src/JoniBox.Cloud.Web/JoniBox.Cloud.Web.csproj
  ```

Verify container health:
```bash
curl -fsS http://127.0.0.1:8080/health
```

### 2.6 Cloud Backups & Data Sovereignty
- **Compact Household/Device Backup (WebApp):** Open **Einstellungen → Backup & Export** to download a compact `.zip` backup (`GET /api/backup/export`) containing all device configurations, alarms, album/radio metadata, cover images, NFC tag assignments, audiobook resume positions, and listening statistics (without heavy audio files). Restore anytime via **Backup wiederherstellen** (`POST /api/backup/import`) — including mapping a single-box backup onto a newly re-paired Raspberry Pi after an SD card swap.
- **Full VPS Backup:** Periodically back up the PostgreSQL `jonibox` database (`pg_dump`) and the Docker volumes `storage_data` (`/data/storage`) and `dp_keys` (`/data/dpkeys`).

---

## 3. Raspberry Pi 3B Hardware, Kiosk-Details & Manuelles Entwickler-Provisioning

The Raspberry Pi runs **no local web server, no FastAPI, no Samba share, and no local TLS certificates**. All communication to the Cloud Server is outbound (`WSS /ws/device` + resumable `HTTPS` Range downloads). Once synced, playback, alarms, bedtime limits, and local Piper TTS announcements work **100 % offline** even without Wi-Fi.

### 3.1 Supported Hardware & OS
- **Board:** Raspberry Pi 3B
- **Operating System:** Raspberry Pi OS (with desktop) — Debian 12 Bookworm (32-bit or 64-bit)
- **Display:** 5-inch IPS Capacitive Touchscreen (800×480 via HDMI + USB Touch)
- **NFC Reader:** RC522 (13.56 MHz SPI) with NTAG213 / NTAG215 tiles
- **Audio Output:** Onboard 3.5mm jack → Ground Loop Isolator → PAM8403 Amp → Speakers

### 3.2 RC522 Hardware Wiring (GPIO Pins 17–24)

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

### 3.3 Alternative: Manuelles Entwickler-Provisioning per SSH (`deploy.ps1` / `jonibox-install.sh`)

> **Hinweis:** Für Endanwender und frische SD-Karten ist der **1-Befehl-Schnellstart aus Abschnitt 1** der empfohlene Weg. Der folgende Abschnitt richtet sich an Entwickler, die lokale Änderungen direkt von Windows per SSH auf einen Raspberry Pi deployen möchten.

1. **Flash the SD Card with Raspberry Pi Imager:**
   - **OS:** Select **Raspberry Pi OS (with desktop)** — Debian 12 Bookworm.
   - **OS Customisation:**
     - **Hostname:** `jonibox`
     - **Username & Password:** `jonibox`
     - **Wireless LAN:** Enter your Wi-Fi credentials and country code (e.g., `DE`).
     - **Services:** Enable **SSH** (public-key authentication recommended).
   - Boot the Pi and wait ~1–2 minutes for first-boot setup.

2. **Provision from Windows in One Command (Recommended):**
   From the repository root on your Windows PC, run `deploy.ps1` with `-Provision` and your Cloud Server URL:
   ```powershell
   .\deploy.ps1 -TargetHost 192.168.178.50 -CloudServerUrl https://jonibox.example.com -Provision
   ```
   *(Alternative directly on the Pi via SSH after copying the repository to `/home/jonibox`):*
   ```bash
   chmod +x /home/jonibox/jonibox-install.sh
   /home/jonibox/jonibox-install.sh

   # Fast re-run on an already provisioned Pi (skips apt/pip checks, applies kiosk/boot polish):
   /home/jonibox/jonibox-install.sh --kiosk-only
   ```

3. **Reboot Once After Initial Setup:**
   When `jonibox-install.sh` finishes a fresh setup, it reports `REBOOT REQUIRED` because SPI, user groups, `config.txt`/`cmdline.txt`, and Plymouth initramfs were updated:
   ```bash
   ssh jonibox@192.168.178.50 "sudo reboot"
   ```

4. **Pair the JoniBox with Your Cloud Household:**
   - On first start without `device_credentials.json`, the Pi displays the **800×480 Pairing Screen** with a large QR code and a 6-digit code (`XXX-XXX`).
   - Scan the QR code with your smartphone (or open `https://jonibox.example.com/pair` in any browser), sign in via Keycloak, name your box (e.g., *„Kinderzimmer“*), and confirm.
   - The Pi receives its one-time device token, saves `/home/jonibox/device_credentials.json` (`chmod 600`), connects via `WSS /ws/device`, and appears **Online** in the Cloud WebApp.
   - To unpair later, click **„JoniBox aus Haushalt entkoppeln“** in the WebApp (immediately resets the Pi back to the Pairing Screen) or run `python3 -m jonibox.cloud.unpair` / `.\deploy.ps1 -Unpair`.

### 3.4 System & Python Dependencies (Automated by `jonibox-install.sh`)
`jonibox-install.sh` idempotently installs only the minimal runtime packages:
- **System (`apt`):** `mpv`, `python3`, `python3-pip`, `python3-pil`, `python3-pygame`, `fonts-noto-color-emoji`, `python3-spidev`, `python3-rpi.gpio`, `python3-lgpio`, `pipewire`, `pipewire-pulse`, `wireplumber`, `wlopm`, `wlr-randr`, `x11-xserver-utils`, `wireless-tools`, `plymouth`, `plymouth-themes` (plus optional `espeak-ng`, `libttspico-utils`).
- **Python (`pip3`):** `mfrc522`, `httpx`, `websockets`, `segno` (matching [`requirements.txt`](requirements.txt)).
- **Hardware & Groups:** Enables SPI/audio (`dtparam=spi=on`, `dtparam=audio=on`), adds `jonibox` to `spi,gpio,audio,input,video,render,netdev,tty`, and configures passwordless maintenance in `/etc/sudoers.d/jonibox` (`reboot`, `poweroff`, `restart jonibox.service`).

### 3.5 Audio Subsystem, ReplayGain 2.0 & Local Alarms
- **Mandatory Pygame rule:** `SDL_AUDIODRIVER=dummy` is enforced inside `jonibox/main.py` and `jonibox/ui/renderer.py` so Pygame never opens a conflicting audio stream. Audio is played exclusively by `mpv` over `/tmp/mpvsocket` via the onboard 3.5mm jack.
- **ReplayGain 2.0:** Uses `mpv`'s built-in ReplayGain engine (`-18.0 LUFS` target, `audio_normalization` in `config.json`) and `dynaudnorm` leveling for web radio streams — zero extra dependencies on the Pi.
- **Local Alarm Ringtones (`Alarms/`):** Place `.mp3` ringtone files into `Alarms/` in the repository root. `.\deploy.ps1` syncs them to `/home/jonibox/Alarms/`; the Pi reports available ringtones to the Cloud in `DEVICE_HELLO` so parents can select them in **Wecker**. Alarms are persisted locally in `/home/jonibox/alarms.json` and trigger reliably even offline.

### 3.6 Natural Offline Voice Announcements with Piper TTS
Parent TTS announcements synthesize offline on the Pi using **Piper TTS** with automatic fallback (`piper` → `pico2wave` → `espeak-ng` → chime-only visual banner) and WAV preset caching in `/tmp/jonibox_announce/cache/`:

```bash
# Installs Piper binary (aarch64 or armv7l) + de_DE-thorsten-medium.onnx (v1.0.0 single-codepoint release):
sudo /home/jonibox/scripts/setup_piper.sh

# Optional: faster low-footprint voice for Raspberry Pi 3B, or install both:
sudo /home/jonibox/scripts/setup_piper.sh --voice kerstin
sudo /home/jonibox/scripts/setup_piper.sh --voice both
```

### 3.7 Appliance Polish, Silent Boot & Kiosk Mode
All kiosk appliance steps are automated idempotently by `./jonibox-install.sh` (or remotely via `.\deploy.ps1 -Provision -KioskOnly`):

1. **Silent Boot (`config.txt` & `cmdline.txt`):**
   - `/boot/firmware/config.txt` (or `/boot/config.txt`): Sets `disable_splash=1` and `avoid_warnings=1`.
   - `/boot/firmware/cmdline.txt` (single-line preserved): Replaces `console=tty1` with `console=tty3` and ensures `quiet splash loglevel=3 logo.nologo vt.global_cursor_default=0 plymouth.ignore-serial-consoles`.
   - Disables `getty@tty1.service` so no Linux login prompt flickers at boot.
2. **Custom Plymouth Boot Splash (`jonibox`):**
   - Normalizes `assets/jonibox_splash.png` to 800×480 in `/usr/share/plymouth/themes/jonibox/` and activates it via `plymouth-set-default-theme -R jonibox`.
3. **Desktop Strip-Down & Seamless Splash Wallpaper:**
   - Hides desktop icons (`pcmanfm`) and taskbars (`wayfire.ini`, `labwc/autostart`, `lxsession/LXDE-pi/autostart`) while setting `jonibox_splash_800x480.png` as wallpaper so Plymouth → Desktop → Pygame transition is seamless.
4. **Systemd Service (`jonibox.service`):**
   - Installed and enabled automatically under `/etc/systemd/system/jonibox.service`. View live logs with `journalctl -u jonibox.service -f`.

#### Appliance Verification Checklist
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

# 4. Verify NO legacy open listening ports on the Pi
ss -tlnp | grep -E ':8080|:443|:445' || echo "Clean: no legacy local API/SMB ports open"

# 5. Reboot and confirm: custom JoniBox splash -> seamless JoniBox Pygame UI, zero Linux text/taskbar
sudo reboot
```

---

## 4. Windows Desktop Media-Importer (`desktop-v2/`) & Developer Setup

Online media sources (YouTube Music, ARD Audiothek, Podcasts/RSS, LibriVox, Direct Links) are downloaded locally on your Windows PC using your home internet connection, normalized with ReplayGain 2.0 (`-18.0 LUFS`), and uploaded in 5 MiB chunks into your Cloud household library.

### 4.1 Prerequisites on Windows
- **.NET 10 SDK** (`net10.0` / `net10.0-windows`)
- **Python 3.10+** (only for Pi syntax checks in `deploy.ps1` and running the Python Pi unit test suite)
- **External Media Binaries (`ffmpeg.exe`, `ffprobe.exe`, `yt-dlp.exe`):**
  `yt-dlp.exe` is already committed in `desktop-v2\resources\bin\yt-dlp.exe` and copied automatically on build/publish. For `ffmpeg.exe` / `ffprobe.exe`:
  ```powershell
  winget install Gyan.FFmpeg
  ```
  Alternatively, place `ffmpeg.exe` and `ffprobe.exe` (and optionally `deno.exe`) into `desktop-v2\resources\bin\` (detected automatically by `BinaryLocator`).

### 4.2 Building, Running & Pairing the Desktop Media-Importer (`desktop-v2/`)
```powershell
# Run Desktop Importer unit tests
dotnet test desktop-v2/JoniBox.Importer.sln

# Start the WPF Desktop Media-Importer
dotnet run --project desktop-v2/src/JoniBox.Importer.Wpf/JoniBox.Importer.Wpf.csproj

# Optional: publish standalone Windows release build
dotnet publish desktop-v2/src/JoniBox.Importer.Wpf/JoniBox.Importer.Wpf.csproj -c Release -r win-x64 --self-contained false -o dist/JoniBoxMediaImporter
```

**Pairing with JoniBox Cloud:**
1. Open the JoniBox Cloud WebApp → **Einstellungen → Desktop-Importer**.
2. Copy the **Cloud-Server-URL** and create a new personal Importer Token (`jb_imp_...`).
3. Click **„Verbinden“** in the Desktop Media-Importer header bar and paste both values. Credentials are stored encrypted via Windows DPAPI under `%LOCALAPPDATA%\JoniBoxImporter\`.
4. Browse YouTube Music / ARD Audiothek / Podcasts / LibriVox / Direct Links, customize cover & tracks, optionally pick target JoniBox(es) and click **„⚡ Letzte Kachel übernehmen“**, and click **„In die Cloud hochladen“**.

### 4.3 Deploying Raspberry Pi Code Updates (`deploy.ps1`)
`deploy.ps1` performs a local Python syntax pre-flight check, packages only the Pi runtime (`jonibox/`, `assets/`, `Alarms/`, `scripts/`, `requirements.txt`, `jonibox-install.sh`, mascot images), and updates the Raspberry Pi via SSH while preserving `/home/jonibox/music/`, `config.json`, and `device_credentials.json`:

```powershell
# Standard code + Alarms/ update
.\deploy.ps1 -TargetHost 192.168.178.50

# Update Cloud Server URL and re-pair the Pi
.\deploy.ps1 -TargetHost 192.168.178.50 -CloudServerUrl https://jonibox.example.com -Unpair

# Deploy AND run full idempotent provisioning (jonibox-install.sh)
.\deploy.ps1 -TargetHost 192.168.178.50 -Provision

# Fast kiosk/boot polish without apt/pip checks
.\deploy.ps1 -TargetHost 192.168.178.50 -Provision -KioskOnly

# Overwrite Pi config.json with local template or skip restart
.\deploy.ps1 -TargetHost 192.168.178.50 -OverwriteConfig
.\deploy.ps1 -TargetHost 192.168.178.50 -SkipRestart
```

### 4.4 Running All Automated Test Suites
```powershell
# 1. Cloud Server (.NET 10 xUnit)
dotnet test cloud/JoniBox.Cloud.sln

# 2. Desktop Media-Importer (.NET 10 xUnit)
dotnet test desktop-v2/JoniBox.Importer.sln

# 3. Raspberry Pi Core & Cloud Agent (Python unittest)
python -m venv .venv
.\.venv\Scripts\pip.exe install -r requirements.txt
.\.venv\Scripts\python.exe -m unittest discover -s tests -v
```
