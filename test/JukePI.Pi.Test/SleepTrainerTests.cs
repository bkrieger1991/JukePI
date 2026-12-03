using System.Text.Json;
using Avalonia.Media;
using JukePI.Pi.Cloud;
using JukePI.Pi.Core;
using JukePI.Pi.UI;
using JukePI.Pi.UI.ViewModels;
using JukePI.Shared.Dtos;
using JukePI.Shared.Protocol;
using Xunit;

namespace JukePI.Pi.Test;

public sealed class SleepTrainerTests : IDisposable
{
    private sealed class FakePlaybackBackend : IPlaybackBackend
    {
        public string BackendName => "fake";
        public int StartupVolume { get; set; } = 35;
        public int MaxHardwareLimit { get; set; } = 100;
        public double VirtualVolume { get; set; } = 35.0;
        public AudioNormalizationConfigDto NormalizationConfig { get; set; } = new();
        public bool IsRunning { get; set; } = true;
        public PlaybackStatus NextStatus { get; set; } = new(TimePos: 0.0, Duration: 120.0, PlaylistPos: 0, Paused: false);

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
        public void ApplyNormalizationConfig(AudioNormalizationConfigDto config, bool isRadioActive = false, bool force = false) { NormalizationConfig = config; }
        public void LoadAlbumFiles(IReadOnlyList<string> files, int startIndex = 0, double startTimePos = 0.0) => NextStatus = NextStatus with { PlaylistPos = startIndex, TimePos = startTimePos, Paused = false };
        public bool LoadStream(string url, int connectTimeoutSeconds = 10) => true;
        public bool LoadAlarmFile(string filePath, bool loop = true) => true;
        public void ClearLoop() { }
        public void Play() => NextStatus = NextStatus with { Paused = false };
        public void Pause() => NextStatus = NextStatus with { Paused = true };
        public void Stop() => NextStatus = NextStatus with { Paused = true };
        public void NextTrack() { }
        public void PrevTrack() { }
        public bool SelectTrack(int index, int? playlistCount = null) => true;
        public int? GetPlaylistCount() => 1;
        public double? GetTimePos() => NextStatus.TimePos;
        public int? GetPlaylistPos() => NextStatus.PlaylistPos;
        public string? GetMediaPath() => NextStatus.MediaPath;
        public void SeekAbsolute(double targetSeconds) => NextStatus = NextStatus with { TimePos = targetSeconds };
        public PlaybackStatus PollStatus(double fallbackTimePos = 0.0) => NextStatus;
    }

    private readonly string _tempRoot;

    public SleepTrainerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"jukepi_trainer_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    private (StateMachine fsm, DisplayManager display, ConfigManager cfg, AlarmManager alarm) BuildHarness(double initialNowUnix)
    {
        var musicDir = Path.Combine(_tempRoot, "music");
        Directory.CreateDirectory(musicDir);
        var albDir = Path.Combine(musicDir, "Album1");
        Directory.CreateDirectory(albDir);
        File.WriteAllText(Path.Combine(albDir, "t1.mp3"), "a");
        File.WriteAllText(Path.Combine(albDir, "album.json"), """
            {
              "album_id": "a1",
              "tag_id": "1001",
              "titel": "Gute Nacht",
              "interpret": "Erzähler",
              "files": ["t1.mp3"]
            }
            """);

        var cfgMgr = new ConfigManager(Path.Combine(_tempRoot, "config.json"));
        var display = new DisplayManager(cfgMgr, now: initialNowUnix, powerController: _ => true);
        var lib = new LibraryScanner(musicDir);
        lib.Scan();
        var alarmMgr = new AlarmManager(Path.Combine(_tempRoot, "alarms.json"), Path.Combine(_tempRoot, "alarms"));
        var annMgr = new AnnouncementManager(Path.Combine(_tempRoot, "ann"));
        var fsm = new StateMachine(cfgMgr, lib, new FakePlaybackBackend(), display, new StatisticsManager(), alarmMgr, annMgr);
        return (fsm, display, cfgMgr, alarmMgr);
    }

    private static double ToUnixSeconds(DateTime localTime)
    {
        var localOffset = TimeZoneInfo.Local.GetUtcOffset(localTime);
        return new DateTimeOffset(localTime, localOffset).ToUnixTimeMilliseconds() / 1000.0;
    }

    [Fact]
    public void Config_DefaultsToDisabled_AndNormalizesColorsAndRanges()
    {
        var defaults = DeviceConfigDto.ParseOrDefault("{}");
        Assert.False(defaults.SleepTrainer.Enabled);
        Assert.Equal("20:00", defaults.SleepTrainer.NightStart);
        Assert.Equal("07:00", defaults.SleepTrainer.WakeTime);
        Assert.Equal("21:00", defaults.SleepTrainer.WeekendNightStart);
        Assert.Equal("08:00", defaults.SleepTrainer.WeekendWakeTime);
        Assert.Equal(0, defaults.SleepTrainer.PreWakeMinutes);
        Assert.Equal(60, defaults.SleepTrainer.GreenDurationMinutes);
        Assert.Equal(SleepTrainerConfigDto.DefaultNightColor, defaults.SleepTrainer.NightColor);
        Assert.Equal(SleepTrainerConfigDto.DefaultPreWakeColor, defaults.SleepTrainer.PreWakeColor);
        Assert.Equal(SleepTrainerConfigDto.DefaultWakeColor, defaults.SleepTrainer.WakeColor);
        Assert.Equal(25, defaults.SleepTrainer.NightBrightnessPercent);
        Assert.True(defaults.SleepTrainer.ShowClock);
        Assert.True(defaults.SleepTrainer.ShowMascot);

        var parsed = DeviceConfigDto.ParseOrDefault("""
            {
              "sleep_trainer": {
                "enabled": true,
                "night_start": "bad",
                "wake_time": "06:45",
                "pre_wake_minutes": 999,
                "green_duration_minutes": 1,
                "night_color": "#abc",
                "pre_wake_color": "#123456ff",
                "wake_color": "not-a-color",
                "night_brightness_percent": 1
              }
            }
            """);

        Assert.True(parsed.SleepTrainer.Enabled);
        Assert.Equal("20:00", parsed.SleepTrainer.NightStart);
        Assert.Equal("06:45", parsed.SleepTrainer.WakeTime);
        Assert.Equal(120, parsed.SleepTrainer.PreWakeMinutes);
        Assert.Equal(5, parsed.SleepTrainer.GreenDurationMinutes);
        Assert.Equal("#AABBCC", parsed.SleepTrainer.NightColor);
        Assert.Equal("#123456", parsed.SleepTrainer.PreWakeColor);
        Assert.Equal(SleepTrainerConfigDto.DefaultWakeColor, parsed.SleepTrainer.WakeColor);
        Assert.Equal(5, parsed.SleepTrainer.NightBrightnessPercent);

        // HTML <input type="time"> formats with seconds or single-digit hour must normalize instead of resetting
        Assert.Equal("20:30", DeviceConfigDto.NormalizeTimeOrDefault("20:30:00", "20:00"));
        Assert.Equal("07:15", DeviceConfigDto.NormalizeTimeOrDefault("7:15", "07:00"));
        Assert.Equal("06:45", DeviceConfigDto.NormalizeTimeOrDefault("06:45:00.000", "07:00"));
        Assert.Equal("20:00", DeviceConfigDto.NormalizeTimeOrDefault("25:99", "20:00"));
        Assert.Equal("20:00", DeviceConfigDto.NormalizeTimeOrDefault("bad", "20:00"));
    }

    [Fact]
    public void Scheduler_EvaluatesMidnightCrossing_PreWake_WakeOk_AndWeekend()
    {
        var scheduler = new SleepTrainerScheduler();
        var cfg = new SleepTrainerConfigDto
        {
            Enabled = false,
            NightStart = "20:00",
            WakeTime = "07:00",
            WeekendNightStart = "21:00",
            WeekendWakeTime = "08:30",
            PreWakeMinutes = 15,
            GreenDurationMinutes = 60
        };

        // Disabled -> always Off
        Assert.Equal(SleepPhase.Off, scheduler.EvaluatePhase(cfg, new DateTime(2026, 6, 15, 23, 0, 0)));

        cfg.Enabled = true;

        // Monday 19:59 -> Off
        Assert.Equal(SleepPhase.Off, scheduler.EvaluatePhase(cfg, new DateTime(2026, 6, 15, 19, 59, 0)));
        // Monday 20:00 -> Night
        Assert.Equal(SleepPhase.Night, scheduler.EvaluatePhase(cfg, new DateTime(2026, 6, 15, 20, 0, 0)));
        // Tuesday 02:30 -> Night (crossed midnight)
        Assert.Equal(SleepPhase.Night, scheduler.EvaluatePhase(cfg, new DateTime(2026, 6, 16, 2, 30, 0)));
        // Tuesday 06:45 -> PreWake (15 min before 07:00)
        Assert.Equal(SleepPhase.PreWake, scheduler.EvaluatePhase(cfg, new DateTime(2026, 6, 16, 6, 45, 0)));
        // Tuesday 07:00 -> WakeOk
        Assert.Equal(SleepPhase.WakeOk, scheduler.EvaluatePhase(cfg, new DateTime(2026, 6, 16, 7, 0, 0)));
        // Tuesday 07:59 -> WakeOk
        Assert.Equal(SleepPhase.WakeOk, scheduler.EvaluatePhase(cfg, new DateTime(2026, 6, 16, 7, 59, 0)));
        // Tuesday 08:00 -> Off (60 min elapsed)
        Assert.Equal(SleepPhase.Off, scheduler.EvaluatePhase(cfg, new DateTime(2026, 6, 16, 8, 0, 0)));

        // Saturday 07:30 -> still Night because WeekendWakeTime is 08:30
        Assert.Equal(SleepPhase.Night, scheduler.EvaluatePhase(cfg, new DateTime(2026, 6, 20, 7, 30, 0)));
        // Saturday 08:20 -> PreWake
        Assert.Equal(SleepPhase.PreWake, scheduler.EvaluatePhase(cfg, new DateTime(2026, 6, 20, 8, 20, 0)));
        // Saturday 08:30 -> WakeOk
        Assert.Equal(SleepPhase.WakeOk, scheduler.EvaluatePhase(cfg, new DateTime(2026, 6, 20, 8, 30, 0)));
        // Friday 20:30 -> Night (Friday uses weekday NightStart 20:00 even though Saturday uses WeekendWakeTime)
        Assert.Equal(SleepPhase.Night, scheduler.EvaluatePhase(cfg, new DateTime(2026, 6, 19, 20, 30, 0)));
        // Saturday 20:30 -> Off (Saturday uses WeekendNightStart 21:00)
        Assert.Equal(SleepPhase.Off, scheduler.EvaluatePhase(cfg, new DateTime(2026, 6, 20, 20, 30, 0)));
    }

    [Fact]
    public void Scheduler_ParsesPhases_AndComputesDimOpacity()
    {
        var scheduler = new SleepTrainerScheduler();
        var cfg = new SleepTrainerConfigDto { NightBrightnessPercent = 20 };

        Assert.True(scheduler.TryParsePhase("NIGHT", out var p1) && p1 == SleepPhase.Night);
        Assert.True(scheduler.TryParsePhase("pre_wake", out var p2) && p2 == SleepPhase.PreWake);
        Assert.True(scheduler.TryParsePhase("wake_ok", out var p3) && p3 == SleepPhase.WakeOk);
        Assert.True(scheduler.TryParsePhase("off", out var p4) && p4 == SleepPhase.Off);
        Assert.False(scheduler.TryParsePhase("invalid", out _));

        Assert.Equal("night", scheduler.ToProtocolString(SleepPhase.Night));
        Assert.Equal("pre_wake", scheduler.ToProtocolString(SleepPhase.PreWake));
        Assert.Equal("wake_ok", scheduler.ToProtocolString(SleepPhase.WakeOk));
        Assert.Equal("off", scheduler.ToProtocolString(SleepPhase.Off));

        Assert.Equal(0.80, scheduler.ResolveDimOpacity(cfg, SleepPhase.Night), 3);
        Assert.Equal(0.55, scheduler.ResolveDimOpacity(cfg, SleepPhase.PreWake), 3);
        Assert.Equal(0.0, scheduler.ResolveDimOpacity(cfg, SleepPhase.WakeOk), 3);
    }

    [Fact]
    public void StateMachine_SleepTrainerDisabled_PreservesBedtimeAndDisplaySleep()
    {
        var t = ToUnixSeconds(new DateTime(2026, 6, 15, 22, 0, 0));
        var (fsm, display, cfg, _) = BuildHarness(t);
        cfg.UpdateFromJson("""
            {
              "display": { "sleep_mode_enabled": true, "idle_timeout_seconds": 60 },
              "usage_limits": { "enabled": true, "morning_start": "07:00", "evening_end": "20:00" },
              "sleep_trainer": { "enabled": false }
            }
            """);

        Assert.Equal(ScreenMode.Bedtime, fsm.GetScreenMode(t));
        fsm.Update(t + 100);
        Assert.True(display.IsSleeping);
    }

    [Fact]
    public void StateMachine_SleepTrainerEnabled_KeepsDisplayAwakeDuringNight_AndHonorsPrecedence()
    {
        var nightUnix = ToUnixSeconds(new DateTime(2026, 6, 15, 22, 0, 0));
        var (fsm, display, cfg, alarmMgr) = BuildHarness(nightUnix);
        cfg.UpdateFromJson("""
            {
              "display": { "sleep_mode_enabled": true, "idle_timeout_seconds": 60 },
              "usage_limits": { "enabled": true, "morning_start": "07:00", "evening_end": "20:00" },
              "sleep_trainer": {
                "enabled": true,
                "night_start": "20:00",
                "wake_time": "07:00",
                "pre_wake_minutes": 15,
                "green_duration_minutes": 60
              }
            }
            """);

        Assert.Equal(ScreenMode.SleepTrainer, fsm.GetScreenMode(nightUnix));
        Assert.Equal(SleepPhase.Night, fsm.GetSleepTrainerPhase(nightUnix));

        // Display must stay awake (no DPMS sleep) while night light is active
        fsm.Update(nightUnix + 180);
        Assert.False(display.IsSleeping);

        var snap = fsm.GetStatusSnapshot(nightUnix + 180);
        Assert.Equal("sleep_trainer", snap.ScreenMode);
        Assert.Equal("night", snap.SleepTrainerPhase);
        Assert.False(snap.SleepTrainerPreviewActive);

        // Alarm still takes priority over sleep trainer
        using (var alarmDoc = JsonDocument.Parse("""[{"id":"a1","time":"22:00","enabled":true,"bypass_bedtime":true}]"""))
        {
            alarmMgr.ReplaceAlarms(alarmDoc.RootElement);
        }
        fsm.TriggerAlarmTest("a1", nightUnix + 180);
        Assert.True(fsm.IsAlarmActive());
        fsm.DismissAlarm(nightUnix + 181);

        // Morning WakeOk phase outside bedtime: playback takes priority if tag placed, otherwise SleepTrainer shows and can be dismissed
        var wakeUnix = ToUnixSeconds(new DateTime(2026, 6, 16, 7, 10, 0));
        Assert.Equal(ScreenMode.SleepTrainer, fsm.GetScreenMode(wakeUnix));
        Assert.Equal(SleepPhase.WakeOk, fsm.GetSleepTrainerPhase(wakeUnix));

        fsm.OnTagPlaced("1001", wakeUnix + 1);
        Assert.Equal(ScreenMode.Playing, fsm.GetScreenMode(wakeUnix + 1));

        fsm.OnTagRemoved("1001", wakeUnix + 2);
        Assert.True(fsm.DismissSleepTrainerWakeOk(wakeUnix + 20));
        Assert.Equal(SleepPhase.Off, fsm.GetSleepTrainerPhase(wakeUnix + 20));
        Assert.Equal(ScreenMode.Idle, fsm.GetScreenMode(wakeUnix + 20));
    }

    [Fact]
    public void StateMachine_AndCommandHandler_HandleSleepTrainerPreviewAndExpiration()
    {
        var dayUnix = ToUnixSeconds(new DateTime(2026, 6, 15, 14, 0, 0));
        var (fsm, _, cfg, alarmMgr) = BuildHarness(dayUnix);
        var handler = new CommandHandler(cfg, fsm.LibraryScanner, fsm, alarmMgr);

        var cmd = DeviceEnvelope.CreateCommand(DeviceActions.SleepTrainerPreview, new { phase = "pre_wake", duration_seconds = 10 });
        var ack = handler.HandleCommand(cmd);
        Assert.True(ack.Ok);

        Assert.True(fsm.IsSleepTrainerPreviewActive());
        Assert.Equal(ScreenMode.SleepTrainer, fsm.GetScreenMode());
        Assert.Equal(SleepPhase.PreWake, fsm.GetSleepTrainerPhase());

        // Trigger explicit preview at deterministic timestamp and verify expiration
        fsm.TriggerSleepTrainerPreview(SleepPhase.WakeOk, durationSeconds: 10, now: dayUnix);
        Assert.True(fsm.IsSleepTrainerPreviewActive(dayUnix + 5));
        Assert.Equal(ScreenMode.SleepTrainer, fsm.GetScreenMode(dayUnix + 5));

        fsm.Update(dayUnix + 11);
        Assert.False(fsm.IsSleepTrainerPreviewActive(dayUnix + 11));
        Assert.Equal(ScreenMode.Idle, fsm.GetScreenMode(dayUnix + 11));

        // Invalid phase returns ok=false
        var badAck = handler.HandleCommand(DeviceEnvelope.CreateCommand(DeviceActions.SleepTrainerPreview, new { phase = "bogus" }));
        Assert.False(badAck.Ok);
    }

    [Fact]
    public void MainViewModel_ReflectsSleepTrainerState_Colors_AndCommands()
    {
        var nightUnix = ToUnixSeconds(new DateTime(2026, 6, 15, 22, 15, 0));
        var (fsm, _, cfg, _) = BuildHarness(nightUnix);
        cfg.UpdateFromJson("""
            {
              "ui": { "tiles_enabled": false },
              "sleep_trainer": {
                "enabled": true,
                "night_start": "20:00",
                "wake_time": "07:00",
                "night_color": "#112233",
                "wake_color": "#44AA55",
                "night_brightness_percent": 30,
                "show_clock": true,
                "show_mascot": false
              }
            }
            """);

        using var vm = new MainViewModel(fsm, startTimer: false);
        vm.RefreshFromState(isScrubbing: false, nowUnixSeconds: nightUnix);

        Assert.True(vm.IsSleepTrainerVisible);
        Assert.False(vm.IsIdleVisible);
        Assert.False(vm.IsSleepTrainerPreviewVisible);
        Assert.False(vm.CanDismissSleepTrainerToBrowser);
        Assert.True(vm.SleepTrainerShowClock);
        Assert.False(vm.SleepTrainerShowMascot);
        Assert.Equal("22:15", vm.SleepTrainerClockText);
        Assert.Equal(PiUiStrings.SleepTrainerNightTitle, vm.SleepTrainerTitle);
        Assert.Equal(0.70, vm.SleepTrainerDimOpacity, 3);
        var nightBrush = Assert.IsType<SolidColorBrush>(vm.SleepTrainerBackgroundBrush);
        Assert.Equal(Color.Parse("#112233"), nightBrush.Color);

        // WakeOk in browser mode allows dismissing to LibraryBrowser via command
        var nowLocal = DateTime.Now;
        var activeWakeStart = nowLocal.AddMinutes(-5).ToString("HH:mm");
        cfg.UpdateFromJson($$"""
            {
              "sleep_trainer": {
                "enabled": true,
                "night_start": "20:00",
                "wake_time": "{{activeWakeStart}}",
                "weekend_wake_time": "{{activeWakeStart}}",
                "green_duration_minutes": 60,
                "wake_color": "#44AA55"
              }
            }
            """);

        vm.RefreshFromState(isScrubbing: false);
        Assert.True(vm.IsSleepTrainerVisible);
        Assert.True(vm.CanDismissSleepTrainerToBrowser);
        Assert.Equal(PiUiStrings.SleepTrainerWakeTitle, vm.SleepTrainerTitle);
        var wakeBrush = Assert.IsType<SolidColorBrush>(vm.SleepTrainerBackgroundBrush);
        Assert.Equal(Color.Parse("#44AA55"), wakeBrush.Color);

        vm.DismissSleepTrainerToBrowserCommand.Execute(null);
        Assert.False(vm.IsSleepTrainerVisible);
        Assert.True(vm.IsLibraryBrowserVisible);

        // Preview command can be dismissed via DismissSleepTrainerPreviewCommand
        fsm.TriggerSleepTrainerPreview(SleepPhase.PreWake, durationSeconds: 15);
        vm.RefreshFromState(isScrubbing: false);
        Assert.True(vm.IsSleepTrainerVisible);
        Assert.True(vm.IsSleepTrainerPreviewVisible);
        Assert.Equal(PiUiStrings.SleepTrainerPreWakeTitle, vm.SleepTrainerTitle);

        vm.DismissSleepTrainerPreviewCommand.Execute(null);
        Assert.False(vm.IsSleepTrainerVisible);
        Assert.False(vm.IsSleepTrainerPreviewVisible);
    }
}
