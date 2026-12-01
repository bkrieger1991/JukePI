using System.Text.Json;
using JukePI.Pi.Core;
using JukePI.Shared.Dtos;
using JukePI.Shared.Protocol;
using Xunit;

namespace JukePI.Pi.Test;

public sealed class SleepTimerTests
{
    [Fact]
    public void SleepTimerService_StartExtendCancelAndFade_WorkWithFakeClock()
    {
        double clock = 1000.0;
        var timer = new SleepTimerService(() => clock);

        Assert.False(timer.IsActive);
        Assert.Equal(0, timer.GetRemainingWholeSeconds());

        timer.Start(minutes: 1, fadeOutSeconds: 30.0);
        Assert.True(timer.IsActive);
        Assert.False(timer.IsFading);
        Assert.Equal(60, timer.GetRemainingWholeSeconds());

        // Not in fade window yet at remaining = 35s
        clock = 1025.0;
        var tickBeforeFade = timer.Tick(50.0);
        Assert.True(tickBeforeFade.IsActive);
        Assert.False(tickBeforeFade.IsFading);
        Assert.Null(tickBeforeFade.TargetVirtualVolume);
        Assert.False(tickBeforeFade.Expired);
        Assert.Equal(35, timer.GetRemainingWholeSeconds());

        // Enter fade window at remaining = 30s -> 100% of user volume (50.0)
        clock = 1030.0;
        var tick30 = timer.Tick(50.0);
        Assert.True(tick30.IsFading);
        Assert.Equal(50.0, tick30.TargetVirtualVolume);

        // Halfway through fade at remaining = 15s -> 50% of 50.0 = 25.0
        clock = 1045.0;
        var tick15 = timer.Tick(50.0);
        Assert.True(tick15.IsFading);
        Assert.Equal(25.0, tick15.TargetVirtualVolume);

        // Remaining = 6s -> 20% of 50.0 = 10.0
        clock = 1054.0;
        var tick6 = timer.Tick(50.0);
        Assert.True(tick6.IsFading);
        Assert.Equal(10.0, tick6.TargetVirtualVolume);

        // Extending while fading moves out of fade window and restores volume
        timer.Extend(additionalMinutes: 2, fadeOutSeconds: 30.0);
        var tickAfterExtend = timer.Tick(50.0);
        Assert.True(tickAfterExtend.IsActive);
        Assert.False(tickAfterExtend.IsFading);
        Assert.Equal(50.0, tickAfterExtend.TargetVirtualVolume);
        Assert.Equal(126, timer.GetRemainingWholeSeconds());

        // Cancel clears state and reports whether fade had been active (no longer fading after tick)
        Assert.True(timer.Cancel(out var wasFading));
        Assert.False(wasFading);
        Assert.False(timer.IsActive);
        Assert.False(timer.Cancel(out _));
    }

    [Fact]
    public void SleepTimerService_ShortTimerFadeAndExpiry_WorkCorrectly()
    {
        double clock = 200.0;
        var timer = new SleepTimerService(() => clock);

        // 1 min timer with requested 120s fade clamps fade duration to 60s
        timer.Start(minutes: 1, fadeOutSeconds: 120.0);

        clock = 230.0; // remaining = 30s out of 60s -> ratio 0.5 -> 40.0 * 0.5 = 20.0
        var tickMid = timer.Tick(40.0);
        Assert.True(tickMid.IsFading);
        Assert.Equal(20.0, tickMid.TargetVirtualVolume);

        clock = 260.0; // expired
        var tickExpired = timer.Tick(40.0);
        Assert.False(tickExpired.IsActive);
        Assert.True(tickExpired.Expired);
        Assert.Equal(0.0, tickExpired.RemainingSeconds);
        Assert.False(timer.IsActive);
    }

    [Fact]
    public void SleepTimerService_CancelDuringFade_ReportsWasFading()
    {
        double clock = 500.0;
        var timer = new SleepTimerService(() => clock);
        timer.Start(minutes: 1, fadeOutSeconds: 30.0);

        clock = 550.0;
        var fadingTick = timer.Tick(60.0);
        Assert.True(fadingTick.IsFading);

        Assert.True(timer.Cancel(out var wasFading));
        Assert.True(wasFading);
        Assert.False(timer.IsActive);
        Assert.False(timer.IsFading);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(241)]
    public void SleepTimerService_InvalidMinutes_ThrowsArgumentOutOfRangeException(int invalidMinutes)
    {
        var timer = new SleepTimerService(() => 100.0);
        Assert.Throws<ArgumentOutOfRangeException>(() => timer.Start(invalidMinutes));
        Assert.Throws<ArgumentOutOfRangeException>(() => timer.Extend(invalidMinutes));
    }

    [Fact]
    public void ProtocolAndDtos_SleepTimerFields_SerializeAndClampCorrectly()
    {
        Assert.Equal("SET_SLEEP_TIMER", DeviceActions.SetSleepTimer);
        Assert.Equal("CANCEL_SLEEP_TIMER", DeviceActions.CancelSleepTimer);

        var cmd = DeviceEnvelope.CreateCommand(DeviceActions.SetSleepTimer, new { minutes = 30, extend = true });
        var json = JsonSerializer.Serialize(cmd, DeviceEnvelope.SerializerOptions);
        var roundTrip = JsonSerializer.Deserialize<DeviceEnvelope>(json, DeviceEnvelope.SerializerOptions);
        Assert.NotNull(roundTrip);
        Assert.Equal(DeviceActions.SetSleepTimer, roundTrip!.Action);
        Assert.Equal(30, roundTrip.Payload.GetProperty("minutes").GetInt32());
        Assert.True(roundTrip.Payload.GetProperty("extend").GetBoolean());

        var cfg = new DeviceConfigDto();
        cfg.Playback.SleepTimerPresetsMinutes = [60, -5, 15, 15, 300, 30];
        cfg.Playback.SleepTimerFadeOutSeconds = 999;
        cfg.ClampAndNormalize();

        Assert.Equal([15, 30, 60], cfg.Playback.SleepTimerPresetsMinutes);
        Assert.Equal(120, cfg.Playback.SleepTimerFadeOutSeconds);

        var statusJson = "{\"screen_mode\":\"playing\",\"sleep_timer_remaining_seconds\":420}";
        var parsedStatus = DeviceStatusDto.ParseOrDefault(statusJson);
        Assert.Equal(420, parsedStatus.SleepTimerRemainingSeconds);
    }
}
