using System.Text.Json;
using JukePI.Shared.Json;

namespace JukePI.DesktopImporter.Core.Localization;

public sealed class ImporterUiPreferences
{
    /// <summary>
    /// Explicit user-selected UI language ("de", "en"), or null to follow household/OS.
    /// </summary>
    public string? Language { get; set; }

    /// <summary>
    /// Explicit user-selected time format ("24h", "12h"), or null to follow household/default.
    /// </summary>
    public string? TimeFormat { get; set; }
}

public interface IImporterPreferencesStore
{
    ImporterUiPreferences Load();
    void Save(ImporterUiPreferences preferences);
}

/// <summary>
/// Persists local UI language and time-format preferences in %LOCALAPPDATA%\JukePIImporter\ui_prefs.json.
/// Kept separate from DPAPI-encrypted connection secrets so switching language works offline and survives disconnect.
/// </summary>
public sealed class ImporterPreferencesStore : IImporterPreferencesStore
{
    private readonly string _filePath;

    public ImporterPreferencesStore(string? customFilePath = null)
    {
        if (!string.IsNullOrWhiteSpace(customFilePath))
        {
            _filePath = customFilePath;
        }
        else
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var root = string.IsNullOrWhiteSpace(localAppData)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".jukepi_importer")
                : Path.Combine(localAppData, "JukePIImporter");
            _filePath = Path.Combine(root, "ui_prefs.json");
        }
    }

    public ImporterUiPreferences Load()
    {
        if (!File.Exists(_filePath))
        {
            return new ImporterUiPreferences();
        }

        try
        {
            var json = File.ReadAllText(_filePath);
            return JsonSerializer.Deserialize<ImporterUiPreferences>(json, ImporterJsonOptions.SnakeCase)
                ?? new ImporterUiPreferences();
        }
        catch
        {
            return new ImporterUiPreferences();
        }
    }

    public void Save(ImporterUiPreferences preferences)
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var json = JsonSerializer.Serialize(preferences, ImporterJsonOptions.SnakeCase);
        var tmpPath = $"{_filePath}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tmpPath, json);
        File.Move(tmpPath, _filePath, overwrite: true);
    }
}
