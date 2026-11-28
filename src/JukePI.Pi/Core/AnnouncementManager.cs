using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace JukePI.Pi.Core;

public sealed record AnnouncementPreset(string Id, string Icon, string Text, string Label);

public sealed record PreparedAnnouncement(
    string Text,
    string Icon,
    List<string> AudioFiles,
    string Source,
    string? TtsBackend,
    List<string> CleanupPaths);

/// <summary>
/// Generates chime audio, synthesizes offline German TTS (Piper -> pico2wave -> espeak-ng),
/// and stages uploaded voice clips.
/// </summary>
public sealed class AnnouncementManager
{
    public const int MaxAnnouncementTextLength = 200;
    public const int MaxAudioUploadBytes = 10 * 1024 * 1024;
    public const string DefaultTtsIcon = "📢";
    public const string DefaultVoiceIcon = "🎙️";
    public const string DefaultVoiceCaption = "Sprachnachricht von Mama & Papa";

    public static readonly HashSet<string> AllowedAudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".wav", ".mp3", ".ogg", ".webm", ".m4a"
    };

    public static readonly string[] PreferredPiperModels =
    [
        "de_DE-thorsten-medium.onnx",
        "de_DE-kerstin-low.onnx",
        "de_DE-thorsten_emotional-medium.onnx",
        "de_DE-ramona-low.onnx"
    ];

    private static readonly string[] TtsPriorityOrder = ["piper", "pico2wave", "espeak-ng"];

    public static readonly IReadOnlyList<AnnouncementPreset> DefaultPresets =
    [
        new("essen", "🍽️", "Essen ist fertig!", "Essen ist fertig!"),
        new("zaehne", "🦷", "Zeit zum Zähneputzen!", "Zähneputzen"),
        new("schlafen", "🛏️", "Gleich ist Schlafenszeit!", "Schlafenszeit"),
        new("kommen", "👋", "Komm bitte kurz zu Mama & Papa!", "Kurz kommen"),
        new("los", "🧥", "Wir müssen los – bitte Schuhe anziehen!", "Schuhe anziehen")
    ];

    private readonly string _chimePath;

    public string TempDir { get; }
    public string CacheDir { get; }
    public string PiperDir { get; }

    public AnnouncementManager(string? tempDir = null, string? piperDir = null)
    {
        TempDir = string.IsNullOrWhiteSpace(tempDir)
            ? Path.Combine(Path.GetTempPath(), "jukepi_announce")
            : tempDir;
        CacheDir = Path.Combine(TempDir, "cache");
        PiperDir = string.IsNullOrWhiteSpace(piperDir) ? PiPaths.ResolvePiperDir() : piperDir;
        Directory.CreateDirectory(TempDir);
        Directory.CreateDirectory(CacheDir);
        _chimePath = Path.Combine(TempDir, "chime.wav");
    }

    public static AnnouncementPreset? FindPreset(string? presetId)
    {
        var clean = (presetId ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(clean)) return null;
        return DefaultPresets.FirstOrDefault(p => p.Id == clean);
    }

    public string EnsureChimeFile()
    {
        Directory.CreateDirectory(TempDir);
        if (File.Exists(_chimePath) && new FileInfo(_chimePath).Length > 44)
            return _chimePath;

        const int sampleRate = 22050;
        const double amplitude = 14000.0;
        (double Freq, double DurationS, double FadeS)[] tones =
        [
            (523.25, 0.20, 0.015), // C5
            (0.0, 0.04, 0.0),      // Short gap
            (783.99, 0.34, 0.015)  // G5
        ];

        var pcmSamples = new List<short>();
        foreach (var (freq, durationS, fadeS) in tones)
        {
            var totalSamples = Math.Max(1, (int)Math.Round(sampleRate * durationS));
            var fadeSamples = fadeS > 0.0 ? Math.Max(1, (int)Math.Round(sampleRate * fadeS)) : 0;
            for (var idx = 0; idx < totalSamples; idx++)
            {
                short sampleVal = 0;
                if (freq > 0.0)
                {
                    var t = idx / (double)sampleRate;
                    var waveVal = 0.85 * Math.Sin(2.0 * Math.PI * freq * t) +
                                  0.15 * Math.Sin(4.0 * Math.PI * freq * t);
                    var env = 1.0;
                    if (fadeSamples > 0 && idx < fadeSamples)
                        env = idx / (double)fadeSamples;
                    var tailIdx = totalSamples - idx;
                    var decaySamples = Math.Max(fadeSamples, (int)(totalSamples * 0.65));
                    if (tailIdx < decaySamples)
                        env = Math.Min(env, tailIdx / (double)decaySamples);
                    sampleVal = (short)Math.Clamp((int)Math.Round(amplitude * env * waveVal), short.MinValue, short.MaxValue);
                }
                pcmSamples.Add(sampleVal);
            }
        }

        var tmpChime = Path.Combine(TempDir, $".chime_{Guid.NewGuid():N}.wav");
        using (var fs = new FileStream(tmpChime, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var bw = new BinaryWriter(fs, Encoding.ASCII))
        {
            var dataBytes = pcmSamples.Count * 2;
            bw.Write(Encoding.ASCII.GetBytes("RIFF"));
            bw.Write(36 + dataBytes);
            bw.Write(Encoding.ASCII.GetBytes("WAVE"));
            bw.Write(Encoding.ASCII.GetBytes("fmt "));
            bw.Write(16); // PCM subchunk size
            bw.Write((short)1); // PCM format
            bw.Write((short)1); // Mono
            bw.Write(sampleRate);
            bw.Write(sampleRate * 2); // Byte rate
            bw.Write((short)2); // Block align
            bw.Write((short)16); // Bits per sample
            bw.Write(Encoding.ASCII.GetBytes("data"));
            bw.Write(dataBytes);
            foreach (var sample in pcmSamples)
                bw.Write(sample);
        }

        File.Move(tmpChime, _chimePath, overwrite: true);
        return _chimePath;
    }

    public static string? ResolvePiperBinary()
    {
        var envBin = (Environment.GetEnvironmentVariable("JUKEPI_PIPER_BIN") ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(envBin) && File.Exists(envBin))
            return envBin;

        return FindOnPath(RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "piper.exe" : "piper");
    }

    public string? ResolvePiperModelPath(string? piperModel = null)
    {
        var candidate = (piperModel ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(candidate))
        {
            var full = Path.GetFileName(candidate) == candidate
                ? Path.Combine(PiperDir, candidate)
                : candidate;
            if (File.Exists(full) && new FileInfo(full).Length > 0)
                return full;
        }

        var shouldAutoDiscover = string.IsNullOrEmpty(candidate) ||
                                 candidate == PiPaths.DefaultPiperModelPath ||
                                 Path.GetFileName(candidate) == Path.GetFileName(PiPaths.DefaultPiperModelPath);

        if (shouldAutoDiscover && Directory.Exists(PiperDir))
        {
            foreach (var preferred in PreferredPiperModels)
            {
                var p = Path.Combine(PiperDir, preferred);
                if (File.Exists(p) && new FileInfo(p).Length > 0)
                    return p;
            }

            try
            {
                var firstOnnx = Directory.EnumerateFiles(PiperDir, "*.onnx")
                    .OrderBy(p => Path.GetFileName(p), StringComparer.Ordinal)
                    .FirstOrDefault(p => new FileInfo(p).Length > 0);
                if (firstOnnx is not null)
                    return firstOnnx;
            }
            catch { }
        }

        return null;
    }

    private bool IsBackendAvailable(string backend, string? piperModel)
    {
        if (backend == "piper")
            return ResolvePiperBinary() is not null && ResolvePiperModelPath(piperModel) is not null;
        if (backend is "pico2wave" or "espeak-ng")
            return FindOnPath(backend) is not null;
        return false;
    }

    public string? DetectTtsBackend(string ttsEngine = "auto", string? piperModel = null)
    {
        var engine = (ttsEngine ?? "auto").Trim().ToLowerInvariant();
        if (!PiPaths.ValidTtsEngines.Contains(engine))
            engine = "auto";
        if (engine == "chime_only")
            return null;

        var candidates = engine == "auto" ? TtsPriorityOrder : [engine];
        return candidates.FirstOrDefault(c => IsBackendAvailable(c, piperModel));
    }

    private string? ResolveSanitizedPiperConfig(string modelPath)
    {
        var sidecarPath = $"{modelPath}.json";
        if (!File.Exists(sidecarPath)) return null;

        try
        {
            var root = JsonNode.Parse(File.ReadAllText(sidecarPath)) as JsonObject;
            if (root?["phoneme_id_map"] is not JsonObject phonemeMap)
                return null;

            var hasMulti = phonemeMap.Any(kvp => kvp.Key.Length != 1);
            if (!hasMulti) return null;

            var fi = new FileInfo(sidecarPath);
            var sig = $"{Path.GetFullPath(sidecarPath)}\0{fi.LastWriteTimeUtc.Ticks}\0{fi.Length}";
            var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sig)))[..12];
            var sanitizedPath = Path.Combine(CacheDir, $"piper_config_{digest}.json");
            if (File.Exists(sanitizedPath)) return sanitizedPath;

            Directory.CreateDirectory(CacheDir);
            var filtered = new JsonObject();
            foreach (var kvp in phonemeMap)
            {
                if (kvp.Key.Length == 1)
                    filtered[kvp.Key] = kvp.Value?.DeepClone();
            }
            root["phoneme_id_map"] = filtered;
            PiPaths.WriteTextAtomic(sanitizedPath, root.ToJsonString());
            return sanitizedPath;
        }
        catch
        {
            return null;
        }
    }

    private bool RunBackendSynthesis(
        string backend,
        string cleanText,
        string wavPath,
        string? piperModel,
        double piperLengthScale)
    {
        var scale = Math.Clamp(piperLengthScale, 0.5, 2.0);
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = backend == "piper",
            CreateNoWindow = true
        };

        int timeoutMs;
        if (backend == "piper")
        {
            var bin = ResolvePiperBinary();
            var model = ResolvePiperModelPath(piperModel);
            if (bin is null || model is null) return false;
            psi.FileName = bin;
            psi.ArgumentList.Add("--model");
            psi.ArgumentList.Add(model);
            var cfg = ResolveSanitizedPiperConfig(model);
            if (cfg is not null)
            {
                psi.ArgumentList.Add("--config");
                psi.ArgumentList.Add(cfg);
            }
            psi.ArgumentList.Add("--length_scale");
            psi.ArgumentList.Add(scale.ToString("0.00", CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("--output_file");
            psi.ArgumentList.Add(wavPath);
            timeoutMs = 12_000;
        }
        else if (backend == "pico2wave")
        {
            psi.FileName = "pico2wave";
            psi.ArgumentList.Add("-l");
            psi.ArgumentList.Add("de-DE");
            psi.ArgumentList.Add("-w");
            psi.ArgumentList.Add(wavPath);
            psi.ArgumentList.Add(cleanText);
            timeoutMs = 10_000;
        }
        else if (backend == "espeak-ng")
        {
            psi.FileName = "espeak-ng";
            psi.ArgumentList.Add("-v");
            psi.ArgumentList.Add("de");
            psi.ArgumentList.Add("-s");
            psi.ArgumentList.Add("145");
            psi.ArgumentList.Add("-w");
            psi.ArgumentList.Add(wavPath);
            psi.ArgumentList.Add(cleanText);
            timeoutMs = 10_000;
        }
        else
        {
            return false;
        }

        try
        {
            using var proc = Process.Start(psi);
            if (proc is null) return false;
            if (backend == "piper")
            {
                proc.StandardInput.Write(cleanText);
                proc.StandardInput.Close();
            }
            if (!proc.WaitForExit(timeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                CleanupFiles([wavPath]);
                return false;
            }
            if (proc.ExitCode == 0 && File.Exists(wavPath) && new FileInfo(wavPath).Length > 44)
                return true;
        }
        catch
        {
            // Fall through to cleanup
        }

        CleanupFiles([wavPath]);
        return false;
    }

    private string BuildPresetCachePath(
        string backend,
        string presetId,
        string cleanText,
        string? piperModel,
        double piperLengthScale)
    {
        var safePreset = new string(presetId.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_').ToArray());
        var modelSig = backend == "piper" ? Path.GetFileName(ResolvePiperModelPath(piperModel) ?? string.Empty) : string.Empty;
        var scaleSig = backend == "piper" ? Math.Clamp(piperLengthScale, 0.5, 2.0).ToString("0.00", CultureInfo.InvariantCulture) : string.Empty;
        var material = string.Join('\0', backend, modelSig, scaleSig, safePreset, cleanText);
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(material)))[..12];
        return Path.Combine(CacheDir, $"preset_{safePreset}_{backend}_{digest}.wav");
    }

    private (string? WavPath, string? Backend, bool IsCached) SynthesizeWithFallback(
        string cleanText,
        string ttsEngine,
        string? piperModel,
        double piperLengthScale,
        string? cachePresetId)
    {
        var engine = (ttsEngine ?? "auto").Trim().ToLowerInvariant();
        if (!PiPaths.ValidTtsEngines.Contains(engine)) engine = "auto";
        var first = DetectTtsBackend(engine, piperModel);
        if (first is null) return (null, null, false);

        var candidates = new List<string> { first };
        if (engine == "auto")
        {
            foreach (var c in TtsPriorityOrder)
            {
                if (c != first && IsBackendAvailable(c, piperModel))
                    candidates.Add(c);
            }
        }

        Directory.CreateDirectory(TempDir);
        foreach (var backend in candidates)
        {
            if (!string.IsNullOrEmpty(cachePresetId))
            {
                Directory.CreateDirectory(CacheDir);
                var cachePath = BuildPresetCachePath(backend, cachePresetId, cleanText, piperModel, piperLengthScale);
                if (File.Exists(cachePath) && new FileInfo(cachePath).Length > 44)
                    return (cachePath, backend, true);

                var tmpWav = Path.Combine(CacheDir, $".tmp_{Guid.NewGuid():N}.wav");
                if (RunBackendSynthesis(backend, cleanText, tmpWav, piperModel, piperLengthScale))
                {
                    try
                    {
                        File.Move(tmpWav, cachePath, overwrite: true);
                        return (cachePath, backend, true);
                    }
                    catch
                    {
                        CleanupFiles([tmpWav]);
                    }
                }
                continue;
            }

            var wavPath = Path.Combine(TempDir, $"tts_{Guid.NewGuid():N}.wav");
            if (RunBackendSynthesis(backend, cleanText, wavPath, piperModel, piperLengthScale))
                return (wavPath, backend, false);
        }

        return (null, null, false);
    }

    public PreparedAnnouncement PrepareTtsAnnouncement(
        string? text = "",
        string? icon = DefaultTtsIcon,
        bool chimeEnabled = true,
        string? presetId = null,
        string ttsEngine = "auto",
        string? piperModel = null,
        double piperLengthScale = 1.0)
    {
        var preset = !string.IsNullOrWhiteSpace(presetId) ? FindPreset(presetId) : null;
        var rawText = !string.IsNullOrWhiteSpace(text) ? text : (preset?.Text ?? string.Empty);
        var cleanText = rawText.Trim();
        if (cleanText.Length > MaxAnnouncementTextLength) cleanText = cleanText[..MaxAnnouncementTextLength];
        if (string.IsNullOrEmpty(cleanText))
            throw new ArgumentException("Durchsage-Text darf nicht leer sein.");

        var cleanIcon = (icon ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(cleanIcon) || (preset is not null && cleanIcon == DefaultTtsIcon && string.IsNullOrWhiteSpace(text)))
            cleanIcon = preset?.Icon ?? DefaultTtsIcon;

        var audioFiles = new List<string>();
        var cleanupPaths = new List<string>();
        if (chimeEnabled)
            audioFiles.Add(EnsureChimeFile());

        var cachePresetId = preset is not null && cleanText == preset.Text ? preset.Id : null;
        var (ttsPath, backend, isCached) = SynthesizeWithFallback(cleanText, ttsEngine, piperModel, piperLengthScale, cachePresetId);
        if (ttsPath is not null)
        {
            audioFiles.Add(ttsPath);
            if (!isCached) cleanupPaths.Add(ttsPath);
        }

        return new PreparedAnnouncement(
            Text: cleanText,
            Icon: cleanIcon,
            AudioFiles: audioFiles,
            Source: preset is not null ? "preset" : "tts",
            TtsBackend: backend,
            CleanupPaths: cleanupPaths);
    }

    public PreparedAnnouncement PrepareAudioAnnouncement(
        string filename,
        byte[] audioBytes,
        string? text = null,
        string? icon = null,
        bool chimeEnabled = true)
    {
        if (audioBytes is null || audioBytes.Length == 0)
            throw new ArgumentException("Die hochgeladene Audiodatei ist leer.");
        if (audioBytes.Length > MaxAudioUploadBytes)
            throw new ArgumentException("Audiodatei ist zu groß (maximal 10 MB erlaubt).");

        var ext = Path.GetExtension((filename ?? string.Empty).Trim()).ToLowerInvariant();
        if (!AllowedAudioExtensions.Contains(ext))
            throw new ArgumentException($"Nicht unterstütztes Audioformat ({(string.IsNullOrEmpty(ext) ? "unbekannt" : ext)}).");

        Directory.CreateDirectory(TempDir);
        var voicePath = Path.Combine(TempDir, $"voice_{Guid.NewGuid():N}{ext}");
        File.WriteAllBytes(voicePath, audioBytes);

        var cleanText = (text ?? string.Empty).Trim();
        if (cleanText.Length > MaxAnnouncementTextLength) cleanText = cleanText[..MaxAnnouncementTextLength];
        if (string.IsNullOrEmpty(cleanText)) cleanText = DefaultVoiceCaption;

        var cleanIcon = string.IsNullOrWhiteSpace(icon) ? DefaultVoiceIcon : icon.Trim();
        var audioFiles = new List<string>();
        if (chimeEnabled) audioFiles.Add(EnsureChimeFile());
        audioFiles.Add(voicePath);

        return new PreparedAnnouncement(
            Text: cleanText,
            Icon: cleanIcon,
            AudioFiles: audioFiles,
            Source: "audio",
            TtsBackend: null,
            CleanupPaths: [voicePath]);
    }

    public void CleanupFiles(IEnumerable<string> paths)
    {
        var chimeFull = Path.GetFullPath(_chimePath);
        var cacheFull = Path.GetFullPath(CacheDir);

        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            try
            {
                var full = Path.GetFullPath(path);
                if (string.Equals(full, chimeFull, StringComparison.OrdinalIgnoreCase)) continue;
                if (full.StartsWith(cacheFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                if (File.Exists(full)) File.Delete(full);
            }
            catch { }
        }
    }

    private static string? FindOnPath(string exeName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir.Trim(), exeName);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}
