using System.Collections.Concurrent;

namespace JoniBox.Cloud.Web.Realtime;

public abstract record DeviceRealtimeEvent(Guid HouseholdId, Guid DeviceId, DateTimeOffset OccurredAt);

public sealed record DevicePresenceChangedEvent(
    Guid HouseholdId,
    Guid DeviceId,
    bool IsOnline,
    DateTimeOffset OccurredAt) : DeviceRealtimeEvent(HouseholdId, DeviceId, OccurredAt);

public sealed record DevicePairedEvent(
    Guid HouseholdId,
    Guid DeviceId,
    string DeviceName,
    DateTimeOffset OccurredAt) : DeviceRealtimeEvent(HouseholdId, DeviceId, OccurredAt);

public sealed record DeviceUnpairedEvent(
    Guid HouseholdId,
    Guid DeviceId,
    DateTimeOffset OccurredAt) : DeviceRealtimeEvent(HouseholdId, DeviceId, OccurredAt);

public sealed record DeviceStatusUpdatedEvent(
    Guid HouseholdId,
    Guid DeviceId,
    string StatusJson,
    DateTimeOffset OccurredAt) : DeviceRealtimeEvent(HouseholdId, DeviceId, OccurredAt);

public sealed record UnknownTagScannedEvent(
    Guid HouseholdId,
    Guid DeviceId,
    string TagId,
    DateTimeOffset OccurredAt) : DeviceRealtimeEvent(HouseholdId, DeviceId, OccurredAt);

public sealed record DeviceTelemetryUpdatedEvent(
    Guid HouseholdId,
    Guid DeviceId,
    DateTimeOffset OccurredAt) : DeviceRealtimeEvent(HouseholdId, DeviceId, OccurredAt);

public sealed record DeviceAlarmsUpdatedEvent(
    Guid HouseholdId,
    Guid DeviceId,
    DateTimeOffset OccurredAt) : DeviceRealtimeEvent(HouseholdId, DeviceId, OccurredAt);

public sealed record DeviceConfigUpdatedEvent(
    Guid HouseholdId,
    Guid DeviceId,
    int ConfigVersion,
    DateTimeOffset OccurredAt) : DeviceRealtimeEvent(HouseholdId, DeviceId, OccurredAt);

public sealed record DeviceStatisticsUpdatedEvent(
    Guid HouseholdId,
    Guid DeviceId,
    DateTimeOffset OccurredAt) : DeviceRealtimeEvent(HouseholdId, DeviceId, OccurredAt);

public sealed record SyncJobUpdatedEvent(
    Guid HouseholdId,
    Guid DeviceId,
    Guid JobId,
    JoniBox.Cloud.Web.Data.Entities.SyncJobStatus Status,
    DateTimeOffset OccurredAt) : DeviceRealtimeEvent(HouseholdId, DeviceId, OccurredAt);

public sealed record DeviceSyncProgressEvent(
    Guid HouseholdId,
    Guid DeviceId,
    Guid JobId,
    Guid? AlbumId,
    string Stage,
    string CurrentFile,
    int CompletedFiles,
    int TotalFiles,
    long BytesDownloaded,
    long BytesTotal,
    int Percent,
    DateTimeOffset OccurredAt) : DeviceRealtimeEvent(HouseholdId, DeviceId, OccurredAt);

public sealed record LibraryUpdatedEvent(
    Guid HouseholdId,
    Guid DeviceId,
    Guid? AlbumId,
    DateTimeOffset OccurredAt) : DeviceRealtimeEvent(HouseholdId, DeviceId, OccurredAt);

public sealed record DeviceRenamedEvent(
    Guid HouseholdId,
    Guid DeviceId,
    string NewName,
    DateTimeOffset OccurredAt) : DeviceRealtimeEvent(HouseholdId, DeviceId, OccurredAt);

public sealed record DeviceMascotsUpdatedEvent(
    Guid HouseholdId,
    Guid DeviceId,
    string Slot,
    DateTimeOffset OccurredAt) : DeviceRealtimeEvent(HouseholdId, DeviceId, OccurredAt);

public sealed record DeviceLibraryInventoryUpdatedEvent(
    Guid HouseholdId,
    Guid DeviceId,
    DateTimeOffset OccurredAt) : DeviceRealtimeEvent(HouseholdId, DeviceId, OccurredAt);

public interface IDeviceEventBus
{
    IDisposable Subscribe(Guid householdId, Action<DeviceRealtimeEvent> handler);
    void Publish(DeviceRealtimeEvent realtimeEvent);
}

public sealed class DeviceEventBus : IDeviceEventBus
{
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<Guid, Action<DeviceRealtimeEvent>>> _subscriptions = new();
    private readonly ILogger<DeviceEventBus> _logger;

    public DeviceEventBus(ILogger<DeviceEventBus> logger)
    {
        _logger = logger;
    }

    public IDisposable Subscribe(Guid householdId, Action<DeviceRealtimeEvent> handler)
    {
        var bucket = _subscriptions.GetOrAdd(householdId, _ => new ConcurrentDictionary<Guid, Action<DeviceRealtimeEvent>>());
        var subscriptionId = Guid.NewGuid();
        bucket[subscriptionId] = handler;

        return new Subscription(() =>
        {
            if (_subscriptions.TryGetValue(householdId, out var existing))
            {
                existing.TryRemove(subscriptionId, out _);
                if (existing.IsEmpty)
                {
                    _subscriptions.TryRemove(householdId, out _);
                }
            }
        });
    }

    public void Publish(DeviceRealtimeEvent realtimeEvent)
    {
        if (!_subscriptions.TryGetValue(realtimeEvent.HouseholdId, out var bucket))
        {
            return;
        }

        foreach (var (_, handler) in bucket)
        {
            try
            {
                handler(realtimeEvent);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "DeviceEventBus subscriber threw an exception while handling {EventType}",
                    realtimeEvent.GetType().Name);
            }
        }
    }

    private sealed class Subscription(Action disposeAction) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                disposeAction();
            }
        }
    }
}
