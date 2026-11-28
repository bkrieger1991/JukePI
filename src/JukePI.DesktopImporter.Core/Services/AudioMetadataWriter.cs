using TagLib;

namespace JukePI.DesktopImporter.Core.Services;

public static class AudioMetadataWriter
{
    public static void EmbedMetadata(
        string filePath,
        string title,
        string? artist,
        string? album,
        int trackNumber,
        int totalTracks,
        byte[]? coverJpegBytes = null)
    {
        if (!System.IO.File.Exists(filePath))
        {
            return;
        }

        try
        {
            using var tlFile = TagLib.File.Create(filePath);
            if (!string.IsNullOrWhiteSpace(title))
            {
                tlFile.Tag.Title = title.Trim();
            }

            if (!string.IsNullOrWhiteSpace(artist))
            {
                tlFile.Tag.Performers = [artist.Trim()];
            }

            if (!string.IsNullOrWhiteSpace(album))
            {
                tlFile.Tag.Album = album.Trim();
            }

            if (trackNumber > 0)
            {
                tlFile.Tag.Track = (uint)trackNumber;
            }

            if (totalTracks > 0)
            {
                tlFile.Tag.TrackCount = (uint)totalTracks;
            }

            if (coverJpegBytes is { Length: > 0 })
            {
                tlFile.Tag.Pictures =
                [
                    new Picture(new ByteVector(coverJpegBytes))
                    {
                        Type = PictureType.FrontCover,
                        MimeType = "image/jpeg",
                        Description = "Cover"
                    }
                ];
            }

            tlFile.Save();
        }
        catch
        {
            // Non-fatal metadata embedding error
        }
    }

    public static double ReadDurationSafe(string filePath)
    {
        try
        {
            using var tlFile = TagLib.File.Create(filePath);
            return tlFile.Properties?.Duration.TotalSeconds ?? 0;
        }
        catch
        {
            return 0;
        }
    }
}
