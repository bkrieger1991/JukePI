using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JukePI.Pi.Cloud;
using JukePI.Pi.Core;
using QRCoder;

namespace JukePI.Pi.UI.ViewModels;

public sealed partial class TrackListItemViewModel : ObservableObject
{
    public int Index { get; init; }
    public string NumberLabel { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string DurationLabel { get; init; } = string.Empty;
    public bool IsCurrent { get; init; }
    public string PrefixIcon => IsCurrent ? "▶ " : "   ";
    public IBrush RowBackground => IsCurrent
        ? new SolidColorBrush(Color.FromArgb(225, 24, 54, 88))
        : new SolidColorBrush(Color.FromArgb(165, 22, 26, 35));
    public IBrush RowBorder => IsCurrent
        ? new SolidColorBrush(Color.FromRgb(43, 125, 233))
        : new SolidColorBrush(Color.FromRgb(42, 48, 62));
    public IBrush TitleBrush => IsCurrent ? Brushes.White : new SolidColorBrush(Color.FromRgb(220, 228, 240));
}

public sealed record SleepTimerPresetItemViewModel(int Minutes, string Label);

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private const double AmbientTransitionSeconds = 0.35;

    private readonly StateMachine _stateMachine;
    private readonly CloudClient? _cloudClient;
    private readonly RfidService? _rfidService;
    private readonly DispatcherTimer? _timer;
    private readonly Stopwatch _ambientClock = new();

    private string? _loadedCoverPath;
    private string? _loadedMascotKey;
    private string? _loadedQrUrl;
    private bool _mascotsDirty = true;

    private AmbientPalette _animFromPalette = AmbientPalette.Default;
    private AmbientPalette _animTargetPalette = AmbientPalette.Default;
    private AmbientPalette _currentPalette = AmbientPalette.Default;
    private double _ambientAnimProgress = 1.0;

    // -------------------------------------------------------------------------
    // Screen visibility
    // -------------------------------------------------------------------------
    [ObservableProperty] private bool _isPairingVisible;
    [ObservableProperty] private bool _isIdleVisible = true;
    [ObservableProperty] private bool _isLibraryBrowserVisible;
    [ObservableProperty] private bool _isPlayerVisible;
    [ObservableProperty] private bool _canReturnToBrowser;
    [ObservableProperty] private bool _isUnknownTagVisible;
    [ObservableProperty] private bool _isErrorVisible;
    [ObservableProperty] private bool _canDismissError;
    [ObservableProperty] private bool _isTrackListVisible;
    [ObservableProperty] private bool _isSleepTimerVisible;
    [ObservableProperty] private bool _isSpotifyLinkingVisible;
    [ObservableProperty] private bool _isAnnouncementVisible;
    [ObservableProperty] private bool _isAlarmVisible;
    [ObservableProperty] private bool _isBedtimeMode;
    [ObservableProperty] private bool _isSleepTrainerVisible;
    [ObservableProperty] private bool _isSleepTrainerPreviewVisible;
    [ObservableProperty] private bool _canDismissSleepTrainerToBrowser;

    // -------------------------------------------------------------------------
    // Dynamic ambient brushes (bound cleanly in AXAML)
    // -------------------------------------------------------------------------
    [ObservableProperty] private IBrush _ambientWindowBrush = CreateAmbientGradient(AmbientPalette.Default);
    [ObservableProperty] private IBrush _ambientCardBrush = new SolidColorBrush(AmbientPalette.Default.CardTint);
    [ObservableProperty] private IBrush _ambientAccentBrush = new SolidColorBrush(AmbientPalette.Default.AccentColor);
    [ObservableProperty] private IBrush _ambientGlowOuterBrush = new SolidColorBrush(Color.FromArgb(46, AmbientPalette.Default.CoverGlow.R, AmbientPalette.Default.CoverGlow.G, AmbientPalette.Default.CoverGlow.B));
    [ObservableProperty] private IBrush _ambientGlowInnerBrush = new SolidColorBrush(Color.FromArgb(88, AmbientPalette.Default.CoverGlow.R, AmbientPalette.Default.CoverGlow.G, AmbientPalette.Default.CoverGlow.B));
    [ObservableProperty] private IBrush _ambientCoverBorderBrush = new SolidColorBrush(AmbientPalette.Default.CoverGlow);

    // -------------------------------------------------------------------------
    // Pairing screen
    // -------------------------------------------------------------------------
    [ObservableProperty] private Bitmap? _pairingQrBitmap;
    [ObservableProperty] private string _pairingCodeDisplay = "--- ---";
    [ObservableProperty] private string _pairingStatusText = "Verbinde mit Cloud-Server …";
    [ObservableProperty] private IBrush _pairingStatusBrush = new SolidColorBrush(Color.FromRgb(155, 168, 192));

    // -------------------------------------------------------------------------
    // Idle & Bedtime screen
    // -------------------------------------------------------------------------
    [ObservableProperty] private Bitmap? _mascotBitmap;
    [ObservableProperty] private bool _hasMascotImage;
    [ObservableProperty] private bool _isMascotWidescreen;
    [ObservableProperty] private string _idleCaptionText = "Lege ein Album auf die Box...";
    [ObservableProperty] private IBrush _idleCaptionBrush = new SolidColorBrush(Color.FromRgb(0, 210, 210));
    [ObservableProperty] private string _idleFallbackTitle = "JukePI bereit!";

    // -------------------------------------------------------------------------
    // Unknown Tag & Error screens
    // -------------------------------------------------------------------------
    [ObservableProperty] private string _unknownTagId = string.Empty;
    [ObservableProperty] private string _errorDetailText = "Bitte frage Mama oder Papa.";

    // -------------------------------------------------------------------------
    // Player screen
    // -------------------------------------------------------------------------
    [ObservableProperty] private Bitmap? _coverBitmap;
    [ObservableProperty] private bool _hasCoverImage;
    [ObservableProperty] private bool _isRadioMode;
    [ObservableProperty] private bool _hasRadioError;
    [ObservableProperty] private string _trackArtistDisplay = string.Empty;
    [ObservableProperty] private string _trackTitleDisplay = string.Empty;
    [ObservableProperty] private string _albumSubtitleDisplay = string.Empty;
    [ObservableProperty] private string _statusBadgeText = "❚❚ PAUSIERT";
    [ObservableProperty] private IBrush _statusBadgeBrush = new SolidColorBrush(Color.FromRgb(255, 170, 0));
    [ObservableProperty] private string _radioErrorDisplay = string.Empty;
    [ObservableProperty] private bool _canOpenTrackList;
    [ObservableProperty] private string _trackListButtonText = "≡ Titel";
    [ObservableProperty] private string _playPauseIcon = "▶";
    [ObservableProperty] private string _volumeDisplayText = "Vol: 35%";

    // Progress & scrubbing
    [ObservableProperty] private double _progressFraction;
    [ObservableProperty] private string _elapsedTimeText = "00:00";
    [ObservableProperty] private string _totalTimeText = "00:00";
    [ObservableProperty] private double _trackDurationSeconds;
    [ObservableProperty] private bool _isScrubbing;

    // Track list overlay
    [ObservableProperty] private string _trackListAlbumTitle = string.Empty;
    [ObservableProperty] private string _trackListSubtitle = string.Empty;
    public ObservableCollection<TrackListItemViewModel> TrackListItems { get; } = [];

    // Sleep timer overlay & player button
    [ObservableProperty] private bool _isSleepTimerActive;
    [ObservableProperty] private string _sleepTimerButtonText = PiUiStrings.MoonIcon;
    [ObservableProperty] private string _sleepTimerStatusText = PiUiStrings.SleepTimerInactiveStatus;
    [ObservableProperty] private IBrush _sleepTimerButtonBrush = new SolidColorBrush(Color.FromRgb(34, 41, 56));
    [ObservableProperty] private IBrush _sleepTimerButtonBorderBrush = new SolidColorBrush(Color.FromRgb(55, 67, 90));
    public ObservableCollection<SleepTimerPresetItemViewModel> SleepTimerPresets { get; } = [];

    // Spotify linking overlay
    [ObservableProperty] private string _spotifyLinkingInstruction = string.Empty;
    [ObservableProperty] private string _spotifyLinkingCountdown = string.Empty;

    // Announcement overlay
    [ObservableProperty] private string _announcementIcon = "📢";
    [ObservableProperty] private string _announcementText = string.Empty;
    [ObservableProperty] private bool _isAnnouncementAudioPlaying;

    // Alarm overlay
    [ObservableProperty] private string _alarmBadgeText = "⏰ Wecker";
    [ObservableProperty] private string _alarmClockText = "07:00";
    [ObservableProperty] private string _alarmSubtitleText = "☀️ Guten Morgen! Zeit zum Aufstehen.";
    [ObservableProperty] private bool _alarmUsingChimeFallback;
    [ObservableProperty] private bool _alarmCanSnooze;
    [ObservableProperty] private string _alarmSnoozeButtonText = "💤 Noch 5 Min";

    // -------------------------------------------------------------------------
    // Sleep Trainer / Night Light screen
    // -------------------------------------------------------------------------
    [ObservableProperty] private IBrush _sleepTrainerBackgroundBrush = new SolidColorBrush(Color.Parse("#D95B26"));
    [ObservableProperty] private double _sleepTrainerDimOpacity = 0.75;
    [ObservableProperty] private bool _sleepTrainerShowClock = true;
    [ObservableProperty] private bool _sleepTrainerShowMascot = true;
    [ObservableProperty] private string _sleepTrainerClockText = "07:00";
    [ObservableProperty] private string _sleepTrainerIcon = "🌙";
    [ObservableProperty] private string _sleepTrainerTitle = PiUiStrings.SleepTrainerNightTitle;
    [ObservableProperty] private string _sleepTrainerSubtitle = PiUiStrings.SleepTrainerNightSubtitle;

    public bool IsTrackListRadioMode => IsRadioMode;
    public PiTranslationSource L { get; }
    public LibraryBrowserViewModel LibraryBrowser { get; }

    public MainViewModel(
        StateMachine stateMachine,
        CloudClient? cloudClient = null,
        RfidService? rfidService = null,
        SyncManager? syncManager = null,
        bool startTimer = true)
    {
        _stateMachine = stateMachine;
        _cloudClient = cloudClient;
        _rfidService = rfidService;
        L = stateMachine.Translations;
        LibraryBrowser = new LibraryBrowserViewModel(
            album =>
            {
                _stateMachine.StartItem(album);
                RefreshFromState(IsScrubbing);
            },
            NotifyUserActivity,
            L);

        L.LocaleChanged += OnLocaleChanged;

        if (syncManager is not null)
            syncManager.OnMascotsUpdated += MarkMascotsDirty;

        if (startTimer)
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            _timer.Tick += (_, _) => Tick();
            _timer.Start();
        }

        RefreshFromState(isScrubbing: false);
    }

    private void OnLocaleChanged()
    {
        RefreshFromState(IsScrubbing);
    }

    public void MarkMascotsDirty() => Volatile.Write(ref _mascotsDirty, true);

    public void NotifyUserActivity() => _stateMachine.NotifyUserActivity();

    public void Tick(double? nowUnixSeconds = null)
    {
        _stateMachine.Update(nowUnixSeconds, IsScrubbing);
        RefreshFromState(IsScrubbing, nowUnixSeconds);
        StepAmbientAnimation();
    }

    public void RefreshFromState(bool isScrubbing, double? nowUnixSeconds = null)
    {
        var mode = _stateMachine.GetScreenMode(nowUnixSeconds);
        var album = _stateMachine.CurrentAlbum;

        IsPairingVisible = mode == ScreenMode.Pairing;
        IsIdleVisible = mode is ScreenMode.Idle or ScreenMode.Bedtime;
        IsLibraryBrowserVisible = mode == ScreenMode.LibraryBrowser;
        IsBedtimeMode = mode == ScreenMode.Bedtime;
        IsSleepTrainerVisible = mode == ScreenMode.SleepTrainer;
        IsPlayerVisible = mode is ScreenMode.Playing or ScreenMode.TagRemovedGrace;
        CanReturnToBrowser = !_stateMachine.IsTilesEnabled && _stateMachine.IsBrowsePlayback;
        IsUnknownTagVisible = mode == ScreenMode.UnknownTag;
        IsErrorVisible = mode == ScreenMode.Error;
        CanDismissError = !_stateMachine.IsTilesEnabled;

        if (mode == ScreenMode.Pairing)
            RefreshPairing();
        else if (mode is ScreenMode.Idle or ScreenMode.Bedtime)
            RefreshIdleAndBedtime(nowUnixSeconds);
        else if (mode == ScreenMode.SleepTrainer)
            RefreshSleepTrainer(nowUnixSeconds);
        else if (mode == ScreenMode.LibraryBrowser)
            LibraryBrowser.Refresh(
                _stateMachine.LibraryScanner.GetLibraryEntries(),
                spotifyEnabled: _stateMachine.ConfigManager.GetConfig().Spotify.Enabled);
        else if (mode == ScreenMode.UnknownTag)
            UnknownTagId = _stateMachine.UnknownTagDisplay ?? string.Empty;
        else if (mode == ScreenMode.Error)
            ErrorDetailText = string.IsNullOrWhiteSpace(_stateMachine.ErrorMessage)
                ? L["Error.DefaultDetail"]
                : _stateMachine.ErrorMessage!;

        if (mode != ScreenMode.SleepTrainer)
        {
            IsSleepTrainerPreviewVisible = false;
            CanDismissSleepTrainerToBrowser = false;
        }

        if (IsPlayerVisible)
            RefreshPlayer(album, mode, isScrubbing);
        else
        {
            UpdateAmbientTarget(null);
            IsTrackListVisible = false;
            IsSleepTimerVisible = false;
        }

        RefreshOverlays(nowUnixSeconds);
    }

    private void RefreshPairing()
    {
        var ps = _stateMachine.PairingState;
        if (ps is null)
        {
            PairingCodeDisplay = "--- ---";
            PairingStatusText = L["Pairing.StatusConnecting"];
            PairingStatusBrush = new SolidColorBrush(Color.FromRgb(155, 168, 192));
            UpdateQrCode(null);
            return;
        }

        PairingCodeDisplay = string.IsNullOrWhiteSpace(ps.Code) ? "--- ---" : ps.Code;
        UpdateQrCode(ps.VerifyUrl);

        (PairingStatusText, var color) = ps.Status switch
        {
            "waiting" => (L["Pairing.StatusWaiting"], Color.FromRgb(155, 168, 192)),
            "expired" => (L["Pairing.StatusExpired"], Color.FromRgb(255, 185, 60)),
            "error" => (string.IsNullOrWhiteSpace(ps.ErrorMessage)
                ? L["Pairing.StatusError"]
                : ps.ErrorMessage, Color.FromRgb(255, 110, 95)),
            "claimed" => (L["Pairing.StatusClaimed"], Color.FromRgb(0, 230, 140)),
            _ => (L["Pairing.StatusConnecting"], Color.FromRgb(155, 168, 192))
        };
        PairingStatusBrush = new SolidColorBrush(color);
    }

    private void RefreshIdleAndBedtime(double? nowUnixSeconds)
    {
        if (IsBedtimeMode)
        {
            IdleCaptionText = L["Idle.BedtimeCaption"];
            IdleCaptionBrush = new SolidColorBrush(Color.FromRgb(255, 215, 110));
            IdleFallbackTitle = L["Idle.BedtimeTitle"];
            EnsureMascotLoaded("bedtime", PiPaths.ResolveBedtimeMascotPaths());
        }
        else
        {
            IdleCaptionText = L["Idle.Caption"];
            IdleCaptionBrush = new SolidColorBrush(Color.FromRgb(0, 210, 210));
            IdleFallbackTitle = L["Idle.FallbackTitle"];
            var isDay = _stateMachine.IsDayMascotActive(nowUnixSeconds);
            EnsureMascotLoaded(
                isDay ? "day" : "evening",
                isDay ? PiPaths.ResolveDayMascotPaths() : PiPaths.ResolveEveningMascotPaths());
        }
    }

    private void RefreshSleepTrainer(double? nowUnixSeconds)
    {
        var cfg = _stateMachine.ConfigManager.GetConfig().SleepTrainer;
        var phase = _stateMachine.GetSleepTrainerPhase(nowUnixSeconds);
        var isPreview = _stateMachine.IsSleepTrainerPreviewActive(nowUnixSeconds);
        var localNow = nowUnixSeconds.HasValue
            ? DateTimeOffset.FromUnixTimeMilliseconds((long)(nowUnixSeconds.Value * 1000.0)).LocalDateTime
            : DateTime.Now;

        var hex = _stateMachine.SleepTrainerScheduler.ResolvePhaseColorHex(cfg, phase);
        SleepTrainerBackgroundBrush = Color.TryParse(hex, out var parsedColor)
            ? new SolidColorBrush(parsedColor)
            : new SolidColorBrush(Color.Parse("#D95B26"));

        SleepTrainerDimOpacity = _stateMachine.SleepTrainerScheduler.ResolveDimOpacity(cfg, phase);
        SleepTrainerShowClock = cfg.ShowClock;
        SleepTrainerShowMascot = cfg.ShowMascot;
        SleepTrainerClockText = L.FormatClock(localNow);
        IsSleepTrainerPreviewVisible = isPreview;
        CanDismissSleepTrainerToBrowser = !isPreview &&
                                          phase == SleepPhase.WakeOk &&
                                          !_stateMachine.IsBedtime(nowUnixSeconds) &&
                                          !_stateMachine.IsTilesEnabled;

        (SleepTrainerIcon, SleepTrainerTitle, SleepTrainerSubtitle) = phase switch
        {
            SleepPhase.WakeOk => ("☀️", L["SleepTrainer.WakeTitle"], L["SleepTrainer.WakeSubtitle"]),
            SleepPhase.PreWake => ("🌅", L["SleepTrainer.PreWakeTitle"], L["SleepTrainer.PreWakeSubtitle"]),
            _ => ("🌙", L["SleepTrainer.NightTitle"], L["SleepTrainer.NightSubtitle"])
        };
    }

    private void RefreshPlayer(Album? album, ScreenMode mode, bool isScrubbing)
    {
        if (album is null)
            return;

        UpdateCoverBitmap(album.Cover);
        UpdateAmbientTarget(album.Cover);

        var isRadio = album.IsRadio;
        IsRadioMode = isRadio;
        OnPropertyChanged(nameof(IsTrackListRadioMode));

        var errorActive = isRadio
            ? _stateMachine.RadioState == "error"
            : !string.IsNullOrWhiteSpace(_stateMachine.ErrorMessage);

        HasRadioError = isRadio && _stateMachine.RadioState == "error";
        RadioErrorDisplay = _stateMachine.RadioErrorMessage ?? string.Empty;

        TrackArtistDisplay = string.IsNullOrWhiteSpace(_stateMachine.TrackArtist)
            ? album.Interpret.ToUpperInvariant()
            : _stateMachine.TrackArtist.ToUpperInvariant();
        TrackTitleDisplay = string.IsNullOrWhiteSpace(_stateMachine.TrackTitle)
            ? album.Titel
            : _stateMachine.TrackTitle;

        if (isRadio)
        {
            var count = Math.Max(1, album.Stations.Count);
            AlbumSubtitleDisplay = album.IsMultiStation
                ? L.Format("Player.SubtitleMultiStation", _stateMachine.RadioStationIndex + 1, count, album.Titel)
                : L.Format("Player.SubtitleWebradio", album.Titel);
        }
        else if (album.IsSpotify)
        {
            AlbumSubtitleDisplay = L.Format("Player.SubtitleSpotify", album.Titel);
        }
        else
        {
            AlbumSubtitleDisplay = L.Format("Player.SubtitleAlbum", album.Titel);
        }

        UpdateStatusBadge(mode, isRadio);

        CanOpenTrackList = album.HasTrackList && !errorActive;
        if (!CanOpenTrackList && IsTrackListVisible)
            IsTrackListVisible = false;

        if (album.HasTrackList)
        {
            var kind = isRadio
                ? L["Player.KindStation"]
                : (album.Audiobook ? L["Player.KindChapter"] : L["Player.KindTrack"]);
            var currentNum = (isRadio ? _stateMachine.RadioStationIndex : _stateMachine.SavedTrackIndex) + 1;
            TrackListButtonText = L.Format("Player.TrackListButton", kind, currentNum, album.ItemCount);
        }

        PlayPauseIcon = _stateMachine.IsPlaying ? "❚❚" : "▶";
        VolumeDisplayText = L.Format("Player.VolumeLabel", (int)Math.Round(_stateMachine.VolumeVal));

        var duration = Math.Max(0.0, _stateMachine.Duration);
        var timePos = Math.Max(0.0, _stateMachine.TimePos);
        TrackDurationSeconds = duration;

        if (!isScrubbing)
        {
            ProgressFraction = duration > 0.0 ? Math.Clamp(timePos / duration, 0.0, 1.0) : 0.0;
            ElapsedTimeText = FormatTime(timePos);
        }
        TotalTimeText = FormatTime(duration);

        if (IsTrackListVisible)
            RebuildTrackList(album);
    }

    private void UpdateStatusBadge(ScreenMode mode, bool isRadio)
    {
        if (mode == ScreenMode.TagRemovedGrace)
        {
            var remaining = Math.Max(0, (int)Math.Ceiling(_stateMachine.GetGraceRemainingSeconds()));
            StatusBadgeText = L.Format("Player.StatusGrace", remaining);
            StatusBadgeBrush = new SolidColorBrush(Color.FromRgb(255, 120, 80));
            return;
        }

        if (isRadio)
        {
            (StatusBadgeText, var c) = _stateMachine.RadioState switch
            {
                "live" => (L["Player.StatusRadioLive"], Color.FromRgb(255, 95, 110)),
                "connecting" or "buffering" => (L["Player.StatusRadioConnecting"], Color.FromRgb(255, 185, 60)),
                "error" => (L["Player.StatusRadioError"], Color.FromRgb(255, 110, 95)),
                "paused" => (L["Player.StatusPaused"], Color.FromRgb(255, 170, 0)),
                _ => (L["Player.StatusPlaying"], Color.FromRgb(0, 230, 140))
            };
            StatusBadgeBrush = new SolidColorBrush(c);
            return;
        }

        if (_stateMachine.IsPlaying)
        {
            StatusBadgeText = L["Player.StatusPlaying"];
            StatusBadgeBrush = new SolidColorBrush(Color.FromRgb(0, 230, 140));
        }
        else
        {
            StatusBadgeText = L["Player.StatusPaused"];
            StatusBadgeBrush = new SolidColorBrush(Color.FromRgb(255, 170, 0));
        }
    }

    private void RefreshOverlays(double? nowUnixSeconds)
    {
        var ann = _stateMachine.GetAnnouncementStatus();
        IsAnnouncementVisible = ann.Active;
        if (ann.Active)
        {
            AnnouncementIcon = string.IsNullOrWhiteSpace(ann.Icon) ? "📢" : ann.Icon;
            AnnouncementText = ann.Text;
            IsAnnouncementAudioPlaying = string.Equals(ann.Phase, "playing", StringComparison.OrdinalIgnoreCase);
        }

        var alarm = _stateMachine.GetAlarmStatus(nowUnixSeconds);
        IsAlarmVisible = alarm.State is "ringing" or "snoozed";
        if (IsAlarmVisible)
        {
            var localNow = nowUnixSeconds.HasValue
                ? DateTimeOffset.FromUnixTimeMilliseconds((long)(nowUnixSeconds.Value * 1000.0)).LocalDateTime
                : DateTime.Now;
            AlarmBadgeText = string.IsNullOrWhiteSpace(alarm.Label) ? L["Alarm.DefaultBadge"] : $"⏰ {alarm.Label}";
            AlarmClockText = L.FormatClock(localNow);
            AlarmUsingChimeFallback = alarm.UsingChimeFallback;

            if (alarm.State == "snoozed")
            {
                var until = string.IsNullOrWhiteSpace(alarm.SnoozeUntil)
                    ? L["Alarm.SnoozedSoon"]
                    : L.FormatTime(alarm.SnoozeUntil);
                AlarmSubtitleText = L.Format("Alarm.SnoozedSubtitle", alarm.SnoozeCount, alarm.MaxSnoozeCount, until);
            }
            else
            {
                AlarmSubtitleText = L["Alarm.RingingSubtitle"];
            }

            AlarmCanSnooze = alarm.State == "ringing" && alarm.SnoozeCount < alarm.MaxSnoozeCount;
            AlarmSnoozeButtonText = L.Format("Alarm.SnoozeButton", alarm.SnoozeMinutes);
            IsTrackListVisible = false;
            IsSleepTimerVisible = false;
        }
        else if (IsAnnouncementVisible)
        {
            IsTrackListVisible = false;
            IsSleepTimerVisible = false;
        }

        RefreshSleepTimerUi(nowUnixSeconds);

        var spotify = _stateMachine.GetSpotifyStatus(nowUnixSeconds);
        IsSpotifyLinkingVisible = !IsAlarmVisible &&
                                  !IsAnnouncementVisible &&
                                  spotify.Enabled &&
                                  string.Equals(spotify.LinkState, "linking", StringComparison.OrdinalIgnoreCase);
        if (IsSpotifyLinkingVisible)
        {
            var cfg = _stateMachine.ConfigManager.GetConfig();
            var devName = !string.IsNullOrWhiteSpace(cfg.Spotify.DeviceName) ? cfg.Spotify.DeviceName! : cfg.DeviceName;
            SpotifyLinkingInstruction = PiUiStrings.FormatSpotifyLinkingInstruction(devName, L);
            SpotifyLinkingCountdown = PiUiStrings.FormatSpotifyLinkingCountdown(FormatTime(spotify.LinkingRemainingSeconds), L);
        }
    }

    private void RefreshSleepTimerUi(double? nowUnixSeconds)
    {
        var remaining = _stateMachine.GetSleepTimerRemainingSeconds(nowUnixSeconds);
        IsSleepTimerActive = remaining > 0;

        if (remaining > 0)
        {
            var formatted = FormatTime(remaining);
            SleepTimerButtonText = PiUiStrings.FormatSleepTimerButtonCountdown(formatted);
            SleepTimerStatusText = PiUiStrings.FormatSleepTimerOverlayCountdown(formatted, L);
            SleepTimerButtonBrush = new SolidColorBrush(Color.FromRgb(27, 57, 92));
            SleepTimerButtonBorderBrush = new SolidColorBrush(Color.FromRgb(64, 134, 214));
        }
        else
        {
            SleepTimerButtonText = PiUiStrings.MoonIcon;
            SleepTimerStatusText = L["SleepTimer.InactiveStatus"];
            SleepTimerButtonBrush = new SolidColorBrush(Color.FromRgb(34, 41, 56));
            SleepTimerButtonBorderBrush = new SolidColorBrush(Color.FromRgb(55, 67, 90));
        }

        if (IsSleepTimerVisible)
            RebuildSleepTimerPresets();
    }

    private void RebuildSleepTimerPresets()
    {
        var presets = _stateMachine.ConfigManager.GetConfig().Playback.SleepTimerPresetsMinutes;
        var items = presets
            .Select(m => new SleepTimerPresetItemViewModel(m, PiUiStrings.FormatSleepTimerPreset(m, L)))
            .ToList();

        var changed = SleepTimerPresets.Count != items.Count ||
                      items.Where((p, idx) => SleepTimerPresets[idx].Minutes != p.Minutes || SleepTimerPresets[idx].Label != p.Label).Any();
        if (!changed)
            return;

        SleepTimerPresets.Clear();
        foreach (var item in items)
            SleepTimerPresets.Add(item);
    }

    private void RebuildTrackList(Album album)
    {
        TrackListAlbumTitle = album.Titel;
        var kind = album.IsRadio
            ? L["Player.KindStation"]
            : (album.Audiobook ? L["Player.KindChapter"] : L["Player.KindTrack"]);
        var artist = string.IsNullOrWhiteSpace(album.Interpret) ? string.Empty : $"{album.Interpret} • ";
        TrackListSubtitle = $"{artist}{album.ItemCount} {kind}";

        var currentIdx = album.IsRadio ? _stateMachine.RadioStationIndex : _stateMachine.SavedTrackIndex;
        var items = new List<TrackListItemViewModel>();

        if (album.IsRadio)
        {
            for (var i = 0; i < album.Stations.Count; i++)
            {
                var st = album.Stations[i];
                items.Add(new TrackListItemViewModel
                {
                    Index = i,
                    NumberLabel = (i + 1).ToString("D2"),
                    Title = st.Name,
                    DurationLabel = st.Subtitle ?? string.Empty,
                    IsCurrent = i == currentIdx
                });
            }
        }
        else
        {
            var count = Math.Max(album.Tracks.Count, album.Files.Count);
            for (var i = 0; i < count; i++)
            {
                var track = i < album.Tracks.Count ? album.Tracks[i] : null;
                var title = !string.IsNullOrWhiteSpace(track?.Title)
                    ? track!.Title
                    : (i < album.Files.Count ? LibraryHelpers.DeriveTrackTitleFromFilename(album.Files[i]) : L.Format("Player.TrackFallbackTitle", i + 1));
                var dur = track is { Duration: > 0 } ? FormatTime(track.Duration) : string.Empty;

                items.Add(new TrackListItemViewModel
                {
                    Index = i,
                    NumberLabel = (i + 1).ToString("D2"),
                    Title = title,
                    DurationLabel = dur,
                    IsCurrent = i == currentIdx
                });
            }
        }

        // Only replace collection when count/current/titles actually differ to keep scroll steady.
        var changed = TrackListItems.Count != items.Count ||
                      items.Where((t, idx) => TrackListItems[idx].IsCurrent != t.IsCurrent || TrackListItems[idx].Title != t.Title).Any();
        if (!changed)
            return;

        TrackListItems.Clear();
        foreach (var item in items)
            TrackListItems.Add(item);
    }

    private void UpdateAmbientTarget(string? coverPath)
    {
        var desired = string.IsNullOrWhiteSpace(coverPath)
            ? AmbientPalette.Default
            : AmbientTheme.ExtractAmbientPalette(coverPath);

        if (desired == _animTargetPalette)
            return;

        _animFromPalette = _currentPalette;
        _animTargetPalette = desired;
        _ambientAnimProgress = 0.0;
        _ambientClock.Restart();
    }

    private void StepAmbientAnimation()
    {
        if (_ambientAnimProgress >= 1.0)
            return;

        var elapsed = _ambientClock.Elapsed.TotalSeconds;
        var t = Math.Clamp(elapsed / AmbientTransitionSeconds, 0.0, 1.0);
        // Smoothstep easing matching python ease-out
        var eased = t * t * (3.0 - 2.0 * t);
        _ambientAnimProgress = t;
        _currentPalette = AmbientTheme.BlendPalettes(_animFromPalette, _animTargetPalette, eased);
        ApplyPaletteBrushes(_currentPalette);
    }

    private void ApplyPaletteBrushes(AmbientPalette palette)
    {
        AmbientWindowBrush = CreateAmbientGradient(palette);
        AmbientCardBrush = new SolidColorBrush(Color.FromArgb(205, palette.CardTint.R, palette.CardTint.G, palette.CardTint.B));
        AmbientAccentBrush = new SolidColorBrush(palette.AccentColor);
        AmbientGlowOuterBrush = new SolidColorBrush(Color.FromArgb(42, palette.CoverGlow.R, palette.CoverGlow.G, palette.CoverGlow.B));
        AmbientGlowInnerBrush = new SolidColorBrush(Color.FromArgb(84, palette.CoverGlow.R, palette.CoverGlow.G, palette.CoverGlow.B));
        AmbientCoverBorderBrush = new SolidColorBrush(palette.CoverGlow);
    }

    private static LinearGradientBrush CreateAmbientGradient(AmbientPalette p)
    {
        return new LinearGradientBrush
        {
            StartPoint = new Avalonia.RelativePoint(0.5, 0.0, Avalonia.RelativeUnit.Relative),
            EndPoint = new Avalonia.RelativePoint(0.5, 1.0, Avalonia.RelativeUnit.Relative),
            GradientStops =
            [
                new GradientStop(p.BgTop, 0.0),
                new GradientStop(p.BgBottom, 1.0)
            ]
        };
    }

    private void UpdateCoverBitmap(string? coverPath)
    {
        var normalized = string.IsNullOrWhiteSpace(coverPath) || !File.Exists(coverPath) ? null : coverPath;
        if (string.Equals(_loadedCoverPath, normalized, StringComparison.Ordinal))
            return;

        _loadedCoverPath = normalized;
        var old = CoverBitmap;
        CoverBitmap = LoadBitmapSafely(normalized, decodeWidth: 360);
        HasCoverImage = CoverBitmap is not null;
        old?.Dispose();
    }

    private void EnsureMascotLoaded(string modeKey, IReadOnlyList<string> candidates)
    {
        var dirty = Volatile.Read(ref _mascotsDirty);
        if (!dirty && string.Equals(_loadedMascotKey, modeKey, StringComparison.Ordinal))
            return;

        Volatile.Write(ref _mascotsDirty, false);
        _loadedMascotKey = modeKey;

        var chosen = candidates.FirstOrDefault(File.Exists);
        var old = MascotBitmap;
        var loaded = LoadBitmapSafely(chosen, decodeWidth: 800);
        MascotBitmap = loaded;
        HasMascotImage = loaded is not null;
        IsMascotWidescreen = loaded is not null && loaded.PixelSize.Width > loaded.PixelSize.Height;
        old?.Dispose();
    }

    private void UpdateQrCode(string? verifyUrl)
    {
        var normalized = string.IsNullOrWhiteSpace(verifyUrl) ? null : verifyUrl.Trim();
        if (string.Equals(_loadedQrUrl, normalized, StringComparison.Ordinal))
            return;

        _loadedQrUrl = normalized;
        var old = PairingQrBitmap;
        Bitmap? next = null;

        if (!string.IsNullOrEmpty(normalized))
        {
            try
            {
                using var generator = new QRCodeGenerator();
                using var data = generator.CreateQrCode(normalized, QRCodeGenerator.ECCLevel.M);
                var qrCode = new PngByteQRCode(data);
                var pngBytes = qrCode.GetGraphic(8);
                using var ms = new MemoryStream(pngBytes);
                next = new Bitmap(ms);
            }
            catch
            {
                next = null;
            }
        }

        PairingQrBitmap = next;
        old?.Dispose();
    }

    private static Bitmap? LoadBitmapSafely(string? filePath, int decodeWidth)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return null;

        try
        {
            using var stream = File.OpenRead(filePath);
            return Bitmap.DecodeToWidth(stream, decodeWidth);
        }
        catch
        {
            return null;
        }
    }

    public static string FormatTime(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0.0)
            return "00:00";
        var total = (int)Math.Floor(seconds);
        var mins = total / 60;
        var secs = total % 60;
        return $"{mins:D2}:{secs:D2}";
    }

    // -------------------------------------------------------------------------
    // User actions & scrub support
    // -------------------------------------------------------------------------
    public void BeginScrub(double fraction)
    {
        NotifyUserActivity();
        IsScrubbing = true;
        UpdateScrubFraction(fraction);
    }

    public void UpdateScrubFraction(double fraction)
    {
        var clamped = Math.Clamp(fraction, 0.0, 1.0);
        ProgressFraction = clamped;
        var target = clamped * TrackDurationSeconds;
        ElapsedTimeText = FormatTime(target);
        _stateMachine.SetScrubPreview(target);
    }

    public void CommitScrub(double fraction)
    {
        NotifyUserActivity();
        var clamped = Math.Clamp(fraction, 0.0, 1.0);
        IsScrubbing = false;
        ProgressFraction = clamped;
        var target = clamped * TrackDurationSeconds;
        ElapsedTimeText = FormatTime(target);
        _stateMachine.Seek(target);
        RefreshFromState(isScrubbing: false);
    }

    [RelayCommand]
    private void TogglePlayPause()
    {
        NotifyUserActivity();
        _stateMachine.TogglePlayPause();
        RefreshFromState(IsScrubbing);
    }

    [RelayCommand]
    private void NextTrack()
    {
        NotifyUserActivity();
        _stateMachine.NextTrack();
        RefreshFromState(IsScrubbing);
    }

    [RelayCommand]
    private void PrevTrack()
    {
        NotifyUserActivity();
        _stateMachine.PrevTrack();
        RefreshFromState(IsScrubbing);
    }

    [RelayCommand]
    private void VolumeUp()
    {
        NotifyUserActivity();
        _stateMachine.VolumeUp();
        RefreshFromState(IsScrubbing);
    }

    [RelayCommand]
    private void VolumeDown()
    {
        NotifyUserActivity();
        _stateMachine.VolumeDown();
        RefreshFromState(IsScrubbing);
    }

    [RelayCommand]
    private void RetryRadio()
    {
        NotifyUserActivity();
        _stateMachine.RetryRadioStream();
        RefreshFromState(IsScrubbing);
    }

    [RelayCommand]
    private void OpenTrackList()
    {
        NotifyUserActivity();
        if (!CanOpenTrackList) return;
        IsTrackListVisible = true;
        if (_stateMachine.CurrentAlbum is { } album)
            RebuildTrackList(album);
    }

    [RelayCommand]
    private void CloseTrackList()
    {
        NotifyUserActivity();
        IsTrackListVisible = false;
    }

    [RelayCommand]
    private void SelectTrack(int index)
    {
        NotifyUserActivity();
        _stateMachine.SelectTrack(index);
        IsTrackListVisible = false;
        RefreshFromState(IsScrubbing);
    }

    [RelayCommand]
    private void OpenSleepTimer()
    {
        NotifyUserActivity();
        if (!IsPlayerVisible) return;
        RebuildSleepTimerPresets();
        IsTrackListVisible = false;
        IsSleepTimerVisible = true;
        RefreshSleepTimerUi(nowUnixSeconds: null);
    }

    [RelayCommand]
    private void CloseSleepTimer()
    {
        NotifyUserActivity();
        IsSleepTimerVisible = false;
    }

    [RelayCommand]
    private void SetSleepTimer(int minutes)
    {
        NotifyUserActivity();
        _stateMachine.SetSleepTimer(minutes);
        IsSleepTimerVisible = false;
        RefreshFromState(IsScrubbing);
    }

    [RelayCommand]
    private void ExtendSleepTimer(int minutes)
    {
        NotifyUserActivity();
        _stateMachine.SetSleepTimer(minutes, extend: true);
        RefreshFromState(IsScrubbing);
    }

    [RelayCommand]
    private void CancelSleepTimer()
    {
        NotifyUserActivity();
        _stateMachine.CancelSleepTimer();
        IsSleepTimerVisible = false;
        RefreshFromState(IsScrubbing);
    }

    [RelayCommand]
    private void RequestNewPairingCode()
    {
        NotifyUserActivity();
        _cloudClient?.RequestNewPairingCode();
    }

    [RelayCommand]
    private void DismissAnnouncement()
    {
        NotifyUserActivity();
        _stateMachine.DismissAnnouncement();
        RefreshFromState(IsScrubbing);
    }

    [RelayCommand]
    private void DismissAlarm()
    {
        NotifyUserActivity();
        _stateMachine.DismissAlarm();
        RefreshFromState(IsScrubbing);
    }

    [RelayCommand]
    private void SnoozeAlarm()
    {
        NotifyUserActivity();
        _stateMachine.SnoozeAlarm();
        RefreshFromState(IsScrubbing);
    }

    public void SimulateTagPlaced(string tagId)
    {
        if (_rfidService is not null)
            _rfidService.SimulateTagPlaced(tagId);
        else
            _stateMachine.OnTagPlaced(tagId);
        RefreshFromState(IsScrubbing);
    }

    public void SimulateTagRemoved()
    {
        if (_rfidService is not null)
            _rfidService.SimulateTagRemoved();
        else
            _stateMachine.OnTagRemoved();
        RefreshFromState(IsScrubbing);
    }

    [RelayCommand]
    private void ReturnToLibraryBrowser()
    {
        NotifyUserActivity();
        _stateMachine.StopAndReturnToBrowser();
        RefreshFromState(IsScrubbing);
    }

    [RelayCommand]
    private void DismissError()
    {
        NotifyUserActivity();
        _stateMachine.DismissError();
        RefreshFromState(IsScrubbing);
    }

    [RelayCommand]
    private void DismissSleepTrainerPreview()
    {
        NotifyUserActivity();
        _stateMachine.DismissSleepTrainerPreview();
        RefreshFromState(IsScrubbing);
    }

    [RelayCommand]
    private void DismissSleepTrainerToBrowser()
    {
        NotifyUserActivity();
        _stateMachine.DismissSleepTrainerWakeOk();
        RefreshFromState(IsScrubbing);
    }

    [RelayCommand]
    private void CancelSpotifyLinking()
    {
        NotifyUserActivity();
        _stateMachine.CancelSpotifyLinking();
        RefreshFromState(IsScrubbing);
    }

    public void Dispose()
    {
        L.LocaleChanged -= OnLocaleChanged;
        _timer?.Stop();
        LibraryBrowser.Dispose();
        CoverBitmap?.Dispose();
        MascotBitmap?.Dispose();
        PairingQrBitmap?.Dispose();
    }
}
