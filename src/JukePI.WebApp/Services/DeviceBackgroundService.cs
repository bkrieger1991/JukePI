using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using JukePI.WebApp.Data;
using JukePI.WebApp.Data.Entities;
using JukePI.WebApp.Options;
using JukePI.WebApp.Realtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SkiaSharp;

namespace JukePI.WebApp.Services;

public sealed record BackgroundSlotDefinition(
    string Slot,
    string CloudFileName,
    string PiTargetFileName,
    string ContentType,
    bool EncodeAsPng,
    string DisplayName,
    string Description);

public sealed record DeviceBackgroundSlotStatusDto(
    string Slot,
    string DisplayName,
    string Description,
    string PiTargetFileName,
    bool IsCustom,
    long SizeBytes,
    string Sha256,
    DateTimeOffset? UpdatedAt,
    string PreviewUrl);

public sealed record BackgroundOperationResult(
    bool Succeeded,
    string Message,
    DeviceBackgroundSlotStatusDto? SlotStatus = null,
    int HttpStatusCode = StatusCodes.Status200OK);

public sealed record ResolvedBackgroundAsset(
    byte[] Bytes,
    string ContentType,
    string FileName,
    string Sha256,
    bool IsCustom,
    DateTimeOffset? UpdatedAt)
{
    public string ETag => $"\"{Sha256[..Math.Min(16, Sha256.Length)]}\"";
}

public sealed record SyncBackgroundFileDto(
    [property: JsonPropertyName("slot")] string Slot,
    [property: JsonPropertyName("filename")] string Filename,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("is_custom")] bool IsCustom);

public sealed record SyncBackgroundsPayloadDto(
    [property: JsonPropertyName("files")] IReadOnlyList<SyncBackgroundFileDto> Files);

public interface IDeviceBackgroundService
{
    Task<IReadOnlyList<DeviceBackgroundSlotStatusDto>> GetDeviceBackgroundsAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default);

    Task<BackgroundOperationResult> UploadBackgroundAsync(
        Guid householdId,
        Guid deviceId,
        string slot,
        Stream imageStream,
        CancellationToken cancellationToken = default);

    Task<BackgroundOperationResult> ResetBackgroundAsync(
        Guid householdId,
        Guid deviceId,
        string slot,
        CancellationToken cancellationToken = default);

    Task<BackgroundOperationResult> SyncAllBackgroundsToDeviceAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default);

    Task<ResolvedBackgroundAsset?> TryResolveBackgroundForWebAsync(
        Guid householdId,
        Guid deviceId,
        string slot,
        CancellationToken cancellationToken = default);

    Task<ResolvedBackgroundAsset?> TryResolveBackgroundForDeviceAsync(
        Guid deviceId,
        string slot,
        CancellationToken cancellationToken = default);
}

public sealed class DeviceBackgroundService : IDeviceBackgroundService
{
    public const int TargetWidth = 800;
    public const int TargetHeight = 480;
    public const int JpegQuality = 90;
    public const long MaxInputBytes = 10L * 1024 * 1024; // 10 MiB

    public const string SlotKiosk = "kiosk";
    public const string SlotIdleDay = "idle_day";
    public const string SlotIdleEvening = "idle_evening";
    public const string SlotBedtime = "bedtime";

    public static readonly IReadOnlyList<BackgroundSlotDefinition> AllSlots =
    [
        new BackgroundSlotDefinition(
            Slot: SlotIdleDay,
            CloudFileName: "idle-screen-day.jpg",
            PiTargetFileName: "idle-screen-day.jpg",
            ContentType: "image/jpeg",
            EncodeAsPng: false,
            DisplayName: "Standby (Tag)",
            Description: "Wird im Standby während der eingestellten Tageszeit angezeigt (800 × 480 px)."),
        new BackgroundSlotDefinition(
            Slot: SlotIdleEvening,
            CloudFileName: "idle-screen-evening.jpg",
            PiTargetFileName: "idle-screen-evening.jpg",
            ContentType: "image/jpeg",
            EncodeAsPng: false,
            DisplayName: "Standby (Abend)",
            Description: "Wird im Standby abends außerhalb der Tageszeit angezeigt (800 × 480 px)."),
        new BackgroundSlotDefinition(
            Slot: SlotBedtime,
            CloudFileName: "locked-screen.jpg",
            PiTargetFileName: "locked-screen.jpg",
            ContentType: "image/jpeg",
            EncodeAsPng: false,
            DisplayName: "Schlafenszeit (Sleep)",
            Description: "Wird bei aktiver Schlafenszeit-Sperre angezeigt (800 × 480 px)."),
        new BackgroundSlotDefinition(
            Slot: SlotKiosk,
            CloudFileName: "splash-screen.jpg",
            PiTargetFileName: "splash-screen.jpg",
            ContentType: "image/jpeg",
            EncodeAsPng: false,
            DisplayName: "Kiosk-Mode / Startbildschirm",
            Description: "Wird beim Hochfahren des Raspberry Pi sowie als Kiosk-Hintergrund angezeigt (800 × 480 px).")
    ];

    private static readonly Dictionary<string, BackgroundSlotDefinition> SlotsByName =
        AllSlots.ToDictionary(s => s.Slot, StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, (byte[] Bytes, string Sha256)> FallbackDefaultCache =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ISyncQueueService _syncQueue;
    private readonly IDeviceConnectionManager _connectionManager;
    private readonly IDeviceEventBus _eventBus;
    private readonly StorageOptions _storageOptions;
    private readonly IWebHostEnvironment _environment;
    private readonly ILogger<DeviceBackgroundService> _logger;

    public DeviceBackgroundService(
        IDbContextFactory<AppDbContext> dbFactory,
        ISyncQueueService syncQueue,
        IDeviceConnectionManager connectionManager,
        IDeviceEventBus eventBus,
        IOptions<StorageOptions> storageOptions,
        IWebHostEnvironment environment,
        ILogger<DeviceBackgroundService> logger)
    {
        _dbFactory = dbFactory;
        _syncQueue = syncQueue;
        _connectionManager = connectionManager;
        _eventBus = eventBus;
        _storageOptions = storageOptions.Value;
        _environment = environment;
        _logger = logger;
    }

    public static bool TryGetSlot(string? slot, out BackgroundSlotDefinition definition)
    {
        if (!string.IsNullOrWhiteSpace(slot) &&
            SlotsByName.TryGetValue(slot.Trim(), out var found))
        {
            definition = found;
            return true;
        }

        definition = null!;
        return false;
    }

    public async Task<IReadOnlyList<DeviceBackgroundSlotStatusDto>> GetDeviceBackgroundsAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default)
    {
        if (!await OwnsDeviceAsync(householdId, deviceId, cancellationToken))
        {
            return Array.Empty<DeviceBackgroundSlotStatusDto>();
        }

        var result = new List<DeviceBackgroundSlotStatusDto>(AllSlots.Count);
        foreach (var slot in AllSlots)
        {
            var resolved = await ResolveSlotAssetAsync(deviceId, slot, cancellationToken);
            result.Add(BuildSlotStatus(deviceId, slot, resolved));
        }

        return result;
    }

    public async Task<BackgroundOperationResult> UploadBackgroundAsync(
        Guid householdId,
        Guid deviceId,
        string slot,
        Stream imageStream,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetSlot(slot, out var def))
        {
            return new BackgroundOperationResult(
                false,
                "Unbekannter Bild-Slot. Erlaubt sind: idle_day, idle_evening, bedtime, kiosk.",
                HttpStatusCode: StatusCodes.Status400BadRequest);
        }

        if (!await OwnsDeviceAsync(householdId, deviceId, cancellationToken))
        {
            return new BackgroundOperationResult(
                false,
                "JukePI nicht gefunden.",
                HttpStatusCode: StatusCodes.Status404NotFound);
        }

        byte[] rawBytes;
        try
        {
            rawBytes = await ReadWithLimitAsync(imageStream, MaxInputBytes, cancellationToken);
        }
        catch (InvalidDataException ex)
        {
            return new BackgroundOperationResult(false, ex.Message, HttpStatusCode: StatusCodes.Status400BadRequest);
        }

        byte[] processedBytes;
        string sha256;
        try
        {
            (processedBytes, sha256) = ProcessBackgroundImage(rawBytes, def.EncodeAsPng);
        }
        catch (InvalidDataException ex)
        {
            return new BackgroundOperationResult(false, ex.Message, HttpStatusCode: StatusCodes.Status400BadRequest);
        }

        if (!TryGetCustomFilePath(deviceId, def, out var targetPath))
        {
            return new BackgroundOperationResult(
                false,
                "Interner Speicherpfad ungültig.",
                HttpStatusCode: StatusCodes.Status500InternalServerError);
        }

        var dir = Path.GetDirectoryName(targetPath)!;
        Directory.CreateDirectory(dir);
        var tmpPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(tmpPath, processedBytes, cancellationToken);
            File.Move(tmpPath, targetPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                try { File.Delete(tmpPath); } catch { }
            }
        }

        await EnqueueSyncJobAsync(deviceId, cancellationToken);

        var now = DateTimeOffset.UtcNow;
        _eventBus.Publish(new DeviceBackgroundsUpdatedEvent(householdId, deviceId, def.Slot, now));

        var resolved = new ResolvedBackgroundAsset(
            processedBytes,
            def.ContentType,
            def.PiTargetFileName,
            sha256,
            IsCustom: true,
            UpdatedAt: now);

        var isOnline = _connectionManager.IsConnected(deviceId);
        var msg = isOnline
            ? $"„{def.DisplayName}“ gespeichert und wird jetzt auf die JukePI synchronisiert."
            : $"„{def.DisplayName}“ gespeichert – wird automatisch synchronisiert, sobald die JukePI wieder online ist.";

        _logger.LogInformation(
            "Updated custom background slot '{Slot}' for device {DeviceId} ({Bytes} B, sha256={Sha})",
            def.Slot,
            deviceId,
            processedBytes.Length,
            sha256[..12]);

        return new BackgroundOperationResult(true, msg, BuildSlotStatus(deviceId, def, resolved));
    }

    public async Task<BackgroundOperationResult> ResetBackgroundAsync(
        Guid householdId,
        Guid deviceId,
        string slot,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetSlot(slot, out var def))
        {
            return new BackgroundOperationResult(
                false,
                "Unbekannter Bild-Slot.",
                HttpStatusCode: StatusCodes.Status400BadRequest);
        }

        if (!await OwnsDeviceAsync(householdId, deviceId, cancellationToken))
        {
            return new BackgroundOperationResult(
                false,
                "JukePI nicht gefunden.",
                HttpStatusCode: StatusCodes.Status404NotFound);
        }

        if (TryGetCustomFilePath(deviceId, def, out var targetPath) && File.Exists(targetPath))
        {
            File.Delete(targetPath);
        }

        await EnqueueSyncJobAsync(deviceId, cancellationToken);

        var now = DateTimeOffset.UtcNow;
        _eventBus.Publish(new DeviceBackgroundsUpdatedEvent(householdId, deviceId, def.Slot, now));

        var resolved = await ResolveSlotAssetAsync(deviceId, def, cancellationToken);
        var isOnline = _connectionManager.IsConnected(deviceId);
        var msg = isOnline
            ? $"„{def.DisplayName}“ auf Standardbild zurückgesetzt – wird jetzt auf die JukePI synchronisiert."
            : $"„{def.DisplayName}“ auf Standardbild zurückgesetzt – wird beim nächsten Reconnect synchronisiert.";

        _logger.LogInformation("Reset background slot '{Slot}' to default for device {DeviceId}", def.Slot, deviceId);

        return new BackgroundOperationResult(true, msg, BuildSlotStatus(deviceId, def, resolved));
    }

    public async Task<BackgroundOperationResult> SyncAllBackgroundsToDeviceAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default)
    {
        if (!await OwnsDeviceAsync(householdId, deviceId, cancellationToken))
        {
            return new BackgroundOperationResult(false, "JukePI nicht gefunden.", HttpStatusCode: StatusCodes.Status404NotFound);
        }

        await EnqueueSyncJobAsync(deviceId, cancellationToken);
        var isOnline = _connectionManager.IsConnected(deviceId);
        var msg = isOnline
            ? "Alle Hintergrundbilder werden jetzt auf die JukePI synchronisiert."
            : "Bild-Synchronisation vorgemerkt – startet automatisch, sobald die JukePI online ist.";

        return new BackgroundOperationResult(true, msg);
    }

    public async Task<ResolvedBackgroundAsset?> TryResolveBackgroundForWebAsync(
        Guid householdId,
        Guid deviceId,
        string slot,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetSlot(slot, out var def))
        {
            return null;
        }

        if (!await OwnsDeviceAsync(householdId, deviceId, cancellationToken))
        {
            return null;
        }

        return await ResolveSlotAssetAsync(deviceId, def, cancellationToken);
    }

    public async Task<ResolvedBackgroundAsset?> TryResolveBackgroundForDeviceAsync(
        Guid deviceId,
        string slot,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetSlot(slot, out var def))
        {
            return null;
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var exists = await db.Devices.AsNoTracking().AnyAsync(d => d.Id == deviceId, cancellationToken);
        if (!exists)
        {
            return null;
        }

        return await ResolveSlotAssetAsync(deviceId, def, cancellationToken);
    }

    private async Task EnqueueSyncJobAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        var files = new List<SyncBackgroundFileDto>(AllSlots.Count);
        foreach (var def in AllSlots)
        {
            var resolved = await ResolveSlotAssetAsync(deviceId, def, cancellationToken);
            files.Add(new SyncBackgroundFileDto(
                Slot: def.Slot,
                Filename: def.PiTargetFileName,
                Size: resolved.Bytes.LongLength,
                Sha256: resolved.Sha256,
                Url: $"/api/device/mascots/{def.Slot}",
                IsCustom: resolved.IsCustom));
        }

        var payload = new SyncBackgroundsPayloadDto(files);
        await _syncQueue.EnqueueJobAsync(
            deviceId,
            SyncJobType.SyncMascots,
            payload,
            albumId: null,
            replacePendingOfSameType: true,
            sendWakeupIfOnline: true,
            cancellationToken: cancellationToken);
    }

    private async Task<ResolvedBackgroundAsset> ResolveSlotAssetAsync(
        Guid deviceId,
        BackgroundSlotDefinition def,
        CancellationToken cancellationToken)
    {
        // 1. Per-device custom uploaded image
        if (TryGetCustomFilePath(deviceId, def, out var customPath) && File.Exists(customPath))
        {
            var bytes = await File.ReadAllBytesAsync(customPath, cancellationToken);
            if (bytes.Length > 0)
            {
                var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
                var updated = new DateTimeOffset(File.GetLastWriteTimeUtc(customPath), TimeSpan.Zero);
                return new ResolvedBackgroundAsset(bytes, def.ContentType, def.PiTargetFileName, sha, IsCustom: true, UpdatedAt: updated);
            }
        }

        // 2. Bundled default image placed in consolidated assets/<PiTargetFileName>
        var defaultPath = TryResolveBundledDefaultAssetPath(def);
        if (defaultPath is not null)
        {
            var bytes = await File.ReadAllBytesAsync(defaultPath, cancellationToken);
            if (bytes.Length > 0)
            {
                var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
                var updated = new DateTimeOffset(File.GetLastWriteTimeUtc(defaultPath), TimeSpan.Zero);
                return new ResolvedBackgroundAsset(bytes, def.ContentType, def.PiTargetFileName, sha, IsCustom: false, UpdatedAt: updated);
            }
        }

        // 3. Generated clean 800x480 JukePI default graphic fallback
        var fallback = FallbackDefaultCache.GetOrAdd(def.Slot, _ => GenerateDefaultBackgroundGraphic(def));
        return new ResolvedBackgroundAsset(
            fallback.Bytes,
            def.ContentType,
            def.PiTargetFileName,
            fallback.Sha256,
            IsCustom: false,
            UpdatedAt: null);
    }

    private string? TryResolveBundledDefaultAssetPath(BackgroundSlotDefinition def)
    {
        var baseCandidate = Path.Combine(AppContext.BaseDirectory, "assets", def.PiTargetFileName);
        if (File.Exists(baseCandidate))
        {
            return baseCandidate;
        }

        if (!string.IsNullOrWhiteSpace(_environment.ContentRootPath))
        {
            var current = new DirectoryInfo(_environment.ContentRootPath);
            for (var depth = 0; depth < 6 && current is not null; depth++)
            {
                var candidate = Path.Combine(current.FullName, "assets", def.PiTargetFileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
                current = current.Parent;
            }
        }

        return null;
    }

    private bool TryGetCustomFilePath(Guid deviceId, BackgroundSlotDefinition def, out string fullPath)
    {
        var rootPath = AnnouncementService.ResolveStorageRootPath(_storageOptions.RootPath);
        var relPath = $"devices/{deviceId:D}/mascots/{def.CloudFileName}";
        return AnnouncementService.TryResolvePathWithinRoot(rootPath, relPath, out fullPath);
    }

    private async Task<bool> OwnsDeviceAsync(Guid householdId, Guid deviceId, CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Devices.AsNoTracking().AnyAsync(
            d => d.Id == deviceId && d.HouseholdId == householdId,
            cancellationToken);
    }

    private static DeviceBackgroundSlotStatusDto BuildSlotStatus(
        Guid deviceId,
        BackgroundSlotDefinition def,
        ResolvedBackgroundAsset resolved)
    {
        var shortHash = resolved.Sha256[..Math.Min(12, resolved.Sha256.Length)];
        return new DeviceBackgroundSlotStatusDto(
            Slot: def.Slot,
            DisplayName: def.DisplayName,
            Description: def.Description,
            PiTargetFileName: def.PiTargetFileName,
            IsCustom: resolved.IsCustom,
            SizeBytes: resolved.Bytes.LongLength,
            Sha256: resolved.Sha256,
            UpdatedAt: resolved.UpdatedAt,
            PreviewUrl: $"/api/devices/{deviceId:D}/mascots/{def.Slot}?v={shortHash}");
    }

    private static async Task<byte[]> ReadWithLimitAsync(
        Stream stream,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[64 * 1024];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            total += read;
            if (total > maxBytes)
            {
                throw new InvalidDataException("Die Bilddatei ist zu groß (maximal 10 MB erlaubt).");
            }
            ms.Write(buffer, 0, read);
        }

        if (total == 0)
        {
            throw new InvalidDataException("Die hochgeladene Bilddatei ist leer.");
        }

        return ms.ToArray();
    }

    /// <summary>
    /// Decodes an uploaded background/splash image (JPG/PNG/WebP/BMP), center-crops it to 5:3 (800x480),
    /// scales to 800x480, and encodes as JPEG (or PNG if requested).
    /// </summary>
    public static (byte[] Bytes, string Sha256Hex) ProcessBackgroundImage(byte[] rawImageBytes, bool encodeAsPng)
    {
        if (rawImageBytes.Length == 0)
        {
            throw new InvalidDataException("Die hochgeladene Bilddatei ist leer.");
        }

        using var sourceBitmap = SKBitmap.Decode(rawImageBytes);
        if (sourceBitmap is null || sourceBitmap.Width <= 0 || sourceBitmap.Height <= 0)
        {
            throw new InvalidDataException("Ungültiges Bildformat. Bitte lade ein JPG-, PNG- oder WebP-Bild hoch.");
        }

        var targetAspect = (float)TargetWidth / TargetHeight;
        var srcAspect = (float)sourceBitmap.Width / sourceBitmap.Height;

        float cropWidth = sourceBitmap.Width;
        float cropHeight = sourceBitmap.Height;
        if (srcAspect > targetAspect)
        {
            cropWidth = sourceBitmap.Height * targetAspect;
        }
        else if (srcAspect < targetAspect)
        {
            cropHeight = sourceBitmap.Width / targetAspect;
        }

        var cropLeft = (sourceBitmap.Width - cropWidth) / 2f;
        var cropTop = (sourceBitmap.Height - cropHeight) / 2f;
        var srcRect = new SKRect(cropLeft, cropTop, cropLeft + cropWidth, cropTop + cropHeight);
        var dstRect = new SKRect(0, 0, TargetWidth, TargetHeight);

        var info = new SKImageInfo(TargetWidth, TargetHeight, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using var surface = SKSurface.Create(info)
            ?? throw new InvalidOperationException("SkiaSharp surface could not be allocated.");

        var canvas = surface.Canvas;
        canvas.Clear(new SKColor(16, 20, 26));

        using var sourceImage = SKImage.FromBitmap(sourceBitmap);
        using var paint = new SKPaint { IsAntialias = true };
        var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
        canvas.DrawImage(sourceImage, srcRect, dstRect, sampling, paint);
        canvas.Flush();

        using var outputImage = surface.Snapshot();
        using var encoded = encodeAsPng
            ? outputImage.Encode(SKEncodedImageFormat.Png, 100)
            : outputImage.Encode(SKEncodedImageFormat.Jpeg, JpegQuality);

        if (encoded is null)
        {
            throw new InvalidOperationException("Bild konnte nicht kodiert werden.");
        }

        var bytes = encoded.ToArray();
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        return (bytes, sha256);
    }

    /// <summary>
    /// Generates a clean 800x480 JukePI default image when no custom default asset file is present yet.
    /// </summary>
    public static (byte[] Bytes, string Sha256Hex) GenerateDefaultBackgroundGraphic(BackgroundSlotDefinition def)
    {
        var (topColor, bottomColor, accentColor, headline, subtitle) = def.Slot switch
        {
            SlotIdleDay => (
                new SKColor(26, 62, 102),
                new SKColor(16, 26, 44),
                new SKColor(56, 189, 248),
                "JukePI",
                "Standby · Tag"),
            SlotIdleEvening => (
                new SKColor(42, 34, 78),
                new SKColor(16, 20, 34),
                new SKColor(167, 139, 250),
                "JukePI",
                "Standby · Abend"),
            SlotBedtime => (
                new SKColor(18, 22, 46),
                new SKColor(10, 13, 26),
                new SKColor(250, 204, 21),
                "Schlafenszeit",
                "Gute Nacht · JukePI"),
            _ => (
                new SKColor(20, 32, 54),
                new SKColor(12, 16, 24),
                new SKColor(43, 125, 233),
                "JukePI",
                "Startet …")
        };

        var info = new SKImageInfo(TargetWidth, TargetHeight, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using var surface = SKSurface.Create(info)
            ?? throw new InvalidOperationException("SkiaSharp surface could not be allocated.");

        var canvas = surface.Canvas;
        using (var bgPaint = new SKPaint
        {
            IsAntialias = true,
            Shader = SKShader.CreateLinearGradient(
                new SKPoint(0, 0),
                new SKPoint(TargetWidth, TargetHeight),
                [topColor, bottomColor],
                SKShaderTileMode.Clamp)
        })
        {
            canvas.DrawRect(0, 0, TargetWidth, TargetHeight, bgPaint);
        }

        using (var glowPaint = new SKPaint
        {
            IsAntialias = true,
            Color = accentColor.WithAlpha(36)
        })
        {
            canvas.DrawCircle(TargetWidth / 2f, 185f, 92f, glowPaint);
        }

        using (var ringPaint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 3f,
            Color = accentColor.WithAlpha(160)
        })
        {
            canvas.DrawCircle(TargetWidth / 2f, 185f, 70f, ringPaint);
        }

        if (def.Slot == SlotBedtime)
        {
            using var moonPaint = new SKPaint { IsAntialias = true, Color = accentColor };
            canvas.DrawCircle(TargetWidth / 2f - 6f, 185f, 34f, moonPaint);
            using var cutoutPaint = new SKPaint { IsAntialias = true, Color = topColor };
            canvas.DrawCircle(TargetWidth / 2f + 12f, 175f, 30f, cutoutPaint);
        }
        else if (def.Slot == SlotIdleDay)
        {
            using var sunPaint = new SKPaint { IsAntialias = true, Color = new SKColor(253, 224, 71) };
            canvas.DrawCircle(TargetWidth / 2f, 185f, 28f, sunPaint);
        }
        else
        {
            using var notePaint = new SKPaint { IsAntialias = true, Color = accentColor };
            canvas.DrawCircle(TargetWidth / 2f - 14f, 206f, 14f, notePaint);
            canvas.DrawCircle(TargetWidth / 2f + 16f, 198f, 14f, notePaint);
            canvas.DrawRect(TargetWidth / 2f - 4f, 152f, 7f, 54f, notePaint);
            canvas.DrawRect(TargetWidth / 2f + 26f, 144f, 7f, 54f, notePaint);
            using var beamPath = new SKPathBuilder();
            beamPath.MoveTo(TargetWidth / 2f - 4f, 152f);
            beamPath.LineTo(TargetWidth / 2f + 33f, 144f);
            beamPath.LineTo(TargetWidth / 2f + 33f, 156f);
            beamPath.LineTo(TargetWidth / 2f - 4f, 164f);
            beamPath.Close();
            using var builtBeamPath = beamPath.Detach();
            canvas.DrawPath(builtBeamPath, notePaint);
        }

        using var typeface = SKTypeface.FromFamilyName("DejaVu Sans") ?? SKTypeface.Default;
        using var titleFont = new SKFont(typeface, 44f);
        using var titlePaint = new SKPaint { IsAntialias = true, Color = new SKColor(241, 245, 249) };
        canvas.DrawText(headline, TargetWidth / 2f, 326f, SKTextAlign.Center, titleFont, titlePaint);

        using var subFont = new SKFont(typeface, 22f);
        using var subPaint = new SKPaint { IsAntialias = true, Color = new SKColor(148, 163, 184) };
        canvas.DrawText(subtitle, TargetWidth / 2f, 368f, SKTextAlign.Center, subFont, subPaint);

        canvas.Flush();

        using var snapshot = surface.Snapshot();
        using var encoded = def.EncodeAsPng
            ? snapshot.Encode(SKEncodedImageFormat.Png, 100)
            : snapshot.Encode(SKEncodedImageFormat.Jpeg, JpegQuality);

        var bytes = encoded.ToArray();
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        return (bytes, sha);
    }
}
