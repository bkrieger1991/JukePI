using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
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

public interface IAudioEngine
{
    int StartupVolume { get; }
    double VirtualVolume { get; set; }
    int MaxHardwareLimit { get; set; }
    AudioNormalizationConfigDto NormalizationConfig { get; set; }
    bool IsProcessRunning { get; }

    bool Start();
    void StopProcess();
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

/// <summary>
/// Controls audio playback exclusively through an external mpv IPC Unix socket.
/// </summary>
public sealed class MpvAudioEngine : IAudioEngine
{
    private readonly object _lock = new();
    private Process? _process;
    private Dictionary<string, string> _appliedReplayGainProps;
    private string _activeAudioFilter = string.Empty;

    public string SocketPath { get; }
    public int StartupVolume { get; }
    public double VirtualVolume { get; set; }
    public int MaxHardwareLimit { get; set; }
    public AudioNormalizationConfigDto NormalizationConfig { get; set; }
    public bool IsProcessRunning => _process is { HasExited: false };

    public MpvAudioEngine(
        string? socketPath = null,
        int startupVolume = 35,
        int maxHardwareLimit = 100,
        AudioNormalizationConfigDto? normalizationConfig = null)
    {
        SocketPath = string.IsNullOrWhiteSpace(socketPath) ? PiPaths.ResolveMpvSocket() : socketPath;
        StartupVolume = Math.Clamp(startupVolume, 0, 100);
        VirtualVolume = StartupVolume;
        MaxHardwareLimit = Math.Clamp(maxHardwareLimit, 1, 100);
        NormalizationConfig = normalizationConfig ?? new AudioNormalizationConfigDto();
        _appliedReplayGainProps = BuildMpvReplayGainProperties(NormalizationConfig);
    }

    public static Dictionary<string, string> BuildMpvReplayGainProperties(AudioNormalizationConfigDto config)
    {
        var mode = string.Equals(config.Mode, "track", StringComparison.OrdinalIgnoreCase) ? "track" : "album";
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["replaygain"] = config.Enabled ? mode : "no",
            ["replaygain-preamp"] = Math.Round(config.PreampDb, 2).ToString(CultureInfo.InvariantCulture),
            ["replaygain-fallback"] = Math.Round(config.UntaggedFallbackDb, 2).ToString(CultureInfo.InvariantCulture),
            ["replaygain-clip"] = config.PreventClipping ? "no" : "yes"
        };
    }

    public static string BuildRadioAudioFilter(AudioNormalizationConfigDto config)
    {
        if (!config.Enabled || !config.RadioLevelingEnabled)
            return string.Empty;

        var chain = new List<string>();
        if (Math.Abs(config.RadioGainDb) >= 0.05)
        {
            var sign = config.RadioGainDb >= 0 ? "+" : "";
            chain.Add($"volume={sign}{config.RadioGainDb.ToString("0.0", CultureInfo.InvariantCulture)}dB");
        }
        chain.Add("dynaudnorm=f=500:g=31:p=0.9:m=6.0:s=12.0");
        return $"lavfi=[{string.Join(',', chain)}]";
    }

    public static double VirtualToRealVolume(double virtualVolume, int maxHardwareLimit)
    {
        var clampedVirtual = Math.Clamp(virtualVolume, 0.0, 100.0);
        var clampedLimit = Math.Clamp(maxHardwareLimit, 1, 100);
        return Math.Round(clampedVirtual * (clampedLimit / 100.0), 2);
    }

    public static double RealToVirtualVolume(double realVolume, int maxHardwareLimit)
    {
        var clampedLimit = Math.Clamp(maxHardwareLimit, 1, 100);
        var clampedReal = Math.Clamp(realVolume, 0.0, clampedLimit);
        return Math.Round((clampedReal / clampedLimit) * 100.0, 2);
    }

    public bool Start()
    {
        lock (_lock)
        {
            if (_process is { HasExited: false })
                return true;

            RemoveStaleSocket();
            var initialRealVolume = (int)Math.Round(VirtualToRealVolume(VirtualVolume, MaxHardwareLimit));
            var rgProps = BuildMpvReplayGainProperties(NormalizationConfig);

            var psi = new ProcessStartInfo
            {
                FileName = "mpv",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("--idle=yes");
            psi.ArgumentList.Add("--keep-open=yes");
            psi.ArgumentList.Add($"--input-ipc-server={SocketPath}");
            psi.ArgumentList.Add("--no-video");
            psi.ArgumentList.Add($"--volume={initialRealVolume}");
            psi.ArgumentList.Add($"--replaygain={rgProps["replaygain"]}");
            psi.ArgumentList.Add($"--replaygain-preamp={rgProps["replaygain-preamp"]}");
            psi.ArgumentList.Add($"--replaygain-fallback={rgProps["replaygain-fallback"]}");
            psi.ArgumentList.Add($"--replaygain-clip={rgProps["replaygain-clip"]}");

            try
            {
                _process = Process.Start(psi);
                if (_process is null)
                    return false;

                _process.BeginOutputReadLine();
                _process.BeginErrorReadLine();
            }
            catch
            {
                _process = null;
                return false;
            }

            var deadline = Environment.TickCount64 + 500;
            while (Environment.TickCount64 < deadline)
            {
                if (File.Exists(SocketPath))
                    return true;
                Thread.Sleep(50);
            }

            return true;
        }
    }

    public void StopProcess()
    {
        lock (_lock)
        {
            var proc = _process;
            _process = null;
            if (proc is not null)
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit(2000);
                    }
                }
                catch
                {
                    // Ignore termination errors
                }
                finally
                {
                    proc.Dispose();
                }
            }
            RemoveStaleSocket();
        }
    }

    private void RemoveStaleSocket()
    {
        try
        {
            if (File.Exists(SocketPath))
                File.Delete(SocketPath);
        }
        catch
        {
            // Ignore cleanup errors
        }
    }

    public JsonElement? SendCommand(object[] command, int timeoutMs = 200)
    {
        lock (_lock)
        {
            if (!File.Exists(SocketPath))
                return null;

            var payload = JsonSerializer.Serialize(new { command }) + "\n";
            var payloadBytes = Encoding.UTF8.GetBytes(payload);
            var effectiveTimeout = Math.Max(50, timeoutMs);
            var deadline = Environment.TickCount64 + effectiveTimeout;

            try
            {
                using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                socket.ReceiveTimeout = effectiveTimeout;
                socket.SendTimeout = effectiveTimeout;
                socket.Connect(new UnixDomainSocketEndPoint(SocketPath));
                socket.Send(payloadBytes);

                var sb = new StringBuilder();
                var buffer = new byte[4096];

                while (true)
                {
                    var remaining = (int)(deadline - Environment.TickCount64);
                    if (remaining <= 0) break;

                    socket.ReceiveTimeout = Math.Max(10, remaining);
                    var read = socket.Receive(buffer);
                    if (read <= 0) break;

                    sb.Append(Encoding.UTF8.GetString(buffer, 0, read));
                    while (true)
                    {
                        var str = sb.ToString();
                        var nlIdx = str.IndexOf('\n');
                        if (nlIdx < 0) break;

                        var line = str[..nlIdx].Trim();
                        sb.Remove(0, nlIdx + 1);
                        if (string.IsNullOrEmpty(line)) continue;

                        if (TryParseNonEventReply(line, out var reply))
                            return reply;
                    }
                }

                var trailing = sb.ToString().Trim();
                if (!string.IsNullOrEmpty(trailing) && TryParseNonEventReply(trailing, out var trailingReply))
                    return trailingReply;
            }
            catch
            {
                return null;
            }

            return null;
        }
    }

    private static bool TryParseNonEventReply(string jsonLine, out JsonElement reply)
    {
        reply = default;
        try
        {
            using var doc = JsonDocument.Parse(jsonLine);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                !doc.RootElement.TryGetProperty("event", out _))
            {
                reply = doc.RootElement.Clone();
                return true;
            }
        }
        catch
        {
            // Ignore malformed JSON line
        }
        return false;
    }

    private static bool IsSuccessReply(JsonElement? reply)
    {
        if (reply is not { } el) return false;
        if (!el.TryGetProperty("error", out var err)) return true;
        return err.ValueKind == JsonValueKind.Null ||
               (err.ValueKind == JsonValueKind.String && err.GetString() == "success");
    }

    public JsonElement? GetPropertyElement(string propName)
    {
        var resp = SendCommand(["get_property", propName]);
        if (resp is { } el && el.TryGetProperty("data", out var data) && data.ValueKind != JsonValueKind.Null)
            return data;
        return null;
    }

    public bool SetProperty(string propName, object value)
        => IsSuccessReply(SendCommand(["set_property", propName, value]));

    public int? GetPlaylistCount()
    {
        var el = GetPropertyElement("playlist-count");
        return el is { ValueKind: JsonValueKind.Number } && el.Value.TryGetInt32(out var val) ? val : null;
    }

    public double? GetTimePos()
    {
        var el = GetPropertyElement("time-pos");
        return el is { ValueKind: JsonValueKind.Number } && el.Value.TryGetDouble(out var val) ? val : null;
    }

    public int? GetPlaylistPos()
    {
        var el = GetPropertyElement("playlist-pos");
        return el is { ValueKind: JsonValueKind.Number } && el.Value.TryGetInt32(out var val) ? val : null;
    }

    public string? GetMediaPath()
    {
        var el = GetPropertyElement("path");
        return el is { ValueKind: JsonValueKind.String } ? el.Value.GetString() : null;
    }

    private void LoadPlaylistEntries(IReadOnlyList<string> files, int commandTimeoutMs = 2000)
    {
        SendCommand(["stop"], commandTimeoutMs);
        for (var i = 0; i < files.Count; i++)
        {
            var mode = i == 0 ? "replace" : "append";
            var resp = SendCommand(["loadfile", files[i], mode], commandTimeoutMs);
            if (!IsSuccessReply(resp))
            {
                Thread.Sleep(50);
                SendCommand(["loadfile", files[i], mode], commandTimeoutMs);
            }
        }
    }

    public void ClearAudioFilter(bool force = false)
    {
        lock (_lock)
        {
            if (force || !string.IsNullOrEmpty(_activeAudioFilter))
            {
                SetProperty("af", "");
                _activeAudioFilter = string.Empty;
            }
        }
    }

    public void ApplyNormalizationConfig(AudioNormalizationConfigDto config, bool isRadioActive = false, bool force = false)
    {
        lock (_lock)
        {
            NormalizationConfig = config;
            var targetProps = BuildMpvReplayGainProperties(config);
            if (force || !DictionariesEqual(targetProps, _appliedReplayGainProps))
            {
                foreach (var kvp in targetProps)
                    SetProperty(kvp.Key, kvp.Value);
                _appliedReplayGainProps = targetProps;
            }

            if (isRadioActive)
            {
                var targetAf = BuildRadioAudioFilter(config);
                if (!string.Equals(targetAf, _activeAudioFilter, StringComparison.Ordinal))
                {
                    SetProperty("af", targetAf);
                    _activeAudioFilter = targetAf;
                }
            }
            else if (!string.IsNullOrEmpty(_activeAudioFilter))
            {
                ClearAudioFilter();
            }
        }
    }

    public void LoadAlbumFiles(IReadOnlyList<string> files, int startIndex = 0, double startTimePos = 0.0)
    {
        if (files.Count == 0) return;

        ClearAudioFilter();
        var clampedIndex = Math.Clamp(startIndex, 0, files.Count - 1);
        var clampedPos = Math.Max(0.0, startTimePos);

        LoadPlaylistEntries(files);
        if (IsProcessRunning)
        {
            var loadedCount = GetPlaylistCount();
            if (loadedCount.HasValue && loadedCount.Value != files.Count)
                LoadPlaylistEntries(files);
        }

        if (clampedIndex > 0)
            SetProperty("playlist-pos", clampedIndex);
        Play();

        if (clampedPos > 0.0)
        {
            var resp = SendCommand(["seek", clampedPos, "absolute"]);
            if (IsProcessRunning && !IsSuccessReply(resp))
            {
                var deadline = Environment.TickCount64 + 500;
                while (Environment.TickCount64 < deadline)
                {
                    Thread.Sleep(30);
                    if (IsSuccessReply(SendCommand(["seek", clampedPos, "absolute"])))
                        break;
                }
            }
        }
    }

    public void ClearLoop() => SetProperty("loop-file", "no");

    public bool LoadAlarmFile(string filePath, bool loop = true)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        ClearAudioFilter();
        SendCommand(["stop"]);
        SetProperty("loop-file", loop ? "inf" : "no");
        SendCommand(["loadfile", filePath, "replace"]);
        Play();
        return true;
    }

    public bool LoadStream(string url, int connectTimeoutSeconds = 10)
    {
        if (!LibraryHelpers.IsValidStreamUrl(url))
            return false;

        var cleanUrl = url.Trim();
        var timeoutVal = Math.Max(2, connectTimeoutSeconds);
        SendCommand(["stop"]);
        var radioAf = BuildRadioAudioFilter(NormalizationConfig);
        if (!string.IsNullOrEmpty(radioAf))
        {
            SetProperty("af", radioAf);
            _activeAudioFilter = radioAf;
        }
        else
        {
            ClearAudioFilter();
        }

        SetProperty("network-timeout", timeoutVal);
        SendCommand(["loadfile", cleanUrl, "replace"]);
        Play();
        return true;
    }

    public void Play() => SetProperty("pause", false);
    public void Pause() => SetProperty("pause", true);
    public void Stop() => SendCommand(["stop"]);
    public void NextTrack() => SendCommand(["playlist-next"]);
    public void PrevTrack() => SendCommand(["playlist-prev"]);

    public bool SelectTrack(int index, int? playlistCount = null)
    {
        var target = Math.Max(0, index);
        if (playlistCount is > 0)
            target = Math.Min(playlistCount.Value - 1, target);
        SetProperty("playlist-pos", target);
        Play();
        return true;
    }

    public void SeekAbsolute(double targetSeconds)
        => SendCommand(["seek", Math.Max(0.0, targetSeconds), "absolute"]);

    public double SetVirtualVolume(double virtualVolume, int? maxHardwareLimit = null)
    {
        lock (_lock)
        {
            if (maxHardwareLimit.HasValue)
                MaxHardwareLimit = Math.Clamp(maxHardwareLimit.Value, 1, 100);
            VirtualVolume = Math.Clamp(virtualVolume, 0.0, 100.0);
            var realVolume = VirtualToRealVolume(VirtualVolume, MaxHardwareLimit);
            SetProperty("volume", realVolume);
            return realVolume;
        }
    }

    public double AddVolume(int delta) => SetVirtualVolume(VirtualVolume + delta);

    public PlaybackStatus PollStatus(double fallbackTimePos = 0.0)
    {
        return new PlaybackStatus(
            TimePos: ReadDouble("time-pos", fallbackTimePos),
            Duration: ReadDouble("duration", 0.0),
            PlaylistPos: ReadInt("playlist-pos", 0),
            MediaTitle: ReadString("media-title"),
            Artist: ReadString("metadata/by-key/artist"),
            Album: ReadString("metadata/by-key/album"),
            Volume: ReadDouble("volume", StartupVolume),
            Paused: ReadBool("pause", false),
            IcyTitle: ReadString("metadata/by-key/icy-title"),
            PausedForCache: ReadBool("paused-for-cache", false),
            IdleActive: ReadBool("idle-active", false),
            EofReached: ReadBool("eof-reached", false),
            MediaPath: ReadString("path"));
    }

    private double ReadDouble(string prop, double fallback)
    {
        var el = GetPropertyElement(prop);
        return el is { ValueKind: JsonValueKind.Number } && el.Value.TryGetDouble(out var v) && double.IsFinite(v) ? v : fallback;
    }

    private int ReadInt(string prop, int fallback)
    {
        var el = GetPropertyElement(prop);
        return el is { ValueKind: JsonValueKind.Number } && el.Value.TryGetInt32(out var v) ? v : fallback;
    }

    private bool ReadBool(string prop, bool fallback)
    {
        var el = GetPropertyElement(prop);
        if (el is { ValueKind: JsonValueKind.True }) return true;
        if (el is { ValueKind: JsonValueKind.False }) return false;
        return fallback;
    }

    private string? ReadString(string prop)
    {
        var el = GetPropertyElement(prop);
        if (el is { ValueKind: JsonValueKind.String })
        {
            var s = el.Value.GetString()?.Trim();
            return string.IsNullOrEmpty(s) ? null : s;
        }
        return null;
    }

    private static bool DictionariesEqual(Dictionary<string, string> a, Dictionary<string, string> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var kvp in a)
        {
            if (!b.TryGetValue(kvp.Key, out var val) || !string.Equals(kvp.Value, val, StringComparison.Ordinal))
                return false;
        }
        return true;
    }
}
