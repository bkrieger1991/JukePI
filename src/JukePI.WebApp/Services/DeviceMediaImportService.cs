using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using JukePI.WebApp.Data;
using JukePI.WebApp.Data.Entities;
using JukePI.WebApp.Media;
using JukePI.WebApp.Options;
using JukePI.WebApp.Realtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using JukePI.Shared.Dtos;
using JukePI.Shared.Json;
using JukePI.Shared.Utils;

namespace JukePI.WebApp.Services;

public sealed class ReportedBoxAlbumDto
{
    [JsonPropertyName("album_id")]
    public string AlbumId { get; set; } = string.Empty;

    [JsonPropertyName("folder")]
    public string Folder { get; set; } = string.Empty;

    [JsonPropertyName("titel")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("interpret")]
    public string Artist { get; set; } = string.Empty;

    [JsonPropertyName("media_type")]
    public string MediaType { get; set; } = "album";

    [JsonPropertyName("audiobook")]
    public bool Audiobook { get; set; }

    [JsonPropertyName("tag_id")]
    public string TagId { get; set; } = string.Empty;

    [JsonPropertyName("track_count")]
    public int TrackCount { get; set; }

    [JsonPropertyName("station_count")]
    public int StationCount { get; set; }

    [JsonPropertyName("has_cover")]
    public bool HasCover { get; set; }

    [JsonPropertyName("total_bytes")]
    public long TotalBytes { get; set; }

    [JsonPropertyName("meta_version")]
    public int MetaVersion { get; set; } = 1;

    [JsonPropertyName("content_version")]
    public int ContentVersion { get; set; } = 1;

    [JsonPropertyName("saved_track_index")]
    public int SavedTrackIndex { get; set; }

    [JsonPropertyName("saved_time_pos")]
    public double SavedTimePos { get; set; }

    public static List<ReportedBoxAlbumDto> ParseList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Trim() == "[]")
        {
            return new List<ReportedBoxAlbumDto>();
        }

        try
        {
            return JsonSerializer.Deserialize<List<ReportedBoxAlbumDto>>(json, DeviceJsonOptions.SnakeCase)
                ?? new List<ReportedBoxAlbumDto>();
        }
        catch (JsonException)
        {
            return new List<ReportedBoxAlbumDto>();
        }
    }
}

public enum BoxImportableItemStatus
{
    Available,
    AlreadyInCloudRelinkable,
    Queued,
    Importing,
    Failed
}

public sealed record BoxImportableItemDto(
    string Folder,
    string ReportedAlbumId,
    Guid? ExistingCloudAlbumId,
    AlbumMediaType MediaType,
    bool Audiobook,
    string Title,
    string Artist,
    string TagId,
    int TrackCount,
    int StationCount,
    bool HasCover,
    long TotalBytes,
    long RequiredCloudBytes,
    BoxImportableItemStatus Status,
    Guid? ActiveJobId,
    int ProgressPercent,
    string? LastError);

public sealed record BoxImportSummaryDto(
    Guid DeviceId,
    string DeviceName,
    bool DeviceIsOnline,
    int TotalLocalCount,
    int AlreadySyncedCount,
    IReadOnlyList<BoxImportableItemDto> ImportableItems,
    int ActiveJobCount,
    QuotaSnapshot Quota);

public sealed record StartBoxImportResult(
    bool Succeeded,
    string Message,
    int QueuedUploadCount = 0,
    int RelinkedCount = 0,
    IReadOnlyList<string>? Warnings = null)
{
    public IReadOnlyList<string> Warnings { get; init; } = Warnings ?? Array.Empty<string>();
}

public sealed record DeviceImportInitRequest(
    [property: JsonPropertyName("job_id")] Guid? JobId,
    [property: JsonPropertyName("folder")] string Folder,
    [property: JsonPropertyName("media_type")] string? MediaType,
    [property: JsonPropertyName("files")] IReadOnlyList<UploadInitFileDescriptor>? Files);

public sealed record DeviceImportInitResult(
    bool Succeeded,
    string Message,
    Guid? SessionId = null,
    int ChunkSizeBytes = MediaPackagerService.DefaultChunkSizeBytes,
    int HttpStatusCode = StatusCodes.Status200OK);

public sealed record DeviceImportCommitRequest(
    [property: JsonPropertyName("job_id")] Guid? JobId,
    [property: JsonPropertyName("folder")] string Folder,
    [property: JsonPropertyName("title")] string? Title,
    [property: JsonPropertyName("artist")] string? Artist,
    [property: JsonPropertyName("media_type")] string? MediaType,
    [property: JsonPropertyName("audiobook")] bool Audiobook = false,
    [property: JsonPropertyName("tag_id")] string? TagId = null,
    [property: JsonPropertyName("import_tag_id")] bool ImportTagId = true,
    [property: JsonPropertyName("saved_track_index")] int SavedTrackIndex = 0,
    [property: JsonPropertyName("saved_time_pos")] double SavedTimePos = 0,
    [property: JsonPropertyName("stream_url")] string? StreamUrl = null,
    [property: JsonPropertyName("stations")] IReadOnlyList<RadioStationDto>? Stations = null,
    [property: JsonPropertyName("tracks")] IReadOnlyList<AlbumTrackDto>? Tracks = null,
    [property: JsonPropertyName("stats")] JsonElement? Stats = null);

public sealed record DeviceImportCommitResult(
    bool Succeeded,
    string Message,
    Guid? AlbumId = null,
    string? FolderSlug = null,
    int MetaVersion = 1,
    int ContentVersion = 1,
    string? TagId = null,
    long TotalBytes = 0,
    IReadOnlyList<string>? Warnings = null,
    int HttpStatusCode = StatusCodes.Status200OK)
{
    public IReadOnlyList<string> Warnings { get; init; } = Warnings ?? Array.Empty<string>();
}

public interface IDeviceMediaImportService
{
    Task<BoxImportSummaryDto?> GetImportableMediaForDeviceAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default);

    Task<StartBoxImportResult> StartImportFromDeviceAsync(
        Guid householdId,
        Guid deviceId,
        IReadOnlyList<string> folders,
        bool importTagIds = true,
        CancellationToken cancellationToken = default);

    Task<bool> CancelPendingImportJobAsync(
        Guid householdId,
        Guid deviceId,
        Guid jobId,
        CancellationToken cancellationToken = default);

    Task<DeviceImportInitResult> InitDeviceImportUploadAsync(
        Guid deviceId,
        Guid householdId,
        DeviceImportInitRequest request,
        CancellationToken cancellationToken = default);

    Task<(bool Succeeded, string Message, int StatusCode)> WriteDeviceImportChunkAsync(
        Guid householdId,
        Guid sessionId,
        int fileIndex,
        int chunkIndex,
        Stream chunkStream,
        CancellationToken cancellationToken = default);

    Task<bool> CancelDeviceImportUploadAsync(
        Guid householdId,
        Guid sessionId,
        CancellationToken cancellationToken = default);

    Task<DeviceImportCommitResult> CommitDeviceImportUploadAsync(
        Guid deviceId,
        Guid householdId,
        Guid sessionId,
        DeviceImportCommitRequest request,
        CancellationToken cancellationToken = default);
}

public sealed partial class DeviceMediaImportService : IDeviceMediaImportService
{
    private const string SessionMetaFileName = "_session.json";
    private const int MaxDeviceImportFiles = 500;

    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".ogg", ".flac", ".wav", ".m4a", ".m4b",
        ".jpg", ".jpeg", ".png", ".webp"
    };

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".ogg", ".flac", ".wav", ".m4a", ".m4b"
    };

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp"
    };

    [GeneratedRegex(@"[<>:""/\\|?*\x00-\x1F]+")]
    private static partial Regex UnsafeFileCharsRegex();

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IQuotaService _quotaService;
    private readonly ISyncQueueService _syncQueue;
    private readonly IMediaPackagerService _mediaPackager;
    private readonly IDeviceEventBus _eventBus;
    private readonly StorageOptions _storageOptions;
    private readonly ILogger<DeviceMediaImportService> _logger;

    public DeviceMediaImportService(
        IDbContextFactory<AppDbContext> dbFactory,
        IQuotaService quotaService,
        ISyncQueueService syncQueue,
        IMediaPackagerService mediaPackager,
        IDeviceEventBus eventBus,
        IOptions<StorageOptions> storageOptions,
        ILogger<DeviceMediaImportService> logger)
    {
        _dbFactory = dbFactory;
        _quotaService = quotaService;
        _syncQueue = syncQueue;
        _mediaPackager = mediaPackager;
        _eventBus = eventBus;
        _storageOptions = storageOptions.Value;
        _logger = logger;
    }

    public async Task<BoxImportSummaryDto?> GetImportableMediaForDeviceAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var device = await db.Devices
            .AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == deviceId && d.HouseholdId == householdId, cancellationToken);

        if (device is null)
        {
            return null;
        }

        var householdAlbumIds = (await db.Albums
            .AsNoTracking()
            .Where(a => a.HouseholdId == householdId)
            .Select(a => a.Id)
            .ToListAsync(cancellationToken))
            .ToHashSet();

        var linkedAlbumIds = (await db.DeviceAlbums
            .AsNoTracking()
            .Where(da => da.DeviceId == deviceId && da.SyncStatus != DeviceAlbumSyncStatus.PendingDelete)
            .Select(da => da.AlbumId)
            .ToListAsync(cancellationToken))
            .ToHashSet();

        var uploadJobs = await db.SyncJobs
            .AsNoTracking()
            .Where(j => j.DeviceId == deviceId && j.JobType == SyncJobType.UploadAlbum)
            .ToListAsync(cancellationToken);

        var jobsByFolder = uploadJobs
            .Select(j => (Job: j, Folder: ExtractFolderFromPayload(j.PayloadJson)))
            .Where(x => !string.IsNullOrWhiteSpace(x.Folder))
            .GroupBy(x => x.Folder!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(x => x.Job.UpdatedAt).ThenByDescending(x => x.Job.CreatedAt).Select(x => x.Job).ToList(),
                StringComparer.OrdinalIgnoreCase);

        var reported = ReportedBoxAlbumDto.ParseList(device.ReportedLibraryJson);
        var importable = new List<BoxImportableItemDto>();
        var alreadySyncedCount = 0;
        var seenFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in reported)
        {
            var folder = (entry.Folder ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(folder) || !seenFolders.Add(folder))
            {
                continue;
            }

            var hasValidGuid = Guid.TryParse(entry.AlbumId, out var parsedAlbumId) && parsedAlbumId != Guid.Empty;
            if (hasValidGuid && linkedAlbumIds.Contains(parsedAlbumId))
            {
                alreadySyncedCount++;
                continue;
            }

            var existsInHousehold = hasValidGuid && householdAlbumIds.Contains(parsedAlbumId);
            var isRadio = string.Equals(entry.MediaType, "radio", StringComparison.OrdinalIgnoreCase);
            var isSpotify = string.Equals(entry.MediaType, "spotify", StringComparison.OrdinalIgnoreCase);
            if (isSpotify)
            {
                // Spotify tiles have no local audio files to upload back from the box.
                continue;
            }
            var mediaType = isRadio ? AlbumMediaType.Radio : AlbumMediaType.Album;
            var audiobook = !isRadio && entry.Audiobook;
            var title = string.IsNullOrWhiteSpace(entry.Title) ? folder : entry.Title.Trim();
            var artist = string.IsNullOrWhiteSpace(entry.Artist)
                ? (isRadio ? "Webradio" : "Unbekannter Künstler")
                : entry.Artist.Trim();
            var tagId = NfcUtils.NormalizeTagId(entry.TagId);
            var totalBytes = Math.Max(0L, entry.TotalBytes);

            var status = existsInHousehold
                ? BoxImportableItemStatus.AlreadyInCloudRelinkable
                : BoxImportableItemStatus.Available;
            Guid? activeJobId = null;
            var progressPercent = 0;
            string? lastError = null;

            if (jobsByFolder.TryGetValue(folder, out var folderJobs) && folderJobs.Count > 0)
            {
                var activeJob = folderJobs.FirstOrDefault(j => j.Status is SyncJobStatus.InProgress or SyncJobStatus.Pending);
                if (activeJob is not null)
                {
                    status = activeJob.Status == SyncJobStatus.InProgress
                        ? BoxImportableItemStatus.Importing
                        : BoxImportableItemStatus.Queued;
                    activeJobId = activeJob.Id;
                    progressPercent = activeJob.ProgressPercent;
                }
                else
                {
                    var latest = folderJobs[0];
                    if (latest.Status == SyncJobStatus.Failed)
                    {
                        status = BoxImportableItemStatus.Failed;
                        lastError = latest.ErrorMessage;
                    }
                }
            }

            importable.Add(new BoxImportableItemDto(
                Folder: folder,
                ReportedAlbumId: entry.AlbumId ?? string.Empty,
                ExistingCloudAlbumId: existsInHousehold ? parsedAlbumId : null,
                MediaType: mediaType,
                Audiobook: audiobook,
                Title: title,
                Artist: artist,
                TagId: tagId,
                TrackCount: isRadio ? 0 : Math.Max(0, entry.TrackCount),
                StationCount: isRadio ? Math.Max(1, entry.StationCount) : 0,
                HasCover: entry.HasCover,
                TotalBytes: totalBytes,
                RequiredCloudBytes: existsInHousehold ? 0L : totalBytes,
                Status: status,
                ActiveJobId: activeJobId,
                ProgressPercent: progressPercent,
                LastError: lastError));
        }

        var orderedImportable = importable
            .OrderBy(i => i.Status switch
            {
                BoxImportableItemStatus.Importing => 0,
                BoxImportableItemStatus.Queued => 1,
                BoxImportableItemStatus.Failed => 2,
                BoxImportableItemStatus.AlreadyInCloudRelinkable => 3,
                _ => 4
            })
            .ThenBy(i => i.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var activeJobCount = orderedImportable.Count(i => i.Status is BoxImportableItemStatus.Queued or BoxImportableItemStatus.Importing);
        var quota = await _quotaService.GetUsageAsync(householdId, cancellationToken);

        return new BoxImportSummaryDto(
            DeviceId: device.Id,
            DeviceName: device.Name,
            DeviceIsOnline: device.IsOnline,
            TotalLocalCount: seenFolders.Count,
            AlreadySyncedCount: alreadySyncedCount,
            ImportableItems: orderedImportable,
            ActiveJobCount: activeJobCount,
            Quota: quota);
    }

    public async Task<StartBoxImportResult> StartImportFromDeviceAsync(
        Guid householdId,
        Guid deviceId,
        IReadOnlyList<string> folders,
        bool importTagIds = true,
        CancellationToken cancellationToken = default)
    {
        if (folders is null || folders.Count == 0)
        {
            return new StartBoxImportResult(false, "Bitte wähle mindestens ein Album, Hörbuch oder Webradio zum Importieren aus.");
        }

        var summary = await GetImportableMediaForDeviceAsync(householdId, deviceId, cancellationToken);
        if (summary is null)
        {
            return new StartBoxImportResult(false, "JukePI nicht gefunden.");
        }

        var requestedSet = folders
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Select(f => f.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var selectedItems = summary.ImportableItems
            .Where(i => requestedSet.Contains(i.Folder) &&
                        i.Status is not BoxImportableItemStatus.Queued and not BoxImportableItemStatus.Importing)
            .ToList();

        if (selectedItems.Count == 0)
        {
            return new StartBoxImportResult(false, "Die ausgewählten Medien werden bereits importiert oder sind schon in der Mediathek.");
        }

        var totalRequiredBytes = selectedItems.Sum(i => i.RequiredCloudBytes);
        if (totalRequiredBytes > summary.Quota.AvailableBytes)
        {
            return new StartBoxImportResult(
                false,
                $"Speicherlimit überschritten: Die Auswahl benötigt ca. {QuotaService.FormatBytes(totalRequiredBytes)}, aber es sind nur noch {QuotaService.FormatBytes(summary.Quota.AvailableBytes)} frei.");
        }

        var warnings = new List<string>();
        var relinkedCount = 0;
        var queuedCount = 0;

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var reportedEntries = await db.Devices
            .AsNoTracking()
            .Where(d => d.Id == deviceId && d.HouseholdId == householdId)
            .Select(d => d.ReportedLibraryJson)
            .FirstOrDefaultAsync(cancellationToken);
        var reportedByFolder = ReportedBoxAlbumDto.ParseList(reportedEntries)
            .Where(r => !string.IsNullOrWhiteSpace(r.Folder))
            .GroupBy(r => r.Folder.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var usedTagsOnDevice = (await db.DeviceAlbums
            .AsNoTracking()
            .Where(da => da.DeviceId == deviceId && da.TagId != string.Empty)
            .Select(da => da.TagId)
            .ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.Ordinal);

        var now = DateTimeOffset.UtcNow;

        foreach (var item in selectedItems)
        {
            if (item.Status == BoxImportableItemStatus.AlreadyInCloudRelinkable && item.ExistingCloudAlbumId.HasValue)
            {
                var cloudAlbum = await db.Albums
                    .AsNoTracking()
                    .FirstOrDefaultAsync(
                        a => a.Id == item.ExistingCloudAlbumId.Value && a.HouseholdId == householdId,
                        cancellationToken);

                if (cloudAlbum is not null)
                {
                    var alreadyLinked = await db.DeviceAlbums.AnyAsync(
                        da => da.DeviceId == deviceId && da.AlbumId == cloudAlbum.Id,
                        cancellationToken);

                    if (!alreadyLinked)
                    {
                        var effectiveTag = string.Empty;
                        if (importTagIds && !string.IsNullOrEmpty(item.TagId))
                        {
                            if (usedTagsOnDevice.Add(item.TagId))
                            {
                                effectiveTag = item.TagId;
                            }
                            else
                            {
                                warnings.Add($"NFC-Kachel {item.TagId} für „{item.Title}“ war bereits belegt und wurde nicht übernommen.");
                            }
                        }

                        reportedByFolder.TryGetValue(item.Folder, out var rawEntry);

                        db.DeviceAlbums.Add(new DeviceAlbum
                        {
                            DeviceId = deviceId,
                            AlbumId = cloudAlbum.Id,
                            TagId = effectiveTag,
                            SyncStatus = DeviceAlbumSyncStatus.Synced,
                            SyncedMetaVersion = Math.Max(1, rawEntry?.MetaVersion ?? cloudAlbum.MetaVersion),
                            SyncedContentVersion = Math.Max(1, rawEntry?.ContentVersion ?? cloudAlbum.ContentVersion),
                            SyncProgressPercent = 100,
                            SavedTrackIndex = cloudAlbum.Audiobook ? Math.Max(0, rawEntry?.SavedTrackIndex ?? 0) : 0,
                            SavedTimePos = cloudAlbum.Audiobook ? Math.Round(Math.Max(0.0, rawEntry?.SavedTimePos ?? 0.0), 2) : 0.0,
                            UpdatedAt = now
                        });
                        relinkedCount++;
                        continue;
                    }
                }
            }

            await _syncQueue.EnqueueJobAsync(
                deviceId,
                SyncJobType.UploadAlbum,
                new
                {
                    folder = item.Folder,
                    import_tag_id = importTagIds,
                    title = item.Title,
                    media_type = item.MediaType == AlbumMediaType.Radio ? "radio" : "album",
                    audiobook = item.Audiobook,
                    total_bytes = item.TotalBytes
                },
                albumId: null,
                replacePendingOfSameType: false,
                sendWakeupIfOnline: false,
                cancellationToken: cancellationToken);
            queuedCount++;
        }

        if (relinkedCount > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
            _eventBus.Publish(new LibraryUpdatedEvent(householdId, deviceId, null, now));
        }

        if (queuedCount > 0)
        {
            await _syncQueue.WakeDeviceIfPendingAsync(deviceId, cancellationToken);
        }

        string message;
        if (queuedCount > 0 && relinkedCount > 0)
        {
            message = $"{relinkedCount} vorhandene Medien sofort verknüpft und {queuedCount} Medien für den Import von „{summary.DeviceName}“ gestartet.";
        }
        else if (relinkedCount > 0)
        {
            message = $"{relinkedCount} bereits in der Cloud vorhandene Medien wurden sofort mit „{summary.DeviceName}“ verknüpft.";
        }
        else if (summary.DeviceIsOnline)
        {
            message = $"Import von {queuedCount} Medien von „{summary.DeviceName}“ gestartet.";
        }
        else
        {
            message = $"{queuedCount} Medien wurden vorgemerkt – der Import startet automatisch, sobald „{summary.DeviceName}“ wieder online ist.";
        }

        return new StartBoxImportResult(
            Succeeded: true,
            Message: message,
            QueuedUploadCount: queuedCount,
            RelinkedCount: relinkedCount,
            Warnings: warnings);
    }

    public async Task<bool> CancelPendingImportJobAsync(
        Guid householdId,
        Guid deviceId,
        Guid jobId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var job = await db.SyncJobs
            .Include(j => j.Device)
            .FirstOrDefaultAsync(
                j => j.Id == jobId &&
                     j.DeviceId == deviceId &&
                     j.Device.HouseholdId == householdId &&
                     j.JobType == SyncJobType.UploadAlbum &&
                     j.Status == SyncJobStatus.Pending,
                cancellationToken);

        if (job is null)
        {
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        job.Status = SyncJobStatus.Cancelled;
        job.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);

        _eventBus.Publish(new SyncJobUpdatedEvent(householdId, deviceId, job.Id, job.Status, now));
        return true;
    }

    public async Task<DeviceImportInitResult> InitDeviceImportUploadAsync(
        Guid deviceId,
        Guid householdId,
        DeviceImportInitRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Folder))
        {
            return new DeviceImportInitResult(false, "Ordnername fehlt.", HttpStatusCode: StatusCodes.Status400BadRequest);
        }

        await using (var db = await _dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var ownsDevice = await db.Devices.AsNoTracking()
                .AnyAsync(d => d.Id == deviceId && d.HouseholdId == householdId, cancellationToken);
            if (!ownsDevice)
            {
                return new DeviceImportInitResult(false, "Gerät nicht autorisiert.", HttpStatusCode: StatusCodes.Status401Unauthorized);
            }
        }

        var isRadio = string.Equals(request.MediaType, "radio", StringComparison.OrdinalIgnoreCase);
        var incomingFiles = request.Files ?? Array.Empty<UploadInitFileDescriptor>();

        if (incomingFiles.Count > MaxDeviceImportFiles)
        {
            return new DeviceImportInitResult(
                false,
                $"Es können maximal {MaxDeviceImportFiles} Dateien pro Album importiert werden.",
                HttpStatusCode: StatusCodes.Status400BadRequest);
        }

        var normalizedFiles = new List<SessionFileMeta>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long totalExpectedBytes = 0;
        var hasAudio = false;

        foreach (var file in incomingFiles)
        {
            var cleanName = Path.GetFileName((file.Name ?? string.Empty).Replace('\\', '/').Trim());
            if (string.IsNullOrWhiteSpace(cleanName) || cleanName.StartsWith('.') || cleanName.Contains("..", StringComparison.Ordinal))
            {
                return new DeviceImportInitResult(false, $"Ungültiger Dateiname: {file.Name}", HttpStatusCode: StatusCodes.Status400BadRequest);
            }

            var ext = Path.GetExtension(cleanName);
            if (!AllowedExtensions.Contains(ext))
            {
                return new DeviceImportInitResult(
                    false,
                    $"Nicht unterstütztes Dateiformat: {cleanName}.",
                    HttpStatusCode: StatusCodes.Status400BadRequest);
            }

            if (file.Size < 0)
            {
                return new DeviceImportInitResult(false, $"Ungültige Dateigröße für {cleanName}.", HttpStatusCode: StatusCodes.Status400BadRequest);
            }

            // Allow large single-file audiobooks from the box up to MaxUploadSessionBytes.
            var singleLimit = AudioExtensions.Contains(ext)
                ? _storageOptions.MaxUploadSessionBytes
                : _storageOptions.MaxSingleFileBytes;
            if (file.Size > singleLimit)
            {
                return new DeviceImportInitResult(
                    false,
                    $"Datei „{cleanName}“ überschreitet das Limit von {QuotaService.FormatBytes(singleLimit)}.",
                    HttpStatusCode: StatusCodes.Status400BadRequest);
            }

            if (file.ChunkCount <= 0 || file.ChunkCount > 2000)
            {
                return new DeviceImportInitResult(false, $"Ungültige Chunk-Anzahl für {cleanName}.", HttpStatusCode: StatusCodes.Status400BadRequest);
            }

            var uniqueName = EnsureUniqueFileName(cleanName, seenNames);
            seenNames.Add(uniqueName);
            if (AudioExtensions.Contains(ext))
            {
                hasAudio = true;
            }

            totalExpectedBytes += file.Size;
            normalizedFiles.Add(new SessionFileMeta(uniqueName, file.Size, file.ChunkCount));
        }

        if (!isRadio && !hasAudio)
        {
            return new DeviceImportInitResult(
                false,
                "Das Album enthält keine unterstützte Audiodatei.",
                HttpStatusCode: StatusCodes.Status400BadRequest);
        }

        if (totalExpectedBytes > _storageOptions.MaxUploadSessionBytes)
        {
            return new DeviceImportInitResult(
                false,
                $"Gesamtgröße ({QuotaService.FormatBytes(totalExpectedBytes)}) überschreitet das Limit von {QuotaService.FormatBytes(_storageOptions.MaxUploadSessionBytes)}.",
                HttpStatusCode: StatusCodes.Status400BadRequest);
        }

        var sessionId = Guid.CreateVersion7();
        var tempRelPath = $"uploads/{sessionId:D}";
        var now = DateTimeOffset.UtcNow;

        var session = new UploadSession
        {
            Id = sessionId,
            HouseholdId = householdId,
            TotalExpectedBytes = totalExpectedBytes,
            ReceivedBytes = 0,
            TempPath = tempRelPath,
            Status = UploadSessionStatus.Open,
            ExpiresAt = now.AddHours(MediaPackagerService.UploadSessionTtlHours),
            CreatedAt = now
        };

        var reservation = await _quotaService.ReserveForUploadSessionAsync(session, cancellationToken);
        if (!reservation.Succeeded)
        {
            return new DeviceImportInitResult(
                false,
                reservation.ErrorMessage ?? "Speicherlimit überschritten.",
                HttpStatusCode: StatusCodes.Status409Conflict);
        }

        var rootPath = AnnouncementService.ResolveStorageRootPath(_storageOptions.RootPath);
        if (!AnnouncementService.TryResolvePathWithinRoot(rootPath, tempRelPath, out var sessionFullDir))
        {
            await _mediaPackager.CancelUploadSessionAsync(householdId, sessionId, cancellationToken);
            return new DeviceImportInitResult(false, "Interner Upload-Pfad ungültig.", HttpStatusCode: StatusCodes.Status500InternalServerError);
        }

        Directory.CreateDirectory(Path.Combine(sessionFullDir, "chunks"));
        Directory.CreateDirectory(Path.Combine(sessionFullDir, "files"));

        var meta = new SessionMetaFile(
            FolderName: request.Folder.Trim(),
            Files: normalizedFiles);
        var metaJson = JsonSerializer.Serialize(meta, DeviceJsonOptions.SnakeCase);
        await File.WriteAllTextAsync(Path.Combine(sessionFullDir, SessionMetaFileName), metaJson, cancellationToken);

        return new DeviceImportInitResult(
            true,
            "Box-Import-Upload gestartet.",
            sessionId,
            MediaPackagerService.DefaultChunkSizeBytes,
            StatusCodes.Status200OK);
    }

    public Task<(bool Succeeded, string Message, int StatusCode)> WriteDeviceImportChunkAsync(
        Guid householdId,
        Guid sessionId,
        int fileIndex,
        int chunkIndex,
        Stream chunkStream,
        CancellationToken cancellationToken = default) =>
        _mediaPackager.WriteChunkAsync(householdId, sessionId, fileIndex, chunkIndex, chunkStream, cancellationToken);

    public Task<bool> CancelDeviceImportUploadAsync(
        Guid householdId,
        Guid sessionId,
        CancellationToken cancellationToken = default) =>
        _mediaPackager.CancelUploadSessionAsync(householdId, sessionId, cancellationToken);

    public async Task<DeviceImportCommitResult> CommitDeviceImportUploadAsync(
        Guid deviceId,
        Guid householdId,
        Guid sessionId,
        DeviceImportCommitRequest request,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var session = await db.UploadSessions.FirstOrDefaultAsync(
            u => u.Id == sessionId && u.HouseholdId == householdId,
            cancellationToken);

        if (session is null)
        {
            return new DeviceImportCommitResult(false, "Upload-Sitzung nicht gefunden.", HttpStatusCode: StatusCodes.Status404NotFound);
        }

        if (session.Status != UploadSessionStatus.Open || session.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            return new DeviceImportCommitResult(false, "Upload-Sitzung ist abgelaufen oder bereits abgeschlossen.", HttpStatusCode: StatusCodes.Status410Gone);
        }

        var device = await db.Devices.FirstOrDefaultAsync(
            d => d.Id == deviceId && d.HouseholdId == householdId,
            cancellationToken);
        if (device is null)
        {
            return new DeviceImportCommitResult(false, "Gerät nicht gefunden.", HttpStatusCode: StatusCodes.Status401Unauthorized);
        }

        var rootPath = AnnouncementService.ResolveStorageRootPath(_storageOptions.RootPath);
        if (!AnnouncementService.TryResolvePathWithinRoot(rootPath, session.TempPath, out var sessionDir))
        {
            return new DeviceImportCommitResult(false, "Ungültiger Upload-Speicherpfad.", HttpStatusCode: StatusCodes.Status500InternalServerError);
        }

        var meta = await LoadSessionMetaAsync(sessionDir, cancellationToken);
        if (meta is null)
        {
            return new DeviceImportCommitResult(false, "Upload-Metadaten fehlen.", HttpStatusCode: StatusCodes.Status400BadRequest);
        }

        var filesDir = Path.Combine(sessionDir, "files");
        Directory.CreateDirectory(filesDir);
        long assembledTotal = 0;

        for (var fileIdx = 0; fileIdx < meta.Files.Count; fileIdx++)
        {
            var descriptor = meta.Files[fileIdx];
            var targetFilePath = Path.Combine(filesDir, descriptor.Name);
            var chunkDir = Path.Combine(sessionDir, "chunks", fileIdx.ToString(CultureInfo.InvariantCulture));

            if (!File.Exists(targetFilePath))
            {
                await using var output = new FileStream(targetFilePath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
                for (var chunkIdx = 0; chunkIdx < descriptor.ChunkCount; chunkIdx++)
                {
                    var chunkPath = Path.Combine(chunkDir, $"{chunkIdx:D6}.part");
                    if (!File.Exists(chunkPath))
                    {
                        return new DeviceImportCommitResult(
                            false,
                            $"Unvollständiger Upload: Chunk {chunkIdx + 1}/{descriptor.ChunkCount} von „{descriptor.Name}“ fehlt.",
                            HttpStatusCode: StatusCodes.Status400BadRequest);
                    }

                    await using var input = new FileStream(chunkPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
                    await input.CopyToAsync(output, cancellationToken);
                }
                await output.FlushAsync(cancellationToken);
            }

            var actualSize = new FileInfo(targetFilePath).Length;
            if (descriptor.Size > 0 && actualSize != descriptor.Size)
            {
                return new DeviceImportCommitResult(
                    false,
                    $"Größenabweichung bei „{descriptor.Name}“ (erwartet {descriptor.Size} B, erhalten {actualSize} B).",
                    HttpStatusCode: StatusCodes.Status400BadRequest);
            }

            assembledTotal += actualSize;
        }

        var chunksRoot = Path.Combine(sessionDir, "chunks");
        if (Directory.Exists(chunksRoot))
        {
            try { Directory.Delete(chunksRoot, recursive: true); } catch { }
        }

        session.ReceivedBytes = assembledTotal;
        await db.SaveChangesAsync(cancellationToken);

        var isRadio = string.Equals(request.MediaType, "radio", StringComparison.OrdinalIgnoreCase);
        var cleanTitle = (request.Title ?? meta.FolderName ?? request.Folder ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(cleanTitle))
        {
            cleanTitle = isRadio ? "Webradio" : "Unbenanntes Album";
        }
        if (cleanTitle.Length > 300)
        {
            cleanTitle = cleanTitle[..300];
        }

        var cleanArtist = (request.Artist ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(cleanArtist))
        {
            cleanArtist = isRadio ? "Webradio" : "Unbekannter Künstler";
        }
        if (cleanArtist.Length > 300)
        {
            cleanArtist = cleanArtist[..300];
        }

        var albumId = Guid.CreateVersion7();
        var albumRelDir = LibraryService.GetAlbumRelativeDir(householdId, albumId);
        if (!AnnouncementService.TryResolvePathWithinRoot(rootPath, albumRelDir, out var albumFullDir))
        {
            return new DeviceImportCommitResult(false, "Album-Speicherpfad ungültig.", HttpStatusCode: StatusCodes.Status500InternalServerError);
        }

        Directory.CreateDirectory(albumFullDir);

        try
        {
            string? streamUrl = null;
            var stationsJson = "[]";
            var tracksJson = "[]";
            var audiobook = !isRadio && request.Audiobook;

            if (isRadio)
            {
                var validStations = (request.Stations ?? Array.Empty<RadioStationDto>())
                    .Where(s => RadioBrowserProvider.IsValidStreamUrl(s.StreamUrl))
                    .Select((s, idx) => new RadioStationDto
                    {
                        Name = string.IsNullOrWhiteSpace(s.Name) ? $"Sender {idx + 1}" : s.Name.Trim(),
                        StreamUrl = s.StreamUrl.Trim(),
                        Subtitle = (s.Subtitle ?? string.Empty).Trim()
                    })
                    .ToList();

                if (validStations.Count == 0 && RadioBrowserProvider.IsValidStreamUrl(request.StreamUrl))
                {
                    validStations.Add(new RadioStationDto
                    {
                        Name = cleanTitle,
                        StreamUrl = request.StreamUrl!.Trim(),
                        Subtitle = cleanArtist
                    });
                }

                if (validStations.Count == 0)
                {
                    throw new InvalidDataException("Webradio enthält keine gültige HTTP(S)-Stream-URL.");
                }

                streamUrl = validStations[0].StreamUrl;
                stationsJson = JsonSerializer.Serialize(validStations, DeviceJsonOptions.SnakeCase);
            }
            else
            {
                var sourceAudioFiles = Directory.EnumerateFiles(filesDir)
                    .Where(p => AudioExtensions.Contains(Path.GetExtension(p)))
                    .OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (sourceAudioFiles.Count == 0)
                {
                    throw new InvalidDataException("Im Box-Import wurden keine Audiodateien gefunden.");
                }

                var providedTracks = request.Tracks ?? Array.Empty<AlbumTrackDto>();
                var tracksByFile = providedTracks
                    .Where(t => !string.IsNullOrWhiteSpace(t.File))
                    .GroupBy(t => Path.GetFileName(t.File.Trim()), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                var finalTracks = new List<AlbumTrackDto>();
                var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var srcPath in sourceAudioFiles)
                {
                    var srcName = Path.GetFileName(srcPath);
                    var ext = Path.GetExtension(srcName).ToLowerInvariant();
                    var targetExt = ext == ".m4b" ? ".m4a" : ext;

                    var hasMeta = tracksByFile.TryGetValue(srcName, out var providedMeta);
                    var displayTitle = hasMeta && !string.IsNullOrWhiteSpace(providedMeta!.Title)
                        ? providedMeta.Title.Trim()
                        : UploadInspectService.DeriveTrackTitleFromFileName(srcName);

                    var rawStem = Path.GetFileNameWithoutExtension(srcName);
                    var destName = EnsureUniqueFileName($"{SanitizeOutputFileName(rawStem)}{targetExt}", usedNames);
                    usedNames.Add(destName);

                    var destPath = Path.Combine(albumFullDir, destName);
                    File.Copy(srcPath, destPath, overwrite: true);

                    var duration = hasMeta && providedMeta!.Duration > 0
                        ? providedMeta.Duration
                        : ReadDurationSafe(destPath);

                    finalTracks.Add(new AlbumTrackDto
                    {
                        File = destName,
                        Title = displayTitle,
                        Duration = Math.Round(Math.Max(0, duration), 2)
                    });
                }

                tracksJson = JsonSerializer.Serialize(finalTracks, DeviceJsonOptions.SnakeCase);
            }

            // Cover processing: prefer uploaded cover image, otherwise generate clean fallback cover
            var uploadedCoverPath = Directory.EnumerateFiles(filesDir)
                .FirstOrDefault(p => ImageExtensions.Contains(Path.GetExtension(p)));

            ProcessedCoverImage coverImage;
            if (uploadedCoverPath is not null)
            {
                var rawBytes = await File.ReadAllBytesAsync(uploadedCoverPath, cancellationToken);
                try
                {
                    coverImage = CoverImageProcessor.ProcessToSquareJpeg(rawBytes);
                }
                catch
                {
                    coverImage = CoverImageProcessor.GenerateFallbackCover(cleanTitle, cleanArtist, isRadio);
                }
            }
            else
            {
                coverImage = CoverImageProcessor.GenerateFallbackCover(cleanTitle, cleanArtist, isRadio);
            }

            await File.WriteAllBytesAsync(Path.Combine(albumFullDir, "cover.jpg"), coverImage.JpegBytes, cancellationToken);

            var manifest = await ComputeDirectoryManifestAsync(albumFullDir, cancellationToken);
            var totalBytes = manifest.Files.Sum(f => f.Size);
            var folderSlug = await AllocateUniqueFolderSlugAsync(householdId, cleanArtist, cleanTitle, albumId, isRadio, cancellationToken);

            var now = DateTimeOffset.UtcNow;
            var album = new Album
            {
                Id = albumId,
                HouseholdId = householdId,
                FolderSlug = folderSlug,
                MediaType = isRadio ? AlbumMediaType.Radio : AlbumMediaType.Album,
                Title = cleanTitle,
                Artist = cleanArtist,
                Audiobook = audiobook,
                StreamUrl = streamUrl,
                StationsJson = stationsJson,
                TracksJson = tracksJson,
                CoverStorageKey = LibraryService.GetAlbumCoverRelativeKey(householdId, albumId),
                ManifestJson = JsonSerializer.Serialize(manifest, DeviceJsonOptions.SnakeCase),
                TotalBytes = totalBytes,
                MetaVersion = 1,
                ContentVersion = 1,
                CreatedAt = now,
                UpdatedAt = now
            };

            var committed = await _quotaService.CommitAlbumAsync(album, releaseUploadSessionId: sessionId, cancellationToken);
            if (!committed.Succeeded)
            {
                TryDeleteDirectoryQuietly(albumFullDir);
                return new DeviceImportCommitResult(
                    false,
                    committed.ErrorMessage ?? "Speicherlimit überschritten.",
                    HttpStatusCode: StatusCodes.Status409Conflict);
            }

            TryDeleteDirectoryQuietly(sessionDir);

            // Resolve NFC tag without failing on collisions
            var warnings = new List<string>();
            var effectiveTagId = string.Empty;
            if (request.ImportTagId)
            {
                var normalizedTag = NfcUtils.NormalizeTagId(request.TagId);
                if (!string.IsNullOrEmpty(normalizedTag) && normalizedTag.Length <= 64)
                {
                    var conflict = await db.DeviceAlbums.AsNoTracking().AnyAsync(
                        da => da.DeviceId == deviceId && da.TagId == normalizedTag,
                        cancellationToken);
                    if (!conflict)
                    {
                        effectiveTagId = normalizedTag;
                    }
                    else
                    {
                        warnings.Add($"NFC-Kachel {normalizedTag} war auf dieser Box bereits belegt und wurde freigelassen.");
                    }
                }
            }

            var statsJson = "{}";
            if (request.Stats is { ValueKind: JsonValueKind.Object } statsEl)
            {
                statsJson = statsEl.GetRawText();
            }

            var deviceLink = new DeviceAlbum
            {
                DeviceId = deviceId,
                AlbumId = album.Id,
                TagId = effectiveTagId,
                SyncStatus = DeviceAlbumSyncStatus.Synced,
                SyncedMetaVersion = album.MetaVersion,
                SyncedContentVersion = album.ContentVersion,
                SyncProgressPercent = 100,
                SavedTrackIndex = audiobook ? Math.Max(0, request.SavedTrackIndex) : 0,
                SavedTimePos = audiobook ? Math.Round(Math.Max(0.0, request.SavedTimePos), 2) : 0.0,
                StatsJson = statsJson,
                UpdatedAt = now
            };

            db.DeviceAlbums.Add(deviceLink);

            // Proactively update ReportedLibraryJson so UI immediately knows this folder is now synced
            device.ReportedLibraryJson = PatchReportedLibraryEntry(
                device.ReportedLibraryJson,
                request.Folder ?? string.Empty,
                album.Id,
                album.MetaVersion,
                album.ContentVersion,
                effectiveTagId);
            device.LastSeenAt = now;

            await db.SaveChangesAsync(cancellationToken);

            _eventBus.Publish(new LibraryUpdatedEvent(householdId, deviceId, album.Id, now));
            _eventBus.Publish(new DeviceLibraryInventoryUpdatedEvent(householdId, deviceId, now));

            _logger.LogInformation(
                "Imported local box media '{Title}' ({MediaType}, {Bytes} B) from device {DeviceId} into household {HouseholdId} as album {AlbumId}",
                album.Title,
                album.MediaType,
                totalBytes,
                deviceId,
                householdId,
                album.Id);

            return new DeviceImportCommitResult(
                Succeeded: true,
                Message: $"„{album.Title}“ wurde erfolgreich von der Box importiert.",
                AlbumId: album.Id,
                FolderSlug: album.FolderSlug,
                MetaVersion: album.MetaVersion,
                ContentVersion: album.ContentVersion,
                TagId: effectiveTagId,
                TotalBytes: totalBytes,
                Warnings: warnings,
                HttpStatusCode: StatusCodes.Status200OK);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TryDeleteDirectoryQuietly(albumFullDir);
            _logger.LogWarning(ex, "Failed to commit device import session {SessionId} from device {DeviceId}", sessionId, deviceId);
            return new DeviceImportCommitResult(
                false,
                $"Medium konnte nicht von der Box importiert werden: {ex.Message}",
                HttpStatusCode: StatusCodes.Status400BadRequest);
        }
    }

    private static string PatchReportedLibraryEntry(
        string? existingJson,
        string folder,
        Guid newAlbumId,
        int metaVersion,
        int contentVersion,
        string effectiveTagId)
    {
        if (string.IsNullOrWhiteSpace(existingJson))
        {
            return "[]";
        }

        try
        {
            if (JsonNode.Parse(existingJson) is not JsonArray arr)
            {
                return existingJson;
            }

            foreach (var node in arr)
            {
                if (node is not JsonObject obj)
                {
                    continue;
                }

                var entryFolder = obj["folder"]?.GetValue<string>();
                if (string.Equals(entryFolder, folder, StringComparison.OrdinalIgnoreCase))
                {
                    obj["album_id"] = newAlbumId.ToString("D");
                    obj["meta_version"] = metaVersion;
                    obj["content_version"] = contentVersion;
                    obj["tag_id"] = effectiveTagId;
                    break;
                }
            }

            return arr.ToJsonString();
        }
        catch (JsonException)
        {
            return existingJson;
        }
    }

    private static string? ExtractFolderFromPayload(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("folder", out var el) &&
                el.ValueKind == JsonValueKind.String)
            {
                return el.GetString()?.Trim();
            }
        }
        catch (JsonException)
        {
            // Ignore malformed payload
        }

        return null;
    }

    private async Task<string> AllocateUniqueFolderSlugAsync(
        Guid householdId,
        string? artist,
        string title,
        Guid albumId,
        bool isRadio,
        CancellationToken cancellationToken)
    {
        var candidate = MediaPackagerService.BuildAlbumFolderSlug(artist, title, albumId, isRadio);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var existing = await db.Albums
            .AsNoTracking()
            .Where(a => a.HouseholdId == householdId)
            .Select(a => a.FolderSlug)
            .ToListAsync(cancellationToken);

        var set = existing.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!set.Contains(candidate))
        {
            return candidate;
        }

        return $"{candidate}-{Guid.NewGuid().ToString("N")[..6]}";
    }

    private static async Task<AlbumManifestDto> ComputeDirectoryManifestAsync(
        string albumDir,
        CancellationToken cancellationToken)
    {
        var manifest = new AlbumManifestDto();
        foreach (var filePath in Directory.EnumerateFiles(albumDir).OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(filePath);
            if (name.StartsWith('.') || string.Equals(name, "album.json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var info = new FileInfo(filePath);
            await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
            var hash = await SHA256.HashDataAsync(stream, cancellationToken);
            manifest.Files.Add(new AlbumManifestFileDto
            {
                Name = name,
                Size = info.Length,
                Sha256 = Convert.ToHexStringLower(hash)
            });
        }
        return manifest;
    }

    private static double ReadDurationSafe(string filePath)
    {
        try
        {
            using var tlFile = TagLib.File.Create(filePath);
            return tlFile.Properties?.Duration.TotalSeconds ?? 0;
        }
        catch
        {
            return 0;
        }
    }

    private static string EnsureUniqueFileName(string fileName, HashSet<string> existing)
    {
        if (!existing.Contains(fileName))
        {
            return fileName;
        }

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (var i = 2; i < 1000; i++)
        {
            var candidate = $"{stem}_{i}{ext}";
            if (!existing.Contains(candidate))
            {
                return candidate;
            }
        }
        return $"{stem}_{Guid.NewGuid():N}{ext}";
    }

    private static string SanitizeOutputFileName(string raw)
    {
        var cleaned = UnsafeFileCharsRegex().Replace((raw ?? string.Empty).Trim(), "_").Trim('.', ' ');
        if (string.IsNullOrEmpty(cleaned))
        {
            cleaned = "Titel";
        }
        return cleaned.Length > 100 ? cleaned[..100].TrimEnd('.', ' ') : cleaned;
    }

    private static async Task<SessionMetaFile?> LoadSessionMetaAsync(string sessionDir, CancellationToken ct)
    {
        var metaPath = Path.Combine(sessionDir, SessionMetaFileName);
        if (!File.Exists(metaPath))
        {
            return null;
        }

        try
        {
            var raw = await File.ReadAllTextAsync(metaPath, ct);
            return JsonSerializer.Deserialize<SessionMetaFile>(raw, DeviceJsonOptions.SnakeCase);
        }
        catch
        {
            return null;
        }
    }

    private static void TryDeleteDirectoryQuietly(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    private sealed record SessionFileMeta(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("size")] long Size,
        [property: JsonPropertyName("chunk_count")] int ChunkCount);

    private sealed record SessionMetaFile(
        [property: JsonPropertyName("folder_name")] string FolderName,
        [property: JsonPropertyName("files")] List<SessionFileMeta> Files);
}
