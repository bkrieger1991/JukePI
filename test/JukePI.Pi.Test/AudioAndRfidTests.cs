using JukePI.Pi.Core;
using JukePI.Shared.Dtos;
using Xunit;

namespace JukePI.Pi.Test;

public sealed class AudioAndRfidTests
{
    [Fact]
    public void MpvAudioEngine_MapsVirtualVolumeWithHardwareLimit()
    {
        Assert.Equal(0.0, MpvAudioEngine.VirtualToRealVolume(-10, 80));
        Assert.Equal(0.0, MpvAudioEngine.VirtualToRealVolume(0, 80));
        Assert.Equal(40.0, MpvAudioEngine.VirtualToRealVolume(50, 80));
        Assert.Equal(80.0, MpvAudioEngine.VirtualToRealVolume(100, 80));
        Assert.Equal(80.0, MpvAudioEngine.VirtualToRealVolume(150, 80));
        Assert.Equal(50.0, MpvAudioEngine.VirtualToRealVolume(50, 100));
        Assert.Equal(0.5, MpvAudioEngine.VirtualToRealVolume(50, 0));
        Assert.Equal(33.33, MpvAudioEngine.VirtualToRealVolume(33.333, 100));
        Assert.Equal(50.0, MpvAudioEngine.RealToVirtualVolume(40.0, 80));
    }

    [Fact]
    public void MpvAudioEngine_SetVirtualVolumeAndAddVolume_ClampAndEnforceHardwareLimit()
    {
        var engine = new MpvAudioEngine(
            socketPath: Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.sock"),
            startupVolume: 30,
            maxHardwareLimit: 60);

        Assert.Equal(30, engine.StartupVolume);
        Assert.Equal(30.0, engine.VirtualVolume);
        Assert.Equal(60, engine.MaxHardwareLimit);

        Assert.Equal(30.0, engine.SetVirtualVolume(50.0));
        Assert.Equal(50.0, engine.VirtualVolume);

        Assert.Equal(45.0, engine.AddVolume(25));
        Assert.Equal(75.0, engine.VirtualVolume);

        Assert.Equal(60.0, engine.AddVolume(50));
        Assert.Equal(100.0, engine.VirtualVolume);

        Assert.Equal(40.0, engine.SetVirtualVolume(100.0, maxHardwareLimit: 40));
        Assert.Equal(40, engine.MaxHardwareLimit);
    }

    [Fact]
    public void MpvAudioEngine_BuildsReplayGainAndRadioFilterProperties()
    {
        var cfg = new AudioNormalizationConfigDto
        {
            Enabled = true,
            Mode = "track",
            PreampDb = 1.5,
            UntaggedFallbackDb = -3.0,
            PreventClipping = true,
            RadioLevelingEnabled = true,
            RadioGainDb = -4.0
        };

        var props = MpvAudioEngine.BuildMpvReplayGainProperties(cfg);
        Assert.Equal("track", props["replaygain"]);
        Assert.Equal("1.5", props["replaygain-preamp"]);
        Assert.Equal("-3", props["replaygain-fallback"]);
        Assert.Equal("no", props["replaygain-clip"]);

        var fallbackModeProps = MpvAudioEngine.BuildMpvReplayGainProperties(new AudioNormalizationConfigDto
        {
            Enabled = true,
            Mode = "unknown",
            PreventClipping = false
        });
        Assert.Equal("album", fallbackModeProps["replaygain"]);
        Assert.Equal("yes", fallbackModeProps["replaygain-clip"]);

        var disabledProps = MpvAudioEngine.BuildMpvReplayGainProperties(new AudioNormalizationConfigDto { Enabled = false });
        Assert.Equal("no", disabledProps["replaygain"]);

        var radioFilter = MpvAudioEngine.BuildRadioAudioFilter(cfg);
        Assert.Contains("volume=-4.0dB", radioFilter);
        Assert.Contains("dynaudnorm", radioFilter);

        var positiveGainFilter = MpvAudioEngine.BuildRadioAudioFilter(new AudioNormalizationConfigDto
        {
            Enabled = true,
            RadioLevelingEnabled = true,
            RadioGainDb = 2.5
        });
        Assert.Contains("volume=+2.5dB", positiveGainFilter);

        var zeroGainFilter = MpvAudioEngine.BuildRadioAudioFilter(new AudioNormalizationConfigDto
        {
            Enabled = true,
            RadioLevelingEnabled = true,
            RadioGainDb = 0.0
        });
        Assert.DoesNotContain("volume=", zeroGainFilter);
        Assert.Contains("dynaudnorm", zeroGainFilter);

        Assert.Equal(string.Empty, MpvAudioEngine.BuildRadioAudioFilter(new AudioNormalizationConfigDto { Enabled = false }));
        Assert.Equal(string.Empty, MpvAudioEngine.BuildRadioAudioFilter(new AudioNormalizationConfigDto { Enabled = true, RadioLevelingEnabled = false }));
    }

    [Fact]
    public void MpvAudioEngine_RejectsInvalidStreamUrlsWithoutStartingMpv()
    {
        var engine = new MpvAudioEngine(
            socketPath: Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.sock"));

        Assert.False(engine.LoadStream(string.Empty));
        Assert.False(engine.LoadStream("file:///etc/passwd"));
        Assert.False(engine.LoadStream("ftp://example.com/stream.mp3"));
        Assert.False(engine.IsProcessRunning);
    }

    [Fact]
    public void Mfrc522HardwareReader_ConvertsUidToSimpleMfrc522Decimal()
    {
        // Standard 4-byte UID: bcc = 0x12 ^ 0x34 ^ 0x56 ^ 0x78 = 0x08
        var decimalUid = Mfrc522HardwareReader.ConvertUidBytesToSimpleMfrc522Decimal([0x12, 0x34, 0x56, 0x78]);
        // big-endian 0x1234567808 = 78187493384
        Assert.Equal("78187493384", decimalUid);
    }

    [Fact]
    public void RfidService_DebouncesShortReadDropoutsBeforeTagRemoved()
    {
        var placed = new List<string>();
        var removed = 0;

        var svc = new RfidService(
            onTagPlaced: tag => placed.Add(tag),
            onTagRemoved: _ => removed++,
            removalDebounceSeconds: 1.2);

        // Tag placed at t = 10.0
        svc.ProcessPollSample("TAG123", 10.0);
        Assert.Single(placed);
        Assert.Equal("TAG123", placed[0]);
        Assert.True(svc.TagPresent);

        // Brief RF dropout at t = 10.5 (0.5s < 1.2s) must NOT remove tag
        svc.ProcessPollSample(null, 10.5);
        Assert.Equal(0, removed);
        Assert.True(svc.TagPresent);

        // Tag returns at t = 10.8 -> still same tag, should NOT re-trigger OnTagPlaced
        svc.ProcessPollSample("TAG123", 10.8);
        Assert.Single(placed);
        Assert.Equal(0, removed);

        // Tag gone at t = 11.0, then at t = 12.25 (1.25s >= 1.2s) -> fires OnTagRemoved
        svc.ProcessPollSample(null, 11.0);
        Assert.Equal(0, removed);
        svc.ProcessPollSample(null, 12.25);
        Assert.Equal(1, removed);
        Assert.False(svc.TagPresent);
        Assert.Null(svc.CurrentTagId);
    }

    [Fact]
    public void SimulatedRfidReader_FeedsRealDebounceDropoutAndMockFileThroughRfidService()
    {
        var clockNow = 100.0;
        var tempFile = Path.Combine(Path.GetTempPath(), $"jukepi_rfid_mock_{Guid.NewGuid():N}.txt");
        try
        {
            var reader = new SimulatedRfidReader(mockFilePath: tempFile, clockSeconds: () => clockNow);
            var placed = new List<string>();
            var removed = 0;

            var svc = new RfidService(
                onTagPlaced: placed.Add,
                onTagRemoved: _ => removed++,
                removalDebounceSeconds: 1.2,
                reader: reader);

            // In-memory tag placement
            reader.PlaceTag("  584193028194 ");
            svc.ProcessPollSample(reader.ReadUidNoBlock(), clockNow);
            Assert.Single(placed);
            Assert.Equal("584193028194", placed[0]);

            // Brief 0.5s RF dropout -> stays below 1.2s debounce, then recovers
            reader.SimulateDropout(TimeSpan.FromSeconds(0.5));
            clockNow += 0.3;
            svc.ProcessPollSample(reader.ReadUidNoBlock(), clockNow);
            Assert.Equal(0, removed);
            Assert.True(svc.TagPresent);

            clockNow += 0.4; // past 0.5s dropout -> UID returns
            Assert.Equal("584193028194", reader.ReadUidNoBlock());
            svc.ProcessPollSample(reader.ReadUidNoBlock(), clockNow);
            Assert.Single(placed);

            // Mock file overrides UID cleanly when non-empty
            File.WriteAllText(tempFile, "9988776655\r\n");
            clockNow += 0.2;
            svc.ProcessPollSample(reader.ReadUidNoBlock(), clockNow);
            Assert.Equal(2, placed.Count);
            Assert.Equal("9988776655", placed[1]);

            // Removing both file tag and in-memory tag triggers OnTagRemoved after 1.2s
            File.WriteAllText(tempFile, string.Empty);
            reader.RemoveTag();
            clockNow += 0.2;
            svc.ProcessPollSample(reader.ReadUidNoBlock(), clockNow);
            Assert.Equal(0, removed);

            clockNow += 1.3;
            svc.ProcessPollSample(reader.ReadUidNoBlock(), clockNow);
            Assert.Equal(1, removed);
            Assert.False(svc.TagPresent);
        }
        finally
        {
            try { File.Delete(tempFile); } catch { }
        }
    }
}
