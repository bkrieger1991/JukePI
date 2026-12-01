using System.Text.Json;
using JukePI.Pi.Cloud;
using JukePI.Pi.Core;
using JukePI.Pi.UI;
using JukePI.Pi.UI.ViewModels;
using JukePI.Shared.Dtos;
using JukePI.Shared.Protocol;
using Xunit;

namespace JukePI.Pi.Test;

public sealed class SleepTimerTests : IDisposable
{
    private sealed class FakePlaybackBackend : IPlaybackBackend
    {
        public string BackendName => "fake";
        public int StartupVolume { get; set; } = 35;
        public int MaxHardwareLimit { get; set; } = 100;
        public double VirtualVolume { get; set; } = 35.0;
        public double LastRealVolume { get; private set; }
        public List<(double Virtual, int MaxLimit, double Real)> VolumeUpdates { get; } = [];
        public AudioNormalizationConfigDto NormalizationConfig { get; set; } = new();
        public bool IsRunning { get; set; } = true;
        public PlaybackStatus NextStatus { get; set; } = new(TimePos: 0.0, Duration: 120.0, PlaylistPos: 0, Paused: false);
        public int PlaylistCount { get; set; }

        public event Action<PlaybackStatus>? StateChanged { add { } remove { } }

        public bool Start() { IsRunning = true; return true; }
        public void StopBackend() { IsRunning = false; }
        public double SetVirtualVolume(double virtualVolume, int? maxHardwareLimit = null)
        {
            if (maxHardwareLimit.HasValue) MaxHardwareLimit = maxHardwareLimit.Value;
            VirtualVolume = Math.Clamp(virtualVolume, 0.0, 100.0);
            LastRealVolume = VolumeScaler.VirtualToRealVolume(VirtualVolume, MaxHardwareLimit);
            VolumeUpdates.Add((VirtualVolume, MaxHardwareLimit, LastRealVolume));
            return LastRealVolume;
        }
        public double AddVolume(int delta) => SetVirtualVolume(VirtualVolume + delta);
        public void ApplyNormalizationConfig(AudioNormalizationConfigDto config, bool isRadioActive = false, bool force = false) { NormalizationConfig = config; }
        public void LoadAlbumFiles(IReadOnlyList<string> files, int startIndex = 0, double startTimePos = 0.0)
        {
            PlaylistCount = files.Count;
            NextStatus = NextStatus with { PlaylistPos = startIndex, TimePos = startTimePos, Paused = false, EofReached = false };
        }
        public bool LoadStream(string url, int connectTimeoutSeconds = 10)
        {
            NextStatus = NextStatus with { Paused = false, Duration = 0.0, EofReached = false };
            return true;
        }
        public bool LoadAlarmFile(string filePath, bool loop = true)
        {
            NextStatus = NextStatus with { Paused = false, EofReached = false };
            return true;
        }
        public void ClearLoop() { }
        public void Play() => NextStatus = NextStatus with { Paused = false };
        public void Pause() => NextStatus = NextStatus with { Paused = true };
        public void Stop() => NextStatus = NextStatus with { Paused = true };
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
        public bool NotifyActivity(double? now = null) { IsSleeping = false; return true; }
        public bool Wake(double? now = null) { IsSleeping = false; return true; }
        public bool Sleep(double? now = null) { IsSleeping = true; return true; }
        public bool Update(bool isActivePlayback = false, double? now = null) => true;
    }

    private readonly string _tempRoot;

    public SleepTimerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"jukepi_sleep_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    private (StateMachine fsm, FakePlaybackBackend audio, LibraryScanner lib, ConfigManager cfg, AlarmManager alarm) BuildHarness(Func<double>? clock = null)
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
              "titel": "Gute Nacht Hörbuch",
              "interpret": "Erzähler",
              "audiobook": true,
              "files": ["t1.mp3", "t2.mp3"]
            }
            """);

        var cfgMgr = new ConfigManager(Path.Combine(_tempRoot, "config.json"));
        cfgMgr.UpdateFromJson("""
            {
              "usage_limits": { "enabled": false },
              "volume": { "max_hardware_limit": 50, "startup_volume": 60 },
              "playback": { "sleep_timer_fade_out_seconds": 30 }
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
        var sleepTimer = new SleepTimerService(clock);

        var fsm = new StateMachine(cfgMgr, lib, audio, display, stats, alarmMgr, annMgr, sleepTimer);
        return (fsm, audio, lib, cfgMgr, alarmMgr);
    }
    [Fact]
    public void SleepTimerService_StartExtendCancelAndFade_WorkWithFakeClock()
    {
        double clock = 1000.0;
        var timer = new SleepTimerService(() => clock);

        Assert.False(timer.IsActive);
        Assert.Equal(0, timer.GetRemainingWholeSeconds());

        timer.Start(minutes: 1, fadeOutSeconds: 30.0);
        Assert.True(timer.IsActive);
        Assert.False(timer.IsFading);
        Assert.Equal(60, timer.GetRemainingWholeSeconds());

        // Not in fade window yet at remaining = 35s
        clock = 1025.0;
        var tickBeforeFade = timer.Tick(50.0);
        Assert.True(tickBeforeFade.IsActive);
        Assert.False(tickBeforeFade.IsFading);
        Assert.Null(tickBeforeFade.TargetVirtualVolume);
        Assert.False(tickBeforeFade.Expired);
        Assert.Equal(35, timer.GetRemainingWholeSeconds());

        // Enter fade window at remaining = 30s -> 100% of user volume (50.0)
        clock = 1030.0;
        var tick30 = timer.Tick(50.0);
        Assert.True(tick30.IsFading);
        Assert.Equal(50.0, tick30.TargetVirtualVolume);

        // Halfway through fade at remaining = 15s -> 50% of 50.0 = 25.0
        clock = 1045.0;
        var tick15 = timer.Tick(50.0);
        Assert.True(tick15.IsFading);
        Assert.Equal(25.0, tick15.TargetVirtualVolume);

        // Remaining = 6s -> 20% of 50.0 = 10.0
        clock = 1054.0;
        var tick6 = timer.Tick(50.0);
        Assert.True(tick6.IsFading);
        Assert.Equal(10.0, tick6.TargetVirtualVolume);

        // Extending while fading moves out of fade window and restores volume
        timer.Extend(additionalMinutes: 2, fadeOutSeconds: 30.0);
        var tickAfterExtend = timer.Tick(50.0);
        Assert.True(tickAfterExtend.IsActive);
        Assert.False(tickAfterExtend.IsFading);
        Assert.Equal(50.0, tickAfterExtend.TargetVirtualVolume);
        Assert.Equal(126, timer.GetRemainingWholeSeconds());

        // Cancel clears state and reports whether fade had been active (no longer fading after tick)
        Assert.True(timer.Cancel(out var wasFading));
        Assert.False(wasFading);
        Assert.False(timer.IsActive);
        Assert.False(timer.Cancel(out _));
    }

    [Fact]
    public void SleepTimerService_ShortTimerFadeAndExpiry_WorkCorrectly()
    {
        double clock = 200.0;
        var timer = new SleepTimerService(() => clock);

        // 1 min timer with requested 120s fade clamps fade duration to 60s
        timer.Start(minutes: 1, fadeOutSeconds: 120.0);

        clock = 230.0; // remaining = 30s out of 60s -> ratio 0.5 -> 40.0 * 0.5 = 20.0
        var tickMid = timer.Tick(40.0);
        Assert.True(tickMid.IsFading);
        Assert.Equal(20.0, tickMid.TargetVirtualVolume);

        clock = 260.0; // expired
        var tickExpired = timer.Tick(40.0);
        Assert.False(tickExpired.IsActive);
        Assert.True(tickExpired.Expired);
        Assert.Equal(0.0, tickExpired.RemainingSeconds);
        Assert.False(timer.IsActive);
    }

    [Fact]
    public void SleepTimerService_CancelDuringFade_ReportsWasFading()
    {
        double clock = 500.0;
        var timer = new SleepTimerService(() => clock);
        timer.Start(minutes: 1, fadeOutSeconds: 30.0);

        clock = 550.0;
        var fadingTick = timer.Tick(60.0);
        Assert.True(fadingTick.IsFading);

        Assert.True(timer.Cancel(out var wasFading));
        Assert.True(wasFading);
        Assert.False(timer.IsActive);
        Assert.False(timer.IsFading);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(241)]
    public void SleepTimerService_InvalidMinutes_ThrowsArgumentOutOfRangeException(int invalidMinutes)
    {
        var timer = new SleepTimerService(() => 100.0);
        Assert.Throws<ArgumentOutOfRangeException>(() => timer.Start(invalidMinutes));
        Assert.Throws<ArgumentOutOfRangeException>(() => timer.Extend(invalidMinutes));
    }

    [Fact]
    public void ProtocolAndDtos_SleepTimerFields_SerializeAndClampCorrectly()
    {
        Assert.Equal("SET_SLEEP_TIMER", DeviceActions.SetSleepTimer);
        Assert.Equal("CANCEL_SLEEP_TIMER", DeviceActions.CancelSleepTimer);

        var cmd = DeviceEnvelope.CreateCommand(DeviceActions.SetSleepTimer, new { minutes = 30, extend = true });
        var json = JsonSerializer.Serialize(cmd, DeviceEnvelope.SerializerOptions);
        var roundTrip = JsonSerializer.Deserialize<DeviceEnvelope>(json, DeviceEnvelope.SerializerOptions);
        Assert.NotNull(roundTrip);
        Assert.Equal(DeviceActions.SetSleepTimer, roundTrip!.Action);
        Assert.Equal(30, roundTrip.Payload.GetProperty("minutes").GetInt32());
        Assert.True(roundTrip.Payload.GetProperty("extend").GetBoolean());

        var cfg = new DeviceConfigDto();
        cfg.Playback.SleepTimerPresetsMinutes = [60, -5, 15, 15, 300, 30];
        cfg.Playback.SleepTimerFadeOutSeconds = 999;
        cfg.ClampAndNormalize();

        Assert.Equal([15, 30, 60], cfg.Playback.SleepTimerPresetsMinutes);
        Assert.Equal(120, cfg.Playback.SleepTimerFadeOutSeconds);

        var statusJson = "{\"screen_mode\":\"playing\",\"sleep_timer_remaining_seconds\":420}";
        var parsedStatus = DeviceStatusDto.ParseOrDefault(statusJson);
        Assert.Equal(420, parsedStatus.SleepTimerRemainingSeconds);
    }

    [Fact]
    public void StateMachine_SleepTimer_FadesWithinHardwareLimitPausesSavesAndSuppressesSameTagResume()
    {
        double now = 1000.0;
        var (fsm, audio, lib, _, _) = BuildHarness(() => now);

        fsm.OnTagPlaced("1001", now);
        Assert.True(fsm.IsPlaying);
        Assert.Equal(60.0, fsm.VolumeVal);
        Assert.Equal(30.0, audio.LastRealVolume); // 60% of 50% max_hardware_limit

        fsm.SetSleepTimer(1, now: now);
        Assert.Equal(60, fsm.GetSleepTimerRemainingSeconds(now));

        // Advance audiobook position and enter 30s fade window (15s remaining -> 50% of 60 = 30 virtual -> 15 real)
        audio.NextStatus = audio.NextStatus with { TimePos = 42.5, Duration = 180.0 };
        now = 1045.0;
        fsm.Update(now);
        Assert.True(fsm.IsPlaying);
        Assert.Equal(30.0, audio.VirtualVolume);
        Assert.Equal(15.0, audio.LastRealVolume);
        Assert.Equal(50, audio.MaxHardwareLimit);

        // Expiry at 1060s -> pause, save audiobook progress, restore user virtual volume, keep tile present
        now = 1060.0;
        fsm.Update(now);
        Assert.False(fsm.IsPlaying);
        Assert.True(fsm.TagPresent);
        Assert.True(audio.NextStatus.Paused);
        Assert.Equal(0, fsm.GetSleepTimerRemainingSeconds(now));
        Assert.Equal(60.0, fsm.VolumeVal);
        Assert.Equal(60.0, audio.VirtualVolume);
        Assert.Equal(30.0, audio.LastRealVolume);

        // Audiobook checkpoint persisted
        var rescanned = lib.Scan();
        Assert.Equal(42.5, rescanned["1001"].SavedTimePos, precision: 2);

        // Re-scanning the same tag while tile stayed on the box must NOT auto-resume
        now = 1065.0;
        fsm.OnTagPlaced("1001", now);
        Assert.False(fsm.IsPlaying);

        // Lifting the tile and placing it back resumes playback
        now = 1066.0;
        fsm.OnTagRemoved("1001", now);
        now = 1067.0;
        fsm.OnTagPlaced("1001", now);
        Assert.True(fsm.IsPlaying);
    }

    [Fact]
    public void StateMachine_SleepTimer_TogglePlayPauseResumesAfterExpiryAndWallClockRunsWhilePaused()
    {
        double now = 2000.0;
        var (fsm, _, _, _, _) = BuildHarness(() => now);

        fsm.OnTagPlaced("1001", now);
        fsm.SetSleepTimer(1, now: now);

        // Pause manually; wall clock countdown continues anyway
        now = 2010.0;
        fsm.TogglePlayPause(now);
        Assert.False(fsm.IsPlaying);

        now = 2035.0;
        fsm.Update(now);
        Assert.Equal(25, fsm.GetSleepTimerRemainingSeconds(now));

        // Resume then let timer expire
        fsm.TogglePlayPause(now);
        Assert.True(fsm.IsPlaying);

        now = 2060.0;
        fsm.Update(now);
        Assert.False(fsm.IsPlaying);

        // Pressing Play directly on UI resumes despite tile staying on the box
        now = 2061.0;
        fsm.TogglePlayPause(now);
        Assert.True(fsm.IsPlaying);
    }

    [Fact]
    public void StateMachine_SleepTimer_CancelDuringFadeRestoresVolumeAndOverridesHoldPrecedence()
    {
        double now = 3000.0;
        var (fsm, audio, _, _, _) = BuildHarness(() => now);

        fsm.OnTagPlaced("1001", now);
        fsm.SetSleepTimer(1, now: now);

        // Fade down to 30% virtual at 15s left
        now = 3045.0;
        fsm.Update(now);
        Assert.Equal(30.0, audio.VirtualVolume);

        // Cancel during fade restores 60.0 virtual immediately
        Assert.True(fsm.CancelSleepTimer(now));
        Assert.Equal(60.0, audio.VirtualVolume);
        Assert.True(fsm.IsPlaying);

        // Start a 1-min timer at 3045s (expires at 3105s), then trigger announcement near expiry at 3103s
        fsm.SetSleepTimer(1, now: now);
        now = 3103.0;
        fsm.TriggerAnnouncement("Abendessen!", now: now);
        Assert.True(fsm.IsAnnouncementActive());

        // Expiring at 3106s (during 6s announcement hold) must not stop announcement,
        // and dismissing afterward must not auto-resume playback
        now = 3106.0;
        fsm.Update(now);
        Assert.True(fsm.IsAnnouncementActive());
        Assert.Equal(0, fsm.GetSleepTimerRemainingSeconds(now));

        Assert.True(fsm.DismissAnnouncement(now));
        Assert.False(fsm.IsPlaying);
        Assert.Equal(60.0, audio.VirtualVolume);
    }

    [Fact]
    public void CommandHandler_And_MainViewModel_HandleSleepTimerCommandsAndUiState()
    {
        double now = 4000.0;
        var (fsm, audio, lib, cfgMgr, alarmMgr) = BuildHarness(() => now);
        var events = new List<(string Action, object? Payload)>();
        var handler = new CommandHandler(cfgMgr, lib, fsm, alarmMgr, eventSender: (a, p) => events.Add((a, p)));

        fsm.OnTagPlaced("1001", now);

        var invalidAck = handler.HandleCommand(DeviceEnvelope.CreateCommand(DeviceActions.SetSleepTimer, new { minutes = 0 }));
        Assert.False(invalidAck.Ok);

        var setAck = handler.HandleCommand(DeviceEnvelope.CreateCommand(DeviceActions.SetSleepTimer, new { minutes = 15, extend = false }));
        Assert.True(setAck.Ok);
        Assert.True(setAck.Payload.GetProperty("sleep_timer_remaining_seconds").GetInt32() > 0);
        Assert.Contains(events, e => e.Action == DeviceActions.StatusSnapshot);

        // MainViewModel reflects active state, presets, and German countdown labels
        using var vm = new MainViewModel(fsm, startTimer: false);
        vm.OpenSleepTimerCommand.Execute(null);
        Assert.True(vm.IsSleepTimerVisible);
        Assert.True(vm.IsSleepTimerActive);
        Assert.Equal([15, 30, 45, 60], vm.SleepTimerPresets.Select(p => p.Minutes).ToArray());
        Assert.Contains("Min", vm.SleepTimerPresets[0].Label);
        Assert.StartsWith(PiUiStrings.MoonIcon, vm.SleepTimerButtonText);

        // Extend by 15 min via CommandHandler
        var extAck = handler.HandleCommand(DeviceEnvelope.CreateCommand(DeviceActions.SetSleepTimer, new { minutes = 15, extend = true }));
        Assert.True(extAck.Ok);
        Assert.True(extAck.Payload.GetProperty("sleep_timer_remaining_seconds").GetInt32() >= 29 * 60);

        // Cancel via CommandHandler
        var cancelAck = handler.HandleCommand(DeviceEnvelope.CreateCommand(DeviceActions.CancelSleepTimer));
        Assert.True(cancelAck.Ok);
        Assert.True(cancelAck.Payload.GetProperty("cancelled").GetBoolean());
        Assert.Equal(0, fsm.GetSleepTimerRemainingSeconds());

        vm.RefreshFromState(isScrubbing: false);
        Assert.False(vm.IsSleepTimerActive);
        Assert.Equal(PiUiStrings.MoonIcon, vm.SleepTimerButtonText);
        Assert.Equal(60.0, audio.VirtualVolume);
    }
}
