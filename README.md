<div align="center">

![JukePI](docs/screenshots/jukepi.jpg)

# JukePI

**A friendly, self-hosted kids' audio jukebox for Raspberry Pi & Docker.**

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/)
[![Platform: Raspberry Pi](https://img.shields.io/badge/Platform-Raspberry%20Pi%20OS%2064--bit-C51A4A.svg)](https://www.raspberrypi.com/)
[![Languages: EN / DE](https://img.shields.io/badge/UI%20Languages-English%20%7C%20Deutsch-2ea44f.svg)](#features)
[![GitHub Sponsors](https://img.shields.io/badge/Sponsor-GitHub-EA4AAA?logo=githubsponsors&logoColor=white)](https://github.com/sponsors/bkrieger1991)
[![Buy Me A Coffee](https://img.shields.io/badge/Buy%20Me%20A%20Coffee-FFDD00?logo=buymeacoffee&logoColor=black)](https://buymeacoffee.com/bennikrieger)

[What is JukePI?](#what-is-jukepi) · [Screenshots](#screenshots) · [Quick Start](#quick-start) · [Hardware List](#hardware-bill-of-materials) · [Documentation](#documentation) · [Support](#support-the-project)

</div>

---

## What is JukePI?

**JukePI** turns a Raspberry Pi and a 5-inch touchscreen into a kid-proof, offline-capable audio player — built for music, audiobooks, radio plays, and bedtime routines, without subscriptions or proprietary figurines.

Kids control playback by placing **RFID/NFC cards, stickers, or figures** onto the box — or simply tapping album covers on the **touchscreen library**. Meanwhile, parents manage everything comfortably from their phone or laptop via a **self-hosted web app**: upload MP3/M4B audiobooks, cap the maximum speaker volume, start a gentle bedtime sleep timer, set an OK-to-Wake sleep trainer light, or send a quick voice announcement to the kids' room (*"Dinner is ready!"*).

All audio is cached locally on the Raspberry Pi, so once synced, **JukePI works reliably even without Wi-Fi** (perfect for road trips or offline bedrooms).

### Features

- **Two Kid-Friendly Modes:** Classic **RFID/NFC Tile Mode** (place a card to play, lift to pause) *or* **Touch Library Browser** (tap covers, filter by Albums, Audiobooks, Radio, or Spotify).
- **Zero-Hassle Self-Hosting:** Runs in a single Docker container with an embedded **SQLite** database and built-in **local accounts** — no external database or identity provider needed. (Optional **PostgreSQL 16** and **OIDC** like Keycloak/Authentik/Pocket ID are built in.)
- **Parent Web Dashboard:** Remote Play/Pause, Sleep Timer with 60 s fade-out, hardware volume cap, live track & Wi-Fi status, multi-household support, and one-click backup ZIP export.
- **Bedtime & Daily Routines:** Built-in **Sleep Trainer** (OK-to-Wake traffic light & night light), offline alarms, and parent announcements (chime by default, optional offline **Piper TTS** voice).
- **Audio Quality Built In:** Automatic **ReplayGain 2.0** (`-18.0 LUFS`) loudness normalization and M4B audiobook chapter splitting.
- **Optional Spotify Tiles:** Stream Spotify albums or playlists via an isolated `go-librespot` daemon (opt-in; requires Spotify Premium).
- **Bilingual UI (English & German):** The Raspberry Pi touchscreen, Cloud WebApp, and Windows Desktop Media Importer all support **English** and **German**.

---

## Screenshots

### WebApp Screenshots

| Dashboard | Upload |
| :---: | :---: |
| ![WebApp Dashboard](docs/screenshots/webapp-dashboard.png) | ![WebApp Upload](docs/screenshots/webapp-upload.png) |

| Library | Settings |
| :---: | :---: |
| ![WebApp Library](docs/screenshots/webapp-library.png) | ![WebApp Settings](docs/screenshots/webapp-settings.png) |

### Included Raspberry Pi Screen Artwork

| Boot Splash | Standby (Day) |
| :---: | :---: |
| ![Boot Splash](assets/splash-screen.jpg) | ![Standby Day](assets/idle-screen-day.jpg) |

| Standby (Evening) | Bedtime / Locked Screen |
| :---: | :---: |
| ![Standby Evening](assets/idle-screen-evening.jpg) | ![Locked Screen](assets/locked-screen.jpg) |

---

## Quick Start

You can have JukePI up and running in about **5 minutes** on any home server, NAS, VPS, or local PC with Docker.

### 1. Start the WebApp (Minimal DIY Setup)

```bash
git clone https://github.com/bkrieger1991/JukePI.git
cd JukePI

cp .env.example .env
# Edit .env and set Cloud__PublicBaseUrl to your server's URL:
#   e.g. http://192.168.178.10:8080  (home LAN)
#   or   https://jukepi.example.com  (behind a reverse proxy)

docker compose up -d
```

Open **`http://localhost:8080`** (or your server IP/domain) in your browser. The first-run setup wizard (`/setup`) will guide you through creating your first parent account and household — no external database or OIDC server required.

> **Want PostgreSQL, OIDC, or a reverse-proxy setup?**
> Use [`docker-compose.full.yml`](docker-compose.full.yml) together with [`.env.full.example`](.env.full.example) — every supported option is documented there with examples. See [INSTALL.md](INSTALL.md) for reverse-proxy (`Caddy` / `Nginx` / `Traefik`) tips.

### 2. Provision Your Raspberry Pi (One-Click Setup)

1. Flash **Raspberry Pi OS (Bookworm 64-bit, with desktop)** onto an SD card and enable SSH (e.g., via Raspberry Pi Imager).
2. In the JukePI WebApp, open **Pair Box** (`/pair`) → **Set up a new box**, optionally toggle **Piper TTS** (`--with-piper`) or **Spotify** (`--with-spotify`), and generate your one-time setup command.
3. SSH into your Raspberry Pi and paste the generated command:
   ```bash
   curl -fsSL https://your-server/api/setup/bootstrap.sh | bash -s -- --token jb_prov_... --server https://your-server
   ```
4. The script installs all dependencies, configures the kiosk touchscreen UI, pairs the Pi with your household, and reboots straight into JukePI.

### 3. Add Music, Audiobooks & Radio

- **Browser Upload:** Drag & drop MP3s or M4B audiobooks directly in the WebApp — ReplayGain normalization and chapter splitting happen automatically.
- **Web Radio & Spotify:** Create kid-friendly radio tiles (built-in curated stations & Radio Browser search) or optional Spotify tiles.
- **NFC/RFID Tags:** Write tags directly from your Android phone via **Web NFC** in Chrome, or scan any card on the Pi and assign it in the WebApp.
- **Desktop Media Importer (Optional, Windows):** Download the standalone ZIP from [GitHub Releases](../../releases) to fetch, normalize, and bulk-upload albums from your PC.

---

## Hardware Bill of Materials

| Component | Recommendation |
| --- | --- |
| **Single-Board Computer** | Raspberry Pi 3B+, 4, or 5 (64-bit) with Raspberry Pi OS Bookworm (Desktop) |
| **Display** | 5-inch `800×480` touchscreen (DSI or HDMI + USB touch) |
| **Audio** | Active speaker via 3.5 mm jack, USB audio adapter, or I2S audio HAT |
| **RFID Reader** *(optional)* | MFRC522 SPI module (wired to SPI0) **or** plug-and-play USB RFID reader (HID keyboard wedge / USB-serial) |
| **Tags** *(optional)* | Standard 13.56 MHz NFC/RFID cards, stickers, or figures (writable via Android Chrome Web NFC) |

> No RFID reader yet? No problem — simply disable **Tile Mode** (`tiles_enabled = false`) in the WebApp settings and use JukePI as a pure touchscreen library player!

---

## Architecture at a Glance

JukePI is a clean, unified `.NET 10` solution split into three components:

1. **Raspberry Pi Appliance (`src/JukePI.Pi/`):** Self-contained `linux-arm64` Avalonia kiosk UI (`800×480`), headless `mpv` audio playback, local offline cache (`/var/lib/jukepi`), RFID support (SPI & USB), Sleep Trainer, offline alarms, and atomic SHA-256 verified OTA updates.
2. **Cloud WebApp (`src/JukePI.WebApp/`):** ASP.NET Core + Blazor InteractiveServer + MudBlazor dark-theme portal with SQLite/PostgreSQL storage, Local/OIDC authentication, WebSocket device control, QR/one-click Pi provisioning, and Web NFC tag writing.
3. **Desktop Media Importer (`src/JukePI.DesktopImporter/`):** Optional Windows WPF companion app for discovering, normalizing (ReplayGain 2.0), and chunk-uploading albums into your household library.

---

## Documentation

- **[INSTALL.md](INSTALL.md)** — Detailed Docker, reverse proxy, Raspberry Pi one-click & manual setup, RFID wiring, and Desktop Importer guide
- **[PROJECT.md](PROJECT.md)** — Full system architecture, WebSocket/HTTP protocol specification, database schema, and security model
- **[CONTRIBUTING.md](CONTRIBUTING.md)** — Local build & test workflow, coding conventions, and PR checklist
- **[SECURITY.md](SECURITY.md)** — Vulnerability reporting policy and security architecture
- **[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)** — Third-party open-source licenses and redistribution notices
- **[LICENSE](LICENSE)** — MIT License

---

## Support the Project

If JukePI is useful for your family and you would like to support its development, you can sponsor the project via:

[![GitHub Sponsors](https://img.shields.io/badge/GitHub%20Sponsors-bkrieger1991-EA4AAA?logo=githubsponsors&logoColor=white)](https://github.com/sponsors/bkrieger1991)

[![Buy Me a Coffee](https://img.shields.io/badge/Buy%20Me%20a%20Coffee-bennikrieger-FFDD00?logo=buymeacoffee&logoColor=000000)](https://buymeacoffee.com/bennikrieger)
