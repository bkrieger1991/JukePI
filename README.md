# JukePI

**Self-hosted kids' audio jukebox ecosystem for Raspberry Pi & Cloud.**

JukePI turns a Raspberry Pi with a 5-inch (`800×480`) touchscreen into an offline-capable, parent-managed audio appliance — with optional RFID/NFC tiles *or* touch-only library browsing, multi-household cloud management, sleep trainer, sleep timer, voice announcements, and optional Spotify streaming tiles.

> **Language Note:** All source code, technical documentation, and commit messages are written in **English**. The end-user interfaces (Raspberry Pi touchscreen UI, Cloud WebApp, and Windows Desktop Media-Importer) are localized in **German**.

---

## Architecture at a Glance

1. **Raspberry Pi Appliance (`src/JukePI.Pi/`):**
   - Self-contained `.NET 10` + Avalonia (`linux-arm64`) kiosk UI (`800×480`), headless `mpv` IPC playback with ReplayGain 2.0 (`-18.0 LUFS`), hardware volume cap protection, and offline local cache under `/var/lib/jukepi`.
   - **Two Playback Modes:** Classic RFID/NFC **Tile Mode** (place a card to play, remove for grace-period pause) *or* **Touch Library Browser** (`ui.tiles_enabled = false`, filterable by Albums / Audiobooks / Radio / Spotify).
   - **RFID Support:** MFRC522 SPI readers and plug-and-play USB RFID readers (HID keyboard wedge & USB-serial).
   - **Bedtime & Family Features:** Sleep Timer with gentle 60 s volume fade, Sleep Trainer / OK-to-Wake traffic light & night light, offline alarms, and parent announcements (chime default `chime_only`, optional Piper TTS offline voice).
   - **Optional Spotify Streaming Tiles:** Driven by an isolated external `go-librespot` daemon (disabled by default; Spotify Premium required).
   - **Atomic OTA & On-Demand Component Provisioning:** SHA-256 verified bundle swaps plus idempotent post-update migration scripts (`scripts/ota-migrations/`).

2. **Cloud WebApp (`src/JukePI.WebApp/`):**
   - `.NET 10` ASP.NET Core + Blazor InteractiveServer + MudBlazor dark-theme portal.
   - **Zero-dependency defaults:** Embedded **SQLite** database + built-in **Local Accounts** (first-run `/setup` wizard, invite links, PBKDF2 password hashing, lockout/rate limiting). Optional **PostgreSQL 16** and **OIDC** (Keycloak, Authentik, Pocket ID, etc.) supported out of the box.
   - Parent dashboard (Play/Pause, Sleep Timer, Volume & Hardware Limit, Live Track/Battery/Sync status), multi-household tenant isolation, QR/one-click Pi provisioning (`/pair`), Android Web NFC writer, MP3/M4B upload & ReplayGain normalization, Web Radio & Spotify tile builders, and household backup ZIP export.

3. **Desktop Media-Importer (`src/JukePI.DesktopImporter/`):**
   - Optional Windows WPF tool to fetch media locally on a home PC, normalize audio with ReplayGain 2.0, and upload chunked albums straight into the Cloud household library.

---

## Quick Start

### 1. Start the Cloud Server (Docker)

```bash
cp .env.example .env
# Set Cloud__PublicBaseUrl in .env to your public URL (e.g., https://jukepi.example.com)
docker compose up -d
```

Open your browser at `https://jukepi.example.com` — the first-run wizard creates your initial admin user and household with zero external database or IdP setup required. See [INSTALL.md](INSTALL.md) for reverse-proxy (`Caddyfile`), PostgreSQL (`--profile postgres`), and OIDC options.

### 2. Provision a Raspberry Pi (One-Click Setup)

1. Flash **Raspberry Pi OS (Bookworm 64-bit, with desktop)** and enable SSH.
2. In the WebApp, navigate to **Box koppeln** (`/pair`) → **„Neue Box einrichten“**, optionally toggle Piper TTS (`--with-piper`) or Spotify (`--with-spotify`), and generate the one-time setup command.
3. SSH into the Pi and paste the generated `curl -fsSL .../api/setup/bootstrap.sh | bash -s -- ...` command.

---

## Hardware Bill of Materials

- **Single-Board Computer:** Raspberry Pi 3B+ / 4 / 5 (64-bit) with Raspberry Pi OS Bookworm (desktop)
- **Display:** 5-inch `800×480` touchscreen (DSI or HDMI + USB touch)
- **Audio:** Active speaker connected via 3.5 mm jack / USB audio / HAT
- **RFID Reader (Optional when `tiles_enabled = true`):**
  - MFRC522 SPI module wired to SPI0, **or**
  - USB 13.56 MHz / 125 kHz RFID reader (HID keyboard wedge or USB-serial)
- **Tags (Optional):** NFC/RFID cards, stickers, or figures (also writable from Android Chrome via Web NFC)

---

## Documentation

- [INSTALL.md](INSTALL.md) — Step-by-step Cloud Docker, Pi one-click & manual appliance setup, hardware wiring, and Desktop Importer guide
- [PROJECT.md](PROJECT.md) — Complete system architecture, protocol specification, database schema, and security invariants
- [CONTRIBUTING.md](CONTRIBUTING.md) — Local build & test workflow, coding conventions, and PR checklist
- [SECURITY.md](SECURITY.md) — Vulnerability reporting policy and security model
- [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) — Open-source component licenses and redistribution notes
- [CHANGELOG.md](CHANGELOG.md) — Release & feature history
- [LICENSE](LICENSE) — MIT License
