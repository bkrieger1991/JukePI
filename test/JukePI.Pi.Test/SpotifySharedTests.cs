using JukePI.Shared.Dtos;
using JukePI.Shared.Protocol;
using JukePI.Shared.Utils;
using Xunit;

namespace JukePI.Pi.Test;

public sealed class SpotifySharedTests
{
    [Theory]
    [InlineData("spotify:album:3KIlhMEiSYNn8VD7e6yglU", SpotifyContentType.Album, "spotify:album:3KIlhMEiSYNn8VD7e6yglU", "https://open.spotify.com/album/3KIlhMEiSYNn8VD7e6yglU")]
    [InlineData("SPOTIFY:PLAYLIST:37i9dQZF1DXcBWIGoYBM5M", SpotifyContentType.Playlist, "spotify:playlist:37i9dQZF1DXcBWIGoYBM5M", "https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M")]
    [InlineData("https://open.spotify.com/album/3KIlhMEiSYNn8VD7e6yglU?si=abc123", SpotifyContentType.Album, "spotify:album:3KIlhMEiSYNn8VD7e6yglU", "https://open.spotify.com/album/3KIlhMEiSYNn8VD7e6yglU")]
    [InlineData("https://open.spotify.com/intl-de/playlist/37i9dQZF1DXcBWIGoYBM5M/?si=xyz", SpotifyContentType.Playlist, "spotify:playlist:37i9dQZF1DXcBWIGoYBM5M", "https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M")]
    public void SpotifyUtils_ParsesAndNormalizesValidAlbumsAndPlaylists(
        string input,
        SpotifyContentType expectedType,
        string expectedUri,
        string expectedWebUrl)
    {
        var ok = SpotifyUtils.TryParse(input, out var resource);

        Assert.True(ok);
        Assert.NotNull(resource);
        Assert.Equal(expectedType, resource.Type);
        Assert.Equal(expectedUri, resource.CanonicalUri);
        Assert.Equal(expectedWebUrl, resource.WebUrl);
        Assert.True(SpotifyUtils.TryNormalizeUri(input, out var normalized));
        Assert.Equal(expectedUri, normalized);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("spotify:track:61mWefnWQOLf90gepjOCb3")]
    [InlineData("https://open.spotify.com/track/61mWefnWQOLf90gepjOCb3")]
    [InlineData("https://open.spotify.com/episode/61mWefnWQOLf90gepjOCb3")]
    [InlineData("https://evil.example.com/album/3KIlhMEiSYNn8VD7e6yglU")]
    [InlineData("spotify:album:tooShort")]
    [InlineData("https://open.spotify.com/album/3KIlhMEiSYNn8VD7e6yglU extra")]
    public void SpotifyUtils_RejectsUnsupportedOrMalformedInputs(string? input)
    {
        Assert.False(SpotifyUtils.TryParse(input, out var resource));
        Assert.Null(resource);
        Assert.False(SpotifyUtils.TryNormalizeUri(input, out var normalized));
        Assert.Equal(string.Empty, normalized);
    }

    [Fact]
    public void SpotifyConfigDto_DefaultsDisabledAndNormalizesInvalidValues()
    {
        var defaults = DeviceConfigDto.ParseOrDefault(null);
        Assert.False(defaults.Spotify.Enabled);
        Assert.Equal(SpotifyConfigDto.DefaultApiPort, defaults.Spotify.ApiPort);
        Assert.Equal(SpotifyConfigDto.DefaultZeroconfPort, defaults.Spotify.ZeroconfPort);
        Assert.Equal(SpotifyConfigDto.DefaultLinkingTimeoutSeconds, defaults.Spotify.LinkingTimeoutSeconds);
        Assert.Equal(SpotifyConfigDto.DefaultBitrate, defaults.Spotify.Bitrate);
        Assert.True(defaults.Spotify.NormalisationEnabled);

        var parsed = DeviceConfigDto.ParseOrDefault("""
            {
              "spotify": {
                "enabled": true,
                "api_port": 80,
                "zeroconf_port": 3678,
                "linking_timeout_seconds": 9999,
                "bitrate": 128,
                "normalisation_enabled": false,
                "binary_path": "  /usr/local/bin/go-librespot  ",
                "device_name": "  Kinderzimmer  "
              }
            }
            """);

        Assert.True(parsed.Spotify.Enabled);
        Assert.Equal(SpotifyConfigDto.DefaultApiPort, parsed.Spotify.ApiPort);
        Assert.Equal(SpotifyConfigDto.DefaultZeroconfPort, parsed.Spotify.ZeroconfPort);
        Assert.Equal(600, parsed.Spotify.LinkingTimeoutSeconds);
        Assert.Equal(SpotifyConfigDto.DefaultBitrate, parsed.Spotify.Bitrate);
        Assert.False(parsed.Spotify.NormalisationEnabled);
        Assert.Equal("/usr/local/bin/go-librespot", parsed.Spotify.BinaryPath);
        Assert.Equal("Kinderzimmer", parsed.Spotify.DeviceName);
    }

    [Fact]
    public void DeviceStatusDto_RoundTripsSpotifyRuntimeStatusAndActions()
    {
        var status = new DeviceStatusDto
        {
            Spotify = new SpotifyRuntimeStatusDto
            {
                Enabled = true,
                BinaryInstalled = true,
                LinkState = "linked",
                AccountDisplayName = "Familie",
                PlaybackState = "playing"
            }
        };

        var json = System.Text.Json.JsonSerializer.Serialize(status, DeviceEnvelope.SerializerOptions);
        var roundTripped = DeviceStatusDto.ParseOrDefault(json);

        Assert.NotNull(roundTripped.Spotify);
        Assert.True(roundTripped.Spotify.Enabled);
        Assert.True(roundTripped.Spotify.BinaryInstalled);
        Assert.Equal("linked", roundTripped.Spotify.LinkState);
        Assert.Equal("Familie", roundTripped.Spotify.AccountDisplayName);
        Assert.Equal("playing", roundTripped.Spotify.PlaybackState);
        Assert.Equal("SPOTIFY_START_LINKING", DeviceActions.SpotifyStartLinking);
        Assert.Equal("SPOTIFY_CANCEL_LINKING", DeviceActions.SpotifyCancelLinking);
        Assert.Equal("SPOTIFY_DISCONNECT", DeviceActions.SpotifyDisconnect);
    }
}
