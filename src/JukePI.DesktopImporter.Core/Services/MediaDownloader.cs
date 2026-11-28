using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using CliWrap;
using CliWrap.Buffered;
using JukePI.DesktopImporter.Core.Models;

namespace JukePI.DesktopImporter.Core.Services;

public sealed partial class MediaDownloader
{
    public const int DefaultMusicBitrateKbps = 192;
    public const int DefaultAudiobookBitrateKbps = 128;

    private static readonly HashSet<string> SupportedAudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".ogg", ".flac", ".wav", ".m4a"
    };

    [GeneratedRegex(@"\[download\]\s+(\d+(?:\.\d+)?)%")]
    private static partial Regex YtdlpPercentRegex();

    [GeneratedRegex(@"\x1b\[[0-9;]*[A-Za-z]")]
    private static partial Regex AnsiEscapeRegex();

    private readonly HttpClient _httpClient;

    public MediaDownloader(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<IReadOnlyList<string>> DownloadAlbumTracksAsync(
        AlbumDetail detail,
        string outputDir,
        string finalTitle,
        string finalArtist,
        int targetBitrateKbps,
        bool chapterSplitEnabled,
        byte[]? coverBytes = null,
        IProgress<ImportProgressUpdate>? progress = null,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(outputDir);
        AlbumPackager.EnsureUniqueTrackNumbers(detail.Tracks);

        var selected = detail.Tracks.Where(t => t.IsAvailable).ToList();
        if (selected.Count == 0)
        {
            throw new InvalidOperationException("Bitte mindestens einen verfügbaren Titel für den Download auswählen.");
        }

        if (detail.SupportsChapterSplit &&
            chapterSplitEnabled &&
            selected.Any(t => t.ChapterStartSec.HasValue))
        {
            return await DownloadAndSplitChaptersAsync(
                detail,
                selected,
                outputDir,
                finalTitle,
                finalArtist,
                targetBitrateKbps,
                coverBytes,
                progress,
                cancellationToken);
        }

        var total = selected.Count;
        var maxNum = Math.Max(total, detail.Tracks.Max(t => t.TrackNumber));
        var padWidth = Math.Max(2, maxNum.ToString(CultureInfo.InvariantCulture).Length);
        var existingFiles = Directory.EnumerateFiles(outputDir).Select(Path.GetFileName).ToList();

        var errors = new ConcurrentBag<string>();
        var completed = 0;

        using var semaphore = new SemaphoreSlim(3, 3);
        var tasks = selected.Select(async (track, idx) =>
        {
            await semaphore.WaitAsync(cancellationToken);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                var safeStem = AlbumPackager.BuildSafeTrackStem(track.Title, $"Titel {track.TrackNumber}");
                var fileStem = $"{track.TrackNumber.ToString(CultureInfo.InvariantCulture).PadLeft(padWidth, '0')} - {safeStem}";

                var existing = existingFiles.FirstOrDefault(f =>
                    f is not null &&
                    f.StartsWith($"{fileStem}.", StringComparison.OrdinalIgnoreCase) &&
                    SupportedAudioExtensions.Contains(Path.GetExtension(f)));

                if (existing is not null && new FileInfo(Path.Combine(outputDir, existing)).Length > 0)
                {
                    var doneCount = Interlocked.Increment(ref completed);
                    progress?.Report(new ImportProgressUpdate(
                        "downloading",
                        ScaleProgress(0.06, 0.66, (double)doneCount / total),
                        $"Bereits vorhanden ({doneCount}/{total}): {track.Title}",
                        doneCount,
                        total,
                        track.Title,
                        track.TrackNumber,
                        "success"));
                    return;
                }

                progress?.Report(new ImportProgressUpdate(
                    "downloading",
                    ScaleProgress(0.06, 0.66, (double)Volatile.Read(ref completed) / total),
                    $"Lade Titel {idx + 1} von {total}: {track.Title} …",
                    idx + 1,
                    total,
                    track.Title,
                    track.TrackNumber,
                    "active"));

                var downloadRef = (track.DownloadRef ?? string.Empty).Trim();
                var isDirectHttp = IsDirectHttpSource(detail.ProviderId, downloadRef);

                try
                {
                    var downloadedPath = isDirectHttp
                        ? await DownloadHttpTrackAsync(downloadRef, outputDir, fileStem, track.MimeHint, targetBitrateKbps, cancellationToken)
                        : await DownloadYtdlpTrackAsync(downloadRef, outputDir, fileStem, targetBitrateKbps, cancellationToken);

                    AudioMetadataWriter.EmbedMetadata(
                        downloadedPath,
                        track.Title,
                        string.IsNullOrWhiteSpace(track.Artist) ? finalArtist : track.Artist,
                        finalTitle,
                        track.TrackNumber,
                        total,
                        coverBytes);

                    var doneCount = Interlocked.Increment(ref completed);
                    progress?.Report(new ImportProgressUpdate(
                        "downloading",
                        ScaleProgress(0.06, 0.66, (double)doneCount / total),
                        $"Heruntergeladen ({doneCount}/{total}): {track.Title}",
                        doneCount,
                        total,
                        track.Title,
                        track.TrackNumber,
                        "success"));
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    errors.Add($"{track.Title}: {ex.Message}");
                    var doneCount = Interlocked.Increment(ref completed);
                    progress?.Report(new ImportProgressUpdate(
                        "downloading",
                        ScaleProgress(0.06, 0.66, (double)doneCount / total),
                        $"Fehler bei „{track.Title}“: {ex.Message}",
                        doneCount,
                        total,
                        track.Title,
                        track.TrackNumber,
                        "error",
                        ex.Message));
                }
            }
            finally
            {
                semaphore.Release();
            }
        }).ToList();

        await Task.WhenAll(tasks);
        cancellationToken.ThrowIfCancellationRequested();

        var finalFiles = AlbumPackager.NormalizeTrackFilenames(outputDir, selected);
        if (finalFiles.Count == 0)
        {
            throw new InvalidOperationException(
                errors.FirstOrDefault() ?? "Es konnten keine Titel heruntergeladen werden.");
        }

        return finalFiles;
    }

    private async Task<IReadOnlyList<string>> DownloadAndSplitChaptersAsync(
        AlbumDetail detail,
        IReadOnlyList<TrackItem> selected,
        string outputDir,
        string finalTitle,
        string finalArtist,
        int targetBitrateKbps,
        byte[]? coverBytes,
        IProgress<ImportProgressUpdate>? progress,
        CancellationToken cancellationToken)
    {
        var ffmpeg = BinaryLocator.FindFfmpeg()
            ?? throw new InvalidOperationException("FFmpeg wurde nicht gefunden und wird für das Kapitel-Splitting benötigt.");

        var masterRef = string.IsNullOrWhiteSpace(detail.MasterSourceRef) ? detail.SourceUrl : detail.MasterSourceRef;
        var tempMasterDir = Path.Combine(Path.GetTempPath(), $"jukepi_master_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempMasterDir);

        try
        {
            progress?.Report(new ImportProgressUpdate(
                "downloading",
                0.08,
                "Lade Gesamt-Audio für Kapitel-Aufteilung …",
                0,
                selected.Count));

            var masterFile = File.Exists(masterRef)
                ? masterRef
                : await DownloadYtdlpTrackAsync(masterRef, tempMasterDir, "master", targetBitrateKbps, cancellationToken);

            var total = selected.Count;
            var padWidth = Math.Max(2, selected.Max(t => t.TrackNumber).ToString(CultureInfo.InvariantCulture).Length);
            var outputs = new List<string>();

            for (var i = 0; i < total; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var track = selected[i];
                var startSec = Math.Max(0, track.ChapterStartSec ?? 0);
                var endSec = track.ChapterEndSec;
                var safeStem = AlbumPackager.BuildSafeTrackStem(track.Title, $"Kapitel {track.TrackNumber}");
                var outName = $"{track.TrackNumber.ToString(CultureInfo.InvariantCulture).PadLeft(padWidth, '0')} - {safeStem}.mp3";
                var outPath = Path.Combine(outputDir, outName);

                progress?.Report(new ImportProgressUpdate(
                    "downloading",
                    ScaleProgress(0.32, 0.66, (i + 0.5) / total),
                    $"Schneide Kapitel {i + 1}/{total}: {track.Title} …",
                    i + 1,
                    total,
                    track.Title,
                    track.TrackNumber,
                    "active"));

                var args = new List<string>
                {
                    "-y", "-hide_banner", "-loglevel", "error",
                    "-ss", startSec.ToString("0.###", CultureInfo.InvariantCulture)
                };
                if (endSec.HasValue && endSec.Value > startSec)
                {
                    args.Add("-to");
                    args.Add(endSec.Value.ToString("0.###", CultureInfo.InvariantCulture));
                }
                args.AddRange([
                    "-i", masterFile,
                    "-vn", "-c:a", "libmp3lame",
                    "-b:a", $"{Math.Clamp(targetBitrateKbps, 96, 320)}k",
                    outPath
                ]);

                var cmdRes = await Cli.Wrap(ffmpeg)
                    .WithArguments(args)
                    .WithValidation(CommandResultValidation.None)
                    .ExecuteBufferedAsync(cancellationToken);

                if (cmdRes.ExitCode != 0 || !File.Exists(outPath))
                {
                    throw new InvalidOperationException($"Kapitel „{track.Title}“ konnte nicht geschnitten werden: {cmdRes.StandardError}");
                }

                AudioMetadataWriter.EmbedMetadata(
                    outPath,
                    track.Title,
                    string.IsNullOrWhiteSpace(track.Artist) ? finalArtist : track.Artist,
                    finalTitle,
                    track.TrackNumber,
                    total,
                    coverBytes);

                outputs.Add(outPath);
                progress?.Report(new ImportProgressUpdate(
                    "downloading",
                    ScaleProgress(0.32, 0.66, (double)(i + 1) / total),
                    $"Kapitel {i + 1}/{total} bereit: {track.Title}",
                    i + 1,
                    total,
                    track.Title,
                    track.TrackNumber,
                    "success"));
            }

            return outputs.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        }
        finally
        {
            try { Directory.Delete(tempMasterDir, recursive: true); } catch { }
        }
    }

    public async Task<string> DownloadHttpTrackAsync(
        string url,
        string destDir,
        string filenameStem,
        string? mimeHint,
        int targetBitrateKbps,
        CancellationToken cancellationToken)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd("JukePIMediaImporter/2.0");

        using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Server antwortet mit HTTP {(int)resp.StatusCode}");
        }

        var contentType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
        var ext = GuessExtension(url, mimeHint ?? string.Empty, contentType);
        var targetPath = Path.Combine(destDir, $"{filenameStem}{ext}");
        var partPath = $"{targetPath}.part";

        try
        {
            await using (var input = await resp.Content.ReadAsStreamAsync(cancellationToken))
            await using (var output = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
            {
                await input.CopyToAsync(output, cancellationToken);
                await output.FlushAsync(cancellationToken);
            }

            File.Move(partPath, targetPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
            throw;
        }

        if (!SupportedAudioExtensions.Contains(Path.GetExtension(targetPath)))
        {
            var mp3Path = Path.Combine(destDir, $"{filenameStem}.mp3");
            await ConvertToMp3Async(targetPath, mp3Path, targetBitrateKbps, cancellationToken);
            try { File.Delete(targetPath); } catch { }
            return mp3Path;
        }

        return targetPath;
    }

    public async Task<string> DownloadYtdlpTrackAsync(
        string downloadRef,
        string destDir,
        string filenameStem,
        int targetBitrateKbps,
        CancellationToken cancellationToken)
    {
        var ytdlp = BinaryLocator.FindYtdlp()
            ?? throw new InvalidOperationException("yt-dlp.exe wurde nicht gefunden. Bitte in resources/bin oder im PATH bereitstellen.");

        var url = ToYtdlpUrl(downloadRef);
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new InvalidOperationException("Fehlende Video-/Audio-URL für den Download.");
        }

        var bitrate = Math.Clamp(targetBitrateKbps, 96, 320);
        var outputTemplate = Path.Combine(destDir, $"{filenameStem}.%(ext)s");
        var expectedMp3 = Path.Combine(destDir, $"{filenameStem}.mp3");

        var args = new List<string>
        {
            "--no-playlist",
            "-x",
            "--audio-format", "mp3",
            "--audio-quality", $"{bitrate}K",
            "--newline",
            "--no-warnings",
            "--no-part",
            "-o", outputTemplate
        };

        var ffmpeg = BinaryLocator.FindFfmpeg();
        if (!string.IsNullOrWhiteSpace(ffmpeg))
        {
            args.Add("--ffmpeg-location");
            args.Add(Path.GetDirectoryName(ffmpeg)!);
        }

        args.Add(url);

        var envOverrides = BuildSubprocessEnvironment();
        var cmdResult = await Cli.Wrap(ytdlp)
            .WithArguments(args)
            .WithEnvironmentVariables(envOverrides)
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(cancellationToken);

        if (cmdResult.ExitCode != 0)
        {
            var combined = $"{cmdResult.StandardError}\n{cmdResult.StandardOutput}";
            var errorLine = combined
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(l => AnsiEscapeRegex().Replace(l, string.Empty).Trim())
                .Reverse()
                .FirstOrDefault(l => l.Contains("error", StringComparison.OrdinalIgnoreCase))
                ?? $"yt-dlp beendet mit Exit-Code {cmdResult.ExitCode}";
            throw new InvalidOperationException(errorLine.Length > 180 ? errorLine[..180] : errorLine);
        }

        if (File.Exists(expectedMp3))
        {
            return expectedMp3;
        }

        var fallback = Directory.EnumerateFiles(destDir)
            .FirstOrDefault(f =>
                Path.GetFileName(f).StartsWith($"{filenameStem}.", StringComparison.OrdinalIgnoreCase) &&
                SupportedAudioExtensions.Contains(Path.GetExtension(f)));

        return fallback ?? throw new InvalidOperationException("yt-dlp hat keine unterstützte Audiodatei erzeugt.");
    }

    private static async Task ConvertToMp3Async(
        string srcPath,
        string destMp3Path,
        int targetBitrateKbps,
        CancellationToken cancellationToken)
    {
        var ffmpeg = BinaryLocator.FindFfmpeg()
            ?? throw new InvalidOperationException("FFmpeg wurde nicht gefunden und wird für die Konvertierung nach MP3 benötigt.");

        var bitrate = Math.Clamp(targetBitrateKbps, 96, 320);
        var res = await Cli.Wrap(ffmpeg)
            .WithArguments([
                "-y", "-hide_banner", "-loglevel", "error",
                "-i", srcPath,
                "-vn", "-c:a", "libmp3lame",
                "-b:a", $"{bitrate}k",
                destMp3Path
            ])
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(cancellationToken);

        if (res.ExitCode != 0 || !File.Exists(destMp3Path))
        {
            throw new InvalidOperationException($"FFmpeg-Konvertierung fehlgeschlagen: {res.StandardError}");
        }
    }

    private static Dictionary<string, string?> BuildSubprocessEnvironment()
    {
        var toolDirs = new List<string>();
        foreach (var bin in new[] { BinaryLocator.FindFfmpeg(), BinaryLocator.FindDeno() })
        {
            if (string.IsNullOrWhiteSpace(bin)) continue;
            var dir = Path.GetDirectoryName(bin);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir) &&
                !toolDirs.Contains(dir, StringComparer.OrdinalIgnoreCase))
            {
                toolDirs.Add(dir);
            }
        }

        if (toolDirs.Count == 0)
        {
            return new Dictionary<string, string?>();
        }

        var currentPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var merged = string.IsNullOrWhiteSpace(currentPath)
            ? string.Join(Path.PathSeparator, toolDirs)
            : $"{string.Join(Path.PathSeparator, toolDirs)}{Path.PathSeparator}{currentPath}";

        return new Dictionary<string, string?> { ["PATH"] = merged };
    }

    private static bool IsDirectHttpSource(string providerId, string downloadRef)
    {
        if (providerId is "ard" or "podcast" or "librivox")
        {
            return true;
        }

        if (!downloadRef.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !downloadRef.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var pathOnly = downloadRef.Split('?')[0].ToLowerInvariant();
        return pathOnly.EndsWith(".mp3") || pathOnly.EndsWith(".m4a") ||
               pathOnly.EndsWith(".ogg") || pathOnly.EndsWith(".flac") ||
               pathOnly.EndsWith(".wav") || pathOnly.EndsWith(".aac");
    }

    private static string ToYtdlpUrl(string refOrId)
    {
        var clean = (refOrId ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(clean)) return string.Empty;
        return clean.Contains("://", StringComparison.Ordinal)
            ? clean
            : $"https://music.youtube.com/watch?v={clean}";
    }

    private static string GuessExtension(string url, string mimeHint, string contentType)
    {
        var combined = $"{contentType} {mimeHint}".ToLowerInvariant();
        if (combined.Contains("mp4") || combined.Contains("m4a") || combined.Contains("aac")) return ".m4a";
        if (combined.Contains("ogg") || combined.Contains("opus")) return ".ogg";
        if (combined.Contains("flac")) return ".flac";
        if (combined.Contains("wav")) return ".wav";
        if (combined.Contains("mpeg") || combined.Contains("mp3")) return ".mp3";

        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var ext = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
            if (ext is ".mp3" or ".m4a" or ".ogg" or ".flac" or ".wav" or ".m4b")
            {
                return ext;
            }
        }

        return ".mp3";
    }

    private static double ScaleProgress(double start, double end, double fraction) =>
        start + (end - start) * Math.Clamp(fraction, 0.0, 1.0);
}
