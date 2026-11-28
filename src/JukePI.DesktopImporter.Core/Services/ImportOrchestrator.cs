using JukePI.DesktopImporter.Core.Models;
using JukePI.Shared.Utils;

namespace JukePI.DesktopImporter.Core.Services;

public sealed class ImportOrchestrator
{
    private readonly MediaDownloader _downloader;
    private readonly CoverProcessor _coverProcessor;
    private readonly IReplayGainService _replayGain;
    private readonly AlbumPackager _packager;
    private readonly ICloudTransportClient _cloudTransport;

    public ImportOrchestrator(
        MediaDownloader downloader,
        CoverProcessor coverProcessor,
        IReplayGainService replayGain,
        AlbumPackager packager,
        ICloudTransportClient cloudTransport)
    {
        _downloader = downloader;
        _coverProcessor = coverProcessor;
        _replayGain = replayGain;
        _packager = packager;
        _cloudTransport = cloudTransport;
    }

    public async Task<ImportAlbumResult> ImportAlbumAsync(
        ImportAlbumRequest request,
        IProgress<ImportProgressUpdate>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var finalTitle = string.IsNullOrWhiteSpace(request.Title) ? request.Detail.Title : request.Title.Trim();
        var finalArtist = string.IsNullOrWhiteSpace(request.Artist) ? request.Detail.Artist : request.Artist.Trim();

        if (string.IsNullOrWhiteSpace(finalTitle))
        {
            return new ImportAlbumResult(false, "Bitte gib einen Album-Titel ein.");
        }

        var stagingDir = _packager.AllocateStagingFolder(finalTitle, finalArtist);

        try
        {
            // 1. Cover artwork preparation
            progress?.Report(new ImportProgressUpdate("downloading", 0.03, "Lade Cover-Bild …"));
            byte[]? coverBytes = request.Detail.CustomCoverBytes;
            if ((coverBytes is null || coverBytes.Length == 0) && !string.IsNullOrWhiteSpace(request.Detail.CoverUrl))
            {
                coverBytes = await _coverProcessor.DownloadImageBytesAsync(request.Detail.CoverUrl, cancellationToken);
            }

            byte[]? normalizedCover = null;
            if (coverBytes is { Length: > 0 })
            {
                try { normalizedCover = CoverProcessor.ProcessToSquareJpeg(coverBytes); } catch { }
            }

            // 2. Download tracks (direct HTTP or yt-dlp + optional chapter split)
            var bitrate = request.TargetBitrateKbps > 0
                ? request.TargetBitrateKbps
                : (request.Audiobook ? MediaDownloader.DefaultAudiobookBitrateKbps : MediaDownloader.DefaultMusicBitrateKbps);

            await _downloader.DownloadAlbumTracksAsync(
                request.Detail,
                stagingDir,
                finalTitle,
                finalArtist,
                bitrate,
                request.ChapterSplitEnabled,
                normalizedCover,
                progress,
                cancellationToken);

            // 3. Package cover.jpg + album.json + track normalization
            progress?.Report(new ImportProgressUpdate("packaging", 0.68, "Paketiere Cover und Album-Metadaten …"));
            var packaged = await _packager.AssemblePackageAsync(
                stagingDir,
                finalTitle,
                finalArtist,
                request.Audiobook,
                normalizedCover,
                request.Detail.Tracks,
                cancellationToken);

            // 4. Local ReplayGain 2.0 normalization (-18.0 LUFS)
            if (request.NormalizeReplayGain)
            {
                var rgProgress = new Progress<(int Current, int Total, string FileName)>(p =>
                {
                    var frac = p.Total > 0 ? (double)p.Current / p.Total : 1.0;
                    progress?.Report(new ImportProgressUpdate(
                        "normalizing",
                        0.70 + frac * 0.06,
                        $"Normalisiere Lautstärke (ReplayGain 2.0, {p.Current}/{p.Total}): {p.FileName}"));
                });

                await _replayGain.NormalizeAlbumDirectoryAsync(
                    stagingDir,
                    ReplayGainService.DefaultTargetLufs,
                    skipIfTagged: false,
                    rgProgress,
                    cancellationToken);
            }

            var finalBytes = Directory.EnumerateFiles(stagingDir).Sum(p => new FileInfo(p).Length);

            // 5. Local prepare only OR Cloud chunked upload
            if (!request.UploadToCloud)
            {
                progress?.Report(new ImportProgressUpdate("packaging", 1.0, "Album lokal vorbereitet."));
                return new ImportAlbumResult(
                    Succeeded: true,
                    Message: $"„{packaged.Title}“ ({packaged.Tracks.Count} Titel, {ByteSizeFormatter.FormatBytes(finalBytes)}) wurde lokal vorbereitet.",
                    Title: packaged.Title,
                    Artist: packaged.Artist,
                    LocalPackageDir: stagingDir,
                    TrackCount: packaged.Tracks.Count,
                    TotalBytes: finalBytes);
            }

            var commitResp = await _cloudTransport.UploadPackagedAlbumAsync(
                stagingDir,
                packaged.Title,
                packaged.Artist,
                request.Audiobook,
                packaged.Tracks,
                request.TargetDevices,
                normalizeReplayGainOnServer: false,
                progress,
                cancellationToken);

            // Remove local staging folder after successful Cloud upload
            try { Directory.Delete(stagingDir, recursive: true); } catch { }

            return new ImportAlbumResult(
                Succeeded: true,
                Message: commitResp.Message,
                Title: packaged.Title,
                Artist: packaged.Artist,
                CloudAlbumId: commitResp.AlbumId,
                TrackCount: packaged.Tracks.Count,
                TotalBytes: commitResp.TotalBytes,
                AssignedDevices: commitResp.AssignedDevices,
                Warnings: commitResp.Warnings);
        }
        catch (OperationCanceledException)
        {
            return new ImportAlbumResult(false, "Import wurde abgebrochen.", finalTitle, finalArtist, stagingDir);
        }
        catch (Exception ex)
        {
            return new ImportAlbumResult(false, ex.Message, finalTitle, finalArtist, stagingDir);
        }
    }

    public async Task<ImportAlbumResult> UploadPreparedAlbumAsync(
        PreparedAlbumEntry entry,
        IReadOnlyList<TargetDeviceSelection> targetDevices,
        IProgress<ImportProgressUpdate>? progress = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var commitResp = await _cloudTransport.UploadPackagedAlbumAsync(
                entry.FolderPath,
                entry.Title,
                entry.Artist,
                entry.Audiobook,
                entry.Tracks,
                targetDevices,
                normalizeReplayGainOnServer: false,
                progress,
                cancellationToken);

            try { Directory.Delete(entry.FolderPath, recursive: true); } catch { }

            return new ImportAlbumResult(
                Succeeded: true,
                Message: commitResp.Message,
                Title: entry.Title,
                Artist: entry.Artist,
                CloudAlbumId: commitResp.AlbumId,
                TrackCount: entry.TrackCount,
                TotalBytes: commitResp.TotalBytes,
                AssignedDevices: commitResp.AssignedDevices,
                Warnings: commitResp.Warnings);
        }
        catch (OperationCanceledException)
        {
            return new ImportAlbumResult(false, "Upload wurde abgebrochen.", entry.Title, entry.Artist, entry.FolderPath);
        }
        catch (Exception ex)
        {
            return new ImportAlbumResult(false, ex.Message, entry.Title, entry.Artist, entry.FolderPath);
        }
    }
}
