using System.Globalization;
using JukePI.Shared.Localization;

namespace JukePI.WebApp.Localization;

/// <summary>
/// Scoped localizer for JukePI.WebApp (HTTP requests and Blazor Server circuits).
/// Initialized from jukepi_lang cookie -> Accept-Language -> "en", then upgraded
/// by HouseholdContext once an authenticated user/household is resolved.
/// </summary>
public sealed class WebAppLocalizer : ILocalizer
{
    private readonly JsonLocalizer _inner;

    public event Action? LanguageChanged;

    public WebAppLocalizer(IHttpContextAccessor? httpContextAccessor = null)
    {
        var initialLang = ResolveFromHttpContext(httpContextAccessor?.HttpContext);
        _inner = new JsonLocalizer(typeof(WebAppLocalizer).Assembly, initialLang);
        SyncCurrentCulture();
    }

    public WebAppLocalizer(string initialLanguage)
    {
        _inner = new JsonLocalizer(
            typeof(WebAppLocalizer).Assembly,
            SupportedLanguages.NormalizeOrFallback(initialLanguage, SupportedLanguages.DefaultLanguage));
        SyncCurrentCulture();
    }

    public string Language => _inner.Language;
    public CultureInfo Culture => _inner.Culture;
    public string this[string key] => _inner[key];

    public string Get(string key) => _inner.Get(key);

    public string Format(string key, params object?[] args) => _inner.Format(key, args);

    public string Plural(string baseKey, long count, params object?[] extraArgs)
        => _inner.Plural(baseKey, count, extraArgs);

    public bool SetLanguage(string? languageCode)
    {
        var normalized = SupportedLanguages.NormalizeOrFallback(languageCode, SupportedLanguages.DefaultLanguage);
        var changed = _inner.SetLanguage(normalized);
        SyncCurrentCulture();
        if (changed)
        {
            LanguageChanged?.Invoke();
        }
        return changed;
    }

    public void SyncCurrentCulture()
    {
        var culture = _inner.Culture;
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
    }

    public static string ResolveFromHttpContext(HttpContext? httpContext, string fallback = SupportedLanguages.DefaultLanguage)
    {
        if (httpContext is null)
            return SupportedLanguages.NormalizeOrFallback(null, fallback);

        if (httpContext.Request.Cookies.TryGetValue(WebAppLocaleConstants.LanguageCookieName, out var cookieLang) &&
            !string.IsNullOrWhiteSpace(cookieLang) &&
            SupportedLanguages.IsSupported(cookieLang))
        {
            return SupportedLanguages.NormalizeOrFallback(cookieLang, fallback);
        }

        var acceptLanguage = httpContext.Request.Headers.AcceptLanguage.ToString();
        if (!string.IsNullOrWhiteSpace(acceptLanguage))
        {
            return SupportedLanguages.ResolveFromAcceptLanguage(acceptLanguage, fallback);
        }

        return SupportedLanguages.NormalizeOrFallback(null, fallback);
    }
}
