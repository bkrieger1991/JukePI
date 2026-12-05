using System.Security.Claims;
using JukePI.Shared.Localization;
using JukePI.WebApp.Data;
using JukePI.WebApp.Data.Entities;
using JukePI.WebApp.Options;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace JukePI.WebApp.Auth;

public sealed record LocalAuthResult(
    bool Succeeded,
    string? ErrorMessage = null,
    User? User = null,
    ClaimsPrincipal? Principal = null,
    bool IsLockedOut = false);

public interface ILocalAuthService
{
    Task<bool> HasAnyUsersAsync(CancellationToken cancellationToken = default);

    Task<LocalAuthResult> CreateInitialAdminAsync(
        string username,
        string displayName,
        string householdName,
        string password,
        CancellationToken cancellationToken = default,
        string? initialLanguage = null,
        string? initialTimeFormat = null);

    Task<LocalAuthResult> AuthenticateAsync(
        string username,
        string password,
        CancellationToken cancellationToken = default);

    Task<LocalAuthResult> RegisterAsync(
        string username,
        string displayName,
        string password,
        string? inviteToken = null,
        CancellationToken cancellationToken = default);

    Task<LocalAuthResult> ChangePasswordAsync(
        Guid userId,
        string currentPassword,
        string newPassword,
        CancellationToken cancellationToken = default);

    Task<LocalAuthResult> AdminResetPasswordAsync(
        Guid adminUserId,
        Guid targetUserId,
        string newPassword,
        CancellationToken cancellationToken = default);

    Task ApplyEmergencyPasswordResetAsync(CancellationToken cancellationToken = default);

    ClaimsPrincipal BuildClaimsPrincipal(User user);
}

public sealed class LocalAuthService : ILocalAuthService
{
    private static readonly SemaphoreSlim SetupLock = new(1, 1);

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IPasswordHasher<LocalCredential> _passwordHasher;
    private readonly IUserProvisioningService _userProvisioning;
    private readonly IOptionsMonitor<AuthOptions> _authOptions;
    private readonly IOptionsMonitor<StorageOptions> _storageOptions;
    private readonly ILogger<LocalAuthService> _logger;

    public LocalAuthService(
        IDbContextFactory<AppDbContext> dbFactory,
        IPasswordHasher<LocalCredential> passwordHasher,
        IUserProvisioningService userProvisioning,
        IOptionsMonitor<AuthOptions> authOptions,
        IOptionsMonitor<StorageOptions> storageOptions,
        ILogger<LocalAuthService> logger)
    {
        _dbFactory = dbFactory;
        _passwordHasher = passwordHasher;
        _userProvisioning = userProvisioning;
        _authOptions = authOptions;
        _storageOptions = storageOptions;
        _logger = logger;
    }

    public async Task<bool> HasAnyUsersAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Users.AsNoTracking().AnyAsync(cancellationToken);
    }

    public async Task<LocalAuthResult> CreateInitialAdminAsync(
        string username,
        string displayName,
        string householdName,
        string password,
        CancellationToken cancellationToken = default,
        string? initialLanguage = null,
        string? initialTimeFormat = null)
    {
        var normalized = NormalizeUsername(username);
        if (string.IsNullOrEmpty(normalized))
        {
            return new LocalAuthResult(false, AuthUiStrings.UsernameRequired);
        }

        if (normalized.Length > 320)
        {
            return new LocalAuthResult(false, AuthUiStrings.UsernameTooLong);
        }

        var localOptions = _authOptions.CurrentValue.Local;
        var minLength = Math.Max(6, localOptions.MinPasswordLength);
        if (string.IsNullOrEmpty(password) || password.Length < minLength)
        {
            return new LocalAuthResult(false, AuthUiStrings.PasswordTooShort(minLength));
        }

        await SetupLock.WaitAsync(cancellationToken);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            await using var tx = await DatabaseTransactionHelper.BeginWriteTransactionAsync(db, cancellationToken);

            if (await db.Users.AsNoTracking().AnyAsync(cancellationToken))
            {
                await tx.RollbackAsync(cancellationToken);
                return new LocalAuthResult(false, AuthUiStrings.SetupAlreadyCompleted);
            }

            var now = DateTimeOffset.UtcNow;
            var userId = Guid.CreateVersion7();
            var cleanDisplay = string.IsNullOrWhiteSpace(displayName)
                ? DeriveDisplayName(username)
                : displayName.Trim();
            if (cleanDisplay.Length > 200)
            {
                cleanDisplay = cleanDisplay[..200];
            }

            var email = normalized.Contains('@', StringComparison.Ordinal) ? normalized : string.Empty;
            var resolvedLanguage = SupportedLanguages.NormalizeOrFallback(
                initialLanguage,
                SupportedLanguages.DefaultLanguage);
            var resolvedTimeFormat = LocaleTimeFormatter.NormalizeTimeFormat(
                initialTimeFormat,
                TimeFormatMode.Default);

            var user = new User
            {
                Id = userId,
                AuthProvider = AuthProviders.Local,
                AuthSubject = userId.ToString("D"),
                Email = email,
                DisplayName = cleanDisplay,
                IsAdmin = true,
                PreferredLanguage = resolvedLanguage,
                CreatedAt = now
            };

            var credential = new LocalCredential
            {
                UserId = userId,
                NormalizedUsername = normalized,
                PasswordHash = string.Empty,
                UpdatedAt = now
            };
            credential.PasswordHash = _passwordHasher.HashPassword(credential, password);

            var cleanHouseholdName = string.IsNullOrWhiteSpace(householdName)
                ? (resolvedLanguage == "en" ? $"{cleanDisplay}'s Household" : $"Haushalt von {cleanDisplay}")
                : householdName.Trim();
            if (cleanHouseholdName.Length > 200)
            {
                cleanHouseholdName = cleanHouseholdName[..200];
            }

            var quotaBytes = _storageOptions.CurrentValue.DefaultQuotaBytes > 0
                ? _storageOptions.CurrentValue.DefaultQuotaBytes
                : StorageOptions.DefaultQuota5GiB;

            var household = new Household
            {
                Name = cleanHouseholdName,
                StorageQuotaBytes = quotaBytes,
                DefaultLanguage = resolvedLanguage,
                TimeFormat = resolvedTimeFormat,
                CreatedAt = now
            };

            var membership = new HouseholdMember
            {
                HouseholdId = household.Id,
                Household = household,
                UserId = user.Id,
                User = user,
                Role = HouseholdRole.Owner,
                JoinedAt = now
            };

            db.Users.Add(user);
            db.LocalCredentials.Add(credential);
            db.Households.Add(household);
            db.HouseholdMembers.Add(membership);
            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);

            _logger.LogInformation(
                "Completed first-run local setup: created admin user {UserId} ({NormalizedUsername}) and household {HouseholdId}",
                user.Id,
                normalized,
                household.Id);

            return new LocalAuthResult(true, User: user, Principal: BuildClaimsPrincipal(user));
        }
        finally
        {
            SetupLock.Release();
        }
    }

    public async Task<LocalAuthResult> AuthenticateAsync(
        string username,
        string password,
        CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeUsername(username);
        if (string.IsNullOrEmpty(normalized) || string.IsNullOrEmpty(password))
        {
            return new LocalAuthResult(false, AuthUiStrings.InvalidCredentials);
        }

        var localOptions = _authOptions.CurrentValue.Local;
        var maxAttempts = Math.Max(1, localOptions.MaxFailedLoginAttempts);
        var lockoutDuration = TimeSpan.FromMinutes(Math.Max(1, localOptions.LockoutMinutes));
        var now = DateTimeOffset.UtcNow;

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var credential = await db.LocalCredentials
            .Include(c => c.User)
            .FirstOrDefaultAsync(c => c.NormalizedUsername == normalized, cancellationToken);

        if (credential is null)
        {
            return new LocalAuthResult(false, AuthUiStrings.InvalidCredentials);
        }

        if (credential.LockoutEnd.HasValue && credential.LockoutEnd.Value > now)
        {
            _logger.LogWarning(
                "Blocked login for locked local account {UserId} until {LockoutEnd}",
                credential.UserId,
                credential.LockoutEnd.Value);
            return new LocalAuthResult(false, AuthUiStrings.AccountLocked, IsLockedOut: true);
        }

        var verification = _passwordHasher.VerifyHashedPassword(credential, credential.PasswordHash, password);
        if (verification == PasswordVerificationResult.Failed)
        {
            credential.FailedLoginAttempts += 1;
            if (credential.FailedLoginAttempts >= maxAttempts)
            {
                credential.LockoutEnd = now.Add(lockoutDuration);
                credential.FailedLoginAttempts = 0;
                credential.UpdatedAt = now;
                await db.SaveChangesAsync(cancellationToken);

                _logger.LogWarning(
                    "Locked local account {UserId} for {LockoutMinutes} minutes after repeated failed logins",
                    credential.UserId,
                    lockoutDuration.TotalMinutes);
                return new LocalAuthResult(false, AuthUiStrings.AccountLocked, IsLockedOut: true);
            }

            credential.UpdatedAt = now;
            await db.SaveChangesAsync(cancellationToken);
            return new LocalAuthResult(false, AuthUiStrings.InvalidCredentials);
        }

        if (verification == PasswordVerificationResult.SuccessRehashNeeded)
        {
            credential.PasswordHash = _passwordHasher.HashPassword(credential, password);
        }

        credential.FailedLoginAttempts = 0;
        credential.LockoutEnd = null;
        credential.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);

        return new LocalAuthResult(
            true,
            User: credential.User,
            Principal: BuildClaimsPrincipal(credential.User));
    }

    public async Task<LocalAuthResult> RegisterAsync(
        string username,
        string displayName,
        string password,
        string? inviteToken = null,
        CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeUsername(username);
        if (string.IsNullOrEmpty(normalized))
        {
            return new LocalAuthResult(false, AuthUiStrings.UsernameRequired);
        }

        if (normalized.Length > 320)
        {
            return new LocalAuthResult(false, AuthUiStrings.UsernameTooLong);
        }

        var localOptions = _authOptions.CurrentValue.Local;
        var minLength = Math.Max(6, localOptions.MinPasswordLength);
        if (string.IsNullOrEmpty(password) || password.Length < minLength)
        {
            return new LocalAuthResult(false, AuthUiStrings.PasswordTooShort(minLength));
        }

        var hasInvite = !string.IsNullOrWhiteSpace(inviteToken);
        if (!localOptions.AllowRegistration && !hasInvite)
        {
            return new LocalAuthResult(false, AuthUiStrings.RegistrationNotAllowed);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var now = DateTimeOffset.UtcNow;
        if (hasInvite)
        {
            var tokenHash = TokenCrypto.Sha256Hex(inviteToken!.Trim());
            var invite = await db.HouseholdInvites
                .AsNoTracking()
                .FirstOrDefaultAsync(i => i.TokenHash == tokenHash, cancellationToken);

            if (invite is null || invite.UsedAt.HasValue || invite.ExpiresAt <= now)
            {
                return new LocalAuthResult(false, AuthUiStrings.InvalidInvite);
            }
        }

        var exists = await db.LocalCredentials
            .AsNoTracking()
            .AnyAsync(c => c.NormalizedUsername == normalized, cancellationToken);
        if (exists)
        {
            return new LocalAuthResult(false, AuthUiStrings.UsernameAlreadyExists);
        }

        var userId = Guid.CreateVersion7();
        var cleanDisplay = string.IsNullOrWhiteSpace(displayName)
            ? DeriveDisplayName(username)
            : displayName.Trim();
        if (cleanDisplay.Length > 200)
        {
            cleanDisplay = cleanDisplay[..200];
        }

        var email = normalized.Contains('@', StringComparison.Ordinal) ? normalized : string.Empty;

        var user = new User
        {
            Id = userId,
            AuthProvider = AuthProviders.Local,
            AuthSubject = userId.ToString("D"),
            Email = email,
            DisplayName = cleanDisplay,
            IsAdmin = false,
            CreatedAt = now
        };

        var credential = new LocalCredential
        {
            UserId = userId,
            NormalizedUsername = normalized,
            PasswordHash = string.Empty,
            UpdatedAt = now
        };
        credential.PasswordHash = _passwordHasher.HashPassword(credential, password);

        db.Users.Add(user);
        db.LocalCredentials.Add(credential);
        await db.SaveChangesAsync(cancellationToken);

        var principal = BuildClaimsPrincipal(user);
        await _userProvisioning.EnsureUserProvisionedAsync(
            principal,
            hasInvite ? inviteToken!.Trim() : null,
            cancellationToken);

        _logger.LogInformation(
            "Registered local user {UserId} ({NormalizedUsername}, viaInvite={ViaInvite})",
            user.Id,
            normalized,
            hasInvite);

        return new LocalAuthResult(true, User: user, Principal: principal);
    }

    public async Task<LocalAuthResult> ChangePasswordAsync(
        Guid userId,
        string currentPassword,
        string newPassword,
        CancellationToken cancellationToken = default)
    {
        var minLength = Math.Max(6, _authOptions.CurrentValue.Local.MinPasswordLength);
        if (string.IsNullOrEmpty(newPassword) || newPassword.Length < minLength)
        {
            return new LocalAuthResult(false, AuthUiStrings.PasswordTooShort(minLength));
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var credential = await db.LocalCredentials
            .Include(c => c.User)
            .FirstOrDefaultAsync(c => c.UserId == userId, cancellationToken);

        if (credential is null)
        {
            return new LocalAuthResult(false, AuthUiStrings.UserNotFound);
        }

        var check = _passwordHasher.VerifyHashedPassword(credential, credential.PasswordHash, currentPassword);
        if (check == PasswordVerificationResult.Failed)
        {
            return new LocalAuthResult(false, AuthUiStrings.CurrentPasswordInvalid);
        }

        credential.PasswordHash = _passwordHasher.HashPassword(credential, newPassword);
        credential.FailedLoginAttempts = 0;
        credential.LockoutEnd = null;
        credential.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Local user {UserId} changed password", userId);
        return new LocalAuthResult(true, User: credential.User);
    }

    public async Task<LocalAuthResult> AdminResetPasswordAsync(
        Guid adminUserId,
        Guid targetUserId,
        string newPassword,
        CancellationToken cancellationToken = default)
    {
        var minLength = Math.Max(6, _authOptions.CurrentValue.Local.MinPasswordLength);
        if (string.IsNullOrEmpty(newPassword) || newPassword.Length < minLength)
        {
            return new LocalAuthResult(false, AuthUiStrings.PasswordTooShort(minLength));
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var actingUser = await db.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == adminUserId, cancellationToken);

        if (actingUser is null)
        {
            return new LocalAuthResult(false, AuthUiStrings.AdminResetForbidden);
        }

        var authorized = actingUser.IsAdmin;
        if (!authorized)
        {
            var ownerHouseholdIds = await db.HouseholdMembers
                .AsNoTracking()
                .Where(m => m.UserId == adminUserId && m.Role == HouseholdRole.Owner)
                .Select(m => m.HouseholdId)
                .ToListAsync(cancellationToken);

            if (ownerHouseholdIds.Count > 0)
            {
                authorized = await db.HouseholdMembers
                    .AsNoTracking()
                    .AnyAsync(
                        m => m.UserId == targetUserId && ownerHouseholdIds.Contains(m.HouseholdId),
                        cancellationToken);
            }
        }

        if (!authorized)
        {
            return new LocalAuthResult(false, AuthUiStrings.AdminResetForbidden);
        }

        var targetCredential = await db.LocalCredentials
            .Include(c => c.User)
            .FirstOrDefaultAsync(c => c.UserId == targetUserId, cancellationToken);

        if (targetCredential is null)
        {
            return new LocalAuthResult(false, AuthUiStrings.UserNotFound);
        }

        targetCredential.PasswordHash = _passwordHasher.HashPassword(targetCredential, newPassword);
        targetCredential.FailedLoginAttempts = 0;
        targetCredential.LockoutEnd = null;
        targetCredential.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Admin/Owner {AdminUserId} reset local password for user {TargetUserId}",
            adminUserId,
            targetUserId);

        return new LocalAuthResult(true, User: targetCredential.User);
    }

    public async Task ApplyEmergencyPasswordResetAsync(CancellationToken cancellationToken = default)
    {
        var localOptions = _authOptions.CurrentValue.Local;
        var normalized = NormalizeUsername(localOptions.EmergencyResetEmail);
        var newPassword = localOptions.EmergencyResetPassword;

        if (string.IsNullOrEmpty(normalized) || string.IsNullOrEmpty(newPassword))
        {
            return;
        }

        var minLength = Math.Max(6, localOptions.MinPasswordLength);
        if (newPassword.Length < minLength)
        {
            _logger.LogError(
                "Emergency password reset skipped: Auth:Local:EmergencyResetPassword is shorter than {MinLength} characters.",
                minLength);
            return;
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var credential = await db.LocalCredentials
            .FirstOrDefaultAsync(c => c.NormalizedUsername == normalized, cancellationToken);

        if (credential is null)
        {
            _logger.LogWarning(
                "Emergency password reset requested for '{Username}', but no matching local credential was found.",
                normalized);
            return;
        }

        credential.PasswordHash = _passwordHasher.HashPassword(credential, newPassword);
        credential.FailedLoginAttempts = 0;
        credential.LockoutEnd = null;
        credential.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);

        _logger.LogWarning(
            "Emergency password reset applied for local user {UserId}. Remove Auth:Local:EmergencyResetEmail and Auth:Local:EmergencyResetPassword immediately!",
            credential.UserId);
    }

    public ClaimsPrincipal BuildClaimsPrincipal(User user)
    {
        var claims = new List<Claim>
        {
            new("sub", user.AuthSubject),
            new(AuthClaimTypes.Provider, user.AuthProvider),
            new("name", user.DisplayName),
            new(ClaimTypes.Name, user.DisplayName)
        };

        if (!string.IsNullOrWhiteSpace(user.Email))
        {
            claims.Add(new Claim("email", user.Email));
            claims.Add(new Claim(ClaimTypes.Email, user.Email));
        }

        if (user.IsAdmin)
        {
            claims.Add(new Claim(AuthClaimTypes.IsAdmin, "true"));
        }

        var identity = new ClaimsIdentity(
            claims,
            CookieAuthenticationDefaults.AuthenticationScheme,
            ClaimTypes.Name,
            ClaimTypes.Role);

        return new ClaimsPrincipal(identity);
    }

    public static string NormalizeUsername(string? username)
        => string.IsNullOrWhiteSpace(username) ? string.Empty : username.Trim().ToLowerInvariant();

    private static string DeriveDisplayName(string rawUsername)
    {
        var trimmed = rawUsername.Trim();
        var atIdx = trimmed.IndexOf('@');
        return atIdx > 0 ? trimmed[..atIdx] : trimmed;
    }
}
