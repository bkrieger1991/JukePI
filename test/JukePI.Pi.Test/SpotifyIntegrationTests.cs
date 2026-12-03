using System.Text.Json;
using JukePI.Pi.Cloud;
using JukePI.Pi.Core;
using JukePI.Pi.UI;
using JukePI.Pi.UI.ViewModels;
using JukePI.Shared.Dtos;
using JukePI.Shared.Protocol;
using Xunit;

namespace JukePI.Pi.Test;

public sealed class SpotifyIntegrationTests : IDisposable
{
    private sealed class FakeMpvBackend : IPlaybackBackend
    {
        public string BackendName => "mpv-fake";
        public int StartupVolume => 35;
        public double VirtualVolume { get; set; } = 35.0;
        public int MaxHardwareLimit { get; set; } = 60;
        public AudioNormalizationConfigDto NormalizationConfig { get; set; } = new();
        public bool IsRunning => true;
        public int StopCount { get; private set; }
        public int LoadAlbumCount { get; private set; }
        public int LoadAlarmCount { get; private set; }
        public double LastRealVolumeSent { get; private set; }
        public PlaybackStatus NextStatus { get; set; } = new(TimePos: 5.0, Duration: 120.0);

        public event Action<PlaybackStatus>? StateChanged { add { } remove { } }
        public bool Start() => true;
        public void StopBackend() => StopCount++;
        public void LoadAlbumFiles(IReadOnlyList<string> files, int startIndex = 0, double startTimePos = 0.0) => LoadAlbumCount++;
        public bool LoadAlarmFile(string filePath, bool loop = true) { LoadAlarmCount++; return true; }
        public void ClearLoop() { }
        public bool LoadStream(string url, int connectTimeoutSeconds = 10) => true;
        public void Play() { }
        public void Pause() { }
        public void Stop() => StopCount++;
        public void NextTrack() { }
        public void PrevTrack() { }
        public bool SelectTrack(int index, int? playlistCount = null) => true;
        public void SeekAbsolute(double targetSeconds) { }
        public double SetVirtualVolume(double virtualVolume, int? maxHardwareLimit = null)
        {
            VirtualVolume = Math.Clamp(virtualVolume, 0.0, 100.0);
            if (maxHardwareLimit.HasValue) MaxHardwareLimit = maxHardwareLimit.Value;
            LastRealVolumeSent = VolumeScaler.VirtualToRealVolume(VirtualVolume, MaxHardwareLimit);
            return LastRealVolumeSent;
        }
        public double AddVolume(int delta) => SetVirtualVolume(VirtualVolume + delta);
        public void ApplyNormalizationConfig(AudioNormalizationConfigDto config, bool isRadioActive = false, bool force = false) { }
        public PlaybackStatus PollStatus(double fallbackTimePos = 0.0) => NextStatus;
        public int? GetPlaylistCount() => 1;
        public double? GetTimePos() => NextStatus.TimePos;
        public int? GetPlaylistPos() => 0;
        public string? GetMediaPath() => null;
    }

    private sealed class FakeSpotifyBackend : ISpotifyPlaybackBackend
    {
        public string BackendName => "spotify-fake";
        public int StartupVolume => 35;
        public double VirtualVolume { get; set; } = 35.0;
        public int MaxHardwareLimit { get; set; } = 60;
        public AudioNormalizationConfigDto NormalizationConfig { get; set; } = new();
        public bool IsRunning { get; private set; }
        public bool IsEnabled { get; private set; }
        public bool IsLinked { get; set; }
        public bool IsLinking { get; private set; }
        public int LinkingRemainingSeconds { get; private set; }
        public string? AccountDisplayName { get; set; } = "Familie";
        public string? LastErrorMessage { get; set; }
        public bool LoadShouldSucceed { get; set; } = true;

        public string? ActiveContextUri { get; private set; }
        public int PlayCount { get; private set; }
        public int PauseCount { get; private set; }
        public int StopCount { get; private set; }
        public int NextCount { get; private set; }
        public int PrevCount { get; private set; }
        public int DisconnectCount { get; private set; }
        public double LastRealVolumeSent { get; private set; }
        public PlaybackStatus StatusToReturn { get; set; } = new(TimePos: 14.0, Duration: 210.0, MediaTitle: "Spotify Song", Artist: "Spotify Artist", Album: "Spotify Album");

        public event Action<PlaybackStatus>? StateChanged { add { } remove { } }
        public bool Start() => IsEnabled && IsLinked;
        public void StopBackend() { IsRunning = false; IsLinking = false; }
        public void LoadAlbumFiles(IReadOnlyList<string> files, int startIndex = 0, double startTimePos = 0.0) { }
        public bool LoadAlarmFile(string filePath, bool loop = true) => false;
        public void ClearLoop() { }
        public bool LoadStream(string url, int connectTimeoutSeconds = 10) => LoadSpotifyContext(url);

        public void ApplySpotifyConfig(SpotifyConfigDto config, string deviceName)
        {
            IsEnabled = config.Enabled;
            if (!IsEnabled)
            {
                IsLinking = false;
                LinkingRemainingSeconds = 0;
                IsRunning = false;
                ActiveContextUri = null;
            }
        }

        public bool LoadSpotifyContext(string spotifyUri)
        {
            if (!IsEnabled || !IsLinked || !LoadShouldSucceed)
                return false;
            ActiveContextUri = spotifyUri;
            IsRunning = true;
            return true;
        }

        public bool StartLinking(int? timeoutSeconds = null, double? nowUnixSeconds = null)
        {
            if (!IsEnabled)
            {
                LastErrorMessage = "Spotify ist deaktiviert.";
                return false;
            }
            IsLinking = true;
            LinkingRemainingSeconds = timeoutSeconds ?? 300;
            return true;
        }

        public void CancelLinking()
        {
            IsLinking = false;
            LinkingRemainingSeconds = 0;
        }

        public void Disconnect()
        {
            DisconnectCount++;
            IsLinked = false;
            IsLinking = false;
            LinkingRemainingSeconds = 0;
            ActiveContextUri = null;
            IsRunning = false;
        }

        public void Tick(double? nowUnixSeconds = null) { }

        public SpotifyRuntimeStatusDto GetRuntimeStatus(double? nowUnixSeconds = null) => new()
        {
            Enabled = IsEnabled,
            BinaryInstalled = true,
            LinkState = IsLinking ? "linking" : (IsLinked ? "linked" : "unlinked"),
            LinkingRemainingSeconds = LinkingRemainingSeconds,
            AccountDisplayName = IsLinked ? AccountDisplayName : null,
            PlaybackState = IsRunning ? "playing" : null,
            ErrorMessage = LastErrorMessage
        };

        public void Play() { PlayCount++; IsRunning = true; }
        public void Pause() => PauseCount++;
        public void Stop() { StopCount++; ActiveContextUri = null; IsRunning = false; }
        public void NextTrack() => NextCount++;
        public void PrevTrack() => PrevCount++;
        public bool SelectTrack(int index, int? playlistCount = null) => false;
        public void SeekAbsolute(double targetSeconds) { }

        public double SetVirtualVolume(double virtualVolume, int? maxHardwareLimit = null)
        {
            VirtualVolume = Math.Clamp(virtualVolume, 0.0, 100.0);
            if (maxHardwareLimit.HasValue) MaxHardwareLimit = maxHardwareLimit.Value;
            LastRealVolumeSent = VolumeScaler.VirtualToRealVolume(VirtualVolume, MaxHardwareLimit);
            return LastRealVolumeSent;
        }

        public double AddVolume(int delta) => SetVirtualVolume(VirtualVolume + delta);
        public void ApplyNormalizationConfig(AudioNormalizationConfigDto config, bool isRadioActive = false, bool force = false) { }
        public PlaybackStatus PollStatus(double fallbackTimePos = 0.0) => StatusToReturn;
        public int? GetPlaylistCount() => 0;
        public double? GetTimePos() => StatusToReturn.TimePos;
        public int? GetPlaylistPos() => 0;
        public string? GetMediaPath() => ActiveContextUri;
    }

    private readonly string _tempRoot;

    public SpotifyIntegrationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"jukepi_spotify_int_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    private (StateMachine Fsm, ConfigManager Cfg, LibraryScanner Lib, FakeMpvBackend Mpv, FakeSpotifyBackend Spotify) CreateHarness(bool spotifyEnabled, bool spotifyLinked)
    {
        var musicDir = Path.Combine(_tempRoot, "music");
        var localDir = Path.Combine(musicDir, "local");
        var spotDir = Path.Combine(musicDir, "spotify");
        Directory.CreateDirectory(localDir);
        Directory.CreateDirectory(spotDir);

        File.WriteAllText(Path.Combine(localDir, "01.mp3"), "audio");
        File.WriteAllText(Path.Combine(localDir, "album.json"), """
            { "album_id": "loc-1", "tag_id": "111", "titel": "Lokales Album", "interpret": "Band" }
            """);

        File.WriteAllText(Path.Combine(spotDir, "album.json"), """
            { "album_id": "sp-1", "tag_id": "222", "titel": "Spotify Playlist", "interpret": "Spotify", "type": "spotify", "spotify_uri": "spotify:playlist:37i9dQZF1DXcBWIGoYBM5M" }
            """);

        var cfgMgr = new ConfigManager(Path.Combine(_tempRoot, "config.json"));
        cfgMgr.UpdateFromJson($$"""
            {
              "volume": { "startup_volume": 40, "max_hardware_limit": 60 },
              "spotify": { "enabled": {{(spotifyEnabled ? "true" : "false")}} }
            }
            """);

        var lib = new LibraryScanner(musicDir);
        lib.Scan();

        var mpv = new FakeMpvBackend();
        var spotify = new FakeSpotifyBackend { IsLinked = spotifyLinked };
        var fsm = new StateMachine(
            cfgMgr,
            lib,
            mpv,
            alarmManager: new AlarmManager(Path.Combine(_tempRoot, "alarms.json"), Path.Combine(_tempRoot, "alarms")),
            announcementManager: new AnnouncementManager(Path.Combine(_tempRoot, "ann"), Path.Combine(_tempRoot, "piper")),
            spotifyBackend: spotify);

        return (fsm, cfgMgr, lib, mpv, spotify);
    }

    [Fact]
    public void StateMachine_GatesSpotifyPlaybackAndArbitratesAudioDevices()
    {
        // Disabled -> friendly German error
        var (fsmDisabled, _, _, _, _) = CreateHarness(spotifyEnabled: false, spotifyLinked: true);
        fsmDisabled.OnTagPlaced("222", now: 1000);
        Assert.False(fsmDisabled.IsPlaying);
        Assert.Equal(PiUiStrings.SpotifyDisabledError, fsmDisabled.ErrorMessage);
        Assert.Equal(ScreenMode.Error, fsmDisabled.GetScreenMode(1000));

        // Enabled but unlinked -> friendly German error
        var (fsmUnlinked, _, _, _, _) = CreateHarness(spotifyEnabled: true, spotifyLinked: false);
        fsmUnlinked.OnTagPlaced("222", now: 1000);
        Assert.False(fsmUnlinked.IsPlaying);
        Assert.Equal(PiUiStrings.SpotifyNotLinkedError, fsmUnlinked.ErrorMessage);

        // Enabled & linked -> stops mpv, starts Spotify, applies volume cap, and switches cleanly back to local
        var (fsm, _, _, mpv, spotify) = CreateHarness(spotifyEnabled: true, spotifyLinked: true);
        fsm.OnTagPlaced("111", now: 1000);
        Assert.True(fsm.IsPlaying);
        Assert.Equal(1, mpv.LoadAlbumCount);

        var stopCountBeforeSpotify = mpv.StopCount;
        fsm.OnTagPlaced("222", now: 1010);
        Assert.True(fsm.IsPlaying);
        Assert.Equal(stopCountBeforeSpotify + 1, mpv.StopCount);
        Assert.Equal("spotify:playlist:37i9dQZF1DXcBWIGoYBM5M", spotify.ActiveContextUri);
        Assert.Equal(24.0, spotify.LastRealVolumeSent); // 40% * 60% = 24%

        // Poll updates track info from Spotify backend
        fsm.Update(now: 1011);
        Assert.Equal("Spotify Song", fsm.TrackTitle);
        Assert.Equal("Spotify Artist", fsm.TrackArtist);

        // Switching back to local stops Spotify first
        var spotifyStopsBeforeLocal = spotify.StopCount;
        fsm.OnTagPlaced("111", now: 1020);
        Assert.Equal(spotifyStopsBeforeLocal + 1, spotify.StopCount);
        Assert.Equal(2, mpv.LoadAlbumCount);
    }

    [Fact]
    public void StateMachine_InterruptsAndResumesSpotifyOnAnnouncementAndHonorsSleepTimer()
    {
        var (fsm, _, _, mpv, spotify) = CreateHarness(spotifyEnabled: true, spotifyLinked: true);
        fsm.OnTagPlaced("222", now: 1000);
        Assert.True(fsm.IsPlaying);

        // Announcement pauses Spotify, plays on mpv, and resumes Spotify when dismissed
        fsm.TriggerAnnouncement("Abendessen!", audioFiles: null, resumePlayback: true, now: 1005);
        Assert.Equal(1, spotify.PauseCount);
        Assert.False(fsm.IsPlaying);

        fsm.DismissAnnouncement(now: 1008);
        Assert.Equal(1, spotify.PlayCount);
        Assert.True(fsm.IsPlaying);

        // Sleep timer fades volume on Spotify, pauses on expiry, and suppresses auto-resume while tag remains
        fsm.SetSleepTimer(1, now: 2000);
        fsm.Update(now: 2045); // inside fade window
        Assert.True(spotify.LastRealVolumeSent < 24.0);

        fsm.Update(now: 2061); // expired
        Assert.False(fsm.IsPlaying);
        Assert.Equal(2, spotify.PauseCount);

        fsm.OnTagPlaced("222", now: 2065);
        Assert.False(fsm.IsPlaying);
    }

    [Fact]
    public void CommandHandler_AndMainViewModel_HandleSpotifyLinkingCommandsAndOverlay()
    {
        var (fsm, cfgMgr, lib, _, spotify) = CreateHarness(spotifyEnabled: true, spotifyLinked: true);
        var handler = new CommandHandler(cfgMgr, lib, fsm, fsm.AlarmManager, fsm.AnnouncementManager);
        using var vm = new MainViewModel(fsm, startTimer: false);

        var startAck = handler.HandleCommand(DeviceEnvelope.CreateCommand(DeviceActions.SpotifyStartLinking, new { timeout_seconds = 180 }));
        Assert.True(startAck.Ok);
        Assert.Equal("linking", fsm.GetSpotifyStatus().LinkState);

        vm.RefreshFromState(false, nowUnixSeconds: 1000);
        Assert.True(vm.IsSpotifyLinkingVisible);
        Assert.Contains("03:00", vm.SpotifyLinkingCountdown);

        vm.CancelSpotifyLinkingCommand.Execute(null);
        Assert.False(vm.IsSpotifyLinkingVisible);
        Assert.Equal("linked", fsm.GetSpotifyStatus().LinkState);

        var discAck = handler.HandleCommand(DeviceEnvelope.CreateCommand(DeviceActions.SpotifyDisconnect));
        Assert.True(discAck.Ok);
        Assert.Equal(1, spotify.DisconnectCount);
        Assert.Equal("unlinked", fsm.GetSpotifyStatus().LinkState);
    }

    [Fact]
    public void LibraryBrowserViewModel_HidesSpotifyItemsAndFilterWhenDisabled()
    {
        var (_, _, lib, _, _) = CreateHarness(spotifyEnabled: false, spotifyLinked: false);
        var entries = lib.GetLibraryEntries();

        using var browser = new LibraryBrowserViewModel(_ => { });
        browser.Refresh(entries, spotifyEnabled: false);
        Assert.False(browser.IsSpotifyEnabled);
        Assert.Single(browser.Items);
        Assert.Equal("Lokales Album", browser.Items[0].Title);

        browser.Refresh(entries, spotifyEnabled: true);
        Assert.True(browser.IsSpotifyEnabled);
        Assert.Equal(2, browser.Items.Count);

        browser.SetFilter(LibraryBrowserFilter.Spotify);
        var item = Assert.Single(browser.Items);
        Assert.True(item.IsSpotify);
        Assert.Equal(PiUiStrings.BrowserBadgeSpotify, item.TypeBadge);
    }

    [Fact]
    public void ErrorView_DismissErrorCommand_VisibleOnlyWhenTilesDisabled_AndReturnsToBrowser()
    {
        var (fsm, cfgMgr, lib, _, _) = CreateHarness(spotifyEnabled: true, spotifyLinked: false);
        cfgMgr.UpdateFromJson("{\"ui\":{\"tiles_enabled\":false}}");
        using var vm = new MainViewModel(fsm, startTimer: false);

        var spotifyAlbum = lib.GetLibraryEntries().Single(a => a.IsSpotify);
        Assert.False(fsm.StartItem(spotifyAlbum, now: 1000));
        vm.RefreshFromState(false, nowUnixSeconds: 1000);

        Assert.True(vm.IsErrorVisible);
        Assert.True(vm.CanDismissError);
        Assert.Equal(PiUiStrings.SpotifyNotLinkedError, vm.ErrorDetailText);

        vm.DismissErrorCommand.Execute(null);
        Assert.False(vm.IsErrorVisible);
        Assert.True(vm.IsLibraryBrowserVisible);
        Assert.Equal(ScreenMode.LibraryBrowser, fsm.GetScreenMode(1001));

        // When RFID tiles mode is re-enabled, CanDismissError must be false
        cfgMgr.UpdateFromJson("{\"ui\":{\"tiles_enabled\":true}}");
        vm.RefreshFromState(false, nowUnixSeconds: 1002);
        Assert.False(vm.CanDismissError);
    }
}
