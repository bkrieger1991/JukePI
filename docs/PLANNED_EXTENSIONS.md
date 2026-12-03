# JukePI — Planned Extensions for the Open-Source Release

> **Purpose:** Entry point for AI agents implementing the open-source readiness work. Read this file first in every new context. It contains the project basics, the binding coding rules, the planned features with design decisions, and a phased work plan with acceptance criteria.
> **Status:** Planning. Nothing in sections 4–5 is implemented yet.
> **Related docs:** [PROJECT.md](../PROJECT.md) (as-built architecture), [INSTALL.md](../INSTALL.md) (setup/deployment).

---

## 0. First Steps for Every Agent (Read This!)

1. Read this file completely, then skim [PROJECT.md](../PROJECT.md) and [INSTALL.md](../INSTALL.md).
2. **Documentation baseline (Phase 0 — completed):** `PROJECT.md` and `INSTALL.md` have been synced with the actual C#-only repository layout, FHS Pi paths (`/opt/jukepi`, `/var/lib/jukepi`), root Docker files, and xUnit test suites (`27 + 88 + 18 = 133` tests). Keep them in sync on every subsequent phase (section 2.5).
3. Check `git log` and `git status`, then pick the next unfinished phase in section 5. Work in small steps and commit after each one (section 2).
4. Never start a feature without the tests and documentation for it (section 2, Definition of Done).

---

## 1. Project Basics

### 1.1 What JukePI Is

A kid-friendly, RFID/NFC-driven music, audiobook, and web-radio player appliance (Raspberry Pi 3B + 5" `800×480` touchscreen). Children place NFC tiles on the box and use large touch controls. Parents manage library, settings, alarms, announcements, and OTA updates through a multi-tenant **Cloud WebApp** (Blazor, PWA) and import online media with a **Windows Desktop Importer**.

Three decoupled components:

| Component | Project | Role |
|---|---|---|
| Raspberry Pi appliance | `src/JukePI.Pi` | Avalonia kiosk UI, `mpv` playback (IPC), RC522 RFID, offline alarms/TTS, outbound WSS cloud agent, sync, atomic OTA |
| Cloud server / WebApp | `src/JukePI.WebApp` | ASP.NET Core Minimal APIs + Blazor Server + MudBlazor, EF Core, auth, storage/quota, device gateway (`/ws/device`), Pi bundle hosting |
| Desktop Importer | `src/JukePI.DesktopImporter` (+ `.Core`) | WPF app: YT Music/ARD/Podcast/LibriVox/links via `yt-dlp`+`ffmpeg`, packaging, chunked upload |
| Shared contracts | `src/JukePI.Shared` | DTOs, protocol envelope/constants, `NfcUtils`, JSON options |

### 1.2 Actual Repository Layout (as of this plan)

```text
JoniBox/                     (solution: JukePI.slnx, product name JukePI)
├── src/
│   ├── JukePI.Pi/           Cloud/ (CloudClient, CommandHandler, SyncManager, OtaUpdater, PairingClient, CredentialsStore, WifiInfoProvider)
│   │                        Core/  (AudioEngine, StateMachine, RfidService [IRfidReader/IRfidService, Mfrc522HardwareReader],
│   │                                SimulatedRfidReader, LibraryScanner/Models, AlarmManager, AnnouncementManager,
│   │                                ConfigManager, DisplayManager, StatisticsManager, PiPaths)
│   │                        UI/    (Avalonia: ViewModels, Views: Idle/Player/Pairing/Error/UnknownTag/AlarmOverlay/... , AmbientTheme)
│   ├── JukePI.Shared/       Dtos/, Json/, Protocol/DeviceProtocol.cs, Utils/NfcUtils.cs
│   ├── JukePI.WebApp/       Auth/, Components/{Pages,Dialogs,Layout,Shared,Theme}, Data/{AppDbContext,Entities,Migrations},
│   │                        Endpoints/, Media/, Options/CloudOptions.cs, Realtime/, Services/, Workers/, wwwroot/, Program.cs
│   ├── JukePI.DesktopImporter/        WPF UI
│   └── JukePI.DesktopImporter.Core/   Providers/, Services/, Models/
├── test/                    JukePI.Pi.Test, JukePI.WebApp.Test (uses SqliteDbFixture), JukePI.DesktopImporter.Test (xUnit)
├── scripts/                 bootstrap-pi.sh, build_pi_bundle.sh, setup_piper.sh, uninstall.sh
├── jukepi-install.sh        Idempotent Pi OS/kiosk/systemd installer (LF only)
├── Dockerfile, docker-compose.yml, Caddyfile, .env.example   (repo root)
├── alarms/, assets/         Bundled alarm MP3s, default mascots/splash, print templates
├── .github/workflows/build-and-release.yml
├── PROJECT.md, INSTALL.md, docs/PLANNED_EXTENSIONS.md
└── jukepi-prototype.py, deploy.ps1, config.json, requirements.txt   (legacy leftovers — verify, remove if unused)
```

### 1.3 Tech Stack

- **.NET 10** everywhere. Pi: Avalonia 11.2.5, CommunityToolkit.Mvvm, `Iot.Device.Bindings` (MFRC522), QRCoder. WebApp: MudBlazor 9, EF Core 10 + Npgsql, SkiaSharp, TagLibSharp, OpenIdConnect. Tests: xUnit.
- Pi audio via a persistent headless `mpv` (`--input-ipc-server`), ReplayGain, web-radio leveling.
- Pi software version lives **only** in `<Version>` of `src/JukePI.Pi/JukePI.Pi.csproj`.

### 1.4 Core Architectural Invariants (Do Not Break)

These are taken from PROJECT.md; the new features must conform to them or explicitly amend them (with a documented rationale).

- **Offline-first playback:** albums, covers, config, alarms live on the Pi; playback, alarms, bedtime, touch controls work offline. *(Spotify streaming is inherently online — see 4.1.)*
- **Zero open ports on the Pi:** no listening sockets reachable from the network. Only outbound HTTPS/WSS. *Loopback-only (127.0.0.1) helper endpoints are acceptable and must be explicitly documented. The only other exception is the temporary, LAN-only Spotify Zeroconf linking mode (F1, opt-in, default off, auto-timeout).*
- **Strict multi-tenant isolation:** every query, file access, WS event, and backup is scoped by `HouseholdId`.
- **Hardware volume protection:** every playback path (music, audiobook, radio, alarm, announcement, **and Spotify**) must go through `AudioEngine.virtual_to_real_volume`-equivalent logic with `max_hardware_limit`.
- **No plaintext tokens in the database:** SHA-256 hashes only (`TokenCrypto`); raw token shown once.
- **No media scraping on the cloud server** (`yt-dlp`, `deno`, `python3` are never part of the server image).
- **Atomic file persistence on the Pi** (temp file + flush/fsync + atomic replace) for `config.json`, `alarms.json`, `album.json`, `statistics.json`, `device_credentials.json`.
- **OTA safety:** SHA-256 verification, tar path-traversal/symlink checks, rollback; never overwrite `config.json`, `device_credentials.json`, `alarms.json`, `music/`, `assets/piper/`.
- Touch targets ≥ `60×60 px` (≥ `80 px` for alarm dismiss/snooze). `.sh` files strictly LF.
- Never commit secrets, `.env`, `appsettings.Development.json`, or real user media.

---

## 2. Coding Rules (Binding for All Agents)

### 2.1 Language

- **English only** for: source code, identifiers, comments, XML docs, logs, test names, commit messages, config keys, and all technical documentation (`PROJECT.md`, `INSTALL.md`, `docs/*`).
- **German only** for user-facing strings (Pi UI, Blazor WebApp, Desktop Importer UI, TTS announcements, user-visible errors).
- *Open-source note:* keep all user-facing strings in resource/constant files (not scattered inline) in every new feature, so a later i18n pass is cheap. Do not build the i18n system now.

### 2.2 Clean Code & Modularity

- Small, single-purpose classes and methods (SRP); prefer composition and interfaces over inheritance. Dependencies via DI; no static global state.
- Every new capability sits behind an **interface** with swappable implementations (examples: `IPlaybackBackend`, `IAuthProvider`, `ICredentialStore`, `ITagReader`). Selection happens through configuration in the composition root only.
- No magic numbers/strings: named constants or options classes. Options classes are validated at startup.
- Intention-revealing names, no dead code, no commented-out code, no duplication (extract). Prefer immutable records for DTOs. Async all the way, always pass `CancellationToken`.
- Keep files focused (rule of thumb: < 300 lines per class; split otherwise). Razor pages stay thin: logic goes into services/view models.
- Error handling: no swallowed exceptions; log with context (structured logging, English).
- Platform-specific code (Linux/Pi, Windows) is isolated behind an abstraction so it can be unit-tested with fakes.

### 2.3 Tests

- Each feature ships with unit tests (and integration tests where DB/HTTP is involved). Hardware and external processes (RFID, `mpv`, `go-librespot`) are always abstracted and faked in tests.
- All three suites must be green before each commit that touches the respective project:

```powershell
dotnet test test/JukePI.Pi.Test
dotnet test test/JukePI.WebApp.Test
dotnet test test/JukePI.DesktopImporter.Test
# and for deployment-related changes:
docker build -t jukepi:local .
```

- Do not weaken or delete existing tests to make a change pass. Bugs found on the way get a regression test.

### 2.4 Git & Commits

- **Commit regularly** — one logical, compilable, green step per commit. Never accumulate a whole phase in one commit.
- **Conventional Commits**, English, imperative: `feat(pi): add sleep timer service`, `fix(webapp): ...`, `refactor(shared): ...`, `docs: ...`, `test: ...`, `chore: ...`, `build: ...`. Scopes: `pi`, `webapp`, `importer`, `shared`, `docker`, `ci`, `docs`.
- Breaking changes use `!` / `BREAKING CHANGE:` footer (e.g., DB provider switch, config key renames) and need a migration note in `INSTALL.md`.
- Never commit generated output (`bin/`, `obj/`, `.local-data/`) or secrets.

### 2.5 Documentation Must Stay in Sync

On every change, **in the same commit or PR**, update what it touches:

| Change | Update |
|---|---|
| Architecture, modules, schema, API/WS protocol, config keys, invariants | `PROJECT.md` |
| Setup scripts, Docker/compose, env vars, auth setup, hardware setup | `INSTALL.md` (+ `.env.example`) |
| Planned item completed or design changed | this file (status tables in section 5) |
| New env var / option | `.env.example`, `CloudOptions`/Pi config docs |

Also bump the Pi `<Version>` (only in the `.csproj`) when Pi behavior changes and an OTA should be offered, and keep the DB migrations/seed docs current.

### 2.6 Definition of Done (per task)

- [ ] Code follows 2.1–2.2; no new warnings
- [ ] Tests added/updated and all suites green
- [ ] `PROJECT.md` / `INSTALL.md` / `.env.example` updated where affected
- [ ] This file's status table updated
- [ ] Committed with a Conventional Commit message

---

## 3. Target State (Summary of Requested Features)

| # | Feature | One-liner |
|---|---|---|
| F1 | Spotify streaming tiles (optional, **off by default**) | Albums/playlists as tiles, analogous to radio tiles, played via `go-librespot`; Zeroconf linking, then stored credentials |
| F2 | Tile system toggle + on-device browsing | Tiles can be switched off; then albums are browsed and played on the Pi touchscreen |
| F3 | Optional / pluggable auth | Keycloak/OIDC optional; built-in local accounts with own credential storage for self-hosting |
| F4 | USB RFID reader support | Plug-and-play USB HID/serial readers as alternative to soldering an RC522 |
| F5 | Sleep trainer / wake-up traffic light + night light | Configurable colors, **disabled by default** |
| F6 | Sleep timer | "Another 30 min", then auto-pause even when a tile is still on the box |
| F7 | SQLite by default | PostgreSQL becomes optional (external) |

---

## 4. Feature Specifications & Design Decisions

> Decisions marked **(proposed)** are recommendations made during planning; the implementing agent may refine them but must document deviations here.

### 4.1 F1 — Spotify Streaming Tiles via go-librespot

**Goal:** A tile can reference a Spotify album or playlist. Placing it on the box streams it through `go-librespot` — exactly like a radio tile streams a URL.

**Design (proposed):**

- **New media type** `spotify` next to `album` and `radio` (Pi `album.json`, WebApp `MediaType` enum, DTOs in `Shared`). A spotify item stores `spotify_uri` (`spotify:album:…` / `spotify:playlist:…`), title, artist/owner, cover. It consumes `0` bytes quota (like radio). Accept pasted `open.spotify.com` links and normalize to URIs.
- **Playback abstraction:** introduce `IPlaybackBackend` (`Play`, `Pause`, `Resume`, `Next`, `Previous`, `Seek`, `SetVolume`, `Stop`, state events). `MpvPlaybackBackend` = current `AudioEngine` behavior; `SpotifyPlaybackBackend` talks to `go-librespot`. The state machine/UI only know the interface. **Prerequisite refactor** before adding Spotify.
- **go-librespot integration:** run as a managed child process or systemd service on the Pi. Control via its local API (HTTP + WebSocket, **bound to `127.0.0.1` only** → documented exception to “zero open ports”; never reachable from the network). Start playback with a context URI through its API; map its events (track/metadata/pause/stop) to the same player state used for mpv.
- **Audio device arbitration:** `mpv` and `go-librespot` must not hold ALSA/PipeWire at the same time. Stop/pause one backend before starting the other; alarms/announcements must still be able to interrupt Spotify and resume it.
- **Volume:** apply `max_hardware_limit` to Spotify volume too (set via API; no path may bypass the cap). Document normalization behavior (Spotify’s own normalization vs. ReplayGain).
- **Optional and disabled by default:** Spotify is completely optional. `spotify.enabled = false` by default (Pi config, synced from WebApp Settings). While disabled: `go-librespot` is not installed/started, **no extra ports are opened**, no Spotify UI (tile type, dialog, linking) is shown in the Pi UI or WebApp, and the Pi behaves exactly as without the feature. Enabling is an explicit opt-in per box (Settings → Spotify) with a visible notice about the opened ports and the Premium requirement. The installer step is opt-in (`--with-spotify`).
- **Authentication to Spotify (no API key):** requires a **Spotify Premium** account; `go-librespot` logs in as a normal Spotify account, not via Web API client credentials. Two-stage credential strategy:
  1. **Initial linking via `zeroconf`:** while linking mode is active, the box appears as a Spotify Connect device in the LAN; the parent selects it once in the Spotify app and `go-librespot` receives the login. Linking mode is started explicitly (WebApp button → command, or Pi settings screen), shows a German instruction + countdown on the Pi display, and **times out automatically** (proposed: 5 min), after which the Zeroconf listener is closed again.
  2. **Permanent operation via `stored` credentials:** after a successful login `go-librespot` persists its credentials in its state directory (`<JUKEPI_HOME>/spotify/`, directory `0700`, files `0600`) and reuses them (`credentials.type: stored`). No Zeroconf port is needed in normal operation.
  - **Required network access (verify against the pinned go-librespot version while implementing, then freeze in `INSTALL.md`):**
    - *During linking only (Zeroconf):* inbound **UDP 5353** (mDNS, multicast `224.0.0.251`) plus one inbound **TCP port** for the Zeroconf HTTP endpoint. Pin it to a fixed value via `zeroconf_port` (proposed `5354`) instead of a random one so firewall rules are predictable. LAN-only, never forwarded to the internet. Pi and phone must be in the same subnet/VLAN (mDNS does not cross routers).
    - *During normal operation:* **outbound only** (Spotify AP/CDN over TCP 443/4070 and `dns`). The go-librespot control API/WebSocket (default `3678`) binds to `127.0.0.1` **only**.
  - **Invariant amendment:** “Zero open ports on the Pi” is relaxed **only** while Spotify is enabled and linking mode is active (Zeroconf ports above); the loopback API is the second documented exception. Both must be listed in `PROJECT.md` (invariants) and `INSTALL.md` (firewall table). Provide a “Disconnect Spotify” action that stops go-librespot, deletes the stored credentials, and closes everything again.
  - **Security:** the Pi is **never** given the household’s cloud secrets; the Cloud never sees Spotify credentials/tokens (no Spotify secrets in the DB, backups, or WS protocol — only link status `unlinked | linking | linked` and the account display name). The credentials directory must be excluded from logs, backup ZIPs, and the support/diagnostics output.
- **Metadata & covers:** resolve title/cover for a pasted link without requiring a Spotify developer app, if possible (e.g., public oEmbed); optional Spotify Web API integration only if the user configures client credentials (self-host option, `CloudOptions`). Cache cover into the normal cover pipeline.
- **Packaging/OTA:** `go-librespot` binary (arm/arm64) installed by `jukepi-install.sh` (pinned version + checksum), optional (`--with-spotify`, off by default). **OTA must never overwrite or delete** the Spotify state: `<JUKEPI_HOME>/spotify/` (stored credentials) and the generated `go-librespot` config are added to the OTA preserve list next to `config.json`, `device_credentials.json`, `alarms.json`, `music/`, `assets/piper/` (extend `OtaUpdater` + a regression test that asserts the credentials survive a swap and a rollback; update the invariants in `PROJECT.md`). OTA may update the binary only if a newer pinned version ships in the bundle, and only when Spotify is installed. Document licensing (GPL-3.0 for go-librespot, run as separate process, not linked).
- **Legal/ToS note** in `INSTALL.md`: personal use, Premium required, no redistribution of audio, disclaimer that the project is not affiliated with Spotify.
- **Offline behavior:** Spotify tiles show a friendly German “no internet” state when offline.
- **WebApp UI:** “Add Spotify tile” dialog analogous to `RadioBuilder.razor` (paste link → preview → save → assign tile). Sync via a new sync job or `update_meta`.
- **Tests:** fake `go-librespot` HTTP/WS server for unit tests; backend-switching tests; volume cap tests.

**Open questions:** exact Zeroconf port/mDNS behavior of the pinned go-librespot version (verify in the Phase 8 spike); Pi 3B resource headroom with Avalonia + mpv + go-librespot (benchmark early in Phase 2).

### 4.2 F2 — Tile System Toggle & On-Device Browsing

**Goal:** `tiles_enabled` (default `true`). When disabled, the Pi does not depend on RFID: kids/parents browse the library on the touchscreen and start items by tapping.

**Design (proposed):**

- New Pi config: `ui.tiles_enabled` (+ synced from WebApp **Settings** via `DesiredConfigJson` / `sync_config`). Add the DTO field in `DeviceConfigDtos.cs`.
- When `false`: the **IdleScreen** becomes a **Library Browser** (grid/list of covers with search/filter by type: Album, Audiobook, Radio, Spotify). Tapping an item = same code path as a known tag scan (`StateMachine.StartItem(album)`), so resume position, statistics, bedtime, volume rules all apply identically.
- Touch-friendly: ≥ `60×60 px` targets, drag-scroll (`DragScrollController` exists), large covers.
- “Tag removed → grace/pause” logic does not apply in browser mode; the player screen gets explicit pause/stop/back.
- Items without a tag are visible in browser mode (the `_albumsByFolder` index already covers unassigned albums). In tile mode, unassigned items remain hidden from the box.
- Optional parental restriction: only items flagged “visible on box” (**open question** — keep v1 simple: all items visible).
- **Tests:** state machine start-from-browse, config sync, ViewModel navigation; screen-mode FSM additions documented in `PROJECT.md`.

### 4.3 F3 — Optional Auth Provider & Local Credential Storage

**Goal:** Self-hosters don’t need Keycloak. Support multiple auth modes selected by config.

**Design (proposed):**

- Config: `Auth:Mode` = `Local` (**default**) | `Oidc`. (`Keycloak` section becomes a generic `Oidc` section: `Authority`, `ClientId`, `ClientSecret`, scopes, `RequireHttpsMetadata`, `MetadataAddress`; don't keep reading the old `Keycloak__*` variables. We don't need backward compatibility.)
- Introduce `IAuthProvider`/setup abstraction in `Auth/`; `Program.cs` only registers the selected provider. `UserProvisioningService` is reused (JIT household creation), keyed by `(Provider, Subject)` instead of `OidcSub` only.
- **Local mode:** ASP.NET Core Identity-style (or a minimal custom) account store in the application DB: email/username + password hashed with **PBKDF2/Argon2 via `PasswordHasher`**, cookie auth (`HttpOnly`, `SameSite=Lax`, DataProtection keys persisted), lockout/rate limiting on login, CSRF protection.
- **First-run setup wizard:** if no user exists, `/setup` creates the first admin + household (disabled after first user). Registration policy option: `Auth:Local:AllowRegistration` (default `false`; additional users via existing 24h **invite** links).
- Password reset: no email requirement; admin can reset users; CLI/env-based emergency reset documented. Optional SMTP is a later enhancement.
- **Entities/migrations:** add `LocalCredentials`/password hash fields; `Users.OidcSub` generalized (`AuthProvider`, `AuthSubject`) — provide an EF migration preserving existing Keycloak users.
- Device/Companion/Provisioning token mechanisms are unchanged (auth-mode independent).
- **Tests:** login/lockout, first-run wizard, invite redemption in both modes, tenant isolation unaffected, OIDC regression.
- **Docs:** `INSTALL.md` split: “Quick start (Local auth)” vs “Advanced: OIDC / Keycloak / Authentik / etc.”.

### 4.4 F4 — USB RFID Reader Compatibility

**Goal:** Plug-and-play USB readers instead of soldering an RC522 onto GPIO.

**Design (proposed):**

- Introduce `ITagReader` (or keep and extend `IRfidReader`) with implementations selected by config `rfid.reader` = `auto` | `rc522` | `usb-hid` | `usb-serial` | `simulated`:
  - **USB HID keyboard-emulation readers** (most common cheap 125 kHz/13.56 MHz readers: they “type” the UID + Enter): read from `/dev/input/event*` (evdev) **exclusively** (grab the device so the kiosk UI/OS does not receive the keystrokes). Config: device path or vendor/product ID; digit/hex layout and UID format (decimal vs. hex, byte order) must normalize through `NfcUtils.NormalizeTagId()` so tiles stay compatible with RC522-registered tags.
  - **USB serial/CDC readers** (e.g., PN532/RDM6300-style): `/dev/ttyUSB*`/`ttyACM*` with a simple parser interface.
  - Document tested readers in a compatibility table in `INSTALL.md`.
- **Tag-presence semantics:** keyboard readers only emit a scan once and do **not** report removal. The grace-period/“tile removed” behavior needs a strategy: reader capability flag (`SupportsRemovalDetection`); for readers without it, use a re-read timeout heuristic (reader re-emits while tag is present) or a configurable “tag removed after N seconds without re-read” — document the limitation honestly. Place this logic in a small adapter, not the state machine.
- `auto` mode: prefer a connected USB reader, else RC522, else log + simulated off.
- `jukepi-install.sh`: udev rule / permissions for `/dev/input` & tty access for the `jukepi` user (least privilege, documented).
- **Tests:** parsers with sample byte/key streams, UID normalization parity with RC522, removal-heuristic timing with fake clock.

### 4.5 F5 — Sleep Trainer / Wake-Up Traffic Light (“OK-to-Wake”) & Night Light

> Source description: *"Schlaftrainer / Aufwach-Ampel („OK-to-Wake“) & Nachtlicht: Display, Bedtime and Alarms exist already. Instead of only a locked screen, the display can glow warm and dimmed at night and switch to a sunny/green motif at the configured wake time (“you may get up”)."*

**Design (proposed):**

- **Disabled by default:** `sleep_trainer.enabled = false`. When disabled, behavior is exactly as today (bedtime screen / display sleep).
- **Config (`sleep_trainer`):** `enabled`, `night_start`/`night_end` or reuse bedtime windows (weekday/weekend), `wake_time` (weekday/weekend), `green_duration_minutes` (how long “OK to get up” stays), **user-configurable colors** for each phase (hex): `night_color` (default warm dim amber/red), `wake_color` (default sunny/green), optional `pre_wake_color` (e.g., yellow/orange “almost time”); `night_brightness_percent`, `show_clock`, `show_mascot` toggles.
- **Phases** (new `SleepPhase` evaluated by a pure, testable `SleepTrainerScheduler`): `Off` → `Night` (warm dim light) → `PreWake` (optional) → `WakeOk` (green/sunny + friendly mascot) → `Off`. Integrates with `StateMachine`/`DisplayManager`: the display does **not** go to DPMS sleep during `Night` when the night light is on; wake touch/RFID rules from bedtime still apply; alarm overlay takes priority over everything.
- **Brightness control:** software dimming overlay (Avalonia) is the portable baseline; hardware backlight control is optional (document per display).
- **UI:** new `SleepTrainerView` (full-screen color/motif; no flashing, eye-friendly).
- **WebApp:** Settings section with enable switch (off by default), time pickers, **color pickers** (MudBlazor `MudColorPicker`) with live preview, “Test now” command (`SLEEP_TRAINER_PREVIEW` over WS). Config via the normal `sync_config` flow; all offline-capable on the Pi afterwards.
- **Tests:** scheduler across midnight, weekday/weekend, DST, disabled-by-default, color validation; state machine precedence (alarm > announcement > trainer > bedtime).

### 4.6 F6 — Sleep Timer (“Another 30 Minutes”)

> Source description: *"Sleep timer: on the Pi (small moon icon) or via WebApp “15 / 30 min” or “fade out gently and stop after the current chapter”."* The **user’s decision:** chapter-based stopping is unreliable (audiobooks vary a lot) → time-based timer **“30 min”**, after which playback is paused **even though the tile is still on the box**.

**Design (proposed):**

- New `SleepTimerService` (Pi, `Core/`), independent of the backend (mpv/Spotify) via `IPlaybackBackend`. Presets `15 / 30 / 45 / 60` (configurable list) + custom; cancel/extend.
- On expiry: **gentle fade-out** (e.g., last 30–60 s linear volume ramp, respecting `max_hardware_limit`), then **pause** and save audiobook position; restore the user’s volume afterwards. The tile staying on the reader must **not** resume playback (suppress “same tag present” auto-resume; resume requires lifting and re-placing the tile or pressing play).
- Persist timer state in memory only (reset on reboot is fine) but expose remaining time in status snapshots.
- **Pi UI:** small moon icon on the `PlayerView` opens a touch overlay (≥ 60 px buttons) with presets and a visible countdown badge.
- **WebApp:** Dashboard player card gets the same presets; command `SET_SLEEP_TIMER` / `CANCEL_SLEEP_TIMER` (new `DeviceProtocol` constants) and `sleep_timer_remaining_seconds` in `STATUS_SNAPSHOT`.
- Interplay: alarms and announcements override; timer pauses if playback is paused (decision: **timer keeps running by wall clock** (proposed), document); bedtime enforcement unchanged.
- Optional later: “after current chapter” mode (explicitly out of scope for v1).
- **Tests:** fake clock; fade/pause/no-auto-resume with tag present; cancel/extend; protocol serialization.

### 4.7 F7 — SQLite by Default, PostgreSQL Optional

**Goal:** Zero-dependency self-hosting (single container + volume); external PostgreSQL stays available.

**Design (proposed):**

- Config: `Database:Provider` = `Sqlite` (**default**) | `Postgres`; `ConnectionStrings:Default` (default `Data Source=/data/jukepi.db`). Env: `Database__Provider`.
- **EF Core multi-provider strategy:** provider-neutral entity configuration (no raw Npgsql-only features in the shared model). Replace `jsonb` columns with provider-neutral JSON text (value converters) or conditional column types; replace partial unique indexes (`WHERE Status = 'Pending'`, `WHERE TagId <> ''`) with SQLite-compatible filtered indexes (SQLite supports partial indexes) via provider-conditional DDL. Avoid provider-specific functions in queries.
- **Migrations:** separate migration assemblies per provider (e.g., `Migrations/Sqlite`, `Migrations/Postgres`) with a design-time factory per provider, or a single provider-agnostic snapshot where feasible. `AutoMigrate` remains for both. Document how to add migrations for both.
- **SQLite specifics:** WAL mode, `busy_timeout`, `PRAGMA foreign_keys=ON`; keep write transactions short (`ExecuteUpdate`/atomic quota checks need review since SQLite has no row-level locks; `QuotaService` must stay atomic — use transactions/`BEGIN IMMEDIATE`); no `DateTimeOffset` ordering pitfalls (use converters).
- **Docker:** compose default has **no** postgres service in the default profile; `postgres` becomes an optional profile; `.env.example` defaults to SQLite; volume `/data` holds DB, storage, DataProtection keys.
- **Backup:** document volume backup; the existing backup ZIP export stays provider-independent.
- **Migration path for existing PostgreSQL installs:** documented as “keep `Database__Provider=Postgres`”; optional export/import via the backup ZIP.
- **Tests:** the existing `SqliteDbFixture` already exists — extend the suite so the schema/constraint/tenant-isolation tests run against **SQLite and (CI, optional, via Testcontainers/service container) PostgreSQL**.

### 4.8 Cross-Cutting Open-Source Readiness Checklist

Needed for a clean public release (small tasks, Phase 6):

- `LICENSE` (choose; note `go-librespot` is GPL-3.0 and run as a separate process), `README.md` (quick start, screenshots, hardware list, German UI note), `CONTRIBUTING.md`, `CODE_OF_CONDUCT.md`, `SECURITY.md`, issue/PR templates, `CHANGELOG.md` (Conventional Commits based).
- Remove personal data: domains, real hostnames, tokens, DokPloy webhook assumptions; make the CI workflow work for forks (GHCR image, Dokploy step optional).
- Replace/verify bundled assets and alarm MP3s for **license compatibility** (document sources, or make them optional downloads). Check cover art/mascots and `Album Vorlagen.docx`.
- Remove legacy leftovers (`jukepi-prototype.py`, `requirements.txt`, `config.json`, `deploy.ps1`) if unused; scan git history for secrets before publishing.
- Check naming consistency (repo `JoniBox` vs. product `JukePI`) and decide the public name.
- Third-party notices for NuGet packages and `yt-dlp`/`ffmpeg`/`Piper` redistribution terms (Desktop Importer bundling).

---

## 5. Implementation Plan (Phased for AI Agents)

> Order is chosen so that refactors enabling later features come first. Each phase = several small commits. Update the status column when done.

| Phase | Title | Depends on | Status |
|---|---|---|---|
| 0 | Documentation baseline: sync `PROJECT.md`/`INSTALL.md` with the real C# layout, test counts (`27 + 88 + 18 = 133`), commands | — | ☑ |
| 1 | SQLite default + optional PostgreSQL (F7) — `27 + 101 + 18 = 146` tests | 0 | ☑ |
| 2 | Auth abstraction: local accounts + optional OIDC (F3) — `27 + 112 + 18 = 157` tests | 1 | ☑ |
| 3 | Playback backend abstraction (`IPlaybackBackend`) refactor, no behavior change — `31 + 112 + 18 = 161` tests | 0 | ☑ |
| 4 | Sleep timer (F6) — `42 + 114 + 18 = 174` tests | 3 | ☑ |
| 5 | Tile toggle + on-device library browser (F2) — `49 + 116 + 18 = 183` tests | 3 | ☑ |
| 6 | USB RFID reader support (F4) — `59 + 123 + 18 = 200` tests | 0 | ☑ |
| 7 | Sleep trainer / OK-to-Wake + night light (F5) — `66 + 126 + 18 = 210` tests | 0 | ☑ |
| 8 | Spotify via go-librespot (F1) — `91 + 131 + 18 = 240` tests | 3, 5 | ☑ |
| 9 | Open-source release prep (section 4.8) — `98 + 131 + 18 = 247` tests | all | ☑ |

Phases 1–2, 3–5, 6, and 7 are largely independent and can be worked on by separate agents in parallel (separate branches) as long as they do not edit the same files; coordinate via `PROJECT.md`/this table and rebase frequently. Shared hot spots to coordinate: `Program.cs`, `DeviceProtocol.cs`, `DeviceConfigDtos.cs`, `StateMachine.cs`, `AppDbContext.cs`.

### Phase 0 — Documentation Baseline
- Re-verify the repo against `PROJECT.md` and rewrite the stale sections (layout, stack, test commands, invariants referencing Python/`cloud/`/`desktop-v2`). Keep `INSTALL.md` aligned (root `Dockerfile`/`docker-compose.yml`).
- Run the three test suites, record the real test counts.
- *Acceptance:* a new agent can follow `PROJECT.md` without hitting nonexistent paths.

### Phase 1 — SQLite / PostgreSQL (F7)
1. Add `Database:Provider` option + validation; wire `AppDbContext` registration per provider.
2. Make the model provider-neutral (JSON columns, partial indexes, timestamps/GUIDs).
3. Create per-provider migrations; `AutoMigrate`; SQLite pragmas (WAL, FK, busy timeout).
4. Verify atomic quota and token claim logic under SQLite concurrency (add tests).
5. Compose/Docker/`.env.example`/`INSTALL.md`: SQLite default, Postgres as optional profile.
6. Run the test suite on both providers (CI matrix).
- *Acceptance:* `docker compose up` works with only a volume and a public URL; switching to Postgres via env works; all tests pass for both.

### Phase 2 — Auth (F3)
1. Introduce `Auth:Mode`, generic `Oidc` options with legacy `Keycloak__*` fallback.
2. Implement local accounts, first-run wizard, login/logout pages (German UI), lockout/rate limiting.
3. Generalize `Users` identity columns + migration for both providers.
4. Invite flow and household provisioning for both modes; tenant isolation tests.
5. Docs + `.env.example`.
- *Acceptance:* fresh install without any IdP is fully usable; OIDC still works; no plaintext credentials stored.

### Phase 3 — Playback Backend Abstraction
- Extract `IPlaybackBackend` from `AudioEngine`; `MpvPlaybackBackend` keeps all current behavior (volume cap, ReplayGain, radio leveling). Add tests that lock current behavior first.
- *Acceptance:* zero functional change; existing Pi tests green; state machine depends only on the interface.

### Phase 4 — Sleep Timer (F6)
Service + fade + no-auto-resume rule, protocol commands/snapshot field, Pi overlay (moon icon), WebApp dashboard control, tests, docs.

### Phase 5 — Tile Toggle & Browsing (F2)
Config + sync, Library Browser view/ViewModel, state machine start-from-browse path, WebApp settings switch, tests, docs.

### Phase 6 — USB RFID (F4)
`ITagReader` implementations (HID evdev, serial), config + `auto`, removal-detection strategy, installer permissions/udev, compatibility docs, tests.

### Phase 7 — Sleep Trainer (F5)
Config + color validation, `SleepTrainerScheduler`, view + display integration, WebApp settings with color pickers and preview command, defaults **off**, tests, docs.

### Phase 8 — Spotify (F1) ☑
1. `go-librespot` contract & configuration verified: loopback REST API on `127.0.0.1:<api_port>` (`/status`, `/player/play`, `/player/pause`, `/player/resume`, `/player/next`, `/player/prev`, `/player/seek`, `/player/volume`) + WebSocket `/events`; `config.yml` pins `zeroconf_port: 5354`, `server.address: "127.0.0.1"`, `credentials.type: zeroconf|stored`, and persists credentials under `<APP_DIR>/spotify/` (`0700`/`0600`).
2. `media_type: spotify` implemented across `JukePI.Shared` (`SpotifyUtils`, `SpotifyConfigDto`, `SpotifyRuntimeStatusDto`, `DeviceActions.Spotify*`), `JukePI.WebApp` (`AlbumMediaType.Spotify`, `Albums.SpotifyUri` + Postgres & SQLite migrations, `SpotifyMetadataService` via oEmbed + optional Web API), and `JukePI.Pi` (`LibraryScanner`).
3. `SpotifyPlaybackBackend`, `SpotifyProcessManager`, `GoLibrespotClient`, audio device arbitration with `mpv`/alarms/announcements, and strict `VolumeScaler` hardware cap enforcement implemented and tested.
4. `spotify.enabled` (default `false`) gates all Pi UI/playback, daemon lifecycle, and WebApp builder tab; Zeroconf linking with auto-timeout + `stored` transition + `Disconnect`; `--with-spotify` opt-in installer step in `jukepi-install.sh`; `spotify/` added to `OtaUpdater` preserve list with swap/rollback regression tests; firewall/port table & invariant amendments documented in `INSTALL.md` and `PROJECT.md`.
5. WebApp `/settings/spotify` (`SpotifySettings.razor`) and gated `SpotifyBuilder.razor` implemented; all 240 tests (`91 + 131 + 18`) green.

### Phase 9 — Open-Source Release Prep ☑
- Added MIT `LICENSE`, English `README.md`, `CONTRIBUTING.md`, `CODE_OF_CONDUCT.md`, `SECURITY.md`, `THIRD_PARTY_NOTICES.md`, and `CHANGELOG.md`.
- Added `.github/ISSUE_TEMPLATE/` (`bug_report.yml`, `feature_request.yml`) and `.github/PULL_REQUEST_TEMPLATE.md`; updated `.github/workflows/build-and-release.yml` for fork-friendly runs (quiet optional Dokploy webhook, `postgres-tests` release gate, bundled `LICENSE` + `THIRD_PARTY_NOTICES.md` in Desktop ZIP).
- Removed deprecated legacy files (`jukepi-prototype.py`, `requirements.txt`, `JukePI.slnLaunch.user`), updated `.gitignore`, and verified git/repo cleanliness; all 247 tests (`98 + 131 + 18`) green.

---

## 6. Glossary

- **Tile / Kachel:** NFC tag that the household assigns to an album/audiobook/radio/Spotify item.
- **Household:** Tenant; owns library, devices, quota.
- **Box / Device:** A Raspberry Pi appliance paired to a household.
- **Bedtime:** `usage_limits` windows that block playback.
- **OTA:** Atomic over-the-air update of the Pi software bundle from the Cloud.
- **Sleep trainer / OK-to-Wake:** Night-light + wake-time traffic-light display feature (F5).
- **Sleep timer:** Timed auto-pause for bedtime listening (F6).
