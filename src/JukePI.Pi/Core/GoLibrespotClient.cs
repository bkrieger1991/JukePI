using System.Net.Http.Json;
using System.Text.Json;

namespace JukePI.Pi.Core;

/// <summary>
/// Talks strictly to the loopback (127.0.0.1) REST API of go-librespot.
/// </summary>
public sealed class GoLibrespotClient : ISpotifyDaemonClient, IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;

    public GoLibrespotClient(HttpClient? httpClient = null)
    {
        _ownsHttpClient = httpClient is null;
        _httpClient = httpClient ?? new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(3)
        };
    }

    public async Task<SpotifyDaemonStatus?> GetStatusAsync(int port, CancellationToken cancellationToken = default)
    {
        try
        {
            using var resp = await _httpClient.GetAsync(BuildLoopbackUri(port, "/status"), cancellationToken);
            if (!resp.IsSuccessStatusCode)
                return null;

            var json = await resp.Content.ReadAsStringAsync(cancellationToken);
            return ParseStatusJson(json);
        }
        catch
        {
            return null;
        }
    }

    public Task<bool> PlayContextAsync(int port, string spotifyUri, CancellationToken cancellationToken = default)
        => PostJsonAsync(port, "/player/play", new { uri = spotifyUri, skip_to_uri = string.Empty, paused = false }, cancellationToken);

    public Task<bool> PauseAsync(int port, CancellationToken cancellationToken = default)
        => PostJsonAsync(port, "/player/pause", null, cancellationToken);

    public Task<bool> ResumeAsync(int port, CancellationToken cancellationToken = default)
        => PostJsonAsync(port, "/player/resume", null, cancellationToken);

    public Task<bool> NextAsync(int port, CancellationToken cancellationToken = default)
        => PostJsonAsync(port, "/player/next", null, cancellationToken);

    public Task<bool> PrevAsync(int port, CancellationToken cancellationToken = default)
        => PostJsonAsync(port, "/player/prev", null, cancellationToken);

    public Task<bool> SeekAsync(int port, long positionMs, CancellationToken cancellationToken = default)
        => PostJsonAsync(port, "/player/seek", new { position = Math.Max(0, positionMs) }, cancellationToken);

    public Task<bool> SetVolumeAsync(int port, int volumePercent, CancellationToken cancellationToken = default)
        => PostJsonAsync(port, "/player/volume", new { volume = Math.Clamp(volumePercent, 0, 100) }, cancellationToken);

    internal static SpotifyDaemonStatus? ParseStatusJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            var root = doc.RootElement;
            var username = GetString(root, "username");
            var deviceName = GetString(root, "device_name");
            var stopped = GetBool(root, "stopped", fallback: true);
            var paused = GetBool(root, "paused", fallback: stopped);
            var volume = GetInt(root, "volume", 0);
            var volumeSteps = Math.Max(1, GetInt(root, "volume_steps", 100));
            var contextUri = GetString(root, "context_uri");

            string? trackTitle = null;
            string? trackArtist = null;
            string? trackAlbum = null;
            long posMs = 0;
            long durMs = 0;

            if (root.TryGetProperty("track", out var trackEl) && trackEl.ValueKind == JsonValueKind.Object)
            {
                trackTitle = GetString(trackEl, "name") ?? GetString(trackEl, "title");
                trackAlbum = GetString(trackEl, "album_name") ?? GetString(trackEl, "album");
                trackArtist = GetArtistNames(trackEl);
                posMs = GetInt64(trackEl, "position", 0);
                durMs = GetInt64(trackEl, "duration", 0);
            }
            else
            {
                posMs = GetInt64(root, "position", 0);
                durMs = GetInt64(root, "duration", 0);
            }

            return new SpotifyDaemonStatus(
                Connected: true,
                Username: username,
                DeviceName: deviceName,
                Stopped: stopped,
                Paused: paused,
                TrackTitle: trackTitle,
                TrackArtist: trackArtist,
                TrackAlbum: trackAlbum,
                PositionMs: posMs,
                DurationMs: durMs,
                Volume: volume,
                VolumeSteps: volumeSteps,
                ContextUri: contextUri);
        }
        catch
        {
            return null;
        }
    }

    private async Task<bool> PostJsonAsync(int port, string path, object? body, CancellationToken cancellationToken)
    {
        try
        {
            HttpResponseMessage resp;
            if (body is null)
            {
                resp = await _httpClient.PostAsync(BuildLoopbackUri(port, path), content: null, cancellationToken);
            }
            else
            {
                resp = await _httpClient.PostAsJsonAsync(BuildLoopbackUri(port, path), body, cancellationToken);
            }

            using (resp)
            {
                return resp.IsSuccessStatusCode;
            }
        }
        catch
        {
            return false;
        }
    }

    private static Uri BuildLoopbackUri(int port, string path)
    {
        var safePort = port is >= 1024 and <= 65535 ? port : 3678;
        return new Uri($"http://127.0.0.1:{safePort}{path}");
    }

    private static string? GetArtistNames(JsonElement trackEl)
    {
        if (trackEl.TryGetProperty("artist_names", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            var names = arr.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()?.Trim())
                .Where(s => !string.IsNullOrEmpty(s))
                .ToArray();
            if (names.Length > 0)
                return string.Join(", ", names);
        }

        return GetString(trackEl, "artist");
    }

    private static string? GetString(JsonElement el, string name)
        => el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()?.Trim()
            : null;

    private static bool GetBool(JsonElement el, string name, bool fallback)
    {
        if (!el.TryGetProperty(name, out var prop)) return fallback;
        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => fallback
        };
    }

    private static int GetInt(JsonElement el, string name, int fallback)
        => el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var val)
            ? val
            : fallback;

    private static long GetInt64(JsonElement el, string name, long fallback)
        => el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var val)
            ? val
            : fallback;

    public void Dispose()
    {
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }
}
