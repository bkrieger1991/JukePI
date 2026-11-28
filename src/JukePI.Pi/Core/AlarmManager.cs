using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace JukePI.Pi.Core;

public sealed record AlarmSound(string Filename, string Label, string Path);

public sealed class NextAlarmInfo
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("time")]
    public string Time { get; set; } = string.Empty;

    [JsonPropertyName("in_seconds")]
    public int InSeconds { get; set; }
}

public sealed partial class AlarmEntry
{
    [GeneratedRegex(@"^([01]\d|2[0-3]):([0-5]\d)$")]
    private static partial Regex TimePatternRegex();

    [GeneratedRegex(@"[^a-z0-9]+")]
    private static partial Regex SlugRegex();

    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("label")]
    public string Label { get; set; } = "Wecker";

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("time")]
    public string Time { get; set; } = "07:00";

    [JsonPropertyName("weekdays")]
    public List<int> Weekdays { get; set; } = [];

    [JsonPropertyName("sound")]
    public string Sound { get; set; } = string.Empty;

    [JsonPropertyName("target_volume")]
    public int TargetVolume { get; set; } = 55;

    [JsonPropertyName("fade_in_seconds")]
    public int FadeInSeconds { get; set; } = 30;

    [JsonPropertyName("snooze_minutes")]
    public int SnoozeMinutes { get; set; } = 5;

    [JsonPropertyName("max_snooze_count")]
    public int MaxSnoozeCount { get; set; } = 3;

    [JsonPropertyName("auto_stop_minutes")]
    public int AutoStopMinutes { get; set; } = 15;

    [JsonPropertyName("bypass_bedtime")]
    public bool BypassBedtime { get; set; } = true;

    public AlarmEntry Clone() => new()
    {
        Id = Id,
        Label = Label,
        Enabled = Enabled,
        Time = Time,
        Weekdays = [.. Weekdays],
        Sound = Sound,
        TargetVolume = TargetVolume,
        FadeInSeconds = FadeInSeconds,
        SnoozeMinutes = SnoozeMinutes,
        MaxSnoozeCount = MaxSnoozeCount,
        AutoStopMinutes = AutoStopMinutes,
        BypassBedtime = BypassBedtime
    };

    public static string ValidateSoundFilename(string? filename)
    {
        if (string.IsNullOrWhiteSpace(filename))
            return string.Empty;

        var raw = filename.Trim();
        if (raw.Contains('/') || raw.Contains('\\') || raw.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException("Klingelton-Dateiname darf keinen Pfad enthalten.");

        var baseName = Path.GetFileName(raw);
        if (baseName != raw || baseName is "." or "..")
            throw new ArgumentException("Ungültiger Klingelton-Dateiname.");
        if (!baseName.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Als Weckton sind nur lokale .mp3-Dateien erlaubt.");

        return baseName;
    }

    public static string DeriveSoundLabel(string? filename)
    {
        var stem = Path.GetFileNameWithoutExtension(Path.GetFileName(filename ?? string.Empty));
        var cleaned = Regex.Replace(stem, @"[_-]+", " ").Trim();
        cleaned = Regex.Replace(cleaned, @"\s+", " ");
        if (string.IsNullOrEmpty(cleaned))
            return "Weckton";

        return string.Join(' ', cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => char.ToUpper(p[0], CultureInfo.CurrentCulture) + p[1..].ToLower(CultureInfo.CurrentCulture)));
    }

    public static AlarmEntry FromJsonElement(JsonElement el, bool strict = false)
    {
        if (el.ValueKind != JsonValueKind.Object)
        {
            if (strict) throw new ArgumentException("Wecker-Daten müssen ein JSON-Objekt sein.");
            return new AlarmEntry { Id = $"wecker-{Guid.NewGuid():N}"[..13] };
        }

        var rawId = (GetStr(el, "id") ?? string.Empty).Trim().ToLowerInvariant();
        var cleanId = !string.IsNullOrEmpty(rawId) ? SlugRegex().Replace(rawId, "-").Trim('-') : string.Empty;
        if (string.IsNullOrEmpty(cleanId))
            cleanId = $"wecker-{Guid.NewGuid().ToString("N")[..6]}";

        var rawLabel = (GetStr(el, "label") ?? string.Empty).Trim();
        if (rawLabel.Length > 60) rawLabel = rawLabel[..60];
        var label = string.IsNullOrEmpty(rawLabel) ? "Wecker" : rawLabel;

        var timeStr = ParseTimeHm(GetStr(el, "time"), strict);
        var weekdays = ParseWeekdays(el, strict);

        string sound;
        try
        {
            sound = ValidateSoundFilename(GetStr(el, "sound"));
        }
        catch
        {
            if (strict) throw;
            sound = string.Empty;
        }

        var hasVol = el.TryGetProperty("target_volume", out var volEl) && volEl.ValueKind != JsonValueKind.Null;
        if (!hasVol && el.TryGetProperty("volume", out var legacyVolEl) && legacyVolEl.ValueKind != JsonValueKind.Null)
        {
            hasVol = true;
            volEl = legacyVolEl;
        }

        var targetVolume = 55;
        if (hasVol)
        {
            if (volEl.ValueKind == JsonValueKind.Number && volEl.TryGetInt32(out var vInt))
                targetVolume = Math.Clamp(vInt, 5, 100);
            else if (strict)
                throw new ArgumentException("Lautstärke muss zwischen 5 und 100 % liegen.");
        }

        return new AlarmEntry
        {
            Id = cleanId,
            Label = label,
            Enabled = GetBool(el, "enabled", true),
            Time = timeStr,
            Weekdays = weekdays,
            Sound = sound,
            TargetVolume = targetVolume,
            FadeInSeconds = Math.Clamp(GetInt(el, "fade_in_seconds", 30), 0, 120),
            SnoozeMinutes = Math.Clamp(GetInt(el, "snooze_minutes", 5), 1, 30),
            MaxSnoozeCount = Math.Clamp(GetInt(el, "max_snooze_count", 3), 0, 10),
            AutoStopMinutes = Math.Clamp(GetInt(el, "auto_stop_minutes", 15), 1, 60),
            BypassBedtime = GetBool(el, "bypass_bedtime", true)
        };
    }

    public DateTime? NextTriggerDateTime(DateTime? nowDt = null)
    {
        if (!Enabled) return null;
        var reference = nowDt ?? DateTime.Now;
        var parts = Time.Split(':', 2);
        if (parts.Length != 2 || !int.TryParse(parts[0], out var hour) || !int.TryParse(parts[1], out var minute))
            return null;

        if (Weekdays.Count == 0)
        {
            var candidate = new DateTime(reference.Year, reference.Month, reference.Day, hour, minute, 0, reference.Kind);
            if (candidate <= reference) candidate = candidate.AddDays(1);
            return candidate;
        }

        var allowed = new HashSet<int>(Weekdays);
        for (var dayOffset = 0; dayOffset < 8; dayOffset++)
        {
            var day = reference.Date.AddDays(dayOffset).AddHours(hour).AddMinutes(minute);
            var pythonWeekday = ToPythonWeekday(day.DayOfWeek);
            if (allowed.Contains(pythonWeekday) && day > reference)
                return day;
        }
        return null;
    }

    public static int ToPythonWeekday(DayOfWeek dow) => dow == DayOfWeek.Sunday ? 6 : (int)dow - 1;

    private static string ParseTimeHm(string? value, bool strict)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            var c = value.Trim();
            if (TimePatternRegex().IsMatch(c)) return c;
        }
        if (strict) throw new ArgumentException("Uhrzeit muss im Format HH:MM (00:00–23:59) angegeben werden.");
        return "07:00";
    }

    private static List<int> ParseWeekdays(JsonElement root, bool strict)
    {
        if (!root.TryGetProperty("weekdays", out var prop) || prop.ValueKind == JsonValueKind.Null)
            return [];
        if (prop.ValueKind != JsonValueKind.Array)
        {
            if (strict) throw new ArgumentException("Wochentage müssen als Liste (0–6) angegeben werden.");
            return [];
        }

        var set = new SortedSet<int>();
        foreach (var item in prop.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var d) && d is >= 0 and <= 6)
            {
                set.Add(d);
            }
            else if (strict)
            {
                throw new ArgumentException("Wochentag muss zwischen 0 (Mo) und 6 (So) liegen.");
            }
        }
        return [.. set];
    }

    private static string? GetStr(JsonElement root, string key)
        => root.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static bool GetBool(JsonElement root, string key, bool fallback)
    {
        if (!root.TryGetProperty(key, out var p)) return fallback;
        if (p.ValueKind == JsonValueKind.True) return true;
        if (p.ValueKind == JsonValueKind.False) return false;
        return fallback;
    }

    private static int GetInt(JsonElement root, string key, int fallback)
    {
        if (root.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var v))
            return v;
        return fallback;
    }
}

/// <summary>
/// Thread-safe manager for alarm persistence, scheduling, and local MP3 ringtones.
/// </summary>
public sealed class AlarmManager
{
    private static readonly JsonSerializerOptions IndentedOptions = new() { WriteIndented = true };

    private readonly object _lock = new();
    private List<AlarmEntry> _alarms = [];
    private readonly Dictionary<string, string> _lastFiredKey = new(StringComparer.Ordinal);

    public string AlarmsFile { get; }
    public string AlarmsDir { get; }

    public AlarmManager(string? alarmsFile = null, string? alarmsDir = null)
    {
        AlarmsFile = string.IsNullOrWhiteSpace(alarmsFile) ? PiPaths.ResolveAlarmsFile() : alarmsFile;
        AlarmsDir = string.IsNullOrWhiteSpace(alarmsDir) ? PiPaths.ResolveAlarmsDir() : alarmsDir;
        Load();
    }

    public List<AlarmEntry> Load()
    {
        lock (_lock)
        {
            if (!File.Exists(AlarmsFile))
            {
                _alarms = [];
                return [];
            }

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(AlarmsFile));
                if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                    !doc.RootElement.TryGetProperty("alarms", out var arr) ||
                    arr.ValueKind != JsonValueKind.Array)
                {
                    _alarms = [];
                    return [];
                }

                var loaded = new List<AlarmEntry>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in arr.EnumerateArray())
                {
                    var entry = AlarmEntry.FromJsonElement(item, strict: false);
                    if (!seen.Add(entry.Id))
                        entry.Id = $"{entry.Id}-{Guid.NewGuid().ToString("N")[..4]}";
                    seen.Add(entry.Id);
                    loaded.Add(entry);
                }
                _alarms = loaded;
            }
            catch
            {
                _alarms = [];
            }

            return _alarms.Select(a => a.Clone()).ToList();
        }
    }

    public bool Save()
    {
        lock (_lock)
        {
            var payload = new { version = 1, alarms = _alarms };
            var json = JsonSerializer.Serialize(payload, IndentedOptions) + Environment.NewLine;
            return PiPaths.WriteTextAtomic(AlarmsFile, json);
        }
    }

    public List<AlarmSound> ListAvailableSounds()
    {
        if (string.IsNullOrEmpty(AlarmsDir) || !Directory.Exists(AlarmsDir))
            return [];

        var realRoot = Path.GetFullPath(AlarmsDir);
        var sounds = new List<AlarmSound>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(AlarmsDir)
                .OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(file);
                if (name.StartsWith('.') || !name.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase))
                    continue;

                var fullTarget = Path.GetFullPath(file);
                if (!fullTarget.StartsWith(realRoot, StringComparison.OrdinalIgnoreCase))
                    continue;

                sounds.Add(new AlarmSound(name, AlarmEntry.DeriveSoundLabel(name), fullTarget));
            }
        }
        catch
        {
            return [];
        }
        return sounds;
    }

    public string? ResolveSoundPath(string? soundFilename)
    {
        var clean = AlarmEntry.ValidateSoundFilename(soundFilename);
        if (string.IsNullOrEmpty(AlarmsDir) || !Directory.Exists(AlarmsDir))
            return null;

        if (!string.IsNullOrEmpty(clean))
        {
            var realRoot = Path.GetFullPath(AlarmsDir);
            var candidate = Path.GetFullPath(Path.Combine(AlarmsDir, clean));
            return candidate.StartsWith(realRoot, StringComparison.OrdinalIgnoreCase) && File.Exists(candidate)
                ? candidate
                : null;
        }

        var available = ListAvailableSounds();
        return available.Count > 0 ? available[0].Path : null;
    }

    public List<AlarmEntry> ListAlarms()
    {
        lock (_lock)
        {
            return _alarms
                .OrderBy(a => a.Time, StringComparer.Ordinal)
                .ThenBy(a => a.Label, StringComparer.OrdinalIgnoreCase)
                .Select(a => a.Clone())
                .ToList();
        }
    }

    public AlarmEntry? GetAlarm(string? alarmId)
    {
        var clean = (alarmId ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(clean)) return null;
        lock (_lock)
            return _alarms.FirstOrDefault(a => a.Id == clean)?.Clone();
    }

    public List<AlarmEntry> ReplaceAlarms(JsonElement alarmsArray)
    {
        if (alarmsArray.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("Wecker-Liste muss ein Array sein.");

        var replaced = new List<AlarmEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in alarmsArray.EnumerateArray())
        {
            var entry = AlarmEntry.FromJsonElement(item, strict: false);
            if (!seen.Add(entry.Id))
                entry.Id = $"{entry.Id}-{Guid.NewGuid().ToString("N")[..4]}";
            seen.Add(entry.Id);
            replaced.Add(entry);
        }

        lock (_lock)
        {
            var existingJsonById = _alarms.ToDictionary(a => a.Id, a => JsonSerializer.Serialize(a));
            var newJsonById = replaced.ToDictionary(a => a.Id, a => JsonSerializer.Serialize(a));

            foreach (var alarmId in _lastFiredKey.Keys.ToList())
            {
                if (!newJsonById.TryGetValue(alarmId, out var newJson) ||
                    !existingJsonById.TryGetValue(alarmId, out var oldJson) ||
                    newJson != oldJson)
                {
                    _lastFiredKey.Remove(alarmId);
                }
            }

            _alarms = replaced;
            Save();
            return _alarms.Select(a => a.Clone()).ToList();
        }
    }

    public List<AlarmEntry> ReplaceAlarms(IEnumerable<AlarmEntry> entries)
    {
        var json = JsonSerializer.SerializeToElement(entries);
        return ReplaceAlarms(json);
    }

    public AlarmEntry? GetDueAlarm(DateTime? nowDt = null)
    {
        var current = nowDt ?? DateTime.Now;
        var hhmm = current.ToString("HH:mm", CultureInfo.InvariantCulture);
        var minuteKey = current.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        var weekday = AlarmEntry.ToPythonWeekday(current.DayOfWeek);

        lock (_lock)
        {
            foreach (var alarm in _alarms
                .OrderBy(a => a.Time, StringComparer.Ordinal)
                .ThenBy(a => a.Label, StringComparer.OrdinalIgnoreCase))
            {
                if (!alarm.Enabled || alarm.Time != hhmm)
                    continue;
                if (alarm.Weekdays.Count > 0 && !alarm.Weekdays.Contains(weekday))
                    continue;
                if (_lastFiredKey.TryGetValue(alarm.Id, out var fired) && fired == minuteKey)
                    continue;

                _lastFiredKey[alarm.Id] = minuteKey;
                var snapshot = alarm.Clone();
                if (alarm.Weekdays.Count == 0)
                {
                    alarm.Enabled = false;
                    Save();
                }
                return snapshot;
            }
            return null;
        }
    }

    public NextAlarmInfo? GetNextAlarmInfo(DateTime? nowDt = null)
    {
        var current = nowDt ?? DateTime.Now;
        AlarmEntry? bestAlarm = null;
        DateTime? bestDt = null;

        lock (_lock)
        {
            foreach (var alarm in _alarms)
            {
                var candidate = alarm.NextTriggerDateTime(current);
                if (candidate is null) continue;
                if (bestDt is null || candidate.Value < bestDt.Value)
                {
                    bestDt = candidate.Value;
                    bestAlarm = alarm;
                }
            }
        }

        if (bestAlarm is null || bestDt is null)
            return null;

        return new NextAlarmInfo
        {
            Id = bestAlarm.Id,
            Label = bestAlarm.Label,
            Time = bestAlarm.Time,
            InSeconds = Math.Max(0, (int)Math.Round((bestDt.Value - current).TotalSeconds))
        };
    }
}
