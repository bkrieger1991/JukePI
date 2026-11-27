"""Comprehensive unit and integration tests for Milestone 7: Web Radio Tiles."""

import io
import json
import os
import tempfile
import unittest
from unittest.mock import MagicMock, patch
import zipfile

from fastapi.testclient import TestClient

from jonibox.api.server import create_app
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

if __name__ == "__main__":
    unittest.main()
