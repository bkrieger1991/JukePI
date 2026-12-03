using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using JukePI.Shared.Json;

namespace JukePI.Shared.Dtos;

public sealed class DeviceConfigDto
{
    [JsonPropertyName("version")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("device_name")]
    public string DeviceName { get; set; } = "JukePI";

    [JsonPropertyName("volume")]
    public VolumeConfigDto Volume { get; set; } = new();

    [JsonPropertyName("playback")]
    public PlaybackConfigDto Playback { get; set; } = new();

    [JsonPropertyName("display")]
    public DisplayConfigDto Display { get; set; } = new();

    [JsonPropertyName("usage_limits")]
    public UsageLimitsConfigDto UsageLimits { get; set; } = new();

    [JsonPropertyName("cloud")]
    public CloudAgentConfigDto Cloud { get; set; } = new();

    [JsonPropertyName("radio")]
    public RadioConfigDto Radio { get; set; } = new();

    [JsonPropertyName("announcement")]
    public AnnouncementConfigDto Announcement { get; set; } = new();

    [JsonPropertyName("audio_normalization")]
    public AudioNormalizationConfigDto AudioNormalization { get; set; } = new();

    [JsonPropertyName("ui")]
    public UiConfigDto Ui { get; set; } = new();

    [JsonPropertyName("rfid")]
    public RfidConfigDto Rfid { get; set; } = new();

    [JsonPropertyName("sleep_trainer")]
    public SleepTrainerConfigDto SleepTrainer { get; set; } = new();

    [JsonPropertyName("spotify")]
    public SpotifyConfigDto Spotify { get; set; } = new();

    public static DeviceConfigDto ParseOrDefault(string? json, string fallbackDeviceName = "JukePI")
    {
        DeviceConfigDto? parsed = null;
        if (!string.IsNullOrWhiteSpace(json) && json.Trim() != "{}")
        {
            try
            {
                parsed = JsonSerializer.Deserialize<DeviceConfigDto>(json, DeviceJsonOptions.SnakeCase);
            }
            catch (JsonException)
            {
                parsed = null;
            }
        }

        var result = parsed ?? new DeviceConfigDto();
        result.Volume ??= new VolumeConfigDto();
        result.Playback ??= new PlaybackConfigDto();
        result.Display ??= new DisplayConfigDto();
        result.UsageLimits ??= new UsageLimitsConfigDto();
        result.Cloud ??= new CloudAgentConfigDto();
        result.Radio ??= new RadioConfigDto();
        result.Announcement ??= new AnnouncementConfigDto();
        result.AudioNormalization ??= new AudioNormalizationConfigDto();
        result.Ui ??= new UiConfigDto();
        result.Rfid ??= new RfidConfigDto();
        result.SleepTrainer ??= new SleepTrainerConfigDto();
        result.Spotify ??= new SpotifyConfigDto();

        if (string.IsNullOrWhiteSpace(result.DeviceName) ||
            (parsed is null && !string.IsNullOrWhiteSpace(fallbackDeviceName)))
        {
            result.DeviceName = string.IsNullOrWhiteSpace(fallbackDeviceName) ? "JukePI" : fallbackDeviceName.Trim();
        }

        result.ClampAndNormalize();
        return result;
    }

    public void ClampAndNormalize()
    {
        Version = Math.Max(1, Version);
        DeviceName = string.IsNullOrWhiteSpace(DeviceName) ? "JukePI" : DeviceName.Trim();
        if (DeviceName.Length > 200)
        {
            DeviceName = DeviceName[..200];
        }

        Volume.MaxHardwareLimit = Math.Clamp(Volume.MaxHardwareLimit, 1, 100);
        Volume.CurrentVirtualVolume = Math.Clamp(Volume.CurrentVirtualVolume, 0, 100);
        Volume.StartupVolume = Math.Clamp(Volume.StartupVolume, 0, 100);

        Playback.GracePeriodSeconds = Math.Clamp(Playback.GracePeriodSeconds, 1, 300);
        Playback.SeekStepSeconds = Math.Clamp(Playback.SeekStepSeconds, 1, 120);
        var normalizedPresets = (Playback.SleepTimerPresetsMinutes ?? [])
            .Where(m => m >= 1 && m <= 240)
            .Distinct()
            .OrderBy(m => m)
            .ToList();
        Playback.SleepTimerPresetsMinutes = normalizedPresets.Count > 0 ? normalizedPresets : [15, 30, 45, 60];
        Playback.SleepTimerFadeOutSeconds = Math.Clamp(Playback.SleepTimerFadeOutSeconds, 0, 120);

        Display.IdleTimeoutSeconds = Math.Clamp(Display.IdleTimeoutSeconds, 10, 3600);
        Display.DayMascotStart = NormalizeTimeOrDefault(Display.DayMascotStart, "08:00");
        Display.DayMascotEnd = NormalizeTimeOrDefault(Display.DayMascotEnd, "17:00");

        UsageLimits.MorningStart = NormalizeTimeOrDefault(UsageLimits.MorningStart, "07:00");
        UsageLimits.EveningEnd = NormalizeTimeOrDefault(UsageLimits.EveningEnd, "20:00");
        UsageLimits.WeekendMorningStart = NormalizeTimeOrDefault(UsageLimits.WeekendMorningStart, "08:00");
        UsageLimits.WeekendEveningEnd = NormalizeTimeOrDefault(UsageLimits.WeekendEveningEnd, "21:00");

        Cloud.HeartbeatIntervalSeconds = Math.Clamp(Cloud.HeartbeatIntervalSeconds, 5, 300);
        Cloud.MaxDownloadRateKbps = Math.Clamp(Cloud.MaxDownloadRateKbps, 0, 100000);
        Cloud.MinFreeDiskMb = Math.Clamp(Cloud.MinFreeDiskMb, 50, 50000);
        if (Cloud.ServerUrl is not null)
        {
            var trimmedUrl = Cloud.ServerUrl.Trim().TrimEnd('/');
            Cloud.ServerUrl = trimmedUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                              trimmedUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                ? trimmedUrl
                : "https://jukepi.example.com";
        }

        Radio.ReconnectAttempts = Math.Clamp(Radio.ReconnectAttempts, 0, 10);
        Radio.ReconnectDelaySeconds = Math.Clamp(Radio.ReconnectDelaySeconds, 1, 30);
        Radio.ConnectTimeoutSeconds = Math.Clamp(Radio.ConnectTimeoutSeconds, 2, 60);

        Announcement.MinVolume = Math.Clamp(Announcement.MinVolume, 0, 100);
        Announcement.DisplayHoldSeconds = Math.Clamp(Announcement.DisplayHoldSeconds, 1, 60);
        Announcement.TtsEngine = Announcement.TtsEngine?.Trim().ToLowerInvariant() switch
        {
            "auto" or "piper" or "pico2wave" or "espeak-ng" or "chime_only" => Announcement.TtsEngine.Trim().ToLowerInvariant(),
            _ => "chime_only"
        };
        if (string.IsNullOrWhiteSpace(Announcement.PiperModel))
        {
            Announcement.PiperModel = "/home/jukepi/assets/piper/de_DE-thorsten-medium.onnx";
        }
        Announcement.PiperLengthScale = Math.Round(Math.Clamp(Announcement.PiperLengthScale, 0.5, 2.0), 2);

        AudioNormalization.Mode = string.Equals(AudioNormalization.Mode?.Trim(), "track", StringComparison.OrdinalIgnoreCase)
            ? "track"
            : "album";
        AudioNormalization.TargetLufs = Math.Round(Math.Clamp(AudioNormalization.TargetLufs, -30.0, -8.0), 1);
        AudioNormalization.PreampDb = Math.Round(Math.Clamp(AudioNormalization.PreampDb, -15.0, 15.0), 1);
        AudioNormalization.UntaggedFallbackDb = Math.Round(Math.Clamp(AudioNormalization.UntaggedFallbackDb, -15.0, 15.0), 1);
        AudioNormalization.RadioGainDb = Math.Round(Math.Clamp(AudioNormalization.RadioGainDb, -15.0, 6.0), 1);

        Rfid.ClampAndNormalize();
        SleepTrainer.ClampAndNormalize();
        Spotify.ClampAndNormalize();
    }

    public string ToJson() => JsonSerializer.Serialize(this, DeviceJsonOptions.SnakeCase);

    private static readonly string[] AcceptedTimeFormats =
    [
        "HH:mm",
        "H:mm",
        "HH:mm:ss",
        "H:mm:ss",
        "HH:mm:ss.fff",
        "H:mm:ss.fff"
    ];

    public static string NormalizeTimeOrDefault(string? value, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            var trimmed = value.Trim();
            if (TimeOnly.TryParseExact(trimmed, AcceptedTimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            {
                return parsed.ToString("HH:mm", CultureInfo.InvariantCulture);
            }
        }
        return fallback;
    }
}

public sealed class VolumeConfigDto
{
    [JsonPropertyName("max_hardware_limit")]
    public int MaxHardwareLimit { get; set; } = 60;

    [JsonPropertyName("current_virtual_volume")]
    public int CurrentVirtualVolume { get; set; } = 40;

    [JsonPropertyName("startup_volume")]
    public int StartupVolume { get; set; } = 35;
}

public sealed class PlaybackConfigDto
{
    [JsonPropertyName("grace_period_seconds")]
    public int GracePeriodSeconds { get; set; } = 10;

    [JsonPropertyName("seek_step_seconds")]
    public int SeekStepSeconds { get; set; } = 15;

    [JsonPropertyName("sleep_timer_presets_minutes")]
    public List<int> SleepTimerPresetsMinutes { get; set; } = [15, 30, 45, 60];

    [JsonPropertyName("sleep_timer_fade_out_seconds")]
    public int SleepTimerFadeOutSeconds { get; set; } = 30;
}

public sealed class DisplayConfigDto
{
    [JsonPropertyName("idle_timeout_seconds")]
    public int IdleTimeoutSeconds { get; set; } = 300;

    [JsonPropertyName("sleep_mode_enabled")]
    public bool SleepModeEnabled { get; set; } = true;

    [JsonPropertyName("day_mascot_start")]
    public string DayMascotStart { get; set; } = "08:00";

    [JsonPropertyName("day_mascot_end")]
    public string DayMascotEnd { get; set; } = "17:00";

    [JsonPropertyName("ambient_ui_enabled")]
    public bool AmbientUiEnabled { get; set; } = true;
}

public sealed class UsageLimitsConfigDto
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("morning_start")]
    public string MorningStart { get; set; } = "07:00";

    [JsonPropertyName("evening_end")]
    public string EveningEnd { get; set; } = "20:00";

    [JsonPropertyName("weekend_morning_start")]
    public string WeekendMorningStart { get; set; } = "08:00";

    [JsonPropertyName("weekend_evening_end")]
    public string WeekendEveningEnd { get; set; } = "21:00";
}

public sealed class CloudAgentConfigDto
{
    [JsonPropertyName("server_url")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ServerUrl { get; set; }

    [JsonPropertyName("heartbeat_interval_seconds")]
    public int HeartbeatIntervalSeconds { get; set; } = 30;

    [JsonPropertyName("max_download_rate_kbps")]
    public int MaxDownloadRateKbps { get; set; }

    [JsonPropertyName("min_free_disk_mb")]
    public int MinFreeDiskMb { get; set; } = 500;
}

public sealed class RadioConfigDto
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("reconnect_attempts")]
    public int ReconnectAttempts { get; set; } = 3;

    [JsonPropertyName("reconnect_delay_seconds")]
    public int ReconnectDelaySeconds { get; set; } = 3;

    [JsonPropertyName("connect_timeout_seconds")]
    public int ConnectTimeoutSeconds { get; set; } = 10;
}

public sealed class AnnouncementConfigDto
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("min_volume")]
    public int MinVolume { get; set; } = 60;

    [JsonPropertyName("chime_enabled")]
    public bool ChimeEnabled { get; set; } = true;

    [JsonPropertyName("display_hold_seconds")]
    public int DisplayHoldSeconds { get; set; } = 6;

    [JsonPropertyName("tts_engine")]
    public string TtsEngine { get; set; } = "chime_only";

    [JsonPropertyName("piper_model")]
    public string PiperModel { get; set; } = "/home/jukepi/assets/piper/de_DE-thorsten-medium.onnx";

    [JsonPropertyName("piper_length_scale")]
    public double PiperLengthScale { get; set; } = 1.0;
}

public sealed class AudioNormalizationConfigDto
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "album";

    [JsonPropertyName("target_lufs")]
    public double TargetLufs { get; set; } = -18.0;

    [JsonPropertyName("preamp_db")]
    public double PreampDb { get; set; }

    [JsonPropertyName("untagged_fallback_db")]
    public double UntaggedFallbackDb { get; set; } = -3.0;

    [JsonPropertyName("radio_leveling_enabled")]
    public bool RadioLevelingEnabled { get; set; } = true;

    [JsonPropertyName("radio_gain_db")]
    public double RadioGainDb { get; set; } = -4.0;

    [JsonPropertyName("prevent_clipping")]
    public bool PreventClipping { get; set; } = true;
}

public sealed class UiConfigDto
{
    [JsonPropertyName("tiles_enabled")]
    public bool TilesEnabled { get; set; } = true;
}

public sealed class RfidConfigDto
{
    private static readonly HashSet<string> ValidReaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "auto", "rc522", "usb-hid", "usb-serial", "simulated"
    };

    private static readonly HashSet<string> ValidUidFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        "auto", "hex", "decimal", "reverse_hex"
    };

    [JsonPropertyName("reader")]
    public string Reader { get; set; } = "auto";

    [JsonPropertyName("device_path")]
    public string? DevicePath { get; set; }

    [JsonPropertyName("vendor_id")]
    public string? VendorId { get; set; }

    [JsonPropertyName("product_id")]
    public string? ProductId { get; set; }

    [JsonPropertyName("baud_rate")]
    public int BaudRate { get; set; } = 9600;

    [JsonPropertyName("uid_format")]
    public string UidFormat { get; set; } = "auto";

    [JsonPropertyName("removal_timeout_seconds")]
    public double RemovalTimeoutSeconds { get; set; }

    public void ClampAndNormalize()
    {
        var reader = Reader?.Trim().ToLowerInvariant() ?? string.Empty;
        Reader = ValidReaders.Contains(reader) ? reader : "auto";

        DevicePath = string.IsNullOrWhiteSpace(DevicePath) ? null : DevicePath.Trim();
        VendorId = NormalizeUsbHexId(VendorId);
        ProductId = NormalizeUsbHexId(ProductId);

        if (BaudRate <= 0)
            BaudRate = 9600;
        else
            BaudRate = Math.Clamp(BaudRate, 1200, 921600);

        var uidFormat = UidFormat?.Trim().ToLowerInvariant() ?? string.Empty;
        UidFormat = ValidUidFormats.Contains(uidFormat) ? uidFormat : "auto";

        if (double.IsNaN(RemovalTimeoutSeconds) || double.IsInfinity(RemovalTimeoutSeconds))
            RemovalTimeoutSeconds = 0;
        else
            RemovalTimeoutSeconds = Math.Round(Math.Clamp(RemovalTimeoutSeconds, 0.0, 3600.0), 1);
    }

    private static string? NormalizeUsbHexId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[2..];

        if (trimmed.Length == 0 || trimmed.Length > 4)
            return null;

        foreach (var ch in trimmed)
        {
            if (!Uri.IsHexDigit(ch))
                return null;
        }

        return trimmed.PadLeft(4, '0').ToLowerInvariant();
    }
}

public sealed class SleepTrainerConfigDto
{
    public const string DefaultNightColor = "#D95B26";
    public const string DefaultPreWakeColor = "#F5B041";
    public const string DefaultWakeColor = "#43B56C";

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("night_start")]
    public string NightStart { get; set; } = "20:00";

    [JsonPropertyName("wake_time")]
    public string WakeTime { get; set; } = "07:00";

    [JsonPropertyName("weekend_night_start")]
    public string WeekendNightStart { get; set; } = "21:00";

    [JsonPropertyName("weekend_wake_time")]
    public string WeekendWakeTime { get; set; } = "08:00";

    [JsonPropertyName("pre_wake_minutes")]
    public int PreWakeMinutes { get; set; }

    [JsonPropertyName("green_duration_minutes")]
    public int GreenDurationMinutes { get; set; } = 60;

    [JsonPropertyName("night_color")]
    public string NightColor { get; set; } = DefaultNightColor;

    [JsonPropertyName("pre_wake_color")]
    public string PreWakeColor { get; set; } = DefaultPreWakeColor;

    [JsonPropertyName("wake_color")]
    public string WakeColor { get; set; } = DefaultWakeColor;

    [JsonPropertyName("night_brightness_percent")]
    public int NightBrightnessPercent { get; set; } = 25;

    [JsonPropertyName("show_clock")]
    public bool ShowClock { get; set; } = true;

    [JsonPropertyName("show_mascot")]
    public bool ShowMascot { get; set; } = true;

    public void ClampAndNormalize()
    {
        NightStart = DeviceConfigDto.NormalizeTimeOrDefault(NightStart, "20:00");
        WakeTime = DeviceConfigDto.NormalizeTimeOrDefault(WakeTime, "07:00");
        WeekendNightStart = DeviceConfigDto.NormalizeTimeOrDefault(WeekendNightStart, "21:00");
        WeekendWakeTime = DeviceConfigDto.NormalizeTimeOrDefault(WeekendWakeTime, "08:00");
        PreWakeMinutes = Math.Clamp(PreWakeMinutes, 0, 120);
        GreenDurationMinutes = Math.Clamp(GreenDurationMinutes, 5, 240);
        NightColor = NormalizeHexColorOrDefault(NightColor, DefaultNightColor);
        PreWakeColor = NormalizeHexColorOrDefault(PreWakeColor, DefaultPreWakeColor);
        WakeColor = NormalizeHexColorOrDefault(WakeColor, DefaultWakeColor);
        NightBrightnessPercent = Math.Clamp(NightBrightnessPercent, 5, 100);
    }

    public static string NormalizeHexColorOrDefault(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
            return fallback;

        var trimmed = value.Trim();
        if (!trimmed.StartsWith('#'))
            return fallback;

        var hex = trimmed[1..];
        if (hex.Length is not (3 or 6 or 8))
            return fallback;

        foreach (var ch in hex)
        {
            if (!Uri.IsHexDigit(ch))
                return fallback;
        }

        if (hex.Length == 3)
        {
            Span<char> expanded = stackalloc char[7];
            expanded[0] = '#';
            expanded[1] = char.ToUpperInvariant(hex[0]);
            expanded[2] = char.ToUpperInvariant(hex[0]);
            expanded[3] = char.ToUpperInvariant(hex[1]);
            expanded[4] = char.ToUpperInvariant(hex[1]);
            expanded[5] = char.ToUpperInvariant(hex[2]);
            expanded[6] = char.ToUpperInvariant(hex[2]);
            return new string(expanded);
        }

        return "#" + hex[..6].ToUpperInvariant();
    }
}

public sealed class SpotifyConfigDto
{
    public const int DefaultApiPort = 3678;
    public const int DefaultZeroconfPort = 5354;
    public const int DefaultLinkingTimeoutSeconds = 300;
    public const int DefaultBitrate = 160;

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("api_port")]
    public int ApiPort { get; set; } = DefaultApiPort;

    [JsonPropertyName("zeroconf_port")]
    public int ZeroconfPort { get; set; } = DefaultZeroconfPort;

    [JsonPropertyName("linking_timeout_seconds")]
    public int LinkingTimeoutSeconds { get; set; } = DefaultLinkingTimeoutSeconds;

    [JsonPropertyName("bitrate")]
    public int Bitrate { get; set; } = DefaultBitrate;

    [JsonPropertyName("normalisation_enabled")]
    public bool NormalisationEnabled { get; set; } = true;

    [JsonPropertyName("binary_path")]
    public string? BinaryPath { get; set; }

    [JsonPropertyName("device_name")]
    public string? DeviceName { get; set; }

    public void ClampAndNormalize()
    {
        ApiPort = ApiPort is >= 1024 and <= 65535 ? ApiPort : DefaultApiPort;
        ZeroconfPort = ZeroconfPort is >= 1024 and <= 65535 ? ZeroconfPort : DefaultZeroconfPort;
        if (ZeroconfPort == ApiPort)
        {
            ZeroconfPort = ApiPort == DefaultZeroconfPort ? DefaultZeroconfPort + 1 : DefaultZeroconfPort;
        }

        LinkingTimeoutSeconds = Math.Clamp(LinkingTimeoutSeconds, 60, 600);
        Bitrate = Bitrate switch
        {
            96 or 160 or 320 => Bitrate,
            _ => DefaultBitrate
        };

        BinaryPath = string.IsNullOrWhiteSpace(BinaryPath) ? null : BinaryPath.Trim();
        DeviceName = string.IsNullOrWhiteSpace(DeviceName) ? null : DeviceName.Trim();
        if (DeviceName is { Length: > 100 })
        {
            DeviceName = DeviceName[..100];
        }
    }
}

public sealed class SpotifyRuntimeStatusDto
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("binary_installed")]
    public bool BinaryInstalled { get; set; }

    [JsonPropertyName("link_state")]
    public string LinkState { get; set; } = "unlinked";

    [JsonPropertyName("linking_remaining_seconds")]
    public int LinkingRemainingSeconds { get; set; }

    [JsonPropertyName("account_display_name")]
    public string? AccountDisplayName { get; set; }

    [JsonPropertyName("playback_state")]
    public string? PlaybackState { get; set; }

    [JsonPropertyName("error_message")]
    public string? ErrorMessage { get; set; }
}

public sealed class DeviceStatusDto
{
    [JsonPropertyName("screen_mode")]
    public string ScreenMode { get; set; } = "idle";

    [JsonPropertyName("is_playing")]
    public bool IsPlaying { get; set; }

    [JsonPropertyName("is_bedtime")]
    public bool IsBedtime { get; set; }

    [JsonPropertyName("is_sleeping")]
    public bool IsSleeping { get; set; }

    [JsonPropertyName("tag_present")]
    public bool TagPresent { get; set; }

    [JsonPropertyName("current_tag")]
    public string? CurrentTag { get; set; }

    [JsonPropertyName("last_unknown_tag")]
    public string? LastUnknownTag { get; set; }

    [JsonPropertyName("error_message")]
    public string? ErrorMessage { get; set; }

    [JsonPropertyName("media_type")]
    public string MediaType { get; set; } = "album";

    [JsonPropertyName("is_live")]
    public bool IsLive { get; set; }

    [JsonPropertyName("radio_state")]
    public string? RadioState { get; set; }

    [JsonPropertyName("radio_error_message")]
    public string? RadioErrorMessage { get; set; }

    [JsonPropertyName("station_name")]
    public string StationName { get; set; } = string.Empty;

    [JsonPropertyName("station_index")]
    public int StationIndex { get; set; }

    [JsonPropertyName("station_count")]
    public int StationCount { get; set; }

    [JsonPropertyName("track_title")]
    public string TrackTitle { get; set; } = string.Empty;

    [JsonPropertyName("track_artist")]
    public string TrackArtist { get; set; } = string.Empty;

    [JsonPropertyName("track_album")]
    public string TrackAlbum { get; set; } = string.Empty;

    [JsonPropertyName("time_pos")]
    public double TimePos { get; set; }

    [JsonPropertyName("duration")]
    public double Duration { get; set; }

    [JsonPropertyName("track_index")]
    public int TrackIndex { get; set; }

    [JsonPropertyName("virtual_volume")]
    public int VirtualVolume { get; set; } = 35;

    [JsonPropertyName("real_volume")]
    public double RealVolume { get; set; }

    [JsonPropertyName("max_hardware_limit")]
    public int MaxHardwareLimit { get; set; } = 60;

    [JsonPropertyName("sleep_timer_remaining_seconds")]
    public int SleepTimerRemainingSeconds { get; set; }

    [JsonPropertyName("sleep_trainer_phase")]
    public string SleepTrainerPhase { get; set; } = "off";

    [JsonPropertyName("sleep_trainer_preview_active")]
    public bool SleepTrainerPreviewActive { get; set; }

    [JsonPropertyName("uptime_seconds")]
    public long? UptimeSeconds { get; set; }

    [JsonPropertyName("wifi")]
    public WifiStatusDto? Wifi { get; set; }

    [JsonPropertyName("alarm")]
    public AlarmRuntimeStatusDto? Alarm { get; set; }

    [JsonPropertyName("announcement")]
    public AnnouncementStatusDto? Announcement { get; set; }

    [JsonPropertyName("current_album")]
    public ActiveAlbumStatusDto? CurrentAlbum { get; set; }

    [JsonPropertyName("spotify")]
    public SpotifyRuntimeStatusDto? Spotify { get; set; }

    public static DeviceStatusDto ParseOrDefault(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Trim() == "{}")
        {
            return new DeviceStatusDto();
        }

        try
        {
            return JsonSerializer.Deserialize<DeviceStatusDto>(json, DeviceJsonOptions.SnakeCase)
                ?? new DeviceStatusDto();
        }
        catch (JsonException)
        {
            return new DeviceStatusDto();
        }
    }
}

public sealed class ActiveAlbumStatusDto
{
    [JsonPropertyName("album_id")]
    public string? AlbumId { get; set; }

    [JsonPropertyName("tag_id")]
    public string? TagId { get; set; }

    [JsonPropertyName("titel")]
    public string? Titel { get; set; }

    [JsonPropertyName("interpret")]
    public string? Interpret { get; set; }

    [JsonPropertyName("audiobook")]
    public bool Audiobook { get; set; }
}

public sealed class WifiStatusDto
{
    [JsonPropertyName("connected")]
    public bool Connected { get; set; }

    [JsonPropertyName("ssid")]
    public string Ssid { get; set; } = string.Empty;

    [JsonPropertyName("signal_dbm")]
    public int? SignalDbm { get; set; }

    [JsonPropertyName("signal_percent")]
    public int? SignalPercent { get; set; }

    [JsonPropertyName("ip_address")]
    public string IpAddress { get; set; } = string.Empty;
}

public sealed class AlarmRuntimeStatusDto
{
    [JsonPropertyName("state")]
    public string State { get; set; } = "idle";

    [JsonPropertyName("active_alarm_id")]
    public string? ActiveAlarmId { get; set; }

    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("time")]
    public string Time { get; set; } = string.Empty;

    [JsonPropertyName("snooze_count")]
    public int SnoozeCount { get; set; }

    [JsonPropertyName("max_snooze_count")]
    public int MaxSnoozeCount { get; set; }

    [JsonPropertyName("snooze_until")]
    public string? SnoozeUntil { get; set; }

    [JsonPropertyName("next_alarm")]
    public NextAlarmStatusDto? NextAlarm { get; set; }
}

public sealed class NextAlarmStatusDto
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

public sealed class AnnouncementStatusDto
{
    [JsonPropertyName("active")]
    public bool Active { get; set; }

    [JsonPropertyName("text")]
    public string Text { get; set; } = string.Empty;

    [JsonPropertyName("icon")]
    public string Icon { get; set; } = string.Empty;

    [JsonPropertyName("phase")]
    public string? Phase { get; set; }
}

public sealed class AlarmSoundDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("label")]
    public string? Label { get; set; }

    [JsonPropertyName("filename")]
    public string Filename { get; set; } = string.Empty;

    public string DisplayName => !string.IsNullOrWhiteSpace(Name)
        ? Name
        : (!string.IsNullOrWhiteSpace(Label) ? Label : Filename);

    public static IReadOnlyList<AlarmSoundDto> ParseList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Trim() == "[]")
        {
            return Array.Empty<AlarmSoundDto>();
        }

        try
        {
            var items = JsonSerializer.Deserialize<List<AlarmSoundDto>>(json, DeviceJsonOptions.SnakeCase);
            return items?.Where(i => !string.IsNullOrWhiteSpace(i.Filename)).ToList()
                ?? new List<AlarmSoundDto>();
        }
        catch (JsonException)
        {
            return Array.Empty<AlarmSoundDto>();
        }
    }
}

public sealed class AlbumStatisticsDocumentDto
{
    [JsonPropertyName("album_stats")]
    public AlbumStatsSummaryDto AlbumStats { get; set; } = new();

    [JsonPropertyName("tracks")]
    public Dictionary<string, TrackStatsDto> Tracks { get; set; } = new();

    public static AlbumStatisticsDocumentDto ParseOrDefault(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Trim() == "{}")
        {
            return new AlbumStatisticsDocumentDto();
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<AlbumStatisticsDocumentDto>(json, DeviceJsonOptions.SnakeCase);
            if (parsed is null)
            {
                return new AlbumStatisticsDocumentDto();
            }

            parsed.AlbumStats ??= new AlbumStatsSummaryDto();
            parsed.Tracks ??= new Dictionary<string, TrackStatsDto>();
            return parsed;
        }
        catch (JsonException)
        {
            return new AlbumStatisticsDocumentDto();
        }
    }
}

public sealed class AlbumStatsSummaryDto
{
    [JsonPropertyName("play_count")]
    public int PlayCount { get; set; }

    [JsonPropertyName("completed_count")]
    public int CompletedCount { get; set; }

    [JsonPropertyName("total_listen_seconds")]
    public double TotalListenSeconds { get; set; }

    [JsonPropertyName("first_played_at")]
    public string? FirstPlayedAt { get; set; }

    [JsonPropertyName("last_played_at")]
    public string? LastPlayedAt { get; set; }
}

public sealed class TrackStatsDto
{
    [JsonPropertyName("track_index")]
    public int TrackIndex { get; set; }

    [JsonPropertyName("filename")]
    public string Filename { get; set; } = string.Empty;

    [JsonPropertyName("play_count")]
    public int PlayCount { get; set; }

    [JsonPropertyName("completed_count")]
    public int CompletedCount { get; set; }

    [JsonPropertyName("skipped_count")]
    public int SkippedCount { get; set; }

    [JsonPropertyName("aborted_count")]
    public int AbortedCount { get; set; }

    [JsonPropertyName("total_listen_seconds")]
    public double TotalListenSeconds { get; set; }

    [JsonPropertyName("last_played_at")]
    public string? LastPlayedAt { get; set; }
}
