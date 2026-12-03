using System.Globalization;
using JukePI.Shared.Dtos;

namespace JukePI.Pi.Core;

public enum SleepPhase
{
    Off,
    Night,
    PreWake,
    WakeOk
}

public interface ISleepTrainerScheduler
{
    SleepPhase EvaluatePhase(SleepTrainerConfigDto? config, DateTime localNow);
    string ToProtocolString(SleepPhase phase);
    bool TryParsePhase(string? value, out SleepPhase phase);
    string ResolvePhaseColorHex(SleepTrainerConfigDto? config, SleepPhase phase);
    double ResolveDimOpacity(SleepTrainerConfigDto? config, SleepPhase phase);
}

/// <summary>
/// Evaluates the active Sleep Trainer / OK-to-Wake phase from schedule windows and local wall-clock time.
/// </summary>
public sealed class SleepTrainerScheduler : ISleepTrainerScheduler
{
    private const string DefaultOffColor = "#10141A";

    public SleepPhase EvaluatePhase(SleepTrainerConfigDto? config, DateTime localNow)
    {
        if (config is null || !config.Enabled)
        {
            return SleepPhase.Off;
        }

        var preWakeMinutes = Math.Clamp(config.PreWakeMinutes, 0, 120);
        var greenDurationMinutes = Math.Clamp(config.GreenDurationMinutes, 5, 240);

        Span<DateTime> anchorDays =
        [
            localNow.Date.AddDays(-1),
            localNow.Date,
            localNow.Date.AddDays(1)
        ];

        // Evaluate in strict precedence order across candidate days: WakeOk > PreWake > Night.
        foreach (var day in anchorDays)
        {
            var (_, wakeAt, wakeEnd, _) = BuildWindowForAnchorDay(day, config, preWakeMinutes, greenDurationMinutes);
            if (localNow >= wakeAt && localNow < wakeEnd)
            {
                return SleepPhase.WakeOk;
            }
        }

        if (preWakeMinutes > 0)
        {
            foreach (var day in anchorDays)
            {
                var (_, wakeAt, _, preWakeStart) = BuildWindowForAnchorDay(day, config, preWakeMinutes, greenDurationMinutes);
                if (localNow >= preWakeStart && localNow < wakeAt)
                {
                    return SleepPhase.PreWake;
                }
            }
        }

        foreach (var day in anchorDays)
        {
            var (nightStart, _, _, preWakeStart) = BuildWindowForAnchorDay(day, config, preWakeMinutes, greenDurationMinutes);
            if (nightStart < preWakeStart && localNow >= nightStart && localNow < preWakeStart)
            {
                return SleepPhase.Night;
            }
        }

        return SleepPhase.Off;
    }

    public string ToProtocolString(SleepPhase phase) => phase switch
    {
        SleepPhase.Night => "night",
        SleepPhase.PreWake => "pre_wake",
        SleepPhase.WakeOk => "wake_ok",
        _ => "off"
    };

    public bool TryParsePhase(string? value, out SleepPhase phase)
    {
        switch ((value ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "off":
                phase = SleepPhase.Off;
                return true;
            case "night":
                phase = SleepPhase.Night;
                return true;
            case "pre_wake":
            case "prewake":
                phase = SleepPhase.PreWake;
                return true;
            case "wake_ok":
            case "wakeok":
            case "wake":
                phase = SleepPhase.WakeOk;
                return true;
            default:
                phase = SleepPhase.Off;
                return false;
        }
    }

    public string ResolvePhaseColorHex(SleepTrainerConfigDto? config, SleepPhase phase)
    {
        return phase switch
        {
            SleepPhase.Night => SleepTrainerConfigDto.NormalizeHexColorOrDefault(
                config?.NightColor,
                SleepTrainerConfigDto.DefaultNightColor),
            SleepPhase.PreWake => SleepTrainerConfigDto.NormalizeHexColorOrDefault(
                config?.PreWakeColor,
                SleepTrainerConfigDto.DefaultPreWakeColor),
            SleepPhase.WakeOk => SleepTrainerConfigDto.NormalizeHexColorOrDefault(
                config?.WakeColor,
                SleepTrainerConfigDto.DefaultWakeColor),
            _ => DefaultOffColor
        };
    }

    public double ResolveDimOpacity(SleepTrainerConfigDto? config, SleepPhase phase)
    {
        var brightness = Math.Clamp(config?.NightBrightnessPercent ?? 25, 5, 100);
        return phase switch
        {
            SleepPhase.Night => Math.Clamp(1.0 - (brightness / 100.0), 0.0, 0.95),
            SleepPhase.PreWake => Math.Clamp(1.0 - (Math.Min(100, brightness + 25) / 100.0), 0.0, 0.70),
            _ => 0.0
        };
    }

    private static (DateTime NightStart, DateTime WakeAt, DateTime WakeEnd, DateTime PreWakeStart) BuildWindowForAnchorDay(
        DateTime anchorDay,
        SleepTrainerConfigDto config,
        int preWakeMinutes,
        int greenDurationMinutes)
    {
        var wakeTime = IsWeekend(anchorDay.DayOfWeek)
            ? ParseTime(config.WeekendWakeTime, 8, 0)
            : ParseTime(config.WakeTime, 7, 0);

        var wakeAt = anchorDay.Add(wakeTime);
        var wakeEnd = wakeAt.AddMinutes(greenDurationMinutes);
        var preWakeStart = wakeAt.AddMinutes(-preWakeMinutes);

        var prevDay = anchorDay.AddDays(-1);
        var prevNightTime = IsWeekend(prevDay.DayOfWeek)
            ? ParseTime(config.WeekendNightStart, 21, 0)
            : ParseTime(config.NightStart, 20, 0);
        var sameDayNightTime = IsWeekend(anchorDay.DayOfWeek)
            ? ParseTime(config.WeekendNightStart, 21, 0)
            : ParseTime(config.NightStart, 20, 0);

        var nightStart = prevNightTime > wakeTime
            ? prevDay.Add(prevNightTime)
            : anchorDay.Add(sameDayNightTime);

        return (nightStart, wakeAt, wakeEnd, preWakeStart);
    }

    private static bool IsWeekend(DayOfWeek dayOfWeek)
        => dayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;

    private static TimeSpan ParseTime(string? value, int fallbackHour, int fallbackMinute)
    {
        if (!string.IsNullOrWhiteSpace(value) &&
            TimeOnly.TryParseExact(value.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return parsed.ToTimeSpan();
        }

        return new TimeSpan(fallbackHour, fallbackMinute, 0);
    }
}
