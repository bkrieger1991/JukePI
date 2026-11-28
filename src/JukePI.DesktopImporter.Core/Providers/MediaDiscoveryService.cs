using JukePI.DesktopImporter.Core.Models;

namespace JukePI.DesktopImporter.Core.Providers;

public sealed class MediaDiscoveryService
{
    private readonly YtMusicProvider _ytMusic;
    private readonly ArdAudiothekProvider _ard;
    private readonly PodcastProvider _podcast;
    private readonly LibriVoxProvider _libriVox;
    private readonly UniversalLinkProvider _link;

    public MediaDiscoveryService(
        YtMusicProvider ytMusic,
        ArdAudiothekProvider ard,
        PodcastProvider podcast,
        LibriVoxProvider libriVox,
        UniversalLinkProvider link)
    {
        _ytMusic = ytMusic;
        _ard = ard;
        _podcast = podcast;
        _libriVox = libriVox;
        _link = link;
    }

    public Task<MusicSearchResponse> SearchMusicAsync(
        string query,
        string searchType = "album",
        int limit = 20,
        CancellationToken cancellationToken = default) =>
        _ytMusic.SearchAsync(query, searchType, limit, cancellationToken);

    public Task<IReadOnlyList<AlbumSearchResult>> GetArtistAlbumsAsync(
        string artistId,
        bool includeSingles = true,
        CancellationToken cancellationToken = default) =>
        _ytMusic.GetArtistAlbumsAsync(artistId, includeSingles, cancellationToken);

    public async Task<AudiobookSearchResponse> SearchAudiobooksAsync(
        string query,
        string sourceFilter = "all",
        int limitPerSource = 12,
        CancellationToken cancellationToken = default)
    {
        var filter = (sourceFilter ?? "all").Trim().ToLowerInvariant();
        var results = new List<AlbumSearchResult>();
        var warnings = new List<string>();

        var tasks = new List<(string Label, Task<IReadOnlyList<AlbumSearchResult>> Task)>();

        if (filter is "all" or "ard")
        {
            tasks.Add(("ARD Audiothek", _ard.SearchAlbumsAsync(query, limitPerSource, cancellationToken)));
        }
        if (filter is "all" or "podcast")
        {
            tasks.Add(("Podcasts", _podcast.SearchAlbumsAsync(query, limitPerSource, cancellationToken)));
        }
        if (filter is "all" or "librivox")
        {
            tasks.Add(("LibriVox", _libriVox.SearchAlbumsAsync(query, limitPerSource, cancellationToken)));
        }

        foreach (var (label, task) in tasks)
        {
            try
            {
                results.AddRange(await task);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                warnings.Add($"{label}: {ex.Message}");
            }
        }

        return new AudiobookSearchResponse(results, warnings);
    }

    public Task<IReadOnlyList<AlbumSearchResult>> GetCuratedSectionAsync(
        string sectionId,
        CancellationToken cancellationToken = default)
    {
        if (sectionId.Equals("klassiker", StringComparison.OrdinalIgnoreCase))
        {
            return _libriVox.GetCuratedCollectionsAsync(cancellationToken);
        }
        return _ard.GetCuratedCollectionsAsync(sectionId, cancellationToken);
    }

    public Task<AlbumDetail> GetAlbumDetailAsync(
        string providerId,
        string itemId,
        CancellationToken cancellationToken = default) =>
        providerId.ToLowerInvariant() switch
        {
            "ytmusic" => _ytMusic.GetAlbumDetailAsync(itemId, cancellationToken),
            "ard" => _ard.GetAlbumDetailAsync(itemId, cancellationToken),
            "podcast" => _podcast.GetAlbumDetailAsync(itemId, cancellationToken),
            "librivox" => _libriVox.GetAlbumDetailAsync(itemId, cancellationToken),
            _ => _link.GetAlbumDetailAsync(itemId, cancellationToken)
        };

    public Task<AlbumDetail> LoadFromLinkAsync(string url, CancellationToken cancellationToken = default) =>
        _link.GetAlbumDetailAsync(url, cancellationToken);
}
