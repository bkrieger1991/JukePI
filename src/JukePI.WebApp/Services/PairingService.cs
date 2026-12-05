using System.Security.Cryptography;
using System.Text;
using JukePI.WebApp.Auth;
using JukePI.WebApp.Data;
using JukePI.WebApp.Data.Entities;
using JukePI.WebApp.Options;
using JukePI.WebApp.Realtime;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using JukePI.Shared.Dtos;
using JukePI.Shared.Localization;
using JukePI.Shared.Protocol;

namespace JukePI.WebApp.Services;

public sealed record PairingInitResult(
    Guid PairingId,
    string FormattedCode,
    string RawCode,
    string PollSecret,
    int ExpiresInSeconds,
    string VerifyUrl);

public enum PairingPollStatus
{
    Pending,
    Approved,
    Expired,
    Unauthorized
}

public sealed record PairingPollResult(
    PairingPollStatus Status,
    Guid? DeviceId = null,
    string? DeviceToken = null);

public sealed record PairingApproveResult(
    bool Succeeded,
    string Message,
    Device? Device = null);

public interface IPairingService
{
    Task<PairingInitResult> InitPairingAsync(
        string hardwareId,
        string softwareVersion,
        CancellationToken cancellationToken = default);

    Task<PairingPollResult> PollPairingAsync(
        Guid pairingId,
        string pollSecret,
        CancellationToken cancellationToken = default);

    Task<PairingApproveResult> ApprovePairingAsync(
        string rawOrFormattedCode,
        string deviceName,
        Guid householdId,
        Guid userId,
        CancellationToken cancellationToken = default);

    Task<bool> UnpairDeviceAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default);
}

public sealed class PairingService : IPairingService
{
    public const int PairingTtlSeconds = 600;
    private const string ProtectorPurpose = "JukePI.Pairing.OneTimeToken.v1";

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IDataProtector _protector;
    private readonly CloudOptions _cloudOptions;
    private readonly IDeviceConnectionManager _connectionManager;
    private readonly IDeviceEventBus _eventBus;
    private readonly ILogger<PairingService> _logger;

    public PairingService(
        IDbContextFactory<AppDbContext> dbFactory,
        IDataProtectionProvider dataProtectionProvider,
        IOptions<CloudOptions> cloudOptions,
        IDeviceConnectionManager connectionManager,
        IDeviceEventBus eventBus,
        ILogger<PairingService> logger)
    {
        _dbFactory = dbFactory;
        _protector = dataProtectionProvider.CreateProtector(ProtectorPurpose);
        _cloudOptions = cloudOptions.Value;
        _connectionManager = connectionManager;
        _eventBus = eventBus;
        _logger = logger;
    }

    public async Task<PairingInitResult> InitPairingAsync(
        string hardwareId,
        string softwareVersion,
        CancellationToken cancellationToken = default)
    {
        var cleanHardwareId = (hardwareId ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(cleanHardwareId))
        {
            throw new ArgumentException("HardwareId is required.", nameof(hardwareId));
        }

        if (cleanHardwareId.Length > 128)
        {
            cleanHardwareId = cleanHardwareId[..128];
        }

        var now = DateTimeOffset.UtcNow;

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        // Expire stale pending sessions (both globally expired and previous sessions for the same Pi).
        var pendingSessions = await db.PairingSessions
            .Where(s => s.Status == PairingSessionStatus.Pending)
            .ToListAsync(cancellationToken);

        foreach (var existing in pendingSessions)
        {
            if (existing.ExpiresAt <= now || string.Equals(existing.HardwareId, cleanHardwareId, StringComparison.Ordinal))
            {
                existing.Status = PairingSessionStatus.Expired;
            }
        }

        var activeCodes = pendingSessions
            .Where(s => s.Status == PairingSessionStatus.Pending)
            .Select(s => s.Code)
            .ToHashSet(StringComparer.Ordinal);

        string rawCode = string.Empty;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var candidate = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
            if (!activeCodes.Contains(candidate))
            {
                rawCode = candidate;
                break;
            }
        }

        if (string.IsNullOrEmpty(rawCode))
        {
            throw new InvalidOperationException("Unable to allocate a unique pairing code.");
        }

        var pollSecret = $"ps_{TokenCrypto.GenerateSecureToken(24)}";
        var pollSecretHash = TokenCrypto.Sha256Hex(pollSecret);

        var session = new PairingSession
        {
            Code = rawCode,
            HardwareId = cleanHardwareId,
            PollSecretHash = pollSecretHash,
            Status = PairingSessionStatus.Pending,
            ExpiresAt = now.AddSeconds(PairingTtlSeconds),
            CreatedAt = now
        };

        db.PairingSessions.Add(session);
        await db.SaveChangesAsync(cancellationToken);

        var baseUrl = (_cloudOptions.PublicBaseUrl ?? string.Empty).TrimEnd('/');
        var verifyUrl = string.IsNullOrEmpty(baseUrl)
            ? $"/pair?code={rawCode}"
            : $"{baseUrl}/pair?code={rawCode}";

        _logger.LogInformation(
            "Initialized pairing session {PairingId} for hardware {HardwareId} (software {SoftwareVersion})",
            session.Id,
            cleanHardwareId,
            softwareVersion);

        return new PairingInitResult(
            session.Id,
            FormatCode(rawCode),
            rawCode,
            pollSecret,
            PairingTtlSeconds,
            verifyUrl);
    }

    public async Task<PairingPollResult> PollPairingAsync(
        Guid pairingId,
        string pollSecret,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(pollSecret))
        {
            return new PairingPollResult(PairingPollStatus.Unauthorized);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var session = await db.PairingSessions
            .FirstOrDefaultAsync(s => s.Id == pairingId, cancellationToken);

        if (session is null)
        {
            return new PairingPollResult(PairingPollStatus.Unauthorized);
        }

        var suppliedHash = TokenCrypto.Sha256Hex(pollSecret.Trim());
        if (!FixedTimeEquals(session.PollSecretHash, suppliedHash))
        {
            return new PairingPollResult(PairingPollStatus.Unauthorized);
        }

        var now = DateTimeOffset.UtcNow;

        if (session.Status == PairingSessionStatus.Pending)
        {
            if (session.ExpiresAt <= now)
            {
                session.Status = PairingSessionStatus.Expired;
                await db.SaveChangesAsync(cancellationToken);
                return new PairingPollResult(PairingPollStatus.Expired);
            }

            return new PairingPollResult(PairingPollStatus.Pending);
        }

        if (session.Status == PairingSessionStatus.Approved)
        {
            if (session.ExpiresAt <= now ||
                !session.DeviceId.HasValue ||
                string.IsNullOrEmpty(session.OneTimeTokenProtected))
            {
                session.Status = PairingSessionStatus.Expired;
                session.OneTimeTokenProtected = null;
                await db.SaveChangesAsync(cancellationToken);
                return new PairingPollResult(PairingPollStatus.Expired);
            }

            string plaintextToken;
            try
            {
                plaintextToken = _protector.Unprotect(session.OneTimeTokenProtected);
            }
            catch (CryptographicException ex)
            {
                _logger.LogError(ex, "Failed to unprotect one-time device token for pairing session {PairingId}", pairingId);
                session.Status = PairingSessionStatus.Expired;
                session.OneTimeTokenProtected = null;
                await db.SaveChangesAsync(cancellationToken);
                return new PairingPollResult(PairingPollStatus.Expired);
            }

            // One-time delivery: immediately clear encrypted token and mark session as consumed.
            var deviceId = session.DeviceId.Value;
            session.OneTimeTokenProtected = null;
            session.Status = PairingSessionStatus.Consumed;
            await db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Delivered one-time device token for pairing session {PairingId} (device {DeviceId})",
                pairingId,
                deviceId);

            return new PairingPollResult(PairingPollStatus.Approved, deviceId, plaintextToken);
        }

        return new PairingPollResult(PairingPollStatus.Expired);
    }

    public async Task<PairingApproveResult> ApprovePairingAsync(
        string rawOrFormattedCode,
        string deviceName,
        Guid householdId,
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        var normalizedCode = NormalizeCode(rawOrFormattedCode);
        if (normalizedCode.Length != 6)
        {
            return new PairingApproveResult(false, "Bitte gib einen gültigen 6-stelligen Kopplungscode ein.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var session = await db.PairingSessions
            .FirstOrDefaultAsync(
                s => s.Code == normalizedCode && s.Status == PairingSessionStatus.Pending,
                cancellationToken);

        if (session is null)
        {
            return new PairingApproveResult(false, "Kopplungscode nicht gefunden oder bereits verwendet.");
        }

        var now = DateTimeOffset.UtcNow;
        if (session.ExpiresAt <= now)
        {
            session.Status = PairingSessionStatus.Expired;
            await db.SaveChangesAsync(cancellationToken);
            return new PairingApproveResult(false, "Dieser Kopplungscode ist abgelaufen. Bitte fordere auf der JukePI einen neuen Code an.");
        }

        var cleanName = string.IsNullOrWhiteSpace(deviceName) ? "JukePI" : deviceName.Trim();
        if (cleanName.Length > 200)
        {
            cleanName = cleanName[..200];
        }

        var rawDeviceToken = $"jb_dev_{TokenCrypto.GenerateSecureToken(32)}";
        var tokenHash = TokenCrypto.Sha256Hex(rawDeviceToken);

        var householdLocale = await db.Households
            .AsNoTracking()
            .Where(h => h.Id == householdId)
            .Select(h => new { h.DefaultLanguage, h.TimeFormat })
            .FirstOrDefaultAsync(cancellationToken);

        var initialConfig = new DeviceConfigDto
        {
            DeviceName = cleanName
        };
        initialConfig.Ui.Language = SupportedLanguages.NormalizeOrFallback(
            householdLocale?.DefaultLanguage,
            SupportedLanguages.LegacyDefaultLanguage);
        initialConfig.Ui.TimeFormat = LocaleTimeFormatter.NormalizeTimeFormat(
            householdLocale?.TimeFormat,
            TimeFormatMode.Default);
        initialConfig.ClampAndNormalize();

        var device = new Device
        {
            HouseholdId = householdId,
            Name = cleanName,
            HardwareId = session.HardwareId,
            TokenHash = tokenHash,
            DesiredConfigJson = initialConfig.ToJson(),
            IsOnline = false,
            CreatedAt = now
        };

        db.Devices.Add(device);

        session.Status = PairingSessionStatus.Approved;
        session.ClaimedByUserId = userId;
        session.HouseholdId = householdId;
        session.DeviceId = device.Id;
        session.OneTimeTokenProtected = _protector.Protect(rawDeviceToken);

        await db.SaveChangesAsync(cancellationToken);

        _eventBus.Publish(new DevicePairedEvent(householdId, device.Id, device.Name, now));

        _logger.LogInformation(
            "User {UserId} paired device {DeviceId} ('{DeviceName}') to household {HouseholdId}",
            userId,
            device.Id,
            device.Name,
            householdId);

        return new PairingApproveResult(true, $"JukePI „{device.Name}“ wurde erfolgreich gekoppelt!", device);
    }

    public async Task<bool> UnpairDeviceAsync(
        Guid householdId,
        Guid deviceId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var device = await db.Devices
            .FirstOrDefaultAsync(d => d.Id == deviceId && d.HouseholdId == householdId, cancellationToken);

        if (device is null)
        {
            return false;
        }

        db.Devices.Remove(device);
        await db.SaveChangesAsync(cancellationToken);

        await _connectionManager.DisconnectAsync(
            deviceId,
            DeviceWebSocketCloseCodes.DeviceRevoked,
            "Device revoked",
            cancellationToken);

        _eventBus.Publish(new DeviceUnpairedEvent(householdId, deviceId, DateTimeOffset.UtcNow));

        _logger.LogInformation(
            "Unpaired and revoked device {DeviceId} from household {HouseholdId}",
            deviceId,
            householdId);

        return true;
    }

    public static string NormalizeCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(6);
        foreach (var ch in raw)
        {
            if (char.IsAsciiDigit(ch))
            {
                sb.Append(ch);
            }
        }

        return sb.ToString();
    }

    public static string FormatCode(string sixDigits)
    {
        var clean = NormalizeCode(sixDigits);
        return clean.Length == 6 ? $"{clean[..3]}-{clean[3..]}" : clean;
    }

    private static bool FixedTimeEquals(string expectedHex, string actualHex)
    {
        var expectedBytes = Encoding.UTF8.GetBytes(expectedHex);
        var actualBytes = Encoding.UTF8.GetBytes(actualHex);
        return expectedBytes.Length == actualBytes.Length &&
               CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }
}
