using System.Security.Claims;
using JoniBox.Cloud.Web.Auth;
using JoniBox.Cloud.Web.Data.Entities;
using JoniBox.Cloud.Web.Options;
using JoniBox.Cloud.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace JoniBox.Cloud.Tests;

public sealed class UserProvisioningAndInviteTests
{
    private static ClaimsPrincipal CreatePrincipal(string sub, string email, string name)
    {
        var identity = new ClaimsIdentity(
        [
            new Claim("sub", sub),
            new Claim(ClaimTypes.Email, email),
            new Claim("name", name)
        ], authenticationType: "TestAuth");
        return new ClaimsPrincipal(identity);
    }

    [Fact]
    public async Task FirstLogin_CreatesUserAndDefault5GiBHouseholdAsOwner()
    {
        using var fixture = new SqliteDbFixture();
        await using var db = fixture.CreateContext();

        var service = new UserProvisioningService(
            fixture,
            Microsoft.Extensions.Options.Options.Create(new StorageOptions()),
            NullLogger<UserProvisioningService>.Instance);

        var principal = CreatePrincipal("kc-user-mama-1", "mama@example.com", "Mama");
        var result = await service.EnsureUserProvisionedAsync(principal);

        Assert.True(result.IsNewUser);
        Assert.False(result.JoinedViaInvite);
        Assert.Equal(HouseholdRole.Owner, result.Role);
        Assert.Equal(StorageOptions.DefaultQuota5GiB, result.ActiveHousehold.StorageQuotaBytes);
        Assert.Equal("kc-user-mama-1", result.User.OidcSub);

        // Repeat login should reuse the existing user and household.
        var repeat = await service.EnsureUserProvisionedAsync(CreatePrincipal("kc-user-mama-1", "mama@example.com", "Mama Neu"));
        Assert.False(repeat.IsNewUser);
        Assert.Equal(result.User.Id, repeat.User.Id);
        Assert.Equal(result.ActiveHousehold.Id, repeat.ActiveHousehold.Id);
        Assert.Equal("Mama Neu", repeat.User.DisplayName);
        Assert.Equal(1, await db.Households.CountAsync());
    }

    [Fact]
    public async Task FirstLogin_UsesKeycloakPreferredUsernameWhenNameClaimAbsent()
    {
        using var fixture = new SqliteDbFixture();
        await using var db = fixture.CreateContext();

        var service = new UserProvisioningService(
            fixture,
            Microsoft.Extensions.Options.Options.Create(new StorageOptions()),
            NullLogger<UserProvisioningService>.Instance);

        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("sub", "f81d4fae-7dec-11d0-a765-00a0c91e6bf6"),
            new Claim("preferred_username", "papa_kc"),
            new Claim("email", "papa@example.com")
        ], "OpenIdConnect"));

        var result = await service.EnsureUserProvisionedAsync(principal);
        Assert.Equal("papa_kc", result.User.DisplayName);
        Assert.Equal("papa@example.com", result.User.Email);
        Assert.Equal("f81d4fae-7dec-11d0-a765-00a0c91e6bf6", result.User.OidcSub);
    }

    [Fact]
    public async Task OwnerInvite_AllowsSecondParentToJoinViaFirstLoginWithoutExtraHousehold()
    {
        using var fixture = new SqliteDbFixture();
        await using var db = fixture.CreateContext();

        var provisioning = new UserProvisioningService(
            fixture,
            Microsoft.Extensions.Options.Options.Create(new StorageOptions()),
            NullLogger<UserProvisioningService>.Instance);

        var invites = new HouseholdInviteService(
            fixture,
            Microsoft.Extensions.Options.Options.Create(new CloudOptions { PublicBaseUrl = "https://jonibox.test" }),
            NullLogger<HouseholdInviteService>.Instance);

        var owner = await provisioning.EnsureUserProvisionedAsync(
            CreatePrincipal("kc|mama", "mama@example.com", "Mama"));

        var created = await invites.CreateInviteAsync(owner.ActiveHousehold.Id, owner.User.Id);
        Assert.StartsWith("https://jonibox.test/invite/", created.InviteUrl);

        var validation = await invites.ValidateInviteAsync(created.RawToken);
        Assert.Equal(InviteValidationStatus.Valid, validation.Status);
        Assert.Equal(owner.ActiveHousehold.Id, validation.HouseholdId);

        // Second parent logs in with pending invite token: joins existing household as Member.
        var partner = await provisioning.EnsureUserProvisionedAsync(
            CreatePrincipal("kc|papa", "papa@example.com", "Papa"),
            pendingInviteToken: created.RawToken);

        Assert.True(partner.IsNewUser);
        Assert.True(partner.JoinedViaInvite);
        Assert.Equal(HouseholdRole.Member, partner.Role);
        Assert.Equal(owner.ActiveHousehold.Id, partner.ActiveHousehold.Id);
        Assert.Equal(1, await db.Households.CountAsync());

        // Single-use invite is now marked as already used.
        var afterValidation = await invites.ValidateInviteAsync(created.RawToken);
        Assert.Equal(InviteValidationStatus.AlreadyUsed, afterValidation.Status);

        // Member cannot create new invites.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => invites.CreateInviteAsync(owner.ActiveHousehold.Id, partner.User.Id));
    }

    [Fact]
    public async Task ExistingUser_CanRedeemInviteOnce_AndExpiredOrRevokedInvitesAreRejected()
    {
        using var fixture = new SqliteDbFixture();
        await using var db = fixture.CreateContext();

        var provisioning = new UserProvisioningService(
            fixture,
            Microsoft.Extensions.Options.Options.Create(new StorageOptions()),
            NullLogger<UserProvisioningService>.Instance);

        var invites = new HouseholdInviteService(
            fixture,
            Microsoft.Extensions.Options.Options.Create(new CloudOptions { PublicBaseUrl = "https://jonibox.test" }),
            NullLogger<HouseholdInviteService>.Instance);

        var owner = await provisioning.EnsureUserProvisionedAsync(
            CreatePrincipal("kc|owner", "owner@example.com", "Owner"));
        var existingUser = await provisioning.EnsureUserProvisionedAsync(
            CreatePrincipal("kc|guest", "guest@example.com", "Guest"));
        var thirdUser = await provisioning.EnsureUserProvisionedAsync(
            CreatePrincipal("kc|third", "third@example.com", "Third"));

        var validInvite = await invites.CreateInviteAsync(owner.ActiveHousehold.Id, owner.User.Id);
        var redeemed = await invites.RedeemInviteAsync(validInvite.RawToken, existingUser.User.Id);
        Assert.True(redeemed.Succeeded);
        Assert.Equal(owner.ActiveHousehold.Id, redeemed.HouseholdId);

        // Second redemption by a third user fails.
        var replay = await invites.RedeemInviteAsync(validInvite.RawToken, thirdUser.User.Id);
        Assert.False(replay.Succeeded);
        Assert.Contains("bereits verwendet", replay.Message);

        // Expired invite fails validation and redemption.
        var expiredToken = TokenCrypto.GenerateSecureToken();
        db.HouseholdInvites.Add(new HouseholdInvite
        {
            HouseholdId = owner.ActiveHousehold.Id,
            TokenHash = TokenCrypto.Sha256Hex(expiredToken),
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        });
        await db.SaveChangesAsync();

        Assert.Equal(InviteValidationStatus.Expired, (await invites.ValidateInviteAsync(expiredToken)).Status);
        var expiredRedeem = await invites.RedeemInviteAsync(expiredToken, thirdUser.User.Id);
        Assert.False(expiredRedeem.Succeeded);
        Assert.Contains("abgelaufen", expiredRedeem.Message);

        // Revoked invite becomes NotFound.
        var revocable = await invites.CreateInviteAsync(owner.ActiveHousehold.Id, owner.User.Id);
        Assert.True(await invites.RevokeInviteAsync(owner.ActiveHousehold.Id, revocable.InviteId, owner.User.Id));
        Assert.Equal(InviteValidationStatus.NotFound, (await invites.ValidateInviteAsync(revocable.RawToken)).Status);
    }
}
