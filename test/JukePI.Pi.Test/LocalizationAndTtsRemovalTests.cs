using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using JukePI.Pi.Core;
using JukePI.Pi.UI;
using JukePI.Pi.UI.ViewModels;
using JukePI.Shared.Dtos;
using JukePI.Shared.Localization;

namespace JukePI.Pi.Test;

public sealed class LocalizationAndTtsRemovalTests : IDisposable
{
    private readonly string _tempRoot;

    public LocalizationAndTtsRemovalTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"jukepi_i18n_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public void PiLocaleCatalogs_HaveCompleteParityBetweenEnAndDe()
    {
        var errors = LocaleCatalogValidator.ValidateAssemblyCatalogs(typeof(PiTranslationSource).Assembly);
        Assert.Empty(errors);
    }

    [Fact]
    public void JsonLocalizer_FallbackChainAndPluralizationWorkAsExpected()
    {
        var catalogs = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["en"] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Greeting"] = "Hello {0}",
                ["OnlyInEn"] = "English fallback",
                ["Track.one"] = "{0} track",
                ["Track.other"] = "{0} tracks"
            },
            ["de"] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Greeting"] = "Hallo {0}",
                ["Track.one"] = "{0} Titel",
                ["Track.other"] = "{0} Titel"
            },
            ["en-gb"] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Greeting"] = "Cheerio {0}"
            }
        };

        // Exact regional match + primary subtag fallback
        var gb = new JsonLocalizer(catalogs, "en-GB");
        Assert.Equal("Cheerio Alice", gb.Format("Greeting", "Alice"));
        Assert.Equal("English fallback", gb["OnlyInEn"]);

        // Primary subtag match (de-AT -> de) + technical fallback to en + sentinel for unknown key
        var deAt = new JsonLocalizer(catalogs, "de-AT");
        Assert.Equal("de", deAt.Language);
        Assert.Equal("Hallo Bob", deAt.Format("Greeting", "Bob"));
        Assert.Equal("English fallback", deAt["OnlyInEn"]);
        Assert.Equal("[Does.Not.Exist]", deAt["Does.Not.Exist"]);

        // Pluralization
        Assert.Equal("1 track", gb.Plural("Track", 1));
        Assert.Equal("3 tracks", gb.Plural("Track", 3));
        Assert.Equal("1 Titel", deAt.Plural("Track", 1));
    }

    [Fact]
    public void SupportedLanguages_NormalizesTagsAndParsesAcceptLanguage()
    {
        Assert.Equal("de", SupportedLanguages.NormalizeOrFallback("de-DE"));
        Assert.Equal("de", SupportedLanguages.NormalizeOrFallback("de_AT"));
        Assert.Equal("en", SupportedLanguages.NormalizeOrFallback("en-GB"));
        Assert.Equal("en", SupportedLanguages.NormalizeOrFallback("fr-FR"));
        Assert.Equal("de", SupportedLanguages.NormalizeOrFallback(null, defaultCode: "de"));

        Assert.Equal("de", SupportedLanguages.ResolveFromAcceptLanguage("fr-CH, fr;q=0.9, de-DE;q=0.8, en;q=0.7"));
        Assert.Equal("en", SupportedLanguages.ResolveFromAcceptLanguage("en-US,en;q=0.9,de;q=0.8"));
        Assert.Equal("en", SupportedLanguages.ResolveFromAcceptLanguage("ja-JP,zh;q=0.8"));
    }

    [Fact]
    public void LocaleTimeFormatter_Formats24hAnd12hAcrossCultures()
    {
        var afternoon = new TimeOnly(14, 30);
        var morning = new TimeOnly(7, 5);
        var deCulture = CultureInfo.GetCultureInfo("de-DE");
        var enCulture = CultureInfo.GetCultureInfo("en-US");

        Assert.Equal("14:30", LocaleTimeFormatter.FormatTime(afternoon, "24h", deCulture));
        Assert.Equal("07:05", LocaleTimeFormatter.FormatTime(morning, "24h", enCulture));

        // 12h mode must emit AM/PM even when UI language is German (de-DE has empty AM/PM designators in .NET)
        Assert.Equal("2:30 PM", LocaleTimeFormatter.FormatTime(afternoon, "12h", enCulture));
        Assert.Equal("2:30 PM", LocaleTimeFormatter.FormatTime(afternoon, "12h", deCulture));
        Assert.Equal("7:05 AM", LocaleTimeFormatter.FormatTime(morning, "12h", deCulture));

        Assert.Equal("2:30 PM", LocaleTimeFormatter.FormatTime("14:30", "12h", enCulture));
        Assert.Equal("14:30", LocaleTimeFormatter.FormatTime("14:30", "24h", enCulture));
    }

    [Fact]
    public void DeviceConfigDto_DefaultsLegacyConfigsToGerman24hAndIgnoresRemovedTtsFields()
    {
        const string legacyJson = """
        {
          "version": 1,
          "device_name": "LegacyBox",
          "announcement": {
            "enabled": true,
            "min_volume": 65,
            "chime_enabled": true,
            "display_hold_seconds": 8,
            "tts_engine": "piper",
            "piper_model": "/opt/jukepi/assets/piper/de_DE-thorsten-medium.onnx",
            "piper_length_scale": 1.1
          }
        }
        """;

        var cfg = DeviceConfigDto.ParseOrDefault(legacyJson);
        Assert.Equal("de", cfg.Ui.Language);
        Assert.Equal("24h", cfg.Ui.TimeFormat);
        Assert.True(cfg.Announcement.Enabled);
        Assert.Equal(65, cfg.Announcement.MinVolume);
        Assert.Equal(8, cfg.Announcement.DisplayHoldSeconds);

        var serialized = cfg.ToJson();
        Assert.DoesNotContain("tts_engine", serialized);
        Assert.DoesNotContain("piper_model", serialized);
        Assert.DoesNotContain("piper_length_scale", serialized);
    }

    [Fact]
    public void PiTranslationSource_AndMainViewModel_UpdateLiveOnConfigChange()
    {
        var cfgPath = Path.Combine(_tempRoot, "config.json");
        var musicDir = Path.Combine(_tempRoot, "music");
        Directory.CreateDirectory(musicDir);

        var cfgMgr = new ConfigManager(cfgPath);
        var lib = new LibraryScanner(musicDir);
        lib.Scan();

        var fsm = new StateMachine(
            cfgMgr,
            lib,
            new DummyBackend(),
            alarmManager: new AlarmManager(Path.Combine(_tempRoot, "alarms.json"), Path.Combine(_tempRoot, "alarms")),
            announcementManager: new AnnouncementManager(Path.Combine(_tempRoot, "ann")));

        using var vm = new MainViewModel(fsm, startTimer: false);
        var changedProps = new List<string?>();
        vm.L.PropertyChanged += (_, e) => changedProps.Add(e.PropertyName);

        // Initial defaults: de + 24h
        Assert.Equal("de", vm.L.Language);
        Assert.Equal("24h", vm.L.TimeFormat);
        Assert.Equal("Kein Cover", vm.L["Player.NoCover"]);
        Assert.Equal("Lege ein Album auf die Box...", vm.IdleCaptionText);

        // Enable sleep trainer preview at 14:30 local time
        var afternoon = new DateTime(2026, 6, 15, 14, 30, 0, DateTimeKind.Local);
        var afternoonUnix = new DateTimeOffset(afternoon).ToUnixTimeSeconds();
        fsm.TriggerSleepTrainerPreview(SleepPhase.WakeOk, 60, afternoonUnix);
        vm.RefreshFromState(isScrubbing: false, nowUnixSeconds: afternoonUnix);
        Assert.Equal("14:30", vm.SleepTrainerClockText);
        Assert.Equal("Guten Morgen!", vm.SleepTrainerTitle);

        // Switch live to English + 12h via ConfigManager.Update (same path as APPLY_CONFIG)
        cfgMgr.Update(new JsonObject
        {
            ["ui"] = new JsonObject
            {
                ["language"] = "en",
                ["time_format"] = "12h"
            }
        });

        Assert.Equal("en", vm.L.Language);
        Assert.Equal("12h", vm.L.TimeFormat);
        Assert.Contains("Item[]", changedProps);
        Assert.Contains(nameof(PiTranslationSource.Language), changedProps);
        Assert.Contains(nameof(PiTranslationSource.TimeFormat), changedProps);
        Assert.Equal("No cover", vm.L["Player.NoCover"]);

        vm.RefreshFromState(isScrubbing: false, nowUnixSeconds: afternoonUnix);
        Assert.Equal("2:30 PM", vm.SleepTrainerClockText);
        Assert.Equal("Good morning!", vm.SleepTrainerTitle);

        fsm.Shutdown();
    }

    [Fact]
    public void AnnouncementManager_IsChimeOnlyAndLocalizesPresetsAndVoiceCaption()
    {
        var enLocalizer = new PiTranslationSource("en", "12h");
        var deLocalizer = new PiTranslationSource("de", "24h");
        var mgr = new AnnouncementManager(Path.Combine(_tempRoot, "announce"), enLocalizer);

        var enPreset = mgr.PrepareTtsAnnouncement(presetId: "essen", chimeEnabled: true);
        Assert.Equal("Dinner is ready!", enPreset.Text);
        Assert.Equal("🍽️", enPreset.Icon);
        Assert.Equal("preset", enPreset.Source);
        var chimeFile = Assert.Single(enPreset.AudioFiles);
        Assert.True(File.Exists(chimeFile));
        Assert.Empty(enPreset.CleanupPaths);

        var silentText = mgr.PrepareTtsAnnouncement(text: "Custom text", chimeEnabled: false);
        Assert.Equal("Custom text", silentText.Text);
        Assert.Equal("text", silentText.Source);
        Assert.Empty(silentText.AudioFiles);

        var dePreset = mgr.PrepareTtsAnnouncement(presetId: "essen", chimeEnabled: true, localizer: deLocalizer);
        Assert.Equal("Essen ist fertig!", dePreset.Text);

        var voice = mgr.PrepareAudioAnnouncement("voice.wav", [1, 2, 3, 4], text: null, chimeEnabled: true);
        Assert.Equal("Voice message from Mom & Dad", voice.Text);
        Assert.Equal(2, voice.AudioFiles.Count);
        Assert.Single(voice.CleanupPaths);
    }

    [Fact]
    public void OtaSafeguard_PiperMigrationIsNoOpWithoutRequiresRoot_AndSetupScriptRemoved()
    {
        var repoRoot = PiPaths.FindRepoRoot();
        Assert.False(string.IsNullOrWhiteSpace(repoRoot));

        var setupPiperPath = Path.Combine(repoRoot!, "scripts", "setup_piper.sh");
        Assert.False(File.Exists(setupPiperPath));

        var migration002Path = Path.Combine(repoRoot!, "scripts", "ota-migrations", "002_ensure_piper_if_enabled.sh");
        Assert.True(File.Exists(migration002Path));
        var content = File.ReadAllText(migration002Path);
        Assert.DoesNotContain("requires-root", content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("exit 0", content, StringComparison.Ordinal);
    }

    private sealed class DummyBackend : IPlaybackBackend
    {
        public string BackendName => "Dummy";
        public int StartupVolume { get; set; } = 35;
        public int MaxHardwareLimit { get; set; } = 60;
        public double VirtualVolume { get; set; } = 35;
        public AudioNormalizationConfigDto NormalizationConfig { get; set; } = new();
        public bool IsRunning => true;
        public event Action<PlaybackStatus>? StateChanged { add { } remove { } }
        public bool Start() => true;
        public void StopBackend() { }
        public double SetVirtualVolume(double virtualPercent, int? maxHardwareLimit = null) { VirtualVolume = virtualPercent; return virtualPercent; }
        public double AddVolume(int delta) => SetVirtualVolume(VirtualVolume + delta);
        public void ApplyNormalizationConfig(AudioNormalizationConfigDto config, bool isRadioActive = false, bool force = false) { NormalizationConfig = config; }
        public void LoadAlbumFiles(IReadOnlyList<string> files, int startIndex = 0, double startTimePos = 0.0) { }
        public bool LoadStream(string url, int connectTimeoutSeconds = 10) => true;
        public bool LoadAlarmFile(string filePath, bool loop = true) => true;
        public void ClearLoop() { }
        public void Play() { }
        public void Pause() { }
        public void Stop() { }
        public void NextTrack() { }
        public void PrevTrack() { }
        public bool SelectTrack(int index, int? playlistCount = null) => true;
        public int? GetPlaylistCount() => 0;
        public double? GetTimePos() => 0.0;
        public int? GetPlaylistPos() => 0;
        public string? GetMediaPath() => null;
        public void SeekAbsolute(double targetSeconds) { }
        public PlaybackStatus PollStatus(double fallbackTimePos = 0.0) => new();
    }
}
