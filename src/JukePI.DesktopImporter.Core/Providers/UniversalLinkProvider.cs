using System.Text.Json;
using CliWrap;
using CliWrap.Buffered;
using JukePI.DesktopImporter.Core.Models;
using JukePI.DesktopImporter.Core.Services;

namespace JukePI.DesktopImporter.Core.Providers;

public sealed class UniversalLinkProvider
{
    private readonly YtMusicProvider _ytMusic;
    private readonly ArdAudiothekProvider _ard;
    private readonly PodcastProvider _podcast;

    public UniversalLinkProvider(
        YtMusicProvider ytMusic,
        ArdAudiothekProvider ard,
        PodcastProvider podcast)
    {
        _ytMusic = ytMusic;
        _ard = ard;
        _podcast = podcast;
    }

    public async Task<AlbumDetail> GetAlbumDetailAsync(string rawUrl, CancellationToken cancellationToken = default)
    {
        var url = (rawUrl ?? string.Empty).Trim();
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Bitte eine gültige URL eingeben (z. B. YouTube, YouTube Music, Bandcamp, SoundCloud, ARD oder Podcast-RSS).");
        }

        if (YtMusicProvider.CanHandleUrl(url))
        {
            try
            {
                return await _ytMusic.GetAlbumDetailAsync(url, cancellationToken);
            }
            catch
            {
                // Fallback to yt-dlp if InnerTube browse fails for an unusual YT Music link
            }
        }

        if (ArdAudiothekProvider.CanHandleUrl(url))
        {
            return await _ard.GetAlbumDetailAsync(url, cancellationToken);
        }

        if (PodcastProvider.CanHandleUrl(url))
        {
            return await _podcast.GetAlbumDetailAsync(url, cancellationToken);
        }

        var json = await ExtractWithYtdlpAsync(url, cancellationToken);
        return ParseYtdlpJson(json, url);
    }

    public static AlbumDetail ParseYtdlpJson(string rawJson, string originalUrl)
    {
        using var doc = JsonDocument.Parse(rawJson);
        var info = doc.RootElement;
        if (info.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("Die eingegebene URL konnte nicht ausgewertet werden.");
        }

        var sourceId = DetectSource(originalUrl);
        var title = GetString(info, "title");
        if (string.IsNullOrEmpty(title)) title = "Link-Import";

        var artist = GetString(info, "artist");
        if (string.IsNullOrEmpty(artist)) artist = GetString(info, "uploader");
        if (string.IsNullOrEmpty(artist)) artist = GetString(info, "channel");
        if (string.IsNullOrEmpty(artist)) artist = "Unbekannter Künstler";

        var coverUrl = GetString(info, "thumbnail");
        var id = GetString(info, "id");
        if (string.IsNullOrEmpty(id)) id = originalUrl;

        // 1. Playlist / Album entries
        if (info.TryGetProperty("entries", out var entries) &&
            entries.ValueKind == JsonValueKind.Array &&
            entries.GetArrayLength() > 0)
        {
            var tracks = new List<TrackItem>();
            var idx = 0;
            foreach (var entry in entries.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                idx++;
                var entryUrl = GetString(entry, "webpage_url");
                if (string.IsNullOrEmpty(entryUrl)) entryUrl = GetString(entry, "url");
                if (string.IsNullOrEmpty(entryUrl)) entryUrl = GetString(entry, "id");

                if (!string.IsNullOrEmpty(entryUrl) && !entryUrl.Contains("://", StringComparison.Ordinal) && sourceId == "youtube")
                {
                    entryUrl = $"https://www.youtube.com/watch?v={entryUrl}";
                }

                var entryTitle = GetString(entry, "title");
                var entryArtist = GetString(entry, "artist");
                if (string.IsNullOrEmpty(entryArtist)) entryArtist = GetString(entry, "uploader");
                if (string.IsNullOrEmpty(entryArtist)) entryArtist = artist;

                var avail = !string.IsNullOrEmpty(entryUrl);
                tracks.Add(new TrackItem
                {
                    TrackNumber = idx,
                    Title = string.IsNullOrEmpty(entryTitle) ? $"Titel {idx}" : entryTitle,
                    Artist = entryArtist,
                    DurationSeconds = Math.Max(0, GetInt(entry, "duration")),
                    DownloadRef = entryUrl,
                    IsAvailable = avail,
                    AvailabilityReason = avail ? string.Empty : "Keine gültige Track-URL"
                });
            }

            if (tracks.Count == 0)
            {
                throw new InvalidOperationException("Die verlinkte Playlist enthält keine abrufbaren Titel.");
            }

            return new AlbumDetail
            {
                ProviderId = sourceId,
                ItemId = id,
                SourceUrl = originalUrl,
                Title = title,
                Artist = artist,
                ItemType = sourceId == "youtube" ? "playlist" : "album",
                CoverUrl = string.IsNullOrEmpty(coverUrl) ? null : coverUrl,
                Tracks = tracks,
                AudiobookDefault = false
            };
        }

        // 2. Single video/audio with chapters (e.g. YouTube Hörspiel with chapter markers)
        var webpageUrl = GetString(info, "webpage_url");
        if (string.IsNullOrEmpty(webpageUrl)) webpageUrl = originalUrl;

        if (info.TryGetProperty("chapters", out var chapters) &&
            chapters.ValueKind == JsonValueKind.Array &&
            chapters.GetArrayLength() >= 2)
        {
            var chapterTracks = new List<TrackItem>();
            var idx = 0;
            foreach (var ch in chapters.EnumerateArray())
            {
                if (ch.ValueKind != JsonValueKind.Object) continue;
                idx++;
                var startSec = GetDouble(ch, "start_time") ?? 0;
                var endSec = GetDouble(ch, "end_time");
                var dur = endSec.HasValue ? Math.Max(0, (int)Math.Round(endSec.Value - startSec)) : 0;
                var chTitle = GetString(ch, "title");

                chapterTracks.Add(new TrackItem
                {
                    TrackNumber = idx,
                    Title = string.IsNullOrEmpty(chTitle) ? $"Kapitel {idx}" : chTitle,
                    Artist = artist,
                    DurationSeconds = dur,
                    DownloadRef = webpageUrl,
                    IsAvailable = true,
                    ChapterStartSec = startSec,
                    ChapterEndSec = endSec
                });
            }

            if (chapterTracks.Count > 0)
            {
                return new AlbumDetail
                {
                    ProviderId = sourceId,
                    ItemId = id,
                    SourceUrl = webpageUrl,
                    Title = title,
                    Artist = artist,
                    ItemType = "audiobook",
                    CoverUrl = string.IsNullOrEmpty(coverUrl) ? null : coverUrl,
                    Tracks = chapterTracks,
                    AudiobookDefault = true,
                    SupportsChapterSplit = true,
                    ChapterSplitEnabled = true,
                    MasterSourceRef = webpageUrl
                };
            }
        }

        // 3. Single track
        var duration = Math.Max(0, GetInt(info, "duration"));
        return new AlbumDetail
        {
            ProviderId = sourceId,
            ItemId = id,
            SourceUrl = webpageUrl,
            Title = title,
            Artist = artist,
            ItemType = duration >= 1200 ? "audiobook" : "album",
            CoverUrl = string.IsNullOrEmpty(coverUrl) ? null : coverUrl,
            Tracks =
            [
                new TrackItem
                {
                    TrackNumber = 1,
                    Title = title,
                    Artist = artist,
                    DurationSeconds = duration,
                    DownloadRef = webpageUrl,
                    IsAvailable = true
                }
            ],
            AudiobookDefault = duration >= 1200
        };
    }

    private static async Task<string> ExtractWithYtdlpAsync(string url, CancellationToken cancellationToken)
    {
        var ytdlp = BinaryLocator.FindYtdlp()
            ?? throw new InvalidOperationException("yt-dlp.exe wurde nicht gefunden. Bitte in resources/bin oder im PATH bereitstellen.");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(45));

        var result = await Cli.Wrap(ytdlp)
            .WithArguments(["--dump-single-json", "--no-warnings", "--flat-playlist", "--skip-download", url])
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(cts.Token);

        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            var err = string.IsNullOrWhiteSpace(result.StandardError)
                ? $"yt-dlp Fehler (Code {result.ExitCode})"
                : result.StandardError.Trim();
            throw new InvalidOperationException(err.Length > 220 ? err[..220] : err);
        }

        return result.StandardOutput;
    }

    private static string DetectSource(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            if (uri.Host.Contains("bandcamp.com", StringComparison.OrdinalIgnoreCase)) return "bandcamp";
            if (uri.Host.Contains("soundcloud.com", StringComparison.OrdinalIgnoreCase)) return "soundcloud";
        }
        return "youtube";
    }

    private static string GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.String
            ? (val.GetString() ?? string.Empty).Trim()
            : string.Empty;

    private static int GetInt(JsonElement el, string prop)
    {
        var d = GetDouble(el, prop);
        return d.HasValue ? (int)Math.Round(d.Value) : 0;
    }

    private static double? GetDouble(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var val)) return null;
        if (val.ValueKind == JsonValueKind.Number && val.TryGetDouble(out var d)) return d;
        if (val.ValueKind == JsonValueKind.String && double.TryParse(val.GetString(), out var s)) return s;
        return null;
    }
}
