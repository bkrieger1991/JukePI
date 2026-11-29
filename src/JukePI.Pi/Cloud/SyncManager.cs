using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using JukePI.Pi.Core;
using JukePI.Shared.Protocol;

namespace JukePI.Pi.Cloud;

public sealed class SyncJobException : Exception
{
    public string ErrorCode { get; }
    public SyncJobException(string errorCode, string message, Exception? inner = null)
        : base(message, inner)
    {
        ErrorCode = errorCode;
    }
}

/// <summary>
/// Fetches and executes queued cloud SyncJobs sequentially in server priority order.
/// </summary>
public sealed partial class SyncManager
{
    private const int DownloadChunkBytes = 64 * 1024;
    private const int DefaultUploadChunkBytes = 5 * 1024 * 1024;
    private const int MaxFileAttempts = 3;
    private const double ProgressMinIntervalSeconds = 0.5;

    private static readonly HashSet<string> HandledJobTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "sync_config", "sync_alarms", "sync_mascots", "reset_progress", "reset_stats",
        "download_album", "upload_album", "ota_update", "update_meta", "update_cover", "delete_album"
    };

    private static readonly Dictionary<string, string> MascotSlotFilenames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["idle_day"] = "idle-screen-day.jpg",
        ["idle_evening"] = "idle-screen-evening.jpg",
        ["bedtime"] = "locked-screen.jpg",
        ["kiosk"] = "splash-screen.jpg"
    };

    [GeneratedRegex(@"[^A-Za-z0-9._\-]+")]
    private static partial Regex UnsafeSegmentRegex();

    private static readonly JsonSerializerOptions IndentedOptions = new() { WriteIndented = true };

    private readonly object _runLock = new();
    private bool _pendingRerun;
    private Task? _workerTask;

    private readonly Func<HttpClient> _httpClientFactory;
    private readonly Func<string, long> _freeBytesProvider;
    private readonly Func<string> _homeDirProvider;
    private readonly Func<string> _assetsDirProvider;
    private readonly OtaUpdater _otaUpdater;
    private readonly Action? _otaRestartCallback;
    private readonly int _otaRestartDelayMs;
    private readonly int _uploadChunkBytes;

    public ConfigManager ConfigManager { get; }
    public CredentialsStore CredentialsStore { get; }
    public CommandHandler CommandHandler { get; }
    public Action<string, object?>? EventSender { get; set; }
    public Action? OnMascotsUpdated { get; set; }

    private string MusicDir => CommandHandler.LibraryScanner.MusicDir;
    private string StagingRoot => Path.Combine(MusicDir, ".staging");

    public SyncManager(
        ConfigManager configManager,
        CredentialsStore credentialsStore,
        CommandHandler commandHandler,
        Action<string, object?>? eventSender = null,
        Func<HttpClient>? httpClientFactory = null,
        Func<string, long>? freeBytesProvider = null,
        Action? onMascotsUpdated = null,
        Func<string>? homeDirProvider = null,
        int uploadChunkBytes = DefaultUploadChunkBytes,
        OtaUpdater? otaUpdater = null,
        Action? otaRestartCallback = null,
        int otaRestartDelayMs = 1500,
        Func<string>? assetsDirProvider = null)
    {
        ConfigManager = configManager;
        CredentialsStore = credentialsStore;
        CommandHandler = commandHandler;
        EventSender = eventSender;
        OnMascotsUpdated = onMascotsUpdated;
        _httpClientFactory = httpClientFactory ?? (() => new HttpClient { Timeout = TimeSpan.FromSeconds(60) });
        _freeBytesProvider = freeBytesProvider ?? DefaultFreeBytes;
        _homeDirProvider = homeDirProvider ?? PiPaths.ResolveJukePiHome;
        _assetsDirProvider = assetsDirProvider ?? PiPaths.ResolveAssetsDir;
        _uploadChunkBytes = Math.Max(1024, uploadChunkBytes);
        _otaUpdater = otaUpdater ?? new OtaUpdater(_httpClientFactory, _freeBytesProvider, PiPaths.ResolveAppDir, PiPaths.ResolveDataDir);
        _otaRestartCallback = otaRestartCallback;
        _otaRestartDelayMs = Math.Max(0, otaRestartDelayMs);
    }

    public void TriggerSync()
    {
        lock (_runLock)
        {
            if (_workerTask is { IsCompleted: false })
            {
                _pendingRerun = true;
                return;
            }
            _pendingRerun = false;
            _workerTask = Task.Run(WorkerLoop);
        }
    }

    private void WorkerLoop()
    {
        while (true)
        {
            try { SyncPendingJobs(); } catch { }
            lock (_runLock)
            {
                if (_pendingRerun)
                {
                    _pendingRerun = false;
                    continue;
                }
                _workerTask = null;
                return;
            }
        }
    }

    public int SyncPendingJobs()
    {
        var credentials = CredentialsStore.Load();
        if (credentials is null) return 0;

        var jobs = FetchJobs(credentials);
        if (jobs.Count == 0) return 0;

        var processed = 0;
        foreach (var job in jobs)
        {
            var jobId = GetStr(job, "id") ?? string.Empty;
            var jobType = (GetStr(job, "job_type") ?? string.Empty).ToLowerInvariant();
            var payload = job.TryGetProperty("payload", out var p) && p.ValueKind == JsonValueKind.Object ? p : default;
            var effectiveAlbumId = GetStr(job, "album_id") ?? GetStr(payload, "album_id");

            if (string.IsNullOrEmpty(jobId) || !HandledJobTypes.Contains(jobType))
                continue;

            try
            {
                var (metaVer, contentVer, resolvedAlbumId) = ExecuteJob(credentials, jobId, jobType, effectiveAlbumId, payload);
                ReportJobResult(jobId, resolvedAlbumId ?? effectiveAlbumId, "completed", metaVersion: metaVer, contentVersion: contentVer);
                processed++;

                if (jobType == "ota_update")
                {
                    ScheduleOtaRestart();
                    break;
                }
            }
            catch (SyncJobException ex)
            {
                ReportJobResult(jobId, effectiveAlbumId, "failed", ex.ErrorCode, ex.Message);
            }
            catch (OtaUpdateException ex)
            {
                ReportJobResult(jobId, effectiveAlbumId, "failed", ex.ErrorCode, ex.Message);
            }
            catch (Exception ex)
            {
                ReportJobResult(jobId, effectiveAlbumId, "failed", "SYNC_EXECUTION_ERROR", ex.Message);
            }
        }

        return processed;
    }

    private string GetServerUrl(DeviceCredentials credentials)
        => (!string.IsNullOrEmpty(credentials.ServerUrl)
            ? credentials.ServerUrl
            : (ConfigManager.GetConfig().Cloud.ServerUrl ?? string.Empty)).Trim().TrimEnd('/');

    private List<JsonElement> FetchJobs(DeviceCredentials credentials)
    {
        var url = $"{GetServerUrl(credentials)}/api/device/sync/jobs";
        try
        {
            using var client = _httpClientFactory();
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credentials.DeviceToken);
            using var resp = client.Send(req);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(resp.Content.ReadAsStream());
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("jobs", out var arr) &&
                arr.ValueKind == JsonValueKind.Array)
            {
                return arr.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).Select(e => e.Clone()).ToList();
            }
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                return doc.RootElement.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).Select(e => e.Clone()).ToList();
            }
        }
        catch { }
        return [];
    }

    private JsonElement FetchManifest(DeviceCredentials credentials, string jobId)
    {
        var url = $"{GetServerUrl(credentials)}/api/device/sync/jobs/{jobId}/manifest";
        try
        {
            using var client = _httpClientFactory();
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credentials.DeviceToken);
            using var resp = client.Send(req);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(resp.Content.ReadAsStream());
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new SyncJobException("MANIFEST_ERROR", "Ungültiges Sync-Manifest vom Server erhalten.");
            return doc.RootElement.Clone();
        }
        catch (SyncJobException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new SyncJobException("MANIFEST_ERROR", $"Sync-Manifest konnte nicht geladen werden: {ex.Message}", ex);
        }
    }

    private (int? MetaVersion, int? ContentVersion, string? AlbumId) ExecuteJob(
        DeviceCredentials credentials,
        string jobId,
        string jobType,
        string? albumId,
        JsonElement payload)
    {
        switch (jobType)
        {
            case "sync_config":
                CommandHandler.ApplyConfigPayload(payload);
                return (null, null, albumId);

            case "sync_alarms":
                CommandHandler.ApplyAlarmsPayload(payload);
                return (null, null, albumId);

            case "sync_mascots":
                ExecuteSyncMascots(credentials, payload);
                return (null, null, albumId);

            case "reset_progress":
            {
                var p = EnsureAlbumIdInPayload(payload, albumId);
                CommandHandler.ResetAlbumProgressPayload(p);
                return (null, null, albumId);
            }

            case "reset_stats":
            {
                var p = EnsureAlbumIdInPayload(payload, albumId);
                CommandHandler.ResetAlbumStatsPayload(p);
                return (null, null, albumId);
            }

            case "download_album":
            {
                var (mv, cv, resolvedId) = ExecuteDownloadAlbum(credentials, jobId, albumId);
                return (mv, cv, resolvedId);
            }

            case "upload_album":
                return ExecuteUploadAlbum(credentials, jobId, payload);

            case "ota_update":
                ExecuteOtaUpdate(credentials, jobId, payload);
                return (null, null, null);

            case "update_meta":
            {
                var mv = ExecuteUpdateMeta(credentials, jobId, albumId, payload);
                return (mv, null, albumId);
            }

            case "update_cover":
            {
                var mv = ExecuteUpdateCover(credentials, jobId, albumId);
                return (mv, null, albumId);
            }

            case "delete_album":
                ExecuteDeleteAlbum(albumId, payload);
                return (null, null, albumId);

            default:
                return (null, null, albumId);
        }
    }

    private (int MetaVersion, int ContentVersion, string AlbumId) ExecuteDownloadAlbum(
        DeviceCredentials credentials,
        string jobId,
        string? albumId)
    {
        var manifest = FetchManifest(credentials, jobId);
        var effectiveAlbumId = GetStr(manifest, "album_id") ?? albumId ?? string.Empty;
        if (string.IsNullOrEmpty(effectiveAlbumId))
            throw new SyncJobException("INVALID_MANIFEST", "Manifest enthält keine album_id.");

        var folderSlug = SanitizeFolderName(GetStr(manifest, "folder_slug") ?? effectiveAlbumId, effectiveAlbumId);
        var metaVersion = Math.Max(1, GetInt(manifest, "meta_version", 1));
        var contentVersion = Math.Max(1, GetInt(manifest, "content_version", 1));

        if (!manifest.TryGetProperty("album_json", out var albumJsonEl) || albumJsonEl.ValueKind != JsonValueKind.Object)
            throw new SyncJobException("INVALID_MANIFEST", "Manifest enthält kein gültiges album_json.");

        var files = manifest.TryGetProperty("files", out var filesEl) && filesEl.ValueKind == JsonValueKind.Array
            ? filesEl.EnumerateArray().Where(f => f.ValueKind == JsonValueKind.Object).ToList()
            : [];

        long totalBytes = files.Sum(f => Math.Max(0L, GetLong(f, "size")));
        if (totalBytes <= 0) totalBytes = Math.Max(0L, GetLong(manifest, "total_bytes"));

        Directory.CreateDirectory(MusicDir);
        var stagingDir = Path.Combine(StagingRoot, SanitizeFolderName(effectiveAlbumId, "album"));
        Directory.CreateDirectory(stagingDir);

        var alreadyStaged = MeasureStagedBytes(stagingDir, files);
        var remaining = Math.Max(0L, totalBytes - alreadyStaged);
        var cfg = ConfigManager.GetConfig();
        var minFreeBytes = Math.Max(0L, cfg.Cloud.MinFreeDiskMb) * 1024 * 1024;
        var freeBytes = _freeBytesProvider(MusicDir);
        if (freeBytes < remaining + minFreeBytes)
        {
            throw new SyncJobException("INSUFFICIENT_STORAGE",
                $"Nicht genügend SD-Speicher frei (benötigt: {remaining + minFreeBytes} B, frei: {freeBytes} B).");
        }

        double lastEmit = 0.0;
        var lastStage = string.Empty;

        void EmitProgress(string stage, string currentFile, int completed, long bytesDone, bool force = false)
        {
            var now = Environment.TickCount64 / 1000.0;
            var pct = totalBytes == 0 ? 100 : Math.Min(100, (int)(bytesDone * 100 / Math.Max(1L, totalBytes)));
            if (!force && stage == lastStage && pct < 100 && (now - lastEmit) < ProgressMinIntervalSeconds)
                return;
            lastEmit = now;
            lastStage = stage;
            ReportProgress(jobId, effectiveAlbumId, stage, currentFile, completed, files.Count,
                totalBytes > 0 ? Math.Min(bytesDone, totalBytes) : bytesDone, totalBytes, pct);
        }

        EmitProgress("downloading", string.Empty, 0, alreadyStaged, force: true);

        var completedFiles = 0;
        long cumulativeBytes = 0;
        var serverUrl = GetServerUrl(credentials);
        var rateLimitKbps = Math.Max(0, cfg.Cloud.MaxDownloadRateKbps);

        using (var client = _httpClientFactory())
        {
            foreach (var fileEntry in files)
            {
                var fileName = SanitizeFileName(GetStr(fileEntry, "name") ?? string.Empty);
                var expectedSize = Math.Max(0L, GetLong(fileEntry, "size"));
                var expectedSha = (GetStr(fileEntry, "sha256") ?? string.Empty).ToLowerInvariant();
                var fileUrl = ResolveServerUrl(GetStr(fileEntry, "url") ?? $"/api/device/files/{effectiveAlbumId}/{fileName}", serverUrl);

                var baseBytes = cumulativeBytes;
                var doneCount = completedFiles;
                var downloaded = DownloadFileVerified(
                    client, credentials, fileUrl, stagingDir, fileName,
                    expectedSize, expectedSha, rateLimitKbps,
                    fileBytes => EmitProgress("downloading", fileName, doneCount, baseBytes + fileBytes, false));

                cumulativeBytes += downloaded;
                completedFiles++;
                EmitProgress("downloading", fileName, completedFiles, cumulativeBytes, force: true);
            }
        }

        var finalAlbumJson = JsonNode.Parse(albumJsonEl.GetRawText()) as JsonObject ?? new JsonObject();
        finalAlbumJson["album_id"] = effectiveAlbumId;
        finalAlbumJson["meta_version"] = metaVersion;
        finalAlbumJson["content_version"] = contentVersion;

        var scanner = CommandHandler.LibraryScanner;
        var existing = scanner.FindAlbum(effectiveAlbumId);
        var targetDir = Path.Combine(MusicDir, folderSlug);

        if (existing is not null && Directory.Exists(existing.Path))
        {
            var statsSrc = Path.Combine(existing.Path, "statistics.json");
            if (File.Exists(statsSrc))
                File.Copy(statsSrc, Path.Combine(stagingDir, "statistics.json"), overwrite: true);

            if (existing.Audiobook && LibraryHelpers.ParseBoolFlag(albumJsonEl.TryGetProperty("audiobook", out var abEl) ? abEl : null))
            {
                var srvTrack = finalAlbumJson["saved_track_index"]?.GetValue<int?>() ?? 0;
                var srvPos = finalAlbumJson["saved_time_pos"]?.GetValue<double?>() ?? 0.0;
                if (srvTrack == 0 && srvPos == 0.0)
                {
                    finalAlbumJson["saved_track_index"] = existing.SavedTrackIndex;
                    finalAlbumJson["saved_time_pos"] = existing.SavedTimePos;
                }
            }
        }

        PiPaths.WriteTextAtomic(Path.Combine(stagingDir, "album.json"),
            finalAlbumJson.ToJsonString(IndentedOptions) + Environment.NewLine);

        EmitProgress("committing", "album.json", completedFiles, totalBytes, force: true);
        AtomicCommitStagingDir(stagingDir, targetDir);

        if (existing is not null && !string.Equals(Path.GetFullPath(existing.Path), Path.GetFullPath(targetDir), StringComparison.OrdinalIgnoreCase))
        {
            try { if (Directory.Exists(existing.Path)) Directory.Delete(existing.Path, recursive: true); } catch { }
        }

        RescanLibraryAndNotify();
        return (metaVersion, contentVersion, effectiveAlbumId);
    }

    private int ExecuteUpdateMeta(DeviceCredentials credentials, string jobId, string? albumId, JsonElement payload)
    {
        JsonElement albumJsonEl = default;
        var hasAlbumJson = payload.ValueKind == JsonValueKind.Object &&
                           payload.TryGetProperty("album_json", out albumJsonEl) &&
                           albumJsonEl.ValueKind == JsonValueKind.Object;
        var folderSlug = GetStr(payload, "folder_slug") ?? string.Empty;
        var metaVersion = GetInt(payload, "meta_version", 1);
        var effectiveAlbumId = albumId ?? GetStr(payload, "album_id") ?? string.Empty;

        if (!hasAlbumJson)
        {
            var manifest = FetchManifest(credentials, jobId);
            effectiveAlbumId = GetStr(manifest, "album_id") ?? effectiveAlbumId;
            folderSlug = GetStr(manifest, "folder_slug") ?? folderSlug;
            metaVersion = Math.Max(1, GetInt(manifest, "meta_version", metaVersion));
            if (manifest.TryGetProperty("album_json", out albumJsonEl) && albumJsonEl.ValueKind == JsonValueKind.Object)
                hasAlbumJson = true;
        }

        if (!hasAlbumJson)
            throw new SyncJobException("INVALID_MANIFEST", "UpdateMeta enthält kein gültiges album_json.");

        var album = LocateInstalledAlbum(effectiveAlbumId, folderSlug)
            ?? throw new SyncJobException("ALBUM_NOT_FOUND", $"Album {effectiveAlbumId} ist lokal nicht installiert.");

        var updated = JsonNode.Parse(albumJsonEl.GetRawText()) as JsonObject ?? new JsonObject();
        if (!string.IsNullOrEmpty(effectiveAlbumId)) updated["album_id"] = effectiveAlbumId;
        updated["meta_version"] = Math.Max(1, metaVersion);
        if (updated["content_version"] is null) updated["content_version"] = album.ContentVersion;

        if (album.Audiobook && LibraryHelpers.ParseBoolFlag(albumJsonEl.TryGetProperty("audiobook", out var abEl) ? abEl : null))
        {
            updated["saved_track_index"] = album.SavedTrackIndex;
            updated["saved_time_pos"] = album.SavedTimePos;
        }

        PiPaths.WriteTextAtomic(Path.Combine(album.Path, "album.json"),
            updated.ToJsonString(IndentedOptions) + Environment.NewLine);
        RescanLibraryAndNotify();
        return Math.Max(1, metaVersion);
    }

    private int ExecuteUpdateCover(DeviceCredentials credentials, string jobId, string? albumId)
    {
        var manifest = FetchManifest(credentials, jobId);
        var effectiveAlbumId = GetStr(manifest, "album_id") ?? albumId ?? string.Empty;
        var folderSlug = GetStr(manifest, "folder_slug") ?? string.Empty;
        var metaVersion = Math.Max(1, GetInt(manifest, "meta_version", 1));

        var album = LocateInstalledAlbum(effectiveAlbumId, folderSlug)
            ?? throw new SyncJobException("ALBUM_NOT_FOUND", $"Album {effectiveAlbumId} ist lokal nicht installiert.");

        var files = manifest.TryGetProperty("files", out var filesEl) && filesEl.ValueKind == JsonValueKind.Array
            ? filesEl.EnumerateArray().Where(f => f.ValueKind == JsonValueKind.Object).ToList()
            : [];

        var coverEntry = files.FirstOrDefault(f => string.Equals(GetStr(f, "name"), "cover.jpg", StringComparison.OrdinalIgnoreCase));
        if (coverEntry.ValueKind != JsonValueKind.Object)
            throw new SyncJobException("INVALID_MANIFEST", "UpdateCover-Manifest enthält keine cover.jpg.");

        var stagingDir = Path.Combine(StagingRoot, $"{SanitizeFolderName(string.IsNullOrEmpty(effectiveAlbumId) ? folderSlug : effectiveAlbumId, "cover")}_cover");
        Directory.CreateDirectory(stagingDir);

        try
        {
            var serverUrl = GetServerUrl(credentials);
            var fileUrl = ResolveServerUrl(GetStr(coverEntry, "url") ?? $"/api/device/files/{effectiveAlbumId}/cover.jpg", serverUrl);
            using (var client = _httpClientFactory())
            {
                DownloadFileVerified(client, credentials, fileUrl, stagingDir, "cover.jpg",
                    Math.Max(0L, GetLong(coverEntry, "size")),
                    (GetStr(coverEntry, "sha256") ?? string.Empty).ToLowerInvariant(),
                    0, null);
            }

            PiPaths.CopyFileAtomic(Path.Combine(stagingDir, "cover.jpg"), Path.Combine(album.Path, "cover.jpg"));
            foreach (var oldName in new[] { "cover.png", "folder.jpg", "Cover.jpg" })
            {
                if (!string.Equals(oldName, "cover.jpg", StringComparison.Ordinal))
                {
                    var oldPath = Path.Combine(album.Path, oldName);
                    if (File.Exists(oldPath) && !string.Equals(Path.GetFullPath(oldPath), Path.GetFullPath(Path.Combine(album.Path, "cover.jpg")), StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(oldPath); } catch { }
                    }
                }
            }

            var manifestPath = Path.Combine(album.Path, "album.json");
            if (File.Exists(manifestPath))
            {
                try
                {
                    if (JsonNode.Parse(File.ReadAllText(manifestPath)) is JsonObject localObj)
                    {
                        localObj["meta_version"] = metaVersion;
                        PiPaths.WriteTextAtomic(manifestPath, localObj.ToJsonString(IndentedOptions) + Environment.NewLine);
                    }
                }
                catch { }
            }
        }
        finally
        {
            try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); } catch { }
        }

        RescanLibraryAndNotify();
        return metaVersion;
    }

    private void ExecuteDeleteAlbum(string? albumId, JsonElement payload)
    {
        var effectiveAlbumId = albumId ?? GetStr(payload, "album_id") ?? string.Empty;
        var folderSlug = GetStr(payload, "folder_slug") ?? string.Empty;

        var album = LocateInstalledAlbum(effectiveAlbumId, folderSlug);
        var targetPath = album?.Path;
        if (targetPath is null && !string.IsNullOrEmpty(folderSlug))
        {
            var candidate = Path.Combine(MusicDir, SanitizeFolderName(folderSlug, "album"));
            if (Directory.Exists(candidate)) targetPath = candidate;
        }

        CommandHandler.StateMachine.StopAlbumIfActive(effectiveAlbumId, targetPath);

        if (!string.IsNullOrEmpty(targetPath) && Directory.Exists(targetPath))
            Directory.Delete(targetPath, recursive: true);

        if (!string.IsNullOrEmpty(effectiveAlbumId))
        {
            var leftover = Path.Combine(StagingRoot, SanitizeFolderName(effectiveAlbumId, "album"));
            try { if (Directory.Exists(leftover)) Directory.Delete(leftover, recursive: true); } catch { }
        }

        RescanLibraryAndNotify();
    }

    private void ExecuteSyncMascots(DeviceCredentials credentials, JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty("files", out var filesEl) ||
            filesEl.ValueKind != JsonValueKind.Array)
            return;

        var files = filesEl.EnumerateArray().Where(f => f.ValueKind == JsonValueKind.Object).ToList();
        if (files.Count == 0) return;

        var assetsDir = _assetsDirProvider();
        Directory.CreateDirectory(assetsDir);
        var serverUrl = GetServerUrl(credentials);
        var stagingDir = Path.Combine(StagingRoot, "_mascots");
        Directory.CreateDirectory(stagingDir);
        var updatedAny = false;

        try
        {
            using var client = _httpClientFactory();
            foreach (var entry in files)
            {
                var slot = (GetStr(entry, "slot") ?? string.Empty).ToLowerInvariant();
                if (!MascotSlotFilenames.TryGetValue(slot, out var stageName))
                    continue;

                var targetPaths = ResolveMascotTargetPaths(slot, assetsDir);
                if (targetPaths.Count == 0) continue;

                var expectedSha = (GetStr(entry, "sha256") ?? string.Empty).ToLowerInvariant();
                var expectedSize = Math.Max(0L, GetLong(entry, "size"));

                if (!string.IsNullOrEmpty(expectedSha) &&
                    targetPaths.All(p => File.Exists(p) && OtaUpdater.ComputeFileSha256(p) == expectedSha))
                {
                    continue;
                }

                var fileUrl = ResolveServerUrl(GetStr(entry, "url") ?? $"/api/device/mascots/{slot}", serverUrl);
                DownloadFileVerified(client, credentials, fileUrl, stagingDir, stageName, expectedSize, expectedSha, 0, null);

                var stagedFile = Path.Combine(stagingDir, stageName);
                foreach (var targetPath in targetPaths)
                    PiPaths.CopyFileAtomic(stagedFile, targetPath);

                if (slot == "kiosk")
                    TryUpdatePlymouthSplash(targetPaths[0]);

                updatedAny = true;
            }
        }
        finally
        {
            try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); } catch { }
        }

        if (updatedAny)
        {
            try { OnMascotsUpdated?.Invoke(); } catch { }
        }
    }

    private (int MetaVersion, int ContentVersion, string AlbumId) ExecuteUploadAlbum(
        DeviceCredentials credentials,
        string jobId,
        JsonElement payload)
    {
        var folder = GetStr(payload, "folder") ?? string.Empty;
        if (string.IsNullOrEmpty(folder))
            throw new SyncJobException("INVALID_PAYLOAD", "Upload-Auftrag enthält keinen Ordnernamen.");

        var importTagId = GetBool(payload, "import_tag_id", true);
        var scanner = CommandHandler.LibraryScanner;
        var album = scanner.GetAlbumsByFolder().GetValueOrDefault(folder) ?? scanner.FindAlbum(folder)
            ?? throw new SyncJobException("ALBUM_NOT_FOUND", $"Lokales Medium '{folder}' wurde auf der Box nicht gefunden.");

        var uploadFiles = new List<(string Name, string FullPath, long Size)>();
        if (!album.IsRadio)
        {
            foreach (var fp in album.Files)
            {
                if (File.Exists(fp))
                    uploadFiles.Add((Path.GetFileName(fp), fp, new FileInfo(fp).Length));
            }
            if (uploadFiles.Count == 0)
                throw new SyncJobException("ALBUM_EMPTY", $"Album '{album.Titel}' enthält keine Audiodateien.");
        }

        if (!string.IsNullOrEmpty(album.Cover) && File.Exists(album.Cover))
        {
            var ext = Path.GetExtension(album.Cover).ToLowerInvariant();
            if (ext is not (".jpg" or ".jpeg" or ".png" or ".webp")) ext = ".jpg";
            uploadFiles.Add(($"cover{ext}", album.Cover, new FileInfo(album.Cover).Length));
        }

        var descriptors = uploadFiles.Select(f => new
        {
            name = f.Name,
            size = f.Size,
            chunk_count = Math.Max(1, (int)((f.Size + _uploadChunkBytes - 1) / _uploadChunkBytes))
        }).ToList();
        var totalBytes = uploadFiles.Sum(f => f.Size);
        var serverUrl = GetServerUrl(credentials);

        ReportProgress(jobId, string.Empty, "uploading", string.Empty, 0, uploadFiles.Count, 0, totalBytes, 0);

        using var client = _httpClientFactory();
        using var initReq = new HttpRequestMessage(HttpMethod.Post, $"{serverUrl}/api/device/import/init");
        initReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credentials.DeviceToken);
        initReq.Content = JsonContent.Create(new
        {
            job_id = jobId,
            folder,
            media_type = album.IsRadio ? "radio" : "album",
            files = descriptors
        });

        using var initResp = client.Send(initReq);
        if ((int)initResp.StatusCode >= 400)
        {
            var code = initResp.StatusCode == HttpStatusCode.Conflict ? "QUOTA_EXCEEDED" : "UPLOAD_INIT_ERROR";
            throw new SyncJobException(code, ExtractHttpError(initResp, "Import-Upload abgelehnt."));
        }

        using var initDoc = JsonDocument.Parse(initResp.Content.ReadAsStream());
        var sessionId = GetStr(initDoc.RootElement, "session_id") ?? string.Empty;
        if (string.IsNullOrEmpty(sessionId))
            throw new SyncJobException("UPLOAD_INIT_ERROR", "Server hat keine gültige session_id zurückgegeben.");

        try
        {
            var completedFiles = 0;
            long cumulativeBytes = 0;
            var chunkBuf = new byte[_uploadChunkBytes];

            for (var fileIdx = 0; fileIdx < uploadFiles.Count; fileIdx++)
            {
                var (uploadName, fullPath, size) = uploadFiles[fileIdx];
                var expectedChunks = descriptors[fileIdx].chunk_count;
                using (var fs = File.OpenRead(fullPath))
                {
                    for (var chunkIdx = 0; chunkIdx < expectedChunks; chunkIdx++)
                    {
                        var read = size == 0 && chunkIdx == 0 ? 0 : fs.Read(chunkBuf, 0, _uploadChunkBytes);
                        var payloadBytes = read == chunkBuf.Length ? chunkBuf : chunkBuf[..read];
                        var chunkUrl = $"{serverUrl}/api/device/import/{sessionId}/files/{fileIdx}/chunks/{chunkIdx}";
                        UploadChunkWithRetries(client, credentials, chunkUrl, payloadBytes, uploadName);
                        cumulativeBytes += read;
                    }
                }
                completedFiles++;
                var pct = totalBytes == 0 ? 100 : Math.Min(100, (int)(cumulativeBytes * 100 / Math.Max(1L, totalBytes)));
                ReportProgress(jobId, string.Empty, "uploading", uploadName, completedFiles, uploadFiles.Count, cumulativeBytes, totalBytes, pct);
            }

            JsonElement? localStats = null;
            var statsPath = Path.Combine(album.Path, "statistics.json");
            if (File.Exists(statsPath))
            {
                try
                {
                    using var sdoc = JsonDocument.Parse(File.ReadAllText(statsPath));
                    if (sdoc.RootElement.ValueKind == JsonValueKind.Object)
                        localStats = sdoc.RootElement.Clone();
                }
                catch { }
            }

            ReportProgress(jobId, string.Empty, "committing", "album.json", completedFiles, uploadFiles.Count, totalBytes, totalBytes, 100);

            using var commitReq = new HttpRequestMessage(HttpMethod.Post, $"{serverUrl}/api/device/import/{sessionId}/commit");
            commitReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credentials.DeviceToken);
            commitReq.Content = JsonContent.Create(new
            {
                job_id = jobId,
                folder,
                title = album.Titel,
                artist = album.Interpret,
                media_type = album.IsRadio ? "radio" : "album",
                audiobook = album.Audiobook && !album.IsRadio,
                tag_id = album.TagId,
                import_tag_id = importTagId,
                saved_track_index = album.SavedTrackIndex,
                saved_time_pos = album.SavedTimePos,
                stream_url = album.StreamUrl,
                stations = album.IsRadio ? album.Stations : [],
                tracks = !album.IsRadio ? album.Tracks : [],
                stats = localStats
            });

            using var commitResp = client.Send(commitReq);
            if ((int)commitResp.StatusCode >= 400)
            {
                var code = commitResp.StatusCode == HttpStatusCode.Conflict ? "QUOTA_EXCEEDED" : "UPLOAD_COMMIT_ERROR";
                throw new SyncJobException(code, ExtractHttpError(commitResp, "Import konnte nicht abgeschlossen werden."));
            }

            using var commitDoc = JsonDocument.Parse(commitResp.Content.ReadAsStream());
            var root = commitDoc.RootElement;
            var newAlbumId = GetStr(root, "album_id") ?? string.Empty;
            if (string.IsNullOrEmpty(newAlbumId))
                throw new SyncJobException("UPLOAD_COMMIT_ERROR", "Server hat keine neue album_id zurückgegeben.");

            var metaVersion = Math.Max(1, GetInt(root, "meta_version", 1));
            var contentVersion = Math.Max(1, GetInt(root, "content_version", 1));
            var effectiveTagId = GetStr(root, "tag_id");

            var manifestPath = Path.Combine(album.Path, "album.json");
            var localObj = File.Exists(manifestPath)
                ? (JsonNode.Parse(File.ReadAllText(manifestPath)) as JsonObject ?? new JsonObject())
                : new JsonObject();
            localObj["titel"] ??= album.Titel;
            localObj["interpret"] ??= album.Interpret;
            if (album.IsRadio) localObj["type"] = "radio";
            else localObj["audiobook"] ??= album.Audiobook;
            localObj["album_id"] = newAlbumId;
            localObj["meta_version"] = metaVersion;
            localObj["content_version"] = contentVersion;
            if (importTagId && effectiveTagId is not null)
                localObj["tag_id"] = effectiveTagId;

            PiPaths.WriteTextAtomic(manifestPath, localObj.ToJsonString(IndentedOptions) + Environment.NewLine);
            RescanLibraryAndNotify();
            return (metaVersion, contentVersion, newAlbumId);
        }
        catch
        {
            try
            {
                using var delReq = new HttpRequestMessage(HttpMethod.Delete, $"{serverUrl}/api/device/import/{sessionId}");
                delReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credentials.DeviceToken);
                using var _ = client.Send(delReq);
            }
            catch { }
            throw;
        }
    }

    private void ExecuteOtaUpdate(DeviceCredentials credentials, string jobId, JsonElement payload)
    {
        var targetVersion = GetStr(payload, "target_version") ?? "unknown";
        var expectedSha = (GetStr(payload, "sha256") ?? string.Empty).ToLowerInvariant();
        var expectedSize = Math.Max(0L, GetLong(payload, "size_bytes"));
        var downloadUrl = GetStr(payload, "download_url") ?? "/api/setup/bundle.tar.gz";

        _otaUpdater.ApplyUpdate(
            credentials,
            GetServerUrl(credentials),
            jobId,
            targetVersion,
            expectedSha,
            expectedSize,
            downloadUrl,
            (stage, file, done, total, pct, _) =>
                ReportProgress(jobId, string.Empty, stage, file, pct >= 100 ? 1 : 0, 1, done, total, pct));
    }

    private void ScheduleOtaRestart()
    {
        void Restart()
        {
            if (_otaRestartCallback is not null)
            {
                _otaRestartCallback();
                return;
            }
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "sudo",
                    ArgumentList = { "-n", "systemctl", "restart", "jukepi.service" },
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
            }
            catch { }
        }

        if (_otaRestartDelayMs <= 0) Restart();
        else _ = Task.Run(async () => { await Task.Delay(_otaRestartDelayMs); Restart(); });
    }

    private long DownloadFileVerified(
        HttpClient client,
        DeviceCredentials credentials,
        string url,
        string stagingDir,
        string fileName,
        long expectedSize,
        string expectedSha256,
        int rateLimitKbps,
        Action<long>? onBytes)
    {
        var finalPath = Path.Combine(stagingDir, fileName);
        var partPath = $"{finalPath}.part";

        if (File.Exists(finalPath))
        {
            if (string.IsNullOrEmpty(expectedSha256) || OtaUpdater.ComputeFileSha256(finalPath) == expectedSha256)
            {
                var size = new FileInfo(finalPath).Length;
                onBytes?.Invoke(size);
                return size;
            }
            File.Delete(finalPath);
        }

        SyncJobException? lastError = null;
        for (var attempt = 1; attempt <= MaxFileAttempts; attempt++)
        {
            var existingSize = File.Exists(partPath) ? new FileInfo(partPath).Length : 0L;
            if (expectedSize > 0 && existingSize > expectedSize)
            {
                File.Delete(partPath);
                existingSize = 0;
            }
            else if (expectedSize > 0 && existingSize == expectedSize)
            {
                if (string.IsNullOrEmpty(expectedSha256) || OtaUpdater.ComputeFileSha256(partPath) == expectedSha256)
                {
                    File.Move(partPath, finalPath, overwrite: true);
                    onBytes?.Invoke(expectedSize);
                    return expectedSize;
                }
                File.Delete(partPath);
                existingSize = 0;
            }

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credentials.DeviceToken);
                if (existingSize > 0) req.Headers.Range = new RangeHeaderValue(existingSize, null);

                using var resp = client.Send(req, HttpCompletionOption.ResponseHeadersRead);
                if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    if (File.Exists(partPath)) File.Delete(partPath);
                    lastError = new SyncJobException("DOWNLOAD_ERROR", $"Range nicht erfüllbar für {fileName}.");
                    continue;
                }

                resp.EnsureSuccessStatusCode();
                var isPartial = resp.StatusCode == HttpStatusCode.PartialContent && existingSize > 0;
                var fileBytes = isPartial ? existingSize : 0L;
                var windowStart = Environment.TickCount64 / 1000.0;
                long windowBytes = 0;

                using (var input = resp.Content.ReadAsStream())
                using (var fs = new FileStream(partPath, isPartial ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[DownloadChunkBytes];
                    int read;
                    while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        fs.Write(buffer, 0, read);
                        fileBytes += read;
                        windowBytes += read;
                        if (rateLimitKbps > 0)
                        {
                            var expectedElapsed = windowBytes / (double)(rateLimitKbps * 1024);
                            var actualElapsed = (Environment.TickCount64 / 1000.0) - windowStart;
                            if (expectedElapsed > actualElapsed)
                                Thread.Sleep(TimeSpan.FromSeconds(expectedElapsed - actualElapsed));
                        }
                        onBytes?.Invoke(fileBytes);
                    }
                    fs.Flush();
                }
            }
            catch (Exception ex)
            {
                lastError = new SyncJobException("DOWNLOAD_ERROR", $"Download-Fehler bei {fileName}: {ex.Message}", ex);
                continue;
            }

            if (!string.IsNullOrEmpty(expectedSha256) && OtaUpdater.ComputeFileSha256(partPath) != expectedSha256)
            {
                try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
                lastError = new SyncJobException("CHECKSUM_MISMATCH", $"Prüfsummenfehler (SHA-256) bei Datei {fileName}.");
                continue;
            }

            var finalSize = new FileInfo(partPath).Length;
            File.Move(partPath, finalPath, overwrite: true);
            onBytes?.Invoke(finalSize);
            return finalSize;
        }

        throw lastError ?? new SyncJobException("DOWNLOAD_ERROR", $"Datei {fileName} konnte nicht geladen werden.");
    }

    private void UploadChunkWithRetries(HttpClient client, DeviceCredentials credentials, string url, byte[] data, string fileName)
    {
        SyncJobException? lastError = null;
        for (var attempt = 1; attempt <= MaxFileAttempts; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Put, url);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credentials.DeviceToken);
                req.Content = new ByteArrayContent(data);
                req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                using var resp = client.Send(req);
                if ((int)resp.StatusCode >= 400)
                {
                    var msg = ExtractHttpError(resp, $"Upload-Fehler bei {fileName}.");
                    var code = (int)resp.StatusCode;
                    if (code is >= 400 and < 500 and not 408 and not 429)
                        throw new SyncJobException("UPLOAD_CHUNK_ERROR", msg);
                    lastError = new SyncJobException("UPLOAD_CHUNK_ERROR", msg);
                    continue;
                }
                return;
            }
            catch (SyncJobException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = new SyncJobException("UPLOAD_CHUNK_ERROR", $"Upload-Fehler bei {fileName}: {ex.Message}", ex);
            }
        }
        throw lastError ?? new SyncJobException("UPLOAD_CHUNK_ERROR", $"Datei {fileName} konnte nicht hochgeladen werden.");
    }

    private void AtomicCommitStagingDir(string stagingDir, string targetDir)
    {
        string? backupDir = null;
        if (Directory.Exists(targetDir))
        {
            Directory.CreateDirectory(StagingRoot);
            backupDir = Path.Combine(StagingRoot, $".backup_{Guid.NewGuid():N}");
            Directory.Move(targetDir, backupDir);
        }

        try
        {
            Directory.Move(stagingDir, targetDir);
        }
        catch
        {
            if (backupDir is not null && Directory.Exists(backupDir) && !Directory.Exists(targetDir))
            {
                try { Directory.Move(backupDir, targetDir); } catch { }
            }
            throw;
        }

        if (backupDir is not null && Directory.Exists(backupDir))
        {
            try { Directory.Delete(backupDir, recursive: true); } catch { }
        }
    }

    private static List<string> ResolveMascotTargetPaths(string slot, string assetsDir)
    {
        if (!MascotSlotFilenames.TryGetValue(slot, out var filename)) return [];
        return [Path.Combine(assetsDir, filename)];
    }

    private static void TryUpdatePlymouthSplash(string splashPath)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
        const string plymouthTarget = "/usr/share/plymouth/themes/jukepi/splash.png";
        try
        {
            var targetDir = Path.GetDirectoryName(plymouthTarget);
            if (string.IsNullOrEmpty(targetDir) || !Directory.Exists(targetDir))
                return;

            var tmpPng = Path.Combine(Path.GetTempPath(), $"jukepi_plymouth_{Guid.NewGuid():N}.png");
            try
            {
                using (var bmp = new Avalonia.Media.Imaging.Bitmap(splashPath))
                    bmp.Save(tmpPng);
                PiPaths.CopyFileAtomic(tmpPng, plymouthTarget);
            }
            finally
            {
                try { if (File.Exists(tmpPng)) File.Delete(tmpPng); } catch { }
            }
        }
        catch { }
    }

    private Album? LocateInstalledAlbum(string albumId, string folderSlug)
    {
        var scanner = CommandHandler.LibraryScanner;
        if (!string.IsNullOrEmpty(albumId))
        {
            var found = scanner.FindAlbum(albumId);
            if (found is not null) return found;
        }
        if (!string.IsNullOrEmpty(folderSlug))
            return scanner.FindAlbum(folderSlug);
        return null;
    }

    private static long MeasureStagedBytes(string stagingDir, List<JsonElement> files)
    {
        long total = 0;
        foreach (var entry in files)
        {
            var name = GetStr(entry, "name") ?? string.Empty;
            if (string.IsNullOrEmpty(name) || name.StartsWith('.') || name.Contains("..", StringComparison.Ordinal))
                continue;
            var finalPath = Path.Combine(stagingDir, Path.GetFileName(name));
            var partPath = $"{finalPath}.part";
            if (File.Exists(finalPath)) total += new FileInfo(finalPath).Length;
            else if (File.Exists(partPath)) total += new FileInfo(partPath).Length;
        }
        return total;
    }

    private void RescanLibraryAndNotify()
    {
        CommandHandler.LibraryScanner.Scan();
        CommandHandler.StateMachine.OnLibraryRescanned();
        try
        {
            var installed = CommandHandler.LibraryScanner.BuildInstalledAlbumsInventory();
            EventSender?.Invoke(DeviceActions.LocalLibraryInventory, new { installed_albums = installed });
        }
        catch { }
    }

    private void ReportProgress(
        string jobId, string albumId, string stage, string currentFile,
        int completedFiles, int totalFiles, long bytesDownloaded, long bytesTotal, int percent)
    {
        EventSender?.Invoke(DeviceActions.SyncProgress, new
        {
            job_id = jobId,
            album_id = albumId,
            stage,
            current_file = currentFile,
            completed_files = completedFiles,
            total_files = totalFiles,
            bytes_downloaded = bytesDownloaded,
            bytes_total = bytesTotal,
            percent
        });
    }

    private void ReportJobResult(
        string jobId, string? albumId, string status,
        string? errorCode = null, string? errorMessage = null,
        int? metaVersion = null, int? contentVersion = null)
    {
        var payload = new Dictionary<string, object?>
        {
            ["job_id"] = jobId,
            ["album_id"] = albumId,
            ["status"] = status,
            ["error_code"] = errorCode,
            ["error_message"] = errorMessage
        };
        if (metaVersion.HasValue) payload["meta_version"] = metaVersion.Value;
        if (contentVersion.HasValue) payload["content_version"] = contentVersion.Value;
        EventSender?.Invoke(DeviceActions.SyncJobResult, payload);
    }

    private static string SanitizeFolderName(string rawName, string fallback)
    {
        var baseName = Path.GetFileName((rawName ?? string.Empty).Replace('\\', '/').Trim());
        var cleaned = UnsafeSegmentRegex().Replace(baseName, "_").Trim('.', '_', ' ');
        if (string.IsNullOrEmpty(cleaned))
            cleaned = UnsafeSegmentRegex().Replace(fallback, "_").Trim('.', '_', ' ');
        if (string.IsNullOrEmpty(cleaned))
            cleaned = $"album_{Guid.NewGuid().ToString("N")[..8]}";
        return cleaned.Length > 160 ? cleaned[..160] : cleaned;
    }

    private static string SanitizeFileName(string rawName)
    {
        var clean = Path.GetFileName((rawName ?? string.Empty).Replace('\\', '/').Trim());
        if (string.IsNullOrEmpty(clean) || clean.StartsWith('.') || clean.Contains("..", StringComparison.Ordinal))
            throw new SyncJobException("INVALID_MANIFEST", $"Unsafe manifest filename: '{rawName}'");
        return clean;
    }

    private static string ResolveServerUrl(string pathOrUrl, string serverUrl)
    {
        var raw = (pathOrUrl ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(raw))
            throw new SyncJobException("INVALID_MANIFEST", "Empty download URL in sync manifest.");
        try
        {
            return CommandHandler.ResolveSameOriginUrl(raw, serverUrl);
        }
        catch (Exception ex)
        {
            throw new SyncJobException("INVALID_MANIFEST", ex.Message, ex);
        }
    }

    private static JsonElement EnsureAlbumIdInPayload(JsonElement payload, string? albumId)
    {
        if (string.IsNullOrEmpty(albumId)) return payload;
        var obj = payload.ValueKind == JsonValueKind.Object
            ? (JsonNode.Parse(payload.GetRawText()) as JsonObject ?? new JsonObject())
            : new JsonObject();
        obj["album_id"] ??= albumId;
        return JsonSerializer.SerializeToElement(obj);
    }

    private static string ExtractHttpError(HttpResponseMessage resp, string fallback)
    {
        try
        {
            using var doc = JsonDocument.Parse(resp.Content.ReadAsStream());
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                var msg = GetStr(doc.RootElement, "error") ?? GetStr(doc.RootElement, "message");
                if (!string.IsNullOrEmpty(msg)) return msg;
            }
        }
        catch { }
        return $"{fallback} (HTTP {(int)resp.StatusCode})";
    }

    private static long DefaultFreeBytes(string path)
    {
        var target = Directory.Exists(path) ? path : (Path.GetDirectoryName(Path.GetFullPath(path)) ?? path);
        var root = Path.GetPathRoot(Path.GetFullPath(target)) ?? "/";
        return new DriveInfo(root).AvailableFreeSpace;
    }

    private static string? GetStr(JsonElement el, string key)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString()?.Trim()
            : null;

    private static int GetInt(JsonElement el, string key, int fallback)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var v)
            ? v
            : fallback;

    private static long GetLong(JsonElement el, string key, long fallback = 0)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out var v)
            ? v
            : fallback;

    private static bool GetBool(JsonElement el, string key, bool fallback)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(key, out var p)) return fallback;
        if (p.ValueKind == JsonValueKind.True) return true;
        if (p.ValueKind == JsonValueKind.False) return false;
        return fallback;
    }
}
