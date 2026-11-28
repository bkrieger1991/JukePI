using JukePI.Shared.Dtos;

namespace JukePI.DesktopImporter.Core.Models;

public sealed class ImporterConnectionSettings
{
    public string ServerUrl { get; set; } = string.Empty;
    public string ImporterToken { get; set; } = string.Empty;
}

public sealed class PreparedAlbumEntry
{
    public string FolderName { get; set; } = string.Empty;
    public string FolderPath { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public bool Audiobook { get; set; }
    public int TrackCount { get; set; }
    public long TotalBytes { get; set; }
    public string? CoverPath { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public List<AlbumTrackDto> Tracks { get; set; } = new();
}
