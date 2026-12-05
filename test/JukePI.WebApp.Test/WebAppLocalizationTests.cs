using JukePI.Shared.Dtos;
using JukePI.Shared.Localization;
using JukePI.WebApp.Auth;
using JukePI.WebApp.Data.Entities;
using JukePI.WebApp.Localization;
using JukePI.WebApp.Media;
using JukePI.WebApp.Options;
using JukePI.WebApp.Realtime;
using JukePI.WebApp.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace JukePI.WebApp.Test;

public sealed class WebAppLocalizationTests
{
    [Fact]
    public void WebAppLocaleCatalogs_HaveCompleteParityBetweenEnAndDe()
    {
        var errors = LocaleCatalogValidator.ValidateAssemblyCatalogs(typeof(WebAppLocalizer).Assembly);
        Assert.Empty(errors);
    }

    [Fact]
    public void MudLocalizer_TranslatesCatalogKeysForActiveLanguage()
    {
        var de = new WebAppLocalizer("de");
        var mudDe = new JukePiMudLocalizer(de);
        Assert.Equal("Abbrechen", mudDe["MudDataGrid_Cancel"].Value);
        Assert.False(mudDe["MudDataGrid_Cancel"].ResourceNotFound);

        var en = new WebAppLocalizer("en");
        var mudEn = new JukePiMudLocalizer(en);
        Assert.Equal("Cancel", mudEn["MudDataGrid_Cancel"].Value);
        Assert.True(mudEn["NonExistent_Mud_Key"].ResourceNotFound);
    }

    [Fact]
    public void LanguageCascade_RespectsUserHouseholdCookieAcceptLanguageAndDefault()
    {
        var httpWithCookie = new DefaultHttpContext();
        httpWithCookie.Request.Headers.Cookie = $"{WebAppLocaleConstants.LanguageCookieName}=de";
        httpWithCookie.Request.Headers.AcceptLanguage = "en-US,en;q=0.9";

        var httpWithAcceptEn = new DefaultHttpContext();
        httpWithAcceptEn.Request.Headers.AcceptLanguage = "en-GB,en;q=0.9,de;q=0.8";

        var httpEmpty = new DefaultHttpContext();

        // User preference wins over everything
        Assert.Equal("en", HouseholdContext.ResolveEffectiveLanguage("en", "de", httpWithCookie));
        // Household default wins when user has no override
        Assert.Equal("de", HouseholdContext.ResolveEffectiveLanguage(null, "de", httpWithAcceptEn));
        // Cookie wins over Accept-Language when unauthenticated / no DB values
        Assert.Equal("de", HouseholdContext.ResolveEffectiveLanguage(null, null, httpWithCookie));
        // Accept-Language wins when no cookie
        Assert.Equal("en", HouseholdContext.ResolveEffectiveLanguage(null, null, httpWithAcceptEn));
        // Technical fallback is "en"
        Assert.Equal("en", HouseholdContext.ResolveEffectiveLanguage(null, null, httpEmpty));

        // Time format cascade
        Assert.Equal("12h", HouseholdContext.ResolveEffectiveTimeFormat("12h", "24h"));
        Assert.Equal("12h", HouseholdContext.ResolveEffectiveTimeFormat(null, "12h"));
        Assert.Equal("24h", HouseholdContext.ResolveEffectiveTimeFormat(null, null));
    }

    [Fact]
    public async Task SqliteMigration_PersistsHouseholdAndUserLocaleColumnsWithLegacyDefaults()
    {
        using var fixture = new SqliteDbFixture();
        await using var db = fixture.CreateContext();

        var hh = new Household { Name = "Default HH" };
        var user = new User { AuthSubject = "sub-locale-1", Email = "u@test.de", DisplayName = "Tester" };
        db.AddRange(hh, user);
        await db.SaveChangesAsync();

        await using var verifyDb = fixture.CreateContext();
        var loadedHh = await verifyDb.Households.SingleAsync(h => h.Id == hh.Id);
        var loadedUser = await verifyDb.Users.SingleAsync(u => u.Id == user.Id);

        Assert.Equal("de", loadedHh.DefaultLanguage);
        Assert.Equal("24h", loadedHh.TimeFormat);
        Assert.Null(loadedUser.PreferredLanguage);
        Assert.Null(loadedUser.PreferredTimeFormat);
    }

    [Fact]
    public async Task PairingAndProvisioning_SeedDeviceDesiredConfigFromHouseholdLocale()
    {
        using var fixture = new SqliteDbFixture();
        Guid householdId;
        Guid userId;

        await using (var db = fixture.CreateContext())
        {
            var hh = new Household
            {
                Name = "English Family",
                DefaultLanguage = "en",
                TimeFormat = "12h"
            };
            var user = new User
            {
                AuthSubject = "sub-en-family",
                Email = "en@family.test",
                DisplayName = "Parent"
            };
            db.AddRange(hh, user);
            db.HouseholdMembers.Add(new HouseholdMember
            {
                Household = hh,
                User = user,
                Role = HouseholdRole.Owner
            });
            await db.SaveChangesAsync();
            householdId = hh.Id;
            userId = user.Id;
        }

        var eventBus = new DeviceEventBus(NullLogger<DeviceEventBus>.Instance);
        var connMgr = new DeviceConnectionManager(NullLogger<DeviceConnectionManager>.Instance);
        var dp = DataProtectionProvider.Create("JukePI.Test");

        // 1) Code Pairing seeds DesiredConfigJson
        var pairingSvc = new PairingService(
            fixture,
            dp,
            Microsoft.Extensions.Options.Options.Create(new CloudOptions { PublicBaseUrl = "https://jukepi.test" }),
            connMgr,
            eventBus,
            NullLogger<PairingService>.Instance);

        var init = await pairingSvc.InitPairingAsync("hw-pair-en", "3.8.0");
        var approved = await pairingSvc.ApprovePairingAsync(init.RawCode, "Kids Room", householdId, userId);
        Assert.True(approved.Succeeded);
        Assert.NotNull(approved.Device);

        var pairedCfg = DeviceConfigDto.ParseOrDefault(approved.Device!.DesiredConfigJson);
        Assert.Equal("en", pairedCfg.Ui.Language);
        Assert.Equal("12h", pairedCfg.Ui.TimeFormat);
        Assert.Equal("Kids Room", pairedCfg.DeviceName);

        // 2) 1-Command Provisioning seeds DesiredConfigJson
        var provSvc = new ProvisioningService(
            fixture,
            Microsoft.Extensions.Options.Options.Create(new SetupOptions()),
            Microsoft.Extensions.Options.Options.Create(new CloudOptions { PublicBaseUrl = "https://jukepi.test" }),
            eventBus,
            NullLogger<ProvisioningService>.Instance);

        var tokenRes = await provSvc.CreateTokenAsync(householdId, userId, "Playroom", autoReboot: true);
        Assert.True(tokenRes.Succeeded);
        var claimRes = await provSvc.ClaimTokenAsync(tokenRes.RawToken!, "hw-prov-en", "3.8.0");
        Assert.True(claimRes.Succeeded);

        await using (var db = fixture.CreateContext())
        {
            var provDevice = await db.Devices.SingleAsync(d => d.Id == claimRes.DeviceId!.Value);
            var provCfg = DeviceConfigDto.ParseOrDefault(provDevice.DesiredConfigJson);
            Assert.Equal("en", provCfg.Ui.Language);
            Assert.Equal("12h", provCfg.Ui.TimeFormat);
            Assert.Equal("Playroom", provCfg.DeviceName);
        }
    }

    [Fact]
    public void RadioBrowserProvider_IncludesBothGermanAndEnglishCuratedKidsPresets()
    {
        var provider = new RadioBrowserProvider(
            new DummyHttpClientFactory(),
            NullLogger<RadioBrowserProvider>.Instance);

        var presets = provider.GetCuratedKidsPresets();
        Assert.Contains(presets, p => p.Language == "de");
        Assert.Contains(presets, p => p.Language == "en");
    }

    private sealed class DummyHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
