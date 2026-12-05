using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JukePI.DesktopImporter.Core.Localization;
using JukePI.DesktopImporter.Core.Services;

namespace JukePI.DesktopImporter.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    public ImporterTranslationSource L { get; }
    public CloudConnectionViewModel Connection { get; }
    public DiscoveryViewModel Discovery { get; }
    public AlbumDetailViewModel Detail { get; }
    public QueueViewModel Queue { get; }

    [ObservableProperty]
    private string _activePage = "discovery"; // discovery | detail | queue

    [ObservableProperty]
    private string _toastMessage = string.Empty;

    [ObservableProperty]
    private string _toastSeverity = "info"; // info | success | warning | error

    [ObservableProperty]
    private bool _hasToast;

    public bool HasFfmpeg { get; }
    public bool HasYtdlp { get; }
    public string FfmpegStatusText => HasFfmpeg ? L["App.FfmpegReady"] : L["App.FfmpegMissing"];
    public string YtdlpStatusText => HasYtdlp ? L["App.YtdlpReady"] : L["App.YtdlpMissing"];

    public bool IsDiscoveryActive => ActivePage == "discovery";
    public bool IsDetailActive => ActivePage == "detail";
    public bool IsQueueActive => ActivePage == "queue";

    public MainViewModel(
        ImporterTranslationSource localizer,
        CloudConnectionViewModel connection,
        DiscoveryViewModel discovery,
        AlbumDetailViewModel detail,
        QueueViewModel queue)
    {
        L = localizer;
        Connection = connection;
        Discovery = discovery;
        Detail = detail;
        Queue = queue;

        var bins = BinaryLocator.ProbeAll();
        HasFfmpeg = bins.HasFfmpeg;
        HasYtdlp = bins.HasYtdlp;

        L.LanguageChanged += () =>
        {
            OnPropertyChanged(nameof(FfmpegStatusText));
            OnPropertyChanged(nameof(YtdlpStatusText));
        };

        Connection.ToastRequested += ShowToast;
        Discovery.ToastRequested += ShowToast;
        Detail.ToastRequested += ShowToast;
        Queue.ToastRequested += ShowToast;

        Discovery.AlbumOpened += album =>
        {
            Detail.LoadDetail(album);
            ActivePage = "detail";
        };

        Detail.BackRequested += () => ActivePage = "discovery";
        Detail.ImportCompleted += () =>
        {
            Queue.RefreshList();
            ActivePage = "discovery";
        };

        Queue.BackRequested += () => ActivePage = "discovery";
    }

    partial void OnActivePageChanged(string value)
    {
        OnPropertyChanged(nameof(IsDiscoveryActive));
        OnPropertyChanged(nameof(IsDetailActive));
        OnPropertyChanged(nameof(IsQueueActive));
    }

    public async Task InitializeAsync()
    {
        await Connection.InitializeAsync();
        Queue.RefreshList();
    }

    [RelayCommand]
    private void SwitchLanguage(string? languageCode)
    {
        if (!string.IsNullOrWhiteSpace(languageCode))
        {
            L.SetExplicitLanguage(languageCode);
        }
    }

    [RelayCommand]
    private void OpenQueue()
    {
        Queue.RefreshList();
        ActivePage = ActivePage == "queue" ? "discovery" : "queue";
    }

    [RelayCommand]
    private void DismissToast()
    {
        HasToast = false;
        ToastMessage = string.Empty;
    }

    public void ShowToast(string severity, string message)
    {
        ToastSeverity = severity;
        ToastMessage = message;
        HasToast = !string.IsNullOrWhiteSpace(message);
    }
}
