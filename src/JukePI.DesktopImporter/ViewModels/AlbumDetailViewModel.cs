using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JukePI.DesktopImporter.Core.Localization;
using JukePI.DesktopImporter.Core.Models;
using JukePI.DesktopImporter.Core.Providers;
using JukePI.DesktopImporter.Core.Services;
using Microsoft.Win32;

namespace JukePI.DesktopImporter.ViewModels;

public sealed partial class TrackRowViewModel : ObservableObject
{
    private readonly ImporterTranslationSource _localizer;

    public TrackItem Model { get; }

    [ObservableProperty]
    private int _trackNumber;

    [ObservableProperty]
    private string _title;

    [ObservableProperty]
    private bool _isIncluded;

    [ObservableProperty]
    private string _status = string.Empty; // "" | active | success | error

    [ObservableProperty]
    private string? _errorMessage;

    public bool IsAvailable => Model.IsAvailable;
    public double RowOpacity => IsAvailable ? 1.0 : 0.48;
    public int DurationSeconds => Model.DurationSeconds;
    public string AvailabilityReason => Model.AvailabilityReason;
    public string EffectiveTooltip => !string.IsNullOrWhiteSpace(ErrorMessage)
        ? ErrorMessage!
        : AvailabilityReason;

    public string EffectiveStatusKey => !string.IsNullOrEmpty(Status)
        ? Status
        : (IsAvailable ? string.Empty : "locked");

    public string StatusText => Status switch
    {
        "active" => _localizer["Detail.TrackStatusLoading"],
        "success" => _localizer["Detail.TrackStatusReady"],
        "error" => _localizer["Detail.TrackStatusError"],
        _ => IsAvailable ? "" : _localizer["Detail.TrackStatusLocked"]
    };

    public TrackRowViewModel(TrackItem model, ImporterTranslationSource localizer)
    {
        _localizer = localizer;
        Model = model;
        _trackNumber = model.TrackNumber;
        _title = model.Title;
        _isIncluded = model.IsAvailable;

        _localizer.LanguageChanged += () => OnPropertyChanged(nameof(StatusText));
    }

    partial void OnTitleChanged(string value)
    {
        Model.Title = value;
    }

    partial void OnTrackNumberChanged(int value)
    {
        Model.TrackNumber = value;
    }

    partial void OnStatusChanged(string value)
    {
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(EffectiveStatusKey));
    }

    partial void OnErrorMessageChanged(string? value)
    {
        OnPropertyChanged(nameof(EffectiveTooltip));
    }
}

public sealed record BitrateOption(int Kbps, string Label);

public sealed partial class AlbumDetailViewModel : ObservableObject
{
    private readonly ImportOrchestrator _orchestrator;
    private readonly CoverProcessor _coverProcessor;
    private readonly MediaDiscoveryService _discoveryService;
    private CancellationTokenSource? _importCts;
    private AlbumDetail? _currentDetail;

    public ImporterTranslationSource L { get; }
    public CloudConnectionViewModel Connection { get; }

    public event Action? BackRequested;
    public event Action? ImportCompleted;
    public event Action<string, string>? ToastRequested;

    [ObservableProperty]
    private string _providerBadge = string.Empty;

    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private string _artist = string.Empty;

    [ObservableProperty]
    private bool _audiobook;

    [ObservableProperty]
    private bool _supportsChapterSplit;

    [ObservableProperty]
    private bool _chapterSplitEnabled = true;

    [ObservableProperty]
    private bool _normalizeReplayGain = true;

    [ObservableProperty]
    private BitrateOption _selectedBitrate;

    [ObservableProperty]
    private object? _coverPreviewSource;

    [ObservableProperty]
    private bool _isImporting;

    [ObservableProperty]
    private bool _isLoadingVersion;

    [ObservableProperty]
    private bool _isLookingUpCover;

    [ObservableProperty]
    private double _importProgress;

    [ObservableProperty]
    private string _importProgressMessage = string.Empty;

    [ObservableProperty]
    private bool _hasFailedTracks;

    public ObservableCollection<BitrateOption> BitrateOptions { get; } = new();

    public ObservableCollection<TrackRowViewModel> Tracks { get; } = new();
    public ObservableCollection<AlbumSearchResult> OtherVersions { get; } = new();

    public int SelectedTrackCount => Tracks.Count(t => t.IsAvailable && t.IsIncluded);
    public int AvailableTrackCount => Tracks.Count(t => t.IsAvailable);
    public int UnavailableTrackCount => Tracks.Count(t => !t.IsAvailable);
    public bool HasUnavailableTracks => UnavailableTrackCount > 0;
    public bool HasOtherVersions => OtherVersions.Count > 0;

    public string UnavailableTracksWarningText
    {
        get
        {
            if (UnavailableTrackCount <= 0) return string.Empty;
            var baseMsg = L.Format("Detail.UnavailableWarningBase", UnavailableTrackCount, Tracks.Count, AvailableTrackCount);
            return HasOtherVersions
                ? $"{baseMsg} {L["Detail.UnavailableWarningTip"]}"
                : baseMsg;
        }
    }

    public AlbumDetailViewModel(
        ImportOrchestrator orchestrator,
        CoverProcessor coverProcessor,
        MediaDiscoveryService discoveryService,
        CloudConnectionViewModel connection,
        ImporterTranslationSource localizer)
    {
        _orchestrator = orchestrator;
        _coverProcessor = coverProcessor;
        _discoveryService = discoveryService;
        Connection = connection;
        L = localizer;

        RebuildBitrateOptions();
        _selectedBitrate = BitrateOptions[0];

        L.LanguageChanged += () =>
        {
            RebuildBitrateOptions();
            OnPropertyChanged(nameof(UnavailableTracksWarningText));
        };
    }

    private void RebuildBitrateOptions()
    {
        var currentKbps = SelectedBitrate?.Kbps ?? 192;
        BitrateOptions.Clear();
        BitrateOptions.Add(new(192, L["Detail.Bitrate192"]));
        BitrateOptions.Add(new(128, L["Detail.Bitrate128"]));
        BitrateOptions.Add(new(256, L["Detail.Bitrate256"]));
        SelectedBitrate = BitrateOptions.FirstOrDefault(x => x.Kbps == currentKbps) ?? BitrateOptions[0];
    }

    public void LoadDetail(AlbumDetail detail)
    {
        _currentDetail = detail;
        ProviderBadge = detail.ProviderId.ToUpperInvariant();
        Title = detail.Title;
        Artist = detail.Artist;
        Audiobook = detail.AudiobookDefault;
        SupportsChapterSplit = detail.SupportsChapterSplit;
        ChapterSplitEnabled = detail.ChapterSplitEnabled;
        NormalizeReplayGain = true;
        SelectedBitrate = detail.AudiobookDefault ? BitrateOptions[1] : BitrateOptions[0];
        CoverPreviewSource = detail.CustomCoverBytes is { Length: > 0 }
            ? detail.CustomCoverBytes
            : detail.CoverUrl;

        OtherVersions.Clear();
        foreach (var alt in detail.OtherVersions)
        {
            OtherVersions.Add(alt);
        }

        Tracks.Clear();
        foreach (var trk in detail.Tracks)
        {
            var row = new TrackRowViewModel(trk, L);
            row.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(TrackRowViewModel.IsIncluded))
                {
                    OnPropertyChanged(nameof(SelectedTrackCount));
                }
            };
            Tracks.Add(row);
        }

        ImportProgress = 0;
        ImportProgressMessage = string.Empty;
        HasFailedTracks = false;
        Connection.ResetDeviceTagInputs();
        OnPropertyChanged(nameof(SelectedTrackCount));
        OnPropertyChanged(nameof(AvailableTrackCount));
        OnPropertyChanged(nameof(UnavailableTrackCount));
        OnPropertyChanged(nameof(HasUnavailableTracks));
        OnPropertyChanged(nameof(HasOtherVersions));
        OnPropertyChanged(nameof(UnavailableTracksWarningText));
    }

    [RelayCommand]
    private async Task OpenOtherVersionAsync(AlbumSearchResult? version)
    {
        if (version is null || IsImporting || IsLoadingVersion) return;
        IsLoadingVersion = true;
        try
        {
            var loaded = await _discoveryService.GetAlbumDetailAsync(version.ProviderId, version.ItemId);
            if (string.IsNullOrWhiteSpace(loaded.CoverUrl) && !string.IsNullOrWhiteSpace(version.CoverUrl))
            {
                loaded.CoverUrl = version.CoverUrl;
            }
            LoadDetail(loaded);
            ToastRequested?.Invoke("info", L.Format("Detail.OtherVersionLoadedToast", loaded.Title, AvailableTrackCount, Tracks.Count));
        }
        catch (Exception ex)
        {
            ToastRequested?.Invoke("error", L.Format("Detail.OtherVersionFailedToast", ex.Message));
        }
        finally
        {
            IsLoadingVersion = false;
        }
    }

    partial void OnAudiobookChanged(bool value)
    {
        SelectedBitrate = value ? BitrateOptions[1] : BitrateOptions[0];
    }

    [RelayCommand]
    private void GoBack()
    {
        if (IsImporting) return;
        BackRequested?.Invoke();
    }

    [RelayCommand]
    private void SelectAllTracks()
    {
        foreach (var t in Tracks.Where(t => t.IsAvailable)) t.IsIncluded = true;
        OnPropertyChanged(nameof(SelectedTrackCount));
    }

    [RelayCommand]
    private void DeselectAllTracks()
    {
        foreach (var t in Tracks) t.IsIncluded = false;
        OnPropertyChanged(nameof(SelectedTrackCount));
    }

    [RelayCommand]
    private void MoveTrackUp(TrackRowViewModel? row) => MoveTrack(row, -1);

    [RelayCommand]
    private void MoveTrackDown(TrackRowViewModel? row) => MoveTrack(row, +1);

    private void MoveTrack(TrackRowViewModel? row, int delta)
    {
        if (row is null || IsImporting) return;
        var index = Tracks.IndexOf(row);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= Tracks.Count) return;

        Tracks.Move(index, target);
        RenumberTracks();
    }

    private void RenumberTracks()
    {
        for (var i = 0; i < Tracks.Count; i++)
        {
            Tracks[i].TrackNumber = i + 1;
        }
    }

    [RelayCommand]
    private void PickCoverImage()
    {
        if (_currentDetail is null || IsImporting) return;
        var dialog = new OpenFileDialog
        {
            Title = L["Detail.PickCoverDialogTitle"],
            Filter = L["Detail.PickCoverDialogFilter"]
        };

        if (dialog.ShowDialog() == true)
        {
            try
            {
                var raw = File.ReadAllBytes(dialog.FileName);
                var normalized = CoverProcessor.ProcessToSquareJpeg(raw);
                _currentDetail.CustomCoverBytes = normalized;
                CoverPreviewSource = normalized;
                ToastRequested?.Invoke("success", L["Detail.CoverPickedToast"]);
            }
            catch (Exception ex)
            {
                ToastRequested?.Invoke("error", L.Format("Detail.CoverPickFailedToast", ex.Message));
            }
        }
    }

    [RelayCommand]
    private async Task LookupCoverOnlineAsync()
    {
        if (_currentDetail is null || IsImporting) return;
        IsLookingUpCover = true;
        try
        {
            var found = await _coverProcessor.LookupCoverOnlineAsync(Title, Artist);
            if (found is { Length: > 0 })
            {
                _currentDetail.CustomCoverBytes = found;
                CoverPreviewSource = found;
                ToastRequested?.Invoke("success", L["Detail.CoverFoundToast"]);
            }
            else
            {
                ToastRequested?.Invoke("warning", L["Detail.CoverNotFoundToast"]);
            }
        }
        catch (Exception ex)
        {
            ToastRequested?.Invoke("error", L.Format("Detail.CoverSearchFailedToast", ex.Message));
        }
        finally
        {
            IsLookingUpCover = false;
        }
    }

    [RelayCommand]
    private async Task RefreshDevicesAsync()
    {
        var ok = await Connection.RefreshAsync();
        if (ok)
        {
            ToastRequested?.Invoke("info", L["Detail.DevicesRefreshedToast"]);
        }
    }

    [RelayCommand]
    private Task UploadToCloudAsync() => RunImportAsync(uploadToCloud: true, retryFailedOnly: false);

    [RelayCommand]
    private Task PrepareLocallyAsync() => RunImportAsync(uploadToCloud: false, retryFailedOnly: false);

    [RelayCommand]
    private Task RetryFailedTracksAsync() => RunImportAsync(uploadToCloud: Connection.IsConnected, retryFailedOnly: true);

    [RelayCommand]
    private void CancelImport()
    {
        _importCts?.Cancel();
    }

    private async Task RunImportAsync(bool uploadToCloud, bool retryFailedOnly)
    {
        if (_currentDetail is null || IsImporting) return;

        if (uploadToCloud && !Connection.IsConnected)
        {
            ToastRequested?.Invoke("warning", L["Detail.PairFirstWarning"]);
            return;
        }

        var workingTracks = Tracks.Select(row => new TrackItem
        {
            TrackNumber = row.TrackNumber,
            Title = row.Title,
            Artist = row.Model.Artist,
            DurationSeconds = row.Model.DurationSeconds,
            DownloadRef = row.Model.DownloadRef,
            IsAvailable = retryFailedOnly
                ? row.Status == "error"
                : row.IsAvailable && row.IsIncluded,
            AvailabilityReason = row.Model.AvailabilityReason,
            ChapterStartSec = row.Model.ChapterStartSec,
            ChapterEndSec = row.Model.ChapterEndSec,
            MimeHint = row.Model.MimeHint
        }).ToList();

        if (!workingTracks.Any(t => t.IsAvailable))
        {
            ToastRequested?.Invoke("warning", retryFailedOnly
                ? L["Detail.NoFailedTracksWarning"]
                : L["Detail.NoTracksSelectedWarning"]);
            return;
        }

        foreach (var row in Tracks)
        {
            if (!retryFailedOnly || row.Status == "error")
            {
                row.Status = string.Empty;
                row.ErrorMessage = null;
            }
        }

        HasFailedTracks = false;
        IsImporting = true;
        ImportProgress = 0.02;
        ImportProgressMessage = L["Detail.StartingImport"];
        _importCts = new CancellationTokenSource();

        var detailCopy = new AlbumDetail
        {
            ProviderId = _currentDetail.ProviderId,
            ItemId = _currentDetail.ItemId,
            SourceUrl = _currentDetail.SourceUrl,
            Title = Title.Trim(),
            Artist = Artist.Trim(),
            ItemType = _currentDetail.ItemType,
            Year = _currentDetail.Year,
            CoverUrl = _currentDetail.CoverUrl,
            CustomCoverBytes = _currentDetail.CustomCoverBytes,
            Tracks = workingTracks,
            AudiobookDefault = Audiobook,
            SupportsChapterSplit = SupportsChapterSplit,
            ChapterSplitEnabled = ChapterSplitEnabled,
            MasterSourceRef = _currentDetail.MasterSourceRef
        };

        var progress = new Progress<ImportProgressUpdate>(u =>
        {
            ImportProgress = Math.Clamp(u.Progress, 0.0, 1.0);
            ImportProgressMessage = u.Message;

            if (u.TrackNumber.HasValue && !string.IsNullOrEmpty(u.TrackStatus))
            {
                var row = Tracks.FirstOrDefault(r => r.TrackNumber == u.TrackNumber.Value);
                if (row is not null)
                {
                    row.Status = u.TrackStatus;
                    row.ErrorMessage = u.TrackError;
                }
                HasFailedTracks = Tracks.Any(r => r.Status == "error");
            }
        });

        try
        {
            var req = new ImportAlbumRequest(
                Detail: detailCopy,
                Title: Title.Trim(),
                Artist: Artist.Trim(),
                Audiobook: Audiobook,
                ChapterSplitEnabled: ChapterSplitEnabled,
                NormalizeReplayGain: NormalizeReplayGain,
                TargetBitrateKbps: SelectedBitrate.Kbps,
                UploadToCloud: uploadToCloud,
                TargetDevices: Connection.BuildSelectedTargets());

            var result = await _orchestrator.ImportAlbumAsync(req, progress, _importCts.Token);
            if (result.Succeeded)
            {
                var extra = result.Warnings.Count > 0
                    ? L.Format("Detail.WarningSuffix", string.Join(" ", result.Warnings))
                    : string.Empty;
                ToastRequested?.Invoke(
                    result.Warnings.Count > 0 ? "warning" : "success",
                    result.Message + extra);

                if (uploadToCloud)
                {
                    await Connection.ConnectAndRefreshAsync(silent: true);
                }
                ImportCompleted?.Invoke();
            }
            else
            {
                ToastRequested?.Invoke("error", result.Message);
            }
        }
        finally
        {
            IsImporting = false;
            _importCts.Dispose();
            _importCts = null;
        }
    }
}
