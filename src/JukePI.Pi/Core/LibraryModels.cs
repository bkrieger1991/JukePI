using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using JukePI.Shared.Dtos;

namespace JukePI.Pi.Core;

public sealed partial class LibraryHelpers
{
    [GeneratedRegex(@"^\d+\s*[-._ ]\s*(.+)$")]
    private static partial Regex LeadingTrackPrefixRegex();

    public static bool IsValidStreamUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        var text = url.Trim();
        if (text.Any(ch => char.IsWhiteSpace(ch) || ch < 32))
            return false;

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri))
            return false;

        var scheme = uri.Scheme.ToLowerInvariant();
        return (scheme is "http" or "https") && !string.IsNullOrEmpty(uri.Host);
    }

    public static string DeriveTrackTitleFromFilename(string? filename)
    {
        var baseName = Path.GetFileName((filename ?? string.Empty).Trim());
        var stem = Path.GetFileNameWithoutExtension(baseName).Trim();
        if (string.IsNullOrEmpty(stem))
            return string.IsNullOrEmpty(baseName) ? "Unbekannter Titel" : baseName;

        var match = LeadingTrackPrefixRegex().Match(stem);
        if (match.Success)
        {
            var cleaned = match.Groups[1].Value.Trim();
            if (!string.IsNullOrEmpty(cleaned))
                return cleaned;
        }

        return stem;
    }

    public static bool ParseBoolFlag(JsonElement? element)
    {
        if (element is null) return false;
        var el = element.Value;
        return el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => el.TryGetDouble(out var n) && n != 0,
            JsonValueKind.String => (el.GetString() ?? string.Empty).Trim().ToLowerInvariant() is "true" or "1" or "yes" or "ja",
            _ => false
        };
    }

    public static int ParseNonNegativeInt(JsonElement? element, int defaultValue = 0)
    {
        if (element is null) return defaultValue;
        var el = element.Value;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var l))
            return (int)Math.Max(0, Math.Min(int.MaxValue, l));
        if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out var parsed))
            return Math.Max(0, parsed);
        return defaultValue;
    }

    public static double ParseNonNegativeDouble(JsonElement? element, double defaultValue = 0.0)
    {
        if (element is null) return defaultValue;
        var el = element.Value;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var d) && double.IsFinite(d))
            return Math.Max(0.0, d);
        if (el.ValueKind == JsonValueKind.String &&
            double.TryParse(el.GetString(), System.Globalization.CultureInfo.InvariantCulture, out var parsed) &&
            double.IsFinite(parsed))
            return Math.Max(0.0, parsed);
        return defaultValue;
    }
}

public sealed class Album
{
    public string TagId { get; set; } = string.Empty;
    public string Titel { get; set; } = string.Empty;
    public string Interpret { get; set; } = string.Empty;
    public List<string> Files { get; set; } = [];
    public string? Cover { get; set; }
    public string Path { get; set; } = string.Empty;
    public bool Audiobook { get; set; }
    public int SavedTrackIndex { get; set; }
    public double SavedTimePos { get; set; }
    public string MediaType { get; set; } = "album";
    public string? StreamUrl { get; set; }
    public string? SpotifyUri { get; set; }
    public List<RadioStationDto> Stations { get; set; } = [];
    public List<AlbumTrackDto> Tracks { get; set; } = [];
    public string AlbumId { get; set; } = string.Empty;
    public int MetaVersion { get; set; } = 1;
    public int ContentVersion { get; set; } = 1;

    public bool IsRadio => string.Equals(MediaType, "radio", StringComparison.OrdinalIgnoreCase);
    public bool IsSpotify => string.Equals(MediaType, "spotify", StringComparison.OrdinalIgnoreCase);
    public bool IsMultiStation => IsRadio && Stations.Count > 1;
    public int ItemCount => IsSpotify
        ? 0
        : IsRadio
            ? (Stations.Count > 0 ? Stations.Count : (!string.IsNullOrEmpty(StreamUrl) ? 1 : 0))
            : (Tracks.Count > 0 ? Tracks.Count : Files.Count);
    public bool HasTrackList => !IsSpotify && ItemCount > 1;
    public bool Assigned => !string.IsNullOrWhiteSpace(TagId);

    public ActiveAlbumStatusDto ToActiveStatusDto() => new()
    {
        AlbumId = string.IsNullOrWhiteSpace(AlbumId) ? null : AlbumId,
        TagId = string.IsNullOrWhiteSpace(TagId) ? null : TagId,
        Titel = Titel,
        Interpret = Interpret,
        Audiobook = Audiobook
    };
}

public sealed class InstalledAlbumInventoryItem
{
    [JsonPropertyName("album_id")]
    public string AlbumId { get; set; } = string.Empty;

    [JsonPropertyName("folder")]
    public string Folder { get; set; } = string.Empty;

    [JsonPropertyName("titel")]
    public string Titel { get; set; } = string.Empty;

    [JsonPropertyName("interpret")]
    public string Interpret { get; set; } = string.Empty;

    [JsonPropertyName("media_type")]
    public string MediaType { get; set; } = "album";

    [JsonPropertyName("audiobook")]
    public bool Audiobook { get; set; }

    [JsonPropertyName("tag_id")]
    public string TagId { get; set; } = string.Empty;

    [JsonPropertyName("track_count")]
    public int TrackCount { get; set; }

    [JsonPropertyName("station_count")]
    public int StationCount { get; set; }

    [JsonPropertyName("has_cover")]
    public bool HasCover { get; set; }

    [JsonPropertyName("total_bytes")]
    public long TotalBytes { get; set; }

    [JsonPropertyName("meta_version")]
    public int MetaVersion { get; set; } = 1;

    [JsonPropertyName("content_version")]
    public int ContentVersion { get; set; } = 1;

    [JsonPropertyName("saved_track_index")]
    public int SavedTrackIndex { get; set; }

    [JsonPropertyName("saved_time_pos")]
    public double SavedTimePos { get; set; }
}
