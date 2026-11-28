using System.Text.Json;
using System.Text.Json.Serialization;
using JukePI.Shared.Dtos;
using JukePI.Shared.Json;

namespace JukePI.Pi.Core;

public sealed class AlbumStatisticsDocument
{
    [JsonPropertyName("version")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("tag_id")]
    public string TagId { get; set; } = string.Empty;

    [JsonPropertyName("titel")]
    public string Titel { get; set; } = string.Empty;

    [JsonPropertyName("interpret")]
    public string Interpret { get; set; } = string.Empty;

    [JsonPropertyName("album_stats")]
    public AlbumStatsSummaryDto AlbumStats { get; set; } = new();

    [JsonPropertyName("tracks")]
    public Dictionary<string, TrackStatsDto> Tracks { get; set; } = new(StringComparer.Ordinal);

    public AlbumStatisticsDocument Clone() => new()
    {
        Version = Version,
        TagId = TagId,
        Titel = Titel,
        Interpret = Interpret,
        AlbumStats = new AlbumStatsSummaryDto
        {
            PlayCount = AlbumStats.PlayCount,
            CompletedCount = AlbumStats.CompletedCount,
            TotalListenSeconds = AlbumStats.TotalListenSeconds,
            FirstPlayedAt = AlbumStats.FirstPlayedAt,
            LastPlayedAt = AlbumStats.LastPlayedAt
        },
        Tracks = Tracks.ToDictionary(
            kvp => kvp.Key,
            kvp => new TrackStatsDto
            {
                TrackIndex = kvp.Value.TrackIndex,
                Filename = kvp.Value.Filename,
                PlayCount = kvp.Value.PlayCount,
                CompletedCount = kvp.Value.CompletedCount,
                SkippedCount = kvp.Value.SkippedCount,
                AbortedCount = kvp.Value.AbortedCount,
                TotalListenSeconds = kvp.Value.TotalListenSeconds,
                LastPlayedAt = kvp.Value.LastPlayedAt
            },
            StringComparer.Ordinal)
    };

    public static AlbumStatisticsDocument ParseOrInitialize(string? json, Album? album = null)
    {
        var dto = AlbumStatisticsDocumentDto.ParseOrDefault(json);
        var doc = new AlbumStatisticsDocument
        {
            Version = 1,
            TagId = album?.TagId ?? string.Empty,
            Titel = album?.Titel ?? string.Empty,
            Interpret = album?.Interpret ?? string.Empty,
            AlbumStats = dto.AlbumStats,
            Tracks = new Dictionary<string, TrackStatsDto>(dto.Tracks, StringComparer.Ordinal)
        };

        if (album is not null)
        {
            var ordered = new Dictionary<string, TrackStatsDto>(StringComparer.Ordinal);
            if (album.IsRadio)
            {
                var names = album.Stations.Count > 0
                    ? album.Stations.Select(s => s.Name).ToList()
                    : [string.IsNullOrEmpty(album.Titel) ? (string.IsNullOrEmpty(album.TagId) ? "Webradio" : album.TagId) : album.Titel];
                for (var i = 0; i < names.Count; i++)
                {
                    var name = names[i];
                    if (doc.Tracks.Remove(name, out var existing))
                    {
                        existing.TrackIndex = i;
                        existing.Filename = name;
                        ordered[name] = existing;
                    }
                    else
                    {
                        ordered[name] = new TrackStatsDto { TrackIndex = i, Filename = name };
                    }
                }
            }
            else
            {
                for (var i = 0; i < album.Files.Count; i++)
                {
                    var fileName = Path.GetFileName(album.Files[i]);
                    if (doc.Tracks.Remove(fileName, out var existing))
                    {
                        existing.TrackIndex = i;
                        existing.Filename = fileName;
                        ordered[fileName] = existing;
                    }
                    else
                    {
                        ordered[fileName] = new TrackStatsDto { TrackIndex = i, Filename = fileName };
                    }
                }
            }

            foreach (var remaining in doc.Tracks)
                ordered[remaining.Key] = remaining.Value;
            doc.Tracks = ordered;
        }

        return doc;
    }
}

/// <summary>
/// Tracks listening sessions (10s qualification, 90% completion, 15s autosave) and persists statistics.json.
/// </summary>
public sealed class StatisticsManager
{
    public const string StatisticsFilename = "statistics.json";
    public const double MinQualifyingListenSeconds = 10.0;
    public const double CompletionThresholdRatio = 0.90;
    public const double AutosaveIntervalSeconds = 15.0;
    public const double MaxSingleStepDeltaSeconds = 3600.0;

    private static readonly JsonSerializerOptions IndentedSnakeCase = new(DeviceJsonOptions.SnakeCase)
    {
        WriteIndented = true
    };

    private sealed class ActiveTrackSession
    {
        public int TrackIndex { get; init; }
        public string Filename { get; init; } = string.Empty;
        public double ActiveListenSeconds { get; set; }
        public double PersistedListenSeconds { get; set; }
        public double? LastPlayTimestamp { get; set; }
        public double LastTimePos { get; set; }
        public double Duration { get; set; }
        public bool Qualified { get; set; }
        public bool Reached90Percent { get; set; }
        public bool CompletionRecorded { get; set; }
        public bool OutcomeFinalized { get; set; }
    }

    private readonly object _lock = new();
    private Album? _currentAlbum;
    private AlbumStatisticsDocument? _currentStats;
    private ActiveTrackSession? _activeSession;
    private bool _albumSessionQualified;
    private double _lastAutosaveTime;

    public Action<Album, AlbumStatisticsDocument>? OnStatsSaved { get; set; }

    public StatisticsManager(Action<Album, AlbumStatisticsDocument>? onStatsSaved = null)
    {
        OnStatsSaved = onStatsSaved;
    }

    public AlbumStatisticsDocument LoadAlbumStatistics(Album album)
    {
        var statsPath = Path.Combine(album.Path, StatisticsFilename);
        string? raw = null;
        if (File.Exists(statsPath))
        {
            try { raw = File.ReadAllText(statsPath); } catch { raw = null; }
        }
        return AlbumStatisticsDocument.ParseOrInitialize(raw, album);
    }

    public bool SaveAlbumStatistics(string albumPath, AlbumStatisticsDocument stats)
    {
        var target = Path.Combine(albumPath, StatisticsFilename);
        foreach (var track in stats.Tracks.Values)
            track.TotalListenSeconds = Math.Round(track.TotalListenSeconds, 2);
        stats.AlbumStats.TotalListenSeconds = Math.Round(stats.AlbumStats.TotalListenSeconds, 2);

        var json = JsonSerializer.Serialize(stats, IndentedSnakeCase) + Environment.NewLine;
        return PiPaths.WriteTextAtomic(target, json);
    }

    public void StartAlbumSession(
        Album album,
        int startTrackIndex = 0,
        double startTimePos = 0.0,
        double? now = null,
        bool isPlaying = true)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            if (_currentAlbum is not null)
                EndAlbumSession(currentTime);

            var stats = LoadAlbumStatistics(album);
            _currentAlbum = album;
            _currentStats = stats;
            _albumSessionQualified = false;
            _lastAutosaveTime = currentTime;
            _activeSession = BeginTrackSession(album, stats, startTrackIndex, startTimePos, 0.0, currentTime, isPlaying);
        }
    }

    public void OnPlaybackUpdate(
        double? now = null,
        double? timePos = null,
        double? duration = null,
        int? playlistPos = null,
        bool isPlaying = true,
        bool mpvPaused = false)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            if (_activeSession is null || _currentAlbum is null || _currentStats is null)
                return;

            var validPlaylistPos = !_currentAlbum.IsRadio &&
                                   playlistPos.HasValue &&
                                   playlistPos.Value >= 0 &&
                                   playlistPos.Value < _currentAlbum.Files.Count;
            var effectivePlaying = isPlaying && !mpvPaused;

            if (validPlaylistPos && playlistPos!.Value != _activeSession.TrackIndex)
            {
                AccumulateAndEvaluate(currentTime, null, null, isPlaying);
                if (_activeSession.Qualified)
                {
                    if (!_activeSession.CompletionRecorded)
                        MarkTrackCompleted(_activeSession);
                    _activeSession.OutcomeFinalized = true;
                    SaveCurrent(currentTime);
                }

                var newPos = timePos is >= 0.0 ? timePos.Value : 0.0;
                var newDur = duration is > 0.0 ? duration.Value : 0.0;
                _activeSession = BeginTrackSession(_currentAlbum, _currentStats, playlistPos.Value, newPos, newDur, currentTime, effectivePlaying);
                if (_activeSession is not null)
                    AccumulateAndEvaluate(currentTime, newPos, newDur, effectivePlaying);
                return;
            }

            var dirty = AccumulateAndEvaluate(currentTime, timePos, duration, effectivePlaying);
            if (dirty || (_activeSession.Qualified && (currentTime - _lastAutosaveTime) >= AutosaveIntervalSeconds))
                SaveCurrent(currentTime);
        }
    }

    public void OnTrackSkipped(
        int targetTrackIndex,
        double? now = null,
        double? timePos = null,
        double? duration = null,
        bool isPlaying = true)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            if (_activeSession is null || _currentAlbum is null || _currentStats is null)
                return;

            AccumulateAndEvaluate(currentTime, timePos, duration, isPlaying);
            if (_activeSession.Qualified && !_activeSession.OutcomeFinalized)
            {
                _activeSession.OutcomeFinalized = true;
                if (!_currentAlbum.IsRadio && !_activeSession.CompletionRecorded)
                    _currentStats.Tracks[_activeSession.Filename].SkippedCount += 1;
                SaveCurrent(currentTime);
            }

            _activeSession = BeginTrackSession(_currentAlbum, _currentStats, targetTrackIndex, 0.0, 0.0, currentTime, isPlaying);
        }
    }

    public void OnPositionChanged(double timePos, double? duration = null, double? now = null, bool isPlaying = true)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            if (_activeSession is null) return;
            if (AccumulateAndEvaluate(currentTime, timePos, duration, isPlaying))
                SaveCurrent(currentTime);
        }
    }

    public void OnPlaybackPaused(double? now = null, double? timePos = null, double? duration = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            if (_activeSession is null) return;
            AccumulateAndEvaluate(currentTime, timePos, duration, isPlaying: false);
            if (_activeSession.Qualified)
                SaveCurrent(currentTime);
        }
    }

    public void OnPlaybackResumed(Album album, int trackIndex, double timePos, double? now = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            if (_activeSession is not null &&
                !_activeSession.OutcomeFinalized &&
                _currentAlbum is not null &&
                string.Equals(Path.GetFullPath(_currentAlbum.Path), Path.GetFullPath(album.Path), StringComparison.OrdinalIgnoreCase) &&
                _currentStats is not null)
            {
                var clamped = album.IsRadio
                    ? (album.Stations.Count > 0 ? Math.Clamp(trackIndex, 0, album.Stations.Count - 1) : 0)
                    : (album.Files.Count > 0 ? Math.Clamp(trackIndex, 0, album.Files.Count - 1) : 0);

                if (_activeSession.TrackIndex == clamped)
                {
                    _activeSession.LastPlayTimestamp = currentTime;
                    _activeSession.LastTimePos = Math.Max(0.0, timePos);
                }
                else
                {
                    _activeSession = BeginTrackSession(album, _currentStats, clamped, timePos, 0.0, currentTime, isPlaying: true);
                }
            }
            else
            {
                StartAlbumSession(album, trackIndex, timePos, currentTime, isPlaying: true);
            }
        }
    }

    public void EndAlbumSession(double? now = null, double? timePos = null, double? duration = null)
    {
        var currentTime = now ?? NowUnixSeconds();
        lock (_lock)
        {
            if (_activeSession is not null && _currentStats is not null)
            {
                AccumulateAndEvaluate(currentTime, timePos, duration, isPlaying: false);
                if (_activeSession.Qualified && !_activeSession.OutcomeFinalized)
                {
                    _activeSession.OutcomeFinalized = true;
                    if (_currentAlbum is not null && !_currentAlbum.IsRadio && !_activeSession.CompletionRecorded)
                        _currentStats.Tracks[_activeSession.Filename].AbortedCount += 1;
                    SaveCurrent(currentTime);
                }
            }

            _currentAlbum = null;
            _currentStats = null;
            _activeSession = null;
            _albumSessionQualified = false;
        }
    }

    public AlbumStatisticsDocument GetAlbumStatistics(Album album)
    {
        lock (_lock)
        {
            if (_currentAlbum is not null &&
                _currentStats is not null &&
                string.Equals(Path.GetFullPath(_currentAlbum.Path), Path.GetFullPath(album.Path), StringComparison.OrdinalIgnoreCase))
            {
                return _currentStats.Clone();
            }
            return LoadAlbumStatistics(album);
        }
    }

    public bool ResetAlbumStatistics(Album album)
    {
        lock (_lock)
        {
            if (_currentAlbum is not null &&
                string.Equals(Path.GetFullPath(_currentAlbum.Path), Path.GetFullPath(album.Path), StringComparison.OrdinalIgnoreCase))
            {
                _currentAlbum = album;
                _currentStats = AlbumStatisticsDocument.ParseOrInitialize(null, album);
                _albumSessionQualified = false;
                if (_activeSession is not null)
                {
                    _activeSession.ActiveListenSeconds = 0.0;
                    _activeSession.PersistedListenSeconds = 0.0;
                    _activeSession.Qualified = false;
                    _activeSession.Reached90Percent = false;
                    _activeSession.CompletionRecorded = false;
                    _activeSession.OutcomeFinalized = false;
                    if (_activeSession.LastPlayTimestamp.HasValue)
                        _activeSession.LastPlayTimestamp = NowUnixSeconds();
                }
            }

            var statsPath = Path.Combine(album.Path, StatisticsFilename);
            if (File.Exists(statsPath))
            {
                try { File.Delete(statsPath); }
                catch { return false; }
            }
            return true;
        }
    }

    private ActiveTrackSession? BeginTrackSession(
        Album album,
        AlbumStatisticsDocument stats,
        int trackIndex,
        double startTimePos,
        double duration,
        double currentTime,
        bool isPlaying)
    {
        int clampedIndex;
        string filename;
        if (album.IsRadio)
        {
            if (album.Stations.Count > 0)
            {
                clampedIndex = Math.Clamp(trackIndex, 0, album.Stations.Count - 1);
                filename = album.Stations[clampedIndex].Name;
            }
            else
            {
                clampedIndex = 0;
                filename = string.IsNullOrEmpty(album.Titel) ? (string.IsNullOrEmpty(album.TagId) ? "Webradio" : album.TagId) : album.Titel;
            }
        }
        else
        {
            if (album.Files.Count == 0) return null;
            clampedIndex = Math.Clamp(trackIndex, 0, album.Files.Count - 1);
            filename = Path.GetFileName(album.Files[clampedIndex]);
        }

        if (!stats.Tracks.TryGetValue(filename, out var trackStats))
        {
            trackStats = new TrackStatsDto { TrackIndex = clampedIndex, Filename = filename };
            stats.Tracks[filename] = trackStats;
        }
        else
        {
            trackStats.TrackIndex = clampedIndex;
            trackStats.Filename = filename;
        }

        return new ActiveTrackSession
        {
            TrackIndex = clampedIndex,
            Filename = filename,
            LastPlayTimestamp = isPlaying ? currentTime : null,
            LastTimePos = Math.Max(0.0, startTimePos),
            Duration = album.IsRadio ? 0.0 : Math.Max(0.0, duration)
        };
    }

    private bool SaveCurrent(double currentTime)
    {
        if (_currentAlbum is null || _currentStats is null) return false;
        var saved = SaveAlbumStatistics(_currentAlbum.Path, _currentStats);
        if (saved)
        {
            _lastAutosaveTime = currentTime;
            try { OnStatsSaved?.Invoke(_currentAlbum, _currentStats.Clone()); } catch { }
        }
        return saved;
    }

    private bool MarkTrackCompleted(ActiveTrackSession session)
    {
        if (_currentAlbum is null || _currentStats is null || session.CompletionRecorded)
            return false;

        session.CompletionRecorded = true;
        _currentStats.Tracks[session.Filename].CompletedCount += 1;
        if (session.TrackIndex == _currentAlbum.Files.Count - 1)
            _currentStats.AlbumStats.CompletedCount += 1;
        return true;
    }

    private bool AccumulateAndEvaluate(double currentTime, double? timePos, double? duration, bool isPlaying)
    {
        var session = _activeSession;
        if (session is null || _currentAlbum is null || _currentStats is null) return false;

        if (timePos is >= 0.0 && double.IsFinite(timePos.Value))
            session.LastTimePos = timePos.Value;
        if (duration is > 0.0 && double.IsFinite(duration.Value))
            session.Duration = duration.Value;

        if (session.LastPlayTimestamp.HasValue)
        {
            var delta = currentTime - session.LastPlayTimestamp.Value;
            if (delta > 0.0 && delta <= MaxSingleStepDeltaSeconds)
                session.ActiveListenSeconds += delta;
            session.LastPlayTimestamp = isPlaying ? currentTime : null;
        }
        else if (isPlaying)
        {
            session.LastPlayTimestamp = currentTime;
        }

        if (!_currentAlbum.IsRadio && session.Duration > 0.0 && (session.LastTimePos / session.Duration) >= CompletionThresholdRatio)
            session.Reached90Percent = true;

        var dirty = false;
        var trackStats = _currentStats.Tracks[session.Filename];
        var albumStats = _currentStats.AlbumStats;

        if (!session.Qualified && session.ActiveListenSeconds >= MinQualifyingListenSeconds)
        {
            session.Qualified = true;
            var isoNow = DateTimeOffset.FromUnixTimeSeconds((long)currentTime).ToLocalTime().ToString("yyyy-MM-ddTHH:mm:ss");
            trackStats.PlayCount += 1;
            trackStats.LastPlayedAt = isoNow;
            if (!_albumSessionQualified)
            {
                _albumSessionQualified = true;
                albumStats.PlayCount += 1;
                if (string.IsNullOrEmpty(albumStats.FirstPlayedAt))
                    albumStats.FirstPlayedAt = isoNow;
            }
            albumStats.LastPlayedAt = isoNow;
            dirty = true;
        }

        if (session.Qualified)
        {
            var unpersisted = session.ActiveListenSeconds - session.PersistedListenSeconds;
            if (unpersisted > 0.0)
            {
                trackStats.TotalListenSeconds += unpersisted;
                albumStats.TotalListenSeconds += unpersisted;
                session.PersistedListenSeconds = session.ActiveListenSeconds;
            }

            if (!_currentAlbum.IsRadio && session.Reached90Percent && !session.CompletionRecorded && MarkTrackCompleted(session))
                dirty = true;
        }

        return dirty;
    }

    private static double NowUnixSeconds() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
}
