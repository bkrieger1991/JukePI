using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JukePI.Pi.Core;

namespace JukePI.Pi.UI.ViewModels;

public enum LibraryBrowserFilter
{
    All,
    Album,
    Audiobook,
    Radio,
    Spotify
}

public sealed class LibraryBrowserItemViewModel
{
    public required Album Album { get; init; }
    public required string Key { get; init; }
    public required string Title { get; init; }
    public required string Artist { get; init; }
    public required string TypeBadge { get; init; }
    public required string FallbackIcon { get; init; }
    public Bitmap? CoverBitmap { get; init; }
    public bool HasCoverImage => CoverBitmap is not null;
    public bool IsRadio => Album.IsRadio;
    public bool IsSpotify => Album.IsSpotify;
    public bool IsAudiobook => Album.Audiobook && !Album.IsRadio && !Album.IsSpotify;
}

public sealed partial class LibraryBrowserViewModel : ObservableObject, IDisposable
{
    private static readonly IBrush ActiveFilterBrush = new SolidColorBrush(Color.FromRgb(0, 140, 255));
    private static readonly IBrush InactiveFilterBrush = new SolidColorBrush(Color.FromRgb(34, 41, 56));
    private static readonly IBrush ActiveFilterBorderBrush = new SolidColorBrush(Color.FromRgb(90, 175, 255));
    private static readonly IBrush InactiveFilterBorderBrush = new SolidColorBrush(Color.FromRgb(55, 67, 90));

    private readonly Action<Album> _onItemSelected;
    private readonly Action _onUserActivity;
    private readonly Dictionary<string, Bitmap> _coverCache = new(StringComparer.Ordinal);
    private IReadOnlyList<Album> _lastEntries = [];
    private string _lastSignature = string.Empty;
    private string _lastLanguage = string.Empty;
    private LibraryBrowserFilter _lastAppliedFilter = (LibraryBrowserFilter)(-1);
    private bool _lastSpotifyEnabled;

    public PiTranslationSource L { get; }

    [ObservableProperty] private LibraryBrowserFilter _selectedFilter = LibraryBrowserFilter.All;
    [ObservableProperty] private bool _isSpotifyEnabled;
    [ObservableProperty] private bool _hasItems;
    [ObservableProperty] private string _emptyStateText = string.Empty;
    [ObservableProperty] private IBrush _allFilterBrush = ActiveFilterBrush;
    [ObservableProperty] private IBrush _albumFilterBrush = InactiveFilterBrush;
    [ObservableProperty] private IBrush _audiobookFilterBrush = InactiveFilterBrush;
    [ObservableProperty] private IBrush _radioFilterBrush = InactiveFilterBrush;
    [ObservableProperty] private IBrush _spotifyFilterBrush = InactiveFilterBrush;
    [ObservableProperty] private IBrush _allFilterBorderBrush = ActiveFilterBorderBrush;
    [ObservableProperty] private IBrush _albumFilterBorderBrush = InactiveFilterBorderBrush;
    [ObservableProperty] private IBrush _audiobookFilterBorderBrush = InactiveFilterBorderBrush;
    [ObservableProperty] private IBrush _radioFilterBorderBrush = InactiveFilterBorderBrush;
    [ObservableProperty] private IBrush _spotifyFilterBorderBrush = InactiveFilterBorderBrush;

    public ObservableCollection<LibraryBrowserItemViewModel> Items { get; } = [];

    public LibraryBrowserViewModel(
        Action<Album> onItemSelected,
        Action? onUserActivity = null,
        PiTranslationSource? translations = null)
    {
        _onItemSelected = onItemSelected;
        _onUserActivity = onUserActivity ?? (() => { });
        L = translations ?? PiTranslationSource.Default;
        EmptyStateText = L["Browser.EmptyLibrary"];
        L.LocaleChanged += OnLocaleChanged;
    }

    private void OnLocaleChanged()
    {
        Refresh(_lastEntries, IsSpotifyEnabled);
    }

    public void Refresh(IReadOnlyList<Album> entries, bool spotifyEnabled = false)
    {
        _lastEntries = entries;
        IsSpotifyEnabled = spotifyEnabled;
        if (!spotifyEnabled && SelectedFilter == LibraryBrowserFilter.Spotify)
            SelectedFilter = LibraryBrowserFilter.All;

        var signature = BuildSignature(entries);
        var currentLang = L.Language;
        if (string.Equals(signature, _lastSignature, StringComparison.Ordinal) &&
            string.Equals(currentLang, _lastLanguage, StringComparison.Ordinal) &&
            _lastAppliedFilter == SelectedFilter &&
            _lastSpotifyEnabled == spotifyEnabled)
        {
            return;
        }

        _lastSignature = signature;
        _lastLanguage = currentLang;
        _lastAppliedFilter = SelectedFilter;
        _lastSpotifyEnabled = spotifyEnabled;

        var visibleEntries = spotifyEnabled
            ? entries
            : entries.Where(a => !a.IsSpotify).ToList();

        var comparer = StringComparer.Create(L.Culture, ignoreCase: true);
        var filtered = visibleEntries
            .Where(MatchesFilter)
            .OrderBy(a => a.Titel, comparer)
            .ThenBy(a => a.Interpret, comparer)
            .ToList();

        Items.Clear();
        foreach (var album in filtered)
        {
            var cover = GetOrLoadCover(album.Cover);
            var badge = album.IsSpotify
                ? L["Browser.BadgeSpotify"]
                : album.IsRadio
                    ? L["Browser.BadgeRadio"]
                    : (album.Audiobook ? L["Browser.BadgeAudiobook"] : L["Browser.BadgeAlbum"]);
            var icon = album.IsSpotify ? "🎵" : (album.IsRadio ? "📻" : (album.Audiobook ? "🎧" : "💿"));

            Items.Add(new LibraryBrowserItemViewModel
            {
                Album = album,
                Key = $"{album.Path}|{album.MetaVersion}",
                Title = album.Titel,
                Artist = album.Interpret,
                TypeBadge = badge,
                FallbackIcon = icon,
                CoverBitmap = cover
            });
        }

        HasItems = Items.Count > 0;
        EmptyStateText = visibleEntries.Count == 0
            ? L["Browser.EmptyLibrary"]
            : L["Browser.EmptyFilter"];

        UpdateFilterBrushes();
    }

    public void NotifyUserActivity() => _onUserActivity();

    public void SetFilter(LibraryBrowserFilter filter)
    {
        _onUserActivity();
        SelectedFilter = filter;
        Refresh(_lastEntries, IsSpotifyEnabled);
    }

    [RelayCommand]
    private void SelectAllFilter() => SetFilter(LibraryBrowserFilter.All);

    [RelayCommand]
    private void SelectAlbumFilter() => SetFilter(LibraryBrowserFilter.Album);

    [RelayCommand]
    private void SelectAudiobookFilter() => SetFilter(LibraryBrowserFilter.Audiobook);

    [RelayCommand]
    private void SelectRadioFilter() => SetFilter(LibraryBrowserFilter.Radio);

    [RelayCommand]
    private void SelectSpotifyFilter() => SetFilter(LibraryBrowserFilter.Spotify);

    [RelayCommand]
    private void SelectItem(LibraryBrowserItemViewModel? item)
    {
        if (item is null) return;
        _onUserActivity();
        _onItemSelected(item.Album);
    }

    private bool MatchesFilter(Album album) => SelectedFilter switch
    {
        LibraryBrowserFilter.Album => !album.IsRadio && !album.IsSpotify && !album.Audiobook,
        LibraryBrowserFilter.Audiobook => !album.IsRadio && !album.IsSpotify && album.Audiobook,
        LibraryBrowserFilter.Radio => album.IsRadio,
        LibraryBrowserFilter.Spotify => album.IsSpotify,
        _ => true
    };

    private void UpdateFilterBrushes()
    {
        AllFilterBrush = SelectedFilter == LibraryBrowserFilter.All ? ActiveFilterBrush : InactiveFilterBrush;
        AlbumFilterBrush = SelectedFilter == LibraryBrowserFilter.Album ? ActiveFilterBrush : InactiveFilterBrush;
        AudiobookFilterBrush = SelectedFilter == LibraryBrowserFilter.Audiobook ? ActiveFilterBrush : InactiveFilterBrush;
        RadioFilterBrush = SelectedFilter == LibraryBrowserFilter.Radio ? ActiveFilterBrush : InactiveFilterBrush;
        SpotifyFilterBrush = SelectedFilter == LibraryBrowserFilter.Spotify ? ActiveFilterBrush : InactiveFilterBrush;

        AllFilterBorderBrush = SelectedFilter == LibraryBrowserFilter.All ? ActiveFilterBorderBrush : InactiveFilterBorderBrush;
        AlbumFilterBorderBrush = SelectedFilter == LibraryBrowserFilter.Album ? ActiveFilterBorderBrush : InactiveFilterBorderBrush;
        AudiobookFilterBorderBrush = SelectedFilter == LibraryBrowserFilter.Audiobook ? ActiveFilterBorderBrush : InactiveFilterBorderBrush;
        RadioFilterBorderBrush = SelectedFilter == LibraryBrowserFilter.Radio ? ActiveFilterBorderBrush : InactiveFilterBorderBrush;
        SpotifyFilterBorderBrush = SelectedFilter == LibraryBrowserFilter.Spotify ? ActiveFilterBorderBrush : InactiveFilterBorderBrush;
    }

    private Bitmap? GetOrLoadCover(string? coverPath)
    {
        if (string.IsNullOrWhiteSpace(coverPath) || !File.Exists(coverPath))
            return null;

        if (_coverCache.TryGetValue(coverPath, out var cached))
            return cached;

        try
        {
            using var stream = File.OpenRead(coverPath);
            var bmp = Bitmap.DecodeToWidth(stream, 180);
            _coverCache[coverPath] = bmp;
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static string BuildSignature(IReadOnlyList<Album> entries)
        => string.Join('|', entries
            .OrderBy(a => a.Path, StringComparer.Ordinal)
            .Select(a => $"{a.Path}:{a.Titel}:{a.Interpret}:{a.MediaType}:{a.Audiobook}:{a.Cover}"));

    public void Dispose()
    {
        L.LocaleChanged -= OnLocaleChanged;
        foreach (var bmp in _coverCache.Values)
            bmp.Dispose();
        _coverCache.Clear();
    }
}
