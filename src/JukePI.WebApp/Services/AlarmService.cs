using System.Text.Json;
using JukePI.WebApp.Data;
using JukePI.WebApp.Data.Entities;
using JukePI.WebApp.Realtime;
using Microsoft.EntityFrameworkCore;
using JukePI.Shared.Protocol;

namespace JukePI.WebApp.Services;

public sealed record AlarmInput(
    string Time,
    string Label,
    bool Enabled,
    int[] Weekdays,
    string Sound,
    int Volume,
    int FadeInSeconds,
    int SnoozeMinutes,
    int MaxSnoozeCount);

public sealed record AlarmDto(
    Guid Id,
    Guid DeviceId,
    string Time,
    string Label,
    bool Enabled,
    int[] Weekdays,
    string Sound,
    int Volume,
    int FadeInSeconds,
    int SnoozeMinutes,
    int MaxSnoozeCount,
    DateTimeOffset UpdatedAt)
{
    private static readonly string[] WeekdayNamesDe = ["Mo", "Di", "Mi", "Do", "Fr", "Sa", "So"];

    public string RepeatSummaryDe
    {
        get
        {
            var sorted = Weekdays.Where(d => d is >= 0 and <= 6).Distinct().OrderBy(d => d).ToArray();
            if (sorted.Length == 0) return "Einmalig";
            if (sorted.SequenceEqual([0, 1, 2, 3, 4, 5, 6])) return "Täglich";
            if (sorted.SequenceEqual([0, 1, 2, 3, 4])) return "Mo–Fr";
            if (sorted.SequenceEqual([5, 6])) return "Sa, So";
            return string.Join(", ", sorted.Select(d => WeekdayNamesDe[d]));
        }
    }
}

public sealed record AlarmMutationResult(
    bool Succeeded,
    bool DeliveredLive,
    bool QueuedForSync,
    string Message,
    AlarmDto? Alarm = null);

public interface IAlarmService
{
    Task<IReadOnlyList<AlarmDto>> GetAlarmsAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default);

    Task<AlarmMutationResult> CreateAlarmAsync(
        Guid householdId,
        Guid deviceId,
        AlarmInput input,
        CancellationToken cancellationToken = default);

    Task<AlarmMutationResult> UpdateAlarmAsync(
        Guid householdId,
        Guid deviceId,
        Guid alarmId,
        AlarmInput input,
        CancellationToken cancellationToken = default);

    Task<AlarmMutationResult> ToggleAlarmAsync(
        Guid householdId,
        Guid deviceId,
        Guid alarmId,
        bool enabled,
        CancellationToken cancellationToken = default);

    Task<AlarmMutationResult> DeleteAlarmAsync(
        Guid householdId,
        Guid deviceId,
        Guid alarmId,
        CancellationToken cancellationToken = default);
}

public sealed class AlarmService : IAlarmService
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(5);

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IDeviceConnectionManager _connectionManager;
    private readonly ISyncQueueService _syncQueue;
    private readonly IDeviceEventBus _eventBus;

    public AlarmService(
        IDbContextFactory<AppDbContext> dbFactory,
        IDeviceConnectionManager connectionManager,
        ISyncQueueService syncQueue,
        IDeviceEventBus eventBus)
    {
        _dbFactory = dbFactory;
        _connectionManager = connectionManager;
        _syncQueue = syncQueue;
        _eventBus = eventBus;
    }

    public async Task<IReadOnlyList<AlarmDto>> GetAlarmsAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var alarms = await db.Alarms
            .AsNoTracking()
            .Where(a => a.DeviceId == deviceId && a.Device.HouseholdId == householdId)
            .OrderBy(a => a.Time)
            .ThenBy(a => a.Label)
            .ToListAsync(cancellationToken);

        return alarms.Select(ToDto).ToList();
    }

    public async Task<AlarmMutationResult> CreateAlarmAsync(
        Guid householdId,
        Guid deviceId,
        AlarmInput input,
        CancellationToken cancellationToken = default)
    {
        var validationError = ValidateInput(input, out var cleanTime, out var cleanLabel, out var cleanWeekdays, out var cleanSound);
        if (validationError is not null)
        {
            return new AlarmMutationResult(false, false, false, validationError);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var ownsDevice = await db.Devices.AsNoTracking().AnyAsync(
            d => d.Id == deviceId && d.HouseholdId == householdId,
            cancellationToken);
        if (!ownsDevice)
        {
            return new AlarmMutationResult(false, false, false, "JukePI nicht gefunden.");
        }

        var alarm = new Alarm
        {
            DeviceId = deviceId,
            Time = cleanTime,
            Label = cleanLabel,
            Enabled = input.Enabled,
            WeekdaysJson = JsonSerializer.Serialize(cleanWeekdays),
            Sound = cleanSound,
            Volume = Math.Clamp(input.Volume, 5, 100),
            FadeInSeconds = Math.Clamp(input.FadeInSeconds, 0, 120),
            SnoozeMinutes = Math.Clamp(input.SnoozeMinutes, 1, 30),
            MaxSnoozeCount = Math.Clamp(input.MaxSnoozeCount, 0, 10),
            UpdatedAt = DateTimeOffset.UtcNow
        };

        db.Alarms.Add(alarm);
        await db.SaveChangesAsync(cancellationToken);

        var syncRes = await SyncAllAlarmsToDeviceAsync(householdId, deviceId, cancellationToken);
        return new AlarmMutationResult(
            true,
            syncRes.DeliveredLive,
            syncRes.QueuedForSync,
            syncRes.DeliveredLive
                ? $"Wecker „{alarm.Label}“ ({alarm.Time}) erstellt und auf die JukePI übertragen."
                : $"Wecker „{alarm.Label}“ ({alarm.Time}) gespeichert – wird übertragen, sobald die Box wieder online ist.",
            ToDto(alarm));
    }

    public async Task<AlarmMutationResult> UpdateAlarmAsync(
        Guid householdId,
        Guid deviceId,
        Guid alarmId,
        AlarmInput input,
        CancellationToken cancellationToken = default)
    {
        var validationError = ValidateInput(input, out var cleanTime, out var cleanLabel, out var cleanWeekdays, out var cleanSound);
        if (validationError is not null)
        {
            return new AlarmMutationResult(false, false, false, validationError);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var alarm = await db.Alarms.FirstOrDefaultAsync(
            a => a.Id == alarmId && a.DeviceId == deviceId && a.Device.HouseholdId == householdId,
            cancellationToken);

        if (alarm is null)
        {
            return new AlarmMutationResult(false, false, false, "Wecker nicht gefunden.");
        }

        alarm.Time = cleanTime;
        alarm.Label = cleanLabel;
        alarm.Enabled = input.Enabled;
        alarm.WeekdaysJson = JsonSerializer.Serialize(cleanWeekdays);
        alarm.Sound = cleanSound;
        alarm.Volume = Math.Clamp(input.Volume, 5, 100);
        alarm.FadeInSeconds = Math.Clamp(input.FadeInSeconds, 0, 120);
        alarm.SnoozeMinutes = Math.Clamp(input.SnoozeMinutes, 1, 30);
        alarm.MaxSnoozeCount = Math.Clamp(input.MaxSnoozeCount, 0, 10);
        alarm.UpdatedAt = DateTimeOffset.UtcNow;

        await db.SaveChangesAsync(cancellationToken);

        var syncRes = await SyncAllAlarmsToDeviceAsync(householdId, deviceId, cancellationToken);
        return new AlarmMutationResult(
            true,
            syncRes.DeliveredLive,
            syncRes.QueuedForSync,
            syncRes.DeliveredLive
                ? $"Wecker „{alarm.Label}“ aktualisiert und übertragen."
                : $"Wecker „{alarm.Label}“ gespeichert – wird übertragen, sobald die Box wieder online ist.",
            ToDto(alarm));
    }

    public async Task<AlarmMutationResult> ToggleAlarmAsync(
        Guid householdId,
        Guid deviceId,
        Guid alarmId,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var alarm = await db.Alarms.FirstOrDefaultAsync(
            a => a.Id == alarmId && a.DeviceId == deviceId && a.Device.HouseholdId == householdId,
            cancellationToken);

        if (alarm is null)
        {
            return new AlarmMutationResult(false, false, false, "Wecker nicht gefunden.");
        }

        alarm.Enabled = enabled;
        alarm.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);

        var syncRes = await SyncAllAlarmsToDeviceAsync(householdId, deviceId, cancellationToken);
        var stateLabel = enabled ? "aktiviert" : "deaktiviert";
        return new AlarmMutationResult(
            true,
            syncRes.DeliveredLive,
            syncRes.QueuedForSync,
            syncRes.DeliveredLive
                ? $"Wecker „{alarm.Label}“ {stateLabel}."
                : $"Wecker „{alarm.Label}“ {stateLabel} – wird übertragen, sobald die Box wieder online ist.",
            ToDto(alarm));
    }

    public async Task<AlarmMutationResult> DeleteAlarmAsync(
        Guid householdId,
        Guid deviceId,
        Guid alarmId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var alarm = await db.Alarms.FirstOrDefaultAsync(
            a => a.Id == alarmId && a.DeviceId == deviceId && a.Device.HouseholdId == householdId,
            cancellationToken);

        if (alarm is null)
        {
            return new AlarmMutationResult(false, false, false, "Wecker nicht gefunden.");
        }

        var label = alarm.Label;
        db.Alarms.Remove(alarm);
        await db.SaveChangesAsync(cancellationToken);

        var syncRes = await SyncAllAlarmsToDeviceAsync(householdId, deviceId, cancellationToken);
        return new AlarmMutationResult(
            true,
            syncRes.DeliveredLive,
            syncRes.QueuedForSync,
            syncRes.DeliveredLive
                ? $"Wecker „{label}“ gelöscht."
                : $"Wecker „{label}“ gelöscht – wird übertragen, sobald die Box wieder online ist.");
    }

    private async Task<(bool DeliveredLive, bool QueuedForSync)> SyncAllAlarmsToDeviceAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var alarms = await db.Alarms
            .AsNoTracking()
            .Where(a => a.DeviceId == deviceId)
            .OrderBy(a => a.Time)
            .ThenBy(a => a.Label)
            .ToListAsync(cancellationToken);

        var payload = new
        {
            alarms = alarms.Select(a => new
            {
                id = a.Id.ToString("D"),
                label = a.Label,
                enabled = a.Enabled,
                time = a.Time,
                weekdays = ParseWeekdays(a.WeekdaysJson),
                sound = a.Sound,
                target_volume = a.Volume,
                fade_in_seconds = a.FadeInSeconds,
                snooze_minutes = a.SnoozeMinutes,
                max_snooze_count = a.MaxSnoozeCount,
                auto_stop_minutes = 15,
                bypass_bedtime = true
            }).ToList()
        };

        _eventBus.Publish(new DeviceAlarmsUpdatedEvent(householdId, deviceId, DateTimeOffset.UtcNow));

        if (_connectionManager.IsConnected(deviceId))
        {
            var ack = await _connectionManager.SendCommandAndWaitAckAsync(
                deviceId,
                DeviceEnvelope.CreateCommand(DeviceActions.ApplyAlarms, payload),
                CommandTimeout,
                cancellationToken);

            if (ack?.Ok == true)
            {
                var pending = await db.SyncJobs
                    .Where(j =>
                        j.DeviceId == deviceId &&
                        j.JobType == SyncJobType.SyncAlarms &&
                        (j.Status == SyncJobStatus.Pending || j.Status == SyncJobStatus.InProgress))
                    .ToListAsync(cancellationToken);
                if (pending.Count > 0)
                {
                    var now = DateTimeOffset.UtcNow;
                    foreach (var job in pending)
                    {
                        job.Status = SyncJobStatus.Cancelled;
                        job.UpdatedAt = now;
                    }
                    await db.SaveChangesAsync(cancellationToken);
                }

                return (true, false);
            }
        }

        await _syncQueue.EnqueueJobAsync(
            deviceId,
            SyncJobType.SyncAlarms,
            payload,
            albumId: null,
            replacePendingOfSameType: true,
            sendWakeupIfOnline: false,
            cancellationToken: cancellationToken);

        return (false, true);
    }

    private static string? ValidateInput(
        AlarmInput input,
        out string cleanTime,
        out string cleanLabel,
        out int[] cleanWeekdays,
        out string cleanSound)
    {
        cleanTime = string.Empty;
        cleanLabel = string.Empty;
        cleanWeekdays = Array.Empty<int>();
        cleanSound = string.Empty;

        if (!TimeOnly.TryParseExact((input.Time ?? string.Empty).Trim(), "HH:mm", out var parsedTime))
        {
            return "Bitte gib eine gültige Uhrzeit ein.";
        }

        cleanTime = parsedTime.ToString("HH:mm");
        cleanLabel = string.IsNullOrWhiteSpace(input.Label) ? "Wecker" : input.Label.Trim();
        if (cleanLabel.Length > 60)
        {
            cleanLabel = cleanLabel[..60];
        }

        cleanWeekdays = (input.Weekdays ?? Array.Empty<int>())
            .Where(d => d is >= 0 and <= 6)
            .Distinct()
            .OrderBy(d => d)
            .ToArray();

        cleanSound = (input.Sound ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(cleanSound) &&
            (cleanSound.Contains('/') || cleanSound.Contains('\\') || cleanSound.Contains("..") ||
             !cleanSound.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase)))
        {
            return "Ungültiger Klingelton (nur MP3-Dateien erlaubt).";
        }

        return null;
    }

    private static AlarmDto ToDto(Alarm alarm) => new(
        alarm.Id,
        alarm.DeviceId,
        alarm.Time,
        alarm.Label,
        alarm.Enabled,
        ParseWeekdays(alarm.WeekdaysJson),
        alarm.Sound,
        alarm.Volume,
        alarm.FadeInSeconds,
        alarm.SnoozeMinutes,
        alarm.MaxSnoozeCount,
        alarm.UpdatedAt);

    private static int[] ParseWeekdays(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Array.Empty<int>();
        }

        try
        {
            var days = JsonSerializer.Deserialize<int[]>(json);
            return days?.Where(d => d is >= 0 and <= 6).Distinct().OrderBy(d => d).ToArray()
                ?? Array.Empty<int>();
        }
        catch (JsonException)
        {
            return Array.Empty<int>();
        }
    }
}
