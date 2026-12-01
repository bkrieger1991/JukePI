using Avalonia.Media;
using JukePI.Pi.Core;
using JukePI.Pi.UI;
using JukePI.Pi.UI.ViewModels;
using Xunit;

namespace JukePI.Pi.Test;

public sealed class StatisticsAndStateMachineTests : IDisposable
{
    private sealed class FakePlaybackBackend : IPlaybackBackend
    {
        public string BackendName => "fake";
        public int StartupVolume { get; set; } = 35;
        public int MaxHardwareLimit { get; set; } = 100;
        public double VirtualVolume { get; set; } = 35.0;
        public JukePI.Shared.Dtos.AudioNormalizationConfigDto NormalizationConfig { get; set; } = new();
        public bool IsRunning { get; set; } = true;
        public PlaybackStatus NextStatus { get; set; } = new(TimePos: 0.0, Duration: 120.0, PlaylistPos: 0, Paused: false);
        public List<string> LoadedAlbums { get; } = [];
        public List<string> LoadedStreams { get; } = [];
        public List<string> LoadedAlarms { get; } = [];
        public int StopCount { get; private set; }
        public int PlaylistCount { get; set; }

        public event Action<PlaybackStatus>? StateChanged { add { } remove { } }

        public bool Start() { IsRunning = true; return true; }
        public void StopBackend() { IsRunning = false; }
        public double SetVirtualVolume(double virtualVolume, int? maxHardwareLimit = null)
        {
            if (maxHardwareLimit.HasValue) MaxHardwareLimit = maxHardwareLimit.Value;
            VirtualVolume = Math.Clamp(virtualVolume, 0.0, 100.0);
            return VolumeScaler.VirtualToRealVolume(VirtualVolume, MaxHardwareLimit);
        }
        public double AddVolume(int delta) => SetVirtualVolume(VirtualVolume + delta);
        public void ApplyNormalizationConfig(JukePI.Shared.Dtos.AudioNormalizationConfigDto config, bool isRadioActive = false, bool force = false) { NormalizationConfig = config; }
        public void LoadAlbumFiles(IReadOnlyList<string> files, int startIndex = 0, double startTimePos = 0.0)
        {
            PlaylistCount = files.Count;
            NextStatus = NextStatus with { PlaylistPos = startIndex, TimePos = startTimePos, Paused = false, EofReached = false };
            LoadedAlbums.Add($"{files.Count}@{startIndex}");
        }
        public bool LoadStream(string url, int connectTimeoutSeconds = 10)
        {
            if (!LibraryHelpers.IsValidStreamUrl(url)) return false;
            PlaylistCount = 1;
            NextStatus = NextStatus with { Paused = false, Duration = 0.0, EofReached = false };
            LoadedStreams.Add(url);
            return true;
        }
        public bool LoadAlarmFile(string filePath, bool loop = true)
        {
            LoadedAlarms.Add(filePath);
            NextStatus = NextStatus with { Paused = false, EofReached = false };
            return true;
        }
        public void ClearLoop() { }
        public void Play() => NextStatus = NextStatus with { Paused = false };
        public void Pause() => NextStatus = NextStatus with { Paused = true };
        public void Stop() => StopCount++;
        public void NextTrack() => NextStatus = NextStatus with { PlaylistPos = NextStatus.PlaylistPos + 1, TimePos = 0.0 };
        public void PrevTrack() => NextStatus = NextStatus with { PlaylistPos = Math.Max(0, NextStatus.PlaylistPos - 1), TimePos = 0.0 };
        public bool SelectTrack(int index, int? playlistCount = null)
        {
            NextStatus = NextStatus with { PlaylistPos = index, TimePos = 0.0, Paused = false };
            return true;
        }
        public int? GetPlaylistCount() => PlaylistCount;
        public double? GetTimePos() => NextStatus.TimePos;
        public int? GetPlaylistPos() => NextStatus.PlaylistPos;
        public string? GetMediaPath() => NextStatus.MediaPath;
        public void SeekAbsolute(double targetSeconds) => NextStatus = NextStatus with { TimePos = targetSeconds };
        public PlaybackStatus PollStatus(double fallbackTimePos = 0.0) => NextStatus;
    }

    private sealed class FakeDisplayManager : IDisplayManager
    {
        public bool IsSleeping { get; private set; }
        public int ActivityCount { get; private set; }
        public bool NotifyActivity(double? now = null) { ActivityCount++; IsSleeping = false; return true; }
        public bool Wake(double? now = null) { IsSleeping = false; return true; }
        public bool Sleep(double? now = null) { IsSleeping = true; return true; }
        public bool Update(bool isActivePlayback = false, double? now = null) => true;
    }

    private readonly string _tempRoot;

    public StatisticsAndStateMachineTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"jukepi_fsm_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    private (StateMachine fsm, FakePlaybackBackend audio, LibraryScanner lib, ConfigManager cfg, AlarmManager alarm) BuildHarness()
    {
        var musicDir = Path.Combine(_tempRoot, "music");
        Directory.CreateDirectory(musicDir);

        var albDir = Path.Combine(musicDir, "Album1");
        Directory.CreateDirectory(albDir);
        File.WriteAllText(Path.Combine(albDir, "t1.mp3"), "a");
        File.WriteAllText(Path.Combine(albDir, "t2.mp3"), "b");
        File.WriteAllText(Path.Combine(albDir, "album.json"), """
            {
              "album_id": "a1",
              "tag_id": "1001",
              "titel": "Testalbum",
              "interpret": "Künstler",
              "audiobook": true,
              "files": ["t1.mp3", "t2.mp3"]
            }
            """);

        var cfgMgr = new ConfigManager(Path.Combine(_tempRoot, "config.json"));
        cfgMgr.UpdateFromJson("""{ "usage_limits": { "enabled": false } }""");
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
    public void StateMachine_TagRemovedGracePausesThenCommitsAudiobookRewind()
    {
        var (fsm, audio, _, _, _) = BuildHarness();

        fsm.OnTagPlaced("1001", now: 100.0);
        Assert.Equal(ScreenMode.Playing, fsm.GetScreenMode(100.0));
        Assert.True(fsm.IsPlaying);

        // Simulate playback progressing to 50s
        audio.NextStatus = audio.NextStatus with { TimePos = 50.0, Duration = 200.0 };
        fsm.Update(now: 101.0);
        Assert.Equal(50.0, fsm.TimePos);

        // Tag removed -> grace screen (GracePeriodSeconds default is 10s)
        fsm.OnTagRemoved(now: 110.0);
        Assert.Equal(ScreenMode.TagRemovedGrace, fsm.GetScreenMode(110.0));
        Assert.False(fsm.IsPlaying);

        // Put tag back within 10s grace (t = 115.0 -> 5s < 10s) -> resumes at 50.0 without rewind
        fsm.OnTagPlaced("1001", now: 115.0);
        Assert.Equal(ScreenMode.Playing, fsm.GetScreenMode(115.0));
        Assert.True(fsm.IsPlaying);
        Assert.Equal(50.0, fsm.SavedTimePos);

        // Now remove tag and let grace expire (>10s)
        fsm.OnTagRemoved(now: 200.0);
        fsm.Update(now: 215.0);
        Assert.Equal(ScreenMode.Idle, fsm.GetScreenMode(215.0));

        // Placing tag later rewinds audiobook by 10s (50 -> 40)
        fsm.OnTagPlaced("1001", now: 300.0);
        Assert.Equal(40.0, fsm.SavedTimePos);
    }

    [Fact]
    public void StateMachine_AnnouncementDucksAndRestoresPlayback()
    {
        var (fsm, audio, _, _, _) = BuildHarness();
        fsm.SetVirtualVolume(45);
        fsm.OnTagPlaced("1001", now: 100.0);

        audio.NextStatus = audio.NextStatus with { TimePos = 25.0, PlaylistPos = 1 };
        fsm.Update(now: 101.0);

        var status = fsm.TriggerAnnouncement(
            text: "Essen ist fertig!",
            audioFiles: [fsm.AnnouncementManager.EnsureChimeFile()],
            now: 102.0);
        Assert.True(status.Active);
        Assert.Equal(60.0, audio.VirtualVolume); // default announcement minimum volume

        fsm.DismissAnnouncement(now: 105.0);
        Assert.False(fsm.GetAnnouncementStatus().Active);
        Assert.Equal(45.0, audio.VirtualVolume);
        Assert.Equal(45.0, fsm.VolumeVal);
        Assert.True(fsm.IsPlaying);
        Assert.Equal(1, fsm.SavedTrackIndex);
    }

    [Fact]
    public void StateMachine_AlarmSnoozeAndDismissWorkCorrectly()
    {
        var (fsm, _, _, _, alarmMgr) = BuildHarness();
        alarmMgr.ReplaceAlarms(
        [
            new AlarmEntry
            {
                Id = "test-alarm",
                Label = "Testwecker",
                Enabled = true,
                Time = "07:00",
                SnoozeMinutes = 5,
                MaxSnoozeCount = 2
            }
        ]);
        fsm.SetVirtualVolume(30);

        fsm.TriggerAlarmTest("test-alarm", now: 500.0);
        var alarmStatus = fsm.GetAlarmStatus(500.0);
        Assert.Equal("ringing", alarmStatus.State);
        Assert.True(alarmStatus.UsingChimeFallback);

        Assert.True(fsm.SnoozeAlarm(now: 510.0));
        var snoozed = fsm.GetAlarmStatus(510.0);
        Assert.Equal("snoozed", snoozed.State);
        Assert.Equal(1, snoozed.SnoozeCount);

        // Snooze expires -> re-rings
        fsm.Update(now: 510.0 + snoozed.SnoozeMinutes * 60.0 + 1.0);
        Assert.Equal("ringing", fsm.GetAlarmStatus(510.0 + snoozed.SnoozeMinutes * 60.0 + 1.0).State);

        Assert.True(fsm.DismissAlarm(now: 1000.0));
        var dismissed = fsm.GetAlarmStatus(1000.0);
        Assert.Equal("idle", dismissed.State);
        Assert.Equal(30.0, fsm.VolumeVal);
    }

    [Fact]
    public void StatisticsManager_Requires10SecondsAndCountsCompletionAt90Percent()
    {
        var (fsm, audio, lib, _, _) = BuildHarness();
        var album = lib.GetAlbum("1001")!;

        fsm.OnTagPlaced("1001", now: 10.0);
        audio.NextStatus = audio.NextStatus with { TimePos = 5.0, Duration = 100.0 };
        fsm.Update(now: 15.0);
        fsm.Shutdown(now: 15.0);

        var statsShort = fsm.StatisticsManager.GetAlbumStatistics(album);
        Assert.Equal(0, statsShort.AlbumStats.PlayCount); // <10s not qualified

        fsm.OnTagPlaced("1001", now: 100.0);
        audio.NextStatus = audio.NextStatus with { PlaylistPos = 1, TimePos = 92.0, Duration = 100.0 };
        fsm.Update(now: 103.0);
        fsm.Update(now: 106.0);
        fsm.Update(now: 109.0);
        fsm.Update(now: 112.0);
        fsm.Update(now: 115.0);
        fsm.Shutdown(now: 115.0);

        var statsDone = fsm.StatisticsManager.GetAlbumStatistics(album);
        Assert.Equal(1, statsDone.AlbumStats.PlayCount);
        Assert.Equal(1, statsDone.AlbumStats.CompletedCount);
    }

    [Fact]
    public void AmbientThemeAndMainViewModel_ProduceValidContrastAndScreenFlags()
    {
        var pixels = new (byte R, byte G, byte B)[24 * 24];
        Array.Fill(pixels, ((byte)220, (byte)70, (byte)40));

        var palette = AmbientTheme.ExtractAmbientPaletteFromRgbPixels(pixels);
        Assert.NotEqual(AmbientPalette.Default, palette);
        Assert.True(AmbientTheme.ContrastRatio(palette.AccentColor, palette.BgTop) >= 4.5);

        Assert.Equal("02:05", MainViewModel.FormatTime(125.9));

        var (fsm, _, _, _, _) = BuildHarness();
        using var vm = new MainViewModel(fsm, startTimer: false);
        Assert.True(vm.IsIdleVisible);
        Assert.False(vm.IsPlayerVisible);

        vm.SimulateTagPlaced("1001");
        vm.Tick(nowUnixSeconds: 100.0);
        Assert.True(vm.IsPlayerVisible);
        Assert.Equal("KÜNSTLER", vm.TrackArtistDisplay);
        Assert.True(vm.CanOpenTrackList);
    }

    [Fact]
    public void StateMachine_DependsOnlyOnIPlaybackBackend_AndAppliesHardwareVolumeLimit()
    {
        var ctorParams = typeof(StateMachine).GetConstructors()
            .SelectMany(c => c.GetParameters())
            .Select(p => p.ParameterType)
            .ToList();
        Assert.Contains(typeof(IPlaybackBackend), ctorParams);
        Assert.DoesNotContain(typeof(MpvPlaybackBackend), ctorParams);

        var (fsm, backend, _, cfgMgr, _) = BuildHarness();
        cfgMgr.UpdateFromJson("""{ "volume": { "max_hardware_limit": 50 } }""");

        var realVol = fsm.SetVirtualVolume(80.0);
        Assert.Equal(40.0, realVol);
        Assert.Equal(40.0, fsm.GetRealVolume());
        Assert.Equal(80.0, backend.VirtualVolume);
        Assert.Equal(50, backend.MaxHardwareLimit);
    }
}
