using System.Globalization;
using System.Text.RegularExpressions;
using CliWrap;
using CliWrap.Buffered;

namespace JukePI.DesktopImporter.Core.Services;

public sealed record TrackLoudnessMeasurement(
    string FilePath,
    double IntegratedLufs,
    double TruePeakDbtp,
    double PeakLinear,
    double TrackGainDb);

public sealed record AlbumNormalizationResult(
    string AlbumDir,
    int TotalFiles,
    int TaggedFiles,
    int SkippedFiles,
    int FailedFiles,
    double? AlbumLufs,
    double? AlbumGainDb,
    double? AlbumPeak,
    IReadOnlyList<string> Errors);

public interface IReplayGainService
{
    Task<TrackLoudnessMeasurement?> AnalyzeTrackLoudnessAsync(
        string filePath,
        double targetLufs = ReplayGainService.DefaultTargetLufs,
        CancellationToken cancellationToken = default);

    bool HasReplayGainTags(string filePath);

    bool WriteReplayGainTags(
        string filePath,
        double trackGainDb,
        double trackPeak,
        double albumGainDb,
        double albumPeak);

    Task<AlbumNormalizationResult> NormalizeAlbumDirectoryAsync(
        string albumDir,
        double targetLufs = ReplayGainService.DefaultTargetLufs,
        bool skipIfTagged = false,
        IProgress<(int Current, int Total, string FileName)>? progress = null,
        CancellationToken cancellationToken = default);
}

public sealed partial class ReplayGainService : IReplayGainService
{
    public const double DefaultTargetLufs = -18.0;

    private static readonly HashSet<string> TaggableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".ogg", ".flac", ".m4a"
    };

    [GeneratedRegex(@"\bSummary:\s*$", RegexOptions.Multiline)]
    private static partial Regex SummaryMarkerRegex();

    [GeneratedRegex(@"Integrated loudness:\s*\r?\n\s*I:\s*([-+]?\d+(?:\.\d+)?|-inf)\s*LUFS", RegexOptions.IgnoreCase)]
    private static partial Regex IntegratedLufsRegex();

    [GeneratedRegex(@"True peak:\s*\r?\n\s*Peak:\s*([-+]?\d+(?:\.\d+)?|-inf)\s*dBFS", RegexOptions.IgnoreCase)]
    private static partial Regex TruePeakRegex();

    public static double DbtpToLinearPeak(double truePeakDbtp)
    {
        if (!double.IsFinite(truePeakDbtp)) return 0;
        var linear = Math.Pow(10.0, truePeakDbtp / 20.0);
        return Math.Max(0, Math.Round(linear, 6));
    }

    public static double ComputeReplayGainDb(double integratedLufs, double targetLufs = DefaultTargetLufs)
    {
        if (!double.IsFinite(integratedLufs) || !double.IsFinite(targetLufs)) return 0;
        return Math.Round(targetLufs - integratedLufs, 2);
    }

    public static (double IntegratedLufs, double TruePeakDbtp)? ParseFfmpegEbur128Output(string? stderrText)
    {
        if (string.IsNullOrWhiteSpace(stderrText)) return null;

        var summaryMatch = SummaryMarkerRegex().Match(stderrText);
        var segment = summaryMatch.Success ? stderrText[summaryMatch.Index..] : stderrText;

        var lufsMatch = IntegratedLufsRegex().Match(segment);
        if (!lufsMatch.Success) return null;

        var rawLufs = lufsMatch.Groups[1].Value.Trim().ToLowerInvariant();
        if (rawLufs == "-inf" ||
            !double.TryParse(rawLufs, NumberStyles.Float, CultureInfo.InvariantCulture, out var integratedLufs) ||
            !double.IsFinite(integratedLufs))
        {
            return null;
        }

        double truePeakDbtp = 0;
        var peakMatch = TruePeakRegex().Match(segment);
        if (peakMatch.Success)
        {
            var rawPeak = peakMatch.Groups[1].Value.Trim().ToLowerInvariant();
            if (rawPeak == "-inf")
            {
                truePeakDbtp = -120;
            }
            else if (double.TryParse(rawPeak, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedPeak) &&
                     double.IsFinite(parsedPeak))
            {
                truePeakDbtp = parsedPeak;
            }
        }

        return (integratedLufs, truePeakDbtp);
    }

    public static (double AlbumLufs, double AlbumPeak) ComputeAlbumLoudness(
        IReadOnlyList<TrackLoudnessMeasurement> measurements)
    {
        if (measurements.Count == 0)
        {
            throw new ArgumentException("At least one track measurement is required.", nameof(measurements));
        }

        var energies = measurements
            .Where(m => double.IsFinite(m.IntegratedLufs))
            .Select(m => Math.Pow(10.0, m.IntegratedLufs / 10.0))
            .ToList();

        if (energies.Count == 0)
        {
            throw new InvalidOperationException("No finite LUFS measurements available.");
        }

        var meanEnergy = energies.Average();
        var albumLufs = Math.Round(10.0 * Math.Log10(Math.Max(meanEnergy, 1e-12)), 2);
        var albumPeak = Math.Round(measurements.Max(m => m.PeakLinear), 6);
        return (albumLufs, albumPeak);
    }

    public async Task<TrackLoudnessMeasurement?> AnalyzeTrackLoudnessAsync(
        string filePath,
        double targetLufs = DefaultTargetLufs,
        CancellationToken cancellationToken = default)
    {
        var ffmpeg = BinaryLocator.FindFfmpeg();
        if (string.IsNullOrWhiteSpace(ffmpeg) || !File.Exists(filePath))
        {
            return null;
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(120));

            var result = await Cli.Wrap(ffmpeg)
                .WithArguments(["-hide_banner", "-nostats", "-i", filePath, "-af", "ebur128=peak=true", "-f", "null", "-"])
                .WithValidation(CommandResultValidation.None)
                .ExecuteBufferedAsync(cts.Token);

            var parsed = ParseFfmpegEbur128Output(result.StandardError);
            if (parsed is null) return null;

            return new TrackLoudnessMeasurement(
                filePath,
                parsed.Value.IntegratedLufs,
                parsed.Value.TruePeakDbtp,
                DbtpToLinearPeak(parsed.Value.TruePeakDbtp),
                ComputeReplayGainDb(parsed.Value.IntegratedLufs, targetLufs));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    public bool HasReplayGainTags(string filePath)
    {
        if (!File.Exists(filePath) || !TaggableExtensions.Contains(Path.GetExtension(filePath)))
        {
            return false;
        }

        try
        {
            using var tlFile = TagLib.File.Create(filePath);
            return double.IsFinite(tlFile.Tag.ReplayGainTrackGain) &&
                   double.IsFinite(tlFile.Tag.ReplayGainAlbumGain);
        }
        catch
        {
            return false;
        }
    }

    public bool WriteReplayGainTags(
        string filePath,
        double trackGainDb,
        double trackPeak,
        double albumGainDb,
        double albumPeak)
    {
        if (!File.Exists(filePath) || !TaggableExtensions.Contains(Path.GetExtension(filePath)))
        {
            return false;
        }

        try
        {
            using var tlFile = TagLib.File.Create(filePath);
            tlFile.Tag.ReplayGainTrackGain = Math.Round(trackGainDb, 2);
            tlFile.Tag.ReplayGainTrackPeak = Math.Max(0, Math.Round(trackPeak, 6));
            tlFile.Tag.ReplayGainAlbumGain = Math.Round(albumGainDb, 2);
            tlFile.Tag.ReplayGainAlbumPeak = Math.Max(0, Math.Round(albumPeak, 6));
            tlFile.Save();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<AlbumNormalizationResult> NormalizeAlbumDirectoryAsync(
        string albumDir,
        double targetLufs = DefaultTargetLufs,
        bool skipIfTagged = false,
        IProgress<(int Current, int Total, string FileName)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(albumDir))
        {
            return new AlbumNormalizationResult(albumDir, 0, 0, 0, 0, null, null, null, Array.Empty<string>());
        }

        var audioFiles = Directory.EnumerateFiles(albumDir)
            .Where(p => TaggableExtensions.Contains(Path.GetExtension(p)))
            .OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (audioFiles.Count == 0)
        {
            return new AlbumNormalizationResult(albumDir, 0, 0, 0, 0, null, null, null, Array.Empty<string>());
        }

        if (skipIfTagged && audioFiles.All(HasReplayGainTags))
        {
            return new AlbumNormalizationResult(albumDir, audioFiles.Count, 0, audioFiles.Count, 0, null, null, null, Array.Empty<string>());
        }

        var measurements = new List<TrackLoudnessMeasurement>();
        var errors = new List<string>();
        var failedFiles = 0;

        for (var i = 0; i < audioFiles.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var filePath = audioFiles[i];
            var fileName = Path.GetFileName(filePath);
            progress?.Report((i + 1, audioFiles.Count, fileName));

            var measured = await AnalyzeTrackLoudnessAsync(filePath, targetLufs, cancellationToken);
            if (measured is null)
            {
                failedFiles++;
                errors.Add($"Lautheitsanalyse fehlgeschlagen: {fileName}");
            }
            else
            {
                measurements.Add(measured);
            }
        }

        if (measurements.Count == 0)
        {
            return new AlbumNormalizationResult(albumDir, audioFiles.Count, 0, 0, failedFiles, null, null, null, errors);
        }

        var (albumLufs, albumPeak) = ComputeAlbumLoudness(measurements);
        var albumGainDb = ComputeReplayGainDb(albumLufs, targetLufs);
        var taggedFiles = 0;

        foreach (var m in measurements)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (WriteReplayGainTags(m.FilePath, m.TrackGainDb, m.PeakLinear, albumGainDb, albumPeak))
            {
                taggedFiles++;
            }
            else
            {
                failedFiles++;
                errors.Add($"ReplayGain-Tagging fehlgeschlagen: {Path.GetFileName(m.FilePath)}");
            }
        }

        return new AlbumNormalizationResult(
            albumDir,
            audioFiles.Count,
            taggedFiles,
            0,
            failedFiles,
            albumLufs,
            albumGainDb,
            albumPeak,
            errors);
    }
}
