using System.Security.Cryptography;
using System.Text.Json;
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

public interface ILibraryService
{
    Task<IReadOnlyList<LibraryAlbumItemDto>> GetHouseholdLibraryAsync(
        Guid householdId,
        CancellationToken cancellationToken = default);

    Task<LibraryAlbumItemDto?> GetAlbumAsync(
        Guid householdId,
        Guid albumId,
        CancellationToken cancellationToken = default);

    Task<LibraryOperationResult> AssignAlbumToDeviceAsync(
        Guid householdId,
        Guid albumId,
        Guid deviceId,
        string? rawTagId = null,
        bool forceReassignTag = false,
        CancellationToken cancellationToken = default);

    Task<LibraryOperationResult> RemoveAlbumFromDeviceAsync(
        Guid householdId,
        Guid albumId,
        Guid deviceId,
        CancellationToken cancellationToken = default);

    Task<LibraryOperationResult> DeleteAlbumFromCloudAsync(
        Guid householdId,
        Guid albumId,
        CancellationToken cancellationToken = default);

    Task<LibraryOperationResult> UpdateAlbumMetadataAsync(
        Guid householdId,
        Guid albumId,
        AlbumMetadataUpdateInput input,
        CancellationToken cancellationToken = default);

    Task<LibraryOperationResult> UpdateAlbumCoverAsync(
        Guid householdId,
        Guid albumId,
        Stream imageStream,
        CancellationToken cancellationToken = default);

    Task<LibraryOperationResult> AssignTagAsync(
        Guid householdId,
        Guid deviceId,
        Guid albumId,
        string? rawTagId,
        bool forceReassign = false,
        CancellationToken cancellationToken = default);

    Task<LibraryOperationResult> RetryDeviceSyncAsync(
        Guid householdId,
        Guid deviceId,
        Guid albumId,
        CancellationToken cancellationToken = default);

    Task<AlbumManifestDto> RebuildAlbumManifestAsync(
        Guid householdId,
        Guid albumId,
        CancellationToken cancellationToken = default);

    Task<DeviceSyncManifestResponse?> BuildSyncJobManifestAsync(
        Guid deviceId,
        Guid jobId,
        CancellationToken cancellationToken = default);

    Task<ResolvedDeviceFileInfo?> TryResolveDeviceFileAsync(
        Guid deviceId,
        Guid albumId,
        string fileName,
        CancellationToken cancellationToken = default);

    Task<ResolvedCoverInfo?> TryResolveHouseholdCoverAsync(
        Guid householdId,
        Guid albumId,
        CancellationToken cancellationToken = default);
}

public sealed class LibraryService : ILibraryService
{
    private static readonly Dictionary<string, string> FileExtensionToContentType = new(StringComparer.OrdinalIgnoreCase)
    {
        [".mp3"] = "audio/mpeg",
        [".ogg"] = "audio/ogg",
        [".flac"] = "audio/flac",
        [".wav"] = "audio/wav",
        [".m4a"] = "audio/mp4",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".png"] = "image/png",
        [".webp"] = "image/webp"
    };

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ISyncQueueService _syncQueue;
    private readonly IDeviceEventBus _eventBus;
    private readonly StorageOptions _storageOptions;
    private readonly ILogger<LibraryService> _logger;

    public LibraryService(
        IDbContextFactory<AppDbContext> dbFactory,
        ISyncQueueService syncQueue,
        IDeviceEventBus eventBus,
        IOptions<StorageOptions> storageOptions,
        ILogger<LibraryService> logger)
    {
        _dbFactory = dbFactory;
        _syncQueue = syncQueue;
        _eventBus = eventBus;
        _storageOptions = storageOptions.Value;
        _logger = logger;
    }

    public static string GetAlbumRelativeDir(Guid householdId, Guid albumId) =>
        $"households/{householdId:D}/albums/{albumId:D}";

    public static string GetAlbumCoverRelativeKey(Guid householdId, Guid albumId) =>
        $"{GetAlbumRelativeDir(householdId, albumId)}/cover.jpg";

    public async Task<IReadOnlyList<LibraryAlbumItemDto>> GetHouseholdLibraryAsync(
        Guid householdId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var albums = await db.Albums
            .AsNoTracking()
            .Include(a => a.DeviceAlbums)
            .ThenInclude(da => da.Device)
            .Where(a => a.HouseholdId == householdId)
            .ToListAsync(cancellationToken);

        return albums
            .OrderByDescending(a => a.CreatedAt)
            .Select(MapToDto)
            .ToList();
    }

    public async Task<LibraryAlbumItemDto?> GetAlbumAsync(
        Guid householdId,
        Guid albumId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var album = await db.Albums
            .AsNoTracking()
            .Include(a => a.DeviceAlbums)
            .ThenInclude(da => da.Device)
            .FirstOrDefaultAsync(a => a.Id == albumId && a.HouseholdId == householdId, cancellationToken);

        return album is null ? null : MapToDto(album);
    }

    public async Task<LibraryOperationResult> AssignAlbumToDeviceAsync(
        Guid householdId,
        Guid albumId,
        Guid deviceId,
        string? rawTagId = null,
        bool forceReassignTag = false,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var album = await db.Albums.FirstOrDefaultAsync(
            a => a.Id == albumId && a.HouseholdId == householdId,
            cancellationToken);
        if (album is null)
        {
            return new LibraryOperationResult(false, "Album nicht gefunden.");
        }

        var device = await db.Devices.FirstOrDefaultAsync(
            d => d.Id == deviceId && d.HouseholdId == householdId,
            cancellationToken);
        if (device is null)
        {
            return new LibraryOperationResult(false, "JukePI nicht gefunden.");
        }

        var normalizedTag = NfcUtils.NormalizeTagId(rawTagId);
        DeviceAlbum? displacedLink = null;
        Album? displacedAlbum = null;

        if (!string.IsNullOrEmpty(normalizedTag))
        {
            displacedLink = await db.DeviceAlbums
                .Include(da => da.Album)
                .FirstOrDefaultAsync(
                    da => da.DeviceId == deviceId && da.TagId == normalizedTag && da.AlbumId != albumId,
                    cancellationToken);

            if (displacedLink is not null)
            {
                if (!forceReassignTag)
                {
                    return new LibraryOperationResult(
                        false,
                        $"Diese NFC-Kachel ist auf „{device.Name}“ bereits „{displacedLink.Album.Title}“ zugewiesen.",
                        HasTagConflict: true,
                        ConflictingAlbumId: displacedLink.AlbumId,
                        ConflictingAlbumTitle: displacedLink.Album.Title);
                }

                displacedAlbum = displacedLink.Album;
                displacedLink.TagId = string.Empty;
                displacedLink.UpdatedAt = DateTimeOffset.UtcNow;
            }
        }

        var now = DateTimeOffset.UtcNow;
        var existing = await db.DeviceAlbums.FirstOrDefaultAsync(
            da => da.DeviceId == deviceId && da.AlbumId == albumId,
            cancellationToken);

        if (existing is null)
        {
            existing = new DeviceAlbum
            {
                DeviceId = deviceId,
                AlbumId = albumId,
                TagId = normalizedTag,
                SyncStatus = DeviceAlbumSyncStatus.Pending,
                SyncProgressPercent = 0,
                LastError = null,
                UpdatedAt = now
            };
            db.DeviceAlbums.Add(existing);
        }
        else
        {
            if (rawTagId is not null)
            {
                existing.TagId = normalizedTag;
            }
            existing.SyncStatus = DeviceAlbumSyncStatus.Pending;
            existing.SyncProgressPercent = 0;
            existing.LastError = null;
            existing.UpdatedAt = now;
        }

        await db.SaveChangesAsync(cancellationToken);

        // Cancel any pending DeleteAlbum jobs for this album on this device.
        await _syncQueue.CancelPendingJobsAsync(deviceId, albumId, SyncJobType.DeleteAlbum, cancellationToken);

        if (displacedLink is not null && displacedAlbum is not null &&
            displacedLink.SyncStatus != DeviceAlbumSyncStatus.PendingDelete)
        {
            await _syncQueue.EnqueueJobAsync(
                deviceId,
                SyncJobType.UpdateMeta,
                BuildUpdateMetaPayload(displacedAlbum, displacedLink),
                albumId: displacedAlbum.Id,
                replacePendingOfSameType: true,
                sendWakeupIfOnline: false,
                cancellationToken: cancellationToken);
        }

        await _syncQueue.EnqueueJobAsync(
            deviceId,
            SyncJobType.DownloadAlbum,
            new
            {
                album_id = album.Id.ToString("D"),
                folder_slug = album.FolderSlug,
                meta_version = album.MetaVersion,
                content_version = album.ContentVersion
            },
            albumId: album.Id,
            replacePendingOfSameType: true,
            sendWakeupIfOnline: true,
            cancellationToken: cancellationToken);

        _eventBus.Publish(new LibraryUpdatedEvent(householdId, deviceId, album.Id, now));

        return new LibraryOperationResult(
            true,
            $"„{album.Title}“ wird auf „{device.Name}“ übertragen.");
    }

    public async Task<LibraryOperationResult> RemoveAlbumFromDeviceAsync(
        Guid householdId,
        Guid albumId,
        Guid deviceId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var link = await db.DeviceAlbums
            .Include(da => da.Album)
            .Include(da => da.Device)
            .FirstOrDefaultAsync(
                da => da.DeviceId == deviceId &&
                      da.AlbumId == albumId &&
                      da.Album.HouseholdId == householdId &&
                      da.Device.HouseholdId == householdId,
                cancellationToken);

        if (link is null)
        {
            return new LibraryOperationResult(false, "Dieses Album ist dieser JukePI nicht zugewiesen.");
        }

        var now = DateTimeOffset.UtcNow;
        link.TagId = string.Empty; // Immediately free NFC tag for reuse on this device.
        link.SyncStatus = DeviceAlbumSyncStatus.PendingDelete;
        link.SyncProgressPercent = 0;
        link.LastError = null;
        link.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);

        await _syncQueue.CancelPendingJobsAsync(deviceId, albumId, SyncJobType.DownloadAlbum, cancellationToken);
        await _syncQueue.CancelPendingJobsAsync(deviceId, albumId, SyncJobType.UpdateMeta, cancellationToken);
        await _syncQueue.CancelPendingJobsAsync(deviceId, albumId, SyncJobType.UpdateCover, cancellationToken);

        await _syncQueue.EnqueueJobAsync(
            deviceId,
            SyncJobType.DeleteAlbum,
            new
            {
                album_id = albumId.ToString("D"),
                folder_slug = link.Album.FolderSlug
            },
            albumId: albumId,
            replacePendingOfSameType: true,
            sendWakeupIfOnline: true,
            cancellationToken: cancellationToken);

        _eventBus.Publish(new LibraryUpdatedEvent(householdId, deviceId, albumId, now));

        return new LibraryOperationResult(
            true,
            $"„{link.Album.Title}“ wird von „{link.Device.Name}“ entfernt und bleibt in deiner Mediathek erhalten.");
    }

    public async Task<LibraryOperationResult> DeleteAlbumFromCloudAsync(
        Guid householdId,
        Guid albumId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var album = await db.Albums
            .Include(a => a.DeviceAlbums)
            .FirstOrDefaultAsync(a => a.Id == albumId && a.HouseholdId == householdId, cancellationToken);

        if (album is null)
        {
            return new LibraryOperationResult(false, "Album nicht gefunden.");
        }

        var affectedDeviceIds = album.DeviceAlbums.Select(da => da.DeviceId).Distinct().ToList();
        var albumTitle = album.Title;
        var folderSlug = album.FolderSlug;
        var freedBytes = album.TotalBytes;

        // Enqueue DeleteAlbum for every assigned device BEFORE deleting the Album row.
        // Payload carries album_id and folder_slug so the Pi can still delete even after AlbumId FK becomes null.
        foreach (var deviceId in affectedDeviceIds)
        {
            await _syncQueue.CancelPendingJobsAsync(deviceId, albumId, SyncJobType.DownloadAlbum, cancellationToken);
            await _syncQueue.CancelPendingJobsAsync(deviceId, albumId, SyncJobType.UpdateMeta, cancellationToken);
            await _syncQueue.CancelPendingJobsAsync(deviceId, albumId, SyncJobType.UpdateCover, cancellationToken);

            await _syncQueue.EnqueueJobAsync(
                deviceId,
                SyncJobType.DeleteAlbum,
                new
                {
                    album_id = albumId.ToString("D"),
                    folder_slug = folderSlug
                },
                albumId: null,
                replacePendingOfSameType: false,
                sendWakeupIfOnline: true,
                cancellationToken: cancellationToken);
        }

        // Remove physical storage files under households/{householdId}/albums/{albumId}/
        var rootPath = AnnouncementService.ResolveStorageRootPath(_storageOptions.RootPath);
        if (AnnouncementService.TryResolvePathWithinRoot(rootPath, GetAlbumRelativeDir(householdId, albumId), out var albumDir) &&
            Directory.Exists(albumDir))
        {
            try
            {
                Directory.Delete(albumDir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not fully delete album storage directory {Path}", albumDir);
            }
        }

        db.Albums.Remove(album);
        await db.SaveChangesAsync(cancellationToken);

        var now = DateTimeOffset.UtcNow;
        _eventBus.Publish(new LibraryUpdatedEvent(householdId, Guid.Empty, albumId, now));

        var freedText = freedBytes > 0 ? $" ({QuotaService.FormatBytes(freedBytes)} Speicher freigegeben)" : string.Empty;
        return new LibraryOperationResult(
            true,
            $"„{albumTitle}“ wurde endgültig gelöscht{freedText}.");
    }

    public async Task<LibraryOperationResult> UpdateAlbumMetadataAsync(
        Guid householdId,
        Guid albumId,
        AlbumMetadataUpdateInput input,
        CancellationToken cancellationToken = default)
    {
        var cleanTitle = (input.Title ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(cleanTitle))
        {
            return new LibraryOperationResult(false, "Bitte gib einen Titel für das Album ein.");
        }
        if (cleanTitle.Length > 300)
        {
            cleanTitle = cleanTitle[..300];
        }

        var cleanArtist = (input.Artist ?? string.Empty).Trim();
        if (cleanArtist.Length > 300)
        {
            cleanArtist = cleanArtist[..300];
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var album = await db.Albums
            .Include(a => a.DeviceAlbums)
            .FirstOrDefaultAsync(a => a.Id == albumId && a.HouseholdId == householdId, cancellationToken);

        if (album is null)
        {
            return new LibraryOperationResult(false, "Album nicht gefunden.");
        }

        album.Title = cleanTitle;
        album.Artist = string.IsNullOrEmpty(cleanArtist) ? "Unbekannter Künstler" : cleanArtist;

        if (album.MediaType == AlbumMediaType.Radio)
        {
            album.Audiobook = false;
            if (input.Stations is not null)
            {
                var validStations = input.Stations
                    .Where(s => !string.IsNullOrWhiteSpace(s.StreamUrl) &&
                                Uri.TryCreate(s.StreamUrl.Trim(), UriKind.Absolute, out var uri) &&
                                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                    .Select((s, idx) => new RadioStationDto
                    {
                        Name = string.IsNullOrWhiteSpace(s.Name) ? $"Sender {idx + 1}" : s.Name.Trim(),
                        StreamUrl = s.StreamUrl.Trim(),
                        Subtitle = (s.Subtitle ?? string.Empty).Trim()
                    })
                    .ToList();

                if (validStations.Count == 0)
                {
                    return new LibraryOperationResult(false, "Ein Webradio benötigt mindestens eine gültige Stream-Adresse.");
                }

                album.StationsJson = JsonSerializer.Serialize(validStations, DeviceJsonOptions.SnakeCase);
                album.StreamUrl = validStations[0].StreamUrl;
            }
        }
        else if (album.MediaType == AlbumMediaType.Spotify)
        {
            album.Audiobook = false;
            if (!string.IsNullOrWhiteSpace(input.SpotifyUri))
            {
                if (!SpotifyUtils.TryNormalizeUri(input.SpotifyUri, out var normalizedUri))
                {
                    return new LibraryOperationResult(false, "Bitte gib einen gültigen Spotify-Album- oder Playlist-Link ein.");
                }
                album.SpotifyUri = normalizedUri;
            }
        }
        else
        {
            album.Audiobook = input.Audiobook;
            if (input.Tracks is not null)
            {
                var sanitizedTracks = input.Tracks
                    .Where(t => !string.IsNullOrWhiteSpace(t.File))
                    .Select(t => new AlbumTrackDto
                    {
                        File = Path.GetFileName(t.File.Trim()),
                        Title = string.IsNullOrWhiteSpace(t.Title) ? Path.GetFileNameWithoutExtension(t.File.Trim()) : t.Title.Trim(),
                        Duration = Math.Max(0, Math.Round(t.Duration, 2))
                    })
                    .ToList();

                album.TracksJson = JsonSerializer.Serialize(sanitizedTracks, DeviceJsonOptions.SnakeCase);
            }
        }

        var now = DateTimeOffset.UtcNow;
        album.MetaVersion += 1;
        album.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);

        foreach (var link in album.DeviceAlbums.Where(da => da.SyncStatus != DeviceAlbumSyncStatus.PendingDelete))
        {
            if (link.SyncStatus == DeviceAlbumSyncStatus.Synced || link.SyncedContentVersion > 0)
            {
                await _syncQueue.EnqueueJobAsync(
                    link.DeviceId,
                    SyncJobType.UpdateMeta,
                    BuildUpdateMetaPayload(album, link),
                    albumId: album.Id,
                    replacePendingOfSameType: true,
                    sendWakeupIfOnline: true,
                    cancellationToken: cancellationToken);
            }
        }

        _eventBus.Publish(new LibraryUpdatedEvent(householdId, Guid.Empty, album.Id, now));
        return new LibraryOperationResult(true, "Änderungen gespeichert – werden automatisch auf verknüpfte Boxen übertragen.");
    }

    public async Task<LibraryOperationResult> UpdateAlbumCoverAsync(
        Guid householdId,
        Guid albumId,
        Stream imageStream,
        CancellationToken cancellationToken = default)
    {
        ProcessedCoverImage processed;
        try
        {
            processed = await CoverImageProcessor.ProcessToSquareJpegAsync(imageStream, cancellationToken);
        }
        catch (InvalidDataException ex)
        {
            return new LibraryOperationResult(false, ex.Message);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var album = await db.Albums
            .Include(a => a.DeviceAlbums)
            .FirstOrDefaultAsync(a => a.Id == albumId && a.HouseholdId == householdId, cancellationToken);

        if (album is null)
        {
            return new LibraryOperationResult(false, "Album nicht gefunden.");
        }

        var rootPath = AnnouncementService.ResolveStorageRootPath(_storageOptions.RootPath);
        var coverRelKey = GetAlbumCoverRelativeKey(householdId, albumId);
        if (!AnnouncementService.TryResolvePathWithinRoot(rootPath, coverRelKey, out var coverFullPath))
        {
            return new LibraryOperationResult(false, "Cover-Speicherpfad konnte nicht aufgelöst werden.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(coverFullPath)!);
        var tmpPath = $"{coverFullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(tmpPath, processed.JpegBytes, cancellationToken);
            File.Move(tmpPath, coverFullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                try { File.Delete(tmpPath); } catch { }
            }
        }

        var manifest = AlbumManifestDto.ParseOrEmpty(album.ManifestJson);
        manifest.Files.RemoveAll(f => string.Equals(f.Name, "cover.jpg", StringComparison.OrdinalIgnoreCase));
        manifest.Files.Add(new AlbumManifestFileDto
        {
            Name = "cover.jpg",
            Size = processed.JpegBytes.LongLength,
            Sha256 = processed.Sha256Hex
        });

        var now = DateTimeOffset.UtcNow;
        album.CoverStorageKey = coverRelKey;
        album.ManifestJson = JsonSerializer.Serialize(manifest, DeviceJsonOptions.SnakeCase);
        album.TotalBytes = manifest.Files.Sum(f => f.Size);
        album.MetaVersion += 1;
        album.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);

        foreach (var link in album.DeviceAlbums.Where(da => da.SyncStatus != DeviceAlbumSyncStatus.PendingDelete))
        {
            if (link.SyncStatus == DeviceAlbumSyncStatus.Synced || link.SyncedContentVersion > 0)
            {
                await _syncQueue.EnqueueJobAsync(
                    link.DeviceId,
                    SyncJobType.UpdateCover,
                    new
                    {
                        album_id = album.Id.ToString("D"),
                        folder_slug = album.FolderSlug,
                        meta_version = album.MetaVersion
                    },
                    albumId: album.Id,
                    replacePendingOfSameType: true,
                    sendWakeupIfOnline: true,
                    cancellationToken: cancellationToken);
            }
        }

        _eventBus.Publish(new LibraryUpdatedEvent(householdId, Guid.Empty, album.Id, now));
        return new LibraryOperationResult(true, "Cover aktualisiert – wird automatisch auf verknüpfte Boxen übertragen.");
    }

    public async Task<LibraryOperationResult> AssignTagAsync(
        Guid householdId,
        Guid deviceId,
        Guid albumId,
        string? rawTagId,
        bool forceReassign = false,
        CancellationToken cancellationToken = default)
    {
        var normalizedTag = NfcUtils.NormalizeTagId(rawTagId);
        if (normalizedTag.Length > 64)
        {
            return new LibraryOperationResult(false, "Die NFC-Kachel-ID darf maximal 64 Zeichen lang sein.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var link = await db.DeviceAlbums
            .Include(da => da.Album)
            .Include(da => da.Device)
            .FirstOrDefaultAsync(
                da => da.DeviceId == deviceId &&
                      da.AlbumId == albumId &&
                      da.Album.HouseholdId == householdId &&
                      da.Device.HouseholdId == householdId,
                cancellationToken);

        if (link is null)
        {
            // Automatically assign the album to the device if user assigns an NFC tag directly from Library.
            return await AssignAlbumToDeviceAsync(
                householdId,
                albumId,
                deviceId,
                normalizedTag,
                forceReassign,
                cancellationToken);
        }

        DeviceAlbum? displacedLink = null;
        Album? displacedAlbum = null;

        if (!string.IsNullOrEmpty(normalizedTag))
        {
            displacedLink = await db.DeviceAlbums
                .Include(da => da.Album)
                .FirstOrDefaultAsync(
                    da => da.DeviceId == deviceId && da.TagId == normalizedTag && da.AlbumId != albumId,
                    cancellationToken);

            if (displacedLink is not null)
            {
                if (!forceReassign)
                {
                    return new LibraryOperationResult(
                        false,
                        $"Diese NFC-Kachel ist auf „{link.Device.Name}“ bereits „{displacedLink.Album.Title}“ zugewiesen.",
                        HasTagConflict: true,
                        ConflictingAlbumId: displacedLink.AlbumId,
                        ConflictingAlbumTitle: displacedLink.Album.Title);
                }

                displacedAlbum = displacedLink.Album;
                displacedLink.TagId = string.Empty;
                displacedLink.UpdatedAt = DateTimeOffset.UtcNow;
            }
        }

        var now = DateTimeOffset.UtcNow;
        link.TagId = normalizedTag;
        link.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);

        if (displacedLink is not null && displacedAlbum is not null &&
            displacedLink.SyncStatus != DeviceAlbumSyncStatus.PendingDelete)
        {
            await _syncQueue.EnqueueJobAsync(
                deviceId,
                SyncJobType.UpdateMeta,
                BuildUpdateMetaPayload(displacedAlbum, displacedLink),
                albumId: displacedAlbum.Id,
                replacePendingOfSameType: true,
                sendWakeupIfOnline: false,
                cancellationToken: cancellationToken);
        }

        if (link.SyncStatus == DeviceAlbumSyncStatus.Synced || link.SyncedContentVersion > 0)
        {
            await _syncQueue.EnqueueJobAsync(
                deviceId,
                SyncJobType.UpdateMeta,
                BuildUpdateMetaPayload(link.Album, link),
                albumId: albumId,
                replacePendingOfSameType: true,
                sendWakeupIfOnline: true,
                cancellationToken: cancellationToken);
        }
        else
        {
            await _syncQueue.WakeDeviceIfPendingAsync(deviceId, cancellationToken);
        }

        _eventBus.Publish(new LibraryUpdatedEvent(householdId, deviceId, albumId, now));

        var message = string.IsNullOrEmpty(normalizedTag)
            ? $"NFC-Kachel von „{link.Album.Title}“ auf „{link.Device.Name}“ entfernt."
            : $"NFC-Kachel {normalizedTag} für „{link.Album.Title}“ auf „{link.Device.Name}“ gespeichert.";
        return new LibraryOperationResult(true, message);
    }

    public async Task<LibraryOperationResult> RetryDeviceSyncAsync(
        Guid householdId,
        Guid deviceId,
        Guid albumId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var link = await db.DeviceAlbums
            .Include(da => da.Album)
            .Include(da => da.Device)
            .FirstOrDefaultAsync(
                da => da.DeviceId == deviceId &&
                      da.AlbumId == albumId &&
                      da.Album.HouseholdId == householdId &&
                      da.Device.HouseholdId == householdId,
                cancellationToken);

        if (link is null)
        {
            return new LibraryOperationResult(false, "Album-Zuweisung nicht gefunden.");
        }

        var now = DateTimeOffset.UtcNow;
        var isDelete = link.SyncStatus == DeviceAlbumSyncStatus.PendingDelete;
        link.LastError = null;
        if (!isDelete)
        {
            link.SyncStatus = DeviceAlbumSyncStatus.Pending;
            link.SyncProgressPercent = 0;
        }
        link.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);

        if (isDelete)
        {
            await _syncQueue.EnqueueJobAsync(
                deviceId,
                SyncJobType.DeleteAlbum,
                new { album_id = albumId.ToString("D"), folder_slug = link.Album.FolderSlug },
                albumId: albumId,
                replacePendingOfSameType: true,
                sendWakeupIfOnline: true,
                cancellationToken: cancellationToken);
        }
        else
        {
            await _syncQueue.EnqueueJobAsync(
                deviceId,
                SyncJobType.DownloadAlbum,
                new
                {
                    album_id = albumId.ToString("D"),
                    folder_slug = link.Album.FolderSlug,
                    meta_version = link.Album.MetaVersion,
                    content_version = link.Album.ContentVersion
                },
                albumId: albumId,
                replacePendingOfSameType: true,
                sendWakeupIfOnline: true,
                cancellationToken: cancellationToken);
        }

        _eventBus.Publish(new LibraryUpdatedEvent(householdId, deviceId, albumId, now));
        return new LibraryOperationResult(true, $"Übertragung für „{link.Album.Title}“ wurde erneut gestartet.");
    }

    public async Task<AlbumManifestDto> RebuildAlbumManifestAsync(
        Guid householdId,
        Guid albumId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var album = await db.Albums.FirstOrDefaultAsync(
            a => a.Id == albumId && a.HouseholdId == householdId,
            cancellationToken)
            ?? throw new KeyNotFoundException($"Album '{albumId}' was not found.");

        var rootPath = AnnouncementService.ResolveStorageRootPath(_storageOptions.RootPath);
        var manifest = await ComputeManifestFromDiskAsync(rootPath, householdId, albumId, cancellationToken);

        album.ManifestJson = JsonSerializer.Serialize(manifest, DeviceJsonOptions.SnakeCase);
        album.TotalBytes = manifest.Files.Sum(f => f.Size);
        if (manifest.Files.Any(f => string.Equals(f.Name, "cover.jpg", StringComparison.OrdinalIgnoreCase)))
        {
            album.CoverStorageKey = GetAlbumCoverRelativeKey(householdId, albumId);
        }
        album.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);

        return manifest;
    }

    public async Task<DeviceSyncManifestResponse?> BuildSyncJobManifestAsync(
        Guid deviceId,
        Guid jobId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var job = await db.SyncJobs
            .AsNoTracking()
            .FirstOrDefaultAsync(j => j.Id == jobId && j.DeviceId == deviceId, cancellationToken);

        if (job is null || !job.AlbumId.HasValue)
        {
            return null;
        }

        var album = await db.Albums
            .AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == job.AlbumId.Value, cancellationToken);
        if (album is null)
        {
            return null;
        }

        var link = await db.DeviceAlbums
            .AsNoTracking()
            .FirstOrDefaultAsync(da => da.DeviceId == deviceId && da.AlbumId == album.Id, cancellationToken);
        if (link is null)
        {
            return null;
        }

        var manifest = AlbumManifestDto.ParseOrEmpty(album.ManifestJson);
        if (manifest.Files.Count == 0 && (job.JobType == SyncJobType.DownloadAlbum || job.JobType == SyncJobType.UpdateCover))
        {
            var rootPath = AnnouncementService.ResolveStorageRootPath(_storageOptions.RootPath);
            manifest = await ComputeManifestFromDiskAsync(rootPath, album.HouseholdId, album.Id, cancellationToken);
        }

        var manifestFiles = job.JobType switch
        {
            SyncJobType.UpdateMeta => new List<DeviceSyncManifestFileDto>(),
            SyncJobType.UpdateCover => manifest.Files
                .Where(f => string.Equals(f.Name, "cover.jpg", StringComparison.OrdinalIgnoreCase))
                .Select(f => ToDeviceManifestFile(album.Id, f))
                .ToList(),
            _ => manifest.Files
                .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .Select(f => ToDeviceManifestFile(album.Id, f))
                .ToList()
        };

        var totalBytes = manifestFiles.Sum(f => f.Size);
        var albumJsonElement = BuildDeviceAlbumJsonElement(album, link);

        return new DeviceSyncManifestResponse(
            JobId: job.Id,
            JobType: SyncQueueService.ToProtocolJobType(job.JobType),
            AlbumId: album.Id,
            FolderSlug: album.FolderSlug,
            MetaVersion: album.MetaVersion,
            ContentVersion: album.ContentVersion,
            TotalBytes: totalBytes,
            AlbumJson: albumJsonElement,
            Files: manifestFiles);
    }

    public async Task<ResolvedDeviceFileInfo?> TryResolveDeviceFileAsync(
        Guid deviceId,
        Guid albumId,
        string fileName,
        CancellationToken cancellationToken = default)
    {
        var cleanFileName = Path.GetFileName((fileName ?? string.Empty).Trim());
        if (string.IsNullOrEmpty(cleanFileName) ||
            !string.Equals(cleanFileName, fileName?.Trim(), StringComparison.Ordinal) ||
            cleanFileName.StartsWith('.') ||
            cleanFileName.Contains("..", StringComparison.Ordinal))
        {
            return null;
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var link = await db.DeviceAlbums
            .AsNoTracking()
            .Include(da => da.Album)
            .FirstOrDefaultAsync(
                da => da.DeviceId == deviceId &&
                      da.AlbumId == albumId &&
                      da.SyncStatus != DeviceAlbumSyncStatus.PendingDelete,
                cancellationToken);

        if (link is null)
        {
            return null;
        }

        var rootPath = AnnouncementService.ResolveStorageRootPath(_storageOptions.RootPath);
        var relPath = $"{GetAlbumRelativeDir(link.Album.HouseholdId, albumId)}/{cleanFileName}";
        if (!AnnouncementService.TryResolvePathWithinRoot(rootPath, relPath, out var fullPath) ||
            !File.Exists(fullPath))
        {
            return null;
        }

        var ext = Path.GetExtension(cleanFileName);
        var contentType = FileExtensionToContentType.TryGetValue(ext, out var mapped)
            ? mapped
            : "application/octet-stream";

        return new ResolvedDeviceFileInfo(fullPath, contentType, cleanFileName);
    }

    public async Task<ResolvedCoverInfo?> TryResolveHouseholdCoverAsync(
        Guid householdId,
        Guid albumId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var album = await db.Albums
            .AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == albumId && a.HouseholdId == householdId, cancellationToken);

        if (album is null || string.IsNullOrWhiteSpace(album.CoverStorageKey))
        {
            return null;
        }

        var rootPath = AnnouncementService.ResolveStorageRootPath(_storageOptions.RootPath);
        if (!AnnouncementService.TryResolvePathWithinRoot(rootPath, album.CoverStorageKey, out var fullPath) ||
            !File.Exists(fullPath))
        {
            return null;
        }

        var manifest = AlbumManifestDto.ParseOrEmpty(album.ManifestJson);
        var coverEntry = manifest.Files.FirstOrDefault(f =>
            string.Equals(f.Name, "cover.jpg", StringComparison.OrdinalIgnoreCase));

        string etag;
        if (!string.IsNullOrWhiteSpace(coverEntry?.Sha256))
        {
            etag = $"\"{coverEntry.Sha256[..Math.Min(16, coverEntry.Sha256.Length)]}\"";
        }
        else
        {
            var info = new FileInfo(fullPath);
            etag = $"\"{info.Length:x}-{info.LastWriteTimeUtc.Ticks:x}\"";
        }

        var ext = Path.GetExtension(fullPath);
        var contentType = FileExtensionToContentType.TryGetValue(ext, out var mapped)
            ? mapped
            : "image/jpeg";

        return new ResolvedCoverInfo(fullPath, contentType, etag);
    }

    public static JsonElement BuildDeviceAlbumJsonElement(Album album, DeviceAlbum link)
    {
        var doc = new Dictionary<string, object?>
        {
            ["album_id"] = album.Id.ToString("D"),
            ["tag_id"] = link.TagId ?? string.Empty,
            ["titel"] = album.Title,
            ["interpret"] = album.Artist,
            ["type"] = album.MediaType switch
            {
                AlbumMediaType.Radio => "radio",
                AlbumMediaType.Spotify => "spotify",
                _ => "album"
            },
            ["meta_version"] = album.MetaVersion,
            ["content_version"] = album.ContentVersion
        };

        if (album.MediaType == AlbumMediaType.Spotify)
        {
            doc["spotify_uri"] = album.SpotifyUri ?? string.Empty;
        }
        else if (album.MediaType == AlbumMediaType.Radio)
        {
            var stations = RadioStationDto.ParseList(album.StationsJson);
            doc["stream_url"] = !string.IsNullOrWhiteSpace(album.StreamUrl)
                ? album.StreamUrl
                : stations.FirstOrDefault()?.StreamUrl ?? string.Empty;
            doc["stations"] = stations;
        }
        else
        {
            doc["audiobook"] = album.Audiobook;
            doc["saved_track_index"] = link.SavedTrackIndex;
            doc["saved_time_pos"] = link.SavedTimePos;
            var tracks = AlbumTrackDto.ParseList(album.TracksJson);
            if (tracks.Count > 0)
            {
                doc["tracks"] = tracks;
            }
        }

        return JsonSerializer.SerializeToElement(doc, DeviceJsonOptions.SnakeCase);
    }

    private static object BuildUpdateMetaPayload(Album album, DeviceAlbum link) => new
    {
        album_id = album.Id.ToString("D"),
        folder_slug = album.FolderSlug,
        meta_version = album.MetaVersion,
        album_json = BuildDeviceAlbumJsonElement(album, link)
    };

    private static DeviceSyncManifestFileDto ToDeviceManifestFile(Guid albumId, AlbumManifestFileDto f) =>
        new(
            Name: f.Name,
            Size: f.Size,
            Sha256: f.Sha256,
            Url: $"/api/device/files/{albumId:D}/{Uri.EscapeDataString(f.Name)}");

    private static async Task<AlbumManifestDto> ComputeManifestFromDiskAsync(
        string rootPath,
        Guid householdId,
        Guid albumId,
        CancellationToken cancellationToken)
    {
        var manifest = new AlbumManifestDto();
        var relDir = GetAlbumRelativeDir(householdId, albumId);
        if (!AnnouncementService.TryResolvePathWithinRoot(rootPath, relDir, out var fullDir) ||
            !Directory.Exists(fullDir))
        {
            return manifest;
        }

        foreach (var filePath in Directory.EnumerateFiles(fullDir).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(filePath);
            if (name.StartsWith('.') || string.Equals(name, "album.json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var info = new FileInfo(filePath);
            await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
            var hashBytes = await SHA256.HashDataAsync(stream, cancellationToken);
            manifest.Files.Add(new AlbumManifestFileDto
            {
                Name = name,
                Size = info.Length,
                Sha256 = Convert.ToHexStringLower(hashBytes)
            });
        }

        return manifest;
    }

    private static LibraryAlbumItemDto MapToDto(Album album)
    {
        var assignments = album.DeviceAlbums
            .OrderBy(da => da.Device?.Name ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .Select(da => new DeviceAlbumAssignmentDto(
                DeviceId: da.DeviceId,
                DeviceName: da.Device?.Name ?? "JukePI",
                DeviceIsOnline: da.Device?.IsOnline ?? false,
                TagId: da.TagId ?? string.Empty,
                SyncStatus: da.SyncStatus,
                SyncedMetaVersion: da.SyncedMetaVersion,
                SyncedContentVersion: da.SyncedContentVersion,
                SyncProgressPercent: da.SyncProgressPercent,
                LastError: da.LastError,
                SavedTrackIndex: da.SavedTrackIndex,
                SavedTimePos: da.SavedTimePos))
            .ToList();

        return new LibraryAlbumItemDto(
            AlbumId: album.Id,
            FolderSlug: album.FolderSlug,
            MediaType: album.MediaType,
            Title: album.Title,
            Artist: album.Artist,
            Audiobook: album.Audiobook,
            StreamUrl: album.StreamUrl,
            HasCover: !string.IsNullOrWhiteSpace(album.CoverStorageKey),
            TotalBytes: album.TotalBytes,
            MetaVersion: album.MetaVersion,
            ContentVersion: album.ContentVersion,
            Tracks: AlbumTrackDto.ParseList(album.TracksJson),
            Stations: RadioStationDto.ParseList(album.StationsJson),
            CreatedAt: album.CreatedAt,
            UpdatedAt: album.UpdatedAt,
            Assignments: assignments,
            SpotifyUri: album.SpotifyUri);
    }
}
