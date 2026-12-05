using System.Globalization;
using System.Text.RegularExpressions;
using JukePI.Shared.Dtos;
using JukePI.Shared.Protocol;

namespace JukePI.Pi.Core;

public enum ScreenMode
{
    Idle,
    LibraryBrowser,
    Playing,
    TagRemovedGrace,
    UnknownTag,
    Bedtime,
    SleepTrainer,
    Pairing,
    Error
}

public sealed record PairingState(
    string Status = "initializing",
    string Code = "",
    string VerifyUrl = "",
    double ExpiresAtMonotonic = 0.0,
    string ErrorMessage = "");

public sealed class ActiveAlarmSnapshot
{
    public string State { get; init; } = "idle";
    public string? ActiveAlarmId { get; init; }
    public string Label { get; init; } = string.Empty;
    public string Time { get; init; } = string.Empty;
    public string Sound { get; init; } = string.Empty;
    public int SnoozeCount { get; init; }
    public int MaxSnoozeCount { get; init; }
    public int SnoozeMinutes { get; init; }
    public string? SnoozeUntil { get; init; }
    public bool UsingChimeFallback { get; init; }
    public NextAlarmInfo? NextAlarm { get; init; }
}

/// <summary>
/// Central deterministic playback, alarm, announcement, and display state machine for JukePI.
/// </summary>
public sealed partial class StateMachine
{
    public const double StatusPollIntervalSeconds = 0.4;
    public const double AudiobookResumeRewindSeconds = 10.0;
    public const double AudiobookAutosaveIntervalSeconds = 5.0;

    [GeneratedRegex(@"^([01]\d|2[0-3]):([0-5]\d)$")]
    private static partial Regex TimeRegex();

    private sealed class ActiveAnnouncement
    {
        public string Text { get; init; } = string.Empty;
        public string Icon { get; init; } = "📢";
        public string Phase { get; set; } = "playing";
        public bool ResumePlayback { get; init; } = true;
        public double StartedAt { get; init; }
        public double AudioFinishedAt { get; set; }
        public double HoldSeconds { get; init; } = 6.0;
        public List<string> CleanupPaths { get; init; } = [];
        public double PreviousVirtualVolume { get; init; } = 35.0;
        public bool WasPlaying { get; init; }
        public bool WasRadio { get; init; }
        public bool WasSpotify { get; init; }
        public string? SavedTagId { get; init; }
        public int SavedTrackIndex { get; init; }
        public double SavedTimePos { get; init; }
        public int SavedRadioStationIndex { get; init; }
    }

    private sealed class ActiveAlarm
    {
        public AlarmEntry Alarm { get; init; } = new();
        public string State { get; set; } = "ringing";
        public double RingStartedAt { get; set; }
        public int SnoozeCount { get; set; }
        public double? SnoozeUntil { get; set; }
        public double PreviousVirtualVolume { get; init; } = 35.0;
        public bool IsTest { get; init; }
        public bool UsingChimeFallback { get; set; }
        public double LastFadeVolume { get; set; } = 5.0;
    }

    private readonly object _lock = new();
    private int _appliedHardwareLimit;
    private double _lastPollTime;
    private double _lastAudiobookSaveTime;
    private bool _graceExpiredCommitted;

    private int _radioReconnectAttempts;
    private double _radioNextReconnectTime;
    private double _radioConnectStartedAt;
    private double _radioLastLiveTick;

    private ActiveAnnouncement? _announcement;
    private double _announcementLastPoll;
    private ActiveAlarm? _activeAlarm;
    private AlarmEntry? _pendingAlarm;
    private long _lastAlarmCheckSecond = -1;
    private string? _sleepTimerPausedTagId;
    private double? _lastSleepFadeVirtualVolume;
    private SleepPhase _sleepTrainerPreviewPhase = SleepPhase.Off;
    private double _sleepTrainerPreviewUntil;
    private DateOnly? _dismissedWakeWindowDate;

    private Action<string, object?>? _cloudEventSink;
    private string? _lastStatusFingerprint;
    private double _lastStatusPushTime;

    public ConfigManager ConfigManager { get; }
    public LibraryScanner LibraryScanner { get; }
    public IPlaybackBackend PlaybackBackend { get; }
    public ISpotifyPlaybackBackend? SpotifyBackend { get; }
    public IDisplayManager DisplayManager { get; }
    public StatisticsManager StatisticsManager { get; }
    public AlarmManager AlarmManager { get; }
    public AnnouncementManager AnnouncementManager { get; }
    public ISleepTimerService SleepTimerService { get; }
    public ISleepTrainerScheduler SleepTrainerScheduler { get; }
    public UI.PiTranslationSource Translations { get; }
    private readonly bool _ownsTranslations;

    private IPlaybackBackend ActivePlaybackBackend
        => (CurrentAlbum is { IsSpotify: true } && SpotifyBackend is not null)
            ? SpotifyBackend
            : PlaybackBackend;

    public string? CurrentTag { get; private set; }
    public Album? CurrentAlbum { get; private set; }
    public bool IsPlaying { get; private set; }
    public bool TagPresent { get; private set; }
    public bool IsBrowsePlayback { get; private set; }
    public bool IsTilesEnabled => ConfigManager.GetConfig().Ui.TilesEnabled;
    public double TagRemovedTime { get; private set; }

    public int SavedTrackIndex { get; private set; }
    public double SavedTimePos { get; private set; }

    public string? UnknownTagDisplay { get; private set; }
    public string? LastUnknownTag { get; private set; }
    public string? ErrorMessage { get; private set; }
    public PairingState? PairingState { get; private set; }

    public string TrackTitle { get; private set; } = string.Empty;
    public string TrackArtist { get; private set; } = string.Empty;
    public string TrackAlbum { get; private set; } = string.Empty;
    public double TimePos { get; private set; }
    public double Duration { get; private set; }
    public double VolumeVal { get; private set; }

    public string? RadioState { get; private set; }
    public string? RadioErrorMessage { get; private set; }
    public int RadioStationIndex { get; private set; }

    public StateMachine(
        ConfigManager configManager,
        LibraryScanner libraryScanner,
        IPlaybackBackend playbackBackend,
        IDisplayManager? displayManager = null,
        StatisticsManager? statisticsManager = null,
        AlarmManager? alarmManager = null,
        AnnouncementManager? announcementManager = null,
        ISleepTimerService? sleepTimerService = null,
        ISleepTrainerScheduler? sleepTrainerScheduler = null,
        ISpotifyPlaybackBackend? spotifyBackend = null,
        UI.PiTranslationSource? translations = null)
    {
        ConfigManager = configManager;
        LibraryScanner = libraryScanner;
        PlaybackBackend = playbackBackend;
        SpotifyBackend = spotifyBackend;
        DisplayManager = displayManager ?? new DisplayManager(configManager);
        StatisticsManager = statisticsManager ?? new StatisticsManager();
        AlarmManager = alarmManager ?? new AlarmManager(
            Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configManager.ConfigPath)) ?? ".", "alarms.json"),
            PiPaths.ResolveAlarmsDir());
        _ownsTranslations = translations is null;
        Translations = translations ?? new UI.PiTranslationSource(configManager);
        AnnouncementManager = announcementManager ?? new AnnouncementManager(localizer: Translations);
        SleepTimerService = sleepTimerService ?? new SleepTimerService();
        SleepTrainerScheduler = sleepTrainerScheduler ?? new SleepTrainerScheduler();

        var cfg = configManager.GetConfig();
        VolumeVal = cfg.Volume.StartupVolume;
        _appliedHardwareLimit = cfg.Volume.MaxHardwareLimit;
        PlaybackBackend.MaxHardwareLimit = _appliedHardwareLimit;
        PlaybackBackend.VirtualVolume = VolumeVal;
        PlaybackBackend.ApplyNormalizationConfig(cfg.AudioNormalization, isRadioActive: false, force: false);
        if (SpotifyBackend is not null)
        {
            SpotifyBackend.MaxHardwareLimit = _appliedHardwareLimit;
            SpotifyBackend.VirtualVolume = VolumeVal;
            SpotifyBackend.ApplySpotifyConfig(cfg.Spotify, cfg.DeviceName);
        }
        StatisticsManager.OnStatsSaved = OnStatsSaved;
    }

    public static bool IsWithinUsageHours(UsageLimitsConfigDto limits, DateTime? dt = null)
    {
        if (!limits.Enabled) return true;
        var current = dt ?? DateTime.Now;
        var isWeekend = current.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
        var startStr = isWeekend ? limits.WeekendMorningStart : limits.MorningStart;
        var endStr = isWeekend ? limits.WeekendEveningEnd : limits.EveningEnd;
        var startMin = TimeStrToMinutes(startStr, isWeekend ? 8 * 60 : 7 * 60);
        var endMin = TimeStrToMinutes(endStr, isWeekend ? 21 * 60 : 20 * 60);
        var curMin = current.Hour * 60 + current.Minute;
        return IsInTimeWindow(startMin, endMin, curMin);
    }

    public static bool IsDaytimeMascotHours(DisplayConfigDto displayCfg, DateTime? dt = null)
    {
        var current = dt ?? DateTime.Now;
        var startMin = TimeStrToMinutes(displayCfg.DayMascotStart, 8 * 60);
        var endMin = TimeStrToMinutes(displayCfg.DayMascotEnd, 17 * 60);
        var curMin = current.Hour * 60 + current.Minute;
        return IsInTimeWindow(startMin, endMin, curMin);
    }

    private static int TimeStrToMinutes(string? timeStr, int fallbackMinutes)
    {
        if (string.IsNullOrWhiteSpace(timeStr)) return fallbackMinutes;
        var m = TimeRegex().Match(timeStr.Trim());
        if (!m.Success) return fallbackMinutes;
        return int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 60 +
               int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
    }

    private static bool IsInTimeWindow(int startMin, int endMin, int curMin)
    {
        if (startMin == endMin) return false;
        if (startMin < endMin) return curMin >= startMin && curMin < endMin;
        return curMin >= startMin || curMin < endMin;
    }

    public void SetCloudEventSink(Action<string, object?>? sink)
    {
        lock (_lock)
        {
            _cloudEventSink = sink;
            _lastStatusFingerprint = null;
            _lastStatusPushTime = 0.0;
        }
    }

    private void EmitCloudEvent(string action, object? payload)
    {
        var sink = _cloudEventSink;
        if (sink is null) return;
        try { sink(action, payload); } catch { }
    }

    private void OnStatsSaved(Album album, AlbumStatisticsDocument stats)
    {
        if (_cloudEventSink is null) return;
        EmitCloudEvent(DeviceActions.StatisticsDelta, new
        {
            albums = new[]
            {
                new
                {
                    album_id = album.AlbumId,
                    tag_id = album.TagId,
                    titel = album.Titel,
                    interpret = album.Interpret,
                    album_stats = stats.AlbumStats,
                    tracks = stats.Tracks
                }
            }
        });
    }

    private void MaybeEmitStatusSnapshot(double? now = null, bool force = false)
    {
        if (_cloudEventSink is null) return;
        var currentTime = now ?? NowUnixSeconds();
        var snapshot = GetStatusSnapshot(currentTime);
        var fp = string.Join('|',
            snapshot.ScreenMode, snapshot.IsPlaying, snapshot.IsBedtime, snapshot.IsSleeping,
            snapshot.TagPresent, snapshot.CurrentTag, snapshot.LastUnknownTag, snapshot.ErrorMessage,
            snapshot.RadioState, snapshot.StationName, snapshot.StationIndex,
            snapshot.TrackTitle, snapshot.TrackArtist, snapshot.TrackAlbum, snapshot.TrackIndex,
            snapshot.VirtualVolume, snapshot.MaxHardwareLimit,
            snapshot.SleepTimerRemainingSeconds > 0,
            snapshot.SleepTrainerPhase, snapshot.SleepTrainerPreviewActive,
            snapshot.Spotify?.Enabled, snapshot.Spotify?.BinaryInstalled, snapshot.Spotify?.LinkState,
            snapshot.Spotify?.LinkingRemainingSeconds > 0, snapshot.Spotify?.AccountDisplayName,
            snapshot.Spotify?.PlaybackState,
            snapshot.Alarm?.State, snapshot.Alarm?.ActiveAlarmId,
            snapshot.Announcement?.Active, snapshot.Announcement?.Phase,
            snapshot.Announcement?.Text, snapshot.Announcement?.Icon);

        var periodicActive = (IsPlaying || snapshot.SleepTimerRemainingSeconds > 0 || snapshot.Spotify?.LinkState == "linking") &&
                             (currentTime - _lastStatusPushTime) >= 5.0;
        if (force || fp != _lastStatusFingerprint || periodicActive)
        {
            _lastStatusFingerprint = fp;
            _lastStatusPushTime = currentTime;
            EmitCloudEvent(DeviceActions.StatusSnapshot, snapshot);
        }
    }

    public bool IsRadioActive()
    {
        lock (_lock) return CurrentAlbum is { IsRadio: true };
    }

    public RadioStationDto? GetCurrentRadioStation()
    {
        lock (_lock)
        {
            if (CurrentAlbum is null || !CurrentAlbum.IsRadio) return null;
            if (CurrentAlbum.Stations.Count > 0)
            {
                var idx = Math.Clamp(RadioStationIndex, 0, CurrentAlbum.Stations.Count - 1);
                return CurrentAlbum.Stations[idx];
            }
            if (!string.IsNullOrEmpty(CurrentAlbum.StreamUrl))
            {
                return new RadioStationDto
                {
                    Name = CurrentAlbum.Titel,
                    StreamUrl = CurrentAlbum.StreamUrl,
                    Subtitle = CurrentAlbum.Interpret
                };
            }
            return null;
        }
    }

    public bool IsBedtime(double? now = null)
    {
        var limits = ConfigManager.GetConfig().UsageLimits;
        if (!limits.Enabled) return false;
        var dt = now.HasValue ? FromUnixSeconds(now.Value) : DateTime.Now;
        return !IsWithinUsageHours(limits, dt);
    }

    public bool IsDayMascotActive(double? now = null)
    {
        var cfg = ConfigManager.GetConfig().Display;
        var dt = now.HasValue ? FromUnixSeconds(now.Value) : DateTime.Now;
        return IsDaytimeMascotHours(cfg, dt);
    }

    public bool NotifyUserActivity(double? now = null) => DisplayManager.NotifyActivity(now);

    public double GetRealVolume()
    {
        lock (_lock)
            return VolumeScaler.VirtualToRealVolume(VolumeVal, ConfigManager.GetConfig().Volume.MaxHardwareLimit);
    }

    public double SetVirtualVolume(double virtualVolume, bool persist = false)
    {
        lock (_lock)
        {
            var clamped = Math.Clamp(virtualVolume, 0.0, 100.0);
            VolumeVal = clamped;
            int maxLimit;
            if (persist)
            {
                var updated = ConfigManager.UpdateFromJson($"{{\"volume\":{{\"current_virtual_volume\":{(int)Math.Round(clamped)}}}}}");
                maxLimit = updated.Volume.MaxHardwareLimit;
            }
            else
            {
                var cfg = ConfigManager.GetConfig();
                cfg.Volume.CurrentVirtualVolume = (int)Math.Round(clamped);
                maxLimit = cfg.Volume.MaxHardwareLimit;
            }
            _appliedHardwareLimit = maxLimit;
            var realVol = ActivePlaybackBackend.SetVirtualVolume(clamped, maxLimit);
            MaybeEmitStatusSnapshot();
            return realVol;
        }
    }

    public bool IsAnnouncementActive() { lock (_lock) return _announcement is not null; }
    public bool IsAlarmActive() { lock (_lock) return _activeAlarm is not null; }

    public SleepPhase GetSleepTrainerPhase(double? now = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            return GetSleepTrainerPhaseLocked(currentTime);
        }
    }

    public bool IsSleepTrainerPreviewActive(double? now = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            return _sleepTrainerPreviewPhase != SleepPhase.Off && currentTime < _sleepTrainerPreviewUntil;
        }
    }

    public SleepPhase TriggerSleepTrainerPreview(SleepPhase phase, int durationSeconds = 15, double? now = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            if (phase == SleepPhase.Off)
            {
                _sleepTrainerPreviewPhase = SleepPhase.Off;
                _sleepTrainerPreviewUntil = 0.0;
                MaybeEmitStatusSnapshot(currentTime, force: true);
                return SleepPhase.Off;
            }

            var clampedDuration = Math.Clamp(durationSeconds, 5, 120);
            _sleepTrainerPreviewPhase = phase;
            _sleepTrainerPreviewUntil = currentTime + clampedDuration;
            DisplayManager.NotifyActivity(currentTime);
            MaybeEmitStatusSnapshot(currentTime, force: true);
            return phase;
        }
    }

    public bool DismissSleepTrainerPreview(double? now = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            if (_sleepTrainerPreviewPhase == SleepPhase.Off)
                return false;

            _sleepTrainerPreviewPhase = SleepPhase.Off;
            _sleepTrainerPreviewUntil = 0.0;
            DisplayManager.NotifyActivity(currentTime);
            MaybeEmitStatusSnapshot(currentTime, force: true);
            return true;
        }
    }

    public bool DismissSleepTrainerWakeOk(double? now = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            if (IsBedtime(currentTime))
                return false;

            var localNow = FromUnixSeconds(currentTime);
            var scheduled = SleepTrainerScheduler.EvaluatePhase(ConfigManager.GetConfig().SleepTrainer, localNow);
            if (scheduled != SleepPhase.WakeOk)
                return false;

            _dismissedWakeWindowDate = DateOnly.FromDateTime(localNow);
            DisplayManager.NotifyActivity(currentTime);
            MaybeEmitStatusSnapshot(currentTime, force: true);
            return true;
        }
    }

    private SleepPhase GetSleepTrainerPhaseLocked(double currentTime)
    {
        if (_sleepTrainerPreviewPhase != SleepPhase.Off && currentTime < _sleepTrainerPreviewUntil)
        {
            return _sleepTrainerPreviewPhase;
        }

        var localNow = FromUnixSeconds(currentTime);
        var scheduled = SleepTrainerScheduler.EvaluatePhase(ConfigManager.GetConfig().SleepTrainer, localNow);
        if (scheduled == SleepPhase.WakeOk &&
            !IsBedtime(currentTime) &&
            _dismissedWakeWindowDate == DateOnly.FromDateTime(localNow))
        {
            return SleepPhase.Off;
        }

        return scheduled;
    }

    public int SetSleepTimer(int minutes, bool extend = false, double? now = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            var cfg = ConfigManager.GetConfig();
            var fadeSeconds = cfg.Playback.SleepTimerFadeOutSeconds;
            if (extend)
                SleepTimerService.Extend(minutes, fadeSeconds, currentTime);
            else
                SleepTimerService.Start(minutes, fadeSeconds, currentTime);

            var tick = SleepTimerService.Tick(VolumeVal, currentTime);
            if (!tick.IsFading)
            {
                _lastSleepFadeVirtualVolume = null;
                if (_announcement is null && _activeAlarm is null)
                {
                    _appliedHardwareLimit = cfg.Volume.MaxHardwareLimit;
                    ActivePlaybackBackend.SetVirtualVolume(VolumeVal, _appliedHardwareLimit);
                }
            }

            MaybeEmitStatusSnapshot(currentTime, force: true);
            return SleepTimerService.GetRemainingWholeSeconds(currentTime);
        }
    }

    public bool CancelSleepTimer(double? now = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            var cancelled = SleepTimerService.Cancel(out var wasFading);
            _lastSleepFadeVirtualVolume = null;
            if (wasFading && _announcement is null && _activeAlarm is null)
            {
                _appliedHardwareLimit = ConfigManager.GetConfig().Volume.MaxHardwareLimit;
                ActivePlaybackBackend.SetVirtualVolume(VolumeVal, _appliedHardwareLimit);
            }

            if (cancelled)
                MaybeEmitStatusSnapshot(currentTime, force: true);

            return cancelled;
        }
    }

    public int GetSleepTimerRemainingSeconds(double? now = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
            return SleepTimerService.GetRemainingWholeSeconds(currentTime);
    }

    public AnnouncementStatusDto GetAnnouncementStatus()
    {
        lock (_lock)
        {
            if (_announcement is null)
                return new AnnouncementStatusDto { Active = false };
            return new AnnouncementStatusDto
            {
                Active = true,
                Text = _announcement.Text,
                Icon = _announcement.Icon,
                Phase = _announcement.Phase
            };
        }
    }

    public ActiveAlarmSnapshot GetAlarmStatus(double? now = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        var nowDt = FromUnixSeconds(currentTime);
        lock (_lock)
        {
            var nextAlarm = AlarmManager.GetNextAlarmInfo(nowDt);
            if (_activeAlarm is null)
                return new ActiveAlarmSnapshot { State = "idle", NextAlarm = nextAlarm };

            return new ActiveAlarmSnapshot
            {
                State = _activeAlarm.State,
                ActiveAlarmId = _activeAlarm.Alarm.Id,
                Label = _activeAlarm.Alarm.Label,
                Time = _activeAlarm.Alarm.Time,
                Sound = _activeAlarm.Alarm.Sound,
                SnoozeCount = _activeAlarm.SnoozeCount,
                MaxSnoozeCount = _activeAlarm.Alarm.MaxSnoozeCount,
                SnoozeMinutes = _activeAlarm.Alarm.SnoozeMinutes,
                SnoozeUntil = _activeAlarm.SnoozeUntil.HasValue
                    ? FromUnixSeconds(_activeAlarm.SnoozeUntil.Value).ToString("HH:mm", CultureInfo.InvariantCulture)
                    : null,
                UsingChimeFallback = _activeAlarm.UsingChimeFallback,
                NextAlarm = nextAlarm
            };
        }
    }

    public AnnouncementStatusDto TriggerAnnouncement(
        string text,
        string icon = "📢",
        IReadOnlyList<string>? audioFiles = null,
        bool resumePlayback = true,
        IReadOnlyList<string>? cleanupPaths = null,
        double? now = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            var cfg = ConfigManager.GetConfig();
            if (!cfg.Announcement.Enabled)
                throw new UnauthorizedAccessException("Durchsagen sind in den Einstellungen deaktiviert.");

            var cleanText = (text ?? string.Empty).Trim();
            if (cleanText.Length > 200) cleanText = cleanText[..200];
            if (string.IsNullOrEmpty(cleanText))
                throw new ArgumentException("Durchsage-Text darf nicht leer sein.");
            var cleanIcon = string.IsNullOrWhiteSpace(icon) ? "📢" : icon.Trim();

            double prevVol;
            bool wasPlaying, wasRadio, wasSpotify;
            string? savedTagId;
            int savedTrackIdx, savedRadioIdx;
            double savedPos;

            if (_announcement is not null)
            {
                var prev = _announcement;
                prevVol = prev.PreviousVirtualVolume;
                wasPlaying = prev.WasPlaying;
                wasRadio = prev.WasRadio;
                wasSpotify = prev.WasSpotify;
                savedTagId = prev.SavedTagId;
                savedTrackIdx = prev.SavedTrackIndex;
                savedPos = prev.SavedTimePos;
                savedRadioIdx = prev.SavedRadioStationIndex;
                PlaybackBackend.Stop();
                CleanupAnnouncementFiles(prev.CleanupPaths);
            }
            else
            {
                prevVol = VolumeVal;
                wasPlaying = IsPlaying;
                wasRadio = CurrentAlbum is { IsRadio: true };
                wasSpotify = CurrentAlbum is { IsSpotify: true };
                savedTagId = CurrentTag;
                savedRadioIdx = RadioStationIndex;
                if (CurrentAlbum is not null && IsPlaying)
                    PauseAndSavePosition(currentTime);
                savedTrackIdx = SavedTrackIndex;
                savedPos = SavedTimePos;
            }

            DisplayManager.NotifyActivity(currentTime);
            var boosted = Math.Max(prevVol, cfg.Announcement.MinVolume);
            _appliedHardwareLimit = cfg.Volume.MaxHardwareLimit;
            PlaybackBackend.SetVirtualVolume(boosted, _appliedHardwareLimit);

            var cleanFiles = (audioFiles ?? []).Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => f.Trim()).ToList();
            string phase;
            double audioFinishedAt;
            if (cleanFiles.Count > 0)
            {
                PlaybackBackend.LoadAlbumFiles(cleanFiles, 0, 0.0);
                phase = "playing";
                audioFinishedAt = 0.0;
            }
            else
            {
                phase = "holding";
                audioFinishedAt = currentTime;
            }

            _announcementLastPoll = 0.0;
            _announcement = new ActiveAnnouncement
            {
                Text = cleanText,
                Icon = cleanIcon,
                Phase = phase,
                ResumePlayback = resumePlayback,
                StartedAt = currentTime,
                AudioFinishedAt = audioFinishedAt,
                HoldSeconds = cfg.Announcement.DisplayHoldSeconds,
                CleanupPaths = [.. (cleanupPaths ?? [])],
                PreviousVirtualVolume = prevVol,
                WasPlaying = wasPlaying,
                WasRadio = wasRadio,
                WasSpotify = wasSpotify,
                SavedTagId = savedTagId,
                SavedTrackIndex = savedTrackIdx,
                SavedTimePos = savedPos,
                SavedRadioStationIndex = savedRadioIdx
            };

            MaybeEmitStatusSnapshot(currentTime);
            return GetAnnouncementStatus();
        }
    }

    public bool DismissAnnouncement(double? now = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            if (_announcement is null) return false;
            DisplayManager.NotifyActivity(currentTime);
            FinishAnnouncement(currentTime, stopAudio: true);
            MaybeEmitStatusSnapshot(currentTime);
            return true;
        }
    }

    public ActiveAlarmSnapshot TriggerAlarmTest(string alarmId, double? now = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            var alarm = AlarmManager.GetAlarm(alarmId)
                ?? throw new KeyNotFoundException($"Wecker '{alarmId}' nicht gefunden.");

            if (_announcement is not null)
            {
                CleanupAnnouncementFiles(_announcement.CleanupPaths);
                var prevVol = _announcement.PreviousVirtualVolume;
                _announcement = null;
                PlaybackBackend.Stop();
                StartAlarm(alarm, currentTime, isTest: true, overridePreviousVolume: prevVol);
            }
            else
            {
                StartAlarm(alarm, currentTime, isTest: true);
            }

            return GetAlarmStatus(currentTime);
        }
    }

    public bool SnoozeAlarm(double? now = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            if (_activeAlarm is null || _activeAlarm.State != "ringing") return false;
            if (_activeAlarm.SnoozeCount >= _activeAlarm.Alarm.MaxSnoozeCount) return false;

            DisplayManager.NotifyActivity(currentTime);
            PlaybackBackend.ClearLoop();
            PlaybackBackend.Stop();
            _appliedHardwareLimit = ConfigManager.GetConfig().Volume.MaxHardwareLimit;
            PlaybackBackend.SetVirtualVolume(_activeAlarm.PreviousVirtualVolume, _appliedHardwareLimit);

            _activeAlarm.State = "snoozed";
            _activeAlarm.SnoozeCount += 1;
            _activeAlarm.SnoozeUntil = currentTime + _activeAlarm.Alarm.SnoozeMinutes * 60.0;
            MaybeEmitStatusSnapshot(currentTime);
            return true;
        }
    }

    public bool DismissAlarm(double? now = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            if (_activeAlarm is null) return false;
            var active = _activeAlarm;
            _activeAlarm = null;
            DisplayManager.NotifyActivity(currentTime);
            PlaybackBackend.ClearLoop();
            PlaybackBackend.Stop();

            _appliedHardwareLimit = ConfigManager.GetConfig().Volume.MaxHardwareLimit;
            VolumeVal = active.PreviousVirtualVolume;
            PlaybackBackend.SetVirtualVolume(VolumeVal, _appliedHardwareLimit);
            MaybeEmitStatusSnapshot(currentTime);
            return true;
        }
    }

    public double GetGraceRemainingSeconds(double? now = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            if (TagPresent || CurrentAlbum is null || TagRemovedTime <= 0.0)
                return 0.0;
            var grace = Math.Max(0, ConfigManager.GetConfig().Playback.GracePeriodSeconds);
            return Math.Max(0.0, grace - (currentTime - TagRemovedTime));
        }
    }

    public void OnTagPlaced(string tagId, double? now = null)
    {
        var normalizedId = (tagId ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(normalizedId)) return;

        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            if (!IsTilesEnabled) return;

            if (_announcement is not null)
            {
                DisplayManager.NotifyActivity(currentTime);
                if (normalizedId == _announcement.SavedTagId)
                {
                    TagPresent = true;
                    TagRemovedTime = 0.0;
                }
                return;
            }

            if (_activeAlarm is not null)
            {
                DisplayManager.NotifyActivity(currentTime);
                if (normalizedId == CurrentTag)
                {
                    TagPresent = true;
                    TagRemovedTime = 0.0;
                }
                return;
            }

            var gracePeriod = (double)ConfigManager.GetConfig().Playback.GracePeriodSeconds;
            var wasRemovedPastGrace = (!TagPresent && TagRemovedTime > 0.0 && (currentTime - TagRemovedTime) >= gracePeriod)
                                      || _graceExpiredCommitted;

            DisplayManager.NotifyActivity(currentTime);
            TagPresent = true;
            TagRemovedTime = 0.0;
            ErrorMessage = null;
            _graceExpiredCommitted = false;

            if (IsBedtime(currentTime))
            {
                if (IsPlaying) PauseAndSavePosition(currentTime);
                StatisticsManager.EndAlbumSession(currentTime, SavedTimePos, Duration);
                return;
            }

            if (normalizedId != CurrentTag)
            {
                var library = LibraryScanner.Scan();
                if (library.TryGetValue(normalizedId, out var album))
                {
                    StartAlbumLocked(album, normalizedId, isBrowsePlayback: false, currentTime);
                }
                else
                {
                    StopCurrentAlbumForTransitionLocked(currentTime);
                    if (CurrentAlbum is not null) PlaybackBackend.Stop();
                    ResetRadioState();
                    IsBrowsePlayback = false;
                    CurrentTag = null;
                    CurrentAlbum = null;
                    IsPlaying = false;
                    UnknownTagDisplay = normalizedId;
                    LastUnknownTag = normalizedId;
                    var scannedAt = FromUnixSeconds(currentTime).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
                    EmitCloudEvent(DeviceActions.UnknownTagScanned, new { tag_id = normalizedId, scanned_at = scannedAt });
                }
            }
            else
            {
                // Suppress auto-resume if playback was paused by sleep timer expiry while the tile remained present.
                if (string.Equals(_sleepTimerPausedTagId, normalizedId, StringComparison.Ordinal))
                {
                    MaybeEmitStatusSnapshot(currentTime);
                    return;
                }

                if (wasRemovedPastGrace)
                    StatisticsManager.EndAlbumSession(currentTime, SavedTimePos, Duration);

                if (CurrentAlbum is { IsRadio: true })
                {
                    if (!ConfigManager.GetConfig().Radio.Enabled)
                    {
                        IsPlaying = false;
                        RadioState = "error";
                        ErrorMessage = Translations["Error.RadioDisabled"];
                        return;
                    }
                    if (!IsPlaying)
                    {
                        StartRadioStation(RadioStationIndex, currentTime, resetRetries: true);
                        StatisticsManager.OnPlaybackResumed(CurrentAlbum, RadioStationIndex, 0.0, currentTime);
                    }
                }
                else if (CurrentAlbum is { IsSpotify: true })
                {
                    var cfg = ConfigManager.GetConfig();
                    if (!cfg.Spotify.Enabled)
                    {
                        IsPlaying = false;
                        ErrorMessage = Translations["Error.SpotifyDisabled"];
                        return;
                    }
                    if (SpotifyBackend is null || !SpotifyBackend.IsLinked)
                    {
                        IsPlaying = false;
                        ErrorMessage = Translations["Error.SpotifyNotLinked"];
                        return;
                    }
                    if (!IsPlaying)
                    {
                        PlaybackBackend.Stop();
                        _appliedHardwareLimit = cfg.Volume.MaxHardwareLimit;
                        SpotifyBackend.SetVirtualVolume(VolumeVal, _appliedHardwareLimit);
                        if (string.Equals(SpotifyBackend.GetMediaPath(), CurrentAlbum.SpotifyUri, StringComparison.Ordinal))
                        {
                            SpotifyBackend.Play();
                        }
                        else if (!SpotifyBackend.LoadSpotifyContext(CurrentAlbum.SpotifyUri ?? string.Empty))
                        {
                            IsPlaying = false;
                            ErrorMessage = SpotifyBackend.LastErrorMessage ?? Translations["Error.SpotifyOffline"];
                            return;
                        }
                        IsPlaying = true;
                        StatisticsManager.OnPlaybackResumed(CurrentAlbum, 0, SavedTimePos, currentTime);
                    }
                }
                else if (CurrentAlbum is not null && !IsPlaying)
                {
                    if (wasRemovedPastGrace && CurrentAlbum.Audiobook && CurrentAlbum.Files.Count > 0)
                    {
                        var rewound = Math.Max(0.0, SavedTimePos - AudiobookResumeRewindSeconds);
                        SavedTimePos = rewound;
                        TimePos = rewound;
                        _lastPollTime = 0.0;
                        PlaybackBackend.LoadAlbumFiles(CurrentAlbum.Files, SavedTrackIndex, rewound);
                    }
                    else
                    {
                        PlaybackBackend.Play();
                    }
                    IsPlaying = true;
                    if (CurrentAlbum.Audiobook) _lastAudiobookSaveTime = currentTime;
                    StatisticsManager.OnPlaybackResumed(CurrentAlbum, SavedTrackIndex, SavedTimePos, currentTime);
                }
            }

            MaybeEmitStatusSnapshot(currentTime);
        }
    }

    public bool StartItem(Album album, double? now = null)
    {
        if (album is null) return false;
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            if (_announcement is not null || _activeAlarm is not null || IsBedtime(currentTime))
                return false;

            DisplayManager.NotifyActivity(currentTime);
            ErrorMessage = null;
            UnknownTagDisplay = null;
            TagRemovedTime = 0.0;
            _graceExpiredCommitted = false;

            var tagId = string.IsNullOrWhiteSpace(album.TagId) ? null : album.TagId.Trim();
            var started = StartAlbumLocked(album, tagId, isBrowsePlayback: true, currentTime);
            MaybeEmitStatusSnapshot(currentTime, force: true);
            return started;
        }
    }

    public void StopAndReturnToBrowser(double? now = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            DisplayManager.NotifyActivity(currentTime);
            StopCurrentAlbumAndResetLocked(currentTime);
            MaybeEmitStatusSnapshot(currentTime, force: true);
        }
    }

    public void DismissError(double? now = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            DisplayManager.NotifyActivity(currentTime);
            ErrorMessage = null;
            if (!IsPlaying && !TagPresent)
                StopCurrentAlbumAndResetLocked(currentTime);
            MaybeEmitStatusSnapshot(currentTime, force: true);
        }
    }

    public void OnTagRemoved(string tagId = "", double? now = null)
    {
        _ = tagId;
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            if (!IsTilesEnabled) return;
            DisplayManager.NotifyActivity(currentTime);
            TagPresent = false;
            TagRemovedTime = currentTime;
            _graceExpiredCommitted = false;
            _sleepTimerPausedTagId = null;
            if (ErrorMessage == Translations["Error.RadioDisabled"])
                ErrorMessage = null;

            if (_announcement is not null || _activeAlarm is not null)
                return;

            PauseAndSavePosition(currentTime);
            MaybeEmitStatusSnapshot(currentTime);
        }
    }

    public double GetTimeSinceRemoval(double? now = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            return !TagPresent && TagRemovedTime > 0.0 ? Math.Max(0.0, currentTime - TagRemovedTime) : 0.0;
        }
    }

    public bool ShouldShowPlayer(double? now = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        var gracePeriod = ConfigManager.GetConfig().Playback.GracePeriodSeconds;
        lock (_lock)
        {
            if (CurrentAlbum is null) return false;
            if (IsBrowsePlayback) return true;
            return TagPresent || GetTimeSinceRemoval(currentTime) < gracePeriod;
        }
    }

    public void SetPairingState(PairingState? pairingState)
    {
        lock (_lock)
        {
            var entering = PairingState is null && pairingState is not null;
            PairingState = pairingState;
            if (entering)
            {
                DisplayManager.Wake();
                if (IsPlaying)
                {
                    PlaybackBackend.Stop();
                    IsPlaying = false;
                }
            }
        }
    }

    public ScreenMode GetScreenMode(double? now = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            if (PairingState is not null) return ScreenMode.Pairing;
            if (!string.IsNullOrEmpty(ErrorMessage)) return ScreenMode.Error;
            if (_sleepTrainerPreviewPhase != SleepPhase.Off && currentTime < _sleepTrainerPreviewUntil)
                return ScreenMode.SleepTrainer;
            if (IsBedtime(currentTime))
                return GetSleepTrainerPhaseLocked(currentTime) != SleepPhase.Off
                    ? ScreenMode.SleepTrainer
                    : ScreenMode.Bedtime;
            if (ShouldShowPlayer(currentTime))
                return (TagPresent || IsBrowsePlayback) ? ScreenMode.Playing : ScreenMode.TagRemovedGrace;
            if (!string.IsNullOrEmpty(UnknownTagDisplay) && IsTilesEnabled) return ScreenMode.UnknownTag;
            if (GetSleepTrainerPhaseLocked(currentTime) != SleepPhase.Off) return ScreenMode.SleepTrainer;
            return IsTilesEnabled ? ScreenMode.Idle : ScreenMode.LibraryBrowser;
        }
    }

    public void Update(double? now = null, bool isScrubbing = false)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            if (_sleepTrainerPreviewPhase != SleepPhase.Off && currentTime >= _sleepTrainerPreviewUntil)
            {
                _sleepTrainerPreviewPhase = SleepPhase.Off;
                _sleepTrainerPreviewUntil = 0.0;
            }

            var cfg = ConfigManager.GetConfig();
            SpotifyBackend?.Tick(currentTime);
            var keepDisplayAwakeForTrainer = GetSleepTrainerPhaseLocked(currentTime) != SleepPhase.Off;
            if (cfg.Volume.MaxHardwareLimit != _appliedHardwareLimit)
            {
                _appliedHardwareLimit = cfg.Volume.MaxHardwareLimit;
                if (_announcement is not null)
                {
                    var boosted = Math.Max(_announcement.PreviousVirtualVolume, cfg.Announcement.MinVolume);
                    PlaybackBackend.SetVirtualVolume(boosted, _appliedHardwareLimit);
                }
                else if (_activeAlarm is { State: "ringing" })
                {
                    PlaybackBackend.SetVirtualVolume(_activeAlarm.LastFadeVolume, _appliedHardwareLimit);
                }
                else if (SleepTimerService.IsFading && IsPlaying && _lastSleepFadeVirtualVolume.HasValue)
                {
                    ActivePlaybackBackend.SetVirtualVolume(_lastSleepFadeVirtualVolume.Value, _appliedHardwareLimit);
                }
                else
                {
                    ActivePlaybackBackend.SetVirtualVolume(VolumeVal, _appliedHardwareLimit);
                }
            }

            var secNow = (long)currentTime;
            if (secNow != _lastAlarmCheckSecond)
            {
                _lastAlarmCheckSecond = secNow;
                if (_activeAlarm is null && _pendingAlarm is null)
                {
                    var due = AlarmManager.GetDueAlarm(FromUnixSeconds(currentTime));
                    if (due is not null && (due.BypassBedtime || !IsBedtime(currentTime)))
                    {
                        if (_announcement is not null) _pendingAlarm = due;
                        else StartAlarm(due, currentTime, isTest: false);
                    }
                }
            }

            if (_announcement is not null)
            {
                UpdateSleepTimer(currentTime, audioOwnedByOverride: true);
                var ann = _announcement;
                DisplayManager.Update(isActivePlayback: true, currentTime);
                if (ann.Phase == "playing")
                {
                    if (_announcementLastPoll == 0.0 || (currentTime - _announcementLastPoll) >= 0.2)
                    {
                        _announcementLastPoll = currentTime;
                        var st = PlaybackBackend.PollStatus(0.0);
                        if (st.EofReached || st.IdleActive || (currentTime - ann.StartedAt) > 120.0)
                        {
                            ann.Phase = "holding";
                            ann.AudioFinishedAt = currentTime;
                        }
                    }
                }
                if (ann.Phase == "holding" && (currentTime - ann.AudioFinishedAt) >= ann.HoldSeconds)
                    FinishAnnouncement(currentTime, stopAudio: true);

                MaybeEmitStatusSnapshot(currentTime);
                return;
            }

            if (_activeAlarm is not null)
            {
                UpdateActiveAlarm(currentTime);
                UpdateSleepTimer(currentTime, audioOwnedByOverride: true);
                MaybeEmitStatusSnapshot(currentTime);
                return;
            }

            if (IsBedtime(currentTime))
            {
                UpdateSleepTimer(currentTime, audioOwnedByOverride: true);
                if (IsPlaying) PauseAndSavePosition(currentTime);
                StatisticsManager.EndAlbumSession(currentTime, SavedTimePos, Duration);
                DisplayManager.Update(isActivePlayback: keepDisplayAwakeForTrainer, currentTime);
                MaybeEmitStatusSnapshot(currentTime);
                return;
            }

            UpdateSleepTimer(currentTime, audioOwnedByOverride: false);

            if (!TagPresent && CurrentAlbum is not null && !_graceExpiredCommitted)
            {
                if (GetTimeSinceRemoval(currentTime) >= cfg.Playback.GracePeriodSeconds)
                {
                    _graceExpiredCommitted = true;
                    StatisticsManager.EndAlbumSession(currentTime, SavedTimePos, Duration);
                }
            }

            DisplayManager.Update(isActivePlayback: IsPlaying || keepDisplayAwakeForTrainer, currentTime);

            var isRadio = CurrentAlbum is { IsRadio: true };
            if (isRadio && !cfg.Radio.Enabled)
            {
                if (IsPlaying) PauseAndSavePosition(currentTime);
                RadioState = "error";
                ErrorMessage = Translations["Error.RadioDisabled"];
                DisplayManager.Update(isActivePlayback: false, currentTime);
                return;
            }

            if (isRadio && (TagPresent || IsBrowsePlayback) && IsPlaying && _radioNextReconnectTime > 0.0 && currentTime >= _radioNextReconnectTime)
            {
                var station = GetCurrentRadioStation();
                _radioNextReconnectTime = 0.0;
                if (station is not null)
                {
                    RadioState = "connecting";
                    _radioConnectStartedAt = currentTime;
                    PlaybackBackend.LoadStream(station.StreamUrl, cfg.Radio.ConnectTimeoutSeconds);
                }
            }

            var isSpotify = CurrentAlbum is { IsSpotify: true };
            if (isSpotify && !cfg.Spotify.Enabled)
            {
                if (IsPlaying) PauseAndSavePosition(currentTime);
                SpotifyBackend?.Stop();
                ErrorMessage = Translations["Error.SpotifyDisabled"];
                DisplayManager.Update(isActivePlayback: false, currentTime);
                MaybeEmitStatusSnapshot(currentTime);
                return;
            }

            if (!ShouldShowPlayer(currentTime))
            {
                MaybeEmitStatusSnapshot(currentTime);
                return;
            }
            if (currentTime - _lastPollTime <= StatusPollIntervalSeconds)
                return;

            _lastPollTime = currentTime;
            var status = ActivePlaybackBackend.PollStatus(SavedTimePos);

            if (isRadio && CurrentAlbum is not null)
            {
                UpdateRadioPolling(status, cfg, currentTime);
                return;
            }

            if (!isScrubbing)
            {
                TimePos = status.TimePos;
                var resolvedIdx = isSpotify ? 0 : ResolveTrackIndex(CurrentAlbum, status.PlaylistPos, status.MediaPath);
                if (IsPlaying)
                {
                    var prevTrack = SavedTrackIndex;
                    SavedTimePos = Math.Max(0.0, status.TimePos);
                    SavedTrackIndex = resolvedIdx;
                    if (CurrentAlbum is { Audiobook: true } &&
                        (SavedTrackIndex != prevTrack || (currentTime - _lastAudiobookSaveTime) >= AudiobookAutosaveIntervalSeconds))
                    {
                        PersistAudiobookProgress(currentTime);
                    }
                }
                StatisticsManager.OnPlaybackUpdate(currentTime, status.TimePos, status.Duration, resolvedIdx, IsPlaying, status.Paused);
            }
            Duration = status.Duration;
            TrackTitle = !string.IsNullOrEmpty(status.MediaTitle)
                ? status.MediaTitle
                : (isSpotify ? (CurrentAlbum?.Titel ?? "Spotify") : "Titel lädt...");
            TrackArtist = !string.IsNullOrEmpty(status.Artist) ? status.Artist : (CurrentAlbum?.Interpret ?? string.Empty);
            TrackAlbum = !string.IsNullOrEmpty(status.Album) ? status.Album : (CurrentAlbum?.Titel ?? string.Empty);
            MaybeEmitStatusSnapshot(currentTime);
        }
    }

    public void RetryRadioStream(double? now = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            if ((!TagPresent && !IsBrowsePlayback) || CurrentAlbum is not { IsRadio: true } || IsBedtime(currentTime)) return;
            if (!ConfigManager.GetConfig().Radio.Enabled)
            {
                ErrorMessage = Translations["Error.RadioDisabled"];
                return;
            }
            _sleepTimerPausedTagId = null;
            StartRadioStation(RadioStationIndex, currentTime, resetRetries: true);
            StatisticsManager.OnPlaybackResumed(CurrentAlbum, RadioStationIndex, 0.0, currentTime);
        }
    }

    public void TogglePlayPause(double? now = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            if (ControlsLocked(currentTime)) return;
            if (CurrentAlbum is { IsRadio: true })
            {
                if (IsPlaying)
                {
                    PlaybackBackend.Stop();
                    IsPlaying = false;
                    RadioState = "paused";
                    _radioNextReconnectTime = 0.0;
                    StatisticsManager.OnPlaybackPaused(currentTime, TimePos, 0.0);
                }
                else
                {
                    if (!ConfigManager.GetConfig().Radio.Enabled)
                    {
                        ErrorMessage = Translations["Error.RadioDisabled"];
                        return;
                    }
                    _sleepTimerPausedTagId = null;
                    if (!SleepTimerService.IsFading)
                    {
                        _appliedHardwareLimit = ConfigManager.GetConfig().Volume.MaxHardwareLimit;
                        PlaybackBackend.SetVirtualVolume(VolumeVal, _appliedHardwareLimit);
                    }
                    StartRadioStation(RadioStationIndex, currentTime, resetRetries: true);
                    StatisticsManager.OnPlaybackResumed(CurrentAlbum, RadioStationIndex, 0.0, currentTime);
                }
                return;
            }

            if (CurrentAlbum is { IsSpotify: true })
            {
                if (IsPlaying)
                {
                    SpotifyBackend?.Pause();
                    IsPlaying = false;
                    StatisticsManager.OnPlaybackPaused(currentTime, TimePos, Duration);
                }
                else
                {
                    var cfg = ConfigManager.GetConfig();
                    if (!cfg.Spotify.Enabled)
                    {
                        ErrorMessage = Translations["Error.SpotifyDisabled"];
                        return;
                    }
                    if (SpotifyBackend is null || !SpotifyBackend.IsLinked)
                    {
                        ErrorMessage = Translations["Error.SpotifyNotLinked"];
                        return;
                    }
                    _sleepTimerPausedTagId = null;
                    PlaybackBackend.Stop();
                    if (!SleepTimerService.IsFading)
                    {
                        _appliedHardwareLimit = cfg.Volume.MaxHardwareLimit;
                        SpotifyBackend.SetVirtualVolume(VolumeVal, _appliedHardwareLimit);
                    }
                    if (string.Equals(SpotifyBackend.GetMediaPath(), CurrentAlbum.SpotifyUri, StringComparison.Ordinal))
                    {
                        SpotifyBackend.Play();
                    }
                    else if (!SpotifyBackend.LoadSpotifyContext(CurrentAlbum.SpotifyUri ?? string.Empty))
                    {
                        ErrorMessage = SpotifyBackend.LastErrorMessage ?? Translations["Error.SpotifyOffline"];
                        return;
                    }
                    IsPlaying = true;
                    StatisticsManager.OnPlaybackResumed(CurrentAlbum, 0, SavedTimePos, currentTime);
                }
                return;
            }

            if (IsPlaying)
            {
                if (CurrentAlbum is { Audiobook: true })
                {
                    PauseAndSavePosition(currentTime);
                }
                else
                {
                    PlaybackBackend.Pause();
                    IsPlaying = false;
                    StatisticsManager.OnPlaybackPaused(currentTime, TimePos, Duration);
                }
            }
            else
            {
                _sleepTimerPausedTagId = null;
                if (!SleepTimerService.IsFading)
                {
                    _appliedHardwareLimit = ConfigManager.GetConfig().Volume.MaxHardwareLimit;
                    PlaybackBackend.SetVirtualVolume(VolumeVal, _appliedHardwareLimit);
                }
                PlaybackBackend.Play();
                IsPlaying = true;
                if (CurrentAlbum is not null)
                {
                    if (CurrentAlbum.Audiobook) _lastAudiobookSaveTime = currentTime;
                    StatisticsManager.OnPlaybackResumed(CurrentAlbum, SavedTrackIndex, SavedTimePos, currentTime);
                }
            }
        }
    }

    public void NextTrack(double? now = null) => SkipTrack(1, now);
    public void PrevTrack(double? now = null) => SkipTrack(-1, now);

    public bool SelectTrack(int index, double? now = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            DisplayManager.NotifyActivity(currentTime);
            if (ControlsLocked(currentTime) || !string.IsNullOrEmpty(ErrorMessage) || GetScreenMode(currentTime) != ScreenMode.Playing)
                return false;

            var album = CurrentAlbum!;
            _sleepTimerPausedTagId = null;
            if (album.IsRadio)
            {
                if (!ConfigManager.GetConfig().Radio.Enabled)
                {
                    ErrorMessage = Translations["Error.RadioDisabled"];
                    return false;
                }
                if (album.Stations.Count == 0) return false;

                var targetIdx = Math.Clamp(index, 0, album.Stations.Count - 1);
                if (targetIdx == RadioStationIndex && IsPlaying && RadioState is "live" or "connecting" or "buffering")
                    return true;

                if (targetIdx != RadioStationIndex)
                    StatisticsManager.OnTrackSkipped(targetIdx, currentTime, TimePos, 0.0, IsPlaying);
                else
                    StatisticsManager.OnPlaybackResumed(album, targetIdx, 0.0, currentTime);

                StartRadioStation(targetIdx, currentTime, resetRetries: true);
                return true;
            }

            if (album.Files.Count == 0) return false;
            var trackTarget = Math.Clamp(index, 0, album.Files.Count - 1);
            var wasPlaying = IsPlaying;
            var prevIdx = SavedTrackIndex;

            if (trackTarget != prevIdx)
                StatisticsManager.OnTrackSkipped(trackTarget, currentTime, TimePos, Duration, wasPlaying);

            var plCount = PlaybackBackend.GetPlaylistCount();
            if (PlaybackBackend.IsRunning && plCount.HasValue && plCount.Value != album.Files.Count)
                PlaybackBackend.LoadAlbumFiles(album.Files, trackTarget);
            else
                PlaybackBackend.SelectTrack(trackTarget, album.Files.Count);

            IsPlaying = true;
            SavedTrackIndex = trackTarget;
            SavedTimePos = 0.0;
            TimePos = 0.0;

            if (trackTarget < album.Tracks.Count)
            {
                var meta = album.Tracks[trackTarget];
                TrackTitle = meta.Title;
                if (meta.Duration > 0.0) Duration = meta.Duration;
            }

            if (!wasPlaying && trackTarget == prevIdx)
                StatisticsManager.OnPlaybackResumed(album, trackTarget, 0.0, currentTime);

            if (album.Audiobook) PersistAudiobookProgress(currentTime);
            _lastPollTime = 0.0;
            return true;
        }
    }

    public void Seek(double targetSeconds, double? now = null)
    {
        lock (_lock)
        {
            if (ControlsLocked(now) || IsRadioActive()) return;
            var clamped = Math.Max(0.0, targetSeconds);
            TimePos = clamped;
            SavedTimePos = clamped;
            ActivePlaybackBackend.SeekAbsolute(clamped);
            PersistAudiobookProgress(now);
            StatisticsManager.OnPositionChanged(TimePos, Duration, now, IsPlaying);
        }
    }

    public void SetScrubPreview(double targetSeconds, double? now = null)
    {
        lock (_lock)
        {
            if (ControlsLocked(now) || IsRadioActive()) return;
            TimePos = Math.Max(0.0, targetSeconds);
        }
    }

    public void VolumeUp(double? now = null) => AdjustVolume(5, now);
    public void VolumeDown(double? now = null) => AdjustVolume(-5, now);

    public DeviceStatusDto GetStatusSnapshot(double? now = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            var cfg = ConfigManager.GetConfig();
            var isRadio = CurrentAlbum is { IsRadio: true };
            var station = isRadio ? GetCurrentRadioStation() : null;
            var stationCount = isRadio
                ? (CurrentAlbum!.Stations.Count > 0 ? CurrentAlbum.Stations.Count : 1)
                : 0;
            var alarmStatus = GetAlarmStatus(currentTime);

            return new DeviceStatusDto
            {
                ScreenMode = GetScreenMode(currentTime) switch
                {
                    ScreenMode.Idle => "idle",
                    ScreenMode.LibraryBrowser => "library_browser",
                    ScreenMode.Playing => "playing",
                    ScreenMode.TagRemovedGrace => "tag_removed_grace",
                    ScreenMode.UnknownTag => "unknown_tag",
                    ScreenMode.Bedtime => "bedtime",
                    ScreenMode.SleepTrainer => "sleep_trainer",
                    ScreenMode.Pairing => "pairing",
                    ScreenMode.Error => "error",
                    _ => "idle"
                },
                IsPlaying = IsPlaying,
                IsBedtime = IsBedtime(currentTime),
                IsSleeping = DisplayManager.IsSleeping,
                TagPresent = TagPresent,
                CurrentTag = CurrentTag,
                LastUnknownTag = LastUnknownTag,
                ErrorMessage = ErrorMessage,
                CurrentAlbum = CurrentAlbum?.ToActiveStatusDto(),
                MediaType = CurrentAlbum?.MediaType ?? "album",
                IsLive = isRadio,
                RadioState = isRadio ? RadioState : null,
                RadioErrorMessage = isRadio ? RadioErrorMessage : null,
                StationName = station?.Name ?? string.Empty,
                StationIndex = isRadio ? RadioStationIndex : 0,
                StationCount = stationCount,
                TrackTitle = TrackTitle,
                TrackArtist = TrackArtist,
                TrackAlbum = TrackAlbum,
                TimePos = Math.Round(TimePos, 2),
                Duration = Math.Round(Duration, 2),
                TrackIndex = SavedTrackIndex,
                VirtualVolume = (int)Math.Round(VolumeVal),
                RealVolume = GetRealVolume(),
                MaxHardwareLimit = cfg.Volume.MaxHardwareLimit,
                SleepTimerRemainingSeconds = SleepTimerService.GetRemainingWholeSeconds(currentTime),
                SleepTrainerPhase = SleepTrainerScheduler.ToProtocolString(GetSleepTrainerPhaseLocked(currentTime)),
                SleepTrainerPreviewActive = _sleepTrainerPreviewPhase != SleepPhase.Off && currentTime < _sleepTrainerPreviewUntil,
                Spotify = GetSpotifyStatusLocked(currentTime),
                Announcement = GetAnnouncementStatus(),
                Alarm = new AlarmRuntimeStatusDto
                {
                    State = alarmStatus.State,
                    ActiveAlarmId = alarmStatus.ActiveAlarmId,
                    Label = alarmStatus.Label,
                    Time = alarmStatus.Time,
                    SnoozeCount = alarmStatus.SnoozeCount,
                    MaxSnoozeCount = alarmStatus.MaxSnoozeCount,
                    SnoozeUntil = alarmStatus.SnoozeUntil,
                    NextAlarm = alarmStatus.NextAlarm is null ? null : new NextAlarmStatusDto
                    {
                        Id = alarmStatus.NextAlarm.Id,
                        Label = alarmStatus.NextAlarm.Label,
                        Time = alarmStatus.NextAlarm.Time,
                        InSeconds = alarmStatus.NextAlarm.InSeconds
                    }
                }
            };
        }
    }

    public bool StartSpotifyLinking(int? timeoutSeconds = null, double? now = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            if (SpotifyBackend is null)
                return false;

            var cfg = ConfigManager.GetConfig();
            SpotifyBackend.ApplySpotifyConfig(cfg.Spotify, cfg.DeviceName);
            var started = SpotifyBackend.StartLinking(timeoutSeconds, currentTime);
            DisplayManager.NotifyActivity(currentTime);
            MaybeEmitStatusSnapshot(currentTime, force: true);
            return started;
        }
    }

    public void CancelSpotifyLinking(double? now = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            SpotifyBackend?.CancelLinking();
            DisplayManager.NotifyActivity(currentTime);
            MaybeEmitStatusSnapshot(currentTime, force: true);
        }
    }

    public void DisconnectSpotify(double? now = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            if (CurrentAlbum is { IsSpotify: true })
                StopCurrentAlbumAndResetLocked(currentTime);

            SpotifyBackend?.Disconnect();
            DisplayManager.NotifyActivity(currentTime);
            MaybeEmitStatusSnapshot(currentTime, force: true);
        }
    }

    public SpotifyRuntimeStatusDto GetSpotifyStatus(double? now = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            return GetSpotifyStatusLocked(currentTime);
        }
    }

    private SpotifyRuntimeStatusDto GetSpotifyStatusLocked(double currentTime)
    {
        var cfg = ConfigManager.GetConfig().Spotify;
        if (SpotifyBackend is null)
        {
            return new SpotifyRuntimeStatusDto
            {
                Enabled = cfg.Enabled,
                BinaryInstalled = false,
                LinkState = "unlinked"
            };
        }

        var status = SpotifyBackend.GetRuntimeStatus(currentTime);
        status.Enabled = cfg.Enabled;
        return status;
    }

    public void ApplyConfigChanges(double? explicitVirtualVolume = null)
    {
        lock (_lock)
        {
            _dismissedWakeWindowDate = null;
            var cfg = ConfigManager.GetConfig();
            if (explicitVirtualVolume.HasValue)
                VolumeVal = Math.Clamp(explicitVirtualVolume.Value, 0.0, 100.0);

            var currentTime = NowUnixSeconds();
            if (cfg.Ui.TilesEnabled)
            {
                if (IsBrowsePlayback)
                    StopCurrentAlbumAndResetLocked(currentTime);
            }
            else
            {
                UnknownTagDisplay = null;
                if (CurrentAlbum is not null && TagPresent)
                    IsBrowsePlayback = true;
            }

            if (!cfg.Spotify.Enabled && CurrentAlbum is { IsSpotify: true })
                StopCurrentAlbumAndResetLocked(currentTime);

            var radioPlaying = IsRadioActive() && IsPlaying && !IsAnnouncementActive() && !IsAlarmActive();
            PlaybackBackend.ApplyNormalizationConfig(cfg.AudioNormalization, isRadioActive: radioPlaying);
            _appliedHardwareLimit = cfg.Volume.MaxHardwareLimit;
            if (SpotifyBackend is not null)
            {
                SpotifyBackend.MaxHardwareLimit = _appliedHardwareLimit;
                SpotifyBackend.ApplySpotifyConfig(cfg.Spotify, cfg.DeviceName);
            }

            var targetVol = SleepTimerService.IsFading && IsPlaying && _lastSleepFadeVirtualVolume.HasValue && !explicitVirtualVolume.HasValue
                ? _lastSleepFadeVirtualVolume.Value
                : VolumeVal;
            ActivePlaybackBackend.SetVirtualVolume(targetVol, _appliedHardwareLimit);
            MaybeEmitStatusSnapshot(currentTime);
        }
    }

    public void OnLibraryRescanned(double? now = null)
    {
        lock (_lock)
        {
            if (string.IsNullOrEmpty(UnknownTagDisplay)) return;
            var albums = LibraryScanner.GetAllAlbums();
            if (albums.ContainsKey(UnknownTagDisplay))
            {
                if (TagPresent) OnTagPlaced(UnknownTagDisplay, now);
                else UnknownTagDisplay = null;
            }
        }
    }

    public void ResetAlbumProgress(string albumPath, double? now = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        var targetNorm = Path.GetFullPath(albumPath);
        lock (_lock)
        {
            if (CurrentAlbum is not null &&
                string.Equals(Path.GetFullPath(CurrentAlbum.Path), targetNorm, StringComparison.OrdinalIgnoreCase) &&
                !CurrentAlbum.IsRadio)
            {
                CurrentAlbum.SavedTrackIndex = 0;
                CurrentAlbum.SavedTimePos = 0.0;
                SavedTrackIndex = 0;
                SavedTimePos = 0.0;
                TimePos = 0.0;
                if (IsPlaying && CurrentAlbum.Files.Count > 0)
                {
                    PlaybackBackend.LoadAlbumFiles(CurrentAlbum.Files, 0, 0.0);
                    _lastPollTime = 0.0;
                    StatisticsManager.OnPlaybackResumed(CurrentAlbum, 0, 0.0, currentTime);
                }

                EmitCloudEvent(DeviceActions.ProgressUpdated, new
                {
                    album_id = CurrentAlbum.AlbumId,
                    tag_id = CurrentAlbum.TagId,
                    saved_track_index = 0,
                    saved_time_pos = 0.0
                });
            }
        }
    }

    public bool StopAlbumIfActive(string? albumId = null, string? albumPath = null, double? now = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        var cleanId = (albumId ?? string.Empty).Trim();
        var cleanPath = !string.IsNullOrEmpty(albumPath) ? Path.GetFullPath(albumPath) : string.Empty;

        lock (_lock)
        {
            if (CurrentAlbum is null) return false;
            var matchesId = !string.IsNullOrEmpty(cleanId) && CurrentAlbum.AlbumId == cleanId;
            var matchesPath = !string.IsNullOrEmpty(cleanPath) &&
                              string.Equals(Path.GetFullPath(CurrentAlbum.Path), cleanPath, StringComparison.OrdinalIgnoreCase);
            if (!matchesId && !matchesPath) return false;

            PlaybackBackend.Stop();
            SpotifyBackend?.Stop();
            IsPlaying = false;
            ResetRadioState();
            CurrentAlbum = null;
            CurrentTag = null;
            TrackTitle = string.Empty;
            TrackArtist = string.Empty;
            TrackAlbum = string.Empty;
            TimePos = 0.0;
            Duration = 0.0;
            SavedTrackIndex = 0;
            SavedTimePos = 0.0;
            MaybeEmitStatusSnapshot(currentTime);
            return true;
        }
    }

    public void Shutdown(double? now = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            if (_announcement is not null)
            {
                CleanupAnnouncementFiles(_announcement.CleanupPaths);
                _announcement = null;
                PlaybackBackend.Stop();
            }
            if (_activeAlarm is not null)
            {
                VolumeVal = _activeAlarm.PreviousVirtualVolume;
                _activeAlarm = null;
                PlaybackBackend.ClearLoop();
                PlaybackBackend.Stop();
            }
            if (CurrentAlbum is not null)
            {
                if (IsPlaying) PauseAndSavePosition(currentTime);
                else PersistAudiobookProgress(currentTime);
                StatisticsManager.EndAlbumSession(currentTime, SavedTimePos, Duration);
            }
            SpotifyBackend?.StopBackend();
            if (_ownsTranslations)
                Translations.Dispose();
        }
    }

    private void StopCurrentAlbumForTransitionLocked(double currentTime)
    {
        _sleepTimerPausedTagId = null;
        if (CurrentAlbum is null)
            return;

        if (CurrentAlbum.Audiobook)
        {
            if (IsPlaying) PauseAndSavePosition(currentTime);
            else PersistAudiobookProgress(currentTime);
        }
        else if (IsPlaying)
        {
            var posNow = ActivePlaybackBackend.GetTimePos();
            if (posNow.HasValue) SavedTimePos = Math.Max(0.0, posNow.Value);
        }
        StatisticsManager.EndAlbumSession(currentTime, SavedTimePos, Duration);
    }

    private void StopCurrentAlbumAndResetLocked(double currentTime)
    {
        if (CurrentAlbum is not null)
        {
            if (IsPlaying) PauseAndSavePosition(currentTime);
            else PersistAudiobookProgress(currentTime);
            StatisticsManager.EndAlbumSession(currentTime, SavedTimePos, Duration);
        }

        PlaybackBackend.Stop();
        SpotifyBackend?.Stop();
        IsPlaying = false;
        IsBrowsePlayback = false;
        _sleepTimerPausedTagId = null;
        _lastSleepFadeVirtualVolume = null;
        ResetRadioState();
        CurrentAlbum = null;
        CurrentTag = null;
        UnknownTagDisplay = null;
        ErrorMessage = null;
        TrackTitle = string.Empty;
        TrackArtist = string.Empty;
        TrackAlbum = string.Empty;
        TimePos = 0.0;
        Duration = 0.0;
        SavedTrackIndex = 0;
        SavedTimePos = 0.0;
    }

    private bool StartAlbumLocked(Album album, string? tagId, bool isBrowsePlayback, double currentTime)
    {
        StopCurrentAlbumForTransitionLocked(currentTime);

        IsBrowsePlayback = isBrowsePlayback;
        UnknownTagDisplay = null;
        CurrentTag = tagId;
        CurrentAlbum = album;

        if (album.IsSpotify)
        {
            ResetRadioState();
            PlaybackBackend.Stop();
            SavedTrackIndex = 0;
            SavedTimePos = 0.0;
            TimePos = 0.0;
            Duration = 0.0;
            _lastPollTime = 0.0;

            var cfg = ConfigManager.GetConfig();
            if (!cfg.Spotify.Enabled)
            {
                IsPlaying = false;
                ErrorMessage = Translations["Error.SpotifyDisabled"];
                TrackArtist = album.Interpret;
                TrackTitle = album.Titel;
                TrackAlbum = album.Titel;
                return false;
            }

            if (SpotifyBackend is null || !SpotifyBackend.IsLinked)
            {
                IsPlaying = false;
                ErrorMessage = Translations["Error.SpotifyNotLinked"];
                TrackArtist = album.Interpret;
                TrackTitle = album.Titel;
                TrackAlbum = album.Titel;
                return false;
            }

            _appliedHardwareLimit = cfg.Volume.MaxHardwareLimit;
            SpotifyBackend.MaxHardwareLimit = _appliedHardwareLimit;
            SpotifyBackend.SetVirtualVolume(VolumeVal, _appliedHardwareLimit);

            TrackArtist = album.Interpret;
            TrackTitle = "Verbinde …";
            TrackAlbum = album.Titel;

            if (!SpotifyBackend.LoadSpotifyContext(album.SpotifyUri ?? string.Empty))
            {
                IsPlaying = false;
                ErrorMessage = SpotifyBackend.LastErrorMessage ?? Translations["Error.SpotifyOffline"];
                return false;
            }

            IsPlaying = true;
            StatisticsManager.StartAlbumSession(album, 0, 0.0, currentTime, isPlaying: true);
            return true;
        }

        SpotifyBackend?.Stop();

        if (album.IsRadio)
        {
            ResetRadioState();
            SavedTrackIndex = 0;
            SavedTimePos = 0.0;
            TimePos = 0.0;
            Duration = 0.0;
            _lastPollTime = 0.0;

            var cfg = ConfigManager.GetConfig();
            if (!cfg.Radio.Enabled)
            {
                PlaybackBackend.Stop();
                IsPlaying = false;
                RadioState = "error";
                ErrorMessage = Translations["Error.RadioDisabled"];
                TrackArtist = album.Interpret;
                TrackTitle = album.Titel;
                TrackAlbum = album.Titel;
                return false;
            }

            _appliedHardwareLimit = cfg.Volume.MaxHardwareLimit;
            PlaybackBackend.SetVirtualVolume(VolumeVal, _appliedHardwareLimit);
            StartRadioStation(0, currentTime, resetRetries: true);
            StatisticsManager.StartAlbumSession(album, 0, 0.0, currentTime, IsPlaying);
            return IsPlaying;
        }

        ResetRadioState();
        var resumeIdx = 0;
        var resumePos = 0.0;
        if (album.Audiobook && (album.SavedTrackIndex > 0 || album.SavedTimePos > 0.0))
        {
            resumeIdx = Math.Clamp(album.SavedTrackIndex, 0, Math.Max(0, album.Files.Count - 1));
            resumePos = Math.Max(0.0, album.SavedTimePos - AudiobookResumeRewindSeconds);
        }

        SavedTrackIndex = resumeIdx;
        SavedTimePos = resumePos;
        TimePos = resumePos;
        Duration = 0.0;
        TrackTitle = string.Empty;
        TrackArtist = album.Interpret;
        TrackAlbum = album.Titel;
        _lastPollTime = 0.0;
        _lastAudiobookSaveTime = currentTime;

        _appliedHardwareLimit = ConfigManager.GetConfig().Volume.MaxHardwareLimit;
        PlaybackBackend.SetVirtualVolume(VolumeVal, _appliedHardwareLimit);

        if (resumeIdx > 0 || resumePos > 0.0)
            PlaybackBackend.LoadAlbumFiles(album.Files, resumeIdx, resumePos);
        else
            PlaybackBackend.LoadAlbumFiles(album.Files);

        IsPlaying = true;
        StatisticsManager.StartAlbumSession(album, resumeIdx, resumePos, currentTime, isPlaying: true);
        return true;
    }

    private void ResetRadioState()
    {
        RadioState = null;
        RadioErrorMessage = null;
        RadioStationIndex = 0;
        _radioReconnectAttempts = 0;
        _radioNextReconnectTime = 0.0;
        _radioConnectStartedAt = 0.0;
        _radioLastLiveTick = 0.0;
    }

    private void StartRadioStation(int stationIndex, double now, bool resetRetries)
    {
        var album = CurrentAlbum;
        if (album is null || !album.IsRadio) return;

        var stations = album.Stations.Count > 0
            ? album.Stations
            : (!string.IsNullOrEmpty(album.StreamUrl)
                ? [new RadioStationDto { Name = album.Titel, StreamUrl = album.StreamUrl, Subtitle = album.Interpret }]
                : new List<RadioStationDto>());

        if (stations.Count == 0)
        {
            RadioState = "error";
            RadioErrorMessage = Translations["Error.RadioNoStream"];
            IsPlaying = false;
            return;
        }

        var clampedIdx = Math.Clamp(stationIndex, 0, stations.Count - 1);
        var station = stations[clampedIdx];
        RadioStationIndex = clampedIdx;
        SavedTrackIndex = clampedIdx;
        SavedTimePos = 0.0;
        TimePos = 0.0;
        Duration = 0.0;
        ErrorMessage = null;
        RadioErrorMessage = null;
        if (resetRetries)
        {
            _radioReconnectAttempts = 0;
            _radioNextReconnectTime = 0.0;
        }
        _radioConnectStartedAt = now;
        _radioLastLiveTick = now;

        TrackArtist = station.Name;
        TrackTitle = !string.IsNullOrEmpty(station.Subtitle) ? station.Subtitle : "Verbinde …";
        TrackAlbum = album.Titel;

        var cfg = ConfigManager.GetConfig();
        if (PlaybackBackend.LoadStream(station.StreamUrl, cfg.Radio.ConnectTimeoutSeconds))
        {
            RadioState = "connecting";
            IsPlaying = true;
        }
        else
        {
            RadioState = "error";
            RadioErrorMessage = Translations["Error.RadioInvalidUrl"];
            IsPlaying = false;
        }
    }

    private void UpdateRadioPolling(PlaybackStatus status, DeviceConfigDto cfg, double currentTime)
    {
        var album = CurrentAlbum!;
        Duration = 0.0;
        var rawTitle = (status.MediaTitle ?? string.Empty).Trim();
        var cleanMediaTitle = rawTitle.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                              rawTitle.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : rawTitle;

        if (IsPlaying)
        {
            if (_radioNextReconnectTime > 0.0)
            {
                RadioState = "connecting";
            }
            else if (status.PausedForCache)
            {
                RadioState = "buffering";
            }
            else if (status.IdleActive || status.EofReached ||
                     (RadioState == "connecting" && _radioConnectStartedAt > 0.0 &&
                      (currentTime - _radioConnectStartedAt) > cfg.Radio.ConnectTimeoutSeconds))
            {
                if (_radioReconnectAttempts < cfg.Radio.ReconnectAttempts)
                {
                    _radioReconnectAttempts += 1;
                    _radioNextReconnectTime = currentTime + cfg.Radio.ReconnectDelaySeconds;
                    RadioState = "connecting";
                }
                else
                {
                    PlaybackBackend.Stop();
                    IsPlaying = false;
                    RadioState = "error";
                    RadioErrorMessage = Translations["Error.RadioOffline"];
                    StatisticsManager.OnPlaybackPaused(currentTime, TimePos, 0.0);
                }
            }
            else if (status.TimePos > 0.0 || !string.IsNullOrEmpty(status.IcyTitle) || !string.IsNullOrEmpty(cleanMediaTitle))
            {
                RadioState = "live";
                _radioReconnectAttempts = 0;
                _radioNextReconnectTime = 0.0;
                RadioErrorMessage = null;
            }
        }

        if (status.TimePos > 0.0)
        {
            TimePos = status.TimePos;
        }
        else if (IsPlaying && RadioState == "live")
        {
            var delta = _radioLastLiveTick > 0.0 ? Math.Max(0.0, currentTime - _radioLastLiveTick) : 0.0;
            TimePos += Math.Min(delta, 5.0);
        }
        _radioLastLiveTick = currentTime;

        var station = GetCurrentRadioStation();
        TrackArtist = station?.Name ?? album.Interpret;
        TrackTitle = !string.IsNullOrEmpty(status.IcyTitle) ? status.IcyTitle
            : (!string.IsNullOrEmpty(cleanMediaTitle) ? cleanMediaTitle
            : (!string.IsNullOrEmpty(station?.Subtitle) ? station!.Subtitle
            : (RadioState is "connecting" or "buffering" ? "Verbinde …" : "Livestream")));
        TrackAlbum = album.Titel;

        StatisticsManager.OnPlaybackUpdate(currentTime, TimePos, 0.0, RadioStationIndex, IsPlaying && RadioState == "live", status.Paused);
        MaybeEmitStatusSnapshot(currentTime);
    }

    private void PauseAndSavePosition(double? now = null)
    {
        if (CurrentAlbum is not null)
        {
            if (CurrentAlbum.IsRadio)
            {
                PlaybackBackend.Stop();
                RadioState = "paused";
                _radioNextReconnectTime = 0.0;
                StatisticsManager.OnPlaybackPaused(now, TimePos, 0.0);
            }
            else if (CurrentAlbum.IsSpotify)
            {
                var posNow = SpotifyBackend?.GetTimePos();
                if (posNow.HasValue) SavedTimePos = Math.Max(0.0, posNow.Value);
                SpotifyBackend?.Pause();
                StatisticsManager.OnPlaybackPaused(now, SavedTimePos, Duration);
            }
            else
            {
                var posNow = PlaybackBackend.GetTimePos();
                var idxNow = PlaybackBackend.GetPlaylistPos();
                var pathNow = PlaybackBackend.GetMediaPath();
                if (posNow.HasValue) SavedTimePos = Math.Max(0.0, posNow.Value);
                SavedTrackIndex = ResolveTrackIndex(CurrentAlbum, idxNow ?? SavedTrackIndex, pathNow);
                PlaybackBackend.Pause();
                PersistAudiobookProgress(now);
                StatisticsManager.OnPlaybackPaused(now, SavedTimePos, Duration);
            }
        }
        IsPlaying = false;
    }

    private void PersistAudiobookProgress(double? now = null)
    {
        if (CurrentAlbum is not { Audiobook: true }) return;
        CurrentAlbum.SavedTrackIndex = SavedTrackIndex;
        CurrentAlbum.SavedTimePos = SavedTimePos;
        LibraryScanner.SaveAudiobookProgress(CurrentAlbum, SavedTrackIndex, SavedTimePos);
        _lastAudiobookSaveTime = now ?? NowUnixSeconds();
        EmitCloudEvent(DeviceActions.ProgressUpdated, new
        {
            album_id = CurrentAlbum.AlbumId,
            tag_id = CurrentAlbum.TagId,
            saved_track_index = SavedTrackIndex,
            saved_time_pos = Math.Round(SavedTimePos, 2)
        });
    }

    private static int ResolveTrackIndex(Album? album, int playlistPos, string? mediaPath)
    {
        if (album is not null && !album.IsRadio && album.Files.Count > 0)
        {
            if (!string.IsNullOrEmpty(mediaPath))
            {
                var targetNorm = Path.GetFullPath(mediaPath);
                for (var i = 0; i < album.Files.Count; i++)
                {
                    if (string.Equals(Path.GetFullPath(album.Files[i]), targetNorm, StringComparison.OrdinalIgnoreCase))
                        return i;
                }
                var targetBase = Path.GetFileName(mediaPath);
                for (var i = 0; i < album.Files.Count; i++)
                {
                    if (string.Equals(Path.GetFileName(album.Files[i]), targetBase, StringComparison.OrdinalIgnoreCase))
                        return i;
                }
            }
            return Math.Clamp(playlistPos, 0, album.Files.Count - 1);
        }
        return Math.Max(0, playlistPos);
    }

    private bool ControlsLocked(double? now = null)
        => _announcement is not null || _activeAlarm is not null || (!TagPresent && !IsBrowsePlayback) || CurrentAlbum is null || IsBedtime(now);

    private void SkipTrack(int delta, double? now = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            if (ControlsLocked(currentTime)) return;
            if (CurrentAlbum is { IsRadio: true })
            {
                if (CurrentAlbum.Stations.Count <= 1) return;
                var step = delta >= 0 ? 1 : -1;
                var target = ((RadioStationIndex + step) % CurrentAlbum.Stations.Count + CurrentAlbum.Stations.Count) % CurrentAlbum.Stations.Count;
                StatisticsManager.OnTrackSkipped(target, currentTime, TimePos, 0.0, IsPlaying);
                StartRadioStation(target, currentTime, resetRetries: true);
                return;
            }

            if (CurrentAlbum is { IsSpotify: true })
            {
                if (SpotifyBackend is not null)
                {
                    if (delta >= 0) SpotifyBackend.NextTrack();
                    else SpotifyBackend.PrevTrack();
                }
                SavedTimePos = 0.0;
                TimePos = 0.0;
                _lastPollTime = 0.0;
                return;
            }

            if (delta >= 0) PlaybackBackend.NextTrack();
            else PlaybackBackend.PrevTrack();

            if (CurrentAlbum is not null)
            {
                var maxIdx = Math.Max(0, CurrentAlbum.Files.Count - 1);
                var targetIdx = Math.Clamp(SavedTrackIndex + delta, 0, maxIdx);
                StatisticsManager.OnTrackSkipped(targetIdx, currentTime, TimePos, Duration, IsPlaying);
                SavedTrackIndex = targetIdx;
                SavedTimePos = 0.0;
                TimePos = 0.0;
                if (CurrentAlbum.Audiobook) PersistAudiobookProgress(currentTime);
            }
        }
    }

    private void AdjustVolume(int delta, double? now = null)
    {
        lock (_lock)
        {
            if (ControlsLocked(now)) return;
            var cfg = ConfigManager.GetConfig();
            _appliedHardwareLimit = cfg.Volume.MaxHardwareLimit;
            var backend = ActivePlaybackBackend;
            backend.MaxHardwareLimit = _appliedHardwareLimit;
            backend.VirtualVolume = VolumeVal;
            VolumeVal = Math.Clamp(VolumeVal + delta, 0.0, 100.0);
            cfg.Volume.CurrentVirtualVolume = (int)Math.Round(VolumeVal);
            backend.AddVolume(delta);
            MaybeEmitStatusSnapshot(now);
        }
    }

    private void StartAlarm(AlarmEntry alarm, double now, bool isTest, double? overridePreviousVolume = null)
    {
        double prevVol;
        if (_activeAlarm is not null)
        {
            prevVol = _activeAlarm.PreviousVirtualVolume;
            PlaybackBackend.ClearLoop();
            PlaybackBackend.Stop();
        }
        else
        {
            prevVol = overridePreviousVolume ?? VolumeVal;
            if (CurrentAlbum is not null && IsPlaying)
            {
                PauseAndSavePosition(now);
                StatisticsManager.EndAlbumSession(now, SavedTimePos, Duration);
            }
        }

        DisplayManager.NotifyActivity(now);
        var active = new ActiveAlarm
        {
            Alarm = alarm,
            State = "ringing",
            RingStartedAt = now,
            PreviousVirtualVolume = prevVol,
            IsTest = isTest
        };
        _activeAlarm = active;
        ResolveAlarmAudioAndRing(active, now);
    }

    private void ResolveAlarmAudioAndRing(ActiveAlarm active, double now)
    {
        _appliedHardwareLimit = ConfigManager.GetConfig().Volume.MaxHardwareLimit;
        var soundPath = AlarmManager.ResolveSoundPath(active.Alarm.Sound);
        if (soundPath is not null)
        {
            active.UsingChimeFallback = false;
        }
        else
        {
            soundPath = AnnouncementManager.EnsureChimeFile();
            active.UsingChimeFallback = true;
        }

        var targetVol = (double)active.Alarm.TargetVolume;
        var initialVol = active.Alarm.FadeInSeconds <= 0 ? targetVol : Math.Min(5.0, targetVol);
        active.LastFadeVolume = initialVol;
        active.RingStartedAt = now;
        PlaybackBackend.SetVirtualVolume(initialVol, _appliedHardwareLimit);
        PlaybackBackend.LoadAlarmFile(soundPath, loop: true);
    }

    private void UpdateActiveAlarm(double currentTime)
    {
        var active = _activeAlarm;
        if (active is null) return;

        _appliedHardwareLimit = ConfigManager.GetConfig().Volume.MaxHardwareLimit;
        if (active.State == "ringing")
        {
            DisplayManager.Update(isActivePlayback: true, currentTime);
            var maxRingSeconds = active.IsTest ? 20.0 : active.Alarm.AutoStopMinutes * 60.0;
            var elapsed = Math.Max(0.0, currentTime - active.RingStartedAt);
            if (elapsed >= maxRingSeconds)
            {
                DismissAlarm(currentTime);
                return;
            }

            if (active.Alarm.FadeInSeconds > 0)
            {
                var targetVol = (double)active.Alarm.TargetVolume;
                var startVol = Math.Min(5.0, targetVol);
                var ratio = Math.Min(1.0, elapsed / active.Alarm.FadeInSeconds);
                var desired = Math.Round(startVol + (targetVol - startVol) * ratio, 1);
                if (Math.Abs(desired - active.LastFadeVolume) >= 0.5)
                {
                    active.LastFadeVolume = desired;
                    PlaybackBackend.SetVirtualVolume(desired, _appliedHardwareLimit);
                }
            }
            return;
        }

        DisplayManager.Update(isActivePlayback: false, currentTime);
        if (active.State == "snoozed" && active.SnoozeUntil.HasValue && currentTime >= active.SnoozeUntil.Value)
        {
            DisplayManager.NotifyActivity(currentTime);
            active.State = "ringing";
            active.SnoozeUntil = null;
            ResolveAlarmAudioAndRing(active, currentTime);
        }
    }

    private void FinishAnnouncement(double currentTime, bool stopAudio)
    {
        var ann = _announcement;
        if (ann is null) return;
        _announcement = null;
        _announcementLastPoll = 0.0;

        if (stopAudio) PlaybackBackend.Stop();

        var cfg = ConfigManager.GetConfig();
        _appliedHardwareLimit = cfg.Volume.MaxHardwareLimit;
        VolumeVal = ann.PreviousVirtualVolume;
        PlaybackBackend.SetVirtualVolume(VolumeVal, _appliedHardwareLimit);
        CleanupAnnouncementFiles(ann.CleanupPaths);

        if (_pendingAlarm is not null)
        {
            var pending = _pendingAlarm;
            _pendingAlarm = null;
            StartAlarm(pending, currentTime, isTest: false, overridePreviousVolume: ann.PreviousVirtualVolume);
            return;
        }

        var shouldResume = ann.WasPlaying &&
                           ann.ResumePlayback &&
                           _sleepTimerPausedTagId is null &&
                           (TagPresent || IsBrowsePlayback) &&
                           !IsBedtime(currentTime) &&
                           CurrentAlbum is not null &&
                           (CurrentTag == ann.SavedTagId || (IsBrowsePlayback && CurrentAlbum is not null));
        if (!shouldResume || CurrentAlbum is null) return;

        if (ann.WasRadio && CurrentAlbum.IsRadio)
        {
            if (!cfg.Radio.Enabled)
            {
                RadioState = "error";
                ErrorMessage = Translations["Error.RadioDisabled"];
                return;
            }
            StartRadioStation(ann.SavedRadioStationIndex, currentTime, resetRetries: true);
            StatisticsManager.OnPlaybackResumed(CurrentAlbum, ann.SavedRadioStationIndex, 0.0, currentTime);
            return;
        }

        if (ann.WasSpotify && CurrentAlbum.IsSpotify)
        {
            if (!cfg.Spotify.Enabled)
            {
                ErrorMessage = Translations["Error.SpotifyDisabled"];
                return;
            }
            if (SpotifyBackend is null || !SpotifyBackend.IsLinked)
            {
                ErrorMessage = Translations["Error.SpotifyNotLinked"];
                return;
            }

            SpotifyBackend.SetVirtualVolume(VolumeVal, _appliedHardwareLimit);
            if (string.Equals(SpotifyBackend.GetMediaPath(), CurrentAlbum.SpotifyUri, StringComparison.Ordinal))
            {
                SpotifyBackend.Play();
            }
            else if (!SpotifyBackend.LoadSpotifyContext(CurrentAlbum.SpotifyUri ?? string.Empty))
            {
                ErrorMessage = SpotifyBackend.LastErrorMessage ?? Translations["Error.SpotifyOffline"];
                return;
            }
            IsPlaying = true;
            StatisticsManager.OnPlaybackResumed(CurrentAlbum, 0, ann.SavedTimePos, currentTime);
            return;
        }

        if (!CurrentAlbum.IsRadio && !CurrentAlbum.IsSpotify && CurrentAlbum.Files.Count > 0)
        {
            var targetIdx = Math.Clamp(ann.SavedTrackIndex, 0, CurrentAlbum.Files.Count - 1);
            var targetPos = Math.Max(0.0, ann.SavedTimePos);
            SavedTrackIndex = targetIdx;
            SavedTimePos = targetPos;
            TimePos = targetPos;
            _lastPollTime = 0.0;
            PlaybackBackend.LoadAlbumFiles(CurrentAlbum.Files, targetIdx, targetPos);
            IsPlaying = true;
            if (CurrentAlbum.Audiobook) _lastAudiobookSaveTime = currentTime;
            StatisticsManager.OnPlaybackResumed(CurrentAlbum, targetIdx, targetPos, currentTime);
        }
    }

    private void UpdateSleepTimer(double currentTime, bool audioOwnedByOverride)
    {
        var tick = SleepTimerService.Tick(VolumeVal, currentTime);
        if (tick.Expired)
        {
            _lastSleepFadeVirtualVolume = null;
            if (audioOwnedByOverride)
            {
                if (_announcement is not null)
                    _sleepTimerPausedTagId = _announcement.SavedTagId;
                else if (TagPresent && !string.IsNullOrEmpty(CurrentTag))
                    _sleepTimerPausedTagId = CurrentTag;
            }
            else
            {
                if (IsPlaying)
                    PauseAndSavePosition(currentTime);

                _appliedHardwareLimit = ConfigManager.GetConfig().Volume.MaxHardwareLimit;
                ActivePlaybackBackend.SetVirtualVolume(VolumeVal, _appliedHardwareLimit);
                if (TagPresent && !string.IsNullOrEmpty(CurrentTag))
                    _sleepTimerPausedTagId = CurrentTag;
            }

            MaybeEmitStatusSnapshot(currentTime, force: true);
            return;
        }

        if (!audioOwnedByOverride && tick.TargetVirtualVolume.HasValue && IsPlaying)
        {
            _appliedHardwareLimit = ConfigManager.GetConfig().Volume.MaxHardwareLimit;
            _lastSleepFadeVirtualVolume = tick.IsFading ? tick.TargetVirtualVolume.Value : null;
            ActivePlaybackBackend.SetVirtualVolume(tick.TargetVirtualVolume.Value, _appliedHardwareLimit);
        }
    }

    private void CleanupAnnouncementFiles(IEnumerable<string> paths)
        => AnnouncementManager.CleanupFiles(paths);

    private static DateTime FromUnixSeconds(double unixSeconds)
        => DateTimeOffset.FromUnixTimeMilliseconds((long)(unixSeconds * 1000.0)).LocalDateTime;

    private static double NowUnixSeconds()
        => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
}
