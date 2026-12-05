using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JukePI.Pi.Core;

namespace JukePI.Pi.UI.ViewModels;

public sealed partial class SimulatedCardViewModel : ObservableObject
{
    public int Index { get; init; }
    public string HotkeyLabel => Index <= 9 ? $"[{Index}]" : string.Empty;
    public string TagId { get; init; } = string.Empty;
    public string Titel { get; init; } = string.Empty;
    public string Interpret { get; init; } = string.Empty;
    public string TypeBadge { get; init; } = "Album";
    public bool IsAssigned => !string.IsNullOrWhiteSpace(TagId);

    [ObservableProperty] private bool _isPlaced;

    public IBrush CardBackground => IsPlaced
        ? new SolidColorBrush(Color.FromArgb(230, 22, 56, 86))
        : new SolidColorBrush(Color.FromRgb(26, 32, 44));

    public IBrush CardBorder => IsPlaced
        ? new SolidColorBrush(Color.FromRgb(0, 210, 210))
        : new SolidColorBrush(Color.FromRgb(48, 58, 78));

    partial void OnIsPlacedChanged(bool value)
    {
        OnPropertyChanged(nameof(CardBackground));
        OnPropertyChanged(nameof(CardBorder));
    }
}

public sealed partial class RfidSimulatorViewModel : ObservableObject, IDisposable
{
    private readonly LibraryScanner _libraryScanner;
    private readonly StateMachine _stateMachine;
    private readonly RfidService _rfidService;
    private readonly SimulatedRfidReader? _simulatedReader;
    private readonly IPlaybackBackend _playbackBackend;
    private readonly DispatcherTimer? _statusTimer;

    public PiTranslationSource L { get; }
    public ObservableCollection<SimulatedCardViewModel> Cards { get; } = [];

    [ObservableProperty] private string _customTagId = string.Empty;
    [ObservableProperty] private string _activeTagDisplay = string.Empty;
    [ObservableProperty] private IBrush _activeTagBrush = new SolidColorBrush(Color.FromRgb(155, 168, 192));
    [ObservableProperty] private string _readerStatusText = string.Empty;
    [ObservableProperty] private string _musicDirPath = string.Empty;
    [ObservableProperty] private string _musicDirDisplay = string.Empty;
    [ObservableProperty] private bool _hasNoAssignedCards;
    [ObservableProperty] private bool _useInstantMode;

    public RfidSimulatorViewModel(
        LibraryScanner libraryScanner,
        StateMachine stateMachine,
        RfidService rfidService,
        SimulatedRfidReader? simulatedReader,
        IPlaybackBackend playbackBackend,
        bool startTimer = true)
    {
        _libraryScanner = libraryScanner;
        _stateMachine = stateMachine;
        _rfidService = rfidService;
        _simulatedReader = simulatedReader;
        _playbackBackend = playbackBackend;
        L = stateMachine.Translations;
        MusicDirPath = libraryScanner.MusicDir;
        MusicDirDisplay = L.Format("Simulator.MusicDirLabel", MusicDirPath);

        L.LocaleChanged += OnLocaleChanged;

        ReloadCards();
        RefreshStatus();

        if (startTimer)
        {
            _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _statusTimer.Tick += (_, _) => RefreshStatus();
            _statusTimer.Start();
        }
    }

    private void OnLocaleChanged()
    {
        MusicDirDisplay = L.Format("Simulator.MusicDirLabel", MusicDirPath);
        ReloadCards();
    }

    public void ReloadCards()
    {
        Cards.Clear();
        var entries = _libraryScanner.GetLibraryEntries()
            .Where(a => a.Assigned)
            .OrderBy(a => a.Titel, StringComparer.Create(L.Culture, ignoreCase: true))
            .ToList();

        for (var i = 0; i < entries.Count; i++)
        {
            var album = entries[i];
            var badge = album.IsRadio
                ? L["Simulator.BadgeWebradio"]
                : (album.Audiobook ? L["Browser.BadgeAudiobook"] : L["Browser.BadgeAlbum"]);

            Cards.Add(new SimulatedCardViewModel
            {
                Index = i + 1,
                TagId = album.TagId,
                Titel = string.IsNullOrWhiteSpace(album.Titel) ? Path.GetFileName(album.Path) : album.Titel,
                Interpret = string.IsNullOrWhiteSpace(album.Interpret) ? L["Common.UnknownArtist"] : album.Interpret,
                TypeBadge = badge
            });
        }

        HasNoAssignedCards = Cards.Count == 0;
        RefreshStatus();
    }

    public void RefreshStatus()
    {
        var currentUid = _simulatedReader?.ActiveUid ?? (_rfidService.TagPresent ? _rfidService.CurrentTagId : null);
        var presentInService = _rfidService.TagPresent && !string.IsNullOrEmpty(_rfidService.CurrentTagId);

        if (!string.IsNullOrEmpty(currentUid))
        {
            ActiveTagDisplay = presentInService
                ? L.Format("Simulator.ActiveTagDetected", currentUid)
                : L.Format("Simulator.ActiveTagReading", currentUid);
            ActiveTagBrush = new SolidColorBrush(Color.FromRgb(0, 230, 140));
        }
        else if (presentInService)
        {
            ActiveTagDisplay = L.Format("Simulator.DebounceRunning", _rfidService.CurrentTagId);
            ActiveTagBrush = new SolidColorBrush(Color.FromRgb(255, 185, 60));
        }
        else
        {
            ActiveTagDisplay = L["Simulator.NoTagPlaced"];
            ActiveTagBrush = new SolidColorBrush(Color.FromRgb(155, 168, 192));
        }

        foreach (var card in Cards)
        {
            card.IsPlaced = !string.IsNullOrEmpty(currentUid) &&
                            string.Equals(card.TagId, currentUid, StringComparison.OrdinalIgnoreCase);
        }

        var backendStatus = _playbackBackend.IsRunning
            ? L.Format("Simulator.BackendActive", _playbackBackend.BackendName)
            : L.Format("Simulator.BackendNotStarted", _playbackBackend.BackendName);
        var readerMode = _simulatedReader is not null && !UseInstantMode
            ? L["Simulator.ReaderModeSimulated"]
            : L["Simulator.ReaderModeDirect"];
        ReaderStatusText = $"{readerMode} • {backendStatus}";
    }

    public bool PlaceCardByOneBasedIndex(int oneBasedIndex)
    {
        if (oneBasedIndex < 1 || oneBasedIndex > Cards.Count)
            return false;
        PlaceCard(Cards[oneBasedIndex - 1].TagId);
        return true;
    }

    [RelayCommand]
    private void PlaceCard(string? tagId)
    {
        if (string.IsNullOrWhiteSpace(tagId))
            return;

        _stateMachine.NotifyUserActivity();
        if (_simulatedReader is not null && !UseInstantMode)
            _simulatedReader.PlaceTag(tagId);
        else
            _rfidService.SimulateTagPlaced(tagId);

        RefreshStatus();
    }

    [RelayCommand]
    private void RemoveTag()
    {
        _stateMachine.NotifyUserActivity();
        if (_simulatedReader is not null && !UseInstantMode)
            _simulatedReader.RemoveTag();
        else
            _rfidService.SimulateTagRemoved();

        RefreshStatus();
    }

    [RelayCommand]
    private void SimulateFlicker()
    {
        if (_simulatedReader is null)
            return;

        _stateMachine.NotifyUserActivity();
        _simulatedReader.SimulateDropout(TimeSpan.FromMilliseconds(500));
        RefreshStatus();
    }

    [RelayCommand]
    private void PlaceCustomTag()
    {
        if (string.IsNullOrWhiteSpace(CustomTagId))
        {
            GenerateUnknownTag();
            return;
        }

        PlaceCard(CustomTagId);
    }

    [RelayCommand]
    private void GenerateUnknownTag()
    {
        CustomTagId = Random.Shared.NextInt64(100_000_000_000L, 999_999_999_999L).ToString();
        PlaceCard(CustomTagId);
    }

    [RelayCommand]
    private void RescanLibrary()
    {
        _libraryScanner.Scan();
        _stateMachine.OnLibraryRescanned();
        ReloadCards();
    }

    [RelayCommand]
    private void TriggerSampleAnnouncement()
    {
        try
        {
            var chime = _stateMachine.AnnouncementManager.EnsureChimeFile();
            _stateMachine.TriggerAnnouncement(
                text: L["Simulator.SampleAnnouncementText"],
                icon: "🍽️",
                audioFiles: [chime]);
        }
        catch
        {
            // Ignore if disabled in config
        }
    }

    [RelayCommand]
    private void TriggerSampleAlarm()
    {
        try
        {
            var alarms = _stateMachine.AlarmManager.ListAlarms();
            var target = alarms.FirstOrDefault();
            if (target is null)
            {
                var updated = _stateMachine.AlarmManager.ReplaceAlarms(
                [
                    new AlarmEntry
                    {
                        Id = "dev-test-alarm",
                        Label = L["Simulator.SampleAlarmLabel"],
                        Enabled = false,
                        Time = "07:00",
                        TargetVolume = 45,
                        FadeInSeconds = 10,
                        SnoozeMinutes = 5,
                        MaxSnoozeCount = 3
                    }
                ]);
                target = updated.FirstOrDefault();
            }

            if (target is not null)
                _stateMachine.TriggerAlarmTest(target.Id);
        }
        catch
        {
            // Ignore alarm setup failures in dev simulation
        }
    }

    public void Dispose()
    {
        L.LocaleChanged -= OnLocaleChanged;
        _statusTimer?.Stop();
    }
}
