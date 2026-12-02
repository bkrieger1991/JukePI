using JukePI.Pi.Core;
using JukePI.Shared.Dtos;
using Xunit;

namespace JukePI.Pi.Test;

public sealed class AudioAndRfidTests
{
    [Fact]
    public void VolumeScaler_And_MpvPlaybackBackend_MapVirtualVolumeWithHardwareLimit()
    {
        Assert.Equal(0.0, VolumeScaler.VirtualToRealVolume(-10, 80));
        Assert.Equal(0.0, VolumeScaler.VirtualToRealVolume(0, 80));
        Assert.Equal(40.0, VolumeScaler.VirtualToRealVolume(50, 80));
        Assert.Equal(80.0, VolumeScaler.VirtualToRealVolume(100, 80));
        Assert.Equal(80.0, VolumeScaler.VirtualToRealVolume(150, 80));
        Assert.Equal(50.0, VolumeScaler.VirtualToRealVolume(50, 100));
        Assert.Equal(0.5, VolumeScaler.VirtualToRealVolume(50, 0));
        Assert.Equal(33.33, VolumeScaler.VirtualToRealVolume(33.333, 100));
        Assert.Equal(50.0, VolumeScaler.RealToVirtualVolume(40.0, 80));

        Assert.Equal(40.0, MpvPlaybackBackend.VirtualToRealVolume(50, 80));
        Assert.Equal(50.0, MpvPlaybackBackend.RealToVirtualVolume(40.0, 80));
    }

    [Fact]
    public void MpvPlaybackBackend_SetVirtualVolumeAndAddVolume_ClampAndEnforceHardwareLimit()
    {
        var backend = new MpvPlaybackBackend(
            socketPath: Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.sock"),
            startupVolume: 30,
            maxHardwareLimit: 60);

        Assert.Equal("mpv", backend.BackendName);
        Assert.Equal(30, backend.StartupVolume);
        Assert.Equal(30.0, backend.VirtualVolume);
        Assert.Equal(60, backend.MaxHardwareLimit);

        Assert.Equal(30.0, backend.SetVirtualVolume(50.0));
        Assert.Equal(50.0, backend.VirtualVolume);

        Assert.Equal(45.0, backend.AddVolume(25));
        Assert.Equal(75.0, backend.VirtualVolume);

        Assert.Equal(60.0, backend.AddVolume(50));
        Assert.Equal(100.0, backend.VirtualVolume);

        Assert.Equal(40.0, backend.SetVirtualVolume(100.0, maxHardwareLimit: 40));
        Assert.Equal(40, backend.MaxHardwareLimit);
    }

    [Fact]
    public void MpvPlaybackBackend_BuildsReplayGainAndRadioFilterProperties()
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

        var props = MpvPlaybackBackend.BuildMpvReplayGainProperties(cfg);
        Assert.Equal("track", props["replaygain"]);
        Assert.Equal("1.5", props["replaygain-preamp"]);
        Assert.Equal("-3", props["replaygain-fallback"]);
        Assert.Equal("no", props["replaygain-clip"]);

        var fallbackModeProps = MpvPlaybackBackend.BuildMpvReplayGainProperties(new AudioNormalizationConfigDto
        {
            Enabled = true,
            Mode = "unknown",
            PreventClipping = false
        });
        Assert.Equal("album", fallbackModeProps["replaygain"]);
        Assert.Equal("yes", fallbackModeProps["replaygain-clip"]);

        var disabledProps = MpvPlaybackBackend.BuildMpvReplayGainProperties(new AudioNormalizationConfigDto { Enabled = false });
        Assert.Equal("no", disabledProps["replaygain"]);

        var radioFilter = MpvPlaybackBackend.BuildRadioAudioFilter(cfg);
        Assert.Contains("volume=-4.0dB", radioFilter);
        Assert.Contains("dynaudnorm", radioFilter);

        var positiveGainFilter = MpvPlaybackBackend.BuildRadioAudioFilter(new AudioNormalizationConfigDto
        {
            Enabled = true,
            RadioLevelingEnabled = true,
            RadioGainDb = 2.5
        });
        Assert.Contains("volume=+2.5dB", positiveGainFilter);

        var zeroGainFilter = MpvPlaybackBackend.BuildRadioAudioFilter(new AudioNormalizationConfigDto
        {
            Enabled = true,
            RadioLevelingEnabled = true,
            RadioGainDb = 0.0
        });
        Assert.DoesNotContain("volume=", zeroGainFilter);
        Assert.Contains("dynaudnorm", zeroGainFilter);

        Assert.Equal(string.Empty, MpvPlaybackBackend.BuildRadioAudioFilter(new AudioNormalizationConfigDto { Enabled = false }));
        Assert.Equal(string.Empty, MpvPlaybackBackend.BuildRadioAudioFilter(new AudioNormalizationConfigDto { Enabled = true, RadioLevelingEnabled = false }));
    }

    [Fact]
    public void MpvPlaybackBackend_RejectsInvalidStreamUrlsWithoutStartingMpv()
    {
        var backend = new MpvPlaybackBackend(
            socketPath: Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.sock"));

        Assert.False(backend.LoadStream(string.Empty));
        Assert.False(backend.LoadStream("file:///etc/passwd"));
        Assert.False(backend.LoadStream("ftp://example.com/stream.mp3"));
        Assert.False(backend.IsRunning);
    }

    [Fact]
    public void MpvPlaybackBackend_PollStatus_RaisesStateChangedOnFirstPollAndTransitions()
    {
        var backend = new MpvPlaybackBackend(
            socketPath: Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.sock"));

        var events = new List<PlaybackStatus>();
        backend.StateChanged += status => events.Add(status);

        // First poll observes initial state and raises StateChanged once; second identical poll does not.
        backend.PollStatus();
        backend.PollStatus();

        Assert.Single(events);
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

    [Fact]
    public void WindowsPlaybackBackend_EnforcesVolumeCapRejectsInvalidStreamAndReportsIdleStatus()
    {
        using var backend = new WindowsPlaybackBackend(startupVolume: 40, maxHardwareLimit: 50);

        Assert.Equal("windows-wasapi", backend.BackendName);
        Assert.Equal(40, backend.StartupVolume);
        Assert.Equal(40.0, backend.VirtualVolume);
        Assert.Equal(50, backend.MaxHardwareLimit);
        Assert.True(backend.Start());
        Assert.True(backend.IsRunning);

        Assert.Equal(25.0, backend.SetVirtualVolume(50.0));
        Assert.Equal(50.0, backend.VirtualVolume);

        Assert.Equal(40.0, backend.AddVolume(30));
        Assert.Equal(80.0, backend.VirtualVolume);

        Assert.Equal(30.0, backend.SetVirtualVolume(100.0, maxHardwareLimit: 30));
        Assert.Equal(30, backend.MaxHardwareLimit);

        Assert.False(backend.LoadStream("ftp://not-http.example/stream.mp3"));
        Assert.False(backend.LoadAlarmFile("   "));

        backend.ClearLoop();
        var status = backend.PollStatus(fallbackTimePos: 12.0);
        Assert.Equal(30.0, status.Volume);
        Assert.True(status.IdleActive);
        Assert.True(status.Paused);
        Assert.Equal(12.0, status.TimePos);

        backend.StopBackend();
        Assert.False(backend.IsRunning);
    }

    [Fact]
    public void WindowsPlaybackBackend_LoadAlbumFiles_StartsPlayingImmediatelyWithoutPauseToggle()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var tempWav = Path.Combine(Path.GetTempPath(), $"jukepi_silent_{Guid.NewGuid():N}.wav");
        try
        {
            WriteSilentWavFile(tempWav, durationMs: 200);

            using var backend = new WindowsPlaybackBackend(startupVolume: 35, maxHardwareLimit: 60);
            backend.LoadAlbumFiles([tempWav]);
            var status = backend.PollStatus();

            // On headless CI without an audio endpoint WasapiOut throws and marks EofReached=true.
            if (!status.EofReached)
            {
                Assert.False(status.Paused);
                Assert.False(status.IdleActive);
            }
        }
        finally
        {
            try { File.Delete(tempWav); } catch { }
        }
    }

    [Fact]
    public async Task WindowsPlaybackBackend_NextPrevAndStop_DoNotDeadlockWhilePlaying()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var wav1 = Path.Combine(Path.GetTempPath(), $"jukepi_deadlock_1_{Guid.NewGuid():N}.wav");
        var wav2 = Path.Combine(Path.GetTempPath(), $"jukepi_deadlock_2_{Guid.NewGuid():N}.wav");
        try
        {
            WriteSilentWavFile(wav1, durationMs: 500);
            WriteSilentWavFile(wav2, durationMs: 500);

            using var backend = new WindowsPlaybackBackend(startupVolume: 35, maxHardwareLimit: 60);
            backend.LoadAlbumFiles([wav1, wav2]);
            await Task.Delay(50);

            var switchTask = Task.Run(() =>
            {
                backend.NextTrack();
                backend.PrevTrack();
                backend.SelectTrack(1);
                backend.Stop();
            });

            var completed = await Task.WhenAny(switchTask, Task.Delay(TimeSpan.FromSeconds(5))) == switchTask;
            Assert.True(completed, "Deadlock detected while switching tracks on WindowsPlaybackBackend.");
            await switchTask;
        }
        finally
        {
            try { File.Delete(wav1); } catch { }
            try { File.Delete(wav2); } catch { }
        }
    }

    private static void WriteSilentWavFile(string path, int durationMs)
    {
        const int sampleRate = 44100;
        const short channels = 1;
        const short bitsPerSample = 16;
        var dataBytes = (sampleRate * durationMs / 1000) * (bitsPerSample / 8);

        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
        bw.Write("RIFF"u8.ToArray());
        bw.Write(36 + dataBytes);
        bw.Write("WAVE"u8.ToArray());
        bw.Write("fmt "u8.ToArray());
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(sampleRate * channels * (bitsPerSample / 8));
        bw.Write((short)(channels * (bitsPerSample / 8)));
        bw.Write(bitsPerSample);
        bw.Write("data"u8.ToArray());
        bw.Write(dataBytes);
        bw.Write(new byte[dataBytes]);
    }
}
