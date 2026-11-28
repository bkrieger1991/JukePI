using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JukePI.DesktopImporter.Core.Services;

namespace JukePI.DesktopImporter.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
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

    public string FfmpegStatusText { get; }
    public bool HasFfmpeg { get; }
    public string YtdlpStatusText { get; }
    public bool HasYtdlp { get; }

    public bool IsDiscoveryActive => ActivePage == "discovery";
    public bool IsDetailActive => ActivePage == "detail";
    public bool IsQueueActive => ActivePage == "queue";

    public MainViewModel(
        CloudConnectionViewModel connection,
        DiscoveryViewModel discovery,
        AlbumDetailViewModel detail,
        QueueViewModel queue)
    {
        Connection = connection;
        Discovery = discovery;
        Detail = detail;
        Queue = queue;

        var bins = BinaryLocator.ProbeAll();
        HasFfmpeg = bins.HasFfmpeg;
        HasYtdlp = bins.HasYtdlp;
        FfmpegStatusText = bins.HasFfmpeg ? "FFmpeg bereit" : "FFmpeg fehlt";
        YtdlpStatusText = bins.HasYtdlp ? "yt-dlp bereit" : "yt-dlp fehlt";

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
