using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JukePI.DesktopImporter.Core.Localization;
using JukePI.DesktopImporter.Core.Models;
using JukePI.DesktopImporter.Core.Services;

namespace JukePI.DesktopImporter.ViewModels;

public sealed partial class QueueViewModel : ObservableObject
{
    private readonly AlbumPackager _packager;
    private readonly ImportOrchestrator _orchestrator;

    public ImporterTranslationSource L { get; }
    public CloudConnectionViewModel Connection { get; }

    public event Action? BackRequested;
    public event Action<string, string>? ToastRequested;

    [ObservableProperty]
    private bool _isUploading;

    [ObservableProperty]
    private double _uploadProgress;

    [ObservableProperty]
    private string _uploadMessage = string.Empty;

    public ObservableCollection<PreparedAlbumEntry> PreparedAlbums { get; } = new();

    public bool HasItems => PreparedAlbums.Count > 0;
    public int Count => PreparedAlbums.Count;

    public QueueViewModel(
        AlbumPackager packager,
        ImportOrchestrator orchestrator,
        CloudConnectionViewModel connection,
        ImporterTranslationSource localizer)
    {
        _packager = packager;
        _orchestrator = orchestrator;
        Connection = connection;
        L = localizer;
        RefreshList();
    }

    public void RefreshList()
    {
        PreparedAlbums.Clear();
        foreach (var item in _packager.ListPreparedAlbums())
        {
            PreparedAlbums.Add(item);
        }
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(Count));
    }

    [RelayCommand]
    private void GoBack()
    {
        if (!IsUploading) BackRequested?.Invoke();
    }

    [RelayCommand]
    private async Task UploadItemAsync(PreparedAlbumEntry? item)
    {
        if (item is null || IsUploading) return;
        if (!Connection.IsConnected)
        {
            ToastRequested?.Invoke("warning", L["Queue.PairFirstWarning"]);
            return;
        }

        IsUploading = true;
        UploadProgress = 0.05;
        UploadMessage = L.Format("Queue.UploadingMessage", item.Title);

        var progress = new Progress<ImportProgressUpdate>(u =>
        {
            UploadProgress = Math.Clamp(u.Progress, 0.0, 1.0);
            UploadMessage = u.Message;
        });

        try
        {
            var result = await _orchestrator.UploadPreparedAlbumAsync(
                item,
                Connection.BuildSelectedTargets(),
                progress);

            if (result.Succeeded)
            {
                ToastRequested?.Invoke("success", result.Message);
                RefreshList();
                await Connection.ConnectAndRefreshAsync(silent: true);
            }
            else
            {
                ToastRequested?.Invoke("error", result.Message);
            }
        }
        finally
        {
            IsUploading = false;
            UploadProgress = 0;
            UploadMessage = string.Empty;
        }
    }

    [RelayCommand]
    private void DeleteItem(PreparedAlbumEntry? item)
    {
        if (item is null || IsUploading) return;
        if (_packager.DeletePreparedAlbum(item.FolderName))
        {
            RefreshList();
            ToastRequested?.Invoke("info", L.Format("Queue.DeletedToast", item.Title));
        }
    }
}
