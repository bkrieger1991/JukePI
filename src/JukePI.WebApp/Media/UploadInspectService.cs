using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CliWrap;
using CliWrap.Buffered;
using JukePI.WebApp.Options;
using Microsoft.Extensions.Options;
using JukePI.Shared.Utils;

namespace JukePI.WebApp.Media;

public sealed record M4bChapterDto(
    [property: JsonPropertyName("index")] int Index,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("start_seconds")] double StartSeconds,
    [property: JsonPropertyName("end_seconds")] double EndSeconds);

public sealed record InspectedTrackDto(
    [property: JsonPropertyName("file")] string File,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("duration")] double Duration,
    [property: JsonPropertyName("size_bytes")] long SizeBytes,
    [property: JsonPropertyName("track_number")] int TrackNumber,
    [property: JsonPropertyName("is_m4b")] bool IsM4b,
    [property: JsonPropertyName("chapters")] IReadOnlyList<M4bChapterDto> Chapters);

public sealed record UploadInspectResult(
    [property: JsonPropertyName("session_id")] Guid SessionId,
    [property: JsonPropertyName("suggested_title")] string SuggestedTitle,
    [property: JsonPropertyName("suggested_artist")] string SuggestedArtist,
    [property: JsonPropertyName("suggested_audiobook")] bool SuggestedAudiobook,
    [property: JsonPropertyName("suggested_tag_id")] string SuggestedTagId,
    [property: JsonPropertyName("has_album_json")] bool HasAlbumJson,
    [property: JsonPropertyName("has_cover")] bool HasCover,
    [property: JsonPropertyName("cover_source")] string CoverSource,
    [property: JsonPropertyName("total_bytes")] long TotalBytes,
    [property: JsonPropertyName("can_split_m4b_chapters")] bool CanSplitM4bChapters,
    [property: JsonPropertyName("m4b_chapter_count")] int M4bChapterCount,
    [property: JsonPropertyName("tracks")] IReadOnlyList<InspectedTrackDto> Tracks);

public interface IUploadInspectService
{
    Task<UploadInspectResult> InspectDirectoryAsync(
        Guid sessionId,
        string sessionRootDir,
        string filesDir,
        string? folderHint = null,
        CancellationToken cancellationToken = default);
}

public sealed partial class UploadInspectService : IUploadInspectService
{
    public const string PreviewCoverFileName = ".preview_cover.jpg";

    private static readonly HashSet<string> SupportedAudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3",
        ".ogg",
        ".flac",
        ".wav",
        ".m4a",
        ".m4b"
    };

    private static readonly HashSet<string> SupportedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg",
        ".jpeg",
        ".png",
        ".webp"
    };

    [GeneratedRegex(@"^\d+\s*[-._ ]\s*(.+)$")]
    private static partial Regex LeadingTrackPrefixRegex();

    private readonly MediaOptions _mediaOptions;
    private readonly ILogger<UploadInspectService> _logger;

    public UploadInspectService(
        IOptions<MediaOptions> mediaOptions,
        ILogger<UploadInspectService> logger)
    {
        _mediaOptions = mediaOptions.Value;
        _logger = logger;
    }

    public async Task<UploadInspectResult> InspectDirectoryAsync(
        Guid sessionId,
        string sessionRootDir,
        string filesDir,
        string? folderHint = null,
        CancellationToken cancellationToken = default)
    {
        var allFiles = Directory.Exists(filesDir)
            ? Directory.EnumerateFiles(filesDir).OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase).ToList()
            : new List<string>();

        // 1. Parse optional album.json if included in the uploaded folder
        string? manifestTitle = null;
        string? manifestArtist = null;
        bool? manifestAudiobook = null;
        string manifestTagId = string.Empty;
        var manifestTrackTitles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var hasAlbumJson = false;

        var albumJsonPath = allFiles.FirstOrDefault(p =>
            string.Equals(Path.GetFileName(p), "album.json", StringComparison.OrdinalIgnoreCase));
        if (albumJsonPath is not null)
        {
            try
            {
                var raw = await File.ReadAllTextAsync(albumJsonPath, cancellationToken);
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    hasAlbumJson = true;
                    manifestTitle = TryGetString(doc.RootElement, "titel") ?? TryGetString(doc.RootElement, "title");
                    manifestArtist = TryGetString(doc.RootElement, "interpret") ?? TryGetString(doc.RootElement, "artist");
                    if (doc.RootElement.TryGetProperty("audiobook", out var abEl) &&
                        (abEl.ValueKind == JsonValueKind.True || abEl.ValueKind == JsonValueKind.False))
                    {
                        manifestAudiobook = abEl.GetBoolean();
                    }

                    var rawTag = TryGetString(doc.RootElement, "tag_id");
                    if (!string.IsNullOrWhiteSpace(rawTag))
                    {
                        manifestTagId = NfcUtils.NormalizeTagId(rawTag);
                    }

                    if (doc.RootElement.TryGetProperty("tracks", out var tracksEl) && tracksEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var t in tracksEl.EnumerateArray())
                        {
                            var f = TryGetString(t, "file");
                            var title = TryGetString(t, "title");
                            if (!string.IsNullOrWhiteSpace(f) && !string.IsNullOrWhiteSpace(title))
                            {
                                manifestTrackTitles[Path.GetFileName(f)] = title;
                            }
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                _logger.LogDebug(ex, "Ignoring malformed uploaded album.json in session {SessionId}", sessionId);
            }
        }

        // 2. Inspect audio files via TagLibSharp (+ ffprobe for .m4b chapters)
        var audioFiles = allFiles
            .Where(p => SupportedAudioExtensions.Contains(Path.GetExtension(p)))
            .ToList();

        var inspectedTracks = new List<InspectedTrackDto>();
        string? tagAlbumTitle = null;
        string? tagAlbumArtist = null;
        byte[]? embeddedCoverBytes = null;
        long totalBytes = 0;
        var hasM4b = false;
        var totalM4bChapters = 0;

        for (var idx = 0; idx < audioFiles.Count; idx++)
        {
            var filePath = audioFiles[idx];
            var fileName = Path.GetFileName(filePath);
            var ext = Path.GetExtension(fileName);
            var isM4b = string.Equals(ext, ".m4b", StringComparison.OrdinalIgnoreCase);
            if (isM4b)
            {
                hasM4b = true;
            }

            var sizeBytes = new FileInfo(filePath).Length;
            totalBytes += sizeBytes;

            string? trackTitle = manifestTrackTitles.TryGetValue(fileName, out var fromManifest) ? fromManifest : null;
            double duration = 0;
            int trackNumber = idx + 1;

            try
            {
                using var tlFile = TagLib.File.Create(filePath);
                if (string.IsNullOrWhiteSpace(tagAlbumTitle) && !string.IsNullOrWhiteSpace(tlFile.Tag.Album))
                {
                    tagAlbumTitle = tlFile.Tag.Album.Trim();
                }

                if (string.IsNullOrWhiteSpace(tagAlbumArtist))
                {
                    var candidateArtist = tlFile.Tag.FirstAlbumArtist ?? tlFile.Tag.FirstPerformer;
                    if (!string.IsNullOrWhiteSpace(candidateArtist))
                    {
                        tagAlbumArtist = candidateArtist.Trim();
                    }
                }

                if (string.IsNullOrWhiteSpace(trackTitle) && !string.IsNullOrWhiteSpace(tlFile.Tag.Title))
                {
                    trackTitle = tlFile.Tag.Title.Trim();
                }

                if (tlFile.Tag.Track > 0)
                {
                    trackNumber = (int)tlFile.Tag.Track;
                }

                if (tlFile.Properties is not null && tlFile.Properties.Duration.TotalSeconds > 0)
                {
                    duration = Math.Round(tlFile.Properties.Duration.TotalSeconds, 2);
                }

                if (embeddedCoverBytes is null && tlFile.Tag.Pictures is { Length: > 0 })
                {
                    var pic = tlFile.Tag.Pictures.FirstOrDefault(p => p.Data is { Count: > 0 });
                    if (pic is not null)
                    {
                        embeddedCoverBytes = pic.Data.Data;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "TagLibSharp could not parse tags from {FileName}", fileName);
            }

            IReadOnlyList<M4bChapterDto> chapters = Array.Empty<M4bChapterDto>();
            if (isM4b)
            {
                chapters = await ProbeM4bChaptersAsync(filePath, cancellationToken);
                totalM4bChapters += chapters.Count;
            }

            var cleanTitle = !string.IsNullOrWhiteSpace(trackTitle)
                ? trackTitle
                : DeriveTrackTitleFromFileName(fileName);

            inspectedTracks.Add(new InspectedTrackDto(
                File: fileName,
                Title: cleanTitle,
                Duration: duration,
                SizeBytes: sizeBytes,
                TrackNumber: trackNumber,
                IsM4b: isM4b,
                Chapters: chapters));
        }

        // 3. Detect cover file (priority: uploaded cover image file > embedded ID3/MP4 cover)
        var imageFile = allFiles
            .Where(p => SupportedImageExtensions.Contains(Path.GetExtension(p)))
            .OrderByDescending(p => Path.GetFileName(p).StartsWith("cover", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(p => Path.GetFileName(p).StartsWith("folder", StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault();

        var hasCover = false;
        var coverSource = "none";
        var previewCoverPath = Path.Combine(sessionRootDir, PreviewCoverFileName);

        if (imageFile is not null)
        {
            try
            {
                var rawBytes = await File.ReadAllBytesAsync(imageFile, cancellationToken);
                var processed = CoverImageProcessor.ProcessToSquareJpeg(rawBytes);
                await File.WriteAllBytesAsync(previewCoverPath, processed.JpegBytes, cancellationToken);
                hasCover = true;
                coverSource = "file";
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Uploaded cover image {File} could not be decoded", Path.GetFileName(imageFile));
            }
        }

        if (!hasCover && embeddedCoverBytes is { Length: > 0 })
        {
            try
            {
                var processed = CoverImageProcessor.ProcessToSquareJpeg(embeddedCoverBytes);
                await File.WriteAllBytesAsync(previewCoverPath, processed.JpegBytes, cancellationToken);
                hasCover = true;
                coverSource = "embedded";
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Embedded cover picture could not be decoded in session {SessionId}", sessionId);
            }
        }

        var suggestedTitle = FirstNonEmpty(
            manifestTitle,
            tagAlbumTitle,
            folderHint,
            inspectedTracks.Count == 1 ? inspectedTracks[0].Title : null,
            "Neues Album");

        var suggestedArtist = FirstNonEmpty(
            manifestArtist,
            tagAlbumArtist,
            "Unbekannter Künstler");

        var suggestedAudiobook = manifestAudiobook ?? (hasM4b || totalM4bChapters > 1);

        return new UploadInspectResult(
            SessionId: sessionId,
            SuggestedTitle: suggestedTitle,
            SuggestedArtist: suggestedArtist,
            SuggestedAudiobook: suggestedAudiobook,
            SuggestedTagId: manifestTagId,
            HasAlbumJson: hasAlbumJson,
            HasCover: hasCover,
            CoverSource: coverSource,
            TotalBytes: totalBytes,
            CanSplitM4bChapters: totalM4bChapters > 1,
            M4bChapterCount: totalM4bChapters,
            Tracks: inspectedTracks);
    }

    public async Task<IReadOnlyList<M4bChapterDto>> ProbeM4bChaptersAsync(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_mediaOptions.FfprobePath) || !File.Exists(filePath))
        {
            return Array.Empty<M4bChapterDto>();
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(15));

            var result = await Cli.Wrap(_mediaOptions.FfprobePath)
                .WithArguments(["-v", "quiet", "-print_format", "json", "-show_chapters", filePath])
                .WithValidation(CommandResultValidation.None)
                .ExecuteBufferedAsync(cts.Token);

            if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StandardOutput))
            {
                return Array.Empty<M4bChapterDto>();
            }

            return ParseFfprobeChaptersJson(result.StandardOutput);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "ffprobe chapter detection failed for {FilePath}", filePath);
            return Array.Empty<M4bChapterDto>();
        }
    }

    public static IReadOnlyList<M4bChapterDto> ParseFfprobeChaptersJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("chapters", out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<M4bChapterDto>();
            }

            var chapters = new List<M4bChapterDto>();
            var index = 1;
            foreach (var item in arr.EnumerateArray())
            {
                var start = ParseDoubleProp(item, "start_time");
                var end = ParseDoubleProp(item, "end_time");
                if (end <= start)
                {
                    continue;
                }

                string? title = null;
                if (item.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Object)
                {
                    title = TryGetString(tags, "title");
                }

                chapters.Add(new M4bChapterDto(
                    Index: index,
                    Title: string.IsNullOrWhiteSpace(title) ? $"Kapitel {index}" : title.Trim(),
                    StartSeconds: Math.Round(start, 3),
                    EndSeconds: Math.Round(end, 3)));
                index++;
            }

            return chapters;
        }
        catch (JsonException)
        {
            return Array.Empty<M4bChapterDto>();
        }
    }

    public static string DeriveTrackTitleFromFileName(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(Path.GetFileName(fileName ?? string.Empty)).Trim();
        if (string.IsNullOrEmpty(stem))
        {
            return "Titel";
        }

        var match = LeadingTrackPrefixRegex().Match(stem);
        if (match.Success && !string.IsNullOrWhiteSpace(match.Groups[1].Value))
        {
            return match.Groups[1].Value.Trim();
        }

        return stem;
    }

    private static string? TryGetString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()?.Trim()
            : null;

    private static double ParseDoubleProp(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el))
        {
            return 0;
        }

        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var num) && double.IsFinite(num))
        {
            return num;
        }

        if (el.ValueKind == JsonValueKind.String &&
            double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
            double.IsFinite(parsed))
        {
            return parsed;
        }

        return 0;
    }

    private static string FirstNonEmpty(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate.Trim();
            }
        }
        return string.Empty;
    }
}
