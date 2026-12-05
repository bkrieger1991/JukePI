# JukePI — Internationalization (i18n) & Synthetic TTS Removal Plan

> **Purpose:** Self-contained, AI-agent-optimized implementation plan for adding multi-language support (**English `en`** and **German `de`** initially, extensible to any language via JSON catalogs), configurable **time formats (`24h` / `12h`)**, and **removing all synthetic TTS** (`piper`, `pico2wave`, `espeak-ng`).
> **Status:** Approved for implementation. Organized into **3 strictly project-scoped phases** to minimize context/token usage per session.
> **Related docs:** [PROJECT.md](../PROJECT.md) (as-built architecture), [INSTALL.md](../INSTALL.md) (deployment/setup).

---

## 0. How to Execute Each Phase (Low-Token Workflow)

1. Each phase touches a **disjoint set of projects** so you only need to inspect the files relevant to that phase:
   * **Phase 1:** `src/JukePI.Shared`, `src/JukePI.Pi`, `scripts/`, `jukepi-install.sh`, `test/JukePI.Pi.Test`
   * **Phase 2:** `src/JukePI.WebApp`, `test/JukePI.WebApp.Test`
   * **Phase 3:** `src/JukePI.DesktopImporter`, `src/JukePI.DesktopImporter.Core`, `test/JukePI.DesktopImporter.Test`, root docs (`PROJECT.md`, `INSTALL.md`, `CONTRIBUTING.md`)
2. Preserve all hardware, security, multi-tenancy, volume-cap, and OTA invariants listed in [PROJECT.md](../PROJECT.md) §8.
3. Run only the phase-specific `dotnet test` suite during development, and run `dotnet test JukePI.slnx` at the end of Phase 3.

---

## 1. Core Design Decisions

### 1.1 Per-App JSON Catalogs & Shared Engine (`src/JukePI.Shared/Localization/`)
* **Why per-app JSON instead of one giant catalog or `.resx`:**
  * Avoids loading Cloud/Importer strings onto the Raspberry Pi and prevents LLMs/contributors from reading/editing a massive monolithic file in every phase.
  * Adding a new community language requires only copying three clean UTF-8 JSON files (`Locales/<lang>.json` as `EmbeddedResource` in `JukePI.Pi`, `JukePI.WebApp`, `JukePI.DesktopImporter`) and registering the language metadata in `SupportedLanguages`.
  * Zero external NuGet dependencies and zero `.resources.dll` satellite assembly pitfalls in `linux-arm64` OTA bundles.
* **Language Resolution & Fallback Chain:**
  * Exact tag match (e.g. `en-GB`) → primary subtag (`en`) → **technical fallback `en`** → `[key]` sentinel.
  * **Backwards Compatibility for Existing Installs:** Missing `ui.language` in existing `config.json` files and existing rows migrated in `Households` default to `"de"` (and `"24h"`), so upgrading an existing German installation never flips its language unexpectedly. Fresh Cloud setups (`/setup`) detect initial language from browser `Accept-Language` (fallback `"en"`).
* **Placeholders & Plurals:**
  * Indexed/format placeholders (`string.Format(CultureInfo, template, args)`) plus `L.Plural(baseKey, count, ...)` using `<key>.one` and `<key>.other` entries.
* **Reactive Live-Switching (No Restart Required):**
  * Avalonia (`JukePI.Pi`) and WPF (`JukePI.DesktopImporter`) bind to an `INotifyPropertyChanged` indexer (`{Binding L[Player.NoCover]}`). Changing the active language raises `PropertyChanged(new PropertyChangedEventArgs("Item[]"))` (and `IndexerName`), updating all open views immediately at runtime.
* **Automated Catalog Parity (`LocaleCatalogValidator`):**
  * Shared xUnit helper verifying that for every registered language in `SupportedLanguages`:
    1. All keys match the reference catalog (`en.json`) 1:1 (no missing or orphan keys).
    2. All `{0}`, `{1}`, ... format placeholders match across languages.
    3. No empty/whitespace-only translations exist.

### 1.2 Configurable Time Format (`24h` vs. `12h` AM/PM)
* Supported modes: `"24h"` (`14:30`) and `"12h"` (`2:30 PM` / `2:30 AM`).
* **Wire & Storage Invariant:** All persisted config strings (`morning_start`, `evening_end`, `wake_time`, `day_mascot_start`, ...) and alarm times (`Alarms.Time` / `alarms.json`) **remain strictly `HH:mm` (24-hour invariant)** on disk, in DB, and over WebSocket/REST.
* `LocaleTimeFormatter` in `JukePI.Shared` formats `TimeOnly` / `DateTime` / `"HH:mm"` strings purely at the UI layer and drives `MudTimePicker` (`AmPm="@Is12Hour"`) in the WebApp.

### 1.3 Complete Removal of Synthetic TTS (`piper`, `pico2wave`, `espeak-ng`)
* **Rationale:** Synthetic offline TTS (`piper`, `pico2wave`, `espeak-ng`) added heavy maintenance, script/model download complexity, and robotic voice quality.
* **New Announcement Model (Language-Agnostic & Clean):**
  1. **Text & Quick-Preset Announcements (`ANNOUNCE_TTS` protocol action kept for wire compatibility):** Plays the synthesized two-tone chime (`chime_enabled = true` by default) and displays the large emoji + localized message text on the `800×480` `AnnouncementOverlayView` for `display_hold_seconds` (or until dismissed). Zero TTS binaries or `.onnx` models needed!
  2. **Voice Announcements (`ANNOUNCE_AUDIO`):** Real parent voice recordings captured via `voiceRecorder.js` in the WebApp (unchanged).
* **Clean Removal & OTA Safety Rules:**
  * Remove `scripts/setup_piper.sh`, `--with-piper` from `scripts/bootstrap-pi.sh`, `--keep-piper` from `scripts/uninstall.sh`, and `espeak-ng` / `libttspico-utils` from `jukepi-install.sh`.
  * **CRITICAL OTA SAFEGUARD:** Because `OtaUpdater` copies `scripts/` non-destructively onto existing Pis, **do NOT delete** `scripts/ota-migrations/002_ensure_piper_if_enabled.sh`. Replace its contents with a 3-line POSIX/bash no-op (`#!/usr/bin/env bash` + `exit 0`, **without** `# jukepi-migration: requires-root`) so OTA overwrites the old script cleanly on existing boxes.
  * Remove `TtsEngine`, `PiperModel`, and `PiperLengthScale` from `AnnouncementConfigDto` (legacy JSON properties in existing `config.json` files are ignored harmlessly during deserialization), `CommandHandler` (remove on-demand `002` migration trigger), `BoxSettings.razor`, and `Pair.razor`.

---

## 2. Three-Phase Implementation Roadmap

### Phase 1: Shared Localization Core + Raspberry Pi Appliance + TTS Removal
**Scope:** `src/JukePI.Shared`, `src/JukePI.Pi`, `scripts/`, `jukepi-install.sh`, `config.json`, `test/JukePI.Pi.Test`

1. **`src/JukePI.Shared`:**
   * Add `Localization/LanguageInfo.cs` & `SupportedLanguages.cs` (`"de"` Deutsch, `"en"` English; helper `NormalizeOrFallback(string? code, string defaultCode = "en")`).
   * Add `Localization/TimeFormatMode.cs` & `LocaleTimeFormatter.cs` (`NormalizeTimeFormat`, `FormatTime(TimeOnly, timeFormat, culture)`, `FormatClock(DateTime, timeFormat, culture)`, `FormatDateLong(DateTime, culture)`).
   * Add `Localization/JsonCatalogLoader.cs`, `ILocalizer.cs`, `JsonLocalizer.cs`, and `LocaleCatalogValidator.cs` (reusable in all 3 test projects).
   * Update `UiConfigDto` in `src/JukePI.Shared/Dtos/DeviceConfigDtos.cs`:
     * Add `[JsonPropertyName("language")] public string Language { get; set; } = "de";` (normalized via `SupportedLanguages`, defaulting missing/legacy values to `"de"`).
     * Add `[JsonPropertyName("time_format")] public string TimeFormat { get; set; } = "24h";` (`"24h"` | `"12h"`).
   * Simplify `AnnouncementConfigDto`: keep `Enabled`, `MinVolume`, `ChimeEnabled`, `DisplayHoldSeconds`; remove `TtsEngine`, `PiperModel`, `PiperLengthScale`.
2. **Synthetic TTS Removal (`src/JukePI.Pi` & `scripts/`):**
   * Simplify `AnnouncementManager.cs`: keep chime WAV generation (`EnsureChimeFile`), localized `DefaultPresets` lookup (via `ILocalizer` or preset key map), and ephemeral voice clip staging; delete all `piper` / `pico2wave` / `espeak-ng` process synthesis, `.onnx` discovery, config sanitization, and preset WAV caching.
   * Remove `ResolvePiperDir` / `ValidTtsEngines` from `PiPaths.cs` and remove the on-demand `002` migration trigger from `CommandHandler.cs`.
   * Delete `scripts/setup_piper.sh`; turn `scripts/ota-migrations/002_ensure_piper_if_enabled.sh` into an `exit 0` no-op; strip Piper flags/references from `scripts/bootstrap-pi.sh`, `scripts/build_pi_bundle.sh`, `scripts/uninstall.sh`, `jukepi-install.sh` (including `espeak-ng` and `libttspico-utils` apt entries), and root/Pi `config.json`.
3. **Raspberry Pi UI (`src/JukePI.Pi/UI/`):**
   * Create `src/JukePI.Pi/Locales/de.json` and `src/JukePI.Pi/Locales/en.json` (`EmbeddedResource`).
   * Create reactive `PiTranslationSource` (`INotifyPropertyChanged` indexer `this[string key]` + `TimeFormat` + `Culture` properties) wired to `ConfigManager` updates so `APPLY_CONFIG` / `sync_config` switches the kiosk language and clock format live on screen.
   * Migrate `PiUiStrings.cs`, all ViewModels (`MainViewModel`, `LibraryBrowserViewModel`, `RfidSimulatorViewModel`), and all `.axaml` views/overlays (`IdleView`, `PlayerView`, `LibraryBrowserView`, `PairingView`, `SleepTrainerView`, `UnknownTagView`, `ErrorView`, `AlarmOverlayView`, `AnnouncementOverlayView`, `TrackListOverlayView`, `SleepTimerOverlayView`, `SpotifyLinkingOverlayView`, `RfidSimulatorWindow`) from hardcoded strings / `{x:Static}` to `{Binding L[...]}` and `LocaleTimeFormatter`.
   * Replace rigid button widths (e.g. `Width="154"` in `PlayerView.axaml`) with `MinWidth` + `Padding` + `TextTrimming="CharacterEllipsis"` while preserving touch targets (`≥ 60×60 px`, `≥ 80 px` on alarms).
4. **Verification:**
   * Update and add xUnit tests in `test/JukePI.Pi.Test` (catalog parity `de` == `en`, fallback chain, `24h`/`12h` formatting, live `PiTranslationSource` notifications, chime-only `AnnouncementManager`, updated `OtaMigrationRunnerTests`).
   * Run `dotnet test test/JukePI.Pi.Test`.

---

### Phase 2: Cloud Server & Blazor WebApp
**Scope:** `src/JukePI.WebApp`, `test/JukePI.WebApp.Test`

1. **Database Schema & Language Context:**
   * Update `src/JukePI.WebApp/Data/Entities/IdentityEntities.cs`:
     * `Household`: add `DefaultLanguage` (`string`, default `"de"`, max 16) and `TimeFormat` (`string`, default `"24h"`, max 8).
     * `User`: add `PreferredLanguage` (`string?`, max 16) and `PreferredTimeFormat` (`string?`, max 8).
   * Generate **one** EF Core migration pair covering both `AppDbContext` (`Data/Migrations/`) and `SqliteAppDbContext` (`Data/Migrations/Sqlite/`).
   * Extend `IHouseholdContext` / request pipeline:
     * Authenticated resolution: `User.PreferredLanguage ?? Household.DefaultLanguage ?? cookie ?? Accept-Language ?? "en"` (same cascade for `TimeFormat` with `"24h"` fallback).
     * Unauthenticated pages (`/setup`, `/login`, `/register`, `/pair`, `/invite`): read `jukepi_lang` cookie → `Accept-Language` header → `"en"`, with a compact language selector pill in the header/card; `/setup` persists the chosen language into the newly created `Household` and admin `User`.
   * Device pairing & 1-command provisioning (`PairingService`, `ProvisioningService`): seed new device's initial `DesiredConfigJson` (`ui.language`, `ui.time_format`) from `Household.DefaultLanguage` and `Household.TimeFormat`, and remove `WithPiper` / `--with-piper` command generation.
   * `/api/importer/me` (`ImporterEndpoints` + `ImporterMeResponse` in `JukePI.Shared`): include household `language` and `time_format`.
2. **WebApp UI, MudBlazor & Presets:**
   * Create `src/JukePI.WebApp/Locales/de.json` and `src/JukePI.WebApp/Locales/en.json` (`EmbeddedResource`).
   * Register scoped `ILocalizer` + custom `MudLocalizer` backed by the active JSON catalog, and synchronize `CultureInfo.DefaultThreadCurrentUICulture` / circuit culture for date & number formatting.
   * Migrate all `.razor` layouts, pages, dialogs, `*UiStrings.cs`, and user-facing endpoint messages to `ILocalizer`.
   * Add **Language** and **Time Format (`24h` / `12h`)** selectors to:
     * `HouseholdSettings.razor` (household defaults + current user's personal preference),
     * `BoxSettings.razor` (per-box `ui.language` and `ui.time_format`; also remove obsolete TTS/Piper fields),
     * `MainLayout.razor` account menu (quick language switch).
   * Bind all `MudTimePicker` controls (`Alarms`, `BoxSettings`, `SleepTrainerSettings`) to `AmPm="@(HouseholdContext.TimeFormat == "12h")"` and format displayed times via `LocaleTimeFormatter`.
   * Localize `Announce.razor` quick presets (text + chime explanation instead of TTS) and `RadioBuilder.razor` curated kids radio presets (curated DE + EN station sets filtered by active language, with a toggle to show all).
   * Update `wwwroot/offline.html` with lightweight `navigator.language` DE/EN text switching.
3. **Verification:**
   * Add xUnit tests in `test/JukePI.WebApp.Test` (WebApp JSON catalog parity `de` == `en`, SQLite + Postgres schema migration check, household/user language cascade, pairing config seeding, updated `PhaseS1`/`PhaseS4` provisioning tests without `--with-piper`).
   * Run `dotnet test test/JukePI.WebApp.Test`.

---

### Phase 3: Windows Desktop Media-Importer & Open-Source Documentation
**Scope:** `src/JukePI.DesktopImporter`, `src/JukePI.DesktopImporter.Core`, `test/JukePI.DesktopImporter.Test`, `PROJECT.md`, `INSTALL.md`, `CONTRIBUTING.md`

1. **Desktop Importer (`WPF` + `.Core`):**
   * Create `src/JukePI.DesktopImporter/Locales/de.json` and `src/JukePI.DesktopImporter/Locales/en.json` (`EmbeddedResource`).
   * Add `ImporterTranslationSource` (`INotifyPropertyChanged` indexer) + persisted local UI language/time-format preference in user config:
     * Startup priority: saved explicit user choice → household `language` from `/api/importer/me` (when connected) → `CultureInfo.CurrentUICulture` → `"en"`.
   * Add a compact language selector (`DE` / `EN`) in the top header bar of `MainWindow.xaml`.
   * Migrate all XAML views (`MainWindow`, `DiscoveryView`, `AlbumDetailView`, `QueueView`, `ConnectionDialog`) and ViewModels/service status messages to localized keys.
   * Label German-only discovery source clearly when UI language != `de` (e.g. `ARD Audiothek (DE)` in `DiscoveryViewModel`).
2. **Documentation & Contributor Guide:**
   * Update [PROJECT.md](../PROJECT.md):
     * Amend §8 Rule 1 from *"German only"* to *"All user-facing strings must be localized via `Locales/<lang>.json` (`de` and `en` required, technical fallback `en`); never hardcode inline UI copy"*.
     * Update §4.1 (`config.json` schema), §4.5 (chime + text & voice announcements without synthetic TTS), and §5.3 (`Users`/`Households` columns).
   * Update [INSTALL.md](../INSTALL.md): remove Piper TTS setup/flags and document multi-language & time-format settings.
   * Update [CONTRIBUTING.md](../CONTRIBUTING.md): add a concise *"Adding a New Language"* guide (register in `SupportedLanguages.cs` → copy `en.json` to `<code>.json` in `Pi`, `WebApp`, `DesktopImporter` → run `dotnet test JukePI.slnx`).
3. **Final Verification:**
   * Add Desktop Importer catalog parity & ViewModel localization tests in `test/JukePI.DesktopImporter.Test`.
   * Run full solution verification: `dotnet test JukePI.slnx` and `dotnet build src/JukePI.DesktopImporter/JukePI.DesktopImporter.csproj`.
