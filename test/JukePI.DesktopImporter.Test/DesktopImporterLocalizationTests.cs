using System.Globalization;
using JukePI.DesktopImporter.Core.Localization;
using JukePI.Shared.Localization;

namespace JukePI.DesktopImporter.Test;

public sealed class DesktopImporterLocalizationTests
{
    [Fact]
    public void DesktopImporterCatalogs_HaveCompleteParityBetweenEnAndDe()
    {
        var errors = LocaleCatalogValidator.ValidateAssemblyCatalogs(typeof(ImporterTranslationSource).Assembly);
        Assert.Empty(errors);
    }

    [Fact]
    public void ImporterTranslationSource_RespectsStartupPriority_ExplicitOverOsOverFallback()
    {
        var store = new InMemoryPreferencesStore(new ImporterUiPreferences { Language = "de" });
        var source = new ImporterTranslationSource(store, osCultureOverride: new CultureInfo("en-US"));

        Assert.Equal("de", source.Language);
        Assert.True(source.IsGerman);
        Assert.False(source.IsEnglish);
        Assert.True(source.HasExplicitLanguageChoice);

        var osStore = new InMemoryPreferencesStore(new ImporterUiPreferences());
        var osGerman = new ImporterTranslationSource(osStore, osCultureOverride: new CultureInfo("de-AT"));
        Assert.Equal("de", osGerman.Language);
        Assert.False(osGerman.HasExplicitLanguageChoice);

        var osFallback = new ImporterTranslationSource(osStore, osCultureOverride: new CultureInfo("fr-FR"));
        Assert.Equal("en", osFallback.Language);
        Assert.True(osFallback.IsEnglish);
    }

    [Fact]
    public void ImporterTranslationSource_SetExplicitLanguage_PersistsAndRaisesPropertyChangedForItemIndexer()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"jukepi-imp-prefs-{Guid.NewGuid():N}.json");
        try
        {
            var store = new ImporterPreferencesStore(tempPath);
            var source = new ImporterTranslationSource(store, osCultureOverride: new CultureInfo("de-DE"));
            Assert.Equal("de", source.Language);
            Assert.Equal("ARD Audiothek", source["Discovery.SourceArd"]);

            var raisedProps = new List<string?>();
            var langChangedCount = 0;
            source.PropertyChanged += (_, e) => raisedProps.Add(e.PropertyName);
            source.LanguageChanged += () => langChangedCount++;

            var changed = source.SetExplicitLanguage("en");
            Assert.True(changed);
            Assert.Equal("en", source.Language);
            Assert.Equal("ARD Audiothek (DE)", source["Discovery.SourceArd"]);
            Assert.Contains("Item[]", raisedProps);
            Assert.Contains(nameof(ImporterTranslationSource.Language), raisedProps);
            Assert.Equal(1, langChangedCount);

            // Reloading from disk must preserve explicit user choice over OS culture
            var reloaded = new ImporterTranslationSource(new ImporterPreferencesStore(tempPath), osCultureOverride: new CultureInfo("de-DE"));
            Assert.Equal("en", reloaded.Language);
            Assert.True(reloaded.HasExplicitLanguageChoice);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void ImporterTranslationSource_ApplyHouseholdLocale_AppliesOnlyWhenNoExplicitOverride()
    {
        var store = new InMemoryPreferencesStore(new ImporterUiPreferences());
        var source = new ImporterTranslationSource(store, osCultureOverride: new CultureInfo("en-US"));
        Assert.Equal("en", source.Language);
        Assert.Equal("24h", source.TimeFormat);

        // No explicit choice -> household locale takes effect
        source.ApplyHouseholdLocale("de", "12h");
        Assert.Equal("de", source.Language);
        Assert.Equal("12h", source.TimeFormat);

        // Explicit user choice -> subsequent household updates must NOT overwrite language
        source.SetExplicitLanguage("en");
        source.ApplyHouseholdLocale("de", "24h");
        Assert.Equal("en", source.Language);
        Assert.Equal("24h", source.TimeFormat);
    }

    private sealed class InMemoryPreferencesStore : IImporterPreferencesStore
    {
        private ImporterUiPreferences _current;

        public InMemoryPreferencesStore(ImporterUiPreferences initial) => _current = initial;

        public ImporterUiPreferences Load() => _current;

        public void Save(ImporterUiPreferences preferences) => _current = preferences;
    }
}
