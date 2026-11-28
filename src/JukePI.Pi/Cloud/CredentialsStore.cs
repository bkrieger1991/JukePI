using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using JukePI.Pi.Core;

namespace JukePI.Pi.Cloud;

public sealed class DeviceCredentials
{
    [JsonPropertyName("device_id")]
    public string DeviceId { get; set; } = string.Empty;

    [JsonPropertyName("device_token")]
    public string DeviceToken { get; set; } = string.Empty;

    [JsonPropertyName("server_url")]
    public string ServerUrl { get; set; } = string.Empty;

    [JsonPropertyName("paired_at")]
    public string PairedAt { get; set; } = DateTimeOffset.UtcNow.ToString("O");
}

/// <summary>
/// Reads, writes (0600 on POSIX), and deletes device_credentials.json.
/// </summary>
public sealed class CredentialsStore
{
    private static readonly JsonSerializerOptions IndentedOptions = new() { WriteIndented = true };

    public string Path { get; }

    public CredentialsStore(string? path = null)
    {
        Path = string.IsNullOrWhiteSpace(path) ? PiPaths.ResolveCredentialsPath() : path;
    }

    public static string GetHardwareId()
    {
        var envOverride = (Environment.GetEnvironmentVariable("JUKEPI_HARDWARE_ID") ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(envOverride))
            return envOverride.Length > 128 ? envOverride[..128] : envOverride;

        const string dtSerialPath = "/sys/firmware/devicetree/base/serial-number";
        if (File.Exists(dtSerialPath))
        {
            try
            {
                var serial = File.ReadAllText(dtSerialPath).Replace("\0", string.Empty).Trim();
                if (!string.IsNullOrEmpty(serial))
                {
                    var id = $"rpi-{serial}";
                    return id.Length > 128 ? id[..128] : id;
                }
            }
            catch { }
        }

        const string cpuInfoPath = "/proc/cpuinfo";
        if (File.Exists(cpuInfoPath))
        {
            try
            {
                foreach (var line in File.ReadLines(cpuInfoPath))
                {
                    if (line.StartsWith("Serial", StringComparison.OrdinalIgnoreCase))
                    {
                        var parts = line.Split(':', 2);
                        if (parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[1]))
                        {
                            var id = $"rpi-{parts[1].Trim()}";
                            return id.Length > 128 ? id[..128] : id;
                        }
                    }
                }
            }
            catch { }
        }

        try
        {
            var mac = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.NetworkInterfaceType != NetworkInterfaceType.Loopback && n.GetPhysicalAddress().GetAddressBytes().Length > 0)
                .Select(n => Convert.ToHexStringLower(n.GetPhysicalAddress().GetAddressBytes()))
                .FirstOrDefault();
            if (!string.IsNullOrEmpty(mac))
                return $"dev-{mac}";
        }
        catch { }

        return $"dev-{Environment.MachineName.ToLowerInvariant()}";
    }

    public bool HasCredentials() => Load() is not null;

    public DeviceCredentials? Load()
    {
        if (!File.Exists(Path)) return null;
        try
        {
            var creds = JsonSerializer.Deserialize<DeviceCredentials>(File.ReadAllText(Path));
            if (creds is null) return null;
            creds.DeviceId = (creds.DeviceId ?? string.Empty).Trim();
            creds.DeviceToken = (creds.DeviceToken ?? string.Empty).Trim();
            creds.ServerUrl = (creds.ServerUrl ?? string.Empty).Trim().TrimEnd('/');
            creds.PairedAt = (creds.PairedAt ?? string.Empty).Trim();

            if (string.IsNullOrEmpty(creds.DeviceId) || string.IsNullOrEmpty(creds.DeviceToken))
                return null;
            return creds;
        }
        catch
        {
            return null;
        }
    }

    public bool Save(DeviceCredentials credentials)
    {
        var json = JsonSerializer.Serialize(credentials, IndentedOptions) + Environment.NewLine;
        var mode = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? (UnixFileMode?)null
            : UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return PiPaths.WriteTextAtomic(Path, json, mode);
    }

    public bool Delete()
    {
        if (!File.Exists(Path)) return false;
        try
        {
            File.Delete(Path);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
