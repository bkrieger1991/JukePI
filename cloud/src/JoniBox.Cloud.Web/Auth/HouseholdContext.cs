using System.Security.Claims;
using JoniBox.Cloud.Web.Data;
using JoniBox.Cloud.Web.Data.Entities;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;

namespace JoniBox.Cloud.Web.Auth;

public sealed record HouseholdSummary(
    Guid HouseholdId,
    string Name,
    HouseholdRole Role,
    long StorageQuotaBytes);

public sealed record HouseholdScope(
    Guid UserId,
    Guid HouseholdId,
    string HouseholdName,
    HouseholdRole Role,
    string DisplayName,
    string Email);

public interface IHouseholdContext
{
    event Action? StateChanged;

    bool IsInitialized { get; }
    bool IsAuthenticated { get; }
    Guid? UserId { get; }
    Guid? HouseholdId { get; }
    string HouseholdName { get; }
    HouseholdRole? Role { get; }
    string DisplayName { get; }
    string Email { get; }
    Guid? SelectedDeviceId { get; }
    IReadOnlyList<HouseholdSummary> AvailableHouseholds { get; }

    Task<HouseholdScope?> ResolveAsync(CancellationToken cancellationToken = default);
    Task<HouseholdScope> RequireHouseholdAsync(CancellationToken cancellationToken = default);
    Task<bool> SwitchHouseholdAsync(Guid householdId, CancellationToken cancellationToken = default);
    void SelectDevice(Guid? deviceId);
    void NotifyStateChanged();

    Task<Device?> FindOwnedDeviceAsync(Guid deviceId, CancellationToken cancellationToken = default);
    Task<Album?> FindOwnedAlbumAsync(Guid albumId, CancellationToken cancellationToken = default);
    Task<Alarm?> FindOwnedAlarmAsync(Guid alarmId, CancellationToken cancellationToken = default);
    Task<CompanionToken?> FindOwnedCompanionTokenAsync(Guid tokenId, CancellationToken cancellationToken = default);
    Task<UploadSession?> FindOwnedUploadSessionAsync(Guid sessionId, CancellationToken cancellationToken = default);
}

public sealed class HouseholdContext : IHouseholdContext
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IUserProvisioningService _provisioningService;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly AuthenticationStateProvider? _authenticationStateProvider;
    private readonly SemaphoreSlim _resolveLock = new(1, 1);

    private HouseholdScope? _currentScope;
    private List<HouseholdSummary> _availableHouseholds = new();
    private Guid? _selectedDeviceId;

    public HouseholdContext(
        IDbContextFactory<AppDbContext> dbFactory,
        IUserProvisioningService provisioningService,
        IHttpContextAccessor httpContextAccessor,
        AuthenticationStateProvider? authenticationStateProvider = null)
    {
        _dbFactory = dbFactory;
        _provisioningService = provisioningService;
        _httpContextAccessor = httpContextAccessor;
        _authenticationStateProvider = authenticationStateProvider;
    }

    public event Action? StateChanged;

    public bool IsInitialized { get; private set; }
    public bool IsAuthenticated => _currentScope is not null;
    public Guid? UserId => _currentScope?.UserId;
    public Guid? HouseholdId => _currentScope?.HouseholdId;
    public string HouseholdName => _currentScope?.HouseholdName ?? string.Empty;
    public HouseholdRole? Role => _currentScope?.Role;
    public string DisplayName => _currentScope?.DisplayName ?? string.Empty;
    public string Email => _currentScope?.Email ?? string.Empty;
    public Guid? SelectedDeviceId => _selectedDeviceId;
    public IReadOnlyList<HouseholdSummary> AvailableHouseholds => _availableHouseholds;

    public async Task<HouseholdScope?> ResolveAsync(CancellationToken cancellationToken = default)
    {
        if (IsInitialized && _currentScope is not null)
        {
            return _currentScope;
        }

        await _resolveLock.WaitAsync(cancellationToken);
        try
        {
            if (IsInitialized && _currentScope is not null)
            {
                return _currentScope;
            }

            var principal = await GetCurrentPrincipalAsync();
            if (principal?.Identity?.IsAuthenticated != true)
            {
                IsInitialized = true;
                _currentScope = null;
                _availableHouseholds = new();
                return null;
            }

            var provisioned = await _provisioningService.EnsureUserProvisionedAsync(
                principal,
                pendingInviteToken: null,
                cancellationToken);

            await LoadHouseholdsForUserAsync(provisioned.User, provisioned.ActiveHousehold.Id, cancellationToken);
            IsInitialized = true;
            return _currentScope;
        }
        finally
        {
            _resolveLock.Release();
        }
    }

    public async Task<HouseholdScope> RequireHouseholdAsync(CancellationToken cancellationToken = default)
    {
        var scope = await ResolveAsync(cancellationToken);
        if (scope is null)
        {
            throw new UnauthorizedAccessException("User must be authenticated to access household resources.");
        }

        return scope;
    }

    public async Task<bool> SwitchHouseholdAsync(Guid householdId, CancellationToken cancellationToken = default)
    {
        var scope = await RequireHouseholdAsync(cancellationToken);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var membership = await db.HouseholdMembers
            .AsNoTracking()
            .Include(m => m.Household)
            .Include(m => m.User)
            .FirstOrDefaultAsync(
                m => m.UserId == scope.UserId && m.HouseholdId == householdId,
                cancellationToken);

        if (membership is null)
        {
            return false;
        }

        await LoadHouseholdsForUserAsync(membership.User, householdId, cancellationToken);
        _selectedDeviceId = null;
        NotifyStateChanged();
        return true;
    }

    public void SelectDevice(Guid? deviceId)
    {
        if (_selectedDeviceId != deviceId)
        {
            _selectedDeviceId = deviceId;
            NotifyStateChanged();
        }
    }

    public void NotifyStateChanged() => StateChanged?.Invoke();

    public async Task<Device?> FindOwnedDeviceAsync(Guid deviceId, CancellationToken cancellationToken = default)
    {
        var scope = await RequireHouseholdAsync(cancellationToken);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Devices
            .AsNoTracking()
            .FirstOrDefaultAsync(
                d => d.Id == deviceId && d.HouseholdId == scope.HouseholdId,
                cancellationToken);
    }

    public async Task<Album?> FindOwnedAlbumAsync(Guid albumId, CancellationToken cancellationToken = default)
    {
        var scope = await RequireHouseholdAsync(cancellationToken);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Albums
            .AsNoTracking()
            .FirstOrDefaultAsync(
                a => a.Id == albumId && a.HouseholdId == scope.HouseholdId,
                cancellationToken);
    }

    public async Task<Alarm?> FindOwnedAlarmAsync(Guid alarmId, CancellationToken cancellationToken = default)
    {
        var scope = await RequireHouseholdAsync(cancellationToken);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Alarms
            .AsNoTracking()
            .Include(a => a.Device)
            .FirstOrDefaultAsync(
                a => a.Id == alarmId && a.Device.HouseholdId == scope.HouseholdId,
                cancellationToken);
    }

    public async Task<CompanionToken?> FindOwnedCompanionTokenAsync(Guid tokenId, CancellationToken cancellationToken = default)
    {
        var scope = await RequireHouseholdAsync(cancellationToken);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.CompanionTokens
            .AsNoTracking()
            .FirstOrDefaultAsync(
                t => t.Id == tokenId && t.HouseholdId == scope.HouseholdId,
                cancellationToken);
    }

    public async Task<UploadSession?> FindOwnedUploadSessionAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        var scope = await RequireHouseholdAsync(cancellationToken);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.UploadSessions
            .AsNoTracking()
            .FirstOrDefaultAsync(
                u => u.Id == sessionId && u.HouseholdId == scope.HouseholdId,
                cancellationToken);
    }

    private async Task LoadHouseholdsForUserAsync(User user, Guid preferredHouseholdId, CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var rawMemberships = await db.HouseholdMembers
            .AsNoTracking()
            .Include(m => m.Household)
            .Where(m => m.UserId == user.Id)
            .ToListAsync(cancellationToken);

        var memberships = rawMemberships
            .OrderByDescending(m => m.Role == HouseholdRole.Owner)
            .ThenBy(m => m.JoinedAt)
            .ToList();

        _availableHouseholds = memberships
            .Select(m => new HouseholdSummary(
                m.HouseholdId,
                m.Household.Name,
                m.Role,
                m.Household.StorageQuotaBytes))
            .ToList();

        var selected = memberships.FirstOrDefault(m => m.HouseholdId == preferredHouseholdId)
            ?? memberships.FirstOrDefault();

        if (selected is not null)
        {
            _currentScope = new HouseholdScope(
                user.Id,
                selected.HouseholdId,
                selected.Household.Name,
                selected.Role,
                user.DisplayName,
                user.Email);
        }
        else
        {
            _currentScope = null;
        }
    }

    private async Task<ClaimsPrincipal?> GetCurrentPrincipalAsync()
    {
        if (_authenticationStateProvider is not null)
        {
            try
            {
                var authState = await _authenticationStateProvider.GetAuthenticationStateAsync();
                if (authState.User.Identity?.IsAuthenticated == true)
                {
                    return authState.User;
                }
            }
            catch (InvalidOperationException)
            {
                // Outside a Blazor circuit (e.g., Minimal API request): fall back to HttpContextAccessor.
            }
        }

        return _httpContextAccessor.HttpContext?.User;
    }
}
