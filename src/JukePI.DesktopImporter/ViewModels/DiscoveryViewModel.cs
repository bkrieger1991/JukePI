using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JukePI.DesktopImporter.Core.Localization;
using JukePI.DesktopImporter.Core.Models;
using JukePI.DesktopImporter.Core.Providers;

namespace JukePI.DesktopImporter.ViewModels;

public sealed record FilterOption(string Value, string Label);

public sealed partial class DiscoveryViewModel : ObservableObject
{
    private readonly MediaDiscoveryService _discoveryService;

    public ImporterTranslationSource L { get; }

    public event Action<AlbumDetail>? AlbumOpened;
    public event Action<string, string>? ToastRequested;

    [ObservableProperty]
    private int _selectedTabIndex;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _busyMessage = string.Empty;

    // Tab 1: YouTube Music
    [ObservableProperty]
    private string _musicQuery = string.Empty;

    [ObservableProperty]
    private FilterOption _selectedMusicSearchType;

    [ObservableProperty]
    private string? _selectedArtistBanner;

    public ObservableCollection<FilterOption> MusicSearchTypes { get; } = new();

    public ObservableCollection<AlbumSearchResult> MusicAlbums { get; } = new();
    public ObservableCollection<ArtistSearchResult> MusicArtists { get; } = new();

    // Tab 2: Audiobooks & Podcasts (ARD, Podcast, LibriVox)
    [ObservableProperty]
    private string _audioQuery = string.Empty;

    [ObservableProperty]
    private FilterOption _selectedAudioSource;

    [ObservableProperty]
    private string _audioWarningsText = string.Empty;

    public ObservableCollection<FilterOption> AudioSources { get; } = new();

    public ObservableCollection<AlbumSearchResult> AudioResults { get; } = new();

    // Tab 3: Direct Link
    [ObservableProperty]
    private string _directLinkUrl = string.Empty;

    public DiscoveryViewModel(
        MediaDiscoveryService discoveryService,
        ImporterTranslationSource localizer)
    {
        _discoveryService = discoveryService;
        L = localizer;

        RebuildLocalizedOptions();
        _selectedMusicSearchType = MusicSearchTypes[0];
        _selectedAudioSource = AudioSources[0];

        L.LanguageChanged += RebuildLocalizedOptions;
    }

    private void RebuildLocalizedOptions()
    {
        var currentMusicVal = SelectedMusicSearchType?.Value ?? "album";
        MusicSearchTypes.Clear();
        MusicSearchTypes.Add(new("album", L["Discovery.FilterAlbums"]));
        MusicSearchTypes.Add(new("artist", L["Discovery.FilterArtists"]));
        MusicSearchTypes.Add(new("playlist", L["Discovery.FilterPlaylists"]));
        SelectedMusicSearchType = MusicSearchTypes.FirstOrDefault(x => x.Value == currentMusicVal) ?? MusicSearchTypes[0];

        var currentAudioVal = SelectedAudioSource?.Value ?? "all";
        AudioSources.Clear();
        AudioSources.Add(new("all", L["Discovery.SourceAll"]));
        AudioSources.Add(new("ard", L["Discovery.SourceArd"]));
        AudioSources.Add(new("podcast", L["Discovery.SourcePodcasts"]));
        AudioSources.Add(new("librivox", L["Discovery.SourceLibriVox"]));
        SelectedAudioSource = AudioSources.FirstOrDefault(x => x.Value == currentAudioVal) ?? AudioSources[0];
    }

    [RelayCommand]
    private async Task SearchMusicAsync()
    {
        if (string.IsNullOrWhiteSpace(MusicQuery)) return;
        IsBusy = true;
        BusyMessage = L["Discovery.BusySearchMusic"];
        SelectedArtistBanner = null;
        try
        {
            var res = await _discoveryService.SearchMusicAsync(MusicQuery, SelectedMusicSearchType.Value, 24);
            MusicAlbums.Clear();
            foreach (var alb in res.Albums) MusicAlbums.Add(alb);
            MusicArtists.Clear();
            foreach (var art in res.Artists) MusicArtists.Add(art);

            if (res.Albums.Count == 0 && res.Artists.Count == 0)
            {
                ToastRequested?.Invoke("info", L["Discovery.NoMusicResultsToast"]);
            }
        }
        catch (Exception ex)
        {
            ToastRequested?.Invoke("error", L.Format("Discovery.MusicSearchFailedToast", ex.Message));
        }
        finally
        {
            IsBusy = false;
            BusyMessage = string.Empty;
        }
    }

    [RelayCommand]
    private async Task OpenArtistAsync(ArtistSearchResult? artist)
    {
        if (artist is null) return;
        IsBusy = true;
        BusyMessage = L.Format("Discovery.BusyLoadArtist", artist.Name);
        try
        {
            var albums = await _discoveryService.GetArtistAlbumsAsync(artist.ArtistId, includeSingles: true);
            MusicAlbums.Clear();
            foreach (var alb in albums) MusicAlbums.Add(alb);
            SelectedArtistBanner = L.Format("Discovery.ArtistDiscographyBanner", artist.Name, albums.Count);
        }
        catch (Exception ex)
        {
            ToastRequested?.Invoke("error", L.Format("Discovery.ArtistLoadFailedToast", ex.Message));
        }
        finally
        {
            IsBusy = false;
            BusyMessage = string.Empty;
        }
    }

    [RelayCommand]
    private async Task SearchAudiobooksAsync()
    {
        if (string.IsNullOrWhiteSpace(AudioQuery)) return;
        IsBusy = true;
        BusyMessage = L["Discovery.BusySearchAudio"];
        AudioWarningsText = string.Empty;
        try
        {
            var res = await _discoveryService.SearchAudiobooksAsync(AudioQuery, SelectedAudioSource.Value, 15);
            AudioResults.Clear();
            foreach (var item in res.Results) AudioResults.Add(item);
            AudioWarningsText = res.Warnings.Count > 0 ? string.Join(" · ", res.Warnings) : string.Empty;

            if (res.Results.Count == 0 && res.Warnings.Count == 0)
            {
                ToastRequested?.Invoke("info", L["Discovery.NoAudioResultsToast"]);
            }
        }
        catch (Exception ex)
        {
            ToastRequested?.Invoke("error", L.Format("Discovery.AudioSearchFailedToast", ex.Message));
        }
        finally
        {
            IsBusy = false;
            BusyMessage = string.Empty;
        }
    }

    [RelayCommand]
    private async Task LoadCuratedAsync(string? sectionId)
    {
        if (string.IsNullOrWhiteSpace(sectionId)) return;
        IsBusy = true;
        BusyMessage = L["Discovery.BusyLoadCurated"];
        AudioWarningsText = string.Empty;
        try
        {
            var items = await _discoveryService.GetCuratedSectionAsync(sectionId);
            AudioResults.Clear();
            foreach (var item in items) AudioResults.Add(item);
        }
        catch (Exception ex)
        {
            ToastRequested?.Invoke("error", L.Format("Discovery.CuratedLoadFailedToast", ex.Message));
        }
        finally
        {
            IsBusy = false;
            BusyMessage = string.Empty;
        }
    }

    [RelayCommand]
    private async Task OpenSearchResultAsync(AlbumSearchResult? result)
    {
        if (result is null) return;
        IsBusy = true;
        BusyMessage = L.Format("Discovery.BusyLoadAlbum", result.Title);
        try
        {
            var detail = await _discoveryService.GetAlbumDetailAsync(result.ProviderId, result.ItemId);
            if (string.IsNullOrWhiteSpace(detail.CoverUrl) && !string.IsNullOrWhiteSpace(result.CoverUrl))
            {
                detail.CoverUrl = result.CoverUrl;
            }
            AlbumOpened?.Invoke(detail);
        }
        catch (Exception ex)
        {
            ToastRequested?.Invoke("error", L.Format("Discovery.AlbumLoadFailedToast", ex.Message));
        }
        finally
        {
            IsBusy = false;
            BusyMessage = string.Empty;
        }
    }

    [RelayCommand]
    private async Task LoadDirectLinkAsync()
    {
        if (string.IsNullOrWhiteSpace(DirectLinkUrl)) return;
        IsBusy = true;
        BusyMessage = L["Discovery.BusyAnalyzeLink"];
        try
        {
            var detail = await _discoveryService.LoadFromLinkAsync(DirectLinkUrl);
            AlbumOpened?.Invoke(detail);
        }
        catch (Exception ex)
        {
            ToastRequested?.Invoke("error", L.Format("Discovery.LinkLoadFailedToast", ex.Message));
        }
        finally
        {
            IsBusy = false;
            BusyMessage = string.Empty;
        }
    }
}
