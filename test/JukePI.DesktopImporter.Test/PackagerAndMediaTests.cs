using JukePI.DesktopImporter.Core.Models;
using JukePI.DesktopImporter.Core.Services;
using SkiaSharp;
using JukePI.Shared.Utils;

namespace JukePI.DesktopImporter.Test;

public sealed class PackagerAndMediaTests : IDisposable
{
    private readonly string _tempDir;

    public PackagerAndMediaTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"jb-pkg-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Theory]
    [InlineData("04:A2:3B:5C:11:22:33", "584193293077")]
    [InlineData("04:A2:3B:5C", "19901668545")]
    [InlineData("584191175012", "584191175012")]
    [InlineData("", "")]
    public void NfcUtils_NormalizesHexAndDecimalFormatsConsistently(string input, string expected)
    {
        Assert.Equal(expected, NfcUtils.NormalizeTagId(input));
    }

    [Fact]
    public async Task AlbumPackager_BuildsSafeSlugsAndAssemblesAlbumPackageAndQueue()
    {
        Assert.Equal("CON_album", AlbumPackager.BuildAlbumSlug("CON"));
        Assert.Equal("Rolf Zuckowski - Winterkinder", AlbumPackager.BuildAlbumSlug("Winterkinder", "Rolf Zuckowski"));

        var packager = new AlbumPackager(_tempDir);
        var staging = packager.AllocateStagingFolder("Mein Album", "Künstler");
        await File.WriteAllBytesAsync(Path.Combine(staging, "1 - Erstes Lied.mp3"), [1, 2, 3, 4]);
        await File.WriteAllBytesAsync(Path.Combine(staging, "2 - Zweites Lied.mp3"), [5, 6, 7, 8]);

        var tracks = new List<TrackItem>
        {
            new() { TrackNumber = 1, Title = "Erstes Lied", DurationSeconds = 120 },
            new() { TrackNumber = 2, Title = "Zweites Lied", DurationSeconds = 150 }
        };

        var assembled = await packager.AssemblePackageAsync(staging, "Mein Album", "Künstler", audiobook: false, coverBytes: null, tracks);

        Assert.Equal(2, assembled.Tracks.Count);
        Assert.Equal("01 - Erstes Lied.mp3", assembled.Tracks[0].File);
        Assert.True(File.Exists(Path.Combine(staging, "cover.jpg")));
        Assert.True(File.Exists(Path.Combine(staging, "album.json")));

        var prepared = packager.ListPreparedAlbums();
        Assert.Single(prepared);
        Assert.Equal("Mein Album", prepared[0].Title);
        Assert.Equal(2, prepared[0].TrackCount);

        Assert.True(packager.DeletePreparedAlbum(prepared[0].FolderName));
        Assert.Empty(packager.ListPreparedAlbums());
    }

    [Fact]
    public void CoverProcessor_CenterCropsTo600SquareAndGeneratesFallbackCover()
    {
        byte[] rectPng;
        using (var surface = SKSurface.Create(new SKImageInfo(800, 400)))
        {
            surface.Canvas.Clear(SKColors.CornflowerBlue);
            using var snap = surface.Snapshot();
            using var enc = snap.Encode(SKEncodedImageFormat.Png, 100);
            rectPng = enc.ToArray();
        }

        var processed = CoverProcessor.ProcessToSquareJpeg(rectPng);
        using var bmp = SKBitmap.Decode(processed);
        Assert.NotNull(bmp);
        Assert.Equal(600, bmp.Width);
        Assert.Equal(600, bmp.Height);

        var fallback = CoverProcessor.GenerateFallbackCover("Bibi Blocksberg", "Kiddinx");
        using var fbBmp = SKBitmap.Decode(fallback);
        Assert.NotNull(fbBmp);
        Assert.Equal(600, fbBmp.Width);
        Assert.Equal(600, fbBmp.Height);
    }

    [Fact]
    public void ReplayGainService_ParsesFfmpegEbur128SummaryAccurately()
    {
        const string stderr = """
            [Parsed_ebur128_0 @ 0x1] Summary:

              Integrated loudness:
                I:         -15.5 LUFS
                Threshold: -25.8 LUFS

              True peak:
                Peak:      -1.2 dBFS
            """;

        var parsed = ReplayGainService.ParseFfmpegEbur128Output(stderr);
        Assert.NotNull(parsed);
        Assert.Equal(-15.5, parsed!.Value.IntegratedLufs, 2);
        Assert.Equal(-1.2, parsed.Value.TruePeakDbtp, 2);
        Assert.Equal(-2.5, ReplayGainService.ComputeReplayGainDb(parsed.Value.IntegratedLufs, -18.0), 2);
    }

    [Fact]
    public void SecretStore_RoundtripsEncryptedCredentialsCleanly()
    {
        var secretPath = Path.Combine(_tempDir, "secret.dat");
        var store = new SecretStore(secretPath);

        store.Save(new ImporterConnectionSettings
        {
            ServerUrl = "https://jukepi.example.com/",
            ImporterToken = "jb_imp_supersecret987"
        });

        // Raw file bytes on Windows must NOT contain the plaintext token (DPAPI encrypted!)
        var rawText = File.ReadAllText(secretPath);
        Assert.DoesNotContain("jb_imp_supersecret987", rawText);

        var loaded = store.Load();
        Assert.Equal("https://jukepi.example.com", loaded.ServerUrl);
        Assert.Equal("jb_imp_supersecret987", loaded.ImporterToken);

        store.Clear();
        Assert.False(File.Exists(secretPath));
    }
}
