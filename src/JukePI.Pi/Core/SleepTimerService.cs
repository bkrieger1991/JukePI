namespace JukePI.Pi.Core;

public readonly record struct SleepTimerTickResult(
    bool IsActive,
    bool IsFading,
    double? TargetVirtualVolume,
    bool Expired,
    double RemainingSeconds);

public interface ISleepTimerService
{
    bool IsActive { get; }
    bool IsFading { get; }
    void Start(int minutes, double fadeOutSeconds = 30.0, double? now = null);
    void Extend(int additionalMinutes, double fadeOutSeconds = 30.0, double? now = null);
    bool Cancel(out bool wasFading);
    double GetRemainingSeconds(double? now = null);
    int GetRemainingWholeSeconds(double? now = null);
    SleepTimerTickResult Tick(double userVirtualVolume, double? now = null);
}

/// <summary>
/// In-memory wall-clock sleep timer with linear volume fade-out.
/// Countdown runs strictly by wall clock even when playback is paused.
/// </summary>
public sealed class SleepTimerService : ISleepTimerService
{
    public const int MinMinutes = 1;
    public const int MaxMinutes = 240;
    public const double FadeVolumeStepThreshold = 0.5;

    private readonly Func<double> _clock;
    private double? _expiresAt;
    private double _fadeDurationSeconds;
    private bool _isFading;
    private double? _lastAppliedFadeVolume;

    public SleepTimerService(Func<double>? clock = null)
    {
        _clock = clock ?? DefaultClock;
    }

    public bool IsActive => _expiresAt.HasValue;
    public bool IsFading => _isFading;

    public void Start(int minutes, double fadeOutSeconds = 30.0, double? now = null)
    {
        if (minutes < MinMinutes || minutes > MaxMinutes)
            throw new ArgumentOutOfRangeException(nameof(minutes), minutes, $"Sleep timer minutes must be between {MinMinutes} and {MaxMinutes}.");

        var currentTime = now ?? _clock();
        var totalSeconds = minutes * 60.0;
        _expiresAt = currentTime + totalSeconds;
        _fadeDurationSeconds = Math.Clamp(fadeOutSeconds, 0.0, totalSeconds);
        _isFading = false;
        _lastAppliedFadeVolume = null;
    }

    public void Extend(int additionalMinutes, double fadeOutSeconds = 30.0, double? now = null)
    {
        if (additionalMinutes < MinMinutes || additionalMinutes > MaxMinutes)
            throw new ArgumentOutOfRangeException(nameof(additionalMinutes), additionalMinutes, $"Additional sleep timer minutes must be between {MinMinutes} and {MaxMinutes}.");

        var currentTime = now ?? _clock();
        if (!_expiresAt.HasValue)
        {
            Start(additionalMinutes, fadeOutSeconds, currentTime);
            return;
        }

        _expiresAt = _expiresAt.Value + (additionalMinutes * 60.0);
        var remaining = Math.Max(0.0, _expiresAt.Value - currentTime);
        _fadeDurationSeconds = Math.Max(_fadeDurationSeconds, Math.Clamp(fadeOutSeconds, 0.0, remaining));
    }

    public bool Cancel(out bool wasFading)
    {
        wasFading = _isFading;
        var wasActive = _expiresAt.HasValue;
        Clear();
        return wasActive;
    }

    public double GetRemainingSeconds(double? now = null)
    {
        if (!_expiresAt.HasValue)
            return 0.0;

        var currentTime = now ?? _clock();
        return Math.Max(0.0, _expiresAt.Value - currentTime);
    }

    public int GetRemainingWholeSeconds(double? now = null)
    {
        var remaining = GetRemainingSeconds(now);
        return remaining <= 0.0 ? 0 : (int)Math.Ceiling(remaining);
    }

    public SleepTimerTickResult Tick(double userVirtualVolume, double? now = null)
    {
        if (!_expiresAt.HasValue)
            return new SleepTimerTickResult(false, false, null, false, 0.0);

        var currentTime = now ?? _clock();
        var remaining = _expiresAt.Value - currentTime;
        if (remaining <= 0.0)
        {
            Clear();
            return new SleepTimerTickResult(false, false, null, true, 0.0);
        }

        var clampedUserVolume = Math.Clamp(userVirtualVolume, 0.0, 100.0);
        if (_fadeDurationSeconds > 0.0 && remaining <= _fadeDurationSeconds)
        {
            _isFading = true;
            var ratio = Math.Clamp(remaining / _fadeDurationSeconds, 0.0, 1.0);
            var desired = Math.Round(clampedUserVolume * ratio, 1);

            double? targetVolume = null;
            if (!_lastAppliedFadeVolume.HasValue || Math.Abs(desired - _lastAppliedFadeVolume.Value) >= FadeVolumeStepThreshold)
            {
                _lastAppliedFadeVolume = desired;
                targetVolume = desired;
            }

            return new SleepTimerTickResult(true, true, targetVolume, false, remaining);
        }

        double? restoredVolume = null;
        if (_isFading)
        {
            _isFading = false;
            _lastAppliedFadeVolume = null;
            restoredVolume = clampedUserVolume;
        }

        return new SleepTimerTickResult(true, false, restoredVolume, false, remaining);
    }

    private void Clear()
    {
        _expiresAt = null;
        _fadeDurationSeconds = 0.0;
        _isFading = false;
        _lastAppliedFadeVolume = null;
    }

    private static double DefaultClock()
        => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
}
