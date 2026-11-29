using System.Text.Json;
using JukePI.Pi.Core;
using Xunit;

namespace JukePI.Pi.Test;

public sealed class ConfigAndLibraryTests : IDisposable
{
    private readonly string _tempRoot;

    public ConfigAndLibraryTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"jukepi_pi_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public void ConfigManager_CreatesDefaultsAndDeepMergesUpdates()
    {
        var cfgPath = Path.Combine(_tempRoot, "config.json");
        var mgr = new ConfigManager(cfgPath);

        var initial = mgr.GetConfig();
        Assert.Equal(35, initial.Volume.StartupVolume);
        Assert.Equal(60, initial.Volume.MaxHardwareLimit);
        Assert.Equal(10, initial.Playback.GracePeriodSeconds);
        Assert.False(File.Exists(cfgPath));

        var updated = mgr.UpdateFromJson("""
            {
              "volume": { "startup_volume": 45, "max_hardware_limit": 80 },
              "radio": { "enabled": false }
            }
            """);

        Assert.True(File.Exists(cfgPath));

        Assert.Equal(45, updated.Volume.StartupVolume);
        Assert.Equal(80, updated.Volume.MaxHardwareLimit);
        Assert.False(updated.Radio.Enabled);
        // Unmodified defaults remain intact
        Assert.Equal(10, updated.Playback.GracePeriodSeconds);

        var reloaded = new ConfigManager(cfgPath).GetConfig();
        Assert.Equal(45, reloaded.Volume.StartupVolume);
        Assert.Equal(80, reloaded.Volume.MaxHardwareLimit);
    }

    [Fact]
    public void LibraryScanner_ScansAlbumsAudiobooksAndRadiosIgnoringHiddenDirs()
    {
        var musicDir = Path.Combine(_tempRoot, "music");
        Directory.CreateDirectory(musicDir);

        // Regular album
        var albumDir = Path.Combine(musicDir, "Kinderlieder");
        Directory.CreateDirectory(albumDir);
        File.WriteAllText(Path.Combine(albumDir, "01 - Lied.mp3"), "audio");
        File.WriteAllText(Path.Combine(albumDir, "02 - Zwei.mp3"), "audio2");
        File.WriteAllText(Path.Combine(albumDir, "cover.jpg"), "img");
        File.WriteAllText(Path.Combine(albumDir, "album.json"), """
            {
              "album_id": "alb-1",
              "tag_id": "111222333",
              "titel": "Best Of",
              "interpret": "Die Band",
              "files": ["01 - Lied.mp3", "02 - Zwei.mp3"],
              "cover": "cover.jpg",
              "custom_extra": "preserve-me"
            }
            """);

        // Audiobook with string-typed boolean and resume fields
        var bookDir = Path.Combine(musicDir, "Hoerbuch");
        Directory.CreateDirectory(bookDir);
        File.WriteAllText(Path.Combine(bookDir, "kap1.mp3"), "chap1");
        File.WriteAllText(Path.Combine(bookDir, "album.json"), """
            {
              "album_id": "book-1",
              "tag_id": "444555666",
              "titel": "Spannende Geschichte",
              "interpret": "Erzähler",
              "audiobook": "yes",
              "saved_track_index": 0,
              "saved_time_pos": 42.5,
              "files": ["kap1.mp3"],
              "tracks": [{ "title": "Kapitel Eins", "file": "kap1.mp3", "duration": 180.0 }]
            }
            """);

        // Multi-station web radio
        var radioDir = Path.Combine(musicDir, "RadioBox");
        Directory.CreateDirectory(radioDir);
        File.WriteAllText(Path.Combine(radioDir, "album.json"), """
            {
              "album_id": "rad-1",
              "tag_id": "777888999",
              "titel": "Kinderradio",
              "interpret": "Live",
              "media_type": "radio",
              "stations": [
                { "name": "Sender 1", "stream_url": "https://example.org/s1.mp3" },
                { "name": "Sender 2", "stream_url": "https://example.org/s2.mp3" }
              ]
            }
            """);

        // Hidden staging dir should be ignored
        var hiddenDir = Path.Combine(musicDir, ".staging", "ignored");
        Directory.CreateDirectory(hiddenDir);
        File.WriteAllText(Path.Combine(hiddenDir, "album.json"), """
            { "album_id": "ignored", "tag_id": "000", "titel": "Ignored" }
            """);

        var scanner = new LibraryScanner(musicDir);
        var map = scanner.Scan();

        Assert.Equal(3, map.Count);
        Assert.NotNull(scanner.FindAlbum("alb-1"));
        Assert.Null(scanner.FindAlbum("ignored"));

        var book = scanner.GetAlbum("444555666");
        Assert.NotNull(book);
        Assert.True(book!.Audiobook);
        Assert.Equal(42.5, book.SavedTimePos);
        Assert.Single(book.Tracks);

        var radio = scanner.GetAlbum("777888999");
        Assert.NotNull(radio);
        Assert.True(radio!.IsRadio);
        Assert.True(radio.IsMultiStation);
        Assert.Equal(2, radio.ItemCount);

        // Save and reset progress preserving existing fields
        Assert.True(scanner.SaveAudiobookProgress(book.TagId, 0, 99.25));
        using (var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(bookDir, "album.json"))))
        {
            Assert.Equal(99.25, doc.RootElement.GetProperty("saved_time_pos").GetDouble());
        }

        Assert.True(scanner.ResetAudiobookProgress(book));
        Assert.Equal(0.0, book.SavedTimePos);

        var inv = scanner.BuildInstalledAlbumsInventory();
        Assert.Equal(3, inv.Count);
    }

    [Fact]
    public void PiPaths_ResolvesConfigAndConsolidatedAssetsInAppDirectory()
    {
        var appDir = PiPaths.ResolveAppDir();
        var assetsDir = PiPaths.ResolveAssetsDir();

        Assert.Equal(Path.Combine(appDir, "config.json"), PiPaths.ResolveConfigPath());
        Assert.Equal(Path.Combine(appDir, "alarms.json"), PiPaths.ResolveAlarmsFile());
        Assert.Equal(Path.Combine(appDir, "device_credentials.json"), PiPaths.ResolveCredentialsPath());
        Assert.Equal(Path.Combine(appDir, "assets"), assetsDir);
        Assert.Equal(Path.Combine(assetsDir, "piper"), PiPaths.ResolvePiperDir());
        Assert.Equal("alarms", Path.GetFileName(PiPaths.ResolveAlarmsDir()));

        var dayPath = PiPaths.ResolveDayMascotPaths().FirstOrDefault(File.Exists);
        var eveningPath = PiPaths.ResolveEveningMascotPaths().FirstOrDefault(File.Exists);
        var bedtimePath = PiPaths.ResolveBedtimeMascotPaths().FirstOrDefault(File.Exists);
        var splashPath = PiPaths.ResolveSplashPath();

        Assert.Equal(Path.Combine(assetsDir, "idle-screen-day.jpg"), dayPath);
        Assert.Equal(Path.Combine(assetsDir, "idle-screen-evening.jpg"), eveningPath);
        Assert.Equal(Path.Combine(assetsDir, "locked-screen.jpg"), bedtimePath);
        Assert.Equal(Path.Combine(assetsDir, "splash-screen.jpg"), splashPath);
    }
}
