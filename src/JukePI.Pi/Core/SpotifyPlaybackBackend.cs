using JukePI.Shared.Dtos;

namespace JukePI.Pi.Core;

public interface ISpotifyPlaybackBackend : IPlaybackBackend
{
    bool IsEnabled { get; }
    bool IsLinked { get; }
    bool IsLinking { get; }
    int LinkingRemainingSeconds { get; }
    string? AccountDisplayName { get; }
    string? LastErrorMessage { get; }

    void ApplySpotifyConfig(SpotifyConfigDto config, string deviceName);
    bool LoadSpotifyContext(string spotifyUri);
    bool StartLinking(int? timeoutSeconds = null, double? nowUnixSeconds = null);
    void CancelLinking();
    void Disconnect();
    void Tick(double? nowUnixSeconds = null);
    SpotifyRuntimeStatusDto GetRuntimeStatus(double? nowUnixSeconds = null);
}

/// <summary>
/// IPlaybackBackend implementation driving go-librespot via local loopback HTTP API.
/// Enforces VolumeScaler max_hardware_limit on every volume write and gates all operations on spotify.enabled.
/// </summary>
public sealed class SpotifyPlaybackBackend : ISpotifyPlaybackBackend, IDisposable
{
    private readonly ISpotifyProcessManager _processManager;
    private readonly ISpotifyDaemonClient _daemonClient;
    private readonly object _lock = new();

    private SpotifyConfigDto _config = new();
    private string _deviceName = "JukePI";
    private bool _isLinking;
    private double _linkingExpiresAt;
    private string? _activeContextUri;
    private string? _playbackState;
    private string? _lastErrorMessage;
    private string? _cachedAccountName;
    private double _virtualVolume;
    private int _maxHardwareLimit;
    private AudioNormalizationConfigDto _normalizationConfig;
    private PlaybackStatus _lastStatus = new();

    public string BackendName => "spotify";
    public int StartupVolume { get; }
    public double VirtualVolume
    {
        get { lock (_lock) return _virtualVolume; }
        set { lock (_lock) _virtualVolume = Math.Clamp(value, 0.0, 100.0); }
    }

    public int MaxHardwareLimit
    {
        get { lock (_lock) return _maxHardwareLimit; }
        set { lock (_lock) _maxHardwareLimit = Math.Clamp(value, 1, 100); }
    }

    public AudioNormalizationConfigDto NormalizationConfig
    {
        get { lock (_lock) return _normalizationConfig; }
        set { lock (_lock) _normalizationConfig = value ?? new AudioNormalizationConfigDto(); }
    }

    public bool IsRunning => _processManager.IsRunning;

    public bool IsEnabled { get { lock (_lock) return _config.Enabled; } }
    public bool IsLinked { get { lock (_lock) return _processManager.HasStoredCredentials(); } }
    public bool IsLinking { get { lock (_lock) return _isLinking; } }
    public string? AccountDisplayName
    {
        get
        {
            lock (_lock)
            {
                return _cachedAccountName ?? _processManager.ReadStoredAccountDisplayName();
            }
        }
    }

    public string? LastErrorMessage { get { lock (_lock) return _lastErrorMessage; } }

    public int LinkingRemainingSeconds
    {
        get
        {
            lock (_lock)
            {
                if (!_isLinking) return 0;
                return Math.Max(0, (int)Math.Ceiling(_linkingExpiresAt - NowUnixSeconds()));
            }
        }
    }

    public event Action<PlaybackStatus>? StateChanged;

    public SpotifyPlaybackBackend(
        ISpotifyProcessManager processManager,
        ISpotifyDaemonClient daemonClient,
        int startupVolume = 35,
        int maxHardwareLimit = 60,
        AudioNormalizationConfigDto? normalizationConfig = null)
    {
        _processManager = processManager;
        _daemonClient = daemonClient;
        StartupVolume = Math.Clamp(startupVolume, 0, 100);
        _virtualVolume = StartupVolume;
        _maxHardwareLimit = Math.Clamp(maxHardwareLimit, 1, 100);
        _normalizationConfig = normalizationConfig ?? new AudioNormalizationConfigDto();
    }

    public bool Start()
    {
        lock (_lock)
        {
            if (!_config.Enabled)
                return false;

            if (_processManager.HasStoredCredentials())
                return EnsureStoredDaemonRunningLocked();

            return false;
        }
    }

    public void StopBackend()
    {
        lock (_lock)
        {
            _isLinking = false;
            _linkingExpiresAt = 0.0;
            _activeContextUri = null;
            _playbackState = null;
        }
        _processManager.StopDaemon();
    }

    public void ApplySpotifyConfig(SpotifyConfigDto config, string deviceName)
    {
        var normalized = config ?? new SpotifyConfigDto();
        normalized.ClampAndNormalize();

        lock (_lock)
        {
            _config = normalized;
            _deviceName = string.IsNullOrWhiteSpace(deviceName) ? "JukePI" : deviceName.Trim();

            if (!_config.Enabled)
            {
                _isLinking = false;
                _linkingExpiresAt = 0.0;
                _activeContextUri = null;
                _playbackState = null;
                _lastErrorMessage = null;
                _processManager.StopDaemon();
                return;
            }

            if (_processManager.HasStoredCredentials() && !_isLinking)
            {
                _cachedAccountName = _processManager.ReadStoredAccountDisplayName() ?? _cachedAccountName;
                if (_processManager.IsLinkingModeActive)
                {
                    _processManager.StartDaemon(_config, _deviceName, linkingMode: false);
                }
            }
        }
    }

    public bool StartLinking(int? timeoutSeconds = null, double? nowUnixSeconds = null)
    {
        var now = nowUnixSeconds ?? NowUnixSeconds();
        lock (_lock)
        {
            if (!_config.Enabled)
            {
                _lastErrorMessage = "Spotify ist in den Einstellungen deaktiviert.";
                return false;
            }

            if (!_processManager.IsBinaryInstalled(_config.BinaryPath))
            {
                _lastErrorMessage = "go-librespot ist auf dieser Box nicht installiert.";
                return false;
            }

            var effectiveTimeout = timeoutSeconds.HasValue
                ? Math.Clamp(timeoutSeconds.Value, 30, 600)
                : _config.LinkingTimeoutSeconds;

            _lastErrorMessage = null;
            var started = _processManager.StartDaemon(_config, _deviceName, linkingMode: true);
            if (!started)
            {
                _isLinking = false;
                _linkingExpiresAt = 0.0;
                _lastErrorMessage = "Spotify-Verknüpfung konnte nicht gestartet werden.";
                return false;
            }

            _isLinking = true;
            _linkingExpiresAt = now + effectiveTimeout;
            return true;
        }
    }

    public void CancelLinking()
    {
        lock (_lock)
        {
            if (!_isLinking)
                return;

            _isLinking = false;
            _linkingExpiresAt = 0.0;
            if (_processManager.HasStoredCredentials())
            {
                _processManager.StartDaemon(_config, _deviceName, linkingMode: false);
            }
            else
            {
                _processManager.StopDaemon();
            }
        }
    }

    public void Disconnect()
    {
        lock (_lock)
        {
            _isLinking = false;
            _linkingExpiresAt = 0.0;
            _activeContextUri = null;
            _playbackState = null;
            _cachedAccountName = null;
            _lastErrorMessage = null;
        }
        _processManager.DeleteStoredCredentials();
    }

    public void Tick(double? nowUnixSeconds = null)
    {
        var now = nowUnixSeconds ?? NowUnixSeconds();
        lock (_lock)
        {
            if (!_config.Enabled)
                return;

            if (_isLinking)
            {
                if (_processManager.HasStoredCredentials())
                {
                    _isLinking = false;
                    _linkingExpiresAt = 0.0;
                    _lastErrorMessage = null;
                    _cachedAccountName = _processManager.ReadStoredAccountDisplayName() ?? _cachedAccountName;
                    _processManager.StartDaemon(_config, _deviceName, linkingMode: false);
                    return;
                }

                if (now >= _linkingExpiresAt)
                {
                    _isLinking = false;
                    _linkingExpiresAt = 0.0;
                    _processManager.StopDaemon();
                }
            }
        }
    }

    public bool LoadSpotifyContext(string spotifyUri)
    {
        if (string.IsNullOrWhiteSpace(spotifyUri))
            return false;

        int port;
        double virtualVol;
        int limit;

        lock (_lock)
        {
            if (!_config.Enabled || !_processManager.HasStoredCredentials())
                return false;

            if (!EnsureStoredDaemonRunningLocked())
            {
                _playbackState = "error";
                _lastErrorMessage = "Spotify-Dienst konnte nicht gestartet werden.";
                return false;
            }

            port = _config.ApiPort;
            virtualVol = _virtualVolume;
            limit = _maxHardwareLimit;
            _activeContextUri = spotifyUri;
            _playbackState = "connecting";
            _lastErrorMessage = null;
        }

        var realVol = VolumeScaler.VirtualToRealVolume(virtualVol, limit);
        _ = SendVolumeWithFallback(port, realVol);
        var ok = RunSync(() => _daemonClient.PlayContextAsync(port, spotifyUri));

        lock (_lock)
        {
            _playbackState = ok ? "playing" : "error";
            if (!ok)
                _lastErrorMessage = "Spotify konnte nicht gestartet werden (keine Internetverbindung?).";
        }
        return ok;
    }

    public void LoadAlbumFiles(IReadOnlyList<string> files, int startIndex = 0, double startTimePos = 0.0)
    {
        // Not used by Spotify backend; local playback uses MpvPlaybackBackend/WindowsPlaybackBackend.
    }

    public bool LoadAlarmFile(string filePath, bool loop = true) => false;

    public void ClearLoop() { }

    public bool LoadStream(string url, int connectTimeoutSeconds = 10)
        => LoadSpotifyContext(url);

    public void Play()
    {
        int port;
        string? contextUri;
        lock (_lock)
        {
            if (!_config.Enabled || !_processManager.HasStoredCredentials())
                return;

            if (!EnsureStoredDaemonRunningLocked())
                return;

            port = _config.ApiPort;
            contextUri = _activeContextUri;
        }

        var resumed = RunSync(() => _daemonClient.ResumeAsync(port));
        if (!resumed && !string.IsNullOrWhiteSpace(contextUri))
        {
            resumed = RunSync(() => _daemonClient.PlayContextAsync(port, contextUri));
        }

        lock (_lock)
        {
            _playbackState = resumed ? "playing" : "error";
        }
    }

    public void Pause()
    {
        int port;
        lock (_lock)
        {
            if (!_processManager.IsRunning)
            {
                _playbackState = "paused";
                return;
            }
            port = _config.ApiPort;
        }

        if (RunSync(() => _daemonClient.PauseAsync(port)))
        {
            lock (_lock) _playbackState = "paused";
        }
    }

    public void Stop()
    {
        int port;
        bool running;
        lock (_lock)
        {
            port = _config.ApiPort;
            running = _processManager.IsRunning;
            _activeContextUri = null;
            _playbackState = null;
        }

        if (running)
        {
            RunSync(() => _daemonClient.PauseAsync(port));
            _processManager.StopDaemon();
        }
    }

    public void NextTrack()
    {
        int port;
        lock (_lock)
        {
            if (!_processManager.IsRunning) return;
            port = _config.ApiPort;
        }
        RunSync(() => _daemonClient.NextAsync(port));
    }

    public void PrevTrack()
    {
        int port;
        lock (_lock)
        {
            if (!_processManager.IsRunning) return;
            port = _config.ApiPort;
        }
        RunSync(() => _daemonClient.PrevAsync(port));
    }

    public bool SelectTrack(int index, int? playlistCount = null) => false;

    public void SeekAbsolute(double targetSeconds)
    {
        int port;
        lock (_lock)
        {
            if (!_processManager.IsRunning) return;
            port = _config.ApiPort;
        }

        var ms = (long)Math.Max(0, Math.Round(targetSeconds * 1000.0));
        RunSync(() => _daemonClient.SeekAsync(port, ms));
    }

    public double SetVirtualVolume(double virtualVolume, int? maxHardwareLimit = null)
    {
        int port;
        bool shouldSend;
        double realVol;
        lock (_lock)
        {
            _virtualVolume = Math.Clamp(virtualVolume, 0.0, 100.0);
            if (maxHardwareLimit.HasValue)
                _maxHardwareLimit = Math.Clamp(maxHardwareLimit.Value, 1, 100);

            realVol = VolumeScaler.VirtualToRealVolume(_virtualVolume, _maxHardwareLimit);
            port = _config.ApiPort;
            shouldSend = _config.Enabled && _processManager.IsRunning;
        }

        if (shouldSend)
            SendVolumeWithFallback(port, realVol);

        return realVol;
    }

    public double AddVolume(int delta)
    {
        double next;
        lock (_lock)
        {
            next = Math.Clamp(_virtualVolume + delta, 0.0, 100.0);
        }
        return SetVirtualVolume(next);
    }

    public void ApplyNormalizationConfig(AudioNormalizationConfigDto config, bool isRadioActive = false, bool force = false)
    {
        lock (_lock)
        {
            _normalizationConfig = config ?? new AudioNormalizationConfigDto();
        }
    }

    public PlaybackStatus PollStatus(double fallbackTimePos = 0.0)
    {
        int port;
        double currentVirtual;
        lock (_lock)
        {
            if (!_config.Enabled || !_processManager.IsRunning)
                return _lastStatus with { TimePos = fallbackTimePos, Paused = true, IdleActive = true };

            port = _config.ApiPort;
            currentVirtual = _virtualVolume;
        }

        var raw = RunSync(() => _daemonClient.GetStatusAsync(port));
        if (raw is null)
        {
            lock (_lock)
            {
                return _lastStatus with { TimePos = fallbackTimePos, Paused = true, IdleActive = false };
            }
        }

        var status = new PlaybackStatus(
            TimePos: Math.Max(0.0, raw.PositionMs / 1000.0),
            Duration: Math.Max(0.0, raw.DurationMs / 1000.0),
            PlaylistPos: 0,
            MediaTitle: raw.TrackTitle,
            Artist: raw.TrackArtist,
            Album: raw.TrackAlbum,
            Volume: currentVirtual,
            Paused: raw.Paused || raw.Stopped,
            IcyTitle: null,
            PausedForCache: false,
            IdleActive: raw.Stopped,
            EofReached: false,
            MediaPath: raw.ContextUri);

        lock (_lock)
        {
            if (!string.IsNullOrWhiteSpace(raw.Username))
                _cachedAccountName = raw.Username;

            _playbackState = raw.Stopped ? null : (raw.Paused ? "paused" : "playing");
            _lastStatus = status;
        }

        StateChanged?.Invoke(status);
        return status;
    }

    public int? GetPlaylistCount() => 0;

    public double? GetTimePos()
    {
        lock (_lock) return _lastStatus.TimePos;
    }

    public int? GetPlaylistPos() => 0;

    public string? GetMediaPath()
    {
        lock (_lock) return _activeContextUri;
    }

    public SpotifyRuntimeStatusDto GetRuntimeStatus(double? nowUnixSeconds = null)
    {
        var now = nowUnixSeconds ?? NowUnixSeconds();
        lock (_lock)
        {
            var hasCreds = _processManager.HasStoredCredentials();
            var linkState = _isLinking
                ? "linking"
                : (hasCreds ? "linked" : "unlinked");
            var remaining = _isLinking
                ? Math.Max(0, (int)Math.Ceiling(_linkingExpiresAt - now))
                : 0;

            return new SpotifyRuntimeStatusDto
            {
                Enabled = _config.Enabled,
                BinaryInstalled = _processManager.IsBinaryInstalled(_config.BinaryPath),
                LinkState = linkState,
                LinkingRemainingSeconds = remaining,
                AccountDisplayName = hasCreds ? (_cachedAccountName ?? _processManager.ReadStoredAccountDisplayName()) : null,
                PlaybackState = _playbackState,
                ErrorMessage = _lastErrorMessage
            };
        }
    }

    private bool EnsureStoredDaemonRunningLocked()
    {
        if (_processManager.IsRunning && !_processManager.IsLinkingModeActive)
            return true;

        return _processManager.StartDaemon(_config, _deviceName, linkingMode: false);
    }

    private bool SendVolumeWithFallback(int port, double realVol)
    {
        var intVol = Math.Clamp((int)Math.Round(realVol), 0, 100);
        return RunSync(() => _daemonClient.SetVolumeAsync(port, intVol));
    }

    private static T RunSync<T>(Func<Task<T>> action)
        => Task.Run(action).GetAwaiter().GetResult();

    private static double NowUnixSeconds()
        => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    public void Dispose() => StopBackend();
}
