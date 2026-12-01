using JukePI.Shared.Dtos;

namespace JukePI.Pi.Core;

public sealed record PlaybackStatus(
    double TimePos = 0.0,
    double Duration = 0.0,
    int PlaylistPos = 0,
    string? MediaTitle = null,
    string? Artist = null,
    string? Album = null,
    double Volume = 35.0,
    bool Paused = false,
    string? IcyTitle = null,
    bool PausedForCache = false,
    bool IdleActive = false,
    bool EofReached = false,
    string? MediaPath = null);

/// <summary>
/// Backend-agnostic playback contract consumed by StateMachine and UI components.
/// </summary>
public interface IPlaybackBackend
{
    string BackendName { get; }
    int StartupVolume { get; }
    double VirtualVolume { get; set; }
    int MaxHardwareLimit { get; set; }
    AudioNormalizationConfigDto NormalizationConfig { get; set; }
    bool IsRunning { get; }

    event Action<PlaybackStatus>? StateChanged;

    bool Start();
    void StopBackend();
    void LoadAlbumFiles(IReadOnlyList<string> files, int startIndex = 0, double startTimePos = 0.0);
    bool LoadAlarmFile(string filePath, bool loop = true);
    void ClearLoop();
    bool LoadStream(string url, int connectTimeoutSeconds = 10);
    void Play();
    void Pause();
    void Stop();
    void NextTrack();
    void PrevTrack();
    bool SelectTrack(int index, int? playlistCount = null);
    void SeekAbsolute(double targetSeconds);
    double SetVirtualVolume(double virtualVolume, int? maxHardwareLimit = null);
    double AddVolume(int delta);
    void ApplyNormalizationConfig(AudioNormalizationConfigDto config, bool isRadioActive = false, bool force = false);
    PlaybackStatus PollStatus(double fallbackTimePos = 0.0);
    int? GetPlaylistCount();
    double? GetTimePos();
    int? GetPlaylistPos();
    string? GetMediaPath();
}
