using System.IO.Compression;
using System.Text;
using System.Text.Json;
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
using JukePI.Shared.Protocol;
using JukePI.Shared.Utils;

namespace JukePI.WebApp.Services;

public sealed class BackupManifestDto
{
    [JsonPropertyName("format_version")]
    public int FormatVersion { get; set; } = BackupService.CurrentFormatVersion;

    [JsonPropertyName("exported_at")]
    public DateTimeOffset ExportedAt { get; set; } = DateTimeOffset.UtcNow;

    [JsonPropertyName("scope")]
    public string Scope { get; set; } = "household";

    [JsonPropertyName("household_id")]
    public Guid HouseholdId { get; set; }

    [JsonPropertyName("household_name")]
    public string HouseholdName { get; set; } = string.Empty;

    [JsonPropertyName("device_id")]
    public Guid? DeviceId { get; set; }

    [JsonPropertyName("device_count")]
    public int DeviceCount { get; set; }

    [JsonPropertyName("album_count")]
    public int AlbumCount { get; set; }

    [JsonPropertyName("alarm_count")]
    public int AlarmCount { get; set; }

    [JsonPropertyName("cover_count")]
    public int CoverCount { get; set; }
}

public sealed class BackupAlarmEntryDto
{
    [JsonPropertyName("id")]
    public Guid Id { get; set; }

    [JsonPropertyName("time")]
    public string Time { get; set; } = "07:00";

    [JsonPropertyName("label")]
    public string Label { get; set; } = "Wecker";

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("weekdays")]
    public int[] Weekdays { get; set; } = Array.Empty<int>();

    [JsonPropertyName("sound")]
    public string Sound { get; set; } = string.Empty;

    [JsonPropertyName("volume")]
    public int Volume { get; set; } = 60;

    [JsonPropertyName("fade_in_seconds")]
    public int FadeInSeconds { get; set; } = 30;

    [JsonPropertyName("snooze_minutes")]
    public int SnoozeMinutes { get; set; } = 5;

    [JsonPropertyName("max_snooze_count")]
    public int MaxSnoozeCount { get; set; } = 3;
}

public sealed class BackupDeviceAlbumEntryDto
{
    [JsonPropertyName("album_id")]
    public Guid AlbumId { get; set; }

    [JsonPropertyName("folder_slug")]
    public string FolderSlug { get; set; } = string.Empty;

    [JsonPropertyName("tag_id")]
    public string TagId { get; set; } = string.Empty;

    [JsonPropertyName("saved_track_index")]
    public int SavedTrackIndex { get; set; }

    [JsonPropertyName("saved_time_pos")]
    public double SavedTimePos { get; set; }

    [JsonPropertyName("stats")]
    public JsonElement? Stats { get; set; }
}

public sealed class BackupDeviceEntryDto
{
    [JsonPropertyName("id")]
    public Guid Id { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("hardware_id")]
    public string HardwareId { get; set; } = string.Empty;

    [JsonPropertyName("software_version")]
    public string SoftwareVersion { get; set; } = string.Empty;

    [JsonPropertyName("desired_config_version")]
    public int DesiredConfigVersion { get; set; }

    [JsonPropertyName("config")]
    public DeviceConfigDto Config { get; set; } = new();

    [JsonPropertyName("alarms")]
    public List<BackupAlarmEntryDto> Alarms { get; set; } = new();

    [JsonPropertyName("device_albums")]
    public List<BackupDeviceAlbumEntryDto> DeviceAlbums { get; set; } = new();
}

public sealed class BackupAlbumEntryDto
{
    [JsonPropertyName("id")]
    public Guid Id { get; set; }

    [JsonPropertyName("folder_slug")]
    public string FolderSlug { get; set; } = string.Empty;

    [JsonPropertyName("media_type")]
    public string MediaType { get; set; } = "album";

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("artist")]
    public string Artist { get; set; } = string.Empty;

    [JsonPropertyName("audiobook")]
    public bool Audiobook { get; set; }

    [JsonPropertyName("stream_url")]
    public string? StreamUrl { get; set; }

    [JsonPropertyName("spotify_uri")]
    public string? SpotifyUri { get; set; }

    [JsonPropertyName("stations")]
    public List<RadioStationDto> Stations { get; set; } = new();

    [JsonPropertyName("tracks")]
    public List<AlbumTrackDto> Tracks { get; set; } = new();

    [JsonPropertyName("cover_entry")]
    public string? CoverEntry { get; set; }

    [JsonPropertyName("total_bytes")]
    public long TotalBytes { get; set; }

    [JsonPropertyName("meta_version")]
    public int MetaVersion { get; set; } = 1;

    [JsonPropertyName("content_version")]
    public int ContentVersion { get; set; } = 1;

    [JsonPropertyName("created_at")]
    public DateTimeOffset CreatedAt { get; set; }

    [JsonPropertyName("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed record BackupExportSummaryDto(
    string Scope,
    int DeviceCount,
    int AlbumCount,
    int AlarmCount,
    int CoverCount,
    long ArchiveSizeBytes);

public sealed record BackupExportResult(
    bool Succeeded,
    string Message,
    byte[]? ZipBytes = null,
    string FileName = "jukepi-backup.zip",
    BackupExportSummaryDto? Summary = null);

public sealed record BackupImportOptions(
    Guid? TargetDeviceId = null,
    bool RestoreDeviceConfig = true,
    bool RestoreAlarms = true,
    bool RestoreAlbumsAndCovers = true,
    bool RestoreDeviceAssignmentsAndStats = true);

public sealed record BackupImportSummaryDto(
    [property: JsonPropertyName("devices_matched")] int DevicesMatched,
    [property: JsonPropertyName("configs_restored")] int ConfigsRestored,
    [property: JsonPropertyName("alarms_restored")] int AlarmsRestored,
    [property: JsonPropertyName("albums_updated")] int AlbumsUpdated,
    [property: JsonPropertyName("radios_created")] int RadiosCreated,
    [property: JsonPropertyName("covers_restored")] int CoversRestored,
    [property: JsonPropertyName("assignments_restored")] int AssignmentsRestored,
    [property: JsonPropertyName("skipped_missing_audio_albums")] int SkippedMissingAudioAlbums,
    [property: JsonPropertyName("unmatched_devices")] int UnmatchedDevices,
    [property: JsonPropertyName("warnings")] IReadOnlyList<string> Warnings);

public sealed record BackupImportResult(
    bool Succeeded,
    string Message,
    BackupImportSummaryDto? Summary = null,
    int HttpStatusCode = StatusCodes.Status200OK);

public interface IBackupService
{
    Task<BackupExportResult> ExportBackupAsync(
        Guid householdId,
        Guid? deviceId = null,
        CancellationToken cancellationToken = default);

    Task<BackupImportResult> ImportBackupAsync(
        Guid householdId,
        Stream zipStream,
        BackupImportOptions? options = null,
        CancellationToken cancellationToken = default);
}

public sealed partial class BackupService : IBackupService
{
    public const int CurrentFormatVersion = 1;
    public const long MaxImportZipBytes = 50L * 1024 * 1024; // 50 MiB
    public const int MaxZipEntries = 2000;
    public const long MaxSingleEntryUncompressedBytes = 10L * 1024 * 1024; // 10 MiB

    private const string ManifestEntryName = "backup_manifest.json";
    private const string DevicesEntryName = "devices.json";
    private const string AlbumsEntryName = "albums.json";

    private static readonly JsonSerializerOptions PrettySnakeJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        WriteIndented = true
    };

    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(5);

    [GeneratedRegex(@"[^a-z0-9\-]+")]
    private static partial Regex FileNameSlugRegex();

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IDeviceCommandService _commandService;
    private readonly IDeviceConnectionManager _connectionManager;
    private readonly ISyncQueueService _syncQueue;
    private readonly IDeviceEventBus _eventBus;
    private readonly StorageOptions _storageOptions;
    private readonly ILogger<BackupService> _logger;

    public BackupService(
        IDbContextFactory<AppDbContext> dbFactory,
        IDeviceCommandService commandService,
        IDeviceConnectionManager connectionManager,
        ISyncQueueService syncQueue,
        IDeviceEventBus eventBus,
        IOptions<StorageOptions> storageOptions,
        ILogger<BackupService> logger)
    {
        _dbFactory = dbFactory;
        _commandService = commandService;
        _connectionManager = connectionManager;
        _syncQueue = syncQueue;
        _eventBus = eventBus;
        _storageOptions = storageOptions.Value;
        _logger = logger;
    }

    public async Task<BackupExportResult> ExportBackupAsync(
        Guid householdId,
        Guid? deviceId = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var household = await db.Households
            .AsNoTracking()
            .FirstOrDefaultAsync(h => h.Id == householdId, cancellationToken);

        if (household is null)
        {
            return new BackupExportResult(false, "Haushalt nicht gefunden.");
        }

        var devicesQuery = db.Devices
            .AsNoTracking()
            .Include(d => d.Alarms)
            .Include(d => d.DeviceAlbums)
            .ThenInclude(da => da.Album)
            .Where(d => d.HouseholdId == householdId);

        if (deviceId.HasValue)
        {
            devicesQuery = devicesQuery.Where(d => d.Id == deviceId.Value);
        }

        var devices = await devicesQuery
            .OrderBy(d => d.Name)
            .ToListAsync(cancellationToken);

        if (deviceId.HasValue && devices.Count == 0)
        {
            return new BackupExportResult(false, "JukePI nicht gefunden.");
        }

        List<Album> albums;
        if (deviceId.HasValue)
        {
            var deviceAlbumIds = devices[0].DeviceAlbums
                .Select(da => da.AlbumId)
                .Distinct()
                .ToHashSet();

            albums = await db.Albums
                .AsNoTracking()
                .Where(a => a.HouseholdId == householdId && deviceAlbumIds.Contains(a.Id))
                .OrderBy(a => a.Title)
                .ToListAsync(cancellationToken);
        }
        else
        {
            albums = await db.Albums
                .AsNoTracking()
                .Where(a => a.HouseholdId == householdId)
                .OrderBy(a => a.Title)
                .ToListAsync(cancellationToken);
        }

        var rootPath = AnnouncementService.ResolveStorageRootPath(_storageOptions.RootPath);
        var exportedDevices = new List<BackupDeviceEntryDto>(devices.Count);
        var totalAlarmCount = 0;

        foreach (var device in devices)
        {
            var sortedAlarms = device.Alarms
                .OrderBy(a => a.Time, StringComparer.Ordinal)
                .ThenBy(a => a.Label, StringComparer.OrdinalIgnoreCase)
                .Select(a => new BackupAlarmEntryDto
                {
                    Id = a.Id,
                    Time = a.Time,
                    Label = a.Label,
                    Enabled = a.Enabled,
                    Weekdays = ParseWeekdays(a.WeekdaysJson),
                    Sound = a.Sound,
                    Volume = a.Volume,
                    FadeInSeconds = a.FadeInSeconds,
                    SnoozeMinutes = a.SnoozeMinutes,
                    MaxSnoozeCount = a.MaxSnoozeCount
                })
                .ToList();

            totalAlarmCount += sortedAlarms.Count;

            var sortedLinks = device.DeviceAlbums
                .Where(da => da.SyncStatus != DeviceAlbumSyncStatus.PendingDelete)
                .OrderBy(da => da.Album?.FolderSlug ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .Select(da => new BackupDeviceAlbumEntryDto
                {
                    AlbumId = da.AlbumId,
                    FolderSlug = da.Album?.FolderSlug ?? string.Empty,
                    TagId = da.TagId,
                    SavedTrackIndex = da.SavedTrackIndex,
                    SavedTimePos = da.SavedTimePos,
                    Stats = ParseJsonElementOrNull(da.StatsJson)
                })
                .ToList();

            exportedDevices.Add(new BackupDeviceEntryDto
            {
                Id = device.Id,
                Name = device.Name,
                HardwareId = device.HardwareId,
                SoftwareVersion = device.SoftwareVersion,
                DesiredConfigVersion = device.DesiredConfigVersion,
                Config = DeviceConfigDto.ParseOrDefault(device.DesiredConfigJson, device.Name),
                Alarms = sortedAlarms,
                DeviceAlbums = sortedLinks
            });
        }

        var exportedAlbums = new List<BackupAlbumEntryDto>(albums.Count);
        var coverFiles = new List<(string EntryName, byte[] Bytes)>();

        foreach (var album in albums)
        {
            string? coverEntry = null;
            if (!string.IsNullOrWhiteSpace(album.CoverStorageKey) &&
                AnnouncementService.TryResolvePathWithinRoot(rootPath, album.CoverStorageKey, out var coverFullPath) &&
                File.Exists(coverFullPath))
            {
                var coverBytes = await File.ReadAllBytesAsync(coverFullPath, cancellationToken);
                if (coverBytes.Length > 0 && coverBytes.Length <= MaxSingleEntryUncompressedBytes)
                {
                    coverEntry = $"covers/{album.Id:D}.jpg";
                    coverFiles.Add((coverEntry, coverBytes));
                }
            }

            exportedAlbums.Add(new BackupAlbumEntryDto
            {
                Id = album.Id,
                FolderSlug = album.FolderSlug,
                MediaType = album.MediaType switch
                {
                    AlbumMediaType.Radio => "radio",
                    AlbumMediaType.Spotify => "spotify",
                    _ => "album"
                },
                Title = album.Title,
                Artist = album.Artist,
                Audiobook = album.Audiobook,
                StreamUrl = album.StreamUrl,
                SpotifyUri = album.SpotifyUri,
                Stations = RadioStationDto.ParseList(album.StationsJson),
                Tracks = AlbumTrackDto.ParseList(album.TracksJson),
                CoverEntry = coverEntry,
                TotalBytes = album.TotalBytes,
                MetaVersion = album.MetaVersion,
                ContentVersion = album.ContentVersion,
                CreatedAt = album.CreatedAt,
                UpdatedAt = album.UpdatedAt
            });
        }

        var scopeLabel = deviceId.HasValue ? "device" : "household";
        var manifest = new BackupManifestDto
        {
            FormatVersion = CurrentFormatVersion,
            ExportedAt = DateTimeOffset.UtcNow,
            Scope = scopeLabel,
            HouseholdId = household.Id,
            HouseholdName = household.Name,
            DeviceId = deviceId,
            DeviceCount = exportedDevices.Count,
            AlbumCount = exportedAlbums.Count,
            AlarmCount = totalAlarmCount,
            CoverCount = coverFiles.Count
        };

        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            await WriteJsonEntryAsync(archive, ManifestEntryName, manifest, cancellationToken);
            await WriteJsonEntryAsync(archive, DevicesEntryName, exportedDevices, cancellationToken);
            await WriteJsonEntryAsync(archive, AlbumsEntryName, exportedAlbums, cancellationToken);

            foreach (var (entryName, bytes) in coverFiles)
            {
                var entry = archive.CreateEntry(entryName, CompressionLevel.NoCompression);
                await using var entryStream = entry.Open();
                await entryStream.WriteAsync(bytes, cancellationToken);
            }
        }

        var zipBytes = ms.ToArray();
        var slugSource = deviceId.HasValue ? devices[0].Name : household.Name;
        var slug = BuildSafeFileSlug(slugSource, deviceId.HasValue ? "box" : "haushalt");
        var timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss");
        var fileName = $"jukepi-backup-{slug}-{timestamp}.zip";

        var summary = new BackupExportSummaryDto(
            scopeLabel,
            exportedDevices.Count,
            exportedAlbums.Count,
            totalAlarmCount,
            coverFiles.Count,
            zipBytes.LongLength);

        _logger.LogInformation(
            "Exported {Scope} backup for household {HouseholdId} ({Devices} devices, {Albums} albums, {Alarms} alarms, {Covers} covers, {Bytes} B)",
            scopeLabel,
            householdId,
            summary.DeviceCount,
            summary.AlbumCount,
            summary.AlarmCount,
            summary.CoverCount,
            summary.ArchiveSizeBytes);

        return new BackupExportResult(
            true,
            "Backup-Archiv wurde erstellt.",
            zipBytes,
            fileName,
            summary);
    }

    public async Task<BackupImportResult> ImportBackupAsync(
        Guid householdId,
        Stream zipStream,
        BackupImportOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new BackupImportOptions();

        if (!options.RestoreDeviceConfig &&
            !options.RestoreAlarms &&
            !options.RestoreAlbumsAndCovers &&
            !options.RestoreDeviceAssignmentsAndStats)
        {
            return new BackupImportResult(
                false,
                "Bitte wähle mindestens eine Kategorie zum Wiederherstellen aus.",
                HttpStatusCode: StatusCodes.Status400BadRequest);
        }

        using var archiveBuffer = new MemoryStream();
        try
        {
            await CopyWithLimitAsync(zipStream, archiveBuffer, MaxImportZipBytes, cancellationToken);
        }
        catch (InvalidDataException ex)
        {
            return new BackupImportResult(false, ex.Message, HttpStatusCode: StatusCodes.Status400BadRequest);
        }

        if (archiveBuffer.Length == 0)
        {
            return new BackupImportResult(
                false,
                "Die hochgeladene Backup-Datei ist leer.",
                HttpStatusCode: StatusCodes.Status400BadRequest);
        }

        archiveBuffer.Position = 0;

        BackupManifestDto manifest;
        List<BackupDeviceEntryDto> backupDevices;
        List<BackupAlbumEntryDto> backupAlbums;
        var coverPayloads = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var archive = new ZipArchive(archiveBuffer, ZipArchiveMode.Read, leaveOpen: false);
            if (archive.Entries.Count > MaxZipEntries)
            {
                return new BackupImportResult(
                    false,
                    $"Das Backup-Archiv enthält zu viele Einträge (maximal {MaxZipEntries} erlaubt).",
                    HttpStatusCode: StatusCodes.Status400BadRequest);
            }

            foreach (var entry in archive.Entries)
            {
                if (!IsSafeZipEntryPath(entry.FullName))
                {
                    return new BackupImportResult(
                        false,
                        $"Unsicherer Dateipfad im Backup-Archiv erkannt: „{entry.FullName}“.",
                        HttpStatusCode: StatusCodes.Status400BadRequest);
                }
            }

            var manifestEntry = archive.GetEntry(ManifestEntryName);
            if (manifestEntry is null)
            {
                return new BackupImportResult(
                    false,
                    "Ungültiges JukePI-Backup: backup_manifest.json fehlt.",
                    HttpStatusCode: StatusCodes.Status400BadRequest);
            }

            manifest = await ReadJsonEntryAsync<BackupManifestDto>(manifestEntry, cancellationToken)
                ?? throw new InvalidDataException("backup_manifest.json konnte nicht gelesen werden.");

            if (manifest.FormatVersion != CurrentFormatVersion)
            {
                return new BackupImportResult(
                    false,
                    $"Nicht unterstützte Backup-Version ({manifest.FormatVersion}). Erwartet wird Version {CurrentFormatVersion}.",
                    HttpStatusCode: StatusCodes.Status400BadRequest);
            }

            var devicesEntry = archive.GetEntry(DevicesEntryName);
            backupDevices = devicesEntry is not null
                ? (await ReadJsonEntryAsync<List<BackupDeviceEntryDto>>(devicesEntry, cancellationToken) ?? new())
                : new();

            var albumsEntry = archive.GetEntry(AlbumsEntryName);
            backupAlbums = albumsEntry is not null
                ? (await ReadJsonEntryAsync<List<BackupAlbumEntryDto>>(albumsEntry, cancellationToken) ?? new())
                : new();

            foreach (var entry in archive.Entries)
            {
                if (entry.FullName.StartsWith("covers/", StringComparison.OrdinalIgnoreCase) &&
                    !entry.FullName.EndsWith("/", StringComparison.Ordinal))
                {
                    var bytes = await ReadBytesWithLimitAsync(entry, MaxSingleEntryUncompressedBytes, cancellationToken);
                    if (bytes.Length > 0)
                    {
                        coverPayloads[entry.FullName] = bytes;
                    }
                }
            }
        }
        catch (InvalidDataException ex)
        {
            return new BackupImportResult(
                false,
                $"Das Backup-Archiv ist ungültig oder beschädigt: {ex.Message}",
                HttpStatusCode: StatusCodes.Status400BadRequest);
        }
        catch (JsonException)
        {
            return new BackupImportResult(
                false,
                "Die Daten im Backup-Archiv sind beschädigt.",
                HttpStatusCode: StatusCodes.Status400BadRequest);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var householdExists = await db.Households.AsNoTracking().AnyAsync(h => h.Id == householdId, cancellationToken);
        if (!householdExists)
        {
            return new BackupImportResult(false, "Haushalt nicht gefunden.", HttpStatusCode: StatusCodes.Status404NotFound);
        }

        var householdDevices = await db.Devices
            .Where(d => d.HouseholdId == householdId)
            .OrderBy(d => d.Name)
            .ToListAsync(cancellationToken);

        Device? explicitTargetDevice = null;
        if (options.TargetDeviceId.HasValue)
        {
            explicitTargetDevice = householdDevices.FirstOrDefault(d => d.Id == options.TargetDeviceId.Value);
            if (explicitTargetDevice is null)
            {
                return new BackupImportResult(
                    false,
                    "Die gewählte Ziel-JukePI gehört nicht zu diesem Haushalt.",
                    HttpStatusCode: StatusCodes.Status404NotFound);
            }
        }

        var warnings = new List<string>();
        var albumsUpdated = 0;
        var radiosCreated = 0;
        var coversRestored = 0;
        var skippedMissingAudioAlbums = 0;
        var devicesMatched = 0;
        var unmatchedDevices = 0;
        var configsRestored = 0;
        var alarmsRestored = 0;
        var assignmentsRestored = 0;

        var householdAlbums = await db.Albums
            .Include(a => a.DeviceAlbums)
            .Where(a => a.HouseholdId == householdId)
            .ToListAsync(cancellationToken);

        var albumById = householdAlbums.ToDictionary(a => a.Id);
        var albumBySlug = new Dictionary<string, Album>(StringComparer.OrdinalIgnoreCase);
        foreach (var existing in householdAlbums)
        {
            if (!string.IsNullOrWhiteSpace(existing.FolderSlug))
            {
                albumBySlug.TryAdd(existing.FolderSlug, existing);
            }
        }

        // Maps backup album ID -> local household album entity
        var resolvedAlbumMap = new Dictionary<Guid, Album>();
        var coverUpdatedAlbumIds = new HashSet<Guid>();
        var metaUpdatedAlbumIds = new HashSet<Guid>();
        var rootPath = AnnouncementService.ResolveStorageRootPath(_storageOptions.RootPath);

        if (options.RestoreAlbumsAndCovers)
        {
            foreach (var entry in backupAlbums)
            {
                Album? existing = null;
                if (entry.Id != Guid.Empty && albumById.TryGetValue(entry.Id, out var byId))
                {
                    existing = byId;
                }
                else if (!string.IsNullOrWhiteSpace(entry.FolderSlug) && albumBySlug.TryGetValue(entry.FolderSlug, out var bySlug))
                {
                    existing = bySlug;
                }

                var isRadio = string.Equals(entry.MediaType, "radio", StringComparison.OrdinalIgnoreCase);
                var isSpotify = string.Equals(entry.MediaType, "spotify", StringComparison.OrdinalIgnoreCase);

                if (existing is not null)
                {
                    resolvedAlbumMap[entry.Id] = existing;

                    var cleanTitle = string.IsNullOrWhiteSpace(entry.Title) ? existing.Title : entry.Title.Trim();
                    if (cleanTitle.Length > 300) cleanTitle = cleanTitle[..300];
                    var cleanArtist = string.IsNullOrWhiteSpace(entry.Artist) ? existing.Artist : entry.Artist.Trim();
                    if (cleanArtist.Length > 300) cleanArtist = cleanArtist[..300];

                    existing.Title = cleanTitle;
                    existing.Artist = cleanArtist;

                    if (existing.MediaType == AlbumMediaType.Radio)
                    {
                        existing.Audiobook = false;
                        var validStations = SanitizeRadioStations(entry.Stations, entry.StreamUrl);
                        if (validStations.Count > 0)
                        {
                            existing.StationsJson = JsonSerializer.Serialize(validStations, DeviceJsonOptions.SnakeCase);
                            existing.StreamUrl = validStations[0].StreamUrl;
                        }
                    }
                    else if (existing.MediaType == AlbumMediaType.Spotify)
                    {
                        existing.Audiobook = false;
                        if (SpotifyUtils.TryNormalizeUri(entry.SpotifyUri, out var normUri))
                        {
                            existing.SpotifyUri = normUri;
                        }
                    }
                    else
                    {
                        existing.Audiobook = entry.Audiobook;
                        if (entry.Tracks is { Count: > 0 })
                        {
                            var cleanTracks = SanitizeTracks(entry.Tracks);
                            if (cleanTracks.Count > 0)
                            {
                                existing.TracksJson = JsonSerializer.Serialize(cleanTracks, DeviceJsonOptions.SnakeCase);
                            }
                        }
                    }

                    var coverRestoredForAlbum = await TryRestoreCoverFromArchiveAsync(
                        householdId,
                        existing,
                        entry.CoverEntry,
                        coverPayloads,
                        rootPath,
                        cancellationToken);

                    if (coverRestoredForAlbum)
                    {
                        coversRestored++;
                        coverUpdatedAlbumIds.Add(existing.Id);
                    }

                    existing.MetaVersion += 1;
                    existing.UpdatedAt = DateTimeOffset.UtcNow;
                    metaUpdatedAlbumIds.Add(existing.Id);
                    albumsUpdated++;
                }
                else if (isRadio)
                {
                    var validStations = SanitizeRadioStations(entry.Stations, entry.StreamUrl);
                    if (validStations.Count == 0)
                    {
                        warnings.Add($"Webradio „{entry.Title}“ enthält keine gültige Stream-URL und wurde übersprungen.");
                        continue;
                    }

                    var newAlbumId = Guid.CreateVersion7();
                    var baseSlug = string.IsNullOrWhiteSpace(entry.FolderSlug)
                        ? BuildSafeFileSlug(entry.Title, "radio")
                        : entry.FolderSlug.Trim();
                    var uniqueSlug = EnsureUniqueSlug(baseSlug, albumBySlug.Keys);

                    var cleanTitle = string.IsNullOrWhiteSpace(entry.Title) ? "Webradio" : entry.Title.Trim();
                    if (cleanTitle.Length > 300) cleanTitle = cleanTitle[..300];
                    var cleanArtist = string.IsNullOrWhiteSpace(entry.Artist) ? "Webradio" : entry.Artist.Trim();
                    if (cleanArtist.Length > 300) cleanArtist = cleanArtist[..300];

                    var now = DateTimeOffset.UtcNow;
                    var createdRadio = new Album
                    {
                        Id = newAlbumId,
                        HouseholdId = householdId,
                        FolderSlug = uniqueSlug,
                        MediaType = AlbumMediaType.Radio,
                        Title = cleanTitle,
                        Artist = cleanArtist,
                        Audiobook = false,
                        StreamUrl = validStations[0].StreamUrl,
                        StationsJson = JsonSerializer.Serialize(validStations, DeviceJsonOptions.SnakeCase),
                        TracksJson = "[]",
                        MetaVersion = 1,
                        ContentVersion = 1,
                        CreatedAt = now,
                        UpdatedAt = now
                    };

                    var restoredFromZip = await TryRestoreCoverFromArchiveAsync(
                        householdId,
                        createdRadio,
                        entry.CoverEntry,
                        coverPayloads,
                        rootPath,
                        cancellationToken);

                    if (restoredFromZip)
                    {
                        coversRestored++;
                    }
                    else
                    {
                        // Generate clean fallback cover for restored radio tile
                        var fallback = CoverImageProcessor.GenerateFallbackCover(cleanTitle, cleanArtist, isRadio: true);
                        await WriteCoverToAlbumAsync(householdId, createdRadio, fallback, rootPath, cancellationToken);
                    }

                    db.Albums.Add(createdRadio);
                    householdAlbums.Add(createdRadio);
                    albumById[createdRadio.Id] = createdRadio;
                    albumBySlug[createdRadio.FolderSlug] = createdRadio;
                    resolvedAlbumMap[entry.Id] = createdRadio;
                    radiosCreated++;
                }
                else if (isSpotify)
                {
                    if (!SpotifyUtils.TryNormalizeUri(entry.SpotifyUri, out var normSpotifyUri))
                    {
                        warnings.Add($"Spotify-Kachel „{entry.Title}“ enthält keine gültige Spotify-URI und wurde übersprungen.");
                        continue;
                    }

                    var newAlbumId = Guid.CreateVersion7();
                    var baseSlug = string.IsNullOrWhiteSpace(entry.FolderSlug)
                        ? BuildSafeFileSlug(entry.Title, "spotify")
                        : entry.FolderSlug.Trim();
                    var uniqueSlug = EnsureUniqueSlug(baseSlug, albumBySlug.Keys);

                    var cleanTitle = string.IsNullOrWhiteSpace(entry.Title) ? "Spotify" : entry.Title.Trim();
                    if (cleanTitle.Length > 300) cleanTitle = cleanTitle[..300];
                    var cleanArtist = string.IsNullOrWhiteSpace(entry.Artist) ? "Spotify" : entry.Artist.Trim();
                    if (cleanArtist.Length > 300) cleanArtist = cleanArtist[..300];

                    var now = DateTimeOffset.UtcNow;
                    var createdSpotify = new Album
                    {
                        Id = newAlbumId,
                        HouseholdId = householdId,
                        FolderSlug = uniqueSlug,
                        MediaType = AlbumMediaType.Spotify,
                        Title = cleanTitle,
                        Artist = cleanArtist,
                        Audiobook = false,
                        SpotifyUri = normSpotifyUri,
                        StationsJson = "[]",
                        TracksJson = "[]",
                        MetaVersion = 1,
                        ContentVersion = 1,
                        CreatedAt = now,
                        UpdatedAt = now
                    };

                    var restoredFromZip = await TryRestoreCoverFromArchiveAsync(
                        householdId,
                        createdSpotify,
                        entry.CoverEntry,
                        coverPayloads,
                        rootPath,
                        cancellationToken);

                    if (restoredFromZip)
                    {
                        coversRestored++;
                    }
                    else
                    {
                        var fallback = CoverImageProcessor.GenerateFallbackCover(cleanTitle, cleanArtist, isRadio: false);
                        await WriteCoverToAlbumAsync(householdId, createdSpotify, fallback, rootPath, cancellationToken);
                    }

                    db.Albums.Add(createdSpotify);
                    householdAlbums.Add(createdSpotify);
                    albumById[createdSpotify.Id] = createdSpotify;
                    albumBySlug[createdSpotify.FolderSlug] = createdSpotify;
                    resolvedAlbumMap[entry.Id] = createdSpotify;
                    radiosCreated++;
                }
                else
                {
                    skippedMissingAudioAlbums++;
                    if (skippedMissingAudioAlbums <= 5)
                    {
                        warnings.Add($"Album „{entry.Title}“ ist nicht in deiner Mediathek vorhanden (Audiodateien sind im Backup nicht enthalten).");
                    }
                }
            }

            if (skippedMissingAudioAlbums > 5)
            {
                warnings.Add($"… sowie {skippedMissingAudioAlbums - 5} weitere nicht vorhandene Audio-Alben.");
            }

            await db.SaveChangesAsync(cancellationToken);
        }
        else
        {
            // Even if album metadata restore is disabled, build lookup map so device assignments/stats can still match existing albums.
            foreach (var entry in backupAlbums)
            {
                if (entry.Id != Guid.Empty && albumById.TryGetValue(entry.Id, out var byId))
                {
                    resolvedAlbumMap[entry.Id] = byId;
                }
                else if (!string.IsNullOrWhiteSpace(entry.FolderSlug) && albumBySlug.TryGetValue(entry.FolderSlug, out var bySlug))
                {
                    resolvedAlbumMap[entry.Id] = bySlug;
                }
            }
        }

        // Match backup devices -> local household devices
        var matchedPairs = MatchBackupDevices(backupDevices, householdDevices, explicitTargetDevice, out unmatchedDevices);
        devicesMatched = matchedPairs.Count;
        if (unmatchedDevices > 0)
        {
            warnings.Add(unmatchedDevices == 1
                ? "1 Box aus dem Backup konnte keiner gekoppelten Box zugeordnet werden."
                : $"{unmatchedDevices} Boxen aus dem Backup konnten keiner gekoppelten Box zugeordnet werden.");
        }

        var devicesWithRestoredAssignments = new HashSet<Guid>();
        var devicesWithRestoredStats = new HashSet<Guid>();

        foreach (var (backupDevice, localDevice) in matchedPairs)
        {
            if (options.RestoreDeviceConfig && backupDevice.Config is not null)
            {
                var configToApply = DeviceConfigDto.ParseOrDefault(backupDevice.Config.ToJson(), localDevice.Name);
                // Preserve local box name when explicitly mapping onto a different re-paired device.
                if (explicitTargetDevice is not null && backupDevice.Id != localDevice.Id)
                {
                    configToApply.DeviceName = localDevice.Name;
                }

                var configResult = await _commandService.UpdateConfigAsync(
                    householdId,
                    localDevice.Id,
                    configToApply,
                    cancellationToken);

                if (configResult.Succeeded)
                {
                    configsRestored++;
                }
                else
                {
                    warnings.Add($"Konfiguration für „{localDevice.Name}“ konnte nicht übernommen werden: {configResult.Message}");
                }
            }

            if (options.RestoreAlarms)
            {
                var restoredCount = await RestoreDeviceAlarmsAsync(
                    householdId,
                    localDevice.Id,
                    backupDevice.Alarms ?? new List<BackupAlarmEntryDto>(),
                    cancellationToken);
                alarmsRestored += restoredCount;
            }

            if (options.RestoreDeviceAssignmentsAndStats && backupDevice.DeviceAlbums is { Count: > 0 })
            {
                var existingLinks = await db.DeviceAlbums
                    .Where(da => da.DeviceId == localDevice.Id)
                    .ToListAsync(cancellationToken);
                var existingByAlbumId = existingLinks.ToDictionary(da => da.AlbumId);

                var jobsToEnqueue = new List<(Guid AlbumId, SyncJobType JobType, object Payload)>();

                foreach (var entry in backupDevice.DeviceAlbums)
                {
                    Album? targetAlbum = null;
                    if (resolvedAlbumMap.TryGetValue(entry.AlbumId, out var mapped))
                    {
                        targetAlbum = mapped;
                    }
                    else if (entry.AlbumId != Guid.Empty && albumById.TryGetValue(entry.AlbumId, out var direct))
                    {
                        targetAlbum = direct;
                    }
                    else if (!string.IsNullOrWhiteSpace(entry.FolderSlug) && albumBySlug.TryGetValue(entry.FolderSlug, out var slugMatch))
                    {
                        targetAlbum = slugMatch;
                    }

                    if (targetAlbum is null)
                    {
                        continue;
                    }

                    var normalizedTag = NfcUtils.NormalizeTagId(entry.TagId);
                    var normalizedStatsJson = NormalizeStatsJson(entry.Stats);
                    var now = DateTimeOffset.UtcNow;

                    if (!string.IsNullOrEmpty(normalizedTag))
                    {
                        var conflictingLink = existingLinks.FirstOrDefault(
                            da => da.AlbumId != targetAlbum.Id &&
                                  string.Equals(da.TagId, normalizedTag, StringComparison.Ordinal));
                        if (conflictingLink is not null)
                        {
                            conflictingLink.TagId = string.Empty;
                            conflictingLink.UpdatedAt = now;
                            await db.SaveChangesAsync(cancellationToken);
                        }
                    }

                    if (existingByAlbumId.TryGetValue(targetAlbum.Id, out var link))
                    {
                        link.TagId = normalizedTag;
                        link.SavedTrackIndex = Math.Max(0, entry.SavedTrackIndex);
                        link.SavedTimePos = Math.Max(0, entry.SavedTimePos);
                        link.StatsJson = normalizedStatsJson;
                        if (link.SyncStatus == DeviceAlbumSyncStatus.PendingDelete)
                        {
                            link.SyncStatus = DeviceAlbumSyncStatus.Pending;
                        }
                        link.UpdatedAt = now;

                        if (link.SyncStatus == DeviceAlbumSyncStatus.Synced || link.SyncedContentVersion > 0)
                        {
                            jobsToEnqueue.Add((
                                targetAlbum.Id,
                                SyncJobType.UpdateMeta,
                                new
                                {
                                    album_id = targetAlbum.Id.ToString("D"),
                                    folder_slug = targetAlbum.FolderSlug,
                                    meta_version = targetAlbum.MetaVersion,
                                    tag_id = link.TagId
                                }));
                        }
                    }
                    else
                    {
                        var newLink = new DeviceAlbum
                        {
                            DeviceId = localDevice.Id,
                            AlbumId = targetAlbum.Id,
                            TagId = normalizedTag,
                            SyncStatus = DeviceAlbumSyncStatus.Pending,
                            SyncProgressPercent = 0,
                            SavedTrackIndex = Math.Max(0, entry.SavedTrackIndex),
                            SavedTimePos = Math.Max(0, entry.SavedTimePos),
                            StatsJson = normalizedStatsJson,
                            UpdatedAt = now
                        };

                        db.DeviceAlbums.Add(newLink);
                        existingLinks.Add(newLink);
                        existingByAlbumId[targetAlbum.Id] = newLink;

                        jobsToEnqueue.Add((
                            targetAlbum.Id,
                            SyncJobType.DownloadAlbum,
                            new
                            {
                                album_id = targetAlbum.Id.ToString("D"),
                                folder_slug = targetAlbum.FolderSlug,
                                meta_version = targetAlbum.MetaVersion,
                                content_version = targetAlbum.ContentVersion
                            }));
                    }

                    assignmentsRestored++;
                    devicesWithRestoredAssignments.Add(localDevice.Id);
                    if (normalizedStatsJson != "{}")
                    {
                        devicesWithRestoredStats.Add(localDevice.Id);
                    }
                }

                await db.SaveChangesAsync(cancellationToken);

                foreach (var (albumId, jobType, payload) in jobsToEnqueue)
                {
                    await _syncQueue.EnqueueJobAsync(
                        localDevice.Id,
                        jobType,
                        payload,
                        albumId: albumId,
                        replacePendingOfSameType: true,
                        sendWakeupIfOnline: false,
                        cancellationToken: cancellationToken);
                }

                if (jobsToEnqueue.Count > 0)
                {
                    await _syncQueue.WakeDeviceIfPendingAsync(localDevice.Id, cancellationToken);
                }
            }
        }

        // Enqueue UpdateMeta / UpdateCover for synced devices holding updated albums
        if (metaUpdatedAlbumIds.Count > 0 || coverUpdatedAlbumIds.Count > 0)
        {
            var touchedIds = metaUpdatedAlbumIds.Union(coverUpdatedAlbumIds).ToHashSet();
            var linksToRefresh = await db.DeviceAlbums
                .AsNoTracking()
                .Include(da => da.Album)
                .Where(da => touchedIds.Contains(da.AlbumId) &&
                             da.Album.HouseholdId == householdId &&
                             da.SyncStatus != DeviceAlbumSyncStatus.PendingDelete &&
                             (da.SyncStatus == DeviceAlbumSyncStatus.Synced || da.SyncedContentVersion > 0))
                .ToListAsync(cancellationToken);

            var devicesToWake = new HashSet<Guid>();
            foreach (var link in linksToRefresh)
            {
                if (metaUpdatedAlbumIds.Contains(link.AlbumId))
                {
                    await _syncQueue.EnqueueJobAsync(
                        link.DeviceId,
                        SyncJobType.UpdateMeta,
                        new
                        {
                            album_id = link.AlbumId.ToString("D"),
                            folder_slug = link.Album.FolderSlug,
                            meta_version = link.Album.MetaVersion,
                            tag_id = link.TagId
                        },
                        albumId: link.AlbumId,
                        replacePendingOfSameType: true,
                        sendWakeupIfOnline: false,
                        cancellationToken: cancellationToken);
                    devicesToWake.Add(link.DeviceId);
                }

                if (coverUpdatedAlbumIds.Contains(link.AlbumId))
                {
                    await _syncQueue.EnqueueJobAsync(
                        link.DeviceId,
                        SyncJobType.UpdateCover,
                        new
                        {
                            album_id = link.AlbumId.ToString("D"),
                            folder_slug = link.Album.FolderSlug,
                            meta_version = link.Album.MetaVersion
                        },
                        albumId: link.AlbumId,
                        replacePendingOfSameType: true,
                        sendWakeupIfOnline: false,
                        cancellationToken: cancellationToken);
                    devicesToWake.Add(link.DeviceId);
                }
            }

            foreach (var deviceIdToWake in devicesToWake)
            {
                await _syncQueue.WakeDeviceIfPendingAsync(deviceIdToWake, cancellationToken);
            }
        }

        var eventTs = DateTimeOffset.UtcNow;
        if (albumsUpdated > 0 || radiosCreated > 0 || coversRestored > 0 || devicesWithRestoredAssignments.Count > 0)
        {
            _eventBus.Publish(new LibraryUpdatedEvent(householdId, Guid.Empty, null, eventTs));
        }

        foreach (var statsDeviceId in devicesWithRestoredStats)
        {
            _eventBus.Publish(new DeviceStatisticsUpdatedEvent(householdId, statsDeviceId, eventTs));
        }

        var summary = new BackupImportSummaryDto(
            devicesMatched,
            configsRestored,
            alarmsRestored,
            albumsUpdated,
            radiosCreated,
            coversRestored,
            assignmentsRestored,
            skippedMissingAudioAlbums,
            unmatchedDevices,
            warnings);

        var message = BuildImportSummaryMessage(summary);

        _logger.LogInformation(
            "Imported backup into household {HouseholdId}: devices={Devices}, configs={Configs}, alarms={Alarms}, albums={Albums}, radios={Radios}, covers={Covers}, assignments={Assignments}, skippedAudio={Skipped}",
            householdId,
            devicesMatched,
            configsRestored,
            alarmsRestored,
            albumsUpdated,
            radiosCreated,
            coversRestored,
            assignmentsRestored,
            skippedMissingAudioAlbums);

        return new BackupImportResult(true, message, summary, StatusCodes.Status200OK);
    }

    private async Task<int> RestoreDeviceAlarmsAsync(
        Guid householdId,
        Guid deviceId,
        IReadOnlyList<BackupAlarmEntryDto> incomingAlarms,
        CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var existingAlarms = await db.Alarms
            .Where(a => a.DeviceId == deviceId)
            .ToListAsync(cancellationToken);
        if (existingAlarms.Count > 0)
        {
            db.Alarms.RemoveRange(existingAlarms);
        }

        var now = DateTimeOffset.UtcNow;
        var addedAlarms = new List<Alarm>();

        foreach (var entry in incomingAlarms)
        {
            if (!TimeOnly.TryParseExact((entry.Time ?? string.Empty).Trim(), "HH:mm", out var parsedTime))
            {
                continue;
            }

            var cleanLabel = string.IsNullOrWhiteSpace(entry.Label) ? "Wecker" : entry.Label.Trim();
            if (cleanLabel.Length > 60) cleanLabel = cleanLabel[..60];

            var cleanWeekdays = (entry.Weekdays ?? Array.Empty<int>())
                .Where(d => d is >= 0 and <= 6)
                .Distinct()
                .OrderBy(d => d)
                .ToArray();

            var cleanSound = (entry.Sound ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(cleanSound) &&
                (cleanSound.Contains('/') || cleanSound.Contains('\\') || cleanSound.Contains("..") ||
                 !cleanSound.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase)))
            {
                cleanSound = string.Empty;
            }

            var alarm = new Alarm
            {
                Id = Guid.CreateVersion7(),
                DeviceId = deviceId,
                Time = parsedTime.ToString("HH:mm"),
                Label = cleanLabel,
                Enabled = entry.Enabled,
                WeekdaysJson = JsonSerializer.Serialize(cleanWeekdays),
                Sound = cleanSound,
                Volume = Math.Clamp(entry.Volume, 5, 100),
                FadeInSeconds = Math.Clamp(entry.FadeInSeconds, 0, 120),
                SnoozeMinutes = Math.Clamp(entry.SnoozeMinutes, 1, 30),
                MaxSnoozeCount = Math.Clamp(entry.MaxSnoozeCount, 0, 10),
                UpdatedAt = now
            };

            db.Alarms.Add(alarm);
            addedAlarms.Add(alarm);
        }

        await db.SaveChangesAsync(cancellationToken);

        var payload = new
        {
            alarms = addedAlarms
                .OrderBy(a => a.Time, StringComparer.Ordinal)
                .ThenBy(a => a.Label, StringComparer.OrdinalIgnoreCase)
                .Select(a => new
                {
                    id = a.Id.ToString("D"),
                    label = a.Label,
                    enabled = a.Enabled,
                    time = a.Time,
                    weekdays = ParseWeekdays(a.WeekdaysJson),
                    sound = a.Sound,
                    target_volume = a.Volume,
                    fade_in_seconds = a.FadeInSeconds,
                    snooze_minutes = a.SnoozeMinutes,
                    max_snooze_count = a.MaxSnoozeCount,
                    auto_stop_minutes = 15,
                    bypass_bedtime = true
                })
                .ToList()
        };

        _eventBus.Publish(new DeviceAlarmsUpdatedEvent(householdId, deviceId, now));

        if (_connectionManager.IsConnected(deviceId))
        {
            var ack = await _connectionManager.SendCommandAndWaitAckAsync(
                deviceId,
                DeviceEnvelope.CreateCommand(DeviceActions.ApplyAlarms, payload),
                CommandTimeout,
                cancellationToken);

            if (ack?.Ok == true)
            {
                await _syncQueue.CancelPendingJobsAsync(deviceId, null, SyncJobType.SyncAlarms, cancellationToken);
                return addedAlarms.Count;
            }
        }

        await _syncQueue.EnqueueJobAsync(
            deviceId,
            SyncJobType.SyncAlarms,
            payload,
            albumId: null,
            replacePendingOfSameType: true,
            sendWakeupIfOnline: false,
            cancellationToken: cancellationToken);

        return addedAlarms.Count;
    }

    private static List<(BackupDeviceEntryDto BackupDevice, Device LocalDevice)> MatchBackupDevices(
        IReadOnlyList<BackupDeviceEntryDto> backupDevices,
        IReadOnlyList<Device> householdDevices,
        Device? explicitTargetDevice,
        out int unmatchedDevices)
    {
        var matches = new List<(BackupDeviceEntryDto, Device)>();
        var usedLocalDeviceIds = new HashSet<Guid>();
        unmatchedDevices = 0;

        if (backupDevices.Count == 0 || householdDevices.Count == 0)
        {
            unmatchedDevices = backupDevices.Count;
            return matches;
        }

        // Single-device backup mapped directly onto explicitly selected device (ideal after SD card replacement / re-pairing)
        if (explicitTargetDevice is not null && backupDevices.Count == 1)
        {
            matches.Add((backupDevices[0], explicitTargetDevice));
            return matches;
        }

        foreach (var backupDevice in backupDevices)
        {
            var local = householdDevices.FirstOrDefault(d => !usedLocalDeviceIds.Contains(d.Id) && d.Id == backupDevice.Id)
                ?? (!string.IsNullOrWhiteSpace(backupDevice.HardwareId)
                    ? householdDevices.FirstOrDefault(d =>
                        !usedLocalDeviceIds.Contains(d.Id) &&
                        string.Equals(d.HardwareId, backupDevice.HardwareId, StringComparison.OrdinalIgnoreCase))
                    : null)
                ?? (!string.IsNullOrWhiteSpace(backupDevice.Name)
                    ? householdDevices.FirstOrDefault(d =>
                        !usedLocalDeviceIds.Contains(d.Id) &&
                        string.Equals(d.Name, backupDevice.Name, StringComparison.OrdinalIgnoreCase))
                    : null);

            if (local is not null)
            {
                usedLocalDeviceIds.Add(local.Id);
                matches.Add((backupDevice, local));
            }
            else
            {
                unmatchedDevices++;
            }
        }

        return matches;
    }

    private static async Task<bool> TryRestoreCoverFromArchiveAsync(
        Guid householdId,
        Album album,
        string? coverEntry,
        IReadOnlyDictionary<string, byte[]> coverPayloads,
        string rootPath,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(coverEntry) ||
            !coverPayloads.TryGetValue(coverEntry, out var rawBytes) ||
            rawBytes.Length == 0)
        {
            return false;
        }

        ProcessedCoverImage processed;
        try
        {
            await using var imageStream = new MemoryStream(rawBytes, writable: false);
            processed = await CoverImageProcessor.ProcessToSquareJpegAsync(imageStream, cancellationToken);
        }
        catch (InvalidDataException)
        {
            return false;
        }

        await WriteCoverToAlbumAsync(householdId, album, processed, rootPath, cancellationToken);
        return true;
    }

    private static async Task WriteCoverToAlbumAsync(
        Guid householdId,
        Album album,
        ProcessedCoverImage processed,
        string rootPath,
        CancellationToken cancellationToken)
    {
        var coverRelKey = LibraryService.GetAlbumCoverRelativeKey(householdId, album.Id);
        if (!AnnouncementService.TryResolvePathWithinRoot(rootPath, coverRelKey, out var coverFullPath))
        {
            return;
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

        album.CoverStorageKey = coverRelKey;
        album.ManifestJson = JsonSerializer.Serialize(manifest, DeviceJsonOptions.SnakeCase);
        album.TotalBytes = manifest.Files.Sum(f => f.Size);
    }

    private static List<RadioStationDto> SanitizeRadioStations(
        IReadOnlyList<RadioStationDto>? stations,
        string? fallbackStreamUrl)
    {
        var list = new List<RadioStationDto>();
        if (stations is not null)
        {
            foreach (var station in stations)
            {
                var url = (station.StreamUrl ?? string.Empty).Trim();
                if (IsValidHttpUrl(url))
                {
                    list.Add(new RadioStationDto
                    {
                        Name = string.IsNullOrWhiteSpace(station.Name) ? $"Sender {list.Count + 1}" : station.Name.Trim(),
                        StreamUrl = url,
                        Subtitle = (station.Subtitle ?? string.Empty).Trim()
                    });
                }
            }
        }

        if (list.Count == 0 && IsValidHttpUrl(fallbackStreamUrl))
        {
            list.Add(new RadioStationDto
            {
                Name = "Webradio",
                StreamUrl = fallbackStreamUrl!.Trim(),
                Subtitle = string.Empty
            });
        }

        return list;
    }

    private static List<AlbumTrackDto> SanitizeTracks(IReadOnlyList<AlbumTrackDto> tracks)
    {
        return tracks
            .Where(t => !string.IsNullOrWhiteSpace(t.File))
            .Select(t => new AlbumTrackDto
            {
                File = Path.GetFileName(t.File.Trim()),
                Title = string.IsNullOrWhiteSpace(t.Title) ? Path.GetFileNameWithoutExtension(t.File.Trim()) : t.Title.Trim(),
                Duration = Math.Max(0, Math.Round(t.Duration, 2))
            })
            .ToList();
    }

    private static bool IsValidHttpUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    private static string EnsureUniqueSlug(string baseSlug, IEnumerable<string> existingSlugs)
    {
        var used = new HashSet<string>(existingSlugs, StringComparer.OrdinalIgnoreCase);
        var clean = string.IsNullOrWhiteSpace(baseSlug) ? "radio" : baseSlug.Trim();
        if (clean.Length > 220) clean = clean[..220];
        if (!used.Contains(clean))
        {
            return clean;
        }

        for (var i = 2; i < 1000; i++)
        {
            var candidate = $"{clean}-{i}";
            if (!used.Contains(candidate))
            {
                return candidate;
            }
        }

        return $"{clean}-{Guid.NewGuid():N}"[..Math.Min(250, clean.Length + 9)];
    }

    private static string BuildImportSummaryMessage(BackupImportSummaryDto summary)
    {
        var parts = new List<string>();
        if (summary.ConfigsRestored > 0) parts.Add(summary.ConfigsRestored == 1 ? "1 Einstellung" : $"{summary.ConfigsRestored} Einstellungen");
        if (summary.AlarmsRestored > 0) parts.Add($"{summary.AlarmsRestored} Wecker");
        if (summary.AlbumsUpdated > 0) parts.Add(summary.AlbumsUpdated == 1 ? "1 Album" : $"{summary.AlbumsUpdated} Alben");
        if (summary.RadiosCreated > 0) parts.Add(summary.RadiosCreated == 1 ? "1 Webradio" : $"{summary.RadiosCreated} Webradios");
        if (summary.CoversRestored > 0) parts.Add($"{summary.CoversRestored} Cover");
        if (summary.AssignmentsRestored > 0) parts.Add(summary.AssignmentsRestored == 1 ? "1 Kachel-Zuordnung" : $"{summary.AssignmentsRestored} Kachel-Zuordnungen");

        if (parts.Count == 0)
        {
            return "Backup wurde geprüft – es gab keine passenden Elemente zum Wiederherstellen.";
        }

        return $"Backup erfolgreich wiederhergestellt: {string.Join(", ", parts)}.";
    }

    private static async Task WriteJsonEntryAsync<T>(
        ZipArchive archive,
        string entryName,
        T value,
        CancellationToken cancellationToken)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        await using var stream = entry.Open();
        await JsonSerializer.SerializeAsync(stream, value, PrettySnakeJsonOptions, cancellationToken);
    }

    private static async Task<T?> ReadJsonEntryAsync<T>(ZipArchiveEntry entry, CancellationToken cancellationToken)
    {
        var bytes = await ReadBytesWithLimitAsync(entry, MaxSingleEntryUncompressedBytes, cancellationToken);
        var span = bytes.AsSpan();
        // Strip optional UTF-8 BOM so manually edited JSON files on Windows import cleanly.
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
        {
            span = span[3..];
        }
        return JsonSerializer.Deserialize<T>(span, PrettySnakeJsonOptions);
    }

    private static async Task<byte[]> ReadBytesWithLimitAsync(
        ZipArchiveEntry entry,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        await using var entryStream = entry.Open();
        using var ms = new MemoryStream();
        await CopyWithLimitAsync(entryStream, ms, maxBytes, cancellationToken);
        return ms.ToArray();
    }

    private static async Task CopyWithLimitAsync(
        Stream source,
        Stream destination,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            total += read;
            if (total > maxBytes)
            {
                throw new InvalidDataException($"Datei überschreitet das zulässige Limit ({QuotaService.FormatBytes(maxBytes)}).");
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
    }

    private static bool IsSafeZipEntryPath(string fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName))
        {
            return false;
        }

        if (fullName.StartsWith('/') || fullName.StartsWith('\\') || fullName.Contains(':'))
        {
            return false;
        }

        var normalized = fullName.Replace('\\', '/');
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return !segments.Any(s => s is "." or "..");
    }

    private static string BuildSafeFileSlug(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var lower = value.Trim().ToLowerInvariant()
            .Replace("ä", "ae")
            .Replace("ö", "oe")
            .Replace("ü", "ue")
            .Replace("ß", "ss");
        var slug = FileNameSlugRegex().Replace(lower, "-").Trim('-');
        if (slug.Length > 40)
        {
            slug = slug[..40].Trim('-');
        }

        return string.IsNullOrEmpty(slug) ? fallback : slug;
    }

    private static int[] ParseWeekdays(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Array.Empty<int>();
        }

        try
        {
            var days = JsonSerializer.Deserialize<int[]>(json);
            return days?.Where(d => d is >= 0 and <= 6).Distinct().OrderBy(d => d).ToArray()
                ?? Array.Empty<int>();
        }
        catch (JsonException)
        {
            return Array.Empty<int>();
        }
    }

    private static JsonElement? ParseJsonElementOrNull(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Trim() == "{}")
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string NormalizeStatsJson(JsonElement? stats)
    {
        if (!stats.HasValue || stats.Value.ValueKind != JsonValueKind.Object)
        {
            return "{}";
        }

        return JsonSerializer.Serialize(stats.Value);
    }
}
