using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using JukePI.Shared.Localization;

namespace JukePI.DesktopImporter.Core.Localization;

/// <summary>
/// Reactive WPF/Core translation source backed by embedded JSON catalogs in JukePI.DesktopImporter.Core.
/// Startup priority: saved explicit user choice -> household language from /api/importer/me -> CultureInfo.CurrentUICulture -> "en".
/// </summary>
public sealed class ImporterTranslationSource : ILocalizer, INotifyPropertyChanged
{
    private readonly IImporterPreferencesStore _preferencesStore;
    private readonly JsonLocalizer _localizer;
    private string? _explicitLanguage;
    private string? _explicitTimeFormat;
    private string _timeFormat = TimeFormatMode.Default;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? LanguageChanged;

    public ImporterTranslationSource(
        IImporterPreferencesStore preferencesStore,
        CultureInfo? osCultureOverride = null)
    {
        _preferencesStore = preferencesStore;
        var saved = _preferencesStore.Load();

        _explicitLanguage = !string.IsNullOrWhiteSpace(saved.Language) && SupportedLanguages.IsSupported(saved.Language)
            ? SupportedLanguages.NormalizeOrFallback(saved.Language, SupportedLanguages.DefaultLanguage)
            : null;

        _explicitTimeFormat = !string.IsNullOrWhiteSpace(saved.TimeFormat)
            ? TimeFormatMode.Normalize(saved.TimeFormat)
            : null;

        var initialLanguage = ResolveInitialLanguage(_explicitLanguage, osCultureOverride ?? CultureInfo.CurrentUICulture);
        _timeFormat = _explicitTimeFormat ?? TimeFormatMode.Default;
        _localizer = new JsonLocalizer(typeof(ImporterTranslationSource).Assembly, initialLanguage);
    }

    public static string ResolveInitialLanguage(string? explicitLanguage, CultureInfo? uiCulture)
    {
        if (!string.IsNullOrWhiteSpace(explicitLanguage) && SupportedLanguages.IsSupported(explicitLanguage))
        {
            return SupportedLanguages.NormalizeOrFallback(explicitLanguage, SupportedLanguages.DefaultLanguage);
        }

        if (uiCulture is not null && !string.IsNullOrWhiteSpace(uiCulture.Name))
        {
            return SupportedLanguages.NormalizeOrFallback(uiCulture.Name, SupportedLanguages.DefaultLanguage);
        }

        return SupportedLanguages.DefaultLanguage;
    }

    public string Language => _localizer.Language;
    public CultureInfo Culture => _localizer.Culture;
    public string TimeFormat => _timeFormat;
    public bool IsGerman => string.Equals(Language, "de", StringComparison.OrdinalIgnoreCase);
    public bool IsEnglish => string.Equals(Language, "en", StringComparison.OrdinalIgnoreCase);
    public bool HasExplicitLanguageChoice => _explicitLanguage is not null;

    [IndexerName("Item")]
    public string this[string key] => _localizer[key];

    public string Get(string key) => _localizer.Get(key);

    public string Format(string key, params object?[] args) => _localizer.Format(key, args);

    public string Plural(string baseKey, long count, params object?[] extraArgs)
        => _localizer.Plural(baseKey, count, extraArgs);

    public bool SetLanguage(string? languageCode) => SetExplicitLanguage(languageCode);

    /// <summary>
    /// Persists an explicit user language choice and raises live PropertyChanged notifications for all WPF bindings.
    /// </summary>
    public bool SetExplicitLanguage(string? languageCode)
    {
        var normalized = SupportedLanguages.NormalizeOrFallback(languageCode, SupportedLanguages.DefaultLanguage);
        _explicitLanguage = normalized;
        _preferencesStore.Save(new ImporterUiPreferences
        {
            Language = _explicitLanguage,
            TimeFormat = _explicitTimeFormat
        });

        var changed = _localizer.SetLanguage(normalized);
        if (changed)
        {
            NotifyLocaleChanged();
        }
        return changed;
    }

    /// <summary>
    /// Applies household locale from /api/importer/me unless the user has saved an explicit local override.
    /// </summary>
    public void ApplyHouseholdLocale(string? householdLanguage, string? householdTimeFormat)
    {
        var anyChanged = false;

        if (_explicitLanguage is null &&
            !string.IsNullOrWhiteSpace(householdLanguage) &&
            SupportedLanguages.IsSupported(householdLanguage))
        {
            if (_localizer.SetLanguage(householdLanguage))
            {
                anyChanged = true;
            }
        }

        if (_explicitTimeFormat is null && !string.IsNullOrWhiteSpace(householdTimeFormat))
        {
            var normalizedTf = TimeFormatMode.Normalize(householdTimeFormat);
            if (!string.Equals(_timeFormat, normalizedTf, StringComparison.Ordinal))
            {
                _timeFormat = normalizedTf;
                anyChanged = true;
            }
        }

        if (anyChanged)
        {
            NotifyLocaleChanged();
        }
    }

    private void NotifyLocaleChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Language)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Culture)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TimeFormat)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsGerman)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsEnglish)));
        LanguageChanged?.Invoke();
    }
}
