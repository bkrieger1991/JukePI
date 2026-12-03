using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CliWrap;
using CliWrap.Buffered;
using JukePI.Shared.Dtos;
using JukePI.Shared.Json;
using JukePI.Shared.Protocol;
using JukePI.Shared.Utils;
using JukePI.WebApp.Data;
using JukePI.WebApp.Data.Entities;
using JukePI.WebApp.Options;
using JukePI.WebApp.Realtime;
using JukePI.WebApp.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace JukePI.WebApp.Media;

public sealed record UploadInitResult(
    bool Succeeded,
    string Message,
    Guid? SessionId = null,
    int ChunkSizeBytes = MediaPackagerService.DefaultChunkSizeBytes,
    int HttpStatusCode = StatusCodes.Status200OK);

public sealed record TargetDeviceAssignmentInput(
    Guid DeviceId,
    string? TagId = null,
    bool ForceReassignTag = false);

public sealed record CommitUploadedAlbumRequest(
    string Title,
    string Artist,
    bool Audiobook,
    bool NormalizeReplayGain,
    bool SplitM4bChapters,
    IReadOnlyList<AlbumTrackDto>? Tracks = null,
    string? CoverImageUrl = null,
    byte[]? CustomCoverBytes = null,
    IReadOnlyList<TargetDeviceAssignmentInput>? TargetDevices = null);

public sealed record CreateRadioAlbumRequest(
    string Title,
    string Subtitle,
    IReadOnlyList<RadioStationDto> Stations,
    string? CoverImageUrl = null,
    byte[]? CustomCoverBytes = null,
    IReadOnlyList<TargetDeviceAssignmentInput>? TargetDevices = null);

public sealed record CreateSpotifyAlbumRequest(
    string Title,
    string Artist,
    string SpotifyUriOrUrl,
    string? CoverImageUrl = null,
    byte[]? CustomCoverBytes = null,
    IReadOnlyList<TargetDeviceAssignmentInput>? TargetDevices = null);

public sealed record PackageAlbumResult(
    bool Succeeded,
    string Message,
    Guid? AlbumId = null,
    long TotalBytes = 0,
    int HttpStatusCode = StatusCodes.Status200OK);

public sealed record ImporterCommitResult(
    bool Succeeded,
    string Message,
    Guid? AlbumId = null,
    string? Title = null,
    long TotalBytes = 0,
    int AssignedDevices = 0,
    IReadOnlyList<string>? Warnings = null,
    int HttpStatusCode = StatusCodes.Status200OK)
{
    public IReadOnlyList<string> Warnings { get; init; } = Warnings ?? Array.Empty<string>();
}

public interface IMediaPackagerService
{
    Task<UploadInitResult> InitUploadSessionAsync(
        Guid householdId,
        UploadInitRequest request,
        CancellationToken cancellationToken = default);

    Task<(bool Succeeded, string Message, int StatusCode)> WriteChunkAsync(
        Guid householdId,
        Guid sessionId,
        int fileIndex,
        int chunkIndex,
        Stream chunkStream,
        CancellationToken cancellationToken = default);

    Task<(bool Succeeded, string Message, UploadInspectResult? Result, int StatusCode)> CompleteUploadAndInspectAsync(
        Guid householdId,
        Guid sessionId,
        CancellationToken cancellationToken = default);

    Task<bool> CancelUploadSessionAsync(
        Guid householdId,
        Guid sessionId,
        CancellationToken cancellationToken = default);

    Task<string?> TryGetSessionPreviewCoverPathAsync(
        Guid householdId,
        Guid sessionId,
        CancellationToken cancellationToken = default);

    Task<PackageAlbumResult> CommitUploadSessionAsync(
        Guid householdId,
        Guid sessionId,
        CommitUploadedAlbumRequest request,
        CancellationToken cancellationToken = default);

    Task<ImporterCommitResult> CommitPrePackagedImporterSessionAsync(
        Guid householdId,
        Guid sessionId,
        ImporterCommitRequest request,
        CancellationToken cancellationToken = default);

    Task<PackageAlbumResult> CreateRadioAlbumAsync(
        Guid householdId,
        CreateRadioAlbumRequest request,
        CancellationToken cancellationToken = default);

    Task<PackageAlbumResult> CreateSpotifyAlbumAsync(
        Guid householdId,
        CreateSpotifyAlbumRequest request,
        CancellationToken cancellationToken = default);
}

public sealed partial class MediaPackagerService : IMediaPackagerService
{
    public const int DefaultChunkSizeBytes = 5 * 1024 * 1024; // 5 MiB
    public const int UploadSessionTtlHours = 4;
    private const string SessionMetaFileName = "_session.json";

    private static readonly HashSet<string> AllowedUploadExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".ogg", ".flac", ".wav", ".m4a", ".m4b",
        ".jpg", ".jpeg", ".png", ".webp",
        ".json"
    };

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".ogg", ".flac", ".wav", ".m4a", ".m4b"
    };

    [GeneratedRegex(@"[^a-z0-9]+")]
    private static partial Regex SlugInvalidCharsRegex();

    [GeneratedRegex(@"[<>:""/\\|?*\x00-\x1F]+")]
    private static partial Regex UnsafeFileCharsRegex();

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IQuotaService _quotaService;
    private readonly ILibraryService _libraryService;
    private readonly IUploadInspectService _inspectService;
    private readonly IReplayGainService _replayGainService;
    private readonly ICoverLookupService _coverLookupService;
    private readonly IDeviceEventBus _eventBus;
    private readonly StorageOptions _storageOptions;
    private readonly MediaOptions _mediaOptions;
    private readonly ILogger<MediaPackagerService> _logger;

    public MediaPackagerService(
        IDbContextFactory<AppDbContext> dbFactory,
        IQuotaService quotaService,
        ILibraryService libraryService,
        IUploadInspectService inspectService,
        IReplayGainService replayGainService,
        ICoverLookupService coverLookupService,
        IDeviceEventBus eventBus,
        IOptions<StorageOptions> storageOptions,
        IOptions<MediaOptions> mediaOptions,
        ILogger<MediaPackagerService> logger)
    {
        _dbFactory = dbFactory;
        _quotaService = quotaService;
        _libraryService = libraryService;
        _inspectService = inspectService;
        _replayGainService = replayGainService;
        _coverLookupService = coverLookupService;
        _eventBus = eventBus;
        _storageOptions = storageOptions.Value;
        _mediaOptions = mediaOptions.Value;
        _logger = logger;
    }

    public async Task<UploadInitResult> InitUploadSessionAsync(
        Guid householdId,
        UploadInitRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.Files is null || request.Files.Count == 0)
        {
            return new UploadInitResult(false, "Bitte wähle mindestens eine Datei zum Hochladen aus.", HttpStatusCode: StatusCodes.Status400BadRequest);
        }

        if (request.Files.Count > 250)
        {
            return new UploadInitResult(false, "Es können maximal 250 Dateien pro Upload-Vorgang hochgeladen werden.", HttpStatusCode: StatusCodes.Status400BadRequest);
        }

        var normalizedFiles = new List<SessionFileMeta>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long totalExpectedBytes = 0;
        var hasAudio = false;

        foreach (var file in request.Files)
        {
            var cleanName = Path.GetFileName((file.Name ?? string.Empty).Replace('\\', '/').Trim());
            if (string.IsNullOrWhiteSpace(cleanName) || cleanName.StartsWith('.') || cleanName.Contains("..", StringComparison.Ordinal))
            {
                return new UploadInitResult(false, $"Ungültiger Dateiname: {file.Name}", HttpStatusCode: StatusCodes.Status400BadRequest);
            }

            var ext = Path.GetExtension(cleanName);
            if (!AllowedUploadExtensions.Contains(ext))
            {
                return new UploadInitResult(
                    false,
                    $"Nicht unterstütztes Dateiformat: {cleanName}. Erlaubt sind MP3, M4A, M4B, OGG, FLAC, WAV und Cover-Bilder.",
                    HttpStatusCode: StatusCodes.Status400BadRequest);
            }

            if (file.Size < 0)
            {
                return new UploadInitResult(false, $"Ungültige Dateigröße für {cleanName}.", HttpStatusCode: StatusCodes.Status400BadRequest);
            }

            // Allow large .m4b audiobooks (e.g. 400 MB) up to MaxUploadSessionBytes while enforcing MaxSingleFileBytes for other files.
            var singleLimit = string.Equals(ext, ".m4b", StringComparison.OrdinalIgnoreCase)
                ? _storageOptions.MaxUploadSessionBytes
                : _storageOptions.MaxSingleFileBytes;
            if (file.Size > singleLimit)
            {
                return new UploadInitResult(
                    false,
                    $"Datei „{cleanName}“ überschreitet das Limit von {QuotaService.FormatBytes(singleLimit)}.",
                    HttpStatusCode: StatusCodes.Status400BadRequest);
            }

            if (file.ChunkCount <= 0 || file.ChunkCount > 2000)
            {
                return new UploadInitResult(false, $"Ungültige Dateiaufteilung für {cleanName}.", HttpStatusCode: StatusCodes.Status400BadRequest);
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

        if (!hasAudio)
        {
            return new UploadInitResult(
                false,
                "Die Auswahl enthält keine unterstützte Audiodatei (.mp3, .m4a, .m4b, .ogg, .flac, .wav).",
                HttpStatusCode: StatusCodes.Status400BadRequest);
        }

        if (totalExpectedBytes > _storageOptions.MaxUploadSessionBytes)
        {
            return new UploadInitResult(
                false,
                $"Gesamtgröße ({QuotaService.FormatBytes(totalExpectedBytes)}) überschreitet das Upload-Limit von {QuotaService.FormatBytes(_storageOptions.MaxUploadSessionBytes)}.",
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
            ExpiresAt = now.AddHours(UploadSessionTtlHours),
            CreatedAt = now
        };

        var reservation = await _quotaService.ReserveForUploadSessionAsync(session, cancellationToken);
        if (!reservation.Succeeded)
        {
            return new UploadInitResult(
                false,
                reservation.ErrorMessage ?? "Speicherlimit überschritten.",
                HttpStatusCode: StatusCodes.Status409Conflict);
        }

        var rootPath = AnnouncementService.ResolveStorageRootPath(_storageOptions.RootPath);
        if (!AnnouncementService.TryResolvePathWithinRoot(rootPath, tempRelPath, out var sessionFullDir))
        {
            await CancelUploadSessionAsync(householdId, sessionId, cancellationToken);
            return new UploadInitResult(false, "Interner Upload-Pfad ungültig.", HttpStatusCode: StatusCodes.Status500InternalServerError);
        }

        Directory.CreateDirectory(Path.Combine(sessionFullDir, "chunks"));
        Directory.CreateDirectory(Path.Combine(sessionFullDir, "files"));

        var meta = new SessionMetaFile(
            FolderName: (request.FolderName ?? string.Empty).Trim(),
            Files: normalizedFiles);
        var metaJson = JsonSerializer.Serialize(meta, DeviceJsonOptions.SnakeCase);
        await File.WriteAllTextAsync(Path.Combine(sessionFullDir, SessionMetaFileName), metaJson, cancellationToken);

        return new UploadInitResult(true, "Upload-Sitzung gestartet.", sessionId, DefaultChunkSizeBytes, StatusCodes.Status200OK);
    }

    public async Task<(bool Succeeded, string Message, int StatusCode)> WriteChunkAsync(
        Guid householdId,
        Guid sessionId,
        int fileIndex,
        int chunkIndex,
        Stream chunkStream,
        CancellationToken cancellationToken = default)
    {
        if (fileIndex < 0 || chunkIndex < 0)
        {
            return (false, "Ungültiger Datei- oder Chunk-Index.", StatusCodes.Status400BadRequest);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var session = await db.UploadSessions.FirstOrDefaultAsync(
            u => u.Id == sessionId && u.HouseholdId == householdId,
            cancellationToken);

        if (session is null)
        {
            return (false, "Upload-Sitzung nicht gefunden.", StatusCodes.Status404NotFound);
        }

        if (session.Status != UploadSessionStatus.Open || session.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            return (false, "Upload-Sitzung ist abgelaufen oder bereits abgeschlossen.", StatusCodes.Status410Gone);
        }

        var rootPath = AnnouncementService.ResolveStorageRootPath(_storageOptions.RootPath);
        if (!AnnouncementService.TryResolvePathWithinRoot(rootPath, session.TempPath, out var sessionDir))
        {
            return (false, "Ungültiger Upload-Speicherpfad.", StatusCodes.Status500InternalServerError);
        }

        var meta = await LoadSessionMetaAsync(sessionDir, cancellationToken);
        if (meta is null || fileIndex >= meta.Files.Count || chunkIndex >= meta.Files[fileIndex].ChunkCount)
        {
            return (false, "Datei- oder Chunk-Index außerhalb der Upload-Sitzung.", StatusCodes.Status400BadRequest);
        }

        var chunkDir = Path.Combine(sessionDir, "chunks", fileIndex.ToString(CultureInfo.InvariantCulture));
        Directory.CreateDirectory(chunkDir);
        var chunkPath = Path.Combine(chunkDir, $"{chunkIndex:D6}.part");
        var tmpPath = $"{chunkPath}.{Guid.NewGuid():N}.tmp";

        long written = 0;
        var maxChunk = Math.Max(DefaultChunkSizeBytes, _storageOptions.UploadChunkMaxBytes);
        try
        {
            await using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
            {
                var buffer = new byte[64 * 1024];
                int read;
                while ((read = await chunkStream.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    written += read;
                    if (written > maxChunk)
                    {
                        throw new InvalidDataException($"Chunk überschreitet das Limit von {QuotaService.FormatBytes(maxChunk)}.");
                    }
                    await fs.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
                await fs.FlushAsync(cancellationToken);
            }

            File.Move(tmpPath, chunkPath, overwrite: true);
        }
        catch (InvalidDataException ex)
        {
            TryDeleteFileQuietly(tmpPath);
            return (false, ex.Message, StatusCodes.Status400BadRequest);
        }
        catch
        {
            TryDeleteFileQuietly(tmpPath);
            throw;
        }

        session.ReceivedBytes += written;
        await db.SaveChangesAsync(cancellationToken);

        return (true, "Chunk gespeichert.", StatusCodes.Status200OK);
    }

    public async Task<(bool Succeeded, string Message, UploadInspectResult? Result, int StatusCode)> CompleteUploadAndInspectAsync(
        Guid householdId,
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var session = await db.UploadSessions.FirstOrDefaultAsync(
            u => u.Id == sessionId && u.HouseholdId == householdId,
            cancellationToken);

        if (session is null)
        {
            return (false, "Upload-Sitzung nicht gefunden.", null, StatusCodes.Status404NotFound);
        }

        if (session.Status != UploadSessionStatus.Open || session.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            return (false, "Upload-Sitzung ist abgelaufen oder bereits abgeschlossen.", null, StatusCodes.Status410Gone);
        }

        var rootPath = AnnouncementService.ResolveStorageRootPath(_storageOptions.RootPath);
        if (!AnnouncementService.TryResolvePathWithinRoot(rootPath, session.TempPath, out var sessionDir))
        {
            return (false, "Ungültiger Upload-Speicherpfad.", null, StatusCodes.Status500InternalServerError);
        }

        var meta = await LoadSessionMetaAsync(sessionDir, cancellationToken);
        if (meta is null || meta.Files.Count == 0)
        {
            return (false, "Upload-Metadaten fehlen.", null, StatusCodes.Status400BadRequest);
        }

        var filesDir = Path.Combine(sessionDir, "files");
        Directory.CreateDirectory(filesDir);
        long assembledTotal = 0;

        for (var fileIdx = 0; fileIdx < meta.Files.Count; fileIdx++)
        {
            var descriptor = meta.Files[fileIdx];
            var targetFilePath = Path.Combine(filesDir, descriptor.Name);
            var chunkDir = Path.Combine(sessionDir, "chunks", fileIdx.ToString(CultureInfo.InvariantCulture));

            // Allow idempotent re-inspect if chunks were already assembled.
            if (!File.Exists(targetFilePath))
            {
                await using var output = new FileStream(targetFilePath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
                for (var chunkIdx = 0; chunkIdx < descriptor.ChunkCount; chunkIdx++)
                {
                    var chunkPath = Path.Combine(chunkDir, $"{chunkIdx:D6}.part");
                    if (!File.Exists(chunkPath))
                    {
                        return (
                            false,
                            $"Unvollständiger Upload bei „{descriptor.Name}“. Bitte versuche es erneut.",
                            null,
                            StatusCodes.Status400BadRequest);
                    }

                    await using var input = new FileStream(chunkPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
                    await input.CopyToAsync(output, cancellationToken);
                }
                await output.FlushAsync(cancellationToken);
            }

            var actualSize = new FileInfo(targetFilePath).Length;
            if (descriptor.Size > 0 && actualSize != descriptor.Size)
            {
                return (
                    false,
                    $"Datei „{descriptor.Name}“ wurde unvollständig übertragen. Bitte versuche es erneut.",
                    null,
                    StatusCodes.Status400BadRequest);
            }

            assembledTotal += actualSize;
        }

        // Remove raw chunks directory once all files are safely assembled.
        var chunksRoot = Path.Combine(sessionDir, "chunks");
        if (Directory.Exists(chunksRoot))
        {
            try { Directory.Delete(chunksRoot, recursive: true); } catch { }
        }

        session.ReceivedBytes = assembledTotal;
        await db.SaveChangesAsync(cancellationToken);

        var inspectResult = await _inspectService.InspectDirectoryAsync(
            sessionId,
            sessionDir,
            filesDir,
            meta.FolderName,
            cancellationToken);

        return (true, "Upload abgeschlossen und analysiert.", inspectResult, StatusCodes.Status200OK);
    }

    public async Task<bool> CancelUploadSessionAsync(
        Guid householdId,
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var session = await db.UploadSessions.FirstOrDefaultAsync(
            u => u.Id == sessionId && u.HouseholdId == householdId,
            cancellationToken);

        if (session is null)
        {
            return false;
        }

        if (session.Status == UploadSessionStatus.Open)
        {
            session.Status = UploadSessionStatus.Cancelled;
            await db.SaveChangesAsync(cancellationToken);
        }

        var rootPath = AnnouncementService.ResolveStorageRootPath(_storageOptions.RootPath);
        if (AnnouncementService.TryResolvePathWithinRoot(rootPath, session.TempPath, out var sessionDir) &&
            Directory.Exists(sessionDir))
        {
            try { Directory.Delete(sessionDir, recursive: true); } catch { }
        }

        return true;
    }

    public async Task<string?> TryGetSessionPreviewCoverPathAsync(
        Guid householdId,
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var session = await db.UploadSessions
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == sessionId && u.HouseholdId == householdId, cancellationToken);

        if (session is null)
        {
            return null;
        }

        var rootPath = AnnouncementService.ResolveStorageRootPath(_storageOptions.RootPath);
        if (!AnnouncementService.TryResolvePathWithinRoot(rootPath, session.TempPath, out var sessionDir))
        {
            return null;
        }

        var previewPath = Path.Combine(sessionDir, UploadInspectService.PreviewCoverFileName);
        return File.Exists(previewPath) ? previewPath : null;
    }

    public async Task<PackageAlbumResult> CommitUploadSessionAsync(
        Guid householdId,
        Guid sessionId,
        CommitUploadedAlbumRequest request,
        CancellationToken cancellationToken = default)
    {
        var cleanTitle = (request.Title ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(cleanTitle))
        {
            return new PackageAlbumResult(false, "Bitte gib einen Album-Titel ein.", HttpStatusCode: StatusCodes.Status400BadRequest);
        }
        var cleanArtist = string.IsNullOrWhiteSpace(request.Artist) ? "Unbekannter Künstler" : request.Artist.Trim();

        UploadSession? session;
        await using (var db = await _dbFactory.CreateDbContextAsync(cancellationToken))
        {
            session = await db.UploadSessions
                .AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == sessionId && u.HouseholdId == householdId, cancellationToken);
        }

        if (session is null || session.Status != UploadSessionStatus.Open)
        {
            return new PackageAlbumResult(false, "Upload-Vorgang abgelaufen oder bereits abgeschlossen.", HttpStatusCode: StatusCodes.Status404NotFound);
        }

        var rootPath = AnnouncementService.ResolveStorageRootPath(_storageOptions.RootPath);
        if (!AnnouncementService.TryResolvePathWithinRoot(rootPath, session.TempPath, out var sessionDir))
        {
            return new PackageAlbumResult(false, "Upload-Speicherpfad ungültig.", HttpStatusCode: StatusCodes.Status500InternalServerError);
        }

        var filesDir = Path.Combine(sessionDir, "files");
        if (!Directory.Exists(filesDir))
        {
            return new PackageAlbumResult(false, "Hochgeladene Dateien wurden noch nicht zusammengesetzt.", HttpStatusCode: StatusCodes.Status400BadRequest);
        }

        var albumId = Guid.CreateVersion7();
        var albumRelDir = LibraryService.GetAlbumRelativeDir(householdId, albumId);
        if (!AnnouncementService.TryResolvePathWithinRoot(rootPath, albumRelDir, out var albumFullDir))
        {
            return new PackageAlbumResult(false, "Album-Speicherpfad ungültig.", HttpStatusCode: StatusCodes.Status500InternalServerError);
        }

        Directory.CreateDirectory(albumFullDir);

        try
        {
            // 1. Package audio files (handling optional .m4b chapter split or .m4b -> .m4a rename for Pi compatibility)
            var sourceAudioFiles = Directory.EnumerateFiles(filesDir)
                .Where(p => AudioExtensions.Contains(Path.GetExtension(p)))
                .OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (sourceAudioFiles.Count == 0)
            {
                throw new InvalidDataException("Im Upload wurden keine Audiodateien gefunden.");
            }

            var customTitlesBySource = (request.Tracks ?? Array.Empty<AlbumTrackDto>())
                .Where(t => !string.IsNullOrWhiteSpace(t.File))
                .GroupBy(t => Path.GetFileName(t.File.Trim()), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            var finalTracks = new List<AlbumTrackDto>();
            var trackIndex = 1;

            foreach (var srcPath in sourceAudioFiles)
            {
                var srcName = Path.GetFileName(srcPath);
                var ext = Path.GetExtension(srcName).ToLowerInvariant();

                if (ext == ".m4b" && request.SplitM4bChapters)
                {
                    var chapters = await ((UploadInspectService)_inspectService).ProbeM4bChaptersAsync(srcPath, cancellationToken);
                    if (chapters.Count > 1)
                    {
                        var splitOk = await SplitM4bChaptersAsync(srcPath, albumFullDir, chapters, finalTracks, cancellationToken);
                        if (splitOk)
                        {
                            trackIndex = finalTracks.Count + 1;
                            continue;
                        }
                    }
                }

                // .m4b is an MP4 audio container identical to .m4a; Pi LibraryScanner expects .m4a/.mp3/.ogg/.flac/.wav
                var targetExt = ext == ".m4b" ? ".m4a" : ext;
                var displayTitle = customTitlesBySource.TryGetValue(srcName, out var customMeta) && !string.IsNullOrWhiteSpace(customMeta.Title)
                    ? customMeta.Title.Trim()
                    : UploadInspectService.DeriveTrackTitleFromFileName(srcName);

                var safeBase = SanitizeOutputFileName(displayTitle);
                var destName = $"{trackIndex:D2} - {safeBase}{targetExt}";
                var destPath = Path.Combine(albumFullDir, destName);
                File.Copy(srcPath, destPath, overwrite: true);

                var duration = customMeta?.Duration ?? ReadDurationSafe(destPath);
                finalTracks.Add(new AlbumTrackDto
                {
                    File = destName,
                    Title = displayTitle,
                    Duration = Math.Round(Math.Max(0, duration), 2)
                });
                trackIndex++;
            }

            // 2. Process cover art (custom upload > online URL > session preview > fallback)
            var coverImage = await ResolveCoverImageAsync(
                request.CustomCoverBytes,
                request.CoverImageUrl,
                Path.Combine(sessionDir, UploadInspectService.PreviewCoverFileName),
                cleanTitle,
                cleanArtist,
                isRadio: false,
                cancellationToken);

            var coverDestPath = Path.Combine(albumFullDir, "cover.jpg");
            await File.WriteAllBytesAsync(coverDestPath, coverImage.JpegBytes, cancellationToken);

            // 3. Optional ReplayGain 2.0 normalization (-18.0 LUFS)
            if (request.NormalizeReplayGain)
            {
                var normResult = await _replayGainService.NormalizeAlbumDirectoryAsync(
                    albumFullDir,
                    ReplayGainService.DefaultTargetLufs,
                    skipIfTagged: false,
                    cancellationToken);

                if (normResult.Errors.Count > 0)
                {
                    _logger.LogDebug(
                        "ReplayGain normalization for album {AlbumId} had warnings: {Warnings}",
                        albumId,
                        string.Join("; ", normResult.Errors));
                }
            }

            // 4. Compute SHA-256 manifest & exact TotalBytes after packaging/tagging
            var manifest = await ComputeDirectoryManifestAsync(albumFullDir, cancellationToken);
            var totalBytes = manifest.Files.Sum(f => f.Size);
            var folderSlug = await AllocateUniqueFolderSlugAsync(householdId, cleanArtist, cleanTitle, albumId, isRadio: false, cancellationToken);

            var now = DateTimeOffset.UtcNow;
            var album = new Album
            {
                Id = albumId,
                HouseholdId = householdId,
                FolderSlug = folderSlug,
                MediaType = AlbumMediaType.Album,
                Title = cleanTitle[..Math.Min(cleanTitle.Length, 300)],
                Artist = cleanArtist[..Math.Min(cleanArtist.Length, 300)],
                Audiobook = request.Audiobook,
                TracksJson = JsonSerializer.Serialize(finalTracks, DeviceJsonOptions.SnakeCase),
                CoverStorageKey = LibraryService.GetAlbumCoverRelativeKey(householdId, albumId),
                ManifestJson = JsonSerializer.Serialize(manifest, DeviceJsonOptions.SnakeCase),
                TotalBytes = totalBytes,
                MetaVersion = 1,
                ContentVersion = 1,
                CreatedAt = now,
                UpdatedAt = now
            };

            // 5. Commit album atomically with 5-GiB quota enforcement and release upload reservation
            var committed = await _quotaService.CommitAlbumAsync(album, releaseUploadSessionId: sessionId, cancellationToken);
            if (!committed.Succeeded)
            {
                TryDeleteDirectoryQuietly(albumFullDir);
                return new PackageAlbumResult(
                    false,
                    committed.ErrorMessage ?? "Speicherlimit überschritten.",
                    HttpStatusCode: StatusCodes.Status409Conflict);
            }

            // Clean up upload temp files now that album is safely committed.
            TryDeleteDirectoryQuietly(sessionDir);

            // 6. Optional target device assignments -> triggers DownloadAlbum SyncJobs + SYNC_WAKEUP
            if (request.TargetDevices is { Count: > 0 })
            {
                foreach (var target in request.TargetDevices)
                {
                    await _libraryService.AssignAlbumToDeviceAsync(
                        householdId,
                        album.Id,
                        target.DeviceId,
                        target.TagId,
                        target.ForceReassignTag,
                        cancellationToken);
                }
            }
            else
            {
                _eventBus.Publish(new LibraryUpdatedEvent(householdId, Guid.Empty, album.Id, now));
            }

            return new PackageAlbumResult(
                true,
                $"„{album.Title}“ ({QuotaService.FormatBytes(totalBytes)}) wurde erfolgreich gespeichert.",
                AlbumId: album.Id,
                TotalBytes: totalBytes,
                HttpStatusCode: StatusCodes.Status200OK);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TryDeleteDirectoryQuietly(albumFullDir);
            _logger.LogWarning(ex, "Failed to package upload session {SessionId}", sessionId);
            return new PackageAlbumResult(
                false,
                $"Album konnte nicht gespeichert werden: {ex.Message}",
                HttpStatusCode: StatusCodes.Status400BadRequest);
        }
    }

    public async Task<ImporterCommitResult> CommitPrePackagedImporterSessionAsync(
        Guid householdId,
        Guid sessionId,
        ImporterCommitRequest request,
        CancellationToken cancellationToken = default)
    {
        await using (var db = await _dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var session = await db.UploadSessions.FirstOrDefaultAsync(
                u => u.Id == sessionId && u.HouseholdId == householdId,
                cancellationToken);

            if (session is null)
            {
                return new ImporterCommitResult(false, "Upload-Sitzung nicht gefunden.", HttpStatusCode: StatusCodes.Status404NotFound);
            }

            if (session.Status != UploadSessionStatus.Open || session.ExpiresAt <= DateTimeOffset.UtcNow)
            {
                return new ImporterCommitResult(false, "Upload-Sitzung ist abgelaufen oder bereits abgeschlossen.", HttpStatusCode: StatusCodes.Status410Gone);
            }

            var rootPath = AnnouncementService.ResolveStorageRootPath(_storageOptions.RootPath);
            if (!AnnouncementService.TryResolvePathWithinRoot(rootPath, session.TempPath, out var sessionDir))
            {
                return new ImporterCommitResult(false, "Ungültiger Upload-Speicherpfad.", HttpStatusCode: StatusCodes.Status500InternalServerError);
            }

            var meta = await LoadSessionMetaAsync(sessionDir, cancellationToken);
            if (meta is null || meta.Files.Count == 0)
            {
                return new ImporterCommitResult(false, "Upload-Metadaten fehlen.", HttpStatusCode: StatusCodes.Status400BadRequest);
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
                            return new ImporterCommitResult(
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
                    return new ImporterCommitResult(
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

            // Parse optional uploaded album.json as fallback metadata
            var jsonMeta = await TryReadUploadedAlbumJsonAsync(Path.Combine(filesDir, "album.json"), cancellationToken);
            var cleanTitle = (request.Title ?? jsonMeta?.Title ?? meta.FolderName ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(cleanTitle))
            {
                return new ImporterCommitResult(false, "Album-Titel fehlt.", HttpStatusCode: StatusCodes.Status400BadRequest);
            }

            var cleanArtist = (request.Artist ?? jsonMeta?.Artist ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(cleanArtist))
            {
                cleanArtist = "Unbekannter Künstler";
            }

            var audiobook = request.Audiobook ?? jsonMeta?.Audiobook ?? false;

            var albumId = Guid.CreateVersion7();
            var albumRelDir = LibraryService.GetAlbumRelativeDir(householdId, albumId);
            if (!AnnouncementService.TryResolvePathWithinRoot(rootPath, albumRelDir, out var albumFullDir))
            {
                return new ImporterCommitResult(false, "Album-Speicherpfad ungültig.", HttpStatusCode: StatusCodes.Status500InternalServerError);
            }

            Directory.CreateDirectory(albumFullDir);

            try
            {
                var sourceAudioFiles = Directory.EnumerateFiles(filesDir)
                    .Where(p => AudioExtensions.Contains(Path.GetExtension(p)))
                    .OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (sourceAudioFiles.Count == 0)
                {
                    throw new InvalidDataException("Im Importer-Upload wurden keine Audiodateien gefunden.");
                }

                var providedTracks = (IReadOnlyList<AlbumTrackDto>?)request.Tracks ?? jsonMeta?.Tracks ?? Array.Empty<AlbumTrackDto>();
                var tracksByFile = providedTracks
                    .Where(t => !string.IsNullOrWhiteSpace(t.File))
                    .GroupBy(t => Path.GetFileName(t.File.Trim()), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                var finalTracks = new List<AlbumTrackDto>();
                var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var trackIndex = 1;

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
                    var destName = EnsureUniqueFileName(
                        $"{SanitizeOutputFileName(rawStem)}{targetExt}",
                        usedNames);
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
                    trackIndex++;
                }

                // Cover: prefer uploaded cover.jpg/.jpeg/.png/.webp, otherwise generate fallback
                var uploadedCoverPath = Directory.EnumerateFiles(filesDir)
                    .FirstOrDefault(p =>
                    {
                        var name = Path.GetFileName(p);
                        var ext = Path.GetExtension(name);
                        return ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                               ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                               ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                               ext.Equals(".webp", StringComparison.OrdinalIgnoreCase);
                    });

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
                        coverImage = CoverImageProcessor.GenerateFallbackCover(cleanTitle, cleanArtist, isRadio: false);
                    }
                }
                else
                {
                    coverImage = CoverImageProcessor.GenerateFallbackCover(cleanTitle, cleanArtist, isRadio: false);
                }

                await File.WriteAllBytesAsync(Path.Combine(albumFullDir, "cover.jpg"), coverImage.JpegBytes, cancellationToken);

                if (request.NormalizeReplayGain)
                {
                    await _replayGainService.NormalizeAlbumDirectoryAsync(
                        albumFullDir,
                        ReplayGainService.DefaultTargetLufs,
                        skipIfTagged: true,
                        cancellationToken);
                }

                var manifest = await ComputeDirectoryManifestAsync(albumFullDir, cancellationToken);
                var totalBytes = manifest.Files.Sum(f => f.Size);
                var folderSlug = await AllocateUniqueFolderSlugAsync(householdId, cleanArtist, cleanTitle, albumId, isRadio: false, cancellationToken);

                var now = DateTimeOffset.UtcNow;
                var album = new Album
                {
                    Id = albumId,
                    HouseholdId = householdId,
                    FolderSlug = folderSlug,
                    MediaType = AlbumMediaType.Album,
                    Title = cleanTitle[..Math.Min(cleanTitle.Length, 300)],
                    Artist = cleanArtist[..Math.Min(cleanArtist.Length, 300)],
                    Audiobook = audiobook,
                    TracksJson = JsonSerializer.Serialize(finalTracks, DeviceJsonOptions.SnakeCase),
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
                    return new ImporterCommitResult(
                        false,
                        committed.ErrorMessage ?? "Speicherlimit überschritten.",
                        HttpStatusCode: StatusCodes.Status409Conflict);
                }

                TryDeleteDirectoryQuietly(sessionDir);

                var warnings = new List<string>();
                var assignedCount = 0;

                if (request.TargetDevices is { Count: > 0 })
                {
                    foreach (var target in request.TargetDevices)
                    {
                        var assignRes = await _libraryService.AssignAlbumToDeviceAsync(
                            householdId,
                            album.Id,
                            target.DeviceId,
                            target.TagId,
                            target.ForceReassignTag,
                            cancellationToken);

                        if (assignRes.Succeeded)
                        {
                            assignedCount++;
                        }
                        else if (assignRes.HasTagConflict)
                        {
                            // Still assign the album without the conflicting tag so the user doesn't lose sync
                            var fallbackAssign = await _libraryService.AssignAlbumToDeviceAsync(
                                householdId,
                                album.Id,
                                target.DeviceId,
                                rawTagId: string.Empty,
                                forceReassignTag: false,
                                cancellationToken: cancellationToken);
                            if (fallbackAssign.Succeeded)
                            {
                                assignedCount++;
                            }
                            warnings.Add($"{assignRes.Message} Album wurde ohne NFC-Kachel zugewiesen.");
                        }
                        else
                        {
                            warnings.Add(assignRes.Message);
                        }
                    }
                }
                else
                {
                    _eventBus.Publish(new LibraryUpdatedEvent(householdId, Guid.Empty, album.Id, now));
                }

                return new ImporterCommitResult(
                    Succeeded: true,
                    Message: $"„{album.Title}“ ({QuotaService.FormatBytes(totalBytes)}) wurde erfolgreich in die Cloud-Mediathek importiert.",
                    AlbumId: album.Id,
                    Title: album.Title,
                    TotalBytes: totalBytes,
                    AssignedDevices: assignedCount,
                    Warnings: warnings,
                    HttpStatusCode: StatusCodes.Status200OK);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                TryDeleteDirectoryQuietly(albumFullDir);
                _logger.LogWarning(ex, "Failed to commit importer upload session {SessionId}", sessionId);
                return new ImporterCommitResult(
                    false,
                    $"Importer-Album konnte nicht übernommen werden: {ex.Message}",
                    HttpStatusCode: StatusCodes.Status400BadRequest);
            }
        }
    }

    private static async Task<UploadedAlbumJsonFallback?> TryReadUploadedAlbumJsonAsync(
        string albumJsonPath,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(albumJsonPath))
        {
            return null;
        }

        try
        {
            var raw = await File.ReadAllTextAsync(albumJsonPath, cancellationToken);
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            string? title = null;
            if (root.TryGetProperty("titel", out var tEl) && tEl.ValueKind == JsonValueKind.String)
                title = tEl.GetString();
            else if (root.TryGetProperty("title", out var t2El) && t2El.ValueKind == JsonValueKind.String)
                title = t2El.GetString();

            string? artist = null;
            if (root.TryGetProperty("interpret", out var aEl) && aEl.ValueKind == JsonValueKind.String)
                artist = aEl.GetString();
            else if (root.TryGetProperty("artist", out var a2El) && a2El.ValueKind == JsonValueKind.String)
                artist = a2El.GetString();

            bool? audiobook = null;
            if (root.TryGetProperty("audiobook", out var abEl) &&
                (abEl.ValueKind == JsonValueKind.True || abEl.ValueKind == JsonValueKind.False))
            {
                audiobook = abEl.GetBoolean();
            }

            List<AlbumTrackDto>? tracks = null;
            if (root.TryGetProperty("tracks", out var tracksEl) && tracksEl.ValueKind == JsonValueKind.Array)
            {
                tracks = JsonSerializer.Deserialize<List<AlbumTrackDto>>(tracksEl.GetRawText(), DeviceJsonOptions.SnakeCase);
            }

            return new UploadedAlbumJsonFallback(title, artist, audiobook, tracks);
        }
        catch
        {
            return null;
        }
    }

    private sealed record UploadedAlbumJsonFallback(
        string? Title,
        string? Artist,
        bool? Audiobook,
        IReadOnlyList<AlbumTrackDto>? Tracks);

    public async Task<PackageAlbumResult> CreateRadioAlbumAsync(
        Guid householdId,
        CreateRadioAlbumRequest request,
        CancellationToken cancellationToken = default)
    {
        var cleanTitle = (request.Title ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(cleanTitle))
        {
            return new PackageAlbumResult(false, "Bitte gib einen Titel für die Webradio-Kachel ein.", HttpStatusCode: StatusCodes.Status400BadRequest);
        }

        var validStations = (request.Stations ?? Array.Empty<RadioStationDto>())
            .Where(s => RadioBrowserProvider.IsValidStreamUrl(s.StreamUrl))
            .Select((s, idx) => new RadioStationDto
            {
                Name = string.IsNullOrWhiteSpace(s.Name) ? $"Sender {idx + 1}" : s.Name.Trim(),
                StreamUrl = s.StreamUrl.Trim(),
                Subtitle = (s.Subtitle ?? string.Empty).Trim()
            })
            .ToList();

        if (validStations.Count == 0)
        {
            return new PackageAlbumResult(
                false,
                "Bitte füge mindestens einen Radiosender mit gültiger Adresse hinzu.",
                HttpStatusCode: StatusCodes.Status400BadRequest);
        }

        var cleanSubtitle = string.IsNullOrWhiteSpace(request.Subtitle)
            ? (validStations.Count == 1 ? "Webradio" : $"{validStations.Count} Radiosender")
            : request.Subtitle.Trim();

        var albumId = Guid.CreateVersion7();
        var rootPath = AnnouncementService.ResolveStorageRootPath(_storageOptions.RootPath);
        var albumRelDir = LibraryService.GetAlbumRelativeDir(householdId, albumId);
        if (!AnnouncementService.TryResolvePathWithinRoot(rootPath, albumRelDir, out var albumFullDir))
        {
            return new PackageAlbumResult(false, "Speicherpfad ungültig.", HttpStatusCode: StatusCodes.Status500InternalServerError);
        }

        Directory.CreateDirectory(albumFullDir);

        try
        {
            var coverImage = await ResolveCoverImageAsync(
                request.CustomCoverBytes,
                request.CoverImageUrl,
                sessionPreviewCoverPath: null,
                cleanTitle,
                cleanSubtitle,
                isRadio: true,
                cancellationToken);

            var coverDestPath = Path.Combine(albumFullDir, "cover.jpg");
            await File.WriteAllBytesAsync(coverDestPath, coverImage.JpegBytes, cancellationToken);

            var manifest = await ComputeDirectoryManifestAsync(albumFullDir, cancellationToken);
            var totalBytes = manifest.Files.Sum(f => f.Size);
            var folderSlug = await AllocateUniqueFolderSlugAsync(householdId, artist: null, cleanTitle, albumId, isRadio: true, cancellationToken);

            var now = DateTimeOffset.UtcNow;
            var album = new Album
            {
                Id = albumId,
                HouseholdId = householdId,
                FolderSlug = folderSlug,
                MediaType = AlbumMediaType.Radio,
                Title = cleanTitle[..Math.Min(cleanTitle.Length, 300)],
                Artist = cleanSubtitle[..Math.Min(cleanSubtitle.Length, 300)],
                Audiobook = false,
                StreamUrl = validStations[0].StreamUrl,
                StationsJson = JsonSerializer.Serialize(validStations, DeviceJsonOptions.SnakeCase),
                TracksJson = "[]",
                CoverStorageKey = LibraryService.GetAlbumCoverRelativeKey(householdId, albumId),
                ManifestJson = JsonSerializer.Serialize(manifest, DeviceJsonOptions.SnakeCase),
                TotalBytes = totalBytes,
                MetaVersion = 1,
                ContentVersion = 1,
                CreatedAt = now,
                UpdatedAt = now
            };

            var committed = await _quotaService.CommitAlbumAsync(album, releaseUploadSessionId: null, cancellationToken);
            if (!committed.Succeeded)
            {
                TryDeleteDirectoryQuietly(albumFullDir);
                return new PackageAlbumResult(
                    false,
                    committed.ErrorMessage ?? "Speicherlimit überschritten.",
                    HttpStatusCode: StatusCodes.Status409Conflict);
            }

            if (request.TargetDevices is { Count: > 0 })
            {
                foreach (var target in request.TargetDevices)
                {
                    await _libraryService.AssignAlbumToDeviceAsync(
                        householdId,
                        album.Id,
                        target.DeviceId,
                        target.TagId,
                        target.ForceReassignTag,
                        cancellationToken);
                }
            }
            else
            {
                _eventBus.Publish(new LibraryUpdatedEvent(householdId, Guid.Empty, album.Id, now));
            }

            return new PackageAlbumResult(
                true,
                $"Webradio „{album.Title}“ wurde angelegt.",
                AlbumId: album.Id,
                TotalBytes: totalBytes,
                HttpStatusCode: StatusCodes.Status200OK);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TryDeleteDirectoryQuietly(albumFullDir);
            _logger.LogWarning(ex, "Failed to create radio album '{Title}'", cleanTitle);
            return new PackageAlbumResult(
                false,
                $"Webradio konnte nicht angelegt werden: {ex.Message}",
                HttpStatusCode: StatusCodes.Status400BadRequest);
        }
    }

    public async Task<PackageAlbumResult> CreateSpotifyAlbumAsync(
        Guid householdId,
        CreateSpotifyAlbumRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!SpotifyUtils.TryNormalizeUri(request.SpotifyUriOrUrl, out var normalizedUri))
        {
            return new PackageAlbumResult(
                false,
                "Bitte gib einen gültigen Spotify-Album- oder Playlist-Link ein.",
                HttpStatusCode: StatusCodes.Status400BadRequest);
        }

        var cleanTitle = (request.Title ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(cleanTitle))
        {
            return new PackageAlbumResult(
                false,
                "Bitte gib einen Titel für die Spotify-Kachel ein.",
                HttpStatusCode: StatusCodes.Status400BadRequest);
        }

        var cleanArtist = string.IsNullOrWhiteSpace(request.Artist)
            ? "Spotify"
            : request.Artist.Trim();

        var albumId = Guid.CreateVersion7();
        var rootPath = AnnouncementService.ResolveStorageRootPath(_storageOptions.RootPath);
        var albumRelDir = LibraryService.GetAlbumRelativeDir(householdId, albumId);
        if (!AnnouncementService.TryResolvePathWithinRoot(rootPath, albumRelDir, out var albumFullDir))
        {
            return new PackageAlbumResult(false, "Speicherpfad ungültig.", HttpStatusCode: StatusCodes.Status500InternalServerError);
        }

        Directory.CreateDirectory(albumFullDir);

        try
        {
            var coverImage = await ResolveCoverImageAsync(
                request.CustomCoverBytes,
                request.CoverImageUrl,
                sessionPreviewCoverPath: null,
                cleanTitle,
                cleanArtist,
                isRadio: false,
                cancellationToken);

            var coverDestPath = Path.Combine(albumFullDir, "cover.jpg");
            await File.WriteAllBytesAsync(coverDestPath, coverImage.JpegBytes, cancellationToken);

            var manifest = await ComputeDirectoryManifestAsync(albumFullDir, cancellationToken);
            var totalBytes = manifest.Files.Sum(f => f.Size);
            var folderSlug = await AllocateUniqueFolderSlugAsync(householdId, cleanArtist, cleanTitle, albumId, isRadio: false, cancellationToken);

            var now = DateTimeOffset.UtcNow;
            var album = new Album
            {
                Id = albumId,
                HouseholdId = householdId,
                FolderSlug = folderSlug,
                MediaType = AlbumMediaType.Spotify,
                Title = cleanTitle[..Math.Min(cleanTitle.Length, 300)],
                Artist = cleanArtist[..Math.Min(cleanArtist.Length, 300)],
                Audiobook = false,
                SpotifyUri = normalizedUri,
                StationsJson = "[]",
                TracksJson = "[]",
                CoverStorageKey = LibraryService.GetAlbumCoverRelativeKey(householdId, albumId),
                ManifestJson = JsonSerializer.Serialize(manifest, DeviceJsonOptions.SnakeCase),
                TotalBytes = totalBytes,
                MetaVersion = 1,
                ContentVersion = 1,
                CreatedAt = now,
                UpdatedAt = now
            };

            var committed = await _quotaService.CommitAlbumAsync(album, releaseUploadSessionId: null, cancellationToken);
            if (!committed.Succeeded)
            {
                TryDeleteDirectoryQuietly(albumFullDir);
                return new PackageAlbumResult(
                    false,
                    committed.ErrorMessage ?? "Speicherlimit überschritten.",
                    HttpStatusCode: StatusCodes.Status409Conflict);
            }

            if (request.TargetDevices is { Count: > 0 })
            {
                foreach (var target in request.TargetDevices)
                {
                    await _libraryService.AssignAlbumToDeviceAsync(
                        householdId,
                        album.Id,
                        target.DeviceId,
                        target.TagId,
                        target.ForceReassignTag,
                        cancellationToken);
                }
            }
            else
            {
                _eventBus.Publish(new LibraryUpdatedEvent(householdId, Guid.Empty, album.Id, now));
            }

            return new PackageAlbumResult(
                true,
                $"Spotify-Kachel „{album.Title}“ wurde angelegt.",
                AlbumId: album.Id,
                TotalBytes: totalBytes,
                HttpStatusCode: StatusCodes.Status200OK);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TryDeleteDirectoryQuietly(albumFullDir);
            _logger.LogWarning(ex, "Failed to create spotify album '{Title}'", cleanTitle);
            return new PackageAlbumResult(
                false,
                $"Spotify-Kachel konnte nicht angelegt werden: {ex.Message}",
                HttpStatusCode: StatusCodes.Status400BadRequest);
        }
    }

    private async Task<bool> SplitM4bChaptersAsync(
        string m4bPath,
        string albumFullDir,
        IReadOnlyList<M4bChapterDto> chapters,
        List<AlbumTrackDto> finalTracks,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_mediaOptions.FfmpegPath))
        {
            return false;
        }

        var createdPaths = new List<string>();
        try
        {
            var startIdx = finalTracks.Count + 1;
            for (var i = 0; i < chapters.Count; i++)
            {
                var ch = chapters[i];
                var safeTitle = SanitizeOutputFileName(ch.Title);
                var destName = $"{(startIdx + i):D2} - {safeTitle}.mp3";
                var destPath = Path.Combine(albumFullDir, destName);

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromMinutes(3));

                var cmdRes = await Cli.Wrap(_mediaOptions.FfmpegPath)
                    .WithArguments([
                        "-y", "-hide_banner", "-loglevel", "error",
                        "-ss", ch.StartSeconds.ToString("0.###", CultureInfo.InvariantCulture),
                        "-to", ch.EndSeconds.ToString("0.###", CultureInfo.InvariantCulture),
                        "-i", m4bPath,
                        "-vn", "-c:a", "libmp3lame", "-b:a", "128k",
                        destPath
                    ])
                    .WithValidation(CommandResultValidation.None)
                    .ExecuteBufferedAsync(cts.Token);

                if (cmdRes.ExitCode != 0 || !File.Exists(destPath) || new FileInfo(destPath).Length == 0)
                {
                    foreach (var p in createdPaths) TryDeleteFileQuietly(p);
                    return false;
                }

                createdPaths.Add(destPath);
                finalTracks.Add(new AlbumTrackDto
                {
                    File = destName,
                    Title = ch.Title,
                    Duration = Math.Round(Math.Max(0, ch.EndSeconds - ch.StartSeconds), 2)
                });
            }

            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "M4B chapter splitting via ffmpeg failed; falling back to single file");
            foreach (var p in createdPaths) TryDeleteFileQuietly(p);
            return false;
        }
    }

    private async Task<ProcessedCoverImage> ResolveCoverImageAsync(
        byte[]? customCoverBytes,
        string? coverImageUrl,
        string? sessionPreviewCoverPath,
        string title,
        string artist,
        bool isRadio,
        CancellationToken cancellationToken)
    {
        if (customCoverBytes is { Length: > 0 })
        {
            return CoverImageProcessor.ProcessToSquareJpeg(customCoverBytes);
        }

        if (!string.IsNullOrWhiteSpace(coverImageUrl))
        {
            var downloaded = await _coverLookupService.DownloadAndNormalizeCoverAsync(coverImageUrl, cancellationToken);
            if (downloaded is not null)
            {
                return downloaded;
            }
        }

        if (!string.IsNullOrWhiteSpace(sessionPreviewCoverPath) && File.Exists(sessionPreviewCoverPath))
        {
            var previewBytes = await File.ReadAllBytesAsync(sessionPreviewCoverPath, cancellationToken);
            if (previewBytes.Length > 0)
            {
                return CoverImageProcessor.ProcessToSquareJpeg(previewBytes);
            }
        }

        return CoverImageProcessor.GenerateFallbackCover(title, artist, isRadio);
    }

    public static string BuildAlbumFolderSlug(string? artist, string title, Guid albumId, bool isRadio = false)
    {
        var titleSlug = SlugifySegment(title, maxLength: 44);
        if (string.IsNullOrWhiteSpace(titleSlug))
        {
            titleSlug = isRadio ? "webradio" : "album";
        }

        string baseSlug;
        if (isRadio)
        {
            baseSlug = titleSlug.StartsWith("radio-", StringComparison.Ordinal)
                ? titleSlug
                : $"radio-{titleSlug}";
        }
        else
        {
            var cleanArtist = (artist ?? string.Empty).Trim();
            var isGenericArtist = string.IsNullOrWhiteSpace(cleanArtist) ||
                                  cleanArtist.Equals("Unbekannter Künstler", StringComparison.OrdinalIgnoreCase) ||
                                  cleanArtist.Equals("Unknown Artist", StringComparison.OrdinalIgnoreCase);

            var artistSlug = isGenericArtist ? string.Empty : SlugifySegment(cleanArtist, maxLength: 36);
            if (!string.IsNullOrEmpty(artistSlug) &&
                !titleSlug.StartsWith(artistSlug, StringComparison.Ordinal))
            {
                baseSlug = $"{artistSlug}-{titleSlug}";
            }
            else
            {
                baseSlug = titleSlug;
            }
        }

        if (baseSlug.Length > 80)
        {
            baseSlug = baseSlug[..80].TrimEnd('-');
        }

        // UUIDv7 carries random bits in its trailing hex digits -> readable + collision-proof
        var albumHex = albumId.ToString("N");
        var randomSuffix = albumHex[^6..];
        return $"{baseSlug}-{randomSuffix}";
    }

    private static string SlugifySegment(string? raw, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var normalized = raw.Trim().ToLowerInvariant()
            .Replace("ä", "ae", StringComparison.Ordinal)
            .Replace("ö", "oe", StringComparison.Ordinal)
            .Replace("ü", "ue", StringComparison.Ordinal)
            .Replace("ß", "ss", StringComparison.Ordinal);

        var slug = SlugInvalidCharsRegex().Replace(normalized, "-").Trim('-');
        if (slug.Length > maxLength)
        {
            slug = slug[..maxLength].TrimEnd('-');
        }

        return slug;
    }

    private async Task<string> AllocateUniqueFolderSlugAsync(
        Guid householdId,
        string? artist,
        string title,
        Guid albumId,
        bool isRadio,
        CancellationToken cancellationToken)
    {
        var candidate = BuildAlbumFolderSlug(artist, title, albumId, isRadio);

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

    private static void TryDeleteFileQuietly(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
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
