"""Comprehensive unit and integration tests for Milestone 7: Web Radio Tiles."""

import gc
import io
import json
import os
import tempfile
import unittest
from unittest.mock import MagicMock, patch
import zipfile

import customtkinter as ctk
from fastapi.testclient import TestClient
import requests

from jonibox.api.server import APIServer, create_app
from jonibox.audio_engine import AudioEngine, PlaybackStatus
from jonibox.config_manager import ConfigManager, JoniBoxConfig, RadioConfig
from jonibox.library_scanner import (
    Album,
    LibraryScanner,
    RadioStation,
    is_valid_stream_url,
    parse_radio_stations,
)
from jonibox.state_machine import ScreenMode, StateMachine
from jonibox.statistics_manager import StatisticsManager
from jonibox_manager.models import (
    AlbumStatisticsEntry,
    DeviceStatus,
    LibraryStatisticsOverview,
    PreparedAlbumEntry,
)
from jonibox_manager.radio_browser import (
    CURATED_KIDS_PRESETS,
    RadioStationPreset,
    StreamCheckResult,
    resolve_playlist_url,
    search_radio_browser,
    test_radio_stream,
)
from jonibox_manager.spotify_importer import SpotifyImporter
from jonibox_manager.transport import LocalNetworkTransport
from jonibox_manager.ui.app import JoniBoxManagerApp
from jonibox_manager.ui.views.settings_view import SettingsView
from jonibox_manager.ui.views.spotify_importer_view import SpotifyImporterView
from jonibox_manager.ui.views.statistics_view import StatisticsDashboardView
from jonibox_manager.ui.views.status_dashboard import StatusDashboardView
from tests.test_milestone2 import _FakeRect, _build_fake_pygame


def _create_radio_dir(
    root_dir: str,
    folder_name: str,
    tag_id: str,
    titel: str,
    interpret: str = "Kinderradio",
    stream_url: str = "https://example.org/stream.mp3",
    stations: list[dict[str, str]] | None = None,
    with_cover: bool = True,
) -> str:
    """Create a temporary audio-less web radio tile directory."""
    radio_dir = os.path.join(root_dir, folder_name)
    os.makedirs(radio_dir, exist_ok=True)
    payload: dict = {
        "tag_id": tag_id,
        "type": "radio",
        "titel": titel,
        "interpret": interpret,
        "stream_url": stream_url,
    }
    if stations is not None:
        payload["stations"] = stations
    with open(os.path.join(radio_dir, "album.json"), "w", encoding="utf-8") as handle:
        json.dump(payload, handle)
    if with_cover:
        with open(os.path.join(radio_dir, "cover.jpg"), "wb") as handle:
            handle.write(b"JPGDATA")
    return radio_dir


def _build_zip_bytes(entries: dict[str, bytes]) -> bytes:
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w", compression=zipfile.ZIP_DEFLATED) as zf:
        for name, data in entries.items():
            zf.writestr(name, data)
    return buf.getvalue()


class TestRadioConfigAndLibraryScanner(unittest.TestCase):
    """Tests for RadioConfig validation, stream URL security, and LibraryScanner."""

    def test_radio_config_defaults_and_clamping(self) -> None:
        cfg = JoniBoxConfig.from_dict({})
        self.assertTrue(cfg.radio.enabled)
        self.assertEqual(cfg.radio.reconnect_attempts, 3)
        self.assertEqual(cfg.radio.reconnect_delay_seconds, 3)
        self.assertEqual(cfg.radio.connect_timeout_seconds, 10)

        custom = RadioConfig.from_dict(
            {
                "enabled": False,
                "reconnect_attempts": 99,
                "reconnect_delay_seconds": 0,
                "connect_timeout_seconds": 1,
            }
        )
        self.assertFalse(custom.enabled)
        self.assertEqual(custom.reconnect_attempts, 10)
        self.assertEqual(custom.reconnect_delay_seconds, 1)
        self.assertEqual(custom.connect_timeout_seconds, 2)

    def test_stream_url_validation_rejects_unsafe_schemes(self) -> None:
        self.assertTrue(is_valid_stream_url("https://stream.example.de/live.mp3"))
        self.assertTrue(is_valid_stream_url("http://radio.example.de:8000/stream"))
        self.assertFalse(is_valid_stream_url("file:///etc/passwd"))
        self.assertFalse(is_valid_stream_url("ftp://example.com/audio.mp3"))
        self.assertFalse(is_valid_stream_url("javascript:alert(1)"))
        self.assertFalse(is_valid_stream_url("https://bad url/stream.mp3"))
        self.assertFalse(is_valid_stream_url(""))
        self.assertFalse(is_valid_stream_url(None))

    def test_library_scanner_loads_single_and_multi_station_radio_without_mp3(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            _create_radio_dir(
                tmpdir,
                "WDR_Maus",
                "TAG_RADIO_1",
                "Die Maus zum Hören",
                stream_url="https://wdr.example.de/maus.mp3",
            )
            _create_radio_dir(
                tmpdir,
                "Kinder_Mix",
                "TAG_RADIO_2",
                "Kinder-Radio Mix",
                stream_url="https://example.org/s1.mp3",
                stations=[
                    {
                        "name": "Sender Eins",
                        "stream_url": "https://example.org/s1.mp3",
                        "subtitle": "Lieder",
                    },
                    {
                        "name": "Sender Zwei",
                        "stream_url": "https://example.org/s2.mp3",
                        "subtitle": "Wissen",
                    },
                ],
            )
            _create_radio_dir(
                tmpdir,
                "Unsafe_Radio",
                "TAG_BAD",
                "Unsafe",
                stream_url="file:///home/jonibox/secret.mp3",
            )

            scanner = LibraryScanner(tmpdir)
            library = scanner.scan()

            self.assertIn("TAG_RADIO_1", library)
            self.assertIn("TAG_RADIO_2", library)
            self.assertNotIn("TAG_BAD", library)

            single = library["TAG_RADIO_1"]
            self.assertTrue(single.is_radio)
            self.assertFalse(single.is_multi_station)
            self.assertFalse(single.audiobook)
            self.assertEqual(single.files, [])
            self.assertEqual(len(single.stations), 1)

            multi = library["TAG_RADIO_2"]
            self.assertTrue(multi.is_radio)
            self.assertTrue(multi.is_multi_station)
            self.assertEqual(len(multi.stations), 2)
            self.assertEqual(multi.stations[1].name, "Sender Zwei")


class TestAudioEngineAndStateMachineRadio(unittest.TestCase):
    """Tests for AudioEngine.load_stream and StateMachine live radio lifecycle."""

    def setUp(self) -> None:
        self.tmpdir = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmpdir.cleanup)
        self.music_dir = os.path.join(self.tmpdir.name, "music")
        os.makedirs(self.music_dir, exist_ok=True)
        self.config_manager = ConfigManager(
            config_path=os.path.join(self.tmpdir.name, "config.json")
        )
        self.config_manager.save()

        _create_radio_dir(
            self.music_dir,
            "MausLive",
            "TAG_SINGLE",
            "Die Maus",
            interpret="WDR Kinderradio",
            stream_url="https://stream.example.de/maus.mp3",
        )
        _create_radio_dir(
            self.music_dir,
            "RadioMix",
            "TAG_MULTI",
            "Radio-Mix",
            interpret="Mix",
            stream_url="https://stream.example.de/one.mp3",
            stations=[
                {"name": "MausLive", "stream_url": "https://stream.example.de/one.mp3", "subtitle": "Show 1"},
                {"name": "Radio TEDDY", "stream_url": "https://stream.example.de/two.mp3", "subtitle": "Hits"},
            ],
        )

        self.scanner = LibraryScanner(self.music_dir)
        self.scanner.scan()
        self.audio = AudioEngine(socket_path=os.path.join(self.tmpdir.name, "mpvsock"))
        self.commands: list[list] = []
        self.audio.send_command = lambda cmd, timeout=0.2: (  # type: ignore[method-assign]
            self.commands.append(cmd),
            {"error": "success"},
        )[1]
        self.current_status = PlaybackStatus(
            time_pos=1.5,
            duration=0.0,
            media_title="https://stream.example.de/maus.mp3",
            icy_title="Lied für Kinder",
        )
        self.audio.poll_status = lambda fallback_time_pos=0.0: self.current_status  # type: ignore[method-assign]
        self.stats = StatisticsManager()
        self.sm = StateMachine(
            config_manager=self.config_manager,
            library_scanner=self.scanner,
            audio_engine=self.audio,
            statistics_manager=self.stats,
        )

    def test_audio_engine_load_stream_and_icy_poll(self) -> None:
        self.assertFalse(self.audio.load_stream("file:///tmp/x.mp3"))
        self.assertTrue(self.audio.load_stream("https://stream.example.de/live.mp3", 12))
        self.assertIn(["stop"], self.commands)
        self.assertIn(["set_property", "network-timeout", 12], self.commands)
        self.assertIn(["loadfile", "https://stream.example.de/live.mp3", "replace"], self.commands)
        self.assertIn(["set_property", "pause", False], self.commands)

        real_engine = AudioEngine(socket_path=os.path.join(self.tmpdir.name, "s2"))
        props = {
            "time-pos": 12.0,
            "duration": 0.0,
            "playlist-pos": 0,
            "volume": 20.0,
            "pause": False,
            "paused-for-cache": True,
            "idle-active": False,
            "eof-reached": False,
            "media-title": "Stream",
            "metadata/by-key/artist": None,
            "metadata/by-key/album": None,
            "metadata/by-key/icy-title": "Live ICY Song",
        }
        real_engine.get_property = lambda name, default=None: props.get(name, default)  # type: ignore[method-assign]
        polled = real_engine.poll_status()
        self.assertEqual(polled.icy_title, "Live ICY Song")
        self.assertTrue(polled.paused_for_cache)

    def test_single_station_live_icy_pause_and_no_seek_or_skip(self) -> None:
        self.sm.on_tag_placed("TAG_SINGLE", now=100.0)
        self.assertTrue(self.sm.is_radio_active())
        self.assertTrue(self.sm.is_playing)
        self.assertEqual(self.sm.radio_state, "connecting")

        self.sm.update(now=101.0)
        self.assertEqual(self.sm.radio_state, "live")
        self.assertEqual(self.sm.track_artist, "Die Maus")
        self.assertEqual(self.sm.track_title, "Lied für Kinder")
        self.assertEqual(self.sm.duration, 0.0)

        # Seek and skip are no-ops on single-station radio
        cmds_before = len(self.commands)
        self.sm.seek(45.0, now=102.0)
        self.sm.seek_forward(now=102.0)
        self.sm.seek_backward(now=102.0)
        self.sm.next_track(now=102.0)
        self.sm.prev_track(now=102.0)
        self.assertEqual(len(self.commands), cmds_before)

        # Pause stops the stream instead of buffering; resume reconnects freshly live
        self.sm.toggle_play_pause(now=103.0)
        self.assertFalse(self.sm.is_playing)
        self.assertEqual(self.sm.radio_state, "paused")
        self.assertEqual(self.commands[-1], ["stop"])

        self.sm.toggle_play_pause(now=104.0)
        self.assertTrue(self.sm.is_playing)
        self.assertEqual(self.sm.radio_state, "connecting")
        self.assertIn(["loadfile", "https://stream.example.de/maus.mp3", "replace"], self.commands[-3:])

    def test_multi_station_zapping_and_auto_reconnect(self) -> None:
        self.config_manager.update(
            {"radio": {"enabled": True, "reconnect_attempts": 1, "reconnect_delay_seconds": 2}}
        )
        self.sm.on_tag_placed("TAG_MULTI", now=200.0)
        self.sm.update(now=201.0)
        self.assertEqual(self.sm.radio_station_index, 0)

        self.sm.next_track(now=202.0)
        self.assertEqual(self.sm.radio_station_index, 1)
        self.assertEqual(self.sm.track_artist, "Radio TEDDY")
        self.assertIn(["loadfile", "https://stream.example.de/two.mp3", "replace"], self.commands[-3:])

        # Simulate stream drop -> schedules reconnect attempt 1/1
        self.current_status = PlaybackStatus(time_pos=0.0, duration=0.0, idle_active=True)
        self.sm.update(now=203.0)
        self.assertEqual(self.sm.radio_state, "connecting")
        self.assertEqual(self.sm._radio_reconnect_attempts, 1)

        # Advance past reconnect delay -> reloads stream
        self.sm.update(now=205.5)
        self.assertIn(["loadfile", "https://stream.example.de/two.mp3", "replace"], self.commands[-3:])

        # Second failure after max attempts -> error state, manual retry recovers
        self.sm.update(now=206.5)
        self.assertFalse(self.sm.is_playing)
        self.assertEqual(self.sm.radio_state, "error")
        self.assertIn("WLAN", self.sm.radio_error_message or "")

        self.current_status = PlaybackStatus(time_pos=2.0, duration=0.0, icy_title="Zurück live")
        self.sm.retry_radio_stream(now=207.0)
        self.assertTrue(self.sm.is_playing)
        self.sm.update(now=208.0)
        self.assertEqual(self.sm.radio_state, "live")

    def test_radio_disabled_and_statistics_behavior(self) -> None:
        self.sm.on_tag_placed("TAG_SINGLE", now=300.0)
        self.sm.update(now=301.0)
        self.sm.update(now=315.0)
        self.sm.on_tag_removed("TAG_SINGLE", now=316.0)
        self.sm.update(now=330.0)

        radio_album = self.scanner.get_album("TAG_SINGLE")
        assert radio_album is not None
        stats = self.stats.get_album_statistics(radio_album)
        self.assertEqual(stats.album_stats.play_count, 1)
        self.assertEqual(stats.album_stats.completed_count, 0)
        self.assertGreaterEqual(stats.album_stats.total_listen_seconds, 10.0)
        track_stats = next(iter(stats.tracks.values()))
        self.assertEqual(track_stats.completed_count, 0)
        self.assertEqual(track_stats.skipped_count, 0)
        self.assertEqual(track_stats.aborted_count, 0)

        self.config_manager.update({"radio": {"enabled": False}})
        self.sm.on_tag_placed("TAG_SINGLE", now=400.0)
        self.assertFalse(self.sm.is_playing)
        self.assertEqual(self.sm.get_screen_mode(now=400.0), ScreenMode.ERROR)
        self.assertIn("ausgeschaltet", self.sm.error_message or "")


class TestRadioTouchUI(unittest.TestCase):
    """Tests for PlayerScreen, TransportButtons, and ProgressBar in radio mode."""

    def test_single_station_hides_skip_buttons_and_error_retry_works(self) -> None:
        fake_pg = _build_fake_pygame()
        with patch.dict("sys.modules", {"pygame": fake_pg}):
            from jonibox.ui.screens.player_screen import PlayerScreen
            from jonibox.ui.widgets.progress_bar import ProgressBar
            from jonibox.ui.widgets.touch_button import TransportButtons

            # Ensure widgets use the patched pygame
            tb = TransportButtons()
            self.assertEqual(tb.handle_click(tb.btn_prev.center, show_skip_buttons=False), None)
            self.assertEqual(tb.handle_click(tb.btn_next.center, show_skip_buttons=False), None)
            self.assertEqual(tb.handle_click(tb.btn_play.center, show_skip_buttons=False), "play_pause")
            self.assertEqual(tb.handle_click(tb.btn_prev.center, show_skip_buttons=True), "prev")

            fake_pg.draw.circle.reset_mock()
            screen = MagicMock()
            tb.draw(screen, is_playing=True, tag_present=True, show_skip_buttons=False)
            self.assertEqual(fake_pg.draw.circle.call_count, 1)

            fake_pg.draw.circle.reset_mock()
            tb.draw(screen, is_playing=True, tag_present=True, show_skip_buttons=True)
            self.assertEqual(fake_pg.draw.circle.call_count, 3)

            pb = ProgressBar()
            pb.draw_live(screen, MagicMock(), elapsed_seconds=75.0, tag_present=True, radio_state="live")

            # PlayerScreen integration with StateMachine mock
            ps = PlayerScreen()
            ps.progress_bar.bar_hitbox = _FakeRect(400, 195, 360, 46)
            ps.transport_buttons.btn_prev = _FakeRect(420, 280, 80, 80)
            ps.transport_buttons.btn_play = _FakeRect(530, 270, 100, 100)
            ps.transport_buttons.btn_next = _FakeRect(660, 280, 80, 80)
            ps.RETRY_BUTTON_RECT = _FakeRect(435, 290, 290, 66)

            state = MagicMock()
            state.tag_present = True
            state.is_radio_active.return_value = True
            state.radio_state = "error"
            state.current_album = Album(
                tag_id="TAG_R",
                titel="Die Maus",
                interpret="WDR",
                files=[],
                cover=None,
                path="/tmp/maus",
                media_type="radio",
                stream_url="https://example.org/maus.mp3",
                stations=[RadioStation(name="Die Maus", stream_url="https://example.org/maus.mp3")],
            )
            ev = MagicMock()
            ev.type = fake_pg.MOUSEBUTTONDOWN
            ev.pos = ps.RETRY_BUTTON_RECT.center
            ps.handle_event(ev, state)
            state.retry_radio_stream.assert_called_once()

            # Single-station non-error ignores prev/next
            state.radio_state = "live"
            ev.pos = ps.transport_buttons.btn_next.center
            ps.handle_event(ev, state)
            state.next_track.assert_not_called()


class TestRadioAPIEndpoints(unittest.TestCase):
    """Tests for FastAPI radio upload, library listing, status, and statistics."""

    def setUp(self) -> None:
        self.tmpdir = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmpdir.cleanup)
        self.music_dir = os.path.join(self.tmpdir.name, "music")
        os.makedirs(self.music_dir, exist_ok=True)
        self.cfg = ConfigManager(config_path=os.path.join(self.tmpdir.name, "config.json"))
        self.cfg.save()
        self.scanner = LibraryScanner(self.music_dir)
        self.scanner.scan()
        self.audio = AudioEngine(socket_path=os.path.join(self.tmpdir.name, "mpvsock"))
        self.audio.send_command = lambda cmd, timeout=0.2: {"error": "success"}  # type: ignore[method-assign]
        self.audio.poll_status = lambda fallback_time_pos=0.0: PlaybackStatus(  # type: ignore[method-assign]
            time_pos=5.0,
            duration=0.0,
            icy_title="Maus-Song",
        )
        self.sm = StateMachine(self.cfg, self.scanner, self.audio)
        self.app = create_app(self.cfg, self.sm, self.scanner)
        self.client = TestClient(self.app)

    def test_upload_radio_zip_and_status_and_statistics(self) -> None:
        # Reject audio-less regular album upload
        bad_album_zip = _build_zip_bytes(
            {"Broken/album.json": json.dumps({"tag_id": "T_BAD", "titel": "Empty"}).encode("utf-8")}
        )
        res_bad = self.client.post(
            "/api/library/upload",
            files={"file": ("empty.zip", bad_album_zip, "application/zip")},
        )
        self.assertEqual(res_bad.status_code, 400)

        # Reject unsafe radio URL
        bad_radio_zip = _build_zip_bytes(
            {
                "Unsafe/album.json": json.dumps(
                    {"tag_id": "T_UNSAFE", "type": "radio", "titel": "Bad", "stream_url": "file:///x.mp3"}
                ).encode("utf-8")
            }
        )
        res_unsafe = self.client.post(
            "/api/library/upload",
            files={"file": ("bad_radio.zip", bad_radio_zip, "application/zip")},
        )
        self.assertEqual(res_unsafe.status_code, 400)

        # Accept valid audio-less radio ZIP
        radio_manifest = {
            "tag_id": "TAG_RADIO_API",
            "type": "radio",
            "titel": "Radio TEDDY",
            "interpret": "Kinderradio",
            "stream_url": "https://stream.radioteddy.de/live.mp3",
            "stations": [
                {
                    "name": "Radio TEDDY",
                    "stream_url": "https://stream.radioteddy.de/live.mp3",
                    "subtitle": "Hits",
                }
            ],
        }
        radio_zip = _build_zip_bytes(
            {
                "Radio_TEDDY/album.json": json.dumps(radio_manifest).encode("utf-8"),
                "Radio_TEDDY/cover.jpg": b"JPG",
            }
        )
        res_ok = self.client.post(
            "/api/library/upload",
            files={"file": ("radio.zip", radio_zip, "application/zip")},
        )
        self.assertEqual(res_ok.status_code, 200)
        uploaded = res_ok.json()["album"]
        self.assertEqual(uploaded["type"], "radio")
        self.assertEqual(uploaded["station_count"], 1)

        lib_res = self.client.get("/api/library")
        self.assertEqual(lib_res.status_code, 200)
        self.assertEqual(lib_res.json()["albums"][0]["media_type"], "radio")

        self.sm.on_tag_placed("TAG_RADIO_API", now=100.0)
        self.sm.update(now=101.0)
        self.sm.update(now=115.0)
        status_res = self.client.get("/api/status").json()
        self.assertEqual(status_res["media_type"], "radio")
        self.assertTrue(status_res["is_live"])
        self.assertEqual(status_res["radio_state"], "live")
        self.assertEqual(status_res["playback"]["station_name"], "Radio TEDDY")

        stats_res = self.client.get("/api/library/statistics").json()
        self.assertEqual(stats_res["summary"]["total_album_plays"], 1)
        self.assertEqual(stats_res["summary"]["total_track_plays"], 0)
        self.assertEqual(stats_res["summary"]["total_album_completions"], 0)


class TestRadioBrowserAndManagerPipeline(unittest.TestCase):
    """Tests for radio_browser.py and SpotifyImporter radio packaging/staging."""

    def test_curated_presets_and_playlist_resolution(self) -> None:
        self.assertGreaterEqual(len(CURATED_KIDS_PRESETS), 4)
        for preset in CURATED_KIDS_PRESETS:
            self.assertTrue(is_valid_stream_url(preset.stream_url))

        pls_body = "[playlist]\nNumberOfEntries=1\nFile1=https://cdn.example.de/live.mp3\n"
        self.assertEqual(
            resolve_playlist_url("https://example.de/stream.pls", pls_body),
            "https://cdn.example.de/live.mp3",
        )
        m3u_body = "#EXTM3U\nhttps://cdn.example.de/audio.aac\n"
        self.assertEqual(
            resolve_playlist_url("https://example.de/stream.m3u", m3u_body),
            "https://cdn.example.de/audio.aac",
        )
        hls_body = "#EXTM3U\n#EXTINF:6,\nseg1.ts\n"
        self.assertIsNone(resolve_playlist_url("https://example.de/live.m3u8", hls_body))

    def test_search_radio_browser_and_stream_check_mocked(self) -> None:
        mock_session = MagicMock()
        search_resp = MagicMock()
        search_resp.json.return_value = [
            {
                "name": "WDR MausLive",
                "url_resolved": "https://wdr.example.de/maus.mp3",
                "tags": "kinder,wdr",
                "countrycode": "DE",
                "codec": "mp3",
                "bitrate": 128,
            },
            {
                "name": "Unsafe",
                "url_resolved": "file:///etc/passwd",
            },
        ]
        mock_session.get.return_value = search_resp
        results = search_radio_browser("Maus", session=mock_session)
        self.assertEqual(len(results), 1)
        self.assertEqual(results[0].name, "WDR MausLive")

        # test_radio_stream valid audio response
        stream_resp = MagicMock()
        stream_resp.status_code = 200
        stream_resp.url = "https://wdr.example.de/maus.mp3"
        stream_resp.headers = {"content-type": "audio/mpeg", "icy-name": "MausLive", "icy-br": "128"}
        mock_session.get.return_value = stream_resp
        ok_res = test_radio_stream("https://wdr.example.de/maus.mp3", session=mock_session)
        self.assertTrue(ok_res.reachable)
        self.assertEqual(ok_res.icy_name, "MausLive")
        self.assertEqual(ok_res.bitrate, 128)

        # Reject HTML page
        html_resp = MagicMock()
        html_resp.status_code = 200
        html_resp.url = "https://example.de/"
        html_resp.headers = {"content-type": "text/html; charset=utf-8"}
        mock_session.get.return_value = html_resp
        bad_res = test_radio_stream("https://example.de/", session=mock_session)
        self.assertFalse(bad_res.reachable)
        self.assertIn("Webseite", bad_res.error_message or "")

        # Reject invalid scheme
        scheme_res = test_radio_stream("file:///tmp/a.mp3")
        self.assertFalse(scheme_res.reachable)

    def test_stream_check_redirect_vs_playlist_and_friendly_errors(self) -> None:
        mock_session = MagicMock()

        # Direct audio stream with HTTP redirect keeps resolved_from_playlist=False
        redirect_resp = MagicMock()
        redirect_resp.status_code = 200
        redirect_resp.url = "https://cdn.example.de/live.mp3?token=shortlived"
        redirect_resp.headers = {"content-type": "audio/mpeg", "icy-name": "TOGGO", "icy-br": "192"}
        mock_session.get.return_value = redirect_resp
        redirect_res = test_radio_stream("https://radio.toggo.de/live/mp3-192", session=mock_session)
        self.assertTrue(redirect_res.reachable)
        self.assertEqual(redirect_res.resolved_url, "https://cdn.example.de/live.mp3?token=shortlived")
        self.assertFalse(redirect_res.resolved_from_playlist)

        # Playlist (.pls) unwrapping sets resolved_from_playlist=True
        pls_resp = MagicMock()
        pls_resp.status_code = 200
        pls_resp.url = "https://example.de/listen.pls"
        pls_resp.headers = {"content-type": "audio/x-scpls"}
        pls_resp.iter_content.return_value = iter(
            [b"[playlist]\nNumberOfEntries=1\nFile1=https://cdn.example.de/direct.mp3\n"]
        )
        mock_session.get.return_value = pls_resp
        pls_res = test_radio_stream("https://example.de/listen.pls", session=mock_session)
        self.assertTrue(pls_res.reachable)
        self.assertTrue(pls_res.resolved_from_playlist)
        self.assertEqual(pls_res.resolved_url, "https://cdn.example.de/direct.mp3")

        # Concise German error messages without raw HTTPSConnectionPool noise
        mock_session.get.side_effect = requests.exceptions.Timeout("read timed out")
        timeout_res = test_radio_stream("https://example.de/slow.mp3", session=mock_session)
        self.assertFalse(timeout_res.reachable)
        self.assertIn("Zeitüberschreitung", timeout_res.error_message or "")
        self.assertNotIn("HTTPSConnectionPool", timeout_res.error_message or "")

        mock_session.get.side_effect = requests.exceptions.SSLError(
            "HTTPSConnectionPool(host='stream.radioteddy.de', port=443): Max retries exceeded"
        )
        ssl_res = test_radio_stream("https://stream.radioteddy.de/live.mp3", session=mock_session)
        self.assertFalse(ssl_res.reachable)
        self.assertIn("SSL/TLS-Fehler", ssl_res.error_message or "")
        self.assertNotIn("HTTPSConnectionPool", ssl_res.error_message or "")

        mock_session.get.side_effect = requests.exceptions.ConnectionError(
            "HTTPSConnectionPool(host='toggoradio.hoerradar.de', port=443): "
            "Max retries exceeded (Caused by NameResolutionError: getaddrinfo failed)"
        )
        dns_res = test_radio_stream("https://toggoradio.hoerradar.de/stream", session=mock_session)
        self.assertFalse(dns_res.reachable)
        self.assertIn("DNS-Fehler", dns_res.error_message or "")
        self.assertNotIn("HTTPSConnectionPool", dns_res.error_message or "")

    def test_importer_radio_staging_and_live_upload(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            pi_music = os.path.join(tmpdir, "pi_music")
            staging_dir = os.path.join(tmpdir, "staging")
            os.makedirs(pi_music, exist_ok=True)
            cfg = ConfigManager(config_path=os.path.join(tmpdir, "cfg.json"))
            cfg.save()
            scanner = LibraryScanner(pi_music)
            audio = AudioEngine(socket_path=os.path.join(tmpdir, "sock"))
            sm = StateMachine(cfg, scanner, audio)
            server = APIServer(cfg, sm, scanner, host="127.0.0.1", port=0)
            self.assertTrue(server.start(startup_timeout=3.0))
            try:
                transport = LocalNetworkTransport(
                    host="127.0.0.1",
                    port=server.bound_port,
                    timeout=5.0,
                )
                importer = SpotifyImporter(transport=transport, staging_dir=staging_dir)

                staged = importer.prepare_radio_locally(
                    stream_url="https://wdr.example.de/maus.mp3",
                    title_override="Die Maus",
                    artist_override="WDR",
                )
                self.assertTrue(staged.success)
                self.assertEqual(staged.media_type, "radio")
                self.assertEqual(staged.deploy_method, "staged")
                assert staged.local_package_path is not None
                self.assertTrue(os.path.isfile(os.path.join(staged.local_package_path, "cover.jpg")))

                prepared = importer.list_prepared_albums()
                self.assertEqual(len(prepared), 1)
                self.assertTrue(prepared[0].is_radio)

                deployed = importer.deploy_prepared_album(
                    prepared[0].folder_name,
                    tag_id="TAG_PREPARED_RADIO",
                    deploy_mode="rest",
                )
                self.assertTrue(deployed.success)
                self.assertEqual(deployed.media_type, "radio")
                self.assertIn("TAG_PREPARED_RADIO", scanner.get_all_albums())

                # Direct radio upload without NFC tag_id must succeed as unassigned
                unassigned_radio = importer.run_radio_import_pipeline(
                    stream_url="https://radio.toggo.de/live/mp3-192",
                    tag_id="",
                    title_override="TOGGO Ohne Kachel",
                    artist_override="Super RTL",
                    deploy_mode="rest",
                )
                self.assertTrue(unassigned_radio.success, unassigned_radio.error_message)
                self.assertEqual(unassigned_radio.tag_id, "")
                self.assertEqual(unassigned_radio.media_type, "radio")
                self.assertIsNone(scanner.get_album(""))
                found_unassigned_radio = scanner.find_album(unassigned_radio.folder_name)
                self.assertIsNotNone(found_unassigned_radio)
                assert found_unassigned_radio is not None
                self.assertFalse(found_unassigned_radio.assigned)
                self.assertTrue(found_unassigned_radio.is_radio)

                # Direct local folder upload without NFC tag_id must also succeed
                local_album_dir = os.path.join(tmpdir, "local_album")
                os.makedirs(local_album_dir, exist_ok=True)
                with open(os.path.join(local_album_dir, "01 - Lied.mp3"), "wb") as handle:
                    handle.write(b"ID3DATA")
                unassigned_local = importer.run_local_import_pipeline(
                    local_dir=local_album_dir,
                    tag_id="",
                    title_override="Lokales Album Ohne Kachel",
                    artist_override="Tester",
                    deploy_mode="rest",
                )
                self.assertTrue(unassigned_local.success, unassigned_local.error_message)
                self.assertEqual(unassigned_local.tag_id, "")
                self.assertIsNone(scanner.get_album(""))
                found_unassigned_local = scanner.find_album(unassigned_local.folder_name)
                self.assertIsNotNone(found_unassigned_local)
                assert found_unassigned_local is not None
                self.assertFalse(found_unassigned_local.assigned)

                transport.close()
            finally:
                server.stop(timeout=3.0)


class TestManagerRadioViewsAndApp(unittest.TestCase):
    """Headless CustomTkinter tests for JoniBoxManager views and app in radio mode."""

    def setUp(self) -> None:
        self.tmpdir = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmpdir.cleanup)
        try:
            self.root = ctk.CTk()
            self.root.withdraw()
        except Exception as exc:
            self.skipTest(f"Tkinter/CustomTkinter display unavailable: {exc}")

    def tearDown(self) -> None:
        if hasattr(self, "root") and self.root is not None:
            try:
                self.root.update_idletasks()
            except Exception:
                pass
            try:
                self.root.destroy()
            except Exception:
                pass
        gc.collect()

    def test_importer_dashboard_statistics_and_settings_views_radio_support(self) -> None:
        importer_view = SpotifyImporterView(self.root)
        importer_view.set_source_mode("radio")
        self.assertEqual(importer_view.get_source_mode(), "radio")
        importer_view.apply_radio_preset(CURATED_KIDS_PRESETS[0])
        self.assertEqual(importer_view.get_radio_stream_url(), CURATED_KIDS_PRESETS[0].stream_url)
        self.assertEqual(len(importer_view.get_radio_stations()), 1)

        importer_view.add_current_station_to_list()
        importer_view.set_radio_stream_url("https://example.org/second.mp3")
        importer_view.title_entry.delete(0, "end")
        importer_view.title_entry.insert(0, "Zweiter Sender")
        importer_view.add_current_station_to_list()
        self.assertEqual(len(importer_view.get_radio_stations()), 2)
        self.assertIn("Multi-Sender-Kachel", importer_view.radio_stations_hint_label.cget("text"))

        importer_view.display_radio_search_results(
            [RadioStationPreset(name="KIRAKA", stream_url="https://example.org/kiraka.mp3")]
        )
        importer_view.apply_selected_radio_result()
        self.assertEqual(importer_view.get_radio_stream_url(), "https://example.org/kiraka.mp3")

        importer_view.update_prepared_albums_list(
            [
                PreparedAlbumEntry(
                    folder_name="Die_Maus",
                    folder_path=os.path.join(self.tmpdir.name, "Die_Maus"),
                    titel="Die Maus",
                    interpret="WDR",
                    media_type="radio",
                    station_count=1,
                )
            ]
        )
        importer_view.update_library_list(
            [
                {
                    "id": "Die_Maus",
                    "titel": "Die Maus",
                    "interpret": "WDR",
                    "tag_id": "T1",
                    "media_type": "radio",
                    "station_count": 1,
                    "track_count": 0,
                }
            ]
        )

        dashboard = StatusDashboardView(self.root)
        radio_status = DeviceStatus.from_dict(
            {
                "screen_mode": "playing",
                "is_playing": True,
                "tag_present": True,
                "current_tag": "T1",
                "media_type": "radio",
                "is_live": True,
                "radio_state": "live",
                "station_name": "Die Maus",
                "station_index": 0,
                "station_count": 1,
                "playback": {
                    "track_title": "Aktuelles Kinderlied",
                    "track_artist": "Die Maus",
                    "track_album": "Die Maus",
                    "time_pos": 85.0,
                    "duration": 0.0,
                },
            }
        )
        dashboard.update_status(radio_status)
        self.assertIn("LIVE", dashboard.mode_badge_label.cget("text"))
        self.assertIn("LIVE", dashboard.time_label.cget("text"))
        self.assertNotIn("/ 00:00", dashboard.time_label.cget("text"))

        stats_view = StatisticsDashboardView(self.root)
        overview = LibraryStatisticsOverview.from_dict(
            {
                "albums": [
                    {
                        "id": "Die_Maus",
                        "folder": "Die_Maus",
                        "tag_id": "T1",
                        "titel": "Die Maus",
                        "interpret": "WDR",
                        "type": "radio",
                        "media_type": "radio",
                        "station_count": 1,
                        "album_stats": {"play_count": 3, "completed_count": 0, "total_listen_seconds": 120.0},
                        "tracks": {"Die Maus": {"track_index": 0, "play_count": 3, "total_listen_seconds": 120.0}},
                    }
                ]
            }
        )
        stats_view.update_statistics(overview)
        self.assertIn("Webradio", stats_view.selected_album_summary_label.cget("text"))

        settings_view = SettingsView(self.root)
        settings_view.load_from_config(JoniBoxConfig.from_dict({"radio": {"enabled": False}}))
        payload = settings_view.build_settings_payload()
        self.assertFalse(payload["radio"]["enabled"])

    def test_app_radio_search_test_and_prepare_flow(self) -> None:
        transport = MagicMock()
        transport.host = "127.0.0.1"
        transport.port = 8080
        transport.api_token = ""
        importer = SpotifyImporter(transport=transport, staging_dir=self.tmpdir.name)
        app = JoniBoxManagerApp(
            transport=transport,
            importer=importer,
            auto_connect=False,
            confirm_actions=False,
        )
        try:
            with patch(
                "jonibox_manager.ui.app.search_radio_browser",
                return_value=[RadioStationPreset(name="TEDDY", stream_url="https://example.org/t.mp3")],
            ):
                found = app.search_radio_stations_now("Teddy")
                self.assertEqual(len(found), 1)

            with patch(
                "jonibox_manager.ui.app.test_radio_stream",
                return_value=MagicMock(
                    reachable=True,
                    resolved_url="https://example.org/t.mp3",
                    content_type="audio/mpeg",
                    icy_name="TEDDY",
                    bitrate=192,
                    error_message=None,
                ),
            ):
                res = app.test_radio_stream_now("https://example.org/t.mp3")
                self.assertTrue(res.reachable)

            staged = app.prepare_album_locally_now(
                source_mode="radio",
                radio_stream_url="https://example.org/t.mp3",
                title_override="TEDDY",
                artist_override="Kinderradio",
            )
            self.assertIsNotNone(staged)
            assert staged is not None
            self.assertTrue(staged.success)
            self.assertEqual(staged.media_type, "radio")

            # Redirected direct stream URL must NOT overwrite stable URL in UI
            app.spotify_importer_view.set_radio_stream_url("https://radio.toggo.de/live/mp3-192")
            with patch(
                "jonibox_manager.ui.app.test_radio_stream",
                return_value=StreamCheckResult(
                    reachable=True,
                    resolved_url="https://cdn.example.de/live.mp3?token=abc",
                    content_type="audio/mpeg",
                    icy_name="TOGGO",
                    bitrate=192,
                    resolved_from_playlist=False,
                ),
            ):
                redirect_chk = app.test_radio_stream_now("https://radio.toggo.de/live/mp3-192")
                self.assertTrue(redirect_chk.reachable)
                self.assertEqual(
                    app.spotify_importer_view.get_radio_stream_url(),
                    "https://radio.toggo.de/live/mp3-192",
                )

            # Playlist URL SHOULD be unwrapped into the Stream-URL field
            app.spotify_importer_view.set_radio_stream_url("https://example.de/listen.pls")
            with patch(
                "jonibox_manager.ui.app.test_radio_stream",
                return_value=StreamCheckResult(
                    reachable=True,
                    resolved_url="https://cdn.example.de/direct.mp3",
                    content_type="audio/x-scpls",
                    resolved_from_playlist=True,
                ),
            ):
                pls_chk = app.test_radio_stream_now("https://example.de/listen.pls")
                self.assertTrue(pls_chk.reachable)
                self.assertEqual(
                    app.spotify_importer_view.get_radio_stream_url(),
                    "https://cdn.example.de/direct.mp3",
                )
        finally:
            app.destroy()
            gc.collect()
