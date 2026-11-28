using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JukePI.DesktopImporter.Core.Models;
using JukePI.Shared.Json;

namespace JukePI.DesktopImporter.Core.Services;

public interface ISecretStore
{
    ImporterConnectionSettings Load();
    void Save(ImporterConnectionSettings settings);
    void Clear();
}

/// <summary>
/// Persists Cloud URL and Importer Token securely using Windows DPAPI (CurrentUser scope)
/// under %LOCALAPPDATA%\JukePIImporter\connection.dat.
/// </summary>
public sealed class SecretStore : ISecretStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("JukePI.MediaImporter.v2.DPAPI");
    private readonly string _filePath;

    public SecretStore(string? customFilePath = null)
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
            _filePath = Path.Combine(root, "connection.dat");
        }
    }

    public ImporterConnectionSettings Load()
    {
        if (!File.Exists(_filePath))
        {
            return new ImporterConnectionSettings();
        }

        try
        {
            var rawBytes = File.ReadAllBytes(_filePath);
            if (rawBytes.Length == 0)
            {
                return new ImporterConnectionSettings();
            }

            byte[] plainBytes;
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                plainBytes = ProtectedData.Unprotect(rawBytes, Entropy, DataProtectionScope.CurrentUser);
            }
            else
            {
                plainBytes = rawBytes;
            }

            var json = Encoding.UTF8.GetString(plainBytes);
            return JsonSerializer.Deserialize<ImporterConnectionSettings>(json, ImporterJsonOptions.SnakeCase)
                ?? new ImporterConnectionSettings();
        }
        catch
        {
            return new ImporterConnectionSettings();
        }
    }

    public void Save(ImporterConnectionSettings settings)
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var normalized = new ImporterConnectionSettings
        {
            ServerUrl = (settings.ServerUrl ?? string.Empty).Trim().TrimEnd('/'),
            ImporterToken = (settings.ImporterToken ?? string.Empty).Trim()
        };

        var json = JsonSerializer.Serialize(normalized, ImporterJsonOptions.SnakeCase);
        var plainBytes = Encoding.UTF8.GetBytes(json);

        byte[] payload;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            payload = ProtectedData.Protect(plainBytes, Entropy, DataProtectionScope.CurrentUser);
        }
        else
        {
            payload = plainBytes;
        }

        var tmpPath = $"{_filePath}.{Guid.NewGuid():N}.tmp";
        File.WriteAllBytes(tmpPath, payload);
        File.Move(tmpPath, _filePath, overwrite: true);
    }

    public void Clear()
    {
        try
        {
            if (File.Exists(_filePath))
            {
                File.Delete(_filePath);
            }
        }
        catch
        {
            // Ignore delete failures
        }
    }
}
