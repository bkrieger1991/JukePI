"""Comprehensive unit tests for Milestone 8/9: Interactive Track & Station List."""

from datetime import datetime
import importlib
import json
import os
import sys
import tempfile
import types
import unittest
from unittest.mock import MagicMock, patch

from jonibox.audio_engine import AudioEngine, PlaybackStatus
from jonibox.config_manager import ConfigManager
from jonibox.library_scanner import (
    Album,
    LibraryScanner,
    RadioStation,
    TrackMetadata,
    build_album_tracks,
    derive_track_title_from_filename,
)
from jonibox.state_machine import ScreenMode, StateMachine
from jonibox.statistics_manager import StatisticsManager
from jonibox_manager.models import SpotifyTrackPreview
from jonibox_manager.spotify_importer import SpotifyImporter
from tests.test_milestone2 import _FakeRect, _build_fake_pygame


def _create_album_dir(
    root_dir: str,
    folder_name: str,
    tag_id: str,
    titel: str,
    filenames: list[str],
    interpret: str = "Künstler",
    audiobook: bool = False,
    tracks_meta: list[dict] | None = None,
) -> str:
    """Create a temporary album or audiobook folder with dummy audio files."""
    album_dir = os.path.join(root_dir, folder_name)
    os.makedirs(album_dir, exist_ok=True)
    manifest: dict = {
        "tag_id": tag_id,
        "titel": titel,
        "interpret": interpret,
        "audiobook": audiobook,
    }
    if tracks_meta is not None:
        manifest["tracks"] = tracks_meta
    with open(os.path.join(album_dir, "album.json"), "w", encoding="utf-8") as handle:
        json.dump(manifest, handle)
    for name in filenames:
        with open(os.path.join(album_dir, name), "wb") as handle:
            handle.write(b"ID3")
    return album_dir


def _create_radio_dir(
    root_dir: str,
    folder_name: str,
    tag_id: str,
    titel: str,
    stations: list[dict[str, str]],
) -> str:
    """Create a temporary single- or multi-station web radio directory."""
    radio_dir = os.path.join(root_dir, folder_name)
    os.makedirs(radio_dir, exist_ok=True)
    payload = {
        "tag_id": tag_id,
        "type": "radio",
        "titel": titel,
        "interpret": "Kinderradio",
        "stream_url": stations[0]["stream_url"],
        "stations": stations,
    }
    with open(os.path.join(radio_dir, "album.json"), "w", encoding="utf-8") as handle:
        json.dump(payload, handle)
    return radio_dir


class TestTrackMetadataAndScanner(unittest.TestCase):
    """Tests for filename-to-title fallback and optional album.json tracks parsing."""

    def test_derive_track_title_from_filename_strips_prefixes_and_extensions(self) -> None:
        self.assertEqual(
            derive_track_title_from_filename("01 - Die Reise beginnt.mp3"),
            "Die Reise beginnt",
        )
        self.assertEqual(
            derive_track_title_from_filename("02_Das_Geheimnis.ogg"),
            "Das_Geheimnis",
        )
        self.assertEqual(
            derive_track_title_from_filename("03. Kapitel Drei.flac"),
            "Kapitel Drei",
        )
        self.assertEqual(
            derive_track_title_from_filename("Intro.wav"),
            "Intro",
        )

    def test_library_scanner_prefers_album_json_tracks_and_falls_back_gracefully(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            _create_album_dir(
                tmpdir,
                "Hörspiel",
                "TAG_HB",
                "Die drei ???",
                ["01 - Fund.mp3", "02 - Villa.mp3", "03 - Finale.mp3"],
                audiobook=True,
                tracks_meta=[
                    {"file": "01 - Fund.mp3", "title": "Ein rätselhafter Fund", "duration": 225},
                    {"file": "02 - Villa.mp3", "title": "Die alte Villa", "duration": 310},
                ],
            )
            _create_album_dir(
                tmpdir,
                "SingleTrack",
                "TAG_ONE",
                "Einzelstück",
                ["01 - Solo.mp3"],
            )

            scanner = LibraryScanner(tmpdir)
            library = scanner.scan()

            hb = library["TAG_HB"]
            self.assertEqual(hb.item_count, 3)
            self.assertTrue(hb.has_track_list)
            self.assertEqual(hb.tracks[0].title, "Ein rätselhafter Fund")
            self.assertEqual(hb.tracks[0].duration, 225.0)
            self.assertEqual(hb.tracks[1].title, "Die alte Villa")
            self.assertEqual(hb.tracks[2].title, "Finale")
            self.assertEqual(hb.tracks[2].duration, 0.0)

            single = library["TAG_ONE"]
            self.assertEqual(single.item_count, 1)
            self.assertFalse(single.has_track_list)

    def test_build_album_tracks_preserves_order_for_existing_albums(self) -> None:
        tracks = build_album_tracks(["/music/01 - A.mp3", "/music/02 - B.mp3"])
        self.assertEqual([t.file for t in tracks], ["01 - A.mp3", "02 - B.mp3"])
        self.assertEqual([t.title for t in tracks], ["A", "B"])


class TestAudioEngineAndStateMachineSelectTrack(unittest.TestCase):
    """Tests for AudioEngine.select_track and StateMachine.select_track across tile types."""

    def setUp(self) -> None:
        self.tmpdir = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmpdir.cleanup)
        self.music_dir = os.path.join(self.tmpdir.name, "music")
        os.makedirs(self.music_dir, exist_ok=True)
        self.cfg = ConfigManager(config_path=os.path.join(self.tmpdir.name, "config.json"))
        self.cfg.save()

        _create_album_dir(
            self.music_dir,
            "MusikAlbum",
            "TAG_ALBUM",
            "Kinderhits",
            ["01 - Sonne.mp3", "02 - Mond.mp3", "03 - Sterne.mp3"],
            tracks_meta=[
                {"file": "01 - Sonne.mp3", "title": "Sonnenschein", "duration": 180},
                {"file": "02 - Mond.mp3", "title": "Mondlicht", "duration": 200},
                {"file": "03 - Sterne.mp3", "title": "Sternenstaub", "duration": 210},
            ],
        )
        _create_album_dir(
            self.music_dir,
            "Hoerbuch",
            "TAG_BOOK",
            "Abenteuerbuch",
            ["01 - Teil 1.mp3", "02 - Teil 2.mp3", "03 - Teil 3.mp3"],
            audiobook=True,
        )
        _create_radio_dir(
            self.music_dir,
            "RadioMix",
            "TAG_RADIO",
            "Kinder-Radio Mix",
            stations=[
                {"name": "MausLive", "stream_url": "https://example.org/s1.mp3", "subtitle": "Show 1"},
                {"name": "Radio TEDDY", "stream_url": "https://example.org/s2.mp3", "subtitle": "Hits"},
                {"name": "KIRAKA", "stream_url": "https://example.org/s3.mp3", "subtitle": "Geschichten"},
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
        self.audio.poll_status = lambda fallback_time_pos=0.0: PlaybackStatus(  # type: ignore[method-assign]
            time_pos=1.0,
            duration=180.0,
            playlist_pos=0,
            icy_title="Live Song",
        )
        self.stats = StatisticsManager()
        self.sm = StateMachine(self.cfg, self.scanner, self.audio, statistics_manager=self.stats)

    def test_audio_engine_select_track_clamps_and_unpauses(self) -> None:
        self.commands.clear()
        self.assertTrue(self.audio.select_track(99, playlist_count=4))
        self.assertIn(["set_property", "playlist-pos", 3], self.commands)
        self.assertIn(["set_property", "pause", False], self.commands)

        self.commands.clear()
        self.assertTrue(self.audio.select_track(-5, playlist_count=4))
        self.assertIn(["set_property", "playlist-pos", 0], self.commands)

    def test_select_track_on_album_audiobook_and_multi_station_radio(self) -> None:
        # Locked / IDLE before placing a tag
        self.assertFalse(self.sm.select_track(1, now=10.0))

        # Regular album selection
        self.sm.on_tag_placed("TAG_ALBUM", now=100.0)
        self.sm.time_pos = 35.0
        self.sm.duration = 180.0
        # Accumulate >10s so skip metric records cleanly
        self.sm.update(now=115.0)
        self.commands.clear()

        self.assertTrue(self.sm.select_track(2, now=116.0))
        self.assertIn(["set_property", "playlist-pos", 2], self.commands)
        self.assertIn(["set_property", "pause", False], self.commands)
        self.assertEqual(self.sm.saved_track_index, 2)
        self.assertEqual(self.sm.saved_time_pos, 0.0)
        self.assertEqual(self.sm.time_pos, 0.0)
        self.assertEqual(self.sm.track_title, "Sternenstaub")
        self.assertEqual(self.sm.duration, 210.0)

        album = self.scanner.get_album("TAG_ALBUM")
        assert album is not None
        album_stats = self.stats.get_album_statistics(album)
        self.assertEqual(album_stats.tracks["01 - Sonne.mp3"].skipped_count, 1)

        # Audiobook selection persists new chapter immediately
        self.sm.on_tag_placed("TAG_BOOK", now=200.0)
        self.assertTrue(self.sm.select_track(1, now=205.0))
        self.assertEqual(self.sm.saved_track_index, 1)
        self.assertEqual(self.sm.saved_time_pos, 0.0)
        reloaded = LibraryScanner(self.music_dir).scan()["TAG_BOOK"]
        self.assertEqual(reloaded.saved_track_index, 1)
        self.assertEqual(reloaded.saved_time_pos, 0.0)

        # Multi-station radio selection
        self.sm.on_tag_placed("TAG_RADIO", now=300.0)
        self.sm.update(now=301.0)
        self.assertEqual(self.sm.radio_state, "live")
        self.commands.clear()

        # Selecting the currently live station does not interrupt the stream
        self.assertTrue(self.sm.select_track(0, now=302.0))
        self.assertEqual(self.commands, [])

        # Selecting another station switches immediately via load_stream
        self.assertTrue(self.sm.select_track(2, now=303.0))
        self.assertEqual(self.sm.radio_station_index, 2)
        self.assertEqual(self.sm.track_artist, "KIRAKA")
        self.assertIn(["loadfile", "https://example.org/s3.mp3", "replace"], self.commands)

    def test_select_track_respects_grace_period_and_bedtime_lock(self) -> None:
        self.sm.on_tag_placed("TAG_ALBUM", now=100.0)
        self.sm.on_tag_removed("TAG_ALBUM", now=105.0)
        self.assertFalse(self.sm.select_track(1, now=106.0))

        self.cfg.update(
            {
                "usage_limits": {
                    "enabled": True,
                    "morning_start": "07:00",
                    "evening_end": "20:00",
                }
            }
        )
        bedtime_ts = datetime(2026, 11, 18, 20, 30).timestamp()
        self.sm.on_tag_placed("TAG_ALBUM", now=bedtime_ts)
        self.assertEqual(self.sm.get_screen_mode(now=bedtime_ts), ScreenMode.BEDTIME)
        self.assertFalse(self.sm.select_track(1, now=bedtime_ts))


class TestTrackListOverlayAndPlayerScreen(unittest.TestCase):
    """Tests for PlayerScreen list trigger button and TrackListOverlay touch interactions."""

    def _load_ui_with_fake_pg(self):
        fake_pg = _build_fake_pygame()
        with patch.dict("sys.modules", {"pygame": fake_pg}):
            import jonibox.ui.widgets.track_list_overlay as overlay_mod
            import jonibox.ui.screens.player_screen as player_mod
            import jonibox.ui.renderer as renderer_mod

            importlib.reload(overlay_mod)
            importlib.reload(player_mod)
            importlib.reload(renderer_mod)
            return fake_pg, overlay_mod, player_mod, renderer_mod

    def _make_state_mock(self, album: Album, track_index: int = 0, radio_index: int = 0) -> MagicMock:
        state = MagicMock()
        state.tag_present = True
        state.current_tag = album.tag_id
        state.current_album = album
        state.saved_track_index = track_index
        state.radio_station_index = radio_index
        state.is_radio_active.return_value = album.is_radio
        state.radio_state = "live" if album.is_radio else None
        state.error_message = None
        state.is_bedtime.return_value = False
        state.get_screen_mode.return_value = ScreenMode.PLAYING
        state.duration = 180.0
        state.time_pos = 12.0
        state.volume_val = 40.0
        state.is_playing = True
        state.track_artist = album.interpret
        state.track_title = "Track 1"
        state.track_album = album.titel
        return state

    def test_trigger_button_labels_and_visibility_rules(self) -> None:
        fake_pg, _overlay_mod, player_mod, _renderer_mod = self._load_ui_with_fake_pg()
        with patch.dict("sys.modules", {"pygame": fake_pg}):
            ps = player_mod.PlayerScreen()

            album_multi = Album(
                tag_id="T_ALB",
                titel="Musik",
                interpret="Band",
                files=[f"/m/{i:02d} - Lied {i}.mp3" for i in range(1, 5)],
                cover=None,
                path="/m",
            )
            st_album = self._make_state_mock(album_multi, track_index=1)
            self.assertTrue(ps._should_show_track_list_button(st_album))
            self.assertEqual(ps.get_track_list_button_label(st_album), "≡ Titel (2 / 4)")

            audiobook_multi = Album(
                tag_id="T_HB",
                titel="Hörbuch",
                interpret="Sprecher",
                files=[f"/m/{i:02d} - Kap {i}.mp3" for i in range(1, 11)],
                cover=None,
                path="/m",
                audiobook=True,
            )
            st_book = self._make_state_mock(audiobook_multi, track_index=4)
            self.assertEqual(ps.get_track_list_button_label(st_book), "≡ Kapitel (5 / 10)")

            radio_multi = Album(
                tag_id="T_RM",
                titel="Mix",
                interpret="Radio",
                files=[],
                cover=None,
                path="/m",
                media_type="radio",
                stations=[
                    RadioStation(name="S1", stream_url="https://a.de/1.mp3"),
                    RadioStation(name="S2", stream_url="https://a.de/2.mp3"),
                ],
            )
            st_radio_multi = self._make_state_mock(radio_multi, radio_index=1)
            self.assertTrue(ps._should_show_track_list_button(st_radio_multi))
            self.assertEqual(ps.get_track_list_button_label(st_radio_multi), "≡ Sender (2 / 2)")

            # Error state hides button
            st_radio_multi.radio_state = "error"
            self.assertFalse(ps._should_show_track_list_button(st_radio_multi))

            # Single-track and single-station hide button
            album_single = Album(
                tag_id="T_ONE",
                titel="Solo",
                interpret="Art",
                files=["/m/01 - Solo.mp3"],
                cover=None,
                path="/m",
            )
            self.assertFalse(ps._should_show_track_list_button(self._make_state_mock(album_single)))

            radio_single = Album(
                tag_id="T_RS",
                titel="Maus",
                interpret="WDR",
                files=[],
                cover=None,
                path="/m",
                media_type="radio",
                stations=[RadioStation(name="Maus", stream_url="https://a.de/maus.mp3")],
            )
            self.assertFalse(ps._should_show_track_list_button(self._make_state_mock(radio_single)))

    def test_overlay_open_autoscroll_tap_drag_paging_and_autoclose(self) -> None:
        fake_pg, _overlay_mod, player_mod, _renderer_mod = self._load_ui_with_fake_pg()
        with patch.dict("sys.modules", {"pygame": fake_pg}):
            ps = player_mod.PlayerScreen()
            long_book = Album(
                tag_id="T_LONG",
                titel="Langes Hörbuch",
                interpret="Autor",
                files=[f"/m/{i:02d} - Kapitel {i}.mp3" for i in range(1, 21)],
                cover=None,
                path="/m",
                audiobook=True,
                tracks=[
                    TrackMetadata(file=f"{i:02d} - Kapitel {i}.mp3", title=f"Kapitel {i}", duration=120)
                    for i in range(1, 21)
                ],
            )
            state = self._make_state_mock(long_book, track_index=10)

            # Tap trigger button -> opens overlay & scrolls near active chapter (index 10)
            ps.handle_event(
                types.SimpleNamespace(
                    type=fake_pg.MOUSEBUTTONDOWN,
                    pos=ps.TRACK_LIST_BUTTON_RECT.center,
                ),
                state,
            )
            self.assertTrue(ps.is_track_list_open)
            self.assertGreater(ps.track_list_overlay.scroll_offset, 0.0)

            # Draw overlay cleanly
            fonts = {
                "huge": MagicMock(),
                "title": MagicMock(),
                "med": MagicMock(),
                "small": MagicMock(),
            }
            screen = MagicMock()
            screen.get_clip.return_value = None
            ps.draw(screen, fonts, state, now=100.0)

            # Page Up & Page Down buttons change scroll_offset without selecting rows
            start_offset = ps.track_list_overlay.scroll_offset
            ps.handle_event(
                types.SimpleNamespace(
                    type=fake_pg.MOUSEBUTTONDOWN,
                    pos=ps.track_list_overlay.PAGE_UP_RECT.center,
                ),
                state,
            )
            self.assertLess(ps.track_list_overlay.scroll_offset, start_offset)
            state.select_track.assert_not_called()

            after_up = ps.track_list_overlay.scroll_offset
            ps.handle_event(
                types.SimpleNamespace(
                    type=fake_pg.MOUSEBUTTONDOWN,
                    pos=ps.track_list_overlay.PAGE_DOWN_RECT.center,
                ),
                state,
            )
            self.assertGreater(ps.track_list_overlay.scroll_offset, after_up)
            state.select_track.assert_not_called()

            # Drag exceeding DRAG_THRESHOLD_PX scrolls and does NOT select a row on release
            ps.track_list_overlay.scroll_offset = 0.0
            drag_x = ps.track_list_overlay.VIEWPORT_RECT.x + 120
            drag_start_y = ps.track_list_overlay.VIEWPORT_RECT.y + 180
            ps.handle_event(
                types.SimpleNamespace(type=fake_pg.MOUSEBUTTONDOWN, pos=(drag_x, drag_start_y)),
                state,
            )
            ps.handle_event(
                types.SimpleNamespace(type=fake_pg.MOUSEMOTION, pos=(drag_x, drag_start_y - 70)),
                state,
            )
            ps.handle_event(
                types.SimpleNamespace(type=fake_pg.MOUSEBUTTONUP, pos=(drag_x, drag_start_y - 70)),
                state,
            )
            self.assertGreater(ps.track_list_overlay.scroll_offset, 0.0)
            self.assertTrue(ps.is_track_list_open)
            state.select_track.assert_not_called()

            # Simple tap on first visible row selects it and auto-closes overlay
            ps.track_list_overlay.scroll_offset = 0.0
            row1_pos = (
                ps.track_list_overlay.VIEWPORT_RECT.x + 120,
                ps.track_list_overlay.VIEWPORT_RECT.y + ps.track_list_overlay.ROW_STRIDE + 20,
            )
            ps.handle_event(
                types.SimpleNamespace(type=fake_pg.MOUSEBUTTONDOWN, pos=row1_pos),
                state,
            )
            ps.handle_event(
                types.SimpleNamespace(type=fake_pg.MOUSEBUTTONUP, pos=row1_pos),
                state,
            )
            state.select_track.assert_called_once_with(1)
            self.assertFalse(ps.is_track_list_open)

            # Re-open and close via "✕ Zurück"
            ps.track_list_overlay.open(state)
            self.assertTrue(ps.is_track_list_open)
            ps.handle_event(
                types.SimpleNamespace(
                    type=fake_pg.MOUSEBUTTONDOWN,
                    pos=ps.track_list_overlay.CLOSE_BUTTON_RECT.center,
                ),
                state,
            )
            self.assertFalse(ps.is_track_list_open)

            # Auto-close on tag removal, tag switch, and bedtime
            ps.track_list_overlay.open(state)
            state.tag_present = False
            ps.track_list_overlay.validate_state(state)
            self.assertFalse(ps.is_track_list_open)

            state.tag_present = True
            ps.track_list_overlay.open(state)
            state.current_tag = "OTHER_TAG"
            ps.track_list_overlay.validate_state(state)
            self.assertFalse(ps.is_track_list_open)

            state.current_tag = long_book.tag_id
            ps.track_list_overlay.open(state)
            state.is_bedtime.return_value = True
            ps.track_list_overlay.validate_state(state)
            self.assertFalse(ps.is_track_list_open)


class TestImporterTracksEnrichment(unittest.TestCase):
    """Tests for optional album.json tracks enrichment during JoniBox Manager packaging."""

    def test_assemble_package_writes_tracks_metadata_and_scanner_reads_it(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            album_dir = os.path.join(tmpdir, "Mein_Album")
            os.makedirs(album_dir, exist_ok=True)
            for fname in ("1 - Erster Song.mp3", "2 - Zweiter Song.mp3"):
                with open(os.path.join(album_dir, fname), "wb") as handle:
                    handle.write(b"ID3")

            importer = SpotifyImporter(transport=MagicMock(), staging_dir=tmpdir)
            previews = [
                SpotifyTrackPreview(track_number=1, title="Erster Song (Album)", duration_seconds=142),
                SpotifyTrackPreview(track_number=2, title="Zweiter Song (Album)", duration_seconds=198),
            ]
            importer.assemble_package(
                album_dir=album_dir,
                tag_id="TAG_IMP",
                titel="Mein Album",
                interpret="Künstler",
                audiobook=False,
                tracks=previews,
            )

            with open(os.path.join(album_dir, "album.json"), "r", encoding="utf-8") as handle:
                manifest = json.load(handle)

            self.assertIn("tracks", manifest)
            self.assertEqual(len(manifest["tracks"]), 2)
            self.assertEqual(manifest["tracks"][0]["file"], "01 - Erster Song.mp3")
            self.assertEqual(manifest["tracks"][0]["title"], "Erster Song (Album)")
            self.assertEqual(manifest["tracks"][0]["duration"], 142)

            scanner = LibraryScanner(tmpdir)
            loaded = scanner.scan()["TAG_IMP"]
            self.assertEqual(loaded.tracks[1].title, "Zweiter Song (Album)")
            self.assertEqual(loaded.tracks[1].duration, 198.0)


class TestMPVIPCAndTrackIndexSync(unittest.TestCase):
    """Tests for async-event-safe IPC reads, loadfile retries, and path-based track sync."""

    def test_send_command_waits_past_async_event_chunks_for_real_reply(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            sock_path = os.path.join(tmpdir, "mpvsock")
            with open(sock_path, "w", encoding="utf-8") as handle:
                handle.write("placeholder")

            mock_sock = MagicMock()
            mock_sock.__enter__.return_value = mock_sock
            mock_sock.recv.side_effect = [
                b'{"event":"end-file","reason":"stop"}\n',
                b'{"data":{"playlist_entry_id":23},"error":"success"}\n',
            ]

            engine = AudioEngine(socket_path=sock_path)
            with patch("jonibox.audio_engine.socket.socket", return_value=mock_sock):
                reply = engine.send_command(["loadfile", "/music/01.mp3", "replace"], timeout=1.0)

            self.assertEqual(reply, {"data": {"playlist_entry_id": 23}, "error": "success"})
            self.assertEqual(mock_sock.recv.call_count, 2)

    def test_send_command_returns_none_if_only_events_arrive_before_eof(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            sock_path = os.path.join(tmpdir, "mpvsock")
            with open(sock_path, "w", encoding="utf-8") as handle:
                handle.write("placeholder")

            mock_sock = MagicMock()
            mock_sock.__enter__.return_value = mock_sock
            mock_sock.recv.side_effect = [
                b'{"event":"end-file"}\n',
                b"",
            ]

            engine = AudioEngine(socket_path=sock_path)
            with patch("jonibox.audio_engine.socket.socket", return_value=mock_sock):
                reply = engine.send_command(["loadfile", "/music/01.mp3", "replace"], timeout=1.0)

            self.assertIsNone(reply)

    def test_load_album_files_retries_failed_loadfile_command(self) -> None:
        engine = AudioEngine(socket_path="/tmp/mock_mpvsock")
        calls: list[list] = []
        track2_attempts = 0

        def fake_send(cmd: list, timeout: float = 0.2):
            nonlocal track2_attempts
            calls.append(cmd)
            if cmd[:2] == ["loadfile", "/music/02 - Hej, Pippi Langstrumpf.mp3"]:
                track2_attempts += 1
                if track2_attempts == 1:
                    return None
            return {"error": "success"}

        engine.send_command = fake_send  # type: ignore[method-assign]
        with patch("jonibox.audio_engine.time.sleep"):
            engine.load_album_files(
                [
                    "/music/01 - Giraffenaffenzeit.mp3",
                    "/music/02 - Hej, Pippi Langstrumpf.mp3",
                    "/music/03 - Unter dem Meer.mp3",
                ]
            )

        self.assertEqual(track2_attempts, 2)
        self.assertEqual(
            calls,
            [
                ["stop"],
                ["loadfile", "/music/01 - Giraffenaffenzeit.mp3", "replace"],
                ["loadfile", "/music/02 - Hej, Pippi Langstrumpf.mp3", "append"],
                ["loadfile", "/music/02 - Hej, Pippi Langstrumpf.mp3", "append"],
                ["loadfile", "/music/03 - Unter dem Meer.mp3", "append"],
                ["set_property", "pause", False],
            ],
        )

    def test_state_machine_resolves_track_index_from_media_path_on_playlist_mismatch(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            music_dir = os.path.join(tmpdir, "music")
            _create_album_dir(
                music_dir,
                "Giraffenaffen 3",
                "TAG_G",
                "Giraffenaffen 3",
                [
                    "01 - Giraffenaffenzeit.mp3",
                    "02 - Hej, Pippi Langstrumpf.mp3",
                    "03 - Unter dem Meer.mp3",
                ],
            )
            cfg = ConfigManager(config_path=os.path.join(tmpdir, "config.json"))
            scanner = LibraryScanner(music_dir)
            scanner.scan()
            audio = MagicMock(spec=AudioEngine)
            audio.poll_status.return_value = PlaybackStatus(
                time_pos=15.0,
                duration=187.0,
                playlist_pos=1,
                media_title="Unter dem Meer",
                media_path=os.path.join(music_dir, "Giraffenaffen 3", "03 - Unter dem Meer.mp3"),
            )
            sm = StateMachine(cfg, scanner, audio)
            sm.on_tag_placed("TAG_G", now=100.0)
            sm.update(now=101.0)

            self.assertEqual(sm.saved_track_index, 2)
            self.assertEqual(sm.track_title, "Unter dem Meer")


if __name__ == "__main__":
    unittest.main()
