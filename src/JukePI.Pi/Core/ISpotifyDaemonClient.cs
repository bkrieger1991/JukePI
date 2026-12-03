namespace JukePI.Pi.Core;

public sealed record SpotifyDaemonStatus(
    bool Connected,
    string? Username = null,
    string? DeviceName = null,
    bool Stopped = true,
    bool Paused = true,
    string? TrackTitle = null,
    string? TrackArtist = null,
    string? TrackAlbum = null,
    long PositionMs = 0,
    long DurationMs = 0,
    int Volume = 0,
    int VolumeSteps = 100,
    string? ContextUri = null);

/// <summary>
/// Loopback HTTP control client for the local go-librespot daemon.
/// </summary>
public interface ISpotifyDaemonClient
{
    Task<SpotifyDaemonStatus?> GetStatusAsync(int port, CancellationToken cancellationToken = default);
    Task<bool> PlayContextAsync(int port, string spotifyUri, CancellationToken cancellationToken = default);
    Task<bool> PauseAsync(int port, CancellationToken cancellationToken = default);
    Task<bool> ResumeAsync(int port, CancellationToken cancellationToken = default);
    Task<bool> NextAsync(int port, CancellationToken cancellationToken = default);
    Task<bool> PrevAsync(int port, CancellationToken cancellationToken = default);
    Task<bool> SeekAsync(int port, long positionMs, CancellationToken cancellationToken = default);
    Task<bool> SetVolumeAsync(int port, int volumePercent, CancellationToken cancellationToken = default);
}
