using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using JukePI.Pi.Core;

namespace JukePI.Pi.Cloud;

public sealed record PairingSessionInfo(
    string PairingId,
    string Code,
    string PollSecret,
    int ExpiresInSeconds,
    string VerifyUrl,
    double CreatedAtMonotonic);

public sealed record PairingPollResponse(
    string Status,
    string? DeviceId = null,
    string? DeviceToken = null);

public sealed class PairingException : Exception
{
    public PairingException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// Handles unauthenticated pairing initiation and polling against JukePI Cloud.
/// </summary>
public sealed class PairingClient
{
    private readonly string _serverUrl;
    private readonly HttpClient _httpClient;

    public PairingClient(string serverUrl, HttpClient? httpClient = null)
    {
        _serverUrl = serverUrl.Trim().TrimEnd('/');
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
    }

    public async Task<PairingSessionInfo> InitPairingAsync(
        string hardwareId,
        string? softwareVersion = null,
        CancellationToken cancellationToken = default)
    {
        var url = $"{_serverUrl}/api/device/pairing/init";
        var resolvedVersion = string.IsNullOrWhiteSpace(softwareVersion)
            ? PiVersion.Current
            : softwareVersion.Trim();
        try
        {
            using var resp = await _httpClient.PostAsJsonAsync(url, new
            {
                hardware_id = hardwareId,
                software_version = resolvedVersion
            }, cancellationToken);

            resp.EnsureSuccessStatusCode();
            var dto = await resp.Content.ReadFromJsonAsync<InitWireResponse>(cancellationToken)
                ?? throw new PairingException("Ungültige Antwort bei der Kopplung.");

            return new PairingSessionInfo(
                dto.PairingId,
                dto.Code,
                dto.PollSecret,
                dto.ExpiresInSeconds > 0 ? dto.ExpiresInSeconds : 600,
                dto.VerifyUrl,
                Environment.TickCount64 / 1000.0);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PairingException("Zeitüberschreitung – Server antwortet nicht. Bitte WLAN prüfen.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new PairingException("Keine Verbindung zum Server – bitte WLAN prüfen.", ex);
        }
        catch (Exception ex) when (ex is not PairingException and not OperationCanceledException)
        {
            throw new PairingException($"Kopplung fehlgeschlagen: {ex.Message}", ex);
        }
    }

    public async Task<PairingPollResponse> PollOnceAsync(
        string pairingId,
        string pollSecret,
        CancellationToken cancellationToken = default)
    {
        var url = $"{_serverUrl}/api/device/pairing/poll";
        try
        {
            using var resp = await _httpClient.PostAsJsonAsync(url, new
            {
                pairing_id = pairingId,
                poll_secret = pollSecret
            }, cancellationToken);

            if (resp.StatusCode == HttpStatusCode.Unauthorized)
                return new PairingPollResponse("expired");

            resp.EnsureSuccessStatusCode();
            var dto = await resp.Content.ReadFromJsonAsync<PollWireResponse>(cancellationToken);
            var status = (dto?.Status ?? "expired").Trim().ToLowerInvariant();
            if (status == "approved" && !string.IsNullOrEmpty(dto?.DeviceId) && !string.IsNullOrEmpty(dto?.DeviceToken))
                return new PairingPollResponse("approved", dto.DeviceId, dto.DeviceToken);
            if (status == "pending")
                return new PairingPollResponse("pending");
            return new PairingPollResponse("expired");
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PairingException("Zeitüberschreitung beim Prüfen der Kopplung.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new PairingException("Keine Verbindung zum Server – bitte WLAN prüfen.", ex);
        }
        catch (Exception ex) when (ex is not PairingException and not OperationCanceledException)
        {
            throw new PairingException($"Fehler beim Abfragen der Kopplung: {ex.Message}", ex);
        }
    }

    private sealed class InitWireResponse
    {
        [JsonPropertyName("pairing_id")] public string PairingId { get; set; } = string.Empty;
        [JsonPropertyName("code")] public string Code { get; set; } = string.Empty;
        [JsonPropertyName("poll_secret")] public string PollSecret { get; set; } = string.Empty;
        [JsonPropertyName("expires_in_seconds")] public int ExpiresInSeconds { get; set; } = 600;
        [JsonPropertyName("verify_url")] public string VerifyUrl { get; set; } = string.Empty;
    }

    private sealed class PollWireResponse
    {
        [JsonPropertyName("status")] public string? Status { get; set; }
        [JsonPropertyName("device_id")] public string? DeviceId { get; set; }
        [JsonPropertyName("device_token")] public string? DeviceToken { get; set; }
    }
}
