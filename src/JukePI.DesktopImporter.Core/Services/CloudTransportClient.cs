using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using JukePI.DesktopImporter.Core.Models;
using JukePI.Shared.Dtos;
using JukePI.Shared.Json;
using JukePI.Shared.Utils;

namespace JukePI.DesktopImporter.Core.Services;

public sealed class CloudTransportException : Exception
{
    public HttpStatusCode? StatusCode { get; }

    public CloudTransportException(string message, HttpStatusCode? statusCode = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

public interface ICloudTransportClient
{
    string ServerUrl { get; }
    bool IsConfigured { get; }

    void Configure(string serverUrl, string importerToken);

    Task<ImporterMeResponse> GetMeAsync(CancellationToken cancellationToken = default);

    Task<ImporterCommitResponse> UploadPackagedAlbumAsync(
        string albumDir,
        string title,
        string artist,
        bool audiobook,
        IReadOnlyList<AlbumTrackDto> tracks,
        IReadOnlyList<TargetDeviceSelection> targetDevices,
        bool normalizeReplayGainOnServer = false,
        IProgress<ImportProgressUpdate>? progress = null,
        CancellationToken cancellationToken = default);
}

public sealed class CloudTransportClient : ICloudTransportClient
{
    public const int DefaultChunkSizeBytes = 5 * 1024 * 1024; // 5 MiB
    public const int MaxChunkRetries = 3;

    private readonly HttpClient _httpClient;
    private string _serverUrl = string.Empty;
    private string _importerToken = string.Empty;

    public CloudTransportClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public string ServerUrl => _serverUrl;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(_serverUrl) &&
        !string.IsNullOrWhiteSpace(_importerToken);

    public void Configure(string serverUrl, string importerToken)
    {
        _serverUrl = NormalizeServerUrl(serverUrl);
        _importerToken = (importerToken ?? string.Empty).Trim();
    }

    public static string NormalizeServerUrl(string? raw)
    {
        var trimmed = (raw ?? string.Empty).Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(trimmed))
        {
            return string.Empty;
        }

        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = $"https://{trimmed}";
        }

        return trimmed.TrimEnd('/');
    }

    public async Task<ImporterMeResponse> GetMeAsync(CancellationToken cancellationToken = default)
    {
        EnsureConfigured();

        using var req = CreateRequest(HttpMethod.Get, "/api/importer/me");
        HttpResponseMessage resp;
        try
        {
            resp = await _httpClient.SendAsync(req, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new CloudTransportException(
                $"Cloud-Server „{_serverUrl}“ ist nicht erreichbar: {ex.Message}",
                inner: ex);
        }

        using (resp)
        {
            var body = await resp.Content.ReadAsStringAsync(cancellationToken);
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                throw new CloudTransportException(
                    "Importer-Token ungültig oder widerrufen. Bitte prüfe das Token in den WebApp-Einstellungen.",
                    resp.StatusCode);
            }

            if (!resp.IsSuccessStatusCode)
            {
                throw new CloudTransportException(
                    ExtractErrorMessage(body, $"Server-Fehler (HTTP {(int)resp.StatusCode})."),
                    resp.StatusCode);
            }

            var parsed = JsonSerializer.Deserialize<ImporterMeResponse>(body, ImporterJsonOptions.SnakeCase);
            if (parsed is null || !parsed.Ok)
            {
                throw new CloudTransportException("Ungültige Antwort vom Cloud-Server.", resp.StatusCode);
            }

            return parsed;
        }
    }

    public async Task<ImporterCommitResponse> UploadPackagedAlbumAsync(
        string albumDir,
        string title,
        string artist,
        bool audiobook,
        IReadOnlyList<AlbumTrackDto> tracks,
        IReadOnlyList<TargetDeviceSelection> targetDevices,
        bool normalizeReplayGainOnServer = false,
        IProgress<ImportProgressUpdate>? progress = null,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();

        if (!Directory.Exists(albumDir))
        {
            throw new CloudTransportException($"Lokales Album-Verzeichnis nicht gefunden: {albumDir}");
        }

        var filesToUpload = Directory.EnumerateFiles(albumDir)
            .Select(p => new FileInfo(p))
            .Where(fi => !fi.Name.StartsWith('.'))
            .OrderBy(fi => fi.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (filesToUpload.Count == 0)
        {
            throw new CloudTransportException("Im lokalen Album-Verzeichnis befinden sich keine Dateien zum Hochladen.");
        }

        var initFiles = filesToUpload.Select(fi => new UploadInitFileDescriptor
        {
            Name = fi.Name,
            Size = fi.Length,
            ChunkCount = Math.Max(1, (int)Math.Ceiling((double)Math.Max(1, fi.Length) / DefaultChunkSizeBytes))
        }).ToList();

        var totalBytes = filesToUpload.Sum(f => f.Length);
        progress?.Report(new ImportProgressUpdate(
            "uploading",
            0.76,
            $"Starte Cloud-Upload ({ByteSizeFormatter.FormatBytes(totalBytes)}) …"));

        Guid sessionId;
        int chunkSizeBytes;

        // 1. Init session (checks 5-GiB quota atomically)
        using (var initReq = CreateRequest(HttpMethod.Post, "/api/importer/uploads/init"))
        {
            initReq.Content = JsonContent.Create(
                new UploadInitRequest
                {
                    FolderName = Path.GetFileName(albumDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                    Files = initFiles
                },
                options: ImporterJsonOptions.SnakeCase);

            using var initResp = await SendSafeAsync(initReq, cancellationToken);
            var initBody = await initResp.Content.ReadAsStringAsync(cancellationToken);
            if (!initResp.IsSuccessStatusCode)
            {
                throw new CloudTransportException(
                    ExtractErrorMessage(initBody, $"Upload-Start fehlgeschlagen (HTTP {(int)initResp.StatusCode})."),
                    initResp.StatusCode);
            }

            var parsedInit = JsonSerializer.Deserialize<ImporterUploadInitResponse>(initBody, ImporterJsonOptions.SnakeCase);
            if (parsedInit is null || !parsedInit.Ok)
            {
                throw new CloudTransportException(parsedInit?.Error ?? "Upload-Sitzung konnte nicht initialisiert werden.");
            }

            sessionId = parsedInit.SessionId;
            chunkSizeBytes = parsedInit.ChunkSizeBytes > 0 ? parsedInit.ChunkSizeBytes : DefaultChunkSizeBytes;
        }

        // 2. Upload chunks (5 MiB) with retry & automatic server-side cancel on failure/cancellation
        try
        {
            long uploadedBytes = 0;
            var buffer = new byte[Math.Min(chunkSizeBytes, DefaultChunkSizeBytes)];

            for (var fileIdx = 0; fileIdx < filesToUpload.Count; fileIdx++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fileInfo = filesToUpload[fileIdx];
                var expectedChunks = initFiles[fileIdx].ChunkCount;

                await using var fs = new FileStream(
                    fileInfo.FullName,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    64 * 1024,
                    useAsync: true);

                for (var chunkIdx = 0; chunkIdx < expectedChunks; chunkIdx++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var bytesToRead = (int)Math.Min(DefaultChunkSizeBytes, Math.Max(0, fileInfo.Length - fs.Position));
                    var chunkBytes = bytesToRead == 0 ? Array.Empty<byte>() : new byte[bytesToRead];
                    var offset = 0;
                    while (offset < bytesToRead)
                    {
                        var read = await fs.ReadAsync(chunkBytes.AsMemory(offset, bytesToRead - offset), cancellationToken);
                        if (read <= 0) break;
                        offset += read;
                    }

                    if (offset != chunkBytes.Length)
                    {
                        Array.Resize(ref chunkBytes, offset);
                    }

                    await UploadChunkWithRetryAsync(sessionId, fileIdx, chunkIdx, chunkBytes, cancellationToken);
                    uploadedBytes += chunkBytes.Length;

                    var fraction = totalBytes > 0 ? Math.Clamp((double)uploadedBytes / totalBytes, 0.0, 1.0) : 1.0;
                    var overall = 0.76 + fraction * 0.20; // 76% .. 96%
                    progress?.Report(new ImportProgressUpdate(
                        "uploading",
                        overall,
                        $"Lade hoch ({fileIdx + 1}/{filesToUpload.Count}): {fileInfo.Name} ({ByteSizeFormatter.FormatBytes(uploadedBytes)} / {ByteSizeFormatter.FormatBytes(totalBytes)})"));
                }
            }

            // 3. Commit pre-packaged album & assign target devices
            progress?.Report(new ImportProgressUpdate(
                "committing",
                0.97,
                "Speichere Album in der Cloud-Mediathek & starte JukePI-Sync …"));

            using var commitReq = CreateRequest(HttpMethod.Post, $"/api/importer/uploads/{sessionId:D}/commit");
            commitReq.Content = JsonContent.Create(
                new ImporterCommitRequest
                {
                    Title = title,
                    Artist = artist,
                    Audiobook = audiobook,
                    NormalizeReplayGain = normalizeReplayGainOnServer,
                    Tracks = tracks.ToList(),
                    TargetDevices = targetDevices.Select(td => new ImporterTargetDeviceDto
                    {
                        DeviceId = td.DeviceId,
                        TagId = string.IsNullOrWhiteSpace(td.TagId) ? null : NfcUtils.NormalizeTagId(td.TagId),
                        ForceReassignTag = td.ForceReassignTag
                    }).ToList()
                },
                options: ImporterJsonOptions.SnakeCase);

            using var commitResp = await SendSafeAsync(commitReq, cancellationToken);
            var commitBody = await commitResp.Content.ReadAsStringAsync(cancellationToken);
            if (!commitResp.IsSuccessStatusCode)
            {
                throw new CloudTransportException(
                    ExtractErrorMessage(commitBody, $"Album-Commit fehlgeschlagen (HTTP {(int)commitResp.StatusCode})."),
                    commitResp.StatusCode);
            }

            var parsedCommit = JsonSerializer.Deserialize<ImporterCommitResponse>(commitBody, ImporterJsonOptions.SnakeCase);
            if (parsedCommit is null || !parsedCommit.Ok)
            {
                throw new CloudTransportException(parsedCommit?.Error ?? "Unbekannter Fehler beim Abschließen des Uploads.");
            }

            progress?.Report(new ImportProgressUpdate(
                "committing",
                1.0,
                parsedCommit.Message));

            return parsedCommit;
        }
        catch
        {
            await TryCancelUploadSessionAsync(sessionId);
            throw;
        }
    }

    private async Task UploadChunkWithRetryAsync(
        Guid sessionId,
        int fileIndex,
        int chunkIndex,
        byte[] chunkBytes,
        CancellationToken cancellationToken)
    {
        Exception? lastException = null;
        for (var attempt = 1; attempt <= MaxChunkRetries; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var req = CreateRequest(
                    HttpMethod.Put,
                    $"/api/importer/uploads/{sessionId:D}/files/{fileIndex}/chunks/{chunkIndex}");
                req.Content = new ByteArrayContent(chunkBytes);
                req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

                using var resp = await _httpClient.SendAsync(req, cancellationToken);
                if (resp.IsSuccessStatusCode)
                {
                    return;
                }

                var body = await resp.Content.ReadAsStringAsync(cancellationToken);
                var message = ExtractErrorMessage(body, $"Chunk-Upload fehlgeschlagen (HTTP {(int)resp.StatusCode}).");

                // Do not retry non-transient 4xx errors (except 408 / 429)
                if ((int)resp.StatusCode >= 400 && (int)resp.StatusCode < 500 &&
                    resp.StatusCode != HttpStatusCode.RequestTimeout &&
                    resp.StatusCode != HttpStatusCode.TooManyRequests)
                {
                    throw new CloudTransportException(message, resp.StatusCode);
                }

                lastException = new CloudTransportException(message, resp.StatusCode);
            }
            catch (CloudTransportException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastException = ex;
            }

            if (attempt < MaxChunkRetries)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(400 * attempt * attempt), cancellationToken);
            }
        }

        throw new CloudTransportException(
            $"Chunk {chunkIndex + 1} (Datei {fileIndex + 1}) konnte nach {MaxChunkRetries} Versuchen nicht übertragen werden: {lastException?.Message}",
            inner: lastException);
    }

    private async Task TryCancelUploadSessionAsync(Guid sessionId)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var req = CreateRequest(HttpMethod.Delete, $"/api/importer/uploads/{sessionId:D}");
            using var resp = await _httpClient.SendAsync(req, cts.Token);
        }
        catch
        {
            // Best-effort cleanup so reserved cloud quota is released promptly
        }
    }

    private async Task<HttpResponseMessage> SendSafeAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new CloudTransportException($"Verbindungsfehler zum Cloud-Server: {ex.Message}", inner: ex);
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string relativePath)
    {
        var url = $"{_serverUrl}{relativePath}";
        var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _importerToken);
        req.Headers.UserAgent.ParseAdd("JukePIMediaImporter/2.0");
        return req;
    }

    private void EnsureConfigured()
    {
        if (!IsConfigured)
        {
            throw new CloudTransportException("Noch nicht mit der JukePI Cloud gekoppelt. Bitte Server-URL und Importer-Token eingeben.");
        }
    }

    private static string ExtractErrorMessage(string body, string fallback)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return fallback;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String)
                {
                    var text = err.GetString();
                    if (!string.IsNullOrWhiteSpace(text)) return text;
                }
                if (doc.RootElement.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String)
                {
                    var text = msg.GetString();
                    if (!string.IsNullOrWhiteSpace(text)) return text;
                }
            }
        }
        catch
        {
            // Ignore non-JSON error bodies
        }

        return fallback;
    }
}
