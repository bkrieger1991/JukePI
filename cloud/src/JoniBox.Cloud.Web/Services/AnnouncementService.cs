using JoniBox.Cloud.Web.Data;
using JoniBox.Cloud.Web.Data.Entities;
using JoniBox.Cloud.Web.Options;
using JoniBox.Cloud.Web.Realtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace JoniBox.Cloud.Web.Services;

public sealed record AnnouncementPreset(
    string Id,
    string Icon,
    string Text,
    string Label);

public sealed record AnnouncementResult(
    bool Succeeded,
    string Message,
    Guid? BlobId = null,
    int HttpStatusCode = StatusCodes.Status200OK);

public sealed record EphemeralBlobStreamInfo(
    string FullPath,
    string MimeType,
    string FileName);

public interface IAnnouncementService
{
    IReadOnlyList<AnnouncementPreset> GetPresets();

    Task<AnnouncementResult> SendTtsAsync(
        Guid householdId,
        Guid deviceId,
        string text,
        string? icon = null,
        string? presetId = null,
        bool resumePlayback = true,
        CancellationToken cancellationToken = default);

    Task<AnnouncementResult> SendAudioAsync(
        Guid householdId,
        Guid deviceId,
        Stream audioStream,
        string? fileName,
        string? contentType,
        string? text = null,
        string? icon = null,
        bool resumePlayback = true,
        CancellationToken cancellationToken = default);

    Task<AnnouncementResult> DismissAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default);

    Task<EphemeralBlobStreamInfo?> TryResolveEphemeralBlobAsync(
        Guid deviceId,
        Guid blobId,
        CancellationToken cancellationToken = default);
}

public sealed class AnnouncementService : IAnnouncementService
{
    public const int MaxTextLength = 200;
    public const long MaxAudioBytes = 10L * 1024 * 1024; // 10 MiB
    public const string DefaultTtsIcon = "📢";
    public const string DefaultVoiceIcon = "🎙️";
    public const string DefaultVoiceCaption = "Sprachnachricht von Mama & Papa";
    public const string AnnouncementAudioPurpose = "announcement_audio";

    private static readonly TimeSpan AnnouncementCommandTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan DismissCommandTimeout = TimeSpan.FromSeconds(5);

    private static readonly IReadOnlyList<AnnouncementPreset> CuratedPresets =
    [
        new("essen", "🍽️", "Essen ist fertig!", "Essen ist fertig!"),
        new("zaehne", "🦷", "Zeit zum Zähneputzen!", "Zähneputzen"),
        new("schlafen", "🛏️", "Gleich ist Schlafenszeit!", "Schlafenszeit"),
        new("kommen", "👋", "Komm bitte kurz zu Mama & Papa!", "Kurz kommen"),
        new("los", "🧥", "Wir müssen los – bitte Schuhe anziehen!", "Schuhe anziehen")
    ];

    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".wav",
        ".mp3",
        ".ogg",
        ".webm",
        ".m4a"
    };

    private static readonly Dictionary<string, string> MimeToExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        ["audio/webm"] = ".webm",
        ["video/webm"] = ".webm",
        ["audio/ogg"] = ".ogg",
        ["application/ogg"] = ".ogg",
        ["audio/mp4"] = ".m4a",
        ["audio/m4a"] = ".m4a",
        ["audio/x-m4a"] = ".m4a",
        ["audio/aac"] = ".m4a",
        ["audio/mpeg"] = ".mp3",
        ["audio/mp3"] = ".mp3",
        ["audio/wav"] = ".wav",
        ["audio/x-wav"] = ".wav",
        ["audio/wave"] = ".wav"
    };

    private static readonly Dictionary<string, string> ExtensionToMime = new(StringComparer.OrdinalIgnoreCase)
    {
        [".webm"] = "audio/webm",
        [".ogg"] = "audio/ogg",
        [".m4a"] = "audio/mp4",
        [".mp3"] = "audio/mpeg",
        [".wav"] = "audio/wav"
    };

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IDeviceConnectionManager _connectionManager;
    private readonly StorageOptions _storageOptions;
    private readonly ILogger<AnnouncementService> _logger;

    public AnnouncementService(
        IDbContextFactory<AppDbContext> dbFactory,
        IDeviceConnectionManager connectionManager,
        IOptions<StorageOptions> storageOptions,
        ILogger<AnnouncementService> logger)
    {
        _dbFactory = dbFactory;
        _connectionManager = connectionManager;
        _storageOptions = storageOptions.Value;
        _logger = logger;
    }

    public IReadOnlyList<AnnouncementPreset> GetPresets() => CuratedPresets;

    public async Task<AnnouncementResult> SendTtsAsync(
        Guid householdId,
        Guid deviceId,
        string text,
        string? icon = null,
        string? presetId = null,
        bool resumePlayback = true,
        CancellationToken cancellationToken = default)
    {
        if (!await OwnsDeviceAsync(householdId, deviceId, cancellationToken))
        {
            return new AnnouncementResult(false, "JoniBox nicht gefunden.", HttpStatusCode: StatusCodes.Status404NotFound);
        }

        AnnouncementPreset? matchedPreset = null;
        if (!string.IsNullOrWhiteSpace(presetId))
        {
            var cleanPresetId = presetId.Trim();
            matchedPreset = CuratedPresets.FirstOrDefault(p =>
                string.Equals(p.Id, cleanPresetId, StringComparison.OrdinalIgnoreCase));
        }

        var cleanText = (text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(cleanText) && matchedPreset is not null)
        {
            cleanText = matchedPreset.Text;
        }

        if (string.IsNullOrEmpty(cleanText))
        {
            return new AnnouncementResult(
                false,
                "Bitte gib einen Text für die Durchsage ein.",
                HttpStatusCode: StatusCodes.Status400BadRequest);
        }

        if (cleanText.Length > MaxTextLength)
        {
            cleanText = cleanText[..MaxTextLength];
        }

        var cleanIcon = string.IsNullOrWhiteSpace(icon)
            ? (matchedPreset?.Icon ?? DefaultTtsIcon)
            : icon.Trim();

        if (!_connectionManager.IsConnected(deviceId))
        {
            return new AnnouncementResult(
                false,
                "Die JoniBox ist aktuell offline. Durchsagen können nur gesendet werden, wenn die Box verbunden ist.",
                HttpStatusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var payload = new
        {
            text = cleanText,
            icon = cleanIcon,
            preset_id = matchedPreset?.Id,
            resume_playback = resumePlayback
        };

        var envelope = DeviceEnvelope.CreateCommand(DeviceActions.AnnounceTts, payload);
        var ack = await _connectionManager.SendCommandAndWaitAckAsync(
            deviceId,
            envelope,
            AnnouncementCommandTimeout,
            cancellationToken);

        if (ack is null)
        {
            _logger.LogWarning("ANNOUNCE_TTS command timed out for device {DeviceId}", deviceId);
            return new AnnouncementResult(
                false,
                "Zeitüberschreitung: Die JoniBox hat nicht rechtzeitig auf die Durchsage geantwortet.",
                HttpStatusCode: StatusCodes.Status504GatewayTimeout);
        }

        if (ack.Ok != true)
        {
            var errorMessage = FormatAnnouncementAckError(
                ack.Error,
                "Die Durchsage konnte auf der JoniBox nicht gestartet werden.");
            return new AnnouncementResult(false, errorMessage, HttpStatusCode: StatusCodes.Status400BadRequest);
        }

        return new AnnouncementResult(true, $"Durchsage gestartet: {cleanIcon} {cleanText}");
    }

    public async Task<AnnouncementResult> SendAudioAsync(
        Guid householdId,
        Guid deviceId,
        Stream audioStream,
        string? fileName,
        string? contentType,
        string? text = null,
        string? icon = null,
        bool resumePlayback = true,
        CancellationToken cancellationToken = default)
    {
        if (!await OwnsDeviceAsync(householdId, deviceId, cancellationToken))
        {
            return new AnnouncementResult(false, "JoniBox nicht gefunden.", HttpStatusCode: StatusCodes.Status404NotFound);
        }

        if (!_connectionManager.IsConnected(deviceId))
        {
            return new AnnouncementResult(
                false,
                "Die JoniBox ist aktuell offline. Sprachnachrichten können nur gesendet werden, wenn die Box verbunden ist.",
                HttpStatusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var (extension, normalizedMime) = ResolveAudioFormat(fileName, contentType);
        if (extension is null || normalizedMime is null)
        {
            return new AnnouncementResult(
                false,
                "Nicht unterstütztes Audioformat. Erlaubt sind: .webm, .ogg, .m4a, .mp3, .wav.",
                HttpStatusCode: StatusCodes.Status400BadRequest);
        }

        var blobId = Guid.CreateVersion7();
        var storageKey = $"ephemeral/announcements/{blobId:D}{extension}";
        var rootPath = ResolveStorageRootPath(_storageOptions.RootPath);

        if (!TryResolvePathWithinRoot(rootPath, storageKey, out var targetPath))
        {
            return new AnnouncementResult(
                false,
                "Interner Speicherpfad für die Sprachnachricht konnte nicht aufgelöst werden.",
                HttpStatusCode: StatusCodes.Status500InternalServerError);
        }

        long writtenBytes;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            writtenBytes = await CopyWithLimitAsync(audioStream, targetPath, MaxAudioBytes, cancellationToken);
        }
        catch (InvalidDataException ex)
        {
            TryDeleteFileQuietly(targetPath);
            return new AnnouncementResult(false, ex.Message, HttpStatusCode: StatusCodes.Status400BadRequest);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TryDeleteFileQuietly(targetPath);
            _logger.LogError(ex, "Failed to persist ephemeral announcement audio for device {DeviceId}", deviceId);
            return new AnnouncementResult(
                false,
                "Die Sprachnachricht konnte auf dem Server nicht zwischengespeichert werden.",
                HttpStatusCode: StatusCodes.Status500InternalServerError);
        }

        if (writtenBytes <= 0)
        {
            TryDeleteFileQuietly(targetPath);
            return new AnnouncementResult(
                false,
                "Die hochgeladene Sprachnachricht ist leer.",
                HttpStatusCode: StatusCodes.Status400BadRequest);
        }

        var now = DateTimeOffset.UtcNow;
        var ttlMinutes = Math.Clamp(_storageOptions.EphemeralBlobTtlMinutes, 1, 60);
        var blob = new EphemeralBlob
        {
            Id = blobId,
            DeviceId = deviceId,
            Purpose = AnnouncementAudioPurpose,
            StorageKey = storageKey,
            MimeType = normalizedMime,
            SizeBytes = writtenBytes,
            ExpiresAt = now.AddMinutes(ttlMinutes),
            CreatedAt = now
        };

        await using (var db = await _dbFactory.CreateDbContextAsync(cancellationToken))
        {
            db.EphemeralBlobs.Add(blob);
            await db.SaveChangesAsync(cancellationToken);
        }

        var cleanText = (text ?? string.Empty).Trim();
        if (cleanText.Length > MaxTextLength)
        {
            cleanText = cleanText[..MaxTextLength];
        }
        if (string.IsNullOrEmpty(cleanText))
        {
            cleanText = DefaultVoiceCaption;
        }

        var cleanIcon = string.IsNullOrWhiteSpace(icon) ? DefaultVoiceIcon : icon.Trim();
        var downloadUrl = $"/api/device/ephemeral/{blobId:D}";

        var payload = new
        {
            blob_id = blobId.ToString("D"),
            download_url = downloadUrl,
            filename = $"voice_{blobId:N}{extension}",
            text = cleanText,
            icon = cleanIcon,
            resume_playback = resumePlayback
        };

        var envelope = DeviceEnvelope.CreateCommand(DeviceActions.AnnounceAudio, payload);
        var ack = await _connectionManager.SendCommandAndWaitAckAsync(
            deviceId,
            envelope,
            AnnouncementCommandTimeout,
            cancellationToken);

        if (ack is null)
        {
            _logger.LogWarning("ANNOUNCE_AUDIO command timed out for device {DeviceId}, blob {BlobId}", deviceId, blobId);
            return new AnnouncementResult(
                false,
                "Zeitüberschreitung: Die JoniBox hat nicht rechtzeitig auf die Sprachnachricht geantwortet.",
                BlobId: blobId,
                HttpStatusCode: StatusCodes.Status504GatewayTimeout);
        }

        if (ack.Ok != true)
        {
            await DeleteBlobNowAsync(blobId, targetPath, cancellationToken);
            var errorMessage = FormatAnnouncementAckError(
                ack.Error,
                "Die Sprachnachricht konnte auf der JoniBox nicht abgespielt werden.");
            return new AnnouncementResult(false, errorMessage, HttpStatusCode: StatusCodes.Status400BadRequest);
        }

        return new AnnouncementResult(
            true,
            "Sprachnachricht wird jetzt auf der JoniBox abgespielt.",
            BlobId: blobId,
            HttpStatusCode: StatusCodes.Status200OK);
    }

    public async Task<AnnouncementResult> DismissAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default)
    {
        if (!await OwnsDeviceAsync(householdId, deviceId, cancellationToken))
        {
            return new AnnouncementResult(false, "JoniBox nicht gefunden.", HttpStatusCode: StatusCodes.Status404NotFound);
        }

        if (!_connectionManager.IsConnected(deviceId))
        {
            return new AnnouncementResult(
                false,
                "Die JoniBox ist aktuell offline.",
                HttpStatusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var envelope = DeviceEnvelope.CreateCommand(DeviceActions.AnnounceDismiss);
        var ack = await _connectionManager.SendCommandAndWaitAckAsync(
            deviceId,
            envelope,
            DismissCommandTimeout,
            cancellationToken);

        if (ack is null)
        {
            return new AnnouncementResult(
                false,
                "Zeitüberschreitung: Die JoniBox hat nicht rechtzeitig geantwortet.",
                HttpStatusCode: StatusCodes.Status504GatewayTimeout);
        }

        if (ack.Ok != true)
        {
            var err = string.IsNullOrWhiteSpace(ack.Error) ? "Durchsage konnte nicht beendet werden." : ack.Error;
            return new AnnouncementResult(false, err, HttpStatusCode: StatusCodes.Status400BadRequest);
        }

        return new AnnouncementResult(true, "Aktive Durchsage wurde beendet.");
    }

    public async Task<EphemeralBlobStreamInfo?> TryResolveEphemeralBlobAsync(
        Guid deviceId,
        Guid blobId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var blob = await db.EphemeralBlobs
            .AsNoTracking()
            .FirstOrDefaultAsync(b => b.Id == blobId && b.DeviceId == deviceId, cancellationToken);

        if (blob is null || blob.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            return null;
        }

        var rootPath = ResolveStorageRootPath(_storageOptions.RootPath);
        if (!TryResolvePathWithinRoot(rootPath, blob.StorageKey, out var fullPath) || !File.Exists(fullPath))
        {
            return null;
        }

        var ext = Path.GetExtension(fullPath);
        if (string.IsNullOrWhiteSpace(ext) && MimeToExtension.TryGetValue(blob.MimeType, out var mappedExt))
        {
            ext = mappedExt;
        }

        var downloadName = $"announcement_{blob.Id:N}{ext}";
        return new EphemeralBlobStreamInfo(fullPath, blob.MimeType, downloadName);
    }

    public static string ResolveStorageRootPath(string? configuredRoot)
    {
        if (string.IsNullOrWhiteSpace(configuredRoot))
        {
            return Path.GetFullPath(Path.Combine(Path.GetTempPath(), "jonibox-storage"));
        }

        return Path.GetFullPath(configuredRoot.Trim());
    }

    public static bool TryResolvePathWithinRoot(string rootPath, string relativeOrSubPath, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(relativeOrSubPath))
        {
            return false;
        }

        var normalizedRoot = Path.GetFullPath(rootPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;

        var candidate = Path.IsPathRooted(relativeOrSubPath)
            ? Path.GetFullPath(relativeOrSubPath)
            : Path.GetFullPath(Path.Combine(normalizedRoot, relativeOrSubPath.Replace('/', Path.DirectorySeparatorChar)));

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!candidate.StartsWith(normalizedRoot, comparison))
        {
            return false;
        }

        fullPath = candidate;
        return true;
    }

    private static string FormatAnnouncementAckError(string? ackError, string fallback)
    {
        if (string.IsNullOrWhiteSpace(ackError))
        {
            return fallback;
        }

        if (ackError.Contains("Unsupported command action:", StringComparison.OrdinalIgnoreCase))
        {
            return $"Die Software auf der JoniBox unterstützt diesen Durchsage-Befehl noch nicht ({ackError.Trim()}). Bitte aktualisiere den Raspberry Pi mit deploy.ps1 und starte den Dienst neu.";
        }

        return ackError.Trim();
    }

    private static (string? Extension, string? NormalizedMime) ResolveAudioFormat(string? fileName, string? contentType)
    {
        var baseMime = (contentType ?? string.Empty).Split(';')[0].Trim().ToLowerInvariant();
        var ext = Path.GetExtension((fileName ?? string.Empty).Trim()).ToLowerInvariant();

        if (!string.IsNullOrEmpty(ext) && AllowedExtensions.Contains(ext))
        {
            var mime = !string.IsNullOrEmpty(baseMime) && MimeToExtension.ContainsKey(baseMime)
                ? baseMime
                : ExtensionToMime[ext];
            return (ext, mime);
        }

        if (!string.IsNullOrEmpty(baseMime) && MimeToExtension.TryGetValue(baseMime, out var inferredExt))
        {
            return (inferredExt, ExtensionToMime[inferredExt]);
        }

        return (null, null);
    }

    private static async Task<long> CopyWithLimitAsync(
        Stream source,
        string destinationPath,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        await using var output = new FileStream(
            destinationPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 64 * 1024,
            useAsync: true);

        var buffer = new byte[64 * 1024];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            total += read;
            if (total > maxBytes)
            {
                throw new InvalidDataException("Audiodatei ist zu groß (maximal 10 MB erlaubt).");
            }

            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        await output.FlushAsync(cancellationToken);
        return total;
    }

    private async Task<bool> OwnsDeviceAsync(Guid householdId, Guid deviceId, CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Devices.AsNoTracking().AnyAsync(
            d => d.Id == deviceId && d.HouseholdId == householdId,
            cancellationToken);
    }

    private async Task DeleteBlobNowAsync(Guid blobId, string filePath, CancellationToken cancellationToken)
    {
        TryDeleteFileQuietly(filePath);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            var existing = await db.EphemeralBlobs.FirstOrDefaultAsync(b => b.Id == blobId, cancellationToken);
            if (existing is not null)
            {
                db.EphemeralBlobs.Remove(existing);
                await db.SaveChangesAsync(cancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not remove failed ephemeral blob record {BlobId}", blobId);
        }
    }

    private static void TryDeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Ignore cleanup errors for transient temp files.
        }
        catch (UnauthorizedAccessException)
        {
            // Ignore cleanup errors for transient temp files.
        }
    }
}
