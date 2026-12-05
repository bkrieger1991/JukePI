using System.Security.Cryptography;
using System.Text;
using JukePI.Shared.Dtos;
using JukePI.Shared.Localization;
using JukePI.WebApp.Auth;
using JukePI.WebApp.Data;
using JukePI.WebApp.Data.Entities;
using JukePI.WebApp.Options;
using JukePI.WebApp.Realtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace JukePI.WebApp.Services;

public sealed record CreateProvisioningTokenResult(
    bool Succeeded,
    string Message,
    string? RawToken = null,
    ProvisioningTokenSummaryDto? Token = null);

public sealed record ProvisioningTokenSummaryDto(
    Guid Id,
    string DeviceName,
    string CreatedByName,
    bool AutoReboot,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? ConsumedAt,
    DateTimeOffset? RevokedAt,
    Guid? DeviceId);

public sealed record ValidateProvisioningTokenResult(
    bool IsValid,
    string? ErrorCode = null,
    string? DeviceName = null,
    string? HouseholdName = null,
    DateTimeOffset? ExpiresAt = null);

public sealed record ClaimProvisioningTokenResult(
    bool Succeeded,
    string? ErrorCode = null,
    Guid? DeviceId = null,
    string? DeviceName = null,
    string? DeviceToken = null,
    string? ServerUrl = null);

public interface IProvisioningService
{
    Task<CreateProvisioningTokenResult> CreateTokenAsync(
        Guid householdId,
        Guid userId,
        string deviceName,
        bool autoReboot,
        CancellationToken ct = default);

    Task<IReadOnlyList<ProvisioningTokenSummaryDto>> ListActiveTokensAsync(
        Guid householdId,
        CancellationToken ct = default);

    Task<bool> RevokeTokenAsync(
        Guid householdId,
        Guid tokenId,
        CancellationToken ct = default);

    Task<ValidateProvisioningTokenResult> ValidateTokenAsync(
        string rawToken,
        CancellationToken ct = default);

    Task<bool> IsAuthorizedForBundleAsync(
        string rawBearerToken,
        CancellationToken ct = default);

    Task<ClaimProvisioningTokenResult> ClaimTokenAsync(
        string rawToken,
        string hardwareId,
        string softwareVersion,
        CancellationToken ct = default);
}

public sealed class ProvisioningService : IProvisioningService
{
    public const string TokenPrefix = "jb_prov_";
    public const string DeviceTokenPrefix = "jb_dev_";

    // Fixed-size striped locks serialize concurrent claims for the same token hash in-process
    // (avoiding nested-transaction errors on shared SQLite test connections) without unbounded memory growth.
    private static readonly SemaphoreSlim[] ClaimLocks = Enumerable
        .Range(0, 64)
        .Select(_ => new SemaphoreSlim(1, 1))
        .ToArray();

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly SetupOptions _setupOptions;
    private readonly CloudOptions _cloudOptions;
    private readonly IDeviceEventBus _eventBus;
    private readonly ILogger<ProvisioningService> _logger;

    public ProvisioningService(
        IDbContextFactory<AppDbContext> dbFactory,
        IOptions<SetupOptions> setupOptions,
        IOptions<CloudOptions> cloudOptions,
        IDeviceEventBus eventBus,
        ILogger<ProvisioningService> logger)
    {
        _dbFactory = dbFactory;
        _setupOptions = setupOptions.Value;
        _cloudOptions = cloudOptions.Value;
        _eventBus = eventBus;
        _logger = logger;
    }

    public async Task<CreateProvisioningTokenResult> CreateTokenAsync(
        Guid householdId,
        Guid userId,
        string deviceName,
        bool autoReboot,
        CancellationToken ct = default)
    {
        var cleanName = string.IsNullOrWhiteSpace(deviceName) ? "JukePI" : deviceName.Trim();
        if (cleanName.Length > 200)
        {
            cleanName = cleanName[..200];
        }

        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var membershipExists = await db.HouseholdMembers
            .AsNoTracking()
            .AnyAsync(m => m.HouseholdId == householdId && m.UserId == userId, ct);

        if (!membershipExists)
        {
            return new CreateProvisioningTokenResult(false, "Keine Berechtigung für diesen Haushalt.");
        }

        var now = DateTimeOffset.UtcNow;
        var maxActiveTokens = Math.Max(1, _setupOptions.MaxActiveTokensPerHousehold);

        // Evaluate ExpiresAt in memory for SQLite compatibility (DateTimeOffset comparison).
        var openTokenExpiries = await db.DeviceProvisioningTokens
            .AsNoTracking()
            .Where(t => t.HouseholdId == householdId && t.ConsumedAt == null && t.RevokedAt == null)
            .Select(t => t.ExpiresAt)
            .ToListAsync(ct);

        var activeCount = openTokenExpiries.Count(expiresAt => expiresAt > now);
        if (activeCount >= maxActiveTokens)
        {
            return new CreateProvisioningTokenResult(
                false,
                $"Es sind bereits {maxActiveTokens} aktive Installations-Befehle offen. Bitte widerrufe zuerst einen nicht mehr benötigten Befehl.");
        }

        var creatorName = await db.Users
            .AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.DisplayName)
            .FirstOrDefaultAsync(ct) ?? string.Empty;

        var ttlMinutes = Math.Clamp(_setupOptions.TokenTtlMinutes, 5, 1440);
        var rawToken = $"{TokenPrefix}{TokenCrypto.GenerateSecureToken(32)}";
        var tokenHash = TokenCrypto.Sha256Hex(rawToken);

        var entity = new DeviceProvisioningToken
        {
            Id = Guid.CreateVersion7(),
            HouseholdId = householdId,
            CreatedByUserId = userId,
            DeviceName = cleanName,
            TokenHash = tokenHash,
            InstallPiper = false,
            AutoReboot = autoReboot,
            ExpiresAt = now.AddMinutes(ttlMinutes),
            CreatedAt = now
        };

        db.DeviceProvisioningTokens.Add(entity);
        await db.SaveChangesAsync(ct);

        _logger.LogInformation(
            "Created device provisioning token {TokenId} for device '{DeviceName}' in household {HouseholdId} (expires {ExpiresAt})",
            entity.Id,
            entity.DeviceName,
            householdId,
            entity.ExpiresAt);

        var summary = new ProvisioningTokenSummaryDto(
            entity.Id,
            entity.DeviceName,
            string.IsNullOrWhiteSpace(creatorName) ? "Unbekannt" : creatorName,
            entity.AutoReboot,
            entity.CreatedAt,
            entity.ExpiresAt,
            entity.ConsumedAt,
            entity.RevokedAt,
            entity.DeviceId);

        return new CreateProvisioningTokenResult(
            true,
            $"Installations-Befehl für „{entity.DeviceName}“ wurde erstellt.",
            rawToken,
            summary);
    }

    public async Task<IReadOnlyList<ProvisioningTokenSummaryDto>> ListActiveTokensAsync(
        Guid householdId,
        CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var openTokens = await db.DeviceProvisioningTokens
            .AsNoTracking()
            .Include(t => t.CreatedByUser)
            .Where(t => t.HouseholdId == householdId && t.ConsumedAt == null && t.RevokedAt == null)
            .ToListAsync(ct);

        return openTokens
            .Where(t => t.ExpiresAt > now)
            .OrderByDescending(t => t.CreatedAt)
            .Select(t => new ProvisioningTokenSummaryDto(
                t.Id,
                t.DeviceName,
                t.CreatedByUser?.DisplayName ?? "Unbekannt",
                t.AutoReboot,
                t.CreatedAt,
                t.ExpiresAt,
                t.ConsumedAt,
                t.RevokedAt,
                t.DeviceId))
            .ToList();
    }

    public async Task<bool> RevokeTokenAsync(
        Guid householdId,
        Guid tokenId,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var token = await db.DeviceProvisioningTokens
            .FirstOrDefaultAsync(t => t.Id == tokenId && t.HouseholdId == householdId, ct);

        if (token is null || token.ConsumedAt.HasValue)
        {
            return false;
        }

        if (token.RevokedAt is null)
        {
            token.RevokedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            _logger.LogInformation(
                "Revoked device provisioning token {TokenId} ('{DeviceName}') in household {HouseholdId}",
                token.Id,
                token.DeviceName,
                householdId);
        }

        return true;
    }

    public async Task<ValidateProvisioningTokenResult> ValidateTokenAsync(
        string rawToken,
        CancellationToken ct = default)
    {
        var cleanToken = (rawToken ?? string.Empty).Trim();
        if (!cleanToken.StartsWith(TokenPrefix, StringComparison.Ordinal) ||
            cleanToken.Length <= TokenPrefix.Length)
        {
            return new ValidateProvisioningTokenResult(false, "invalid_or_expired_token");
        }

        var tokenHash = TokenCrypto.Sha256Hex(cleanToken);
        var now = DateTimeOffset.UtcNow;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var token = await db.DeviceProvisioningTokens
            .AsNoTracking()
            .Include(t => t.Household)
            .FirstOrDefaultAsync(t => t.TokenHash == tokenHash, ct);

        if (token is null ||
            !FixedTimeEquals(token.TokenHash, tokenHash) ||
            token.ConsumedAt.HasValue ||
            token.RevokedAt.HasValue ||
            token.ExpiresAt <= now)
        {
            return new ValidateProvisioningTokenResult(false, "invalid_or_expired_token");
        }

        return new ValidateProvisioningTokenResult(
            true,
            null,
            token.DeviceName,
            token.Household.Name,
            token.ExpiresAt);
    }

    public async Task<bool> IsAuthorizedForBundleAsync(
        string rawBearerToken,
        CancellationToken ct = default)
    {
        var cleanToken = (rawBearerToken ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(cleanToken))
        {
            return false;
        }

        var tokenHash = TokenCrypto.Sha256Hex(cleanToken);
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        if (cleanToken.StartsWith(TokenPrefix, StringComparison.Ordinal) &&
            cleanToken.Length > TokenPrefix.Length)
        {
            var now = DateTimeOffset.UtcNow;
            var token = await db.DeviceProvisioningTokens
                .AsNoTracking()
                .Where(t => t.TokenHash == tokenHash && t.ConsumedAt == null && t.RevokedAt == null)
                .Select(t => new { t.TokenHash, t.ExpiresAt })
                .FirstOrDefaultAsync(ct);

            return token is not null &&
                   FixedTimeEquals(token.TokenHash, tokenHash) &&
                   token.ExpiresAt > now;
        }

        if (cleanToken.StartsWith(DeviceTokenPrefix, StringComparison.Ordinal) &&
            cleanToken.Length > DeviceTokenPrefix.Length)
        {
            var deviceHash = await db.Devices
                .AsNoTracking()
                .Where(d => d.TokenHash == tokenHash)
                .Select(d => d.TokenHash)
                .FirstOrDefaultAsync(ct);

            return deviceHash is not null && FixedTimeEquals(deviceHash, tokenHash);
        }

        return false;
    }

    public async Task<ClaimProvisioningTokenResult> ClaimTokenAsync(
        string rawToken,
        string hardwareId,
        string softwareVersion,
        CancellationToken ct = default)
    {
        var cleanToken = (rawToken ?? string.Empty).Trim();
        if (!cleanToken.StartsWith(TokenPrefix, StringComparison.Ordinal) ||
            cleanToken.Length <= TokenPrefix.Length)
        {
            return new ClaimProvisioningTokenResult(false, "invalid_or_expired_token");
        }

        var cleanHardwareId = (hardwareId ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(cleanHardwareId))
        {
            return new ClaimProvisioningTokenResult(false, "invalid_hardware_id");
        }

        if (cleanHardwareId.Length > 128)
        {
            cleanHardwareId = cleanHardwareId[..128];
        }

        var cleanSoftwareVersion = (softwareVersion ?? string.Empty).Trim();
        if (cleanSoftwareVersion.Length > 64)
        {
            cleanSoftwareVersion = cleanSoftwareVersion[..64];
        }

        var tokenHash = TokenCrypto.Sha256Hex(cleanToken);
        var stripeIndex = GetLockStripeIndex(tokenHash);
        var gate = ClaimLocks[stripeIndex];

        await gate.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            await using var transaction = await DatabaseTransactionHelper.BeginWriteTransactionAsync(db, ct);

            var token = await db.DeviceProvisioningTokens
                .AsNoTracking()
                .Where(t => t.TokenHash == tokenHash)
                .Select(t => new
                {
                    t.Id,
                    t.HouseholdId,
                    t.DeviceName,
                    t.TokenHash,
                    t.ExpiresAt,
                    t.ConsumedAt,
                    t.RevokedAt
                })
                .FirstOrDefaultAsync(ct);

            if (token is null ||
                !FixedTimeEquals(token.TokenHash, tokenHash) ||
                token.ConsumedAt.HasValue ||
                token.RevokedAt.HasValue ||
                token.ExpiresAt <= now)
            {
                await transaction.RollbackAsync(ct);
                return new ClaimProvisioningTokenResult(false, "invalid_or_expired_token");
            }

            // Atomic one-time claim via conditional UPDATE to prevent concurrent double-claims across instances.
            var affectedRows = await db.DeviceProvisioningTokens
                .Where(t => t.Id == token.Id && t.ConsumedAt == null && t.RevokedAt == null && t.ExpiresAt > now)
                .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.ConsumedAt, now), ct);

            if (affectedRows != 1)
            {
                await transaction.RollbackAsync(ct);
                return new ClaimProvisioningTokenResult(false, "invalid_or_expired_token");
            }

            var rawDeviceToken = $"{DeviceTokenPrefix}{TokenCrypto.GenerateSecureToken(32)}";
            var deviceTokenHash = TokenCrypto.Sha256Hex(rawDeviceToken);

            var householdLocale = await db.Households
                .AsNoTracking()
                .Where(h => h.Id == token.HouseholdId)
                .Select(h => new { h.DefaultLanguage, h.TimeFormat })
                .FirstOrDefaultAsync(ct);

            var initialConfig = new DeviceConfigDto
            {
                DeviceName = token.DeviceName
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
                Id = Guid.CreateVersion7(),
                HouseholdId = token.HouseholdId,
                Name = token.DeviceName,
                HardwareId = cleanHardwareId,
                SoftwareVersion = cleanSoftwareVersion,
                TokenHash = deviceTokenHash,
                DesiredConfigJson = initialConfig.ToJson(),
                IsOnline = false,
                CreatedAt = now
            };

            db.Devices.Add(device);
            await db.SaveChangesAsync(ct);

            await db.DeviceProvisioningTokens
                .Where(t => t.Id == token.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.DeviceId, device.Id), ct);

            await transaction.CommitAsync(ct);

            _eventBus.Publish(new DevicePairedEvent(token.HouseholdId, device.Id, device.Name, now));

            _logger.LogInformation(
                "Claimed provisioning token {TokenId} and created device {DeviceId} ('{DeviceName}') for household {HouseholdId} (hardware {HardwareId}, software {SoftwareVersion})",
                token.Id,
                device.Id,
                device.Name,
                token.HouseholdId,
                cleanHardwareId,
                cleanSoftwareVersion);

            var serverUrl = (_cloudOptions.PublicBaseUrl ?? string.Empty).TrimEnd('/');
            return new ClaimProvisioningTokenResult(
                true,
                null,
                device.Id,
                device.Name,
                rawDeviceToken,
                serverUrl);
        }
        finally
        {
            gate.Release();
        }
    }

    private static int GetLockStripeIndex(string tokenHash)
    {
        var hash = StringComparer.Ordinal.GetHashCode(tokenHash);
        return (hash & 0x7FFFFFFF) % ClaimLocks.Length;
    }

    private static bool FixedTimeEquals(string expectedHex, string actualHex)
    {
        var expectedBytes = Encoding.UTF8.GetBytes(expectedHex);
        var actualBytes = Encoding.UTF8.GetBytes(actualHex);
        return expectedBytes.Length == actualBytes.Length &&
               CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }
}
