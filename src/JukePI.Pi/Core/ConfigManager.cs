using System.Text.Json;
using System.Text.Json.Nodes;
using JukePI.Shared.Dtos;
using JukePI.Shared.Json;

namespace JukePI.Pi.Core;

/// <summary>
/// Thread-safe manager for loading, validating, deep-merging, and atomically persisting config.json.
/// </summary>
public sealed class ConfigManager
{
    private static readonly JsonSerializerOptions IndentedSnakeCase = new(DeviceJsonOptions.SnakeCase)
    {
        WriteIndented = true
    };

    private readonly object _lock = new();
    private DeviceConfigDto _config;

    public string ConfigPath { get; }
    public event Action<DeviceConfigDto>? ConfigChanged;

    public ConfigManager(string? configPath = null)
    {
        ConfigPath = string.IsNullOrWhiteSpace(configPath) ? PiPaths.ResolveConfigPath() : configPath;
        _config = Load();
    }

    public DeviceConfigDto Load()
    {
        lock (_lock)
        {
            if (!File.Exists(ConfigPath))
            {
                _config = CreateDefaultConfig();
                return _config;
            }

            try
            {
                var json = File.ReadAllText(ConfigPath);
                var parsed = DeviceConfigDto.ParseOrDefault(json);
                parsed.Cloud.ServerUrl ??= "https://jukepi.example.com";
                parsed.ClampAndNormalize();
                _config = parsed;
            }
            catch
            {
                _config = CreateDefaultConfig();
            }

            return _config;
        }
    }

    public DeviceConfigDto GetConfig()
    {
        lock (_lock)
        {
            return _config;
        }
    }

    public bool Save(DeviceConfigDto? config = null)
    {
        DeviceConfigDto savedConfig;
        bool ok;
        lock (_lock)
        {
            var target = config ?? _config;
            target.Cloud.ServerUrl ??= "https://jukepi.example.com";
            target.ClampAndNormalize();
            _config = target;
            savedConfig = target;

            var json = JsonSerializer.Serialize(target, IndentedSnakeCase) + Environment.NewLine;
            ok = PiPaths.WriteTextAtomic(ConfigPath, json);
        }

        ConfigChanged?.Invoke(savedConfig);
        return ok;
    }

    public DeviceConfigDto Update(JsonObject partialUpdate)
    {
        lock (_lock)
        {
            var currentJson = JsonSerializer.Serialize(_config, DeviceJsonOptions.SnakeCase);
            var baseNode = JsonNode.Parse(currentJson) as JsonObject ?? new JsonObject();
            var merged = DeepMerge(baseNode, partialUpdate);
            var parsed = DeviceConfigDto.ParseOrDefault(merged.ToJsonString());
            parsed.Cloud.ServerUrl ??= _config.Cloud.ServerUrl ?? "https://jukepi.example.com";
            parsed.ClampAndNormalize();
            Save(parsed);
            return _config;
        }
    }

    public DeviceConfigDto UpdateFromJson(string partialJson)
    {
        var node = JsonNode.Parse(partialJson) as JsonObject
            ?? throw new ArgumentException("Configuration update must be a JSON object.");
        return Update(node);
    }

    private static DeviceConfigDto CreateDefaultConfig()
    {
        var cfg = new DeviceConfigDto();
        cfg.Cloud.ServerUrl = "https://jukepi.example.com";
        cfg.ClampAndNormalize();
        return cfg;
    }

    private static JsonObject DeepMerge(JsonObject target, JsonObject updates)
    {
        foreach (var kvp in updates)
        {
            if (kvp.Value is JsonObject updateObj && target[kvp.Key] is JsonObject existingObj)
            {
                DeepMerge(existingObj, updateObj);
            }
            else
            {
                target[kvp.Key] = kvp.Value?.DeepClone();
            }
        }
        return target;
    }
}
