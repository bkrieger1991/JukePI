using System.Globalization;
using System.Text.Json;
using JukePI.Pi.Cloud;
using JukePI.Pi.Core;
using JukePI.Pi.UI;
using JukePI.Pi.UI.ViewModels;
using JukePI.Shared.Dtos;
using JukePI.Shared.Protocol;
using Xunit;

namespace JukePI.Pi.Test;

public sealed class LibraryBrowserTests : IDisposable
{
    private sealed class FakePlaybackBackend : IPlaybackBackend
    {
        public string BackendName => "fake";
        public int StartupVolume { get; set; } = 35;
        public int MaxHardwareLimit { get; set; } = 100;
        public double VirtualVolume { get; set; } = 35.0;
        public double LastRealVolume { get; private set; }
        public AudioNormalizationConfigDto NormalizationConfig { get; set; } = new();
        public bool IsRunning { get; set; } = true;
        public PlaybackStatus NextStatus { get; set; } = new(TimePos: 0.0, Duration: 120.0, PlaylistPos: 0, Paused: false);
        public List<string> LoadedAlbums { get; } = [];
        public int StopCount { get; private set; }

        public event Action<PlaybackStatus>? StateChanged { add { } remove { } }

        public bool Start() { IsRunning = true; return true; }
        public void StopBackend() { IsRunning = false; }
        public double SetVirtualVolume(double virtualVolume, int? maxHardwareLimit = null)
        {
            if (maxHardwareLimit.HasValue) MaxHardwareLimit = maxHardwareLimit.Value;
            VirtualVolume = Math.Clamp(virtualVolume, 0.0, 100.0);
            LastRealVolume = VolumeScaler.VirtualToRealVolume(VirtualVolume, MaxHardwareLimit);
            return LastRealVolume;
        }
        public double AddVolume(int delta) => SetVirtualVolume(VirtualVolume + delta);
        public void ApplyNormalizationConfig(AudioNormalizationConfigDto config, bool isRadioActive = false, bool force = false) { NormalizationConfig = config; }
        public void LoadAlbumFiles(IReadOnlyList<string> files, int startIndex = 0, double startTimePos = 0.0)
        {
            NextStatus = NextStatus with { PlaylistPos = startIndex, TimePos = startTimePos, Paused = false, EofReached = false };
            LoadedAlbums.Add(string.Create(CultureInfo.InvariantCulture, $"{files.Count}@{startIndex}:{startTimePos:F1}"));
        }
        public bool LoadStream(string url, int connectTimeoutSeconds = 10)
        {
            NextStatus = NextStatus with { Paused = false, Duration = 0.0, EofReached = false };
            return true;
        }
        public bool LoadAlarmFile(string filePath, bool loop = true) => true;
        public void ClearLoop() { }
        public void Play() => NextStatus = NextStatus with { Paused = false };
        public void Pause() => NextStatus = NextStatus with { Paused = true };
        public void Stop() { StopCount++; NextStatus = NextStatus with { Paused = true }; }
        public void NextTrack() => NextStatus = NextStatus with { PlaylistPos = NextStatus.PlaylistPos + 1, TimePos = 0.0 };
        public void PrevTrack() => NextStatus = NextStatus with { PlaylistPos = Math.Max(0, NextStatus.PlaylistPos - 1), TimePos = 0.0 };
        public bool SelectTrack(int index, int? playlistCount = null) => true;
        public int? GetPlaylistCount() => 1;
        public double? GetTimePos() => NextStatus.TimePos;
        public int? GetPlaylistPos() => NextStatus.PlaylistPos;
        public string? GetMediaPath() => NextStatus.MediaPath;
        public void SeekAbsolute(double targetSeconds) => NextStatus = NextStatus with { TimePos = targetSeconds };
        public PlaybackStatus PollStatus(double fallbackTimePos = 0.0) => NextStatus;
    }

    private sealed class FakeDisplayManager : IDisplayManager
    {
        public bool IsSleeping { get; private set; }
        public bool NotifyActivity(double? now = null) { IsSleeping = false; return true; }
        public bool Wake(double? now = null) { IsSleeping = false; return true; }
        public bool Sleep(double? now = null) { IsSleeping = true; return true; }
        public bool Update(bool isActivePlayback = false, double? now = null) => true;
    }

    private readonly string _tempRoot;

    public LibraryBrowserTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"jukepi_browser_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    private (StateMachine fsm, FakePlaybackBackend audio, LibraryScanner lib, ConfigManager cfg, AlarmManager alarm) BuildHarness(bool tilesEnabled = false)
    {
        var musicDir = Path.Combine(_tempRoot, "music");
        Directory.CreateDirectory(musicDir);

        var untaggedBookDir = Path.Combine(musicDir, "UntaggedAudiobook");
        Directory.CreateDirectory(untaggedBookDir);
        File.WriteAllText(Path.Combine(untaggedBookDir, "c1.mp3"), "a");
        File.WriteAllText(Path.Combine(untaggedBookDir, "c2.mp3"), "b");
        File.WriteAllText(Path.Combine(untaggedBookDir, "album.json"), """
            {
              "album_id": "book-untagged",
              "tag_id": "",
              "titel": "Benjamin Blümchen",
              "interpret": "Kiddinx",
              "audiobook": true,
              "files": ["c1.mp3", "c2.mp3"]
            }
            """);

        var taggedAlbumDir = Path.Combine(musicDir, "TaggedAlbum");
        Directory.CreateDirectory(taggedAlbumDir);
        File.WriteAllText(Path.Combine(taggedAlbumDir, "s1.mp3"), "c");
        File.WriteAllText(Path.Combine(taggedAlbumDir, "album.json"), """
            {
              "album_id": "alb-tagged",
              "tag_id": "1001",
              "titel": "Kinderlieder",
              "interpret": "Chor",
              "audiobook": false,
              "files": ["s1.mp3"]
            }
            """);

        var radioDir = Path.Combine(musicDir, "KidsRadio");
        Directory.CreateDirectory(radioDir);
        File.WriteAllText(Path.Combine(radioDir, "album.json"), """
            {
              "album_id": "rad-1",
              "tag_id": "",
              "media_type": "radio",
              "titel": "Radio Teddy",
              "interpret": "Webradio",
              "stations": [
                { "name": "Radio Teddy", "stream_url": "https://stream.example.com/teddy.mp3", "subtitle": "Hits" }
              ]
            }
            """);

        var cfgMgr = new ConfigManager(Path.Combine(_tempRoot, "config.json"));
        cfgMgr.UpdateFromJson($$"""
            {
              "usage_limits": { "enabled": false },
              "volume": { "max_hardware_limit": 50, "startup_volume": 60 },
              "ui": { "tiles_enabled": {{(tilesEnabled ? "true" : "false")}} }
            }
            """);
        var lib = new LibraryScanner(musicDir);
        lib.Scan();

        var audio = new FakePlaybackBackend();
        var display = new FakeDisplayManager();
        var stats = new StatisticsManager();
        var alarmDir = Path.Combine(_tempRoot, "alarms");
        Directory.CreateDirectory(alarmDir);
        var alarmMgr = new AlarmManager(Path.Combine(_tempRoot, "alarms.json"), alarmDir);
        var annMgr = new AnnouncementManager(Path.Combine(_tempRoot, "announce"), Path.Combine(_tempRoot, "piper"));

        var fsm = new StateMachine(cfgMgr, lib, audio, display, stats, alarmMgr, annMgr);
        return (fsm, audio, lib, cfgMgr, alarmMgr);
    }

    [Fact]
    public void DeviceConfigDto_UiTilesEnabled_DefaultsTrueAndRoundTrips()
    {
        var def = DeviceConfigDto.ParseOrDefault(null);
        Assert.True(def.Ui.TilesEnabled);

        def.Ui.TilesEnabled = false;
        var parsed = DeviceConfigDto.ParseOrDefault(def.ToJson());
        Assert.False(parsed.Ui.TilesEnabled);
    }

    [Fact]
    public void StateMachine_BrowserMode_PlaysUntaggedAudiobookSavesProgressAndIgnoresTags()
    {
        var (fsm, audio, lib, _, _) = BuildHarness(tilesEnabled: false);

        Assert.Equal(ScreenMode.LibraryBrowser, fsm.GetScreenMode(100.0));
        Assert.Equal("library_browser", fsm.GetStatusSnapshot(100.0).ScreenMode);

        // Tags must be ignored while tiles_enabled = false
        fsm.OnTagPlaced("1001", now: 101.0);
        fsm.OnTagPlaced("9999", now: 102.0);
        Assert.Equal(ScreenMode.LibraryBrowser, fsm.GetScreenMode(102.0));
        Assert.False(fsm.IsPlaying);

        // Start untagged audiobook via StartItem
        var entries = lib.GetLibraryEntries();
        var untaggedBook = entries.Single(a => a.AlbumId == "book-untagged");
        Assert.True(fsm.StartItem(untaggedBook, now: 110.0));
        Assert.True(fsm.IsPlaying);
        Assert.True(fsm.IsBrowsePlayback);
        Assert.Equal(ScreenMode.Playing, fsm.GetScreenMode(110.0));
        Assert.Equal(30.0, audio.LastRealVolume); // 60% of 50% max_hardware_limit

        // Controls work in browse mode (even though TagPresent == false)
        audio.NextStatus = audio.NextStatus with { TimePos = 45.0, Duration = 200.0 };
        fsm.Update(now: 112.0);
        fsm.TogglePlayPause(now: 113.0);
        Assert.False(fsm.IsPlaying);

        // StopAndReturnToBrowser persists untagged audiobook progress and returns to browser
        fsm.StopAndReturnToBrowser(now: 114.0);
        Assert.Equal(ScreenMode.LibraryBrowser, fsm.GetScreenMode(114.0));
        Assert.False(fsm.IsBrowsePlayback);

        lib.Scan();
        var reloaded = lib.GetAlbumById("book-untagged")!;
        Assert.Equal(45.0, reloaded.SavedTimePos, precision: 2);

        // Resuming untagged audiobook rewinds 10 seconds (45 - 10 = 35s)
        Assert.True(fsm.StartItem(reloaded, now: 120.0));
        Assert.Equal("2@0:35.0", audio.LoadedAlbums.Last());
    }

    [Fact]
    public void StateMachine_ConfigToggleAndBedtime_RespectBrowserModeRules()
    {
        var (fsm, audio, lib, cfgMgr, alarmMgr) = BuildHarness(tilesEnabled: false);
        var handler = new CommandHandler(cfgMgr, lib, fsm, alarmMgr);
        var taggedAlbum = lib.GetLibraryEntries().Single(a => a.AlbumId == "alb-tagged");

        Assert.True(fsm.StartItem(taggedAlbum, now: 200.0));
        Assert.True(fsm.IsBrowsePlayback);

        // Toggling tiles_enabled back to true via APPLY_CONFIG stops browse playback and returns to Idle
        var ack = handler.HandleCommand(DeviceEnvelope.CreateCommand(
            DeviceActions.ApplyConfig,
            new { version = 2, config = new { ui = new { tiles_enabled = true } } }));
        Assert.True(ack.Ok);
        Assert.Equal(ScreenMode.Idle, fsm.GetScreenMode(201.0));
        Assert.False(fsm.IsPlaying);
        Assert.False(fsm.IsBrowsePlayback);

        // Toggle back to browser mode and enable bedtime blocking
        handler.HandleCommand(DeviceEnvelope.CreateCommand(
            DeviceActions.ApplyConfig,
            new
            {
                version = 3,
                config = new
                {
                    ui = new { tiles_enabled = false },
                    usage_limits = new
                    {
                        enabled = true,
                        morning_start = "00:00",
                        evening_end = "00:00",
                        weekend_morning_start = "00:00",
                        weekend_evening_end = "00:00"
                    }
                }
            }));

        Assert.Equal(ScreenMode.Bedtime, fsm.GetScreenMode(202.0));
        Assert.False(fsm.StartItem(taggedAlbum, now: 202.0));
        Assert.False(fsm.IsPlaying);
        Assert.True(audio.NextStatus.Paused || !fsm.IsPlaying);
    }

    [Fact]
    public void MainViewModel_And_LibraryBrowserViewModel_FilterStartAndNavigateBack()
    {
        var (fsm, _, _, _, _) = BuildHarness(tilesEnabled: false);
        using var vm = new MainViewModel(fsm, startTimer: false);

        Assert.True(vm.IsLibraryBrowserVisible);
        Assert.False(vm.IsIdleVisible);
        Assert.False(vm.IsPlayerVisible);
        Assert.Equal(3, vm.LibraryBrowser.Items.Count);
        Assert.True(vm.LibraryBrowser.HasItems);

        // Filters work cleanly with German badges
        vm.LibraryBrowser.SelectAudiobookFilterCommand.Execute(null);
        Assert.Single(vm.LibraryBrowser.Items);
        Assert.Equal("Benjamin Blümchen", vm.LibraryBrowser.Items[0].Title);
        Assert.Equal(PiUiStrings.BrowserBadgeAudiobook, vm.LibraryBrowser.Items[0].TypeBadge);

        vm.LibraryBrowser.SelectRadioFilterCommand.Execute(null);
        Assert.Single(vm.LibraryBrowser.Items);
        Assert.Equal("Radio Teddy", vm.LibraryBrowser.Items[0].Title);

        vm.LibraryBrowser.SelectAlbumFilterCommand.Execute(null);
        Assert.Single(vm.LibraryBrowser.Items);
        Assert.Equal("Kinderlieder", vm.LibraryBrowser.Items[0].Title);

        // Tapping item starts playback and exposes ReturnToLibraryBrowser
        vm.LibraryBrowser.SelectItemCommand.Execute(vm.LibraryBrowser.Items[0]);
        Assert.False(vm.IsLibraryBrowserVisible);
        Assert.True(vm.IsPlayerVisible);
        Assert.True(vm.CanReturnToBrowser);
        Assert.True(fsm.IsPlaying);

        // Returning to browser stops playback and shows LibraryBrowserView again
        vm.ReturnToLibraryBrowserCommand.Execute(null);
        Assert.True(vm.IsLibraryBrowserVisible);
        Assert.False(vm.IsPlayerVisible);
        Assert.False(vm.CanReturnToBrowser);
        Assert.False(fsm.IsPlaying);
    }
}
