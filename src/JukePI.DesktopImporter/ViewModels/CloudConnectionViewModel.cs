using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JukePI.DesktopImporter.Core.Localization;
using JukePI.DesktopImporter.Core.Models;
using JukePI.DesktopImporter.Core.Services;
using JukePI.Shared.Dtos;
using JukePI.Shared.Utils;

namespace JukePI.DesktopImporter.ViewModels;

public sealed partial class CloudDeviceTargetViewModel : ObservableObject
{
    public ImporterTranslationSource L { get; }
    public Guid DeviceId { get; }
    public string DeviceName { get; }
    public bool IsOnline { get; }
    public string SoftwareVersion { get; }

    [ObservableProperty]
    private string? _lastUnknownTag;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private string _tagId = string.Empty;

    [ObservableProperty]
    private bool _forceReassignTag;

    public bool HasUnknownTag => !string.IsNullOrWhiteSpace(LastUnknownTag);
    public string StatusBadge => IsOnline ? L["Connection.Online"] : L["Connection.Offline"];

    public CloudDeviceTargetViewModel(CloudDeviceDto dto, bool preselect, ImporterTranslationSource localizer)
    {
        L = localizer;
        DeviceId = dto.Id;
        DeviceName = dto.Name;
        IsOnline = dto.IsOnline;
        SoftwareVersion = dto.SoftwareVersion;
        _lastUnknownTag = dto.LastUnknownTag;
        _isSelected = preselect;

        L.LanguageChanged += () => OnPropertyChanged(nameof(StatusBadge));
    }

    partial void OnLastUnknownTagChanged(string? value)
    {
        OnPropertyChanged(nameof(HasUnknownTag));
    }

    [RelayCommand]
    private void ApplyLastUnknownTag()
    {
        if (!string.IsNullOrWhiteSpace(LastUnknownTag))
        {
            TagId = LastUnknownTag;
            IsSelected = true;
        }
    }
}

public sealed partial class CloudConnectionViewModel : ObservableObject
{
    private readonly ISecretStore _secretStore;
    private readonly ICloudTransportClient _cloudTransport;

    public ImporterTranslationSource L { get; }

    public event Action<string, string>? ToastRequested;

    [ObservableProperty]
    private string _serverUrl = string.Empty;

    [ObservableProperty]
    private string _importerToken = string.Empty;

    [ObservableProperty]
    private bool _isConnected;

    [ObservableProperty]
    private bool _isConnecting;

    [ObservableProperty]
    private string _householdName = string.Empty;

    [ObservableProperty]
    private string _tokenName = string.Empty;

    [ObservableProperty]
    private string _connectionError = string.Empty;

    [ObservableProperty]
    private long _quotaUsedBytes;

    [ObservableProperty]
    private long _quotaReservedBytes;

    [ObservableProperty]
    private long _quotaTotalBytes = 5L * 1024 * 1024 * 1024;

    [ObservableProperty]
    private long _quotaAvailableBytes = 5L * 1024 * 1024 * 1024;

    [ObservableProperty]
    private double _quotaUsedPercent;

    public ObservableCollection<CloudDeviceTargetViewModel> Devices { get; } = new();

    public string QuotaSummaryText => IsConnected
        ? L.Format("Connection.QuotaConnected",
            ByteSizeFormatter.FormatBytes(QuotaUsedBytes + QuotaReservedBytes),
            ByteSizeFormatter.FormatBytes(QuotaTotalBytes),
            ByteSizeFormatter.FormatBytes(QuotaAvailableBytes))
        : L["Connection.QuotaDisconnected"];

    public string DevicesSummaryText
    {
        get
        {
            if (!IsConnected) return L["Connection.DevicesNonePaired"];
            if (Devices.Count == 0) return L["Connection.DevicesZeroBoxes"];
            var online = Devices.Count(d => d.IsOnline);
            return Devices.Count == 1
                ? L.Format("Connection.DevicesSingleBox", Devices[0].DeviceName, online == 1 ? L["Connection.OnlineLower"] : L["Connection.OfflineLower"])
                : L.Format("Connection.DevicesMultiBoxes", Devices.Count, online);
        }
    }

    public CloudConnectionViewModel(
        ISecretStore secretStore,
        ICloudTransportClient cloudTransport,
        ImporterTranslationSource localizer)
    {
        _secretStore = secretStore;
        _cloudTransport = cloudTransport;
        L = localizer;
        _householdName = L["Connection.NotConnected"];

        L.LanguageChanged += () =>
        {
            if (!IsConnected)
            {
                HouseholdName = L["Connection.NotConnected"];
            }
            NotifySummaries();
        };

        var saved = _secretStore.Load();
        _serverUrl = saved.ServerUrl;
        _importerToken = saved.ImporterToken;
        if (!string.IsNullOrWhiteSpace(_serverUrl) && !string.IsNullOrWhiteSpace(_importerToken))
        {
            _cloudTransport.Configure(_serverUrl, _importerToken);
        }
    }

    public async Task InitializeAsync()
    {
        if (!string.IsNullOrWhiteSpace(ServerUrl) && !string.IsNullOrWhiteSpace(ImporterToken))
        {
            await ConnectAndRefreshAsync(silent: true);
        }
    }

    public async Task<bool> SaveAndConnectAsync(string serverUrl, string token)
    {
        ServerUrl = CloudTransportClient.NormalizeServerUrl(serverUrl);
        ImporterToken = (token ?? string.Empty).Trim();

        if (string.IsNullOrWhiteSpace(ServerUrl) || string.IsNullOrWhiteSpace(ImporterToken))
        {
            ConnectionError = L["Connection.MissingUrlOrToken"];
            return false;
        }

        _cloudTransport.Configure(ServerUrl, ImporterToken);
        var ok = await ConnectAndRefreshAsync(silent: false);
        if (ok)
        {
            _secretStore.Save(new ImporterConnectionSettings
            {
                ServerUrl = ServerUrl,
                ImporterToken = ImporterToken
            });
            ToastRequested?.Invoke("success", L.Format("Connection.PairedSuccessToast", HouseholdName));
        }
        return ok;
    }

    public void Disconnect()
    {
        _secretStore.Clear();
        ServerUrl = string.Empty;
        ImporterToken = string.Empty;
        _cloudTransport.Configure(string.Empty, string.Empty);
        IsConnected = false;
        HouseholdName = L["Connection.NotConnected"];
        TokenName = string.Empty;
        ConnectionError = string.Empty;
        Devices.Clear();
        NotifySummaries();
        ToastRequested?.Invoke("info", L["Connection.DisconnectedToast"]);
    }

    [RelayCommand]
    public async Task<bool> RefreshAsync() => await ConnectAndRefreshAsync(silent: false);

    public async Task<bool> ConnectAndRefreshAsync(bool silent)
    {
        if (string.IsNullOrWhiteSpace(ServerUrl) || string.IsNullOrWhiteSpace(ImporterToken))
        {
            IsConnected = false;
            NotifySummaries();
            return false;
        }

        IsConnecting = true;
        ConnectionError = string.Empty;
        try
        {
            _cloudTransport.Configure(ServerUrl, ImporterToken);
            var me = await _cloudTransport.GetMeAsync();

            L.ApplyHouseholdLocale(me.Language, me.TimeFormat);

            IsConnected = true;
            HouseholdName = me.HouseholdName;
            TokenName = me.TokenName;
            QuotaUsedBytes = me.Quota.UsedBytes;
            QuotaReservedBytes = me.Quota.ReservedBytes;
            QuotaTotalBytes = me.Quota.QuotaBytes;
            QuotaAvailableBytes = me.Quota.AvailableBytes;
            QuotaUsedPercent = me.Quota.UsedPercent;

            // Preserve user's entered NFC tags & selection when refreshing!
            var previousById = Devices.ToDictionary(d => d.DeviceId);
            Devices.Clear();
            var singleBox = me.Devices.Count == 1;
            foreach (var dev in me.Devices)
            {
                if (previousById.TryGetValue(dev.Id, out var prev))
                {
                    var updated = new CloudDeviceTargetViewModel(dev, prev.IsSelected, L)
                    {
                        TagId = prev.TagId,
                        ForceReassignTag = prev.ForceReassignTag
                    };
                    Devices.Add(updated);
                }
                else
                {
                    Devices.Add(new CloudDeviceTargetViewModel(dev, preselect: singleBox, L));
                }
            }

            NotifySummaries();
            return true;
        }
        catch (Exception ex)
        {
            IsConnected = false;
            ConnectionError = ex.Message;
            NotifySummaries();
            if (!silent)
            {
                ToastRequested?.Invoke("error", ex.Message);
            }
            return false;
        }
        finally
        {
            IsConnecting = false;
        }
    }

    public IReadOnlyList<TargetDeviceSelection> BuildSelectedTargets()
    {
        return Devices
            .Where(d => d.IsSelected)
            .Select(d => new TargetDeviceSelection(
                d.DeviceId,
                d.DeviceName,
                string.IsNullOrWhiteSpace(d.TagId) ? null : d.TagId.Trim(),
                d.ForceReassignTag))
            .ToList();
    }

    public void ResetDeviceTagInputs()
    {
        var singleBox = Devices.Count == 1;
        foreach (var d in Devices)
        {
            d.TagId = string.Empty;
            d.ForceReassignTag = false;
            d.IsSelected = singleBox;
        }
    }

    private void NotifySummaries()
    {
        OnPropertyChanged(nameof(QuotaSummaryText));
        OnPropertyChanged(nameof(DevicesSummaryText));
    }
}
