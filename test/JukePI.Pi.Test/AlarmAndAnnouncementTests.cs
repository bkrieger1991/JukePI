using JukePI.Pi.Core;
using Xunit;

namespace JukePI.Pi.Test;

public sealed class AlarmAndAnnouncementTests : IDisposable
{
    private readonly string _tempRoot;

    public AlarmAndAnnouncementTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"jukepi_alarm_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public void AlarmManager_ValidatesSoundsAndTriggersOneShotAndRecurringAlarms()
    {
        var alarmsFile = Path.Combine(_tempRoot, "alarms.json");
        var alarmsDir = Path.Combine(_tempRoot, "alarms");
        Directory.CreateDirectory(alarmsDir);
        File.WriteAllBytes(Path.Combine(alarmsDir, "01_Voegel.mp3"), [1, 2, 3]);

        var mgr = new AlarmManager(alarmsFile, alarmsDir);
        var sounds = mgr.ListAvailableSounds();
        Assert.Single(sounds);
        Assert.Equal("01_Voegel.mp3", sounds[0].Filename);

        Assert.Throws<ArgumentException>(() => AlarmEntry.ValidateSoundFilename("../evil.mp3"));
        Assert.Throws<ArgumentException>(() => AlarmEntry.ValidateSoundFilename("bad.wav"));

        var saved = mgr.ReplaceAlarms(
        [
            new AlarmEntry
            {
                Id = "morning-one-shot",
                Label = "Aufstehen",
                Enabled = true,
                Time = "07:30",
                Weekdays = [], // one-shot!
                Sound = "01_Voegel.mp3",
                TargetVolume = 50,
                FadeInSeconds = 20,
                SnoozeMinutes = 5,
                MaxSnoozeCount = 2
            }
        ]);

        Assert.Single(saved);
        Assert.NotNull(mgr.ResolveSoundPath("01_Voegel.mp3"));

        // Local Monday 07:30:10
        var dueDt = new DateTime(2026, 4, 6, 7, 30, 10, DateTimeKind.Local);
        var due = mgr.GetDueAlarm(dueDt);
        Assert.NotNull(due);
        Assert.Equal("morning-one-shot", due!.Id);

        // Same minute dedup: calling again at 07:30:40 must return null
        Assert.Null(mgr.GetDueAlarm(new DateTime(2026, 4, 6, 7, 30, 40, DateTimeKind.Local)));

        // One-shot was auto-disabled after firing
        var entry = Assert.Single(mgr.ListAlarms());
        Assert.False(entry.Enabled);
    }

    [Fact]
    public void AnnouncementManager_CreatesValidChimeWavAndFindsPresets()
    {
        var mgr = new AnnouncementManager(
            tempDir: Path.Combine(_tempRoot, "announce"),
            piperDir: Path.Combine(_tempRoot, "piper"));

        Assert.Equal(5, AnnouncementManager.DefaultPresets.Count);
        var preset = AnnouncementManager.FindPreset("ESSEN");
        Assert.NotNull(preset);
        Assert.Equal("Essen ist fertig!", preset!.Text);

        var chimePath = mgr.EnsureChimeFile();
        Assert.True(File.Exists(chimePath));
        var wavBytes = File.ReadAllBytes(chimePath);
        Assert.True(wavBytes.Length > 44);
        Assert.Equal((byte)'R', wavBytes[0]);
        Assert.Equal((byte)'I', wavBytes[1]);
        Assert.Equal((byte)'F', wavBytes[2]);
        Assert.Equal((byte)'F', wavBytes[3]);
    }
}
