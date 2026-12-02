using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using JukePI.Shared.Dtos;

namespace JukePI.Pi.Core;

/// <summary>
/// Windows-native audio and web-radio playback backend powered by NAudio (MediaFoundation + WASAPI).
/// Requires no external executables (such as mpv or ffmpeg) during local Windows development.
/// </summary>
public sealed class WindowsPlaybackBackend : IPlaybackBackend, IDisposable
{
    private readonly object _lock = new();
    private WasapiOut? _output;
    private MediaFoundationReader? _reader;
    private VolumeSampleProvider? _volumeProvider;

    private List<string> _playlist = [];
    private int _playlistIndex;
    private string? _currentPath;
    private string? _currentTitle;
    private bool _isStream;
    private bool _loopCurrentFile;
    private bool _isRunning;
    private bool _isPaused = true;
    private bool _pausedForCache;
    private bool _idleActive = true;
    private bool _eofReached;
    private double _lastTimePos;
    private double _lastDuration;
    private long _generation;
    private PlaybackStatus? _lastObservedState;

    public string BackendName => "windows-wasapi";
    public int StartupVolume { get; }
    public double VirtualVolume { get; set; }
    public int MaxHardwareLimit { get; set; }
    public AudioNormalizationConfigDto NormalizationConfig { get; set; }
    public bool IsRunning => _isRunning;

    public event Action<PlaybackStatus>? StateChanged;

    public WindowsPlaybackBackend(
        int startupVolume = 35,
        int maxHardwareLimit = 100,
        AudioNormalizationConfigDto? normalizationConfig = null)
    {
        StartupVolume = Math.Clamp(startupVolume, 0, 100);
        VirtualVolume = StartupVolume;
        MaxHardwareLimit = Math.Clamp(maxHardwareLimit, 1, 100);
        NormalizationConfig = normalizationConfig ?? new AudioNormalizationConfigDto();
    }

    public bool Start()
    {
        lock (_lock)
        {
            _isRunning = true;
            return true;
        }
    }

    public void StopBackend()
    {
        WasapiOut? oldOut;
        MediaFoundationReader? oldReader;

        lock (_lock)
        {
            _isRunning = false;
            DetachForStopLocked(out oldOut, out oldReader);
        }

        DisposeDetached(oldOut, oldReader);
    }

    public void Dispose() => StopBackend();

    public void LoadAlbumFiles(IReadOnlyList<string> files, int startIndex = 0, double startTimePos = 0.0)
    {
        if (files.Count == 0)
            return;

        string path;
        long capturedGen;
        WasapiOut? oldOut;
        MediaFoundationReader? oldReader;

        lock (_lock)
        {
            _isRunning = true;
            var cleaned = files.Where(f => !string.IsNullOrWhiteSpace(f)).ToList();
            if (cleaned.Count == 0)
                return;

            _playlist = cleaned;
            _playlistIndex = Math.Clamp(startIndex, 0, _playlist.Count - 1);
            _loopCurrentFile = false;
            _isStream = false;
            path = _playlist[_playlistIndex];
            PrepareTrackOpenLocked(path, Math.Max(0.0, startTimePos), out capturedGen, out oldOut, out oldReader);
        }

        DisposeDetached(oldOut, oldReader);
        OpenAndStart(path, Math.Max(0.0, startTimePos), capturedGen);
        NotifyIfStateChanged(PollStatus());
    }

    public bool LoadAlarmFile(string filePath, bool loop = true)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return false;

        long capturedGen;
        WasapiOut? oldOut;
        MediaFoundationReader? oldReader;

        lock (_lock)
        {
            _isRunning = true;
            _playlist = [filePath];
            _playlistIndex = 0;
            _loopCurrentFile = loop;
            _isStream = false;
            PrepareTrackOpenLocked(filePath, 0.0, out capturedGen, out oldOut, out oldReader);
        }

        DisposeDetached(oldOut, oldReader);
        OpenAndStart(filePath, 0.0, capturedGen);
        NotifyIfStateChanged(PollStatus());
        return true;
    }

    public void ClearLoop()
    {
        lock (_lock)
        {
            _loopCurrentFile = false;
        }
    }

    public bool LoadStream(string url, int connectTimeoutSeconds = 10)
    {
        _ = connectTimeoutSeconds;
        if (!LibraryHelpers.IsValidStreamUrl(url))
            return false;

        var cleanUrl = url.Trim();
        long capturedGen;
        WasapiOut? oldOut;
        MediaFoundationReader? oldReader;

        lock (_lock)
        {
            _isRunning = true;
            DetachAudioResourcesLocked(out oldOut, out oldReader);
            capturedGen = Interlocked.Read(ref _generation);
            _playlist = [cleanUrl];
            _playlistIndex = 0;
            _currentPath = cleanUrl;
            _currentTitle = null;
            _loopCurrentFile = false;
            _isStream = true;
            _isPaused = false;
            _pausedForCache = true;
            _idleActive = false;
            _eofReached = false;
            _lastTimePos = 0.0;
            _lastDuration = 0.0;
        }

        _ = Task.Run(() =>
        {
            DisposeDetached(oldOut, oldReader);
            OpenStreamAsync(cleanUrl, capturedGen);
        });
        return true;
    }

    public void Play()
    {
        lock (_lock)
        {
            _isPaused = false;
            if (_output is not null)
            {
                try { _output.Play(); } catch { }
            }
        }
    }

    public void Pause()
    {
        lock (_lock)
        {
            _isPaused = true;
            if (_output is not null)
            {
                try { _output.Pause(); } catch { }
            }
        }
    }

    public void Stop()
    {
        WasapiOut? oldOut;
        MediaFoundationReader? oldReader;

        lock (_lock)
        {
            DetachForStopLocked(out oldOut, out oldReader);
        }

        DisposeDetached(oldOut, oldReader);
    }

    public void NextTrack() => StepPlaylist(delta: 1);

    public void PrevTrack() => StepPlaylist(delta: -1);

    public bool SelectTrack(int index, int? playlistCount = null)
    {
        string path;
        long capturedGen;
        WasapiOut? oldOut;
        MediaFoundationReader? oldReader;

        lock (_lock)
        {
            var count = playlistCount is > 0 ? playlistCount.Value : _playlist.Count;
            if (count <= 0 || _playlist.Count == 0)
                return false;

            var target = Math.Clamp(index, 0, Math.Min(count, _playlist.Count) - 1);
            _playlistIndex = target;
            _loopCurrentFile = false;
            _isStream = false;
            path = _playlist[_playlistIndex];
            PrepareTrackOpenLocked(path, 0.0, out capturedGen, out oldOut, out oldReader);
        }

        DisposeDetached(oldOut, oldReader);
        OpenAndStart(path, 0.0, capturedGen);
        NotifyIfStateChanged(PollStatus());
        return true;
    }

    public void SeekAbsolute(double targetSeconds)
    {
        lock (_lock)
        {
            var clamped = Math.Max(0.0, targetSeconds);
            _lastTimePos = clamped;
            if (_reader is null || _isStream)
                return;

            try
            {
                if (_reader.CanSeek)
                {
                    var total = _reader.TotalTime.TotalSeconds;
                    var bounded = total > 0.0 ? Math.Clamp(clamped, 0.0, total) : clamped;
                    _reader.CurrentTime = TimeSpan.FromSeconds(bounded);
                    _lastTimePos = bounded;
                }
            }
            catch
            {
                // Ignore seek failures on unsupported containers
            }
        }
    }

    public double SetVirtualVolume(double virtualVolume, int? maxHardwareLimit = null)
    {
        lock (_lock)
        {
            if (maxHardwareLimit.HasValue)
                MaxHardwareLimit = Math.Clamp(maxHardwareLimit.Value, 1, 100);

            VirtualVolume = Math.Clamp(virtualVolume, 0.0, 100.0);
            var realVolume = VolumeScaler.VirtualToRealVolume(VirtualVolume, MaxHardwareLimit);
            ApplyVolumeGainLocked(realVolume);
            return realVolume;
        }
    }

    public double AddVolume(int delta) => SetVirtualVolume(VirtualVolume + delta);

    public void ApplyNormalizationConfig(AudioNormalizationConfigDto config, bool isRadioActive = false, bool force = false)
    {
        _ = isRadioActive;
        _ = force;
        lock (_lock)
        {
            NormalizationConfig = config;
        }
    }

    public PlaybackStatus PollStatus(double fallbackTimePos = 0.0)
    {
        PlaybackStatus status;
        lock (_lock)
        {
            UpdatePositionsFromReaderLocked(fallbackTimePos);
            var realVol = VolumeScaler.VirtualToRealVolume(VirtualVolume, MaxHardwareLimit);
            status = new PlaybackStatus(
                TimePos: _lastTimePos,
                Duration: _lastDuration,
                PlaylistPos: _playlistIndex,
                MediaTitle: _currentTitle,
                Artist: null,
                Album: null,
                Volume: realVol,
                Paused: _isPaused,
                IcyTitle: null,
                PausedForCache: _pausedForCache,
                IdleActive: _idleActive,
                EofReached: _eofReached,
                MediaPath: _currentPath);
        }

        NotifyIfStateChanged(status);
        return status;
    }

    public int? GetPlaylistCount()
    {
        lock (_lock)
            return _playlist.Count;
    }

    public double? GetTimePos()
    {
        lock (_lock)
        {
            UpdatePositionsFromReaderLocked(_lastTimePos);
            return _lastTimePos;
        }
    }

    public int? GetPlaylistPos()
    {
        lock (_lock)
            return _playlistIndex;
    }

    public string? GetMediaPath()
    {
        lock (_lock)
            return _currentPath;
    }

    private void StepPlaylist(int delta)
    {
        string path;
        long capturedGen;
        WasapiOut? oldOut;
        MediaFoundationReader? oldReader;

        lock (_lock)
        {
            if (_isStream || _playlist.Count == 0)
                return;

            _playlistIndex = Math.Clamp(_playlistIndex + delta, 0, _playlist.Count - 1);
            _loopCurrentFile = false;
            path = _playlist[_playlistIndex];
            PrepareTrackOpenLocked(path, 0.0, out capturedGen, out oldOut, out oldReader);
        }

        DisposeDetached(oldOut, oldReader);
        OpenAndStart(path, 0.0, capturedGen);
        NotifyIfStateChanged(PollStatus());
    }

    private void PrepareTrackOpenLocked(
        string path,
        double startTimePos,
        out long capturedGen,
        out WasapiOut? oldOut,
        out MediaFoundationReader? oldReader)
    {
        DetachAudioResourcesLocked(out oldOut, out oldReader);
        capturedGen = Interlocked.Read(ref _generation);
        _isPaused = false;
        _pausedForCache = false;
        _idleActive = false;
        _eofReached = false;
        _currentPath = path;
        _currentTitle = LibraryHelpers.DeriveTrackTitleFromFilename(path);
        _lastTimePos = startTimePos;
        _lastDuration = 0.0;
    }

    private void OpenAndStart(string path, double startTimePos, long capturedGen)
    {
        if (capturedGen != Interlocked.Read(ref _generation))
            return;

        MediaFoundationReader? reader = null;
        WasapiOut? output = null;
        VolumeSampleProvider? volumeProvider = null;

        try
        {
            reader = new MediaFoundationReader(path);
            var boundedPos = startTimePos;
            var duration = 0.0;

            var total = reader.TotalTime.TotalSeconds;
            if (double.IsFinite(total) && total > 0.0)
                duration = total;

            if (startTimePos > 0.0 && reader.CanSeek)
            {
                boundedPos = duration > 0.0 ? Math.Clamp(startTimePos, 0.0, duration) : startTimePos;
                reader.CurrentTime = TimeSpan.FromSeconds(boundedPos);
            }

            CreateOutputWithoutSyncContext(reader, capturedGen, out output, out volumeProvider);

            bool shouldDisposeNew;
            lock (_lock)
            {
                shouldDisposeNew = capturedGen != Interlocked.Read(ref _generation) || !_isRunning;
                if (!shouldDisposeNew)
                {
                    var realVol = VolumeScaler.VirtualToRealVolume(VirtualVolume, MaxHardwareLimit);
                    volumeProvider.Volume = (float)Math.Clamp(realVol / 100.0, 0.0, 1.0);
                    _reader = reader;
                    _volumeProvider = volumeProvider;
                    _output = output;
                    _lastTimePos = boundedPos;
                    _lastDuration = duration;
                    if (!_isPaused)
                        output.Play();
                }
            }

            if (shouldDisposeNew)
                DisposeDetached(output, reader);
        }
        catch
        {
            DisposeDetached(output, reader);
            lock (_lock)
            {
                if (capturedGen == Interlocked.Read(ref _generation))
                {
                    _eofReached = true;
                    _idleActive = true;
                    _isPaused = true;
                }
            }
        }
    }

    private void OpenStreamAsync(string cleanUrl, long capturedGen)
    {
        if (capturedGen != Interlocked.Read(ref _generation))
            return;

        MediaFoundationReader? reader = null;
        WasapiOut? output = null;
        VolumeSampleProvider? volumeProvider = null;

        try
        {
            reader = new MediaFoundationReader(cleanUrl);
            CreateOutputWithoutSyncContext(reader, capturedGen, out output, out volumeProvider);

            bool shouldDisposeNew;
            lock (_lock)
            {
                shouldDisposeNew = capturedGen != Interlocked.Read(ref _generation) || !_isRunning;
                if (!shouldDisposeNew)
                {
                    var realVol = VolumeScaler.VirtualToRealVolume(VirtualVolume, MaxHardwareLimit);
                    volumeProvider.Volume = (float)Math.Clamp(realVol / 100.0, 0.0, 1.0);
                    _reader = reader;
                    _volumeProvider = volumeProvider;
                    _output = output;
                    _pausedForCache = false;
                    _idleActive = false;
                    _eofReached = false;
                    _currentTitle = null;
                    if (!_isPaused)
                        output.Play();
                }
            }

            if (shouldDisposeNew)
                DisposeDetached(output, reader);
        }
        catch
        {
            DisposeDetached(output, reader);
            lock (_lock)
            {
                if (capturedGen != Interlocked.Read(ref _generation))
                    return;

                _pausedForCache = false;
                _eofReached = true;
                _idleActive = true;
                _isPaused = true;
            }
        }

        NotifyIfStateChanged(PollStatus());
    }

    private void CreateOutputWithoutSyncContext(
        MediaFoundationReader reader,
        long capturedGen,
        out WasapiOut output,
        out VolumeSampleProvider volumeProvider)
    {
        volumeProvider = new VolumeSampleProvider(reader.ToSampleProvider());
        var realVol = VolumeScaler.VirtualToRealVolume(VirtualVolume, MaxHardwareLimit);
        volumeProvider.Volume = (float)Math.Clamp(realVol / 100.0, 0.0, 1.0);

        // Clear SynchronizationContext so PlaybackStopped runs on a background thread and never marshals synchronously to the UI thread.
        var prevContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            output = new WasapiOut(AudioClientShareMode.Shared, latency: 100);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prevContext);
        }

        output.PlaybackStopped += (_, args) => OnPlaybackStopped(capturedGen, args.Exception is not null);
        output.Init(volumeProvider);
    }

    private void OnPlaybackStopped(long capturedGen, bool hadError)
    {
        if (capturedGen != Interlocked.Read(ref _generation))
            return;

        string? nextPath = null;
        long nextGen = 0;
        WasapiOut? oldOut = null;
        MediaFoundationReader? oldReader = null;
        bool emitEndedState = false;

        lock (_lock)
        {
            if (capturedGen != Interlocked.Read(ref _generation) || !_isRunning)
                return;

            if (_loopCurrentFile && !string.IsNullOrEmpty(_currentPath) && !hadError)
            {
                nextPath = _currentPath;
                PrepareTrackOpenLocked(nextPath, 0.0, out nextGen, out oldOut, out oldReader);
            }
            else if (!_isStream && !hadError && (_playlistIndex + 1) < _playlist.Count)
            {
                _playlistIndex++;
                nextPath = _playlist[_playlistIndex];
                PrepareTrackOpenLocked(nextPath, 0.0, out nextGen, out oldOut, out oldReader);
            }
            else
            {
                _eofReached = true;
                _idleActive = true;
                _isPaused = true;
                _pausedForCache = false;
                emitEndedState = true;
            }
        }

        if (nextPath is not null)
        {
            _ = Task.Run(() =>
            {
                DisposeDetached(oldOut, oldReader);
                OpenAndStart(nextPath, 0.0, nextGen);
                NotifyIfStateChanged(PollStatus());
            });
        }
        else if (emitEndedState)
        {
            NotifyIfStateChanged(PollStatus());
        }
    }

    private void DetachForStopLocked(out WasapiOut? output, out MediaFoundationReader? reader)
    {
        DetachAudioResourcesLocked(out output, out reader);
        _isPaused = true;
        _pausedForCache = false;
        _idleActive = true;
        _eofReached = false;
    }

    private void DetachAudioResourcesLocked(out WasapiOut? output, out MediaFoundationReader? reader)
    {
        Interlocked.Increment(ref _generation);
        output = _output;
        reader = _reader;
        _output = null;
        _reader = null;
        _volumeProvider = null;
    }

    private static void DisposeDetached(WasapiOut? output, MediaFoundationReader? reader)
    {
        if (output is not null)
        {
            try { output.Stop(); } catch { }
            try { output.Dispose(); } catch { }
        }

        if (reader is not null)
        {
            try { reader.Dispose(); } catch { }
        }
    }

    private void ApplyVolumeGainLocked(double realVolume)
    {
        if (_volumeProvider is not null)
            _volumeProvider.Volume = (float)Math.Clamp(realVolume / 100.0, 0.0, 1.0);
    }

    private void UpdatePositionsFromReaderLocked(double fallbackTimePos)
    {
        if (_reader is null)
        {
            _lastTimePos = Math.Max(0.0, _lastTimePos > 0.0 ? _lastTimePos : fallbackTimePos);
            return;
        }

        try
        {
            var cur = _reader.CurrentTime.TotalSeconds;
            if (double.IsFinite(cur) && cur >= 0.0)
                _lastTimePos = cur;

            var total = _reader.TotalTime.TotalSeconds;
            _lastDuration = !_isStream && double.IsFinite(total) && total > 0.0 ? total : 0.0;
        }
        catch
        {
            _lastTimePos = Math.Max(0.0, fallbackTimePos);
        }
    }

    private void NotifyIfStateChanged(PlaybackStatus status)
    {
        bool changed;
        lock (_lock)
        {
            var prev = _lastObservedState;
            changed = prev is null ||
                      prev.Paused != status.Paused ||
                      prev.PlaylistPos != status.PlaylistPos ||
                      prev.IdleActive != status.IdleActive ||
                      prev.EofReached != status.EofReached ||
                      !string.Equals(prev.MediaTitle, status.MediaTitle, StringComparison.Ordinal);

            if (changed)
                _lastObservedState = status;
        }

        if (changed)
            StateChanged?.Invoke(status);
    }
}
