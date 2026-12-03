# Changelog

All notable changes to JukePI are documented in this file.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and [Conventional Commits](https://www.conventionalcommits.org/).

## [Unreleased]

### Added
- **Phase 9 — Open-Source Release Prep:**
  - Added MIT `LICENSE`, English `README.md`, `CONTRIBUTING.md`, `CODE_OF_CONDUCT.md`, `SECURITY.md`, `THIRD_PARTY_NOTICES.md`, and `CHANGELOG.md`.
  - Added `.github/ISSUE_TEMPLATE/` (`bug_report.yml`, `feature_request.yml`) and `.github/PULL_REQUEST_TEMPLATE.md`.
  - Made `.github/workflows/build-and-release.yml` fork-friendly (removed warning noise when `DOKPLOY_DEPLOY_URI` is unset, gated releases on `postgres-tests`, and included `LICENSE` + `THIRD_PARTY_NOTICES.md` in Windows Desktop release ZIPs).
- **OTA Post-Update Migrations & On-Demand Component Provisioning:**
  - Added `OtaMigrationRunner` executing idempotent `scripts/ota-migrations/NNN_<slug>.sh` scripts during OTA updates (preserving `.applied_ota_migrations.json`, supporting `# jukepi-migration: requires-root` via least-privilege `/usr/local/sbin/jukepi-run-ota-migration`, `# jukepi-migration: timeout=<N>`, and `exit 75` deferred status).
  - Added `001_ensure_spotify_if_enabled.sh` and `002_ensure_piper_if_enabled.sh` plus automatic on-demand installation from `CommandHandler.ApplyConfigPayload` when Spotify or Piper TTS is enabled later via WebApp settings.
  - Made both `--with-spotify` and `--with-piper` opt-in in `/pair` One-Click Setup and `scripts/bootstrap-pi.sh`, with `announcement.tts_engine = "chime_only"` as the default.
- **Phase 8 — Optional Spotify Streaming Tiles (`F1`):**
  - Integrated external `go-librespot` daemon supervision (`SpotifyProcessManager`, `GoLibrespotClient`, `SpotifyPlaybackBackend`) gated behind `spotify.enabled` (default `false`).
  - Added `/settings/spotify` linking UI, Spotify tile builder (`SpotifyBuilder.razor` + oEmbed / optional Web API metadata), Zeroconf linking overlay on the Pi, OTA preservation for `/opt/jukepi/spotify/`, and `--with-spotify` installer option.
- **Phase 7 — Sleep Trainer / OK-to-Wake & Night Light (`F5`):**
  - Added `SleepTrainerScheduler`, `SleepTrainerView` (`800×480` night-light tint & sunrise/wake phases), and `/settings/sleep-trainer` UI with color pickers and live preview command.
- **Phase 6 — USB RFID Reader Support (`F4`):**
  - Added `ITagReader` abstraction with `Rc522RfidReader`, `UsbHidRfidReader` (Linux evdev), and `UsbSerialRfidReader` (`System.IO.Ports`) plus `auto` detection and udev permissions.
- **Phase 5 — Tile Toggle & Touch Library Browser (`F2`):**
  - Added `ui.tiles_enabled` toggle, touch-friendly `LibraryBrowserView` / `LibraryBrowserViewModel` (Albums / Audiobooks / Radio / Spotify filters), browse playback mode, and dismissible error screen (`ErrorView` close button when RFID mode is disabled).
- **Phase 4 — Sleep Timer (`F6`):**
  - Added countdown sleep timer with 60 s exponential volume fade, no-auto-resume guard, Pi overlay (`SleepTimerOverlayView`), and WebApp dashboard controls.
- **Phase 3 — Playback Backend Abstraction:**
  - Extracted `IPlaybackBackend` (`MpvPlaybackBackend`, `WindowsPlaybackBackend`) enforcing hardware volume caps and ReplayGain 2.0 uniformly.
- **Phase 2 — Local Auth & Optional OIDC (`F3`):**
  - Added built-in PBKDF2 local accounts (`Auth:Mode=Local`), first-run `/setup` wizard, invite flow, login lockout, and optional generic `Oidc` mode.
- **Phase 1 — Embedded SQLite by Default (`F7`):**
  - Switched `Database:Provider` default to `Sqlite` (`WAL`, `foreign_keys=ON`) with full parity and optional `Postgres` profile in `docker-compose.yml`.

### Removed
- Removed deprecated legacy Python prototype leftovers (`jukepi-prototype.py`, `requirements.txt`, and `JukePI.slnLaunch.user`).
