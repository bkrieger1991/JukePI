using System.Text;
using JukePI.Shared.Localization;

namespace JukePI.Pi.Core;

public sealed record AnnouncementPreset(string Id, string Icon, string Text, string Label);

public sealed record PreparedAnnouncement(
    string Text,
    string Icon,
    List<string> AudioFiles,
    string Source,
    List<string> CleanupPaths);

/// <summary>
/// Generates chime audio, resolves localized quick-preset text announcements,
/// and stages uploaded parent voice clips.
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

    public static readonly IReadOnlyList<AnnouncementPreset> DefaultPresets =
    [
        new("essen", "🍽️", "Essen ist fertig!", "Essen ist fertig!"),
        new("zaehne", "🦷", "Zeit zum Zähneputzen!", "Zähneputzen"),
        new("schlafen", "🛏️", "Gleich ist Schlafenszeit!", "Schlafenszeit"),
        new("kommen", "👋", "Komm bitte kurz zu Mama & Papa!", "Kurz kommen"),
        new("los", "🧥", "Wir müssen los – bitte Schuhe anziehen!", "Schuhe anziehen")
    ];

    private static readonly Dictionary<string, (string TextKey, string LabelKey)> PresetLocaleKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["essen"] = ("Announcement.Preset.Essen.Text", "Announcement.Preset.Essen.Label"),
        ["zaehne"] = ("Announcement.Preset.Zaehne.Text", "Announcement.Preset.Zaehne.Label"),
        ["schlafen"] = ("Announcement.Preset.Schlafen.Text", "Announcement.Preset.Schlafen.Label"),
        ["kommen"] = ("Announcement.Preset.Kommen.Text", "Announcement.Preset.Kommen.Label"),
        ["los"] = ("Announcement.Preset.Los.Text", "Announcement.Preset.Los.Label")
    };

    private readonly string _chimePath;
    private readonly ILocalizer? _localizer;

    public string TempDir { get; }

    public AnnouncementManager(string? tempDir = null, ILocalizer? localizer = null)
    {
        TempDir = string.IsNullOrWhiteSpace(tempDir)
            ? Path.Combine(Path.GetTempPath(), "jukepi_announce")
            : tempDir;
        _localizer = localizer;
        Directory.CreateDirectory(TempDir);
        _chimePath = Path.Combine(TempDir, "chime.wav");
    }

    public static AnnouncementPreset? FindPreset(string? presetId, ILocalizer? localizer = null)
    {
        var clean = (presetId ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(clean)) return null;
        var preset = DefaultPresets.FirstOrDefault(p => p.Id == clean);
        if (preset is null) return null;

        if (localizer is not null && PresetLocaleKeys.TryGetValue(preset.Id, out var keys))
        {
            var text = localizer.Get(keys.TextKey);
            var label = localizer.Get(keys.LabelKey);
            if (!text.StartsWith('[') && !label.StartsWith('['))
            {
                return preset with { Text = text, Label = label };
            }
        }

        return preset;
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

    public PreparedAnnouncement PrepareTtsAnnouncement(
        string? text = "",
        string? icon = DefaultTtsIcon,
        bool chimeEnabled = true,
        string? presetId = null,
        ILocalizer? localizer = null)
    {
        var activeLocalizer = localizer ?? _localizer;
        var preset = !string.IsNullOrWhiteSpace(presetId) ? FindPreset(presetId, activeLocalizer) : null;
        var rawText = !string.IsNullOrWhiteSpace(text) ? text : (preset?.Text ?? string.Empty);
        var cleanText = rawText.Trim();
        if (cleanText.Length > MaxAnnouncementTextLength) cleanText = cleanText[..MaxAnnouncementTextLength];
        if (string.IsNullOrEmpty(cleanText))
            throw new ArgumentException(ResolveMessage(activeLocalizer, "Announcement.Error.EmptyText", "Durchsage-Text darf nicht leer sein."));

        var cleanIcon = (icon ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(cleanIcon) || (preset is not null && cleanIcon == DefaultTtsIcon && string.IsNullOrWhiteSpace(text)))
            cleanIcon = preset?.Icon ?? DefaultTtsIcon;

        var audioFiles = new List<string>();
        if (chimeEnabled)
            audioFiles.Add(EnsureChimeFile());

        return new PreparedAnnouncement(
            Text: cleanText,
            Icon: cleanIcon,
            AudioFiles: audioFiles,
            Source: preset is not null ? "preset" : "text",
            CleanupPaths: []);
    }

    public PreparedAnnouncement PrepareAudioAnnouncement(
        string filename,
        byte[] audioBytes,
        string? text = null,
        string? icon = null,
        bool chimeEnabled = true,
        ILocalizer? localizer = null)
    {
        var activeLocalizer = localizer ?? _localizer;
        if (audioBytes is null || audioBytes.Length == 0)
            throw new ArgumentException(ResolveMessage(activeLocalizer, "Announcement.Error.EmptyAudio", "Die hochgeladene Audiodatei ist leer."));
        if (audioBytes.Length > MaxAudioUploadBytes)
            throw new ArgumentException(ResolveMessage(activeLocalizer, "Announcement.Error.TooLarge", "Audiodatei ist zu groß (maximal 10 MB erlaubt)."));

        var ext = Path.GetExtension((filename ?? string.Empty).Trim()).ToLowerInvariant();
        if (!AllowedAudioExtensions.Contains(ext))
        {
            var unknown = ResolveMessage(activeLocalizer, "Common.Unknown", "unbekannt");
            throw new ArgumentException(
                activeLocalizer is not null
                    ? activeLocalizer.Format("Announcement.Error.UnsupportedFormat", string.IsNullOrEmpty(ext) ? unknown : ext)
                    : $"Nicht unterstütztes Audioformat ({(string.IsNullOrEmpty(ext) ? unknown : ext)}).");
        }

        Directory.CreateDirectory(TempDir);
        var voicePath = Path.Combine(TempDir, $"voice_{Guid.NewGuid():N}{ext}");
        File.WriteAllBytes(voicePath, audioBytes);

        var cleanText = (text ?? string.Empty).Trim();
        if (cleanText.Length > MaxAnnouncementTextLength) cleanText = cleanText[..MaxAnnouncementTextLength];
        if (string.IsNullOrEmpty(cleanText))
            cleanText = ResolveMessage(activeLocalizer, "Announcement.DefaultVoiceCaption", DefaultVoiceCaption);

        var cleanIcon = string.IsNullOrWhiteSpace(icon) ? DefaultVoiceIcon : icon.Trim();
        var audioFiles = new List<string>();
        if (chimeEnabled) audioFiles.Add(EnsureChimeFile());
        audioFiles.Add(voicePath);

        return new PreparedAnnouncement(
            Text: cleanText,
            Icon: cleanIcon,
            AudioFiles: audioFiles,
            Source: "audio",
            CleanupPaths: [voicePath]);
    }

    public void CleanupFiles(IEnumerable<string> paths)
    {
        var chimeFull = Path.GetFullPath(_chimePath);

        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            try
            {
                var full = Path.GetFullPath(path);
                if (string.Equals(full, chimeFull, StringComparison.OrdinalIgnoreCase)) continue;
                if (File.Exists(full)) File.Delete(full);
            }
            catch { }
        }
    }

    private static string ResolveMessage(ILocalizer? localizer, string key, string fallback)
    {
        if (localizer is null) return fallback;
        var val = localizer.Get(key);
        return val.StartsWith('[') && val.EndsWith(']') ? fallback : val;
    }
}
