using System.Text.Json;
using JukePI.DesktopImporter.Core.Providers;

namespace JukePI.DesktopImporter.Test;

public sealed class ProvidersTests
{
    [Fact]
    public void ArdAudiothekProvider_ParsesSearchAndProgramSetAndPrefersDirectMp3Download()
    {
        Assert.True(ArdAudiothekProvider.CanHandleUrl("https://www.ardaudiothek.de/sendung/die-maus/12345678/"));
        Assert.Equal("12345678", ArdAudiothekProvider.ExtractProgramSetId("https://www.ardaudiothek.de/sendung/die-maus/12345678/?foo=bar"));

        using var searchDoc = JsonDocument.Parse("""
            {
              "data": {
                "search": {
                  "programSets": {
                    "nodes": [
                      {
                        "id": "998877",
                        "title": "Die Maus zum Hören",
                        "numberOfElements": 42,
                        "image": { "url1X1": "https://img.ard.de/maus_{width}.jpg" },
                        "publicationService": { "title": "WDR" }
                      }
                    ]
                  }
                }
              }
            }
            """);

        var search = ArdAudiothekProvider.ParseSearchResponse(searchDoc.RootElement);
        Assert.Single(search);
        Assert.Equal("998877", search[0].ItemId);
        Assert.Equal("WDR", search[0].Artist);
        Assert.Equal("https://img.ard.de/maus_300.jpg", search[0].CoverUrl);
        Assert.True(search[0].AudiobookDefault);

        using var detailDoc = JsonDocument.Parse("""
            {
              "data": {
                "programSet": {
                  "id": "998877",
                  "title": "Die Maus zum Hören",
                  "image": { "url1X1": "https://img.ard.de/maus_{width}.jpg" },
                  "publicationService": { "title": "WDR" },
                  "items": {
                    "nodes": [
                      {
                        "id": "ep1",
                        "title": "Lach- und Sachgeschichten",
                        "duration": 1800,
                        "audios": [
                          { "url": "https://cdn.ard.de/hls.m3u8", "mimeType": "application/vnd.apple.mpegurl" },
                          { "url": "https://cdn.ard.de/stream.mp3", "downloadUrl": "https://cdn.ard.de/download.mp3", "mimeType": "audio/mpeg" }
                        ]
                      }
                    ]
                  }
                }
              }
            }
            """);

        var detail = ArdAudiothekProvider.ParseProgramSetResponse(detailDoc.RootElement, "998877");
        Assert.Equal("Die Maus zum Hören", detail.Title);
        Assert.Single(detail.Tracks);
        Assert.Equal("https://cdn.ard.de/download.mp3", detail.Tracks[0].DownloadRef);
        Assert.Equal(1800, detail.Tracks[0].DurationSeconds);
    }

    [Fact]
    public void PodcastProvider_ParsesRssFeedAndItunesDurations()
    {
        Assert.Equal(90, PodcastProvider.ParseItunesDuration("01:30"));
        Assert.Equal(3665, PodcastProvider.ParseItunesDuration("1:01:05"));
        Assert.Equal(420, PodcastProvider.ParseItunesDuration("420"));
        Assert.True(PodcastProvider.CanHandleUrl("https://example.org/kinder/feed.rss"));

        const string rss = """
            <?xml version="1.0" encoding="UTF-8"?>
            <rss version="2.0" xmlns:itunes="http://www.itunes.com/dtds/podcast-1.0.dtd">
              <channel>
                <title>Miro der Entdecker</title>
                <itunes:author>Kinderfunk</itunes:author>
                <itunes:image href="https://example.org/cover.jpg" />
                <item>
                  <title>Folge 1: Im Wald</title>
                  <itunes:duration>12:30</itunes:duration>
                  <enclosure url="https://example.org/ep1.mp3" type="audio/mpeg" />
                </item>
                <item>
                  <title>Video Trailer (ignorieren)</title>
                  <enclosure url="https://example.org/video.mp4" type="video/mp4" />
                </item>
              </channel>
            </rss>
            """;

        var detail = PodcastProvider.ParseRssFeed(rss, "https://example.org/feed.xml");
        Assert.Equal("Miro der Entdecker", detail.Title);
        Assert.Equal("Kinderfunk", detail.Artist);
        Assert.Equal("https://example.org/cover.jpg", detail.CoverUrl);
        Assert.Single(detail.Tracks);
        Assert.Equal("Folge 1: Im Wald", detail.Tracks[0].Title);
        Assert.Equal(750, detail.Tracks[0].DurationSeconds);
    }

    [Fact]
    public void LibriVoxProvider_FiltersGermanBooksAndParsesSections()
    {
        using var searchDoc = JsonDocument.Parse("""
            {
              "books": [
                {
                  "id": "101",
                  "title": "Grimms Märchen",
                  "language": "German",
                  "num_sections": 10,
                  "copyright_year": "1812",
                  "url_iarchive": "https://archive.org/details/grimms_101",
                  "authors": [{ "first_name": "Brüder", "last_name": "Grimm" }]
                },
                {
                  "id": "102",
                  "title": "English Fairy Tales",
                  "language": "English",
                  "num_sections": 5
                }
              ]
            }
            """);

        var search = LibriVoxProvider.ParseSearchResponse(searchDoc.RootElement);
        Assert.Single(search);
        Assert.Equal("Grimms Märchen", search[0].Title);
        Assert.Equal("Brüder Grimm", search[0].Artist);
        Assert.Equal("https://archive.org/services/img/grimms_101", search[0].CoverUrl);
    }

    [Fact]
    public void YtMusicProvider_ExtractsUrlsAndParsesInnerTubeSearchAndAlbumBrowse()
    {
        Assert.True(YtMusicProvider.CanHandleUrl("https://music.youtube.com/browse/MPREb_abc123"));
        Assert.Equal(("album", "MPREb_abc123"), YtMusicProvider.ExtractIdFromUrl("https://music.youtube.com/browse/MPREb_abc123"));
        Assert.Equal(("playlist", "PL999"), YtMusicProvider.ExtractIdFromUrl("https://music.youtube.com/playlist?list=PL999"));

        using var albumBrowse = JsonDocument.Parse("""
            {
              "contents": {
                "twoColumnBrowseResultsRenderer": {
                  "tabs": [{
                    "tabRenderer": {
                      "content": {
                        "sectionListRenderer": {
                          "contents": [{
                            "musicResponsiveHeaderRenderer": {
                              "title": { "runs": [{ "text": "Die schönsten Kinderlieder" }] },
                              "straplineTextOne": { "runs": [{ "text": "Rolf Zuckowski" }] },
                              "subtitle": { "runs": [{ "text": "Album" }, { "text": "•" }, { "text": "2020" }] },
                              "thumbnail": { "musicThumbnailRenderer": { "thumbnail": { "thumbnails": [{ "url": "https://lh3.googleusercontent.com/abc=w120-h120-l90-rj", "width": 120 }] } } }
                            }
                          }]
                        }
                      }
                    }
                  }],
                  "secondaryContents": {
                    "sectionListRenderer": {
                      "contents": [{
                        "musicShelfRenderer": {
                          "contents": [{
                            "musicResponsiveListItemRenderer": {
                              "playlistItemData": { "videoId": "vid_001" },
                              "flexColumns": [
                                { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [{ "text": "In der Weihnachtsbäckerei" }] } } }
                              ],
                              "fixedColumns": [
                                { "musicResponsiveListItemFixedColumnRenderer": { "text": { "runs": [{ "text": "3:15" }] } } }
                              ]
                            }
                          }]
                        }
                      }]
                    }
                  }
                }
              }
            }
            """);

        var detail = YtMusicProvider.ParseAlbumOrPlaylistBrowse(albumBrowse.RootElement, "album", "MPREb_abc123");
        Assert.Equal("Die schönsten Kinderlieder", detail.Title);
        Assert.Equal("Rolf Zuckowski", detail.Artist);
        Assert.Equal("2020", detail.Year);
        Assert.Contains("=w600-h600-l90-rj", detail.CoverUrl);
        Assert.Single(detail.Tracks);
        Assert.Equal("In der Weihnachtsbäckerei", detail.Tracks[0].Title);
        Assert.Equal("vid_001", detail.Tracks[0].DownloadRef);
        Assert.Equal(195, detail.Tracks[0].DurationSeconds);
    }

    [Fact]
    public void YtMusicProvider_DetectsGreyedOutLockedTracksAndExtractsOtherVersionsShelf()
    {
        using var deluxeBrowse = JsonDocument.Parse("""
            {
              "contents": {
                "twoColumnBrowseResultsRenderer": {
                  "tabs": [{
                    "tabRenderer": {
                      "content": {
                        "sectionListRenderer": {
                          "contents": [{
                            "musicResponsiveHeaderRenderer": {
                              "title": { "runs": [{ "text": "Legends (Deluxe)" }] },
                              "straplineTextOne": { "runs": [{ "text": "Sabaton" }] },
                              "subtitle": { "runs": [{ "text": "Album" }, { "text": "•" }, { "text": "2027" }] }
                            }
                          }]
                        }
                      }
                    }
                  }],
                  "secondaryContents": {
                    "sectionListRenderer": {
                      "contents": [
                        {
                          "musicShelfRenderer": {
                            "contents": [
                              {
                                "musicResponsiveListItemRenderer": {
                                  "playlistItemData": { "videoId": "locked_vid_1" },
                                  "musicItemRendererDisplayPolicy": "MUSIC_ITEM_RENDERER_DISPLAY_POLICY_GREY_OUT",
                                  "overlay": { "musicItemThumbnailOverlayRenderer": {} },
                                  "flexColumns": [
                                    { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [{ "text": "Templars" }] } } }
                                  ]
                                }
                              },
                              {
                                "musicResponsiveListItemRenderer": {
                                  "playlistItemData": { "videoId": "playable_vid_2" },
                                  "overlay": {
                                    "musicItemThumbnailOverlayRenderer": {
                                      "content": {
                                        "musicPlayButtonRenderer": {
                                          "playNavigationEndpoint": {
                                            "watchEndpoint": { "videoId": "playable_vid_2" }
                                          }
                                        }
                                      }
                                    }
                                  },
                                  "flexColumns": [
                                    { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [{ "text": "Berserker" }] } } }
                                  ]
                                }
                              }
                            ]
                          }
                        },
                        {
                          "musicCarouselShelfRenderer": {
                            "header": {
                              "musicCarouselShelfBasicHeaderRenderer": {
                                "title": { "runs": [{ "text": "Other versions" }] }
                              }
                            },
                            "contents": [
                              {
                                "musicTwoRowItemRenderer": {
                                  "title": { "runs": [{ "text": "Legends" }] },
                                  "subtitle": { "runs": [{ "text": "Album" }, { "text": " • " }, { "text": "Sabaton" }] },
                                  "navigationEndpoint": { "browseEndpoint": { "browseId": "MPREb_4WwpAnWUFsI" } }
                                }
                              }
                            ]
                          }
                        }
                      ]
                    }
                  }
                }
              }
            }
            """);

        var detail = YtMusicProvider.ParseAlbumOrPlaylistBrowse(deluxeBrowse.RootElement, "album", "MPREb_M2cG4mN3tVP");
        Assert.Equal(2, detail.Tracks.Count);

        // Track 1 is greyed out / locked despite having playlistItemData.videoId
        Assert.False(detail.Tracks[0].IsAvailable);
        Assert.Equal(string.Empty, detail.Tracks[0].DownloadRef);
        Assert.Contains("Gesperrt", detail.Tracks[0].AvailabilityReason);

        // Track 2 has watchEndpoint and no GREY_OUT policy -> available
        Assert.True(detail.Tracks[1].IsAvailable);
        Assert.Equal("playable_vid_2", detail.Tracks[1].DownloadRef);

        // "Other versions" shelf exposes the standard "Legends" album
        Assert.Single(detail.OtherVersions);
        Assert.Equal("MPREb_4WwpAnWUFsI", detail.OtherVersions[0].ItemId);
        Assert.Equal("Legends", detail.OtherVersions[0].Title);
        Assert.Equal("Sabaton", detail.OtherVersions[0].Artist);
    }

    [Fact]
    public void UniversalLinkProvider_ParsesYtdlpChaptersForChapterSplit()
    {
        const string json = """
            {
              "id": "yt123",
              "title": "Drei Fragezeichen Hörspiel",
              "uploader": "Hörspielkanal",
              "webpage_url": "https://www.youtube.com/watch?v=yt123",
              "chapters": [
                { "title": "Kapitel 1", "start_time": 0, "end_time": 120 },
                { "title": "Kapitel 2", "start_time": 120, "end_time": 300 }
              ]
            }
            """;

        var detail = UniversalLinkProvider.ParseYtdlpJson(json, "https://www.youtube.com/watch?v=yt123");
        Assert.True(detail.AudiobookDefault);
        Assert.True(detail.SupportsChapterSplit);
        Assert.Equal(2, detail.Tracks.Count);
        Assert.Equal(0, detail.Tracks[0].ChapterStartSec);
        Assert.Equal(120, detail.Tracks[0].ChapterEndSec);
        Assert.Equal(180, detail.Tracks[1].DurationSeconds);
    }
}
