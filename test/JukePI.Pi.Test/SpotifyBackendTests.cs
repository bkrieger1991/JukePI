using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JukePI.Pi.Cloud;
using JukePI.Pi.Core;
using JukePI.Shared.Dtos;
using Xunit;

namespace JukePI.Pi.Test;

public sealed class SpotifyBackendTests : IDisposable
{
    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }

    private sealed class FakeSpotifyProcessManager : ISpotifyProcessManager
    {
        public string SpotifyDir { get; }
        public bool BinaryInstalled { get; set; } = true;
        public bool StoredCredentials { get; set; }
        public string? StoredDisplayName { get; set; } = "Mama";
        public bool IsRunning { get; private set; }
        public bool IsLinkingModeActive { get; private set; }
        public List<(SpotifyConfigDto Config, string DeviceName, bool LinkingMode)> StartCalls { get; } = [];
        public int StopCount { get; private set; }
        public int DeleteCredsCount { get; private set; }

        public FakeSpotifyProcessManager(string spotifyDir)
        {
            SpotifyDir = spotifyDir;
        }

        public bool IsBinaryInstalled(string? configuredBinaryPath = null) => BinaryInstalled;
        public bool HasStoredCredentials() => StoredCredentials;
        public string? ReadStoredAccountDisplayName() => StoredCredentials ? StoredDisplayName : null;

        public bool StartDaemon(SpotifyConfigDto config, string deviceName, bool linkingMode)
        {
            StartCalls.Add((config, deviceName, linkingMode));
            IsRunning = true;
            IsLinkingModeActive = linkingMode;
            return true;
        }

        public void StopDaemon()
        {
            StopCount++;
            IsRunning = false;
            IsLinkingModeActive = false;
        }

        public void DeleteStoredCredentials()
        {
            DeleteCredsCount++;
            StoredCredentials = false;
            StoredDisplayName = null;
            StopDaemon();
        }

        public void Dispose() => StopDaemon();
    }

    private sealed class FakeSpotifyDaemonClient : ISpotifyDaemonClient
    {
        public List<string> Calls { get; } = [];
        public int? LastVolumeSent { get; private set; }
        public string? LastPlayedUri { get; private set; }
        public long? LastSeekMs { get; private set; }
        public bool PlayShouldSucceed { get; set; } = true;
        public SpotifyDaemonStatus StatusToReturn { get; set; } = new(
            Connected: true,
            Username: "Mama",
            DeviceName: "JukePI",
            Stopped: false,
            Paused: false,
            TrackTitle: "Gute Nacht Lied",
            TrackArtist: "Kinderchor",
            TrackAlbum: "Schlaflieder",
            PositionMs: 12500,
            DurationMs: 185000,
            Volume: 30,
            VolumeSteps: 100,
            ContextUri: "spotify:album:3KIlhMEiSYNn8VD7e6yglU");

        public Task<SpotifyDaemonStatus?> GetStatusAsync(int port, CancellationToken cancellationToken = default)
        {
            Calls.Add($"GET /status:{port}");
            return Task.FromResult<SpotifyDaemonStatus?>(StatusToReturn);
        }

        public Task<bool> PlayContextAsync(int port, string spotifyUri, CancellationToken cancellationToken = default)
        {
            Calls.Add($"POST /player/play:{port}:{spotifyUri}");
            LastPlayedUri = spotifyUri;
            return Task.FromResult(PlayShouldSucceed);
        }

        public Task<bool> PauseAsync(int port, CancellationToken cancellationToken = default)
        {
            Calls.Add($"POST /player/pause:{port}");
            return Task.FromResult(true);
        }

        public Task<bool> ResumeAsync(int port, CancellationToken cancellationToken = default)
        {
            Calls.Add($"POST /player/resume:{port}");
            return Task.FromResult(true);
        }

        public Task<bool> NextAsync(int port, CancellationToken cancellationToken = default)
        {
            Calls.Add($"POST /player/next:{port}");
            return Task.FromResult(true);
        }

        public Task<bool> PrevAsync(int port, CancellationToken cancellationToken = default)
        {
            Calls.Add($"POST /player/prev:{port}");
            return Task.FromResult(true);
        }

        public Task<bool> SeekAsync(int port, long positionMs, CancellationToken cancellationToken = default)
        {
            Calls.Add($"POST /player/seek:{port}:{positionMs}");
            LastSeekMs = positionMs;
            return Task.FromResult(true);
        }

        public Task<bool> SetVolumeAsync(int port, int volumePercent, CancellationToken cancellationToken = default)
        {
            Calls.Add($"POST /player/volume:{port}:{volumePercent}");
            LastVolumeSent = volumePercent;
            return Task.FromResult(true);
        }
    }

    private readonly string _tempRoot;

    public SpotifyBackendTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"jukepi_spotify_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public void LibraryScanner_ParsesSpotifyAlbumsNormalizesLinksAndExcludesAudioBytes()
    {
        var musicDir = Path.Combine(_tempRoot, "music");
        var validDir = Path.Combine(musicDir, "spot-1");
        var invalidDir = Path.Combine(musicDir, "spot-bad");
        Directory.CreateDirectory(validDir);
        Directory.CreateDirectory(invalidDir);

        File.WriteAllBytes(Path.Combine(validDir, "cover.jpg"), new byte[128]);
        File.WriteAllText(Path.Combine(validDir, "album.json"), """
            {
              "album_id": "sp-1",
              "tag_id": "999888777",
              "titel": "Benjamin Blümchen",
              "interpret": "Kiddinx",
              "type": "spotify",
              "spotify_uri": "https://open.spotify.com/album/3KIlhMEiSYNn8VD7e6yglU?si=123"
            }
            """);

        File.WriteAllText(Path.Combine(invalidDir, "album.json"), """
            {
              "album_id": "sp-bad",
              "tag_id": "111",
              "titel": "Ungültig",
              "type": "spotify",
              "spotify_uri": "https://open.spotify.com/track/61mWefnWQOLf90gepjOCb3"
            }
            """);

        var scanner = new LibraryScanner(musicDir);
        var byTag = scanner.Scan();

        Assert.Single(byTag);
        var album = byTag["999888777"];
        Assert.True(album.IsSpotify);
        Assert.False(album.IsRadio);
        Assert.False(album.HasTrackList);
        Assert.Equal("spotify", album.MediaType);
        Assert.Equal("spotify:album:3KIlhMEiSYNn8VD7e6yglU", album.SpotifyUri);

        var inventory = scanner.BuildInstalledAlbumsInventory();
        var item = Assert.Single(inventory);
        Assert.Equal("spotify", item.MediaType);
        Assert.False(item.Audiobook);
        Assert.Equal(0, item.TrackCount);
        Assert.Equal(0, item.StationCount);
        Assert.Equal(128, item.TotalBytes);
    }

    [Fact]
    public async Task GoLibrespotClient_CommunicatesOverLoopbackAndParsesStatus()
    {
        var requests = new List<(HttpMethod Method, Uri? Uri, string? Body)>();
        var handler = new StubHttpMessageHandler(req =>
        {
            var body = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            requests.Add((req.Method, req.RequestUri, body));

            if (req.Method == HttpMethod.Get && req.RequestUri?.AbsolutePath == "/status")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {
                          "username": "Papa",
                          "device_name": "Wohnzimmer",
                          "stopped": false,
                          "paused": false,
                          "volume": 42,
                          "volume_steps": 100,
                          "context_uri": "spotify:playlist:37i9dQZF1DXcBWIGoYBM5M",
                          "track": {
                            "name": "Schlaflied",
                            "artist_names": ["Künstler A", "Künstler B"],
                            "album_name": "Abendmusik",
                            "position": 15000,
                            "duration": 120000
                          }
                        }
                        """, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var client = new GoLibrespotClient(new HttpClient(handler));

        var status = await client.GetStatusAsync(3678);
        Assert.NotNull(status);
        Assert.Equal("Papa", status!.Username);
        Assert.Equal("Schlaflied", status.TrackTitle);
        Assert.Equal("Künstler A, Künstler B", status.TrackArtist);
        Assert.Equal("Abendmusik", status.TrackAlbum);
        Assert.Equal(15000, status.PositionMs);
        Assert.Equal(120000, status.DurationMs);

        Assert.True(await client.PlayContextAsync(3678, "spotify:playlist:37i9dQZF1DXcBWIGoYBM5M"));
        Assert.True(await client.PauseAsync(3678));
        Assert.True(await client.ResumeAsync(3678));
        Assert.True(await client.NextAsync(3678));
        Assert.True(await client.PrevAsync(3678));
        Assert.True(await client.SeekAsync(3678, 45000));
        Assert.True(await client.SetVolumeAsync(3678, 48));

        Assert.All(requests, r => Assert.Equal("127.0.0.1", r.Uri?.Host));
        Assert.Contains(requests, r => r.Uri?.AbsolutePath == "/player/play" && r.Body!.Contains("spotify:playlist:37i9dQZF1DXcBWIGoYBM5M"));
        Assert.Contains(requests, r => r.Uri?.AbsolutePath == "/player/volume" && r.Body!.Contains("48"));
    }

    [Fact]
    public void SpotifyProcessManager_BuildsLoopbackYamlAndDeletesStoredCredentials()
    {
        var spotifyDir = Path.Combine(_tempRoot, "spotify");
        Directory.CreateDirectory(spotifyDir);
        File.WriteAllText(Path.Combine(spotifyDir, "state.json"), "{\"username\":\"Kind\",\"auth_data\":\"secret\"}");
        File.WriteAllText(Path.Combine(spotifyDir, "config.yml"), "device_name: test");

        using var mgr = new SpotifyProcessManager(spotifyDir);
        Assert.True(mgr.HasStoredCredentials());
        Assert.Equal("Kind", mgr.ReadStoredAccountDisplayName());

        var cfg = new SpotifyConfigDto { Enabled = true, ApiPort = 3678, ZeroconfPort = 5354, Bitrate = 320 };
        var linkingYaml = SpotifyProcessManager.BuildConfigYaml(cfg, "Kinderzimmer", linkingMode: true);
        Assert.Contains("address: \"127.0.0.1\"", linkingYaml);
        Assert.Contains("port: 3678", linkingYaml);
        Assert.Contains("zeroconf_enabled: true", linkingYaml);
        Assert.Contains("zeroconf_port: 5354", linkingYaml);
        Assert.Contains("type: zeroconf", linkingYaml);
        Assert.Contains("bitrate: 320", linkingYaml);

        var storedYaml = SpotifyProcessManager.BuildConfigYaml(cfg, "Kinderzimmer", linkingMode: false);
        Assert.Contains("zeroconf_enabled: false", storedYaml);
        Assert.Contains("type: stored", storedYaml);

        mgr.DeleteStoredCredentials();
        Assert.False(mgr.HasStoredCredentials());
        Assert.False(File.Exists(Path.Combine(spotifyDir, "state.json")));
        Assert.False(File.Exists(Path.Combine(spotifyDir, "config.yml")));
    }

    [Fact]
    public void SpotifyPlaybackBackend_EnforcesHardwareVolumeLimitAndGating()
    {
        var proc = new FakeSpotifyProcessManager(Path.Combine(_tempRoot, "spotify"));
        var client = new FakeSpotifyDaemonClient();
        using var backend = new SpotifyPlaybackBackend(proc, client, startupVolume: 50, maxHardwareLimit: 60);

        // Disabled by default: cannot link or load context
        Assert.False(backend.IsEnabled);
        Assert.False(backend.StartLinking(300, nowUnixSeconds: 1000));
        Assert.False(backend.LoadSpotifyContext("spotify:album:3KIlhMEiSYNn8VD7e6yglU"));
        Assert.Empty(proc.StartCalls);

        // Enable + link
        proc.StoredCredentials = true;
        backend.ApplySpotifyConfig(new SpotifyConfigDto { Enabled = true, ApiPort = 3678 }, "Box");
        Assert.True(backend.LoadSpotifyContext("spotify:album:3KIlhMEiSYNn8VD7e6yglU"));

        // 50% virtual with 60% hardware cap => 30% sent to go-librespot
        Assert.Equal(30, client.LastVolumeSent);

        // 100% virtual with 60% hardware cap => 60% sent (never 100!)
        var real = backend.SetVirtualVolume(100, maxHardwareLimit: 60);
        Assert.Equal(60.0, real);
        Assert.Equal(60, client.LastVolumeSent);

        // Poll status maps track metadata
        var status = backend.PollStatus();
        Assert.Equal("Gute Nacht Lied", status.MediaTitle);
        Assert.Equal("Kinderchor", status.Artist);
        Assert.Equal("Schlaflieder", status.Album);
        Assert.Equal(12.5, status.TimePos);
        Assert.Equal(185.0, status.Duration);
        Assert.False(status.Paused);

        // Disabling stops daemon immediately
        backend.ApplySpotifyConfig(new SpotifyConfigDto { Enabled = false }, "Box");
        Assert.False(backend.IsRunning);
        Assert.False(backend.IsEnabled);
    }

    [Fact]
    public void SpotifyPlaybackBackend_LinkingTransitionsToStoredOnCredentialsAndTimesOutAutomatically()
    {
        var proc = new FakeSpotifyProcessManager(Path.Combine(_tempRoot, "spotify"));
        var client = new FakeSpotifyDaemonClient();
        using var backend = new SpotifyPlaybackBackend(proc, client);

        backend.ApplySpotifyConfig(new SpotifyConfigDto { Enabled = true, LinkingTimeoutSeconds = 120, ZeroconfPort = 5354 }, "Box");
        Assert.True(backend.StartLinking(timeoutSeconds: 120, nowUnixSeconds: 1000));
        Assert.True(backend.IsLinking);
        Assert.True(proc.IsLinkingModeActive);
        Assert.Equal("linking", backend.GetRuntimeStatus(nowUnixSeconds: 1050).LinkState);
        Assert.Equal(70, backend.GetRuntimeStatus(nowUnixSeconds: 1050).LinkingRemainingSeconds);

        // Auto-timeout closes Zeroconf daemon
        backend.Tick(nowUnixSeconds: 1120);
        Assert.False(backend.IsLinking);
        Assert.False(proc.IsRunning);
        Assert.Equal("unlinked", backend.GetRuntimeStatus(nowUnixSeconds: 1120).LinkState);

        // Second linking attempt succeeds when credentials appear
        Assert.True(backend.StartLinking(timeoutSeconds: 120, nowUnixSeconds: 2000));
        proc.StoredCredentials = true;
        backend.Tick(nowUnixSeconds: 2015);
        Assert.False(backend.IsLinking);
        Assert.True(backend.IsLinked);
        Assert.False(proc.IsLinkingModeActive);
        Assert.Equal("linked", backend.GetRuntimeStatus(nowUnixSeconds: 2015).LinkState);
        Assert.Equal("Mama", backend.GetRuntimeStatus(nowUnixSeconds: 2015).AccountDisplayName);

        // Disconnect removes credentials and stops daemon
        backend.Disconnect();
        Assert.False(backend.IsLinked);
        Assert.False(proc.IsRunning);
        Assert.Equal(1, proc.DeleteCredsCount);
        Assert.Equal("unlinked", backend.GetRuntimeStatus(nowUnixSeconds: 2020).LinkState);
    }

    [Fact]
    public void OtaUpdater_PreservesSpotifyCredentialsAcrossSwapAndFailedRollback()
    {
        var appDir = Path.Combine(_tempRoot, "opt_jukepi");
        var dataDir = Path.Combine(_tempRoot, "var_lib_jukepi");
        var spotifyDir = Path.Combine(appDir, "spotify");
        Directory.CreateDirectory(spotifyDir);
        File.WriteAllText(Path.Combine(appDir, "JukePI.Pi"), "v1-bin");
        File.WriteAllText(Path.Combine(spotifyDir, "state.json"), "{\"username\":\"Kind\",\"auth_data\":\"keep-me\"}");
        File.WriteAllText(Path.Combine(spotifyDir, "credentials.json"), "{\"token\":\"keep-me-too\"}");
        File.WriteAllText(Path.Combine(spotifyDir, "config.yml"), "device_name: \"JukePI\"\n");

        byte[] tarGzBytes;
        using (var ms = new MemoryStream())
        {
            using (var gzip = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: false))
            {
                void AddEntry(string entryPath, string text)
                {
                    var content = Encoding.UTF8.GetBytes(text);
                    tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, entryPath)
                    {
                        DataStream = new MemoryStream(content)
                    });
                }

                AddEntry("bin/JukePI.Pi", "v2-bin");
                AddEntry("bin/version.txt", "3.8.0\n");
                // Even if a bundle had a placeholder spotify dir, existing credentials must not be overwritten
                AddEntry("bin/spotify/config.yml", "overwrite-attempt\n");
            }
            tarGzBytes = ms.ToArray();
        }

        var sha = Convert.ToHexStringLower(SHA256.HashData(tarGzBytes));
        var stubHttp = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(tarGzBytes)
        });

        var updater = new OtaUpdater(
            httpClientFactory: () => new HttpClient(stubHttp),
            freeBytesProvider: _ => 512L * 1024 * 1024,
            homeDirProvider: () => appDir,
            dataDirProvider: () => dataDir);

        updater.ApplyUpdate(
            new DeviceCredentials { DeviceId = "d1", DeviceToken = "t1", ServerUrl = "https://cloud.test" },
            "https://cloud.test",
            jobId: "ota-spotify-1",
            targetVersion: "3.8.0",
            expectedSha256: sha);

        Assert.Equal("v2-bin", File.ReadAllText(Path.Combine(appDir, "JukePI.Pi")));
        Assert.Equal("{\"username\":\"Kind\",\"auth_data\":\"keep-me\"}", File.ReadAllText(Path.Combine(spotifyDir, "state.json")));
        Assert.Equal("{\"token\":\"keep-me-too\"}", File.ReadAllText(Path.Combine(spotifyDir, "credentials.json")));
        Assert.Equal("device_name: \"JukePI\"\n", File.ReadAllText(Path.Combine(spotifyDir, "config.yml")));

        // Simulated failed update (invalid bundle) must also leave spotify credentials untouched
        byte[] badBundle;
        using (var ms = new MemoryStream())
        {
            using (var gzip = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: false))
            {
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "readme.txt")
                {
                    DataStream = new MemoryStream("invalid"u8.ToArray())
                });
            }
            badBundle = ms.ToArray();
        }
        var badSha = Convert.ToHexStringLower(SHA256.HashData(badBundle));
        var badHttp = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(badBundle)
        });
        var failingUpdater = new OtaUpdater(
            httpClientFactory: () => new HttpClient(badHttp),
            freeBytesProvider: _ => 512L * 1024 * 1024,
            homeDirProvider: () => appDir,
            dataDirProvider: () => dataDir);

        Assert.Throws<OtaUpdateException>(() => failingUpdater.ApplyUpdate(
            new DeviceCredentials { DeviceId = "d1", DeviceToken = "t1", ServerUrl = "https://cloud.test" },
            "https://cloud.test",
            jobId: "ota-spotify-fail",
            targetVersion: "3.8.1",
            expectedSha256: badSha));

        Assert.Equal("{\"username\":\"Kind\",\"auth_data\":\"keep-me\"}", File.ReadAllText(Path.Combine(spotifyDir, "state.json")));
        Assert.Equal("{\"token\":\"keep-me-too\"}", File.ReadAllText(Path.Combine(spotifyDir, "credentials.json")));
    }
}
