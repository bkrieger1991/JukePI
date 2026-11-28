using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using JukePI.DesktopImporter.Core.Models;
using JukePI.Shared.Dtos;
using JukePI.Shared.Json;

namespace JukePI.DesktopImporter.Core.Services;

public sealed partial class AlbumPackager
{
    private static readonly HashSet<string> SupportedAudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".ogg", ".flac", ".wav", ".m4a"
    };

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    [GeneratedRegex(@"[<>:""/\\|?*\x00-\x1F]")]
    private static partial Regex InvalidFsCharsRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"^(\d+)\s*[-._ ]\s*(.+)$")]
    private static partial Regex LeadingTrackNumberRegex();

    [GeneratedRegex(@"[^0-9a-zäöüß]+", RegexOptions.IgnoreCase)]
    private static partial Regex MatchTextNormalizeRegex();

    public string StagingRootDir { get; }

    public AlbumPackager(string? stagingRootDir = null)
    {
        if (!string.IsNullOrWhiteSpace(stagingRootDir))
        {
            StagingRootDir = Path.GetFullPath(stagingRootDir);
        }
        else
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var root = string.IsNullOrWhiteSpace(localAppData)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".jukepi_importer")
                : Path.Combine(localAppData, "JukePIImporter");
            StagingRootDir = Path.Combine(root, "prepared_albums");
        }
    }

    public static string BuildAlbumSlug(string title, string artist = "", string fallback = "album")
    {
        var cleanTitle = (title ?? string.Empty).Trim();
        var cleanArtist = (artist ?? string.Empty).Trim();

        var combined = !string.IsNullOrEmpty(cleanTitle) && !string.IsNullOrEmpty(cleanArtist) &&
                       !cleanTitle.Contains(cleanArtist, StringComparison.OrdinalIgnoreCase)
            ? $"{cleanArtist} - {cleanTitle}"
            : (!string.IsNullOrEmpty(cleanTitle) ? cleanTitle : cleanArtist);

        var sanitized = combined
            .Replace(":", " - ", StringComparison.Ordinal)
            .Replace("/", "-", StringComparison.Ordinal)
            .Replace("\\", "-", StringComparison.Ordinal);

        sanitized = InvalidFsCharsRegex().Replace(sanitized, string.Empty);
        sanitized = WhitespaceRegex().Replace(sanitized, " ").Trim(' ', '.', '-', '_');

        if (string.IsNullOrEmpty(sanitized) || sanitized is "." or "..")
        {
            sanitized = InvalidFsCharsRegex().Replace(fallback ?? "album", "_").Trim(' ', '.', '-', '_');
        }
        if (string.IsNullOrEmpty(sanitized) || sanitized is "." or "..")
        {
            sanitized = "album";
        }
        if (sanitized.Length > 96)
        {
            sanitized = sanitized[..96].TrimEnd(' ', '.', '-', '_');
            if (string.IsNullOrEmpty(sanitized)) sanitized = "album";
        }
        if (WindowsReservedNames.Contains(sanitized))
        {
            sanitized += "_album";
        }
        return sanitized;
    }

    public static string BuildSafeTrackStem(string title, string fallback = "Titel")
    {
        var sanitized = (title ?? string.Empty).Trim()
            .Replace(":", " - ", StringComparison.Ordinal)
            .Replace("/", "-", StringComparison.Ordinal)
            .Replace("\\", "-", StringComparison.Ordinal);

        sanitized = InvalidFsCharsRegex().Replace(sanitized, string.Empty);
        sanitized = WhitespaceRegex().Replace(sanitized, " ").Trim(' ', '.', '-', '_');

        if (string.IsNullOrEmpty(sanitized) || sanitized is "." or "..")
        {
            sanitized = fallback;
        }
        if (sanitized.Length > 84)
        {
            sanitized = sanitized[..84].TrimEnd(' ', '.', '-', '_');
            if (string.IsNullOrEmpty(sanitized)) sanitized = fallback;
        }
        return sanitized;
    }

    public static void EnsureUniqueTrackNumbers(IList<TrackItem> tracks)
    {
        var seen = new HashSet<int>();
        var nextNum = 1;
        foreach (var track in tracks)
        {
            var candidate = Math.Max(1, track.TrackNumber > 0 ? track.TrackNumber : nextNum);
            while (seen.Contains(candidate)) candidate++;
            track.TrackNumber = candidate;
            seen.Add(candidate);
            nextNum = Math.Max(nextNum, candidate + 1);
        }
    }

    public static string DeriveTrackTitleFromFilename(string filename)
    {
        var stem = Path.GetFileNameWithoutExtension(filename);
        var match = LeadingTrackNumberRegex().Match(stem);
        return match.Success ? match.Groups[2].Value.Trim() : stem;
    }

    public static List<string> NormalizeTrackFilenames(string albumDir, IReadOnlyList<TrackItem>? tracks = null)
    {
        if (!Directory.Exists(albumDir)) return new List<string>();

        var entries = Directory.EnumerateFiles(albumDir)
            .Where(p => SupportedAudioExtensions.Contains(Path.GetExtension(p)))
            .Select(Path.GetFileName)
            .Where(n => !string.IsNullOrEmpty(n))
            .Cast<string>()
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (entries.Count == 0) return new List<string>();

        var known = tracks ?? Array.Empty<TrackItem>();
        var parsed = new List<(string Original, int? TrackNum, string Remainder)>();
        var maxTrackNum = entries.Count;

        foreach (var entry in entries)
        {
            var ext = Path.GetExtension(entry);
            var stem = Path.GetFileNameWithoutExtension(entry);
            var m = LeadingTrackNumberRegex().Match(stem);
            int? leadingNum = m.Success && int.TryParse(m.Groups[1].Value, out var n) ? n : null;
            var remainderStem = (m.Success ? m.Groups[2].Value : stem).Trim();
            var matched = known.Count > 0 ? MatchFileToTrack(entry, known) : null;

            if (matched is not null && matched.TrackNumber > 0)
            {
                maxTrackNum = Math.Max(maxTrackNum, matched.TrackNumber);
                var rem = string.IsNullOrEmpty(remainderStem) ? entry : $"{remainderStem}{ext}";
                parsed.Add((entry, matched.TrackNumber, rem));
            }
            else if (leadingNum.HasValue)
            {
                maxTrackNum = Math.Max(maxTrackNum, leadingNum.Value);
                var rem = string.IsNullOrEmpty(remainderStem) ? string.Empty : $"{remainderStem}{ext}";
                parsed.Add((entry, leadingNum, rem));
            }
            else
            {
                parsed.Add((entry, null, entry));
            }
        }

        var padWidth = Math.Max(2, maxTrackNum.ToString(CultureInfo.InvariantCulture).Length);
        var finalPaths = new List<string>();

        foreach (var item in parsed)
        {
            var srcPath = Path.Combine(albumDir, item.Original);
            if (!item.TrackNum.HasValue || string.IsNullOrEmpty(item.Remainder))
            {
                finalPaths.Add(srcPath);
                continue;
            }

            var targetName = $"{item.TrackNum.Value.ToString(CultureInfo.InvariantCulture).PadLeft(padWidth, '0')} - {item.Remainder}";
            var destPath = Path.Combine(albumDir, targetName);
            if (!string.Equals(targetName, item.Original, StringComparison.Ordinal))
            {
                if (File.Exists(destPath)) File.Delete(destPath);
                File.Move(srcPath, destPath);
            }

            if (!finalPaths.Contains(destPath, StringComparer.OrdinalIgnoreCase))
            {
                finalPaths.Add(destPath);
            }
        }

        return finalPaths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<(string Title, string Artist, List<AlbumTrackDto> Tracks, long TotalBytes)> AssemblePackageAsync(
        string albumDir,
        string title,
        string artist,
        bool audiobook,
        byte[]? coverBytes,
        IReadOnlyList<TrackItem>? tracks = null,
        CancellationToken cancellationToken = default)
    {
        var trackPaths = NormalizeTrackFilenames(albumDir, tracks);
        if (trackPaths.Count == 0)
        {
            throw new InvalidOperationException("Im Album-Ordner wurden keine unterstützten Audiodateien gefunden.");
        }

        var finalTitle = string.IsNullOrWhiteSpace(title) ? Path.GetFileName(albumDir) : title.Trim();
        var finalArtist = string.IsNullOrWhiteSpace(artist) ? "Unbekannter Künstler" : artist.Trim();

        // Normalize or generate 600x600 JPEG cover.jpg
        byte[] finalCover;
        if (coverBytes is { Length: > 0 })
        {
            try
            {
                finalCover = CoverProcessor.ProcessToSquareJpeg(coverBytes);
            }
            catch
            {
                finalCover = CoverProcessor.GenerateFallbackCover(finalTitle, finalArtist);
            }
        }
        else
        {
            finalCover = CoverProcessor.GenerateFallbackCover(finalTitle, finalArtist);
        }

        var coverPath = Path.Combine(albumDir, "cover.jpg");
        await File.WriteAllBytesAsync(coverPath, finalCover, cancellationToken);

        var known = tracks ?? Array.Empty<TrackItem>();
        var trackDtos = trackPaths.Select(tp =>
        {
            var fileName = Path.GetFileName(tp);
            var matched = known.Count > 0 ? MatchFileToTrack(fileName, known) : null;
            var duration = matched is not null && matched.DurationSeconds > 0
                ? matched.DurationSeconds
                : Math.Round(AudioMetadataWriter.ReadDurationSafe(tp), 2);
            return new AlbumTrackDto
            {
                File = fileName,
                Title = !string.IsNullOrWhiteSpace(matched?.Title)
                    ? matched!.Title.Trim()
                    : DeriveTrackTitleFromFilename(fileName),
                Duration = Math.Max(0, duration)
            };
        }).ToList();

        var manifest = new
        {
            titel = finalTitle,
            interpret = finalArtist,
            audiobook,
            tracks = trackDtos
        };

        var albumJsonPath = Path.Combine(albumDir, "album.json");
        var json = JsonSerializer.Serialize(manifest, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
        });
        await File.WriteAllTextAsync(albumJsonPath, json + Environment.NewLine, cancellationToken);

        var totalBytes = Directory.EnumerateFiles(albumDir)
            .Select(p => new FileInfo(p).Length)
            .Sum();

        return (finalTitle, finalArtist, trackDtos, totalBytes);
    }

    public string AllocateStagingFolder(string title, string artist)
    {
        Directory.CreateDirectory(StagingRootDir);
        var slug = BuildAlbumSlug(title, artist);
        var candidate = Path.Combine(StagingRootDir, slug);
        if (!Directory.Exists(candidate))
        {
            Directory.CreateDirectory(candidate);
            return candidate;
        }

        // Reuse existing folder if re-running/retrying failed tracks for the same album
        return candidate;
    }

    public List<PreparedAlbumEntry> ListPreparedAlbums()
    {
        var result = new List<PreparedAlbumEntry>();
        if (!Directory.Exists(StagingRootDir))
        {
            return result;
        }

        foreach (var dir in Directory.EnumerateDirectories(StagingRootDir))
        {
            var dirInfo = new DirectoryInfo(dir);
            var audioFiles = Directory.EnumerateFiles(dir)
                .Where(p => SupportedAudioExtensions.Contains(Path.GetExtension(p)))
                .OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (audioFiles.Count == 0)
            {
                continue;
            }

            var title = dirInfo.Name;
            var artist = "Unbekannter Künstler";
            var audiobook = false;
            var tracks = new List<AlbumTrackDto>();

            var albumJsonPath = Path.Combine(dir, "album.json");
            if (File.Exists(albumJsonPath))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(albumJsonPath));
                    var root = doc.RootElement;
                    if (root.TryGetProperty("titel", out var t) && t.ValueKind == JsonValueKind.String)
                        title = t.GetString() ?? title;
                    if (root.TryGetProperty("interpret", out var a) && a.ValueKind == JsonValueKind.String)
                        artist = a.GetString() ?? artist;
                    if (root.TryGetProperty("audiobook", out var ab) &&
                        (ab.ValueKind == JsonValueKind.True || ab.ValueKind == JsonValueKind.False))
                        audiobook = ab.GetBoolean();
                    if (root.TryGetProperty("tracks", out var tr) && tr.ValueKind == JsonValueKind.Array)
                    {
                        tracks = JsonSerializer.Deserialize<List<AlbumTrackDto>>(tr.GetRawText(), ImporterJsonOptions.SnakeCase) ?? [];
                    }
                }
                catch
                {
                    // Use directory fallback
                }
            }

            if (tracks.Count == 0)
            {
                tracks = audioFiles.Select(p => new AlbumTrackDto
                {
                    File = Path.GetFileName(p),
                    Title = DeriveTrackTitleFromFilename(Path.GetFileName(p)),
                    Duration = Math.Round(AudioMetadataWriter.ReadDurationSafe(p), 2)
                }).ToList();
            }

            var coverPath = Path.Combine(dir, "cover.jpg");
            var totalBytes = Directory.EnumerateFiles(dir).Sum(p => new FileInfo(p).Length);

            result.Add(new PreparedAlbumEntry
            {
                FolderName = dirInfo.Name,
                FolderPath = dirInfo.FullName,
                Title = title,
                Artist = artist,
                Audiobook = audiobook,
                TrackCount = audioFiles.Count,
                TotalBytes = totalBytes,
                CoverPath = File.Exists(coverPath) ? coverPath : null,
                CreatedAt = dirInfo.LastWriteTimeUtc,
                Tracks = tracks
            });
        }

        return result.OrderByDescending(e => e.CreatedAt).ToList();
    }

    public bool DeletePreparedAlbum(string folderName)
    {
        var full = Path.GetFullPath(Path.Combine(StagingRootDir, Path.GetFileName(folderName)));
        if (!full.StartsWith(StagingRootDir, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(full))
        {
            return false;
        }

        Directory.Delete(full, recursive: true);
        return true;
    }

    private static TrackItem? MatchFileToTrack(string filename, IReadOnlyList<TrackItem> tracks)
    {
        var stem = Path.GetFileNameWithoutExtension(filename);
        var m = LeadingTrackNumberRegex().Match(stem);
        int? leadingNum = m.Success && int.TryParse(m.Groups[1].Value, out var n) ? n : null;
        var remainderNorm = NormalizeMatchText(m.Success ? m.Groups[2].Value : stem);

        if (leadingNum.HasValue)
        {
            var byNum = tracks.FirstOrDefault(t => t.TrackNumber == leadingNum.Value);
            if (byNum is not null) return byNum;
        }

        if (!string.IsNullOrEmpty(remainderNorm))
        {
            var byTitle = tracks.FirstOrDefault(t =>
                NormalizeMatchText(BuildSafeTrackStem(t.Title)) == remainderNorm ||
                NormalizeMatchText(t.Title) == remainderNorm);
            if (byTitle is not null) return byTitle;
        }

        return null;
    }

    private static string NormalizeMatchText(string text) =>
        MatchTextNormalizeRegex().Replace((text ?? string.Empty).ToLowerInvariant(), " ").Trim();
}
