using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Threading;
using JukePI.Pi.Core;
using JukePI.Shared.Dtos;
using JukePI.Shared.Localization;

namespace JukePI.Pi.UI;

/// <summary>
/// Reactive Avalonia translation source for JukePI.Pi.
/// Exposes an INotifyPropertyChanged string indexer ({Binding L[Player.NoCover]})
/// and automatically switches language and time format when ConfigManager updates.
/// </summary>
public sealed class PiTranslationSource : ILocalizer, INotifyPropertyChanged, IDisposable
{
    private readonly JsonLocalizer _localizer;
    private readonly ConfigManager? _configManager;
    private string _timeFormat;

    public static PiTranslationSource Default { get; } = new(SupportedLanguages.LegacyDefaultLanguage, TimeFormatMode.Default);

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? LocaleChanged;

    public PiTranslationSource(ConfigManager configManager)
        : this(
            configManager.GetConfig().Ui.Language,
            configManager.GetConfig().Ui.TimeFormat)
    {
        _configManager = configManager;
        _configManager.ConfigChanged += OnConfigChanged;
    }

    public PiTranslationSource(string? language = null, string? timeFormat = null)
    {
        _localizer = new JsonLocalizer(
            typeof(PiTranslationSource).Assembly,
            SupportedLanguages.NormalizeOrFallback(language, SupportedLanguages.LegacyDefaultLanguage));
        _timeFormat = LocaleTimeFormatter.NormalizeTimeFormat(timeFormat, TimeFormatMode.Default);
    }

    public string Language => _localizer.Language;
    public CultureInfo Culture => _localizer.Culture;
    public string TimeFormat => _timeFormat;
    public bool Is12Hour => TimeFormatMode.Is12Hour(_timeFormat);

    [IndexerName("Item")]
    public string this[string key] => _localizer[key];

    public string Get(string key) => _localizer.Get(key);

    public string Format(string key, params object?[] args) => _localizer.Format(key, args);

    public string Plural(string baseKey, long count, params object?[] extraArgs)
        => _localizer.Plural(baseKey, count, extraArgs);

    public string FormatClock(DateTime dateTime)
        => LocaleTimeFormatter.FormatClock(dateTime, _timeFormat, Culture);

    public string FormatTime(string? hhmm)
        => LocaleTimeFormatter.FormatTime(hhmm, _timeFormat, Culture);

    public string FormatTime(TimeOnly time)
        => LocaleTimeFormatter.FormatTime(time, _timeFormat, Culture);

    public void ApplyConfig(UiConfigDto? uiConfig)
    {
        if (uiConfig is null) return;
        SetLocale(uiConfig.Language, uiConfig.TimeFormat);
    }

    public bool SetLocale(string? language, string? timeFormat = null)
    {
        var normalizedLang = SupportedLanguages.NormalizeOrFallback(language, SupportedLanguages.LegacyDefaultLanguage);
        var langChanged = _localizer.SetLanguage(normalizedLang);

        var nextTimeFormat = timeFormat is null
            ? _timeFormat
            : LocaleTimeFormatter.NormalizeTimeFormat(timeFormat, TimeFormatMode.Default);
        var timeChanged = !string.Equals(_timeFormat, nextTimeFormat, StringComparison.Ordinal);
        _timeFormat = nextTimeFormat;

        if (!langChanged && !timeChanged)
            return false;

        NotifyLocaleChanged(langChanged, timeChanged);
        return true;
    }

    private void OnConfigChanged(DeviceConfigDto updatedConfig)
    {
        ApplyConfig(updatedConfig.Ui);
    }

    private void NotifyLocaleChanged(bool langChanged, bool timeChanged)
    {
        void Raise()
        {
            if (langChanged)
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item"));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Language)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Culture)));
            }

            if (timeChanged)
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TimeFormat)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Is12Hour)));
            }

            LocaleChanged?.Invoke();
        }

        if (Application.Current is not null && !Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Raise);
        }
        else
        {
            Raise();
        }
    }

    public void Dispose()
    {
        if (_configManager is not null)
        {
            _configManager.ConfigChanged -= OnConfigChanged;
        }
    }
}
