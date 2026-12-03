using System.Text.Json;
using System.Text.Json.Serialization;

namespace JukePI.Shared.Protocol;

public static class DeviceWebSocketCloseCodes
{
    public const int DeviceRevoked = 4001;
}

public static class DeviceMessageTypes
{
    public const string Command = "COMMAND";
    public const string Event = "EVENT";
    public const string Ack = "ACK";
}

public static class DeviceActions
{
    // Events (Pi -> Cloud)
    public const string DeviceHello = "DEVICE_HELLO";
    public const string StatusSnapshot = "STATUS_SNAPSHOT";
    public const string Heartbeat = "HEARTBEAT";
    public const string UnknownTagScanned = "UNKNOWN_TAG_SCANNED";
    public const string SyncProgress = "SYNC_PROGRESS";
    public const string SyncJobResult = "SYNC_JOB_RESULT";
    public const string ProgressUpdated = "PROGRESS_UPDATED";
    public const string StatisticsDelta = "STATISTICS_DELTA";
    public const string AnnouncementReply = "ANNOUNCEMENT_REPLY";
    public const string LocalLibraryInventory = "LOCAL_LIBRARY_INVENTORY";

    // Commands (Cloud -> Pi)
    public const string SyncWakeup = "SYNC_WAKEUP";
    public const string SetVolume = "SET_VOLUME";
    public const string SetSleepTimer = "SET_SLEEP_TIMER";
    public const string CancelSleepTimer = "CANCEL_SLEEP_TIMER";
    public const string ApplyConfig = "APPLY_CONFIG";
    public const string ApplyAlarms = "APPLY_ALARMS";
    public const string AlarmTest = "ALARM_TEST";
    public const string AlarmSnooze = "ALARM_SNOOZE";
    public const string AlarmDismiss = "ALARM_DISMISS";
    public const string AnnounceTts = "ANNOUNCE_TTS";
    public const string AnnounceAudio = "ANNOUNCE_AUDIO";
    public const string AnnounceDismiss = "ANNOUNCE_DISMISS";
    public const string ResetAlbumProgress = "RESET_ALBUM_PROGRESS";
    public const string ResetAlbumStats = "RESET_ALBUM_STATS";
    public const string RescanLibrary = "RESCAN_LIBRARY";
    public const string SystemReboot = "SYSTEM_REBOOT";
    public const string SystemRestartPlayer = "SYSTEM_RESTART_PLAYER";
    public const string SystemShutdown = "SYSTEM_SHUTDOWN";
    public const string SleepTrainerPreview = "SLEEP_TRAINER_PREVIEW";
    public const string SpotifyStartLinking = "SPOTIFY_START_LINKING";
    public const string SpotifyCancelLinking = "SPOTIFY_CANCEL_LINKING";
    public const string SpotifyDisconnect = "SPOTIFY_DISCONNECT";
}

public sealed class DeviceEnvelope
{
    [JsonPropertyName("v")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString();

    [JsonPropertyName("type")]
    public string Type { get; set; } = DeviceMessageTypes.Event;

    [JsonPropertyName("action")]
    public string Action { get; set; } = string.Empty;

    [JsonPropertyName("ts")]
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;

    [JsonPropertyName("reply_to")]
    public string? ReplyTo { get; set; }

    [JsonPropertyName("ok")]
    public bool? Ok { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("payload")]
    public JsonElement Payload { get; set; } = EmptyObject;

    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement.Clone();

    public static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    public static DeviceEnvelope CreateCommand(string action, object? payload = null)
    {
        var payloadElement = payload is null
            ? EmptyObject
            : JsonSerializer.SerializeToElement(payload, SerializerOptions);

        return new DeviceEnvelope
        {
            Version = 1,
            Id = Guid.NewGuid().ToString(),
            Type = DeviceMessageTypes.Command,
            Action = action,
            Timestamp = DateTimeOffset.UtcNow,
            ReplyTo = null,
            Ok = true,
            Error = null,
            Payload = payloadElement
        };
    }

    public static DeviceEnvelope CreateAck(string replyToId, string action, bool ok = true, string? error = null, object? payload = null)
    {
        var payloadElement = payload is null
            ? EmptyObject
            : JsonSerializer.SerializeToElement(payload, SerializerOptions);

        return new DeviceEnvelope
        {
            Version = 1,
            Id = Guid.NewGuid().ToString(),
            Type = DeviceMessageTypes.Ack,
            Action = action,
            Timestamp = DateTimeOffset.UtcNow,
            ReplyTo = replyToId,
            Ok = ok,
            Error = error,
            Payload = payloadElement
        };
    }
}
