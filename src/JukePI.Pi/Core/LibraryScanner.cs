using System.Text.Json;
using System.Text.Json.Nodes;
using JukePI.Shared.Dtos;
using JukePI.Shared.Utils;

namespace JukePI.Pi.Core;

/// <summary>
/// Scans a music directory tree for album.json descriptors, audio files, covers, and radio stations.
/// </summary>
public sealed class LibraryScanner
{
    public static readonly string[] SupportedAudioExtensions = [".mp3", ".ogg", ".flac", ".wav", ".m4a"];
    public static readonly string[] CoverFilenames = ["cover.jpg", "cover.png", "folder.jpg", "Cover.jpg"];

    private readonly object _lock = new();
    private Dictionary<string, Album> _library = new(StringComparer.Ordinal);
    private Dictionary<string, Album> _albumsByFolder = new(StringComparer.Ordinal);
    private Dictionary<string, Album> _albumsById = new(StringComparer.Ordinal);

    public string MusicDir { get; }

    public LibraryScanner(string? musicDir = null)
    {
        MusicDir = string.IsNullOrWhiteSpace(musicDir) ? PiPaths.ResolveMusicDir() : musicDir;
    }

    public Dictionary<string, Album> Scan()
    {
        var byTag = new Dictionary<string, Album>(StringComparer.Ordinal);
        var byFolder = new Dictionary<string, Album>(StringComparer.Ordinal);
        var byId = new Dictionary<string, Album>(StringComparer.Ordinal);

        if (!Directory.Exists(MusicDir))
        {
            lock (_lock)
            {
                _library = byTag;
                _albumsByFolder = byFolder;
                _albumsById = byId;
            }
            return new Dictionary<string, Album>(byTag, StringComparer.Ordinal);
        }

        foreach (var albumDir in EnumerateAlbumDirectories(MusicDir))
        {
            var album = LoadAlbumDir(albumDir);
            if (album is null) continue;

            var relKey = Path.GetRelativePath(MusicDir, albumDir).Replace('\\', '/');
            byFolder[relKey] = album;
            if (!string.IsNullOrEmpty(album.TagId))
                byTag[album.TagId] = album;
            if (!string.IsNullOrEmpty(album.AlbumId))
                byId[album.AlbumId] = album;
        }

        lock (_lock)
        {
            _library = byTag;
            _albumsByFolder = byFolder;
            _albumsById = byId;
        }
        return new Dictionary<string, Album>(byTag, StringComparer.Ordinal);
    }

    private static IEnumerable<string> EnumerateAlbumDirectories(string rootDir)
    {
        var stack = new Stack<string>();
        stack.Push(rootDir);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            var manifestPath = Path.Combine(current, "album.json");
            if (File.Exists(manifestPath))
                yield return current;

            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(current)
                    .Where(d => !Path.GetFileName(d).StartsWith('.'))
                    .OrderByDescending(d => Path.GetFileName(d), StringComparer.Ordinal);
            }
            catch
            {
                continue;
            }

            foreach (var sub in subDirs)
                stack.Push(sub);
        }
    }

    private static Album? LoadAlbumDir(string albumDir)
    {
        var manifestPath = Path.Combine(albumDir, "album.json");
        JsonDocument doc;
        try
        {
            var raw = File.ReadAllText(manifestPath);
            doc = JsonDocument.Parse(raw);
        }
        catch
        {
            return null;
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            var root = doc.RootElement;
            var rawTag = TryGetString(root, "tag_id");
            var tagId = rawTag is not null ? NfcUtils.NormalizeTagId(rawTag) : string.Empty;
            var albumId = (TryGetString(root, "album_id") ?? string.Empty).Trim();
            var metaVersion = Math.Max(1, LibraryHelpers.ParseNonNegativeInt(TryGetElement(root, "meta_version"), 1));
            var contentVersion = Math.Max(1, LibraryHelpers.ParseNonNegativeInt(TryGetElement(root, "content_version"), 1));

            var folderName = Path.GetFileName(albumDir);
            var titel = (TryGetString(root, "titel") ?? folderName).Trim();
            if (string.IsNullOrEmpty(titel)) titel = folderName;

            var interpret = (TryGetString(root, "interpret") ?? "Unbekannter Künstler").Trim();
            if (string.IsNullOrEmpty(interpret)) interpret = "Unbekannter Künstler";

            var coverPath = FindCoverArt(albumDir);
            var rawType = (TryGetString(root, "type") ?? TryGetString(root, "media_type") ?? "album").Trim().ToLowerInvariant();

            if (rawType == "radio")
            {
                var stations = ParseRadioStations(root, titel, interpret);
                if (stations.Count == 0)
                    return null;

                return new Album
                {
                    TagId = tagId,
                    Titel = titel,
                    Interpret = interpret,
                    Files = [],
                    Cover = coverPath,
                    Path = albumDir,
                    Audiobook = false,
                    SavedTrackIndex = 0,
                    SavedTimePos = 0.0,
                    MediaType = "radio",
                    StreamUrl = stations[0].StreamUrl,
                    Stations = stations,
                    AlbumId = albumId,
                    MetaVersion = metaVersion,
                    ContentVersion = contentVersion
                };
            }

            if (rawType == "spotify")
            {
                var rawSpotifyUri = TryGetString(root, "spotify_uri");
                if (!SpotifyUtils.TryNormalizeUri(rawSpotifyUri, out var spotifyUri))
                    return null;

                return new Album
                {
                    TagId = tagId,
                    Titel = titel,
                    Interpret = interpret,
                    Files = [],
                    Cover = coverPath,
                    Path = albumDir,
                    Audiobook = false,
                    SavedTrackIndex = 0,
                    SavedTimePos = 0.0,
                    MediaType = "spotify",
                    SpotifyUri = spotifyUri,
                    AlbumId = albumId,
                    MetaVersion = metaVersion,
                    ContentVersion = contentVersion
                };
            }

            var audioFiles = CollectAudioFiles(albumDir);
            if (audioFiles.Count == 0)
                return null;

            var audiobook = LibraryHelpers.ParseBoolFlag(TryGetElement(root, "audiobook"));
            var savedTrackIndex = 0;
            var savedTimePos = 0.0;
            if (audiobook)
            {
                JsonElement? rawTrack = null;
                foreach (var k in new[] { "saved_track_index", "track_index", "resume_track", "track" })
                {
                    if (root.TryGetProperty(k, out var el) && el.ValueKind != JsonValueKind.Null)
                    {
                        rawTrack = el;
                        break;
                    }
                }

                JsonElement? rawPos = null;
                foreach (var k in new[] { "saved_time_pos", "time_pos", "resume_pos", "second", "seconds", "position" })
                {
                    if (root.TryGetProperty(k, out var el) && el.ValueKind != JsonValueKind.Null)
                    {
                        rawPos = el;
                        break;
                    }
                }

                var parsedTrack = LibraryHelpers.ParseNonNegativeInt(rawTrack, 0);
                var parsedPos = LibraryHelpers.ParseNonNegativeDouble(rawPos, 0.0);
                if (parsedTrack >= 0 && parsedTrack < audioFiles.Count)
                {
                    savedTrackIndex = parsedTrack;
                    savedTimePos = Math.Round(Math.Max(0.0, parsedPos), 2);
                }
            }

            var tracks = BuildAlbumTracks(audioFiles, TryGetElement(root, "tracks"));
            return new Album
            {
                TagId = tagId,
                Titel = titel,
                Interpret = interpret,
                Files = audioFiles,
                Cover = coverPath,
                Path = albumDir,
                Audiobook = audiobook,
                SavedTrackIndex = savedTrackIndex,
                SavedTimePos = savedTimePos,
                MediaType = "album",
                Tracks = tracks,
                AlbumId = albumId,
                MetaVersion = metaVersion,
                ContentVersion = contentVersion
            };
        }
    }

    public static List<RadioStationDto> ParseRadioStations(JsonElement root, string defaultName, string defaultSubtitle)
    {
        var stations = new List<RadioStationDto>();
        if (root.TryGetProperty("stations", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            var idx = 1;
            foreach (var entry in arr.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                {
                    idx++;
                    continue;
                }
                var url = TryGetString(entry, "stream_url");
                if (!LibraryHelpers.IsValidStreamUrl(url))
                {
                    idx++;
                    continue;
                }
                var name = (TryGetString(entry, "name") ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(name))
                    name = string.IsNullOrEmpty(defaultName) ? $"Sender {idx}" : defaultName;

                stations.Add(new RadioStationDto
                {
                    Name = name,
                    StreamUrl = url!.Trim(),
                    Subtitle = (TryGetString(entry, "subtitle") ?? string.Empty).Trim()
                });
                idx++;
            }
        }

        if (stations.Count == 0)
        {
            var url = TryGetString(root, "stream_url");
            if (LibraryHelpers.IsValidStreamUrl(url))
            {
                var name = string.IsNullOrWhiteSpace(defaultName) ? "Webradio" : defaultName.Trim();
                stations.Add(new RadioStationDto
                {
                    Name = name,
                    StreamUrl = url!.Trim(),
                    Subtitle = (defaultSubtitle ?? string.Empty).Trim()
                });
            }
        }

        return stations;
    }

    public static List<AlbumTrackDto> BuildAlbumTracks(IReadOnlyList<string> audioFiles, JsonElement? rawTracks)
    {
        var byExactFile = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var byLowerFile = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        var indexed = new List<JsonElement?>();

        if (rawTracks is { ValueKind: JsonValueKind.Array } arr)
        {
            foreach (var entry in arr.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                {
                    indexed.Add(null);
                    continue;
                }
                indexed.Add(entry);
                var rawFile = (TryGetString(entry, "file") ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(rawFile))
                {
                    var baseName = Path.GetFileName(rawFile.Replace('\\', '/')).Trim();
                    if (!string.IsNullOrEmpty(baseName))
                    {
                        byExactFile.TryAdd(baseName, entry);
                        byLowerFile.TryAdd(baseName, entry);
                    }
                }
            }
        }

        var result = new List<AlbumTrackDto>(audioFiles.Count);
        for (var i = 0; i < audioFiles.Count; i++)
        {
            var baseName = Path.GetFileName(audioFiles[i]);
            JsonElement? matched = null;
            if (byExactFile.TryGetValue(baseName, out var exact))
                matched = exact;
            else if (byLowerFile.TryGetValue(baseName, out var lower))
                matched = lower;
            else if (i < indexed.Count && indexed[i] is { } candidate && string.IsNullOrWhiteSpace(TryGetString(candidate, "file")))
                matched = candidate;

            var title = string.Empty;
            var duration = 0.0;
            if (matched is { } m)
            {
                title = (TryGetString(m, "title") ?? string.Empty).Trim();
                duration = LibraryHelpers.ParseNonNegativeDouble(TryGetElement(m, "duration"), 0.0);
            }
            if (string.IsNullOrEmpty(title))
                title = LibraryHelpers.DeriveTrackTitleFromFilename(baseName);

            result.Add(new AlbumTrackDto { File = baseName, Title = title, Duration = duration });
        }

        return result;
    }

    private static List<string> CollectAudioFiles(string albumDir)
    {
        try
        {
            return Directory.EnumerateFiles(albumDir)
                .Where(p =>
                {
                    var name = Path.GetFileName(p);
                    if (name.StartsWith('.')) return false;
                    var ext = Path.GetExtension(name).ToLowerInvariant();
                    return SupportedAudioExtensions.Contains(ext);
                })
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    private static string? FindCoverArt(string albumDir)
    {
        foreach (var candidate in CoverFilenames)
        {
            var full = Path.Combine(albumDir, candidate);
            if (File.Exists(full))
                return full;
        }
        return null;
    }

    public Album? GetAlbum(string? tagId)
    {
        var clean = (tagId ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(clean)) return null;
        lock (_lock)
            return _library.GetValueOrDefault(clean);
    }

    public Dictionary<string, Album> GetAllAlbums()
    {
        lock (_lock)
            return new Dictionary<string, Album>(_library, StringComparer.Ordinal);
    }

    public Dictionary<string, Album> GetAlbumsByFolder()
    {
        lock (_lock)
            return new Dictionary<string, Album>(_albumsByFolder, StringComparer.Ordinal);
    }

    public List<Album> GetLibraryEntries()
    {
        lock (_lock)
            return [.. _albumsByFolder.Values];
    }

    public Album? GetAlbumById(string? albumId)
    {
        var clean = (albumId ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(clean)) return null;
        lock (_lock)
            return _albumsById.GetValueOrDefault(clean);
    }

    public Album? FindAlbum(string? identifier)
    {
        var clean = (identifier ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(clean)) return null;
        lock (_lock)
        {
            if (_albumsById.TryGetValue(clean, out var byId)) return byId;
            foreach (var album in _albumsByFolder.Values)
            {
                if (!string.IsNullOrEmpty(album.AlbumId) && album.AlbumId == clean)
                    return album;
            }
            if (_library.TryGetValue(clean, out var byTag)) return byTag;
            if (_albumsByFolder.TryGetValue(clean, out var byFolder)) return byFolder;
            foreach (var album in _albumsByFolder.Values)
            {
                if (Path.GetFileName(Path.TrimEndingDirectorySeparator(album.Path)) == clean)
                    return album;
            }
            return null;
        }
    }

    public bool ResetAudiobookProgress(Album album)
    {
        lock (_lock)
        {
            album.SavedTrackIndex = 0;
            album.SavedTimePos = 0.0;
            var targetNorm = Path.GetFullPath(album.Path);
            foreach (var candidate in _albumsByFolder.Values.Concat(_library.Values))
            {
                if (string.Equals(Path.GetFullPath(candidate.Path), targetNorm, StringComparison.OrdinalIgnoreCase))
                {
                    candidate.SavedTrackIndex = 0;
                    candidate.SavedTimePos = 0.0;
                }
            }

            return PersistProgressFields(album, 0, 0.0, forceAudiobookFlag: album.Audiobook);
        }
    }

    public bool SaveAudiobookProgress(string? tagId, int trackIndex, double timePos)
    {
        var clean = (tagId ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(clean)) return false;

        Album? album;
        lock (_lock)
        {
            if (!_library.TryGetValue(clean, out album))
                return false;
        }

        return SaveAudiobookProgress(album, trackIndex, timePos);
    }

    public bool SaveAudiobookProgress(Album album, int trackIndex, double timePos)
    {
        if (album is null || !album.Audiobook)
            return false;

        lock (_lock)
        {
            var clampedTrack = album.Files.Count > 0
                ? Math.Clamp(trackIndex, 0, album.Files.Count - 1)
                : Math.Max(0, trackIndex);
            var clampedPos = Math.Round(Math.Max(0.0, timePos), 2);

            album.SavedTrackIndex = clampedTrack;
            album.SavedTimePos = clampedPos;
            var targetNorm = Path.GetFullPath(album.Path);
            foreach (var candidate in _albumsByFolder.Values.Concat(_library.Values))
            {
                if (string.Equals(Path.GetFullPath(candidate.Path), targetNorm, StringComparison.OrdinalIgnoreCase))
                {
                    candidate.SavedTrackIndex = clampedTrack;
                    candidate.SavedTimePos = clampedPos;
                }
            }

            return PersistProgressFields(album, clampedTrack, clampedPos, forceAudiobookFlag: true);
        }
    }

    private static bool PersistProgressFields(Album album, int trackIndex, double timePos, bool forceAudiobookFlag)
    {
        var manifestPath = Path.Combine(album.Path, "album.json");
        JsonObject manifest;
        try
        {
            manifest = File.Exists(manifestPath)
                ? (JsonNode.Parse(File.ReadAllText(manifestPath)) as JsonObject ?? new JsonObject())
                : new JsonObject();
        }
        catch
        {
            manifest = new JsonObject();
        }

        manifest["tag_id"] = album.TagId;
        manifest["titel"] = album.Titel;
        manifest["interpret"] = album.Interpret;
        if (!string.IsNullOrEmpty(album.AlbumId))
            manifest["album_id"] = album.AlbumId;
        if (forceAudiobookFlag)
            manifest["audiobook"] = true;
        manifest["saved_track_index"] = trackIndex;
        manifest["saved_time_pos"] = timePos;

        var json = manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine;
        return PiPaths.WriteTextAtomic(manifestPath, json);
    }

    public List<InstalledAlbumInventoryItem> BuildInstalledAlbumsInventory()
    {
        var result = new List<InstalledAlbumInventoryItem>();
        foreach (var album in GetLibraryEntries())
        {
            var folder = Path.GetFileName(Path.TrimEndingDirectorySeparator(album.Path));
            if (!string.IsNullOrEmpty(MusicDir) && !string.IsNullOrEmpty(album.Path))
            {
                var rel = Path.GetRelativePath(MusicDir, album.Path).Replace('\\', '/');
                if (!string.IsNullOrEmpty(rel) && rel != "." && !rel.StartsWith("..", StringComparison.Ordinal))
                    folder = rel;
            }

            var hasCover = !string.IsNullOrEmpty(album.Cover) && File.Exists(album.Cover);
            long totalBytes = 0;
            if (!album.IsRadio && !album.IsSpotify)
            {
                foreach (var filePath in album.Files)
                {
                    try
                    {
                        if (File.Exists(filePath)) totalBytes += new FileInfo(filePath).Length;
                    }
                    catch { }
                }
            }
            if (hasCover && !string.IsNullOrEmpty(album.Cover))
            {
                try { totalBytes += new FileInfo(album.Cover).Length; } catch { }
            }

            var trackCount = (album.IsRadio || album.IsSpotify) ? 0 : (album.Tracks.Count > 0 ? album.Tracks.Count : album.Files.Count);
            var stationCount = album.IsRadio ? album.Stations.Count : 0;
            if (album.IsRadio && stationCount == 0 && !string.IsNullOrEmpty(album.StreamUrl))
                stationCount = 1;

            result.Add(new InstalledAlbumInventoryItem
            {
                AlbumId = album.AlbumId.Trim(),
                Folder = folder,
                Titel = string.IsNullOrWhiteSpace(album.Titel) ? folder : album.Titel.Trim(),
                Interpret = album.Interpret.Trim(),
                MediaType = album.IsSpotify ? "spotify" : (album.IsRadio ? "radio" : "album"),
                Audiobook = album.Audiobook && !album.IsRadio && !album.IsSpotify,
                TagId = album.TagId.Trim(),
                TrackCount = trackCount,
                StationCount = stationCount,
                HasCover = hasCover,
                TotalBytes = totalBytes,
                MetaVersion = Math.Max(1, album.MetaVersion),
                ContentVersion = Math.Max(1, album.ContentVersion),
                SavedTrackIndex = Math.Max(0, album.SavedTrackIndex),
                SavedTimePos = Math.Round(Math.Max(0.0, album.SavedTimePos), 2)
            });
        }
        return result;
    }

    private static string? TryGetString(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var prop)) return null;
        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString(),
            JsonValueKind.Number => prop.GetRawText(),
            _ => null
        };
    }

    private static JsonElement? TryGetElement(JsonElement el, string name)
        => el.TryGetProperty(name, out var prop) ? prop : null;
}
