# JukePI Installation & Setup Guide

This guide covers the complete production and development setup for the **3-part JukePI Cloud Architecture**:

1. **JukePI Cloud Server (`src/JukePI.WebApp`)** — `.NET 10 LTS` ASP.NET Core + Blazor Server + MudBlazor 9, **SQLite by default** (`/data/jukepi.db`) or optional PostgreSQL 16, **built-in Local Auth by default** (or optional OIDC), Docker on VPS (handles local uploads, web radio, live control, alarms, voice announcements, 5 GiB household library, cloud backups, and resumable Pi sync).
2. **JukePI Raspberry Pi 3B Player (`src/JukePI.Pi`)** — Offline-first `.NET 10` + Avalonia (`11.2.5`) `linux-arm64` kiosk appliance with a slim outgoing `WSS` + `HTTPS` Device Agent (**no local web server, no open ports, no Samba, no local Caddy/CA certificates**).
3. **JukePI Media Importer (`src/JukePI.DesktopImporter` + `.Core`)** — Slim `.NET 10` WPF Windows companion app (`JukePIMediaImporter`) for online media discovery & local downloading (YouTube Music, ARD Audiothek, Podcasts, LibriVox, Direct Links using your home IP) with local ReplayGain 2.0 normalization and chunked upload to the Cloud Server.

---

## 1. Raspberry Pi Setup — Quick Start (1-Command Setup from Cloud WebApp)

A freshly flashed 64-bit Raspberry Pi 3B can be provisioned completely with **a single terminal command generated in your JukePI Cloud WebApp** (OS packages, self-contained `linux-arm64` app bundle fetched directly from your own Cloud server, kiosk mode, silent boot, Plymouth, Piper TTS) and automatically paired with your household — **no GitHub access, no `git`, and no manual file copying on the Pi required**.

### 1.1 Flash the SD Card (Raspberry Pi Imager)
1. **Choose OS:** **Raspberry Pi OS (with desktop)** — Debian 12 Bookworm (**64-bit**).
2. **OS Customisation:**
   - **Hostname:** e.g., `jukepi`
   - **Username & Password:** e.g., `jukepi` *(any username such as `pi` is also auto-detected)*
   - **Wireless LAN:** Enter your Wi-Fi credentials and country code (e.g., `DE`)
   - **Services:** Enable **SSH**
3. Insert the SD card, power on the Raspberry Pi, and wait ~1–2 minutes for first-boot initialization.

### 1.2 Generate the Install Command in the Cloud WebApp
1. Open your JukePI Cloud WebApp in a browser and navigate to **Box koppeln** (`/pair`).
2. Select the **„Neue Box einrichten“** tab.
3. Enter a device name (e.g., *Kids Room* / *Kinderzimmer*), leave **Reboot automatically** enabled if desired, and optionally toggle **Spotify support (`go-librespot`)** (`--with-spotify`, off by default), then click **Generate setup command**.
4. Copy the generated one-liner:
   ```bash
   curl -fsSL https://jukepi.example.com/api/setup/bootstrap.sh | bash -s -- --token jb_prov_XXXX --server https://jukepi.example.com
   ```
   *(The one-time provisioning token `jb_prov_...` is valid for 60 minutes by default, is consumed only upon final claim, and is never passed in URL query parameters.)*

### 1.3 Run Once on the Raspberry Pi
1. Connect to the Pi via SSH (e.g., `ssh jukepi@jukepi.local`) and paste the copied command.
2. The bootstrap script executes all steps automatically:
   - Preflight check & fail-fast token validation (`POST /api/setup/validate`)
   - Download & SHA-256 verification of the Pi bundle directly from your Cloud server (`GET /api/setup/bundle.tar.gz`)
   - Idempotent system, hardware (SPI/audio), silent boot, Plymouth, kiosk, and `systemd` setup (`jukepi-install.sh`) into `/opt/jukepi` (application & config) and `/var/lib/jukepi` (media & alarms)
   - Optional installation of `go-librespot` (`--with-spotify`, off by default and also auto-installed on-demand when Spotify is enabled later in WebApp settings)
   - Automatic pairing (`POST /api/setup/claim`) and storage of `/opt/jukepi/device_credentials.json` (`chmod 0600`), seeding `ui.language` and `ui.time_format` from the household defaults
   - 10-second countdown (cancellable via `Ctrl+C`) and automatic reboot directly into kiosk mode
3. The WebApp `/pair` page shows live progress (*Paired* → **● Online**). An already installed or unpaired box can be re-paired anytime via Tab 2 (**Pair existing box (Code / QR)**) or QR scan (`/pair?code=...`).
4. To cleanly remove JukePI from the Raspberry Pi later and restore stock OS boot/desktop behavior, run `sudo /opt/jukepi/uninstall.sh` (supports `--keep-data` and `--reboot`).

---

## 2. JukePI Cloud Server Setup (VPS Docker + SQLite / Optional PostgreSQL + Local Auth / OIDC)

### 2.1 Architecture & Prerequisites
- **VPS / Linux Server** with Docker Engine + Docker Compose v2 (`docker compose`).
- **Database:** Embedded **SQLite** is enabled by default (`Database__Provider=Sqlite`, `Data Source=/data/jukepi.db` inside the single `jukepi_data:/data` volume) — **zero external database setup required**. External **PostgreSQL 16** (or the bundled `postgres` Docker service via `--profile postgres`) remains supported as an opt-in option.
- **Authentication:** Built-in **Local Accounts** (`Auth__Mode=Local`, PBKDF2 password hashing, Cookie sessions, rate limiting & lockout) are enabled by default — **no external Identity Provider required**. External **OIDC** (Keycloak, Authentik, Pocket ID, etc.) remains supported via `Auth__Mode=Oidc`.
- **Public HTTPS Domain** (e.g., `https://jukepi.example.com`). Public HTTPS automatically enables PWA installation, mobile `MediaRecorder` voice announcements, and Android Chrome Web NFC (`NDEFReader`) without installing custom CA certificates.

> **Important architectural boundary:** The Cloud Server intentionally does **not** include `yt-dlp`, `deno`, or `python3`. Only `ffmpeg`/`ffprobe` (for ReplayGain 2.0 and `.m4b` chapter splitting on local browser uploads) and `libfontconfig1`/`fonts-dejavu-core` (for `SkiaSharp` fallback covers) are installed in the slim Docker runtime image.

### 2.2 Quick Start (SQLite — Zero External Database)
By default, `docker-compose.yml` uses `Database__Provider=Sqlite` and stores the database (`/data/jukepi.db`), media storage (`/data/storage`), and DataProtection keys (`/data/dpkeys`) in the single persistent `jukepi_data:/data` volume. EF Core applies SQLite migrations automatically on startup (`Database__AutoMigrate=true`) with WAL mode, `PRAGMA foreign_keys=ON`, and `busy_timeout=5000`.

### 2.3 Optional: PostgreSQL Setup (External VPS or `--profile postgres`)
If you prefer PostgreSQL 16 (or are **upgrading an existing PostgreSQL installation**), keep/set `Database__Provider=Postgres` and configure `ConnectionStrings__Default`:

1. **Existing VPS PostgreSQL instance:**
   ```sql
   CREATE USER jukepi WITH PASSWORD 'replace-with-strong-password';
   CREATE DATABASE jukepi OWNER jukepi;
   GRANT ALL PRIVILEGES ON DATABASE jukepi TO jukepi;
   ```
   Ensure PostgreSQL accepts connections from the Docker bridge (`host.docker.internal` / Docker subnet) in `postgresql.conf` (`listen_addresses`) and `pg_hba.conf`. EF Core applies all PostgreSQL migrations automatically when `Database__AutoMigrate=true`.
   > **Upgrading from an earlier version that used PostgreSQL:** Simply set `Database__Provider=Postgres` in `.env` alongside your existing PostgreSQL `ConnectionStrings__Default` — your existing database and schema continue working without changes. Or export a household backup ZIP from the old instance and import it into a fresh SQLite instance.

2. **Bundled PostgreSQL Docker service:**
   Set `Database__Provider=Postgres` and `ConnectionStrings__Default=Host=postgres;Port=5432;Database=jukepi;Username=jukepi;Password=changeme` in `.env`, then start Compose with `--profile postgres`.

### 2.4 Authentication Setup

#### Quick Start: Local Auth (Default, Zero External IdP)
1. Start JukePI with `Auth__Mode=Local` (default).
2. Open `https://jukepi.example.com` in a browser — you are automatically redirected to `/setup`.
3. Create the first parent/administrator account and your default **5 GiB** `Household`. Once created, `/setup` is permanently disabled.
4. Public self-registration is disabled by default (`Auth__Local__AllowRegistration=false`). To add a second parent to the same household, generate a one-time 24h invite link (`/invite/{token}`) under **Einstellungen → Haushalt & Speicher**; they can register via `/register?invite={token}` or sign in with an existing account.
5. **Password Reset:** Logged-in users can change their password and household Owners/Admins can reset member passwords under **Einstellungen → Haushalt & Speicher → Passwort & Konten**. For an emergency admin lockout recovery, temporarily set `Auth__Local__EmergencyResetEmail` and `Auth__Local__EmergencyResetPassword`, restart the container, verify login, and **remove both variables immediately**.

#### Advanced: OIDC (Keycloak / Authentik / Pocket ID / etc.)
To delegate authentication to an external OpenID Connect provider instead of local accounts:
1. **Create an OIDC Client** in your Identity Provider:
   - **Client type:** `OpenID Connect` (Confidential Client or Public Client with PKCE)
   - **Standard flow:** `Enabled` (Authorization Code + PKCE)
   - **Valid redirect URIs:** `https://jukepi.example.com/signin-oidc` *(plus `https://localhost:5001/signin-oidc` for local dev)*
   - **Valid post logout redirect URIs:** `https://jukepi.example.com/signout-callback-oidc` *(plus `https://localhost:5001/signout-callback-oidc` for local dev)*
   - Disable self-registration in your IdP if you only want invited/manual parent accounts.
2. **Configure `.env`:**
   ```dotenv
   Auth__Mode=Oidc
   Auth__Oidc__Authority=https://auth.example.com/realms/jukepi
   Auth__Oidc__ClientId=jukepi-cloud
   Auth__Oidc__ClientSecret=replace-with-oidc-client-secret
   Auth__Oidc__Scopes=openid profile email
   Auth__Oidc__RequireHttpsMetadata=true
   ```
   > **Breaking change from earlier Keycloak-only releases:** Legacy `Keycloak__*` configuration keys are no longer read. Migrate existing `Keycloak__*` variables to `Auth__Mode=Oidc` and `Auth__Oidc__*`. Existing `Users` rows are preserved automatically via EF Core migration (`OidcSub` → `AuthSubject` with `AuthProvider = 'oidc'`).
3. **Household Provisioning:** The first OIDC login JIT-provisions a `User` and a **5 GiB** `Household` (`Storage__DefaultQuotaBytes=5368709120`), or redeems a pending 24h `/invite/{token}`.

### 2.5 Configure `.env` in Repository Root
Copy the template from the repository root and fill in your real production values (**never commit `.env` to Git**):

```bash
cp .env.example .env
chmod 600 .env
```

Key environment variables in `.env`:

```dotenv
JUKEPI_DOMAIN=jukepi.example.com
Cloud__PublicBaseUrl=https://jukepi.example.com
WEB_HTTP_PORT=8080
ASPNETCORE_ENVIRONMENT=Production

# Default SQLite database (zero external dependencies):
Database__Provider=Sqlite
ConnectionStrings__Default=Data Source=/data/jukepi.db
Database__AutoMigrate=true
Database__SqliteBusyTimeoutMs=5000

# Optional PostgreSQL instead of SQLite:
# Database__Provider=Postgres
# ConnectionStrings__Default=Host=host.docker.internal;Port=5432;Database=jukepi;Username=jukepi;Password=replace-with-strong-password

# Authentication (Local by default; OIDC optional):
Auth__Mode=Local
Auth__Local__AllowRegistration=false

# Optional OIDC (when Auth__Mode=Oidc):
# Auth__Oidc__Authority=https://auth.example.com/realms/jukepi
# Auth__Oidc__ClientId=jukepi-cloud
# Auth__Oidc__ClientSecret=replace-with-oidc-client-secret
# Auth__Oidc__RequireHttpsMetadata=true

# Default 5 GiB household storage quota:
Storage__DefaultQuotaBytes=5368709120
```

### 2.6 Start the Docker Stack
> **Pi Bundle Packaging:** `docker-compose.yml` in the repository root builds `Dockerfile` with the repository root (`context: .`). Every `docker compose up -d --build` run automatically publishes `src/JukePI.Pi` for `linux-arm64` and packages the self-contained Pi application bundle (`jukepi-pi-bundle.tar.gz`, `.sha256`, `bundle-manifest.json`, and `bootstrap-pi.sh`) into `/app/pi-bundle` inside the runtime container so `/pair` and `/api/setup/*` serve the exact matching Pi release automatically.

- **Production behind an existing VPS Reverse Proxy (Nginx / Traefik / Caddy, SQLite default):**
  ```bash
  docker compose up -d --build
  ```
  Proxy `https://jukepi.example.com` to `http://127.0.0.1:8080` with:
  - `X-Forwarded-For` and `X-Forwarded-Proto` headers enabled
  - **WebSocket Upgrade support** (`Upgrade` / `Connection` headers + long read timeout `>= 3600s`) for Blazor (`/_blazor`) and the Pi Device Gateway (`/ws/device`)
  - Request body limit `>= 64 MB` (for 5 MiB chunked uploads, voice recordings, and backup ZIP imports)

- **Production using the bundled Caddy container (automatic Let's Encrypt HTTPS):**
  ```bash
  docker compose --profile caddy up -d --build
  ```

- **Local Development (SQLite default, zero Docker DB needed):**
  ```bash
  dotnet run --project src/JukePI.WebApp/JukePI.WebApp.csproj
  ```
  *(Or with bundled PostgreSQL 16 container after setting `Database__Provider=Postgres` and `ConnectionStrings__Default`:)*
  ```bash
  docker compose --profile postgres up -d postgres
  dotnet run --project src/JukePI.WebApp/JukePI.WebApp.csproj
  ```

Verify container health:
```bash
curl -fsS http://127.0.0.1:8080/health
```

### 2.7 Cloud Backups & Data Sovereignty
- **Compact Household/Device Backup (WebApp):** Open **Einstellungen → Backup & Export** to download a compact `.zip` backup (`GET /api/backup/export`) containing all device configurations, alarms, album/radio metadata, cover images, NFC tag assignments, audiobook resume positions, and listening statistics (without heavy audio files). Restore anytime via **Backup wiederherstellen** (`POST /api/backup/import`) — including mapping a single-box backup onto a newly re-paired Raspberry Pi after an SD card swap.
- **Full Volume Backup (SQLite default):** Periodically back up the single `jukepi_data` Docker volume (`/data`, containing `jukepi.db`, `storage/`, and `dpkeys/`). For live SQLite backups without stopping the container, use `sqlite3 /data/jukepi.db ".backup '/tmp/jukepi-backup.db'"` or stop `web` briefly before copying the volume.
- **Full VPS Backup (PostgreSQL):** Periodically back up the PostgreSQL `jukepi` database (`pg_dump`) alongside the `jukepi_data` volume (`/data/storage`, `/data/dpkeys`).

---

## 3. Raspberry Pi 3B Hardware, Kiosk Details & Manual Developer Provisioning

The Raspberry Pi runs **no local web server, no SMB share, and no local TLS certificates**. All communication to the Cloud Server is outbound (`WSS /ws/device` + resumable `HTTPS` Range downloads). Once synced, playback, alarms, bedtime limits, and local Piper TTS announcements work **100% offline** even without Wi-Fi.

### 3.1 Supported Hardware & OS
- **Board:** Raspberry Pi 3B
- **Operating System:** Raspberry Pi OS (with desktop) — Debian 12 Bookworm (**64-bit**, `linux-arm64`)
- **Display:** 5-inch IPS Capacitive Touchscreen (`800×480` via HDMI + USB Touch)
- **NFC / RFID Reader:** RC522 (13.56 MHz SPI) **or** Plug-and-Play USB RFID reader (USB HID keyboard-emulation via exclusive `evdev` grab or USB Serial / CDC / RDM6300) with NTAG213 / NTAG215 tiles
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

### 3.2b USB RFID Readers (Plug & Play, Zero Soldering)

Instead of wiring an SPI RC522 module, you can connect a USB 13.56 MHz / 125 kHz RFID reader directly to any Raspberry Pi USB port:

| Reader Class | Protocol / Kernel Device | Configuration (`rfid.reader`) | Notes |
|---|---|---|---|
| **USB HID (Keyboard Emulation)** | `/dev/input/event*` (`EVIOCGRAB`) | `auto` (default) or `usb-hid` | Reader keystrokes are grabbed exclusively so UIDs never leak into desktop/UI fields. |
| **USB Serial / CDC (UART, CH340, CP210x, FTDI, RDM6300)** | `/dev/serial/by-id/*`, `/dev/ttyUSB*`, `/dev/ttyACM*` | `auto` (default) or `usb-serial` | Supports newline-delimited ASCII and 14-byte XOR-verified RDM6300 frames (`baud_rate` default `9600`). |
| **RC522 (SPI GPIO)** | `/dev/spidev0.0` | `auto` or `rc522` | Used as fallback in `auto` mode when no USB reader is detected. |

- **UID Normalization (`rfid.uid_format`):** Supports `auto`, `hex`, `reverse_hex`, and `decimal`. Hex and byte-reversed UIDs are converted to the exact same canonical `SimpleMFRC522` decimal string as the RC522 reader so tiles stay interchangeable.
- **Removal Behavior (`rfid.removal_timeout_seconds`):** Because most USB RFID readers only emit a UID once per scan and do not report tag removal, `0` (default) keeps the tile active until another tile is scanned or playback is stopped in UI/sleep timer. Set `removal_timeout_seconds > 0` to auto-clear playback if a reader repeatedly scans while a tile sits on top.
- **Permissions (`udev` & Groups):** `jukepi-install.sh` automatically adds `jukepi` to the `input` and `dialout` groups and installs `/etc/udev/rules.d/99-jukepi-rfid.rules` (`MODE="0660"`) so non-root access works immediately. Configure all options remotely in WebApp **`/settings`** (**RFID-Leser**).

### 3.3 Alternative: Manual Developer Provisioning via SSH (`deploy.ps1` / `jukepi-install.sh`)

> **Note:** For end users and fresh SD cards, the **1-command quick start in Section 1** is recommended. The workflow below is intended for developers deploying local C# changes directly from Windows via SSH onto a Raspberry Pi.

1. **Flash the SD Card with Raspberry Pi Imager:**
   - **OS:** Select **Raspberry Pi OS (with desktop)** — Debian 12 Bookworm (**64-bit**).
   - **OS Customisation:**
     - **Hostname:** `jukepi`
     - **Username & Password:** `jukepi`
     - **Wireless LAN:** Enter your Wi-Fi credentials and country code (e.g., `DE`).
     - **Services:** Enable **SSH** (public-key authentication recommended).
   - Boot the Pi and wait ~1–2 minutes for first-boot setup.

2. **Publish & Provision from Windows in One Command (Recommended):**
   From the repository root on your Windows PC, run `deploy.ps1` with `-Provision` and your Cloud Server URL. It publishes `src/JukePI.Pi/JukePI.Pi.csproj` self-contained for `linux-arm64`, uploads the runtime bundle via `scp`, installs binaries/scripts/config into `/opt/jukepi` and alarms/music into `/var/lib/jukepi`, and runs `jukepi-install.sh`:
   ```powershell
   .\deploy.ps1 -TargetHost 192.168.178.50 -CloudServerUrl https://jukepi.example.com -Provision
   ```
   *(To re-run only the provisioning/kiosk polish directly on the Pi via SSH:)*
   ```bash
   sudo /opt/jukepi/jukepi-install.sh

   # Fast re-run on an already provisioned Pi (skips apt checks, applies kiosk/boot polish):
   sudo /opt/jukepi/jukepi-install.sh --kiosk-only
   ```

3. **Reboot Once After Initial Setup:**
   When `jukepi-install.sh` finishes a fresh setup, it reports `REBOOT REQUIRED` because SPI, user groups, `config.txt`/`cmdline.txt`, and Plymouth initramfs were updated:
   ```bash
   ssh jukepi@192.168.178.50 "sudo reboot"
   ```

4. **Pair the JukePI with Your Cloud Household:**
   - On first start without `/opt/jukepi/device_credentials.json`, the Pi displays the **800×480 Pairing Screen** (`PairingView`) with a large QR code and a 6-digit code (`XXX-XXX`).
   - Scan the QR code with your smartphone (or open `https://jukepi.example.com/pair` in any browser), sign in, name your box (e.g., *„Kinderzimmer“*), and confirm.
   - The Pi receives its one-time device token, saves `/opt/jukepi/device_credentials.json` (`chmod 600`), connects via `WSS /ws/device`, and appears **Online** in the Cloud WebApp.
   - To unpair later, click **„JukePI aus Haushalt entkoppeln“** in the WebApp (immediately resets the Pi back to the Pairing Screen) or run `.\deploy.ps1 -TargetHost 192.168.178.50 -Unpair`.

### 3.4 System Dependencies (Automated by `jukepi-install.sh`)
`jukepi-install.sh` idempotently installs only the minimal native runtime packages (no Python or pip):
- **Required (`apt`):** `mpv`, `ffmpeg`, `jq`, `fonts-noto-color-emoji`, `fonts-dejavu-core`, `libfontconfig1`, `libice6`, `libsm6`, `libx11-6`, `pipewire`, `pipewire-pulse`, `wireplumber`, `wlopm`, `wlr-randr`, `x11-xserver-utils`, `wireless-tools`, `plymouth`, `plymouth-themes`.
- **Optional (`apt`):** `plymouth-label`, `unclutter`, `espeak-ng`, `libttspico-utils`.
- **Hardware & Groups:** Enables SPI/audio (`dtparam=spi=on`, `dtparam=audio=on`), adds `jukepi` to `spi,gpio,audio,input,video,render,netdev,tty,dialout`, writes `/etc/udev/rules.d/99-jukepi-rfid.rules` (`input` / `dialout` `0660`), installs the root-owned OTA migration helper `/usr/local/sbin/jukepi-run-ota-migration`, and configures passwordless maintenance in `/etc/sudoers.d/jukepi` (`systemctl reboot`, `systemctl poweroff`, `systemctl restart jukepi.service`, and `/usr/local/sbin/jukepi-run-ota-migration`).

### 3.5 Audio Subsystem, ReplayGain 2.0 & Local Alarms
- **Headless `mpv` IPC:** Audio is played exclusively by `mpv` over `/tmp/mpvsocket` (`MpvPlaybackBackend` implementing `IPlaybackBackend`) via the onboard 3.5mm jack.
- **ReplayGain 2.0:** Uses `mpv`'s built-in ReplayGain engine (`-18.0 LUFS` target, `audio_normalization` in `/opt/jukepi/config.json`) and `dynaudnorm` leveling for web radio streams — zero extra dependencies on the Pi.
- **Local Alarm Ringtones (`alarms/`):** Place `.mp3` ringtone files into `alarms/` in the repository root. `.\deploy.ps1` syncs them to `/var/lib/jukepi/alarms/`; the Pi reports available ringtones to the Cloud in `DEVICE_HELLO` so parents can select them in **Wecker**. Alarms are persisted locally in `/opt/jukepi/alarms.json` and trigger reliably even offline.

### 3.5b Optional Spotify Streaming Tiles (`--with-spotify`, off by default)
Spotify album/playlist tiles are completely optional and **disabled by default** (`spotify.enabled = false`).

1. **Install `go-librespot` on the Raspberry Pi** (runs as a separate GPL-3.0 daemon process, never linked into JukePI):
   ```bash
   sudo /opt/jukepi/jukepi-install.sh --with-spotify
   # Optional SHA-256 verification for a pinned release:
   sudo GO_LIBRESPOT_VERSION=v0.6.2 GO_LIBRESPOT_SHA256=<sha256> /opt/jukepi/jukepi-install.sh --with-spotify
   ```
   This installs `/usr/local/bin/go-librespot` (`0755`) and creates `/opt/jukepi/spotify` (`0700`, `jukepi:jukepi`).
2. **Enable & link in the Cloud WebApp:** Open **Einstellungen → Spotify**, switch on **Spotify auf dieser Box aktivieren**, save, and click **Mit Spotify verbinden** (requires a **Spotify Premium** account and your phone on the same LAN/VLAN).
3. **Firewall / Port Table (Pi):**

| Mode | Listening Ports on Pi | Reachability | Purpose |
|---|---|---|---|
| **Spotify disabled** (`spotify.enabled = false`, default) | None | — | `go-librespot` is never started; zero open ports. |
| **Spotify normal operation** (stored credentials) | `127.0.0.1:3678` (TCP) | Loopback only | Local `go-librespot` HTTP/WS control API (`server.address: 127.0.0.1`). |
| **Spotify linking mode** (opt-in, auto-timeout 5 min) | `UDP 5353` (mDNS `224.0.0.251`) + `TCP 5354` (`zeroconf_port`) | LAN only | Temporary Spotify Connect discovery; closed automatically once credentials are saved or on timeout. |

4. **Security & Legal Notes:**
   - Spotify credentials (`state.json` / `credentials.json`) reside solely in `/opt/jukepi/spotify/` (`0700`/`0600`), are preserved across OTA updates, and are **never** uploaded to the Cloud DB, logs, or backup ZIPs. Use **Spotify trennen** to delete them immediately.
   - Cloud metadata resolution uses Spotify's public oEmbed endpoint without API keys; hosters may optionally set `Spotify__ClientId` and `Spotify__ClientSecret` in `.env` for artist/owner enrichment.
   - **Legal / ToS:** For private personal use only with an active Spotify Premium subscription. No audio files are downloaded or redistributed. JukePI is an independent open-source project and is not affiliated with Spotify AB.

### 3.6 Multi-Language (`de` / `en`), Time Format (`24h` / `12h`) & Announcements
- **Languages & Time Format:** JukePI ships with built-in **English (`en`)** and **German (`de`)** UI catalogs across the Cloud WebApp, Raspberry Pi kiosk UI, and Windows Desktop Importer, plus configurable **24-hour (`14:30`)** and **12-hour (`2:30 PM`)** clock display:
  - Configure household defaults and personal overrides in the WebApp under **Settings → Household & Storage** (`/settings/household`), or switch quickly via the account menu.
  - Configure per-box display language (`ui.language`) and clock format (`ui.time_format`) under **Settings → Box Settings** (`/settings/box`); changes apply live on the Pi without rebooting.
- **Announcements:** Text & quick-preset announcements play a synthesized two-tone chime (`announcement.chime_enabled = true`) and display the message with a large icon on the Pi screen (no external TTS binaries or voice models required). Personal parent voice recordings are captured directly in the WebApp via browser microphone (`MediaRecorder`) and played ephemerally on the Pi.

### 3.7 Appliance Polish, Silent Boot & Kiosk Mode
All kiosk appliance steps are automated idempotently by `./jukepi-install.sh` (or remotely via `.\deploy.ps1 -Provision -KioskOnly`):

1. **Silent Boot (`config.txt` & `cmdline.txt`):**
   - `/boot/firmware/config.txt` (or `/boot/config.txt`): Sets `disable_splash=1` and `avoid_warnings=1`.
   - `/boot/firmware/cmdline.txt` (single-line preserved): Replaces `console=tty1` with `console=tty3` and ensures `quiet splash loglevel=3 logo.nologo vt.global_cursor_default=0 plymouth.ignore-serial-consoles` plus `video=HDMI-A-1:800x480M@60` (when no `video=` parameter is set yet; override via `JUKEPI_CMDLINE_VIDEO` or set `JUKEPI_CMDLINE_VIDEO=none` to skip).
   - Disables `getty@tty1.service` so no Linux login prompt flickers at boot.
2. **Custom Plymouth Boot Splash (`jukepi`):**
   - Normalizes `/opt/jukepi/assets/splash-screen.jpg` to `800×480` PNG in `/usr/share/plymouth/themes/jukepi/splash.png` and activates it via `plymouth-set-default-theme -R jukepi`.
3. **Desktop Strip-Down & Seamless Splash Wallpaper:**
   - Hides desktop icons (`pcmanfm`) and taskbars (`wayfire.ini`, `labwc/autostart`, `lxsession/LXDE-pi/autostart`) while setting `splash-screen.jpg` as wallpaper so the Plymouth → Desktop → Avalonia UI transition is seamless.
4. **Systemd Service (`jukepi.service`):**
   - Installed and enabled automatically under `/etc/systemd/system/jukepi.service` (`WorkingDirectory=/opt/jukepi`, `ExecStart=/opt/jukepi/JukePI.Pi`). View live logs with `journalctl -u jukepi.service -f`.
5. **Sleep Trainer / Night Light Display Dimming:**
   - The optional Sleep Trainer / OK-to-Wake feature (disabled by default; configured under `/settings/sleep-trainer`) keeps the display awake during active `Night` / `PreWake` / `WakeOk` phases and dims the screen portably using an Avalonia software dimming overlay (`night_brightness_percent`). Hardware backlight brightness control varies by display model (HDMI vs. DSI) and is intentionally not required.

#### Appliance Verification Checklist
```bash
# 1. Verify silent boot parameters (must be one single line)
cat /boot/firmware/cmdline.txt
grep -E '^(disable_splash|avoid_warnings|dtparam=(spi|audio))=' /boot/firmware/config.txt

# 2. Verify active Plymouth theme
plymouth-set-default-theme

# 3. Verify SPI, groups, sudoers & service health
ls -l /dev/spidev0.*
id jukepi
sudo -n systemctl status jukepi.service --no-pager

# 4. Verify NO legacy open listening ports on the Pi
ss -tlnp | grep -E ':8080|:443|:445' || echo "Clean: no legacy local API/SMB ports open"

# 5. Reboot and confirm: custom JukePI splash -> seamless JukePI Avalonia UI, zero Linux text/taskbar
sudo reboot
```

### 3.8 Automatic OTA Post-Update Migrations (`scripts/ota-migrations/`) & On-Demand Component Provisioning
OTA update bundles (`jukepi-pi-bundle.tar.gz`) can include idempotent migration scripts under `scripts/ota-migrations/NNN_<name>.sh` (for example, `001_ensure_spotify_if_enabled.sh`) to roll out package installations, system tweaks, or third-party components without bundling third-party binaries inside the OTA archive itself:
- **Execution & Idempotency:** After swapping `bin/`, `OtaMigrationRunner` executes pending scripts in ordinal filename order (`NNN_<slug>.sh`) and persists applied script SHA-256 hashes in `/opt/jukepi/.applied_ota_migrations.json` (preserved across OTA updates). Unchanged scripts run at most once; exit code `75` marks a migration as **deferred** (precondition not yet enabled, retried on future OTAs), and failed or timed-out scripts are not marked applied so they retry automatically on the next update.
- **On-Demand Activation from WebApp Settings:** When optional features are enabled later in the WebApp (such as `spotify.enabled = true`), `CommandHandler.ApplyConfigPayload` automatically runs the matching migration script in the background via the root helper so `go-librespot` installs without SSH access.
- **Directives & Environment:** Add optional header comments within the first 20 lines:
  - `# jukepi-migration: requires-root` — delegates execution to the root-owned helper `/usr/local/sbin/jukepi-run-ota-migration` (configured in `/etc/sudoers.d/jukepi` by `jukepi-install.sh`).
  - `# jukepi-migration: timeout=<seconds>` — custom execution timeout clamped to `10–600` seconds (default `180`).
  - Scripts receive `JUKEPI_APP_DIR`, `JUKEPI_DATA_DIR`, `JUKEPI_CONFIG_PATH`, `JUKEPI_TARGET_VERSION`, and `JUKEPI_IS_PRIVILEGED`.
- **Upgrading Legacy Boxes:** Pis originally set up before this mechanism existed do not yet have `/usr/local/sbin/jukepi-run-ota-migration` in `/etc/sudoers.d/jukepi`. Unprivileged migrations run immediately via OTA; for root-privileged migrations (and automatic on-demand installation), run `sudo /opt/jukepi/jukepi-install.sh --kiosk-only` once to install the helper and update `/etc/sudoers.d/jukepi`.

---

## 4. Windows Desktop Media-Importer (`src/JukePI.DesktopImporter`) & Developer Setup

Online media sources (YouTube Music, ARD Audiothek, Podcasts/RSS, LibriVox, Direct Links) are downloaded locally on your Windows PC using your home internet connection, normalized with ReplayGain 2.0 (`-18.0 LUFS`), and uploaded in 5 MiB chunks into your Cloud household library.

### 4.1 Prerequisites on Windows
- **.NET 10 SDK** (`net10.0` / `net10.0-windows`)
- **External Media Binaries (`ffmpeg.exe`, `ffprobe.exe`, `yt-dlp.exe`, optionally `deno.exe`):**
  `BinaryLocator` searches `<AppDir>\resources\bin\`, `<AppDir>\bin\`, `src\JukePI.DesktopImporter\resources\bin\`, WinGet's `Gyan.FFmpeg` folder, and `PATH`.
  Install FFmpeg via WinGet:
  ```powershell
  winget install Gyan.FFmpeg
  ```
  And place `yt-dlp.exe` (and optionally `ffmpeg.exe`, `ffprobe.exe`, `deno.exe`) on `PATH` or into `src\JukePI.DesktopImporter\resources\bin\`. (CI releases automatically download and bundle all four binaries into `resources\bin\`.)

### 4.2 Building, Running & Pairing the Desktop Media-Importer (`src/JukePI.DesktopImporter`)
```powershell
# Run Desktop Importer unit tests
dotnet test test/JukePI.DesktopImporter.Test

# Start the WPF Desktop Media-Importer
dotnet run --project src/JukePI.DesktopImporter/JukePI.DesktopImporter.csproj

# Optional: publish standalone Windows release build
dotnet publish src/JukePI.DesktopImporter/JukePI.DesktopImporter.csproj -c Release -r win-x64 --self-contained true -o dist/JukePIMediaImporter
```

**Pairing with JukePI Cloud:**
1. Open the JukePI Cloud WebApp → **Einstellungen → Desktop-Importer**.
2. Copy the **Cloud-Server-URL** and create a new personal Importer Token (`jb_imp_...`).
3. Click **„Verbinden“** in the Desktop Media-Importer header bar and paste both values. Credentials are stored encrypted via Windows DPAPI under `%LOCALAPPDATA%\JukePIImporter\`.
4. Browse YouTube Music / ARD Audiothek / Podcasts / LibriVox / Direct Links, customize cover & tracks, optionally pick target JukePI(es) and click **„⚡ Letzte Kachel übernehmen“**, and click **„In die Cloud hochladen“**.

### 4.3 Deploying Raspberry Pi Code Updates (`deploy.ps1`)
`deploy.ps1` publishes `src/JukePI.Pi/JukePI.Pi.csproj` self-contained for `linux-arm64`, packages `bin/`, `alarms/`, `scripts/`, and `jukepi-install.sh`, and updates the Raspberry Pi via SSH into `/opt/jukepi` and `/var/lib/jukepi` while preserving `config.json`, `alarms.json`, `device_credentials.json`, `.installed_bundle_sha256`, `assets/`, and `/var/lib/jukepi/music/`:

```powershell
# Standard code + alarms/ + scripts/ update
.\deploy.ps1 -TargetHost 192.168.178.50

# Update Cloud Server URL and re-pair the Pi
.\deploy.ps1 -TargetHost 192.168.178.50 -CloudServerUrl https://jukepi.example.com -Unpair

# Deploy AND run full idempotent provisioning (jukepi-install.sh)
.\deploy.ps1 -TargetHost 192.168.178.50 -Provision

# Fast kiosk/boot polish without apt checks
.\deploy.ps1 -TargetHost 192.168.178.50 -Provision -KioskOnly

# Overwrite Pi config.json with local template or skip restart
.\deploy.ps1 -TargetHost 192.168.178.50 -OverwriteConfig
.\deploy.ps1 -TargetHost 192.168.178.50 -SkipRestart
```

### 4.4 Running All Automated Test Suites
```powershell
# Run all three .NET 10 xUnit suites via solution (240 tests total)
dotnet test JukePI.slnx

# Or run each suite individually:
# 1. Raspberry Pi Appliance & Cloud Agent (91 tests)
dotnet test test/JukePI.Pi.Test

# 2. Cloud Server & Blazor WebApp (131 tests; Postgres integration test runs when JUKEPI_TEST_POSTGRES_CONNECTION is set)
dotnet test test/JukePI.WebApp.Test

# 3. Windows Desktop Media-Importer (18 tests)
dotnet test test/JukePI.DesktopImporter.Test
```
