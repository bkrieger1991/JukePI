"""Unit tests for JoniBox Milestone 1 core modules."""

import json
import os
import tempfile
import time
import unittest
from unittest.mock import MagicMock, patch

from jonibox.audio_engine import AudioEngine, PlaybackStatus
from jonibox.config_manager import ConfigManager, JoniBoxConfig
from jonibox.library_scanner import Album, LibraryScanner
from jonibox.rfid_service import RFIDService
from jonibox.state_machine import ScreenMode, StateMachine


def _create_album_dir(
    root_dir: str,
    folder_name: str,
    album_json: dict | None,
    track_names: list[str],
    cover_name: str | None = None,
) -> str:
    """Create a temporary album directory with manifest, dummy tracks, and cover."""
    album_dir = os.path.join(root_dir, folder_name)
    os.makedirs(album_dir, exist_ok=True)
    if album_json is not None:
        with open(os.path.join(album_dir, "album.json"), "w", encoding="utf-8") as handle:
            json.dump(album_json, handle)
    for track_name in track_names:
        with open(os.path.join(album_dir, track_name), "wb") as handle:
            handle.write(b"ID3")
    if cover_name:
        with open(os.path.join(album_dir, cover_name), "wb") as handle:
            handle.write(b"JPG")
    return album_dir


class TestConfigManager(unittest.TestCase):
    """Tests for configuration loading, validation, clamping, and persistence."""

    def test_load_repo_default_config(self) -> None:
        repo_root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
        manager = ConfigManager(config_path=os.path.join(repo_root, "config.json"))
        cfg = manager.get_config()

        self.assertEqual(cfg.version, 1)
        self.assertEqual(cfg.device_name, "JoniBox")
        self.assertEqual(cfg.volume.max_hardware_limit, 60)
        self.assertEqual(cfg.volume.current_virtual_volume, 40)
        self.assertEqual(cfg.volume.startup_volume, 35)
        self.assertEqual(cfg.playback.grace_period_seconds, 10)
        self.assertEqual(cfg.playback.seek_step_seconds, 15)
        self.assertEqual(cfg.display.idle_timeout_seconds, 300)
        self.assertTrue(cfg.display.sleep_mode_enabled)
        self.assertFalse(cfg.usage_limits.enabled)
        self.assertEqual(cfg.cloud.server_url, "https://jonibox.example.com")
        self.assertEqual(cfg.cloud.heartbeat_interval_seconds, 30)
        self.assertEqual(cfg.cloud.max_download_rate_kbps, 0)
        self.assertEqual(cfg.cloud.min_free_disk_mb, 500)

    def test_missing_and_corrupt_config_fallback_to_defaults(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            missing_path = os.path.join(tmpdir, "does_not_exist.json")
            manager = ConfigManager(config_path=missing_path)
            self.assertEqual(manager.get_config(), JoniBoxConfig())

            corrupt_path = os.path.join(tmpdir, "corrupt.json")
            with open(corrupt_path, "w", encoding="utf-8") as handle:
                handle.write("{not valid json")
            corrupt_manager = ConfigManager(config_path=corrupt_path)
            self.assertEqual(corrupt_manager.get_config(), JoniBoxConfig())

    def test_validation_and_clamping(self) -> None:
        cfg = JoniBoxConfig.from_dict(
            {
                "version": 0,
                "device_name": "   ",
                "volume": {
                    "max_hardware_limit": 250,
                    "current_virtual_volume": -10,
                    "startup_volume": "bad",
                },
                "playback": {"grace_period_seconds": 0, "seek_step_seconds": -5},
                "display": {"idle_timeout_seconds": 2, "sleep_mode_enabled": "false"},
                "usage_limits": {"enabled": "true", "morning_start": "99:99"},
                "cloud": {
                    "server_url": "ftp://invalid.local",
                    "heartbeat_interval_seconds": 999,
                    "max_download_rate_kbps": -10,
                    "min_free_disk_mb": 10,
                },
            }
        )

        self.assertEqual(cfg.version, 1)
        self.assertEqual(cfg.device_name, "JoniBox")
        self.assertEqual(cfg.volume.max_hardware_limit, 100)
        self.assertEqual(cfg.volume.current_virtual_volume, 0)
        self.assertEqual(cfg.volume.startup_volume, 35)
        self.assertEqual(cfg.playback.grace_period_seconds, 1)
        self.assertEqual(cfg.playback.seek_step_seconds, 1)
        self.assertEqual(cfg.display.idle_timeout_seconds, 10)
        self.assertFalse(cfg.display.sleep_mode_enabled)
        self.assertTrue(cfg.usage_limits.enabled)
        self.assertEqual(cfg.usage_limits.morning_start, "07:00")
        self.assertEqual(cfg.cloud.server_url, "https://jonibox.example.com")
        self.assertEqual(cfg.cloud.heartbeat_interval_seconds, 300)
        self.assertEqual(cfg.cloud.max_download_rate_kbps, 0)
        self.assertEqual(cfg.cloud.min_free_disk_mb, 50)

    def test_partial_update_and_atomic_save(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            cfg_path = os.path.join(tmpdir, "config.json")
            manager = ConfigManager(config_path=cfg_path)
            manager.save()

            updated = manager.update({"volume": {"max_hardware_limit": 55}})
            self.assertEqual(updated.volume.max_hardware_limit, 55)
            self.assertEqual(updated.volume.startup_volume, 35)

            reloaded = ConfigManager(config_path=cfg_path).get_config()
            self.assertEqual(reloaded.volume.max_hardware_limit, 55)
            self.assertEqual(reloaded.volume.current_virtual_volume, 40)


class TestLibraryScanner(unittest.TestCase):
    """Tests for recursive album discovery, sorting, covers, and special characters."""

    def test_scan_handles_special_chars_sorting_and_invalid_dirs(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            special_dir = _create_album_dir(
                tmpdir,
                "Die drei [Folge 1]",
                {
                    "tag_id": "100200300",
                    "titel": "Die drei ??? - Das Gespensterschloss",
                    "interpret": "Die drei ???",
                },
                ["02 - Spur.mp3", "01 - Intro.flac", "readme.txt"],
                cover_name="cover.png",
            )
            _create_album_dir(
                tmpdir,
                os.path.join("Nested", "SubAlbum"),
                {"tag_id": "400500600"},
                ["track.ogg"],
                cover_name="Cover.jpg",
            )
            _create_album_dir(
                tmpdir,
                "EmptyNoAudio",
                {"tag_id": "999", "titel": "Empty"},
                [],
            )
            corrupt_dir = os.path.join(tmpdir, "CorruptManifest")
            os.makedirs(corrupt_dir)
            with open(os.path.join(corrupt_dir, "album.json"), "w", encoding="utf-8") as handle:
                handle.write("{broken")

            scanner = LibraryScanner(music_dir=tmpdir)
            library = scanner.scan()

            self.assertEqual(set(library.keys()), {"100200300", "400500600"})

            album1 = library["100200300"]
            self.assertIsInstance(album1, Album)
            self.assertEqual(album1.titel, "Die drei ??? - Das Gespensterschloss")
            self.assertEqual(album1["interpret"], "Die drei ???")
            self.assertEqual(album1.get("cover"), os.path.join(special_dir, "cover.png"))
            self.assertEqual(
                [os.path.basename(p) for p in album1.files],
                ["01 - Intro.flac", "02 - Spur.mp3"],
            )

            album2 = library["400500600"]
            self.assertEqual(album2.titel, "SubAlbum")
            self.assertEqual(album2.interpret, "Unbekannter Künstler")
            self.assertIsNotNone(scanner.get_album("400500600"))
            self.assertIsNone(scanner.get_album("nonexistent"))

    def test_scan_missing_root_returns_empty_library(self) -> None:
        scanner = LibraryScanner(music_dir="/path/that/does/not/exist/jonibox")
        self.assertEqual(scanner.scan(), {})


class TestAudioEngine(unittest.TestCase):
    """Tests for MPV IPC command formatting, lifecycle, and status queries."""

    def test_start_and_stop_process(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            sock_path = os.path.join(tmpdir, "mpvsocket")
            with open(sock_path, "w", encoding="utf-8") as handle:
                handle.write("stale")

            mock_proc = MagicMock()
            mock_proc.pid = 4242
            mock_proc.poll.return_value = None

            with patch("jonibox.audio_engine.subprocess.Popen", return_value=mock_proc) as popen_mock:
                engine = AudioEngine(socket_path=sock_path, startup_volume=35)
                started = engine.start()

            self.assertTrue(started)
            popen_args = popen_mock.call_args[0][0]
            self.assertEqual(popen_args[0], "mpv")
            self.assertIn(f"--input-ipc-server={sock_path}", popen_args)
            self.assertIn("--volume=35", popen_args)

            engine.stop_process()
            mock_proc.terminate.assert_called_once()

    def test_send_command_ignores_async_events_and_returns_reply(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            sock_path = os.path.join(tmpdir, "mpvsocket")
            with open(sock_path, "w", encoding="utf-8") as handle:
                handle.write("placeholder")

            mock_sock = MagicMock()
            mock_sock.__enter__.return_value = mock_sock
            mock_sock.recv.return_value = (
                b'{"event":"file-loaded"}\n{"data": 42.5, "error": "success"}\n'
            )

            engine = AudioEngine(socket_path=sock_path)
            with patch("jonibox.audio_engine.socket.socket", return_value=mock_sock):
                value = engine.get_property("time-pos", 0.0)

            self.assertEqual(value, 42.5)
            sent_payload = mock_sock.sendall.call_args[0][0].decode("utf-8")
            self.assertEqual(json.loads(sent_payload), {"command": ["get_property", "time-pos"]})

    def test_load_album_files_and_poll_status(self) -> None:
        engine = AudioEngine(socket_path="/tmp/mock_mpvsocket", startup_volume=35)
        commands: list[list] = []

        def fake_send(cmd: list, timeout: float = 0.2) -> dict:
            commands.append(cmd)
            if cmd[0] == "get_property":
                mapping = {
                    "time-pos": 12.3,
                    "duration": 180.0,
                    "playlist-pos": 1,
                    "media-title": "Kapitel 2",
                    "metadata/by-key/artist": "Autor",
                    "metadata/by-key/album": "Buch",
                    "volume": 40,
                    "pause": False,
                }
                return {"data": mapping.get(cmd[1]), "error": "success"}
            return {"error": "success"}

        engine.send_command = fake_send  # type: ignore[method-assign]
        engine.load_album_files(["/music/a.mp3", "/music/b.mp3"])

        self.assertEqual(
            commands,
            [
                ["stop"],
                ["loadfile", "/music/a.mp3", "replace"],
                ["loadfile", "/music/b.mp3", "append"],
                ["set_property", "pause", False],
            ],
        )

        status = engine.poll_status()
        self.assertIsInstance(status, PlaybackStatus)
        self.assertAlmostEqual(status.time_pos, 12.3)
        self.assertAlmostEqual(status.duration, 180.0)
        self.assertEqual(status.playlist_pos, 1)
        self.assertEqual(status.media_title, "Kapitel 2")
        self.assertEqual(status.volume, 40.0)


class TestRFIDService(unittest.TestCase):
    """Tests for non-blocking RC522 polling and removal debouncing."""

    def test_enforces_minimum_poll_interval(self) -> None:
        service = RFIDService(poll_interval_seconds=0.01)
        self.assertEqual(service.poll_interval_seconds, 0.15)

    def test_placement_and_debounced_removal_callbacks(self) -> None:
        placed: list[str] = []
        removed: list[str] = []

        service = RFIDService(
            on_tag_placed=placed.append,
            on_tag_removed=removed.append,
            removal_debounce_seconds=1.2,
        )

        service.process_poll_sample(123456, 100.0)
        service.process_poll_sample(123456, 100.2)
        self.assertEqual(placed, ["123456"])
        self.assertEqual(removed, [])

        # Brief dropout under 1.2s must not remove the tag
        service.process_poll_sample(None, 101.0)
        self.assertTrue(service.tag_present)
        self.assertEqual(removed, [])

        # Missing longer than 1.2s triggers removal
        service.process_poll_sample(None, 101.5)
        self.assertFalse(service.tag_present)
        self.assertEqual(removed, ["123456"])

        # Returning tag fires placement again
        service.process_poll_sample(123456, 102.0)
        self.assertEqual(placed, ["123456", "123456"])

    def test_rapid_tag_swap_within_debounce_triggers_new_placement(self) -> None:
        placed: list[str] = []
        removed: list[str] = []

        service = RFIDService(
            on_tag_placed=placed.append,
            on_tag_removed=removed.append,
            removal_debounce_seconds=1.2,
        )

        # Place Tag A
        service.process_poll_sample(111111, 100.0)
        self.assertEqual(placed, ["111111"])

        # Brief None gap within debounce window keeps tag_present True
        service.process_poll_sample(None, 100.4)
        self.assertTrue(service.tag_present)
        self.assertEqual(removed, [])

        # Rapid swap to Tag B within debounce triggers placement immediately
        service.process_poll_sample(222222, 100.6)
        self.assertEqual(placed, ["111111", "222222"])
        self.assertEqual(service.current_tag_id, "222222")
        self.assertEqual(removed, [])

        # Direct swap without any None sample to Tag C triggers placement immediately
        service.process_poll_sample(333333, 100.8)
        self.assertEqual(placed, ["111111", "222222", "333333"])
        self.assertEqual(service.current_tag_id, "333333")

        # Holding Tag C does not re-trigger placement
        service.process_poll_sample(333333, 101.0)
        self.assertEqual(placed, ["111111", "222222", "333333"])

        # Removing Tag C past debounce removes Tag C (not Tag A)
        service.process_poll_sample(None, 102.5)
        self.assertFalse(service.tag_present)
        self.assertEqual(removed, ["333333"])

    def test_background_thread_start_and_stop(self) -> None:
        mock_reader = MagicMock()
        mock_reader.read_no_block.return_value = (987654, None)
        placed: list[str] = []

        service = RFIDService(
            on_tag_placed=placed.append,
            poll_interval_seconds=0.15,
            reader=mock_reader,
        )
        service.start()
        deadline = time.time() + 1.0
        while not placed and time.time() < deadline:
            time.sleep(0.02)
        service.stop()

        self.assertEqual(placed, ["987654"])
        self.assertIsNone(service._thread)


class TestStateMachine(unittest.TestCase):
    """End-to-end state transitions for playback, grace period, resume, and unknown tags."""

    def setUp(self) -> None:
        self.tmpdir = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmpdir.cleanup)

        _create_album_dir(
            self.tmpdir.name,
            "AlbumA",
            {"tag_id": "TAG_A", "titel": "Album A", "interpret": "Artist A"},
            ["01.mp3", "02.mp3"],
        )
        _create_album_dir(
            self.tmpdir.name,
            "AlbumB",
            {"tag_id": "TAG_B", "titel": "Album B", "interpret": "Artist B"},
            ["01.mp3"],
        )

        self.cfg_path = os.path.join(self.tmpdir.name, "config.json")
        self.config_manager = ConfigManager(config_path=self.cfg_path)
        self.scanner = LibraryScanner(music_dir=self.tmpdir.name)
        self.audio = MagicMock(spec=AudioEngine)
        self.audio.get_property.side_effect = lambda prop, default=None: {
            "time-pos": 47.5,
            "playlist-pos": 1,
        }.get(prop, default)
        self.audio.poll_status.return_value = PlaybackStatus(
            time_pos=50.0,
            duration=200.0,
            playlist_pos=1,
            media_title="Track Zwei",
            artist=None,
            album=None,
            volume=40.0,
        )
        self.sm = StateMachine(self.config_manager, self.scanner, self.audio)

    def test_full_playback_grace_resume_switch_and_unknown_tag_lifecycle(self) -> None:
        self.assertEqual(self.sm.get_screen_mode(now=1000.0), ScreenMode.IDLE)
        self.assertFalse(self.sm.should_show_player(now=1000.0))

        # 1. Place Tag A -> plays Album A
        self.sm.on_tag_placed("TAG_A")
        self.assertEqual(self.sm.get_screen_mode(now=1000.0), ScreenMode.PLAYING)
        self.assertTrue(self.sm.is_playing)
        self.audio.load_album_files.assert_called_once()

        # Status poll populates track metadata with album fallback for missing artist/album tags
        self.sm.update(now=1001.0, is_scrubbing=False)
        self.assertEqual(self.sm.track_title, "Track Zwei")
        self.assertEqual(self.sm.track_artist, "Artist A")
        self.assertEqual(self.sm.track_album, "Album A")
        self.assertEqual(self.sm.time_pos, 50.0)

        # Active touch controls work while tag is present
        self.sm.volume_up()
        self.audio.add_volume.assert_called_with(5)
        self.sm.toggle_play_pause()
        self.audio.pause.assert_called()
        self.assertFalse(self.sm.is_playing)
        self.sm.toggle_play_pause()
        self.audio.play.assert_called()
        self.assertTrue(self.sm.is_playing)

        # 2. Remove Tag A -> pauses & enters 10s grace period with locked controls
        self.audio.reset_mock()
        self.sm.on_tag_removed("TAG_A", now=1010.0)
        self.assertFalse(self.sm.is_playing)
        self.assertAlmostEqual(self.sm.saved_time_pos, 47.5)
        self.assertEqual(self.sm.saved_track_index, 1)
        self.audio.pause.assert_called_once()
        self.assertEqual(self.sm.get_screen_mode(now=1015.0), ScreenMode.TAG_REMOVED_GRACE)
        self.assertTrue(self.sm.should_show_player(now=1015.0))

        # Touch controls must be ignored during grace period
        self.sm.toggle_play_pause()
        self.sm.next_track()
        self.sm.seek(99.0)
        self.sm.volume_down()
        self.audio.play.assert_not_called()
        self.audio.next_track.assert_not_called()
        self.audio.seek_absolute.assert_not_called()
        self.audio.add_volume.assert_not_called()

        # 3. Grace period expires after 10s -> IDLE while preserving saved position
        self.assertFalse(self.sm.should_show_player(now=1020.0))
        self.assertEqual(self.sm.get_screen_mode(now=1020.0), ScreenMode.IDLE)
        self.assertAlmostEqual(self.sm.saved_time_pos, 47.5)

        # 4. Return SAME Tag A -> resumes without reloading playlist
        self.audio.reset_mock()
        self.sm.on_tag_placed("TAG_A")
        self.assertEqual(self.sm.get_screen_mode(now=1025.0), ScreenMode.PLAYING)
        self.assertTrue(self.sm.is_playing)
        self.audio.load_album_files.assert_not_called()
        self.audio.play.assert_called_once()

        # 5. Place DIFFERENT Tag B -> starts new album
        self.audio.reset_mock()
        self.sm.on_tag_placed("TAG_B")
        self.assertEqual(self.sm.current_tag, "TAG_B")
        self.assertEqual(self.sm.current_album.titel, "Album B")
        self.audio.load_album_files.assert_called_once()

        # 6. Place UNKNOWN tag -> stops previous playback and displays UID
        self.audio.reset_mock()
        self.sm.on_tag_placed("UNKNOWN_999")
        self.audio.stop.assert_called_once()
        self.assertEqual(self.sm.unknown_tag_display, "UNKNOWN_999")
        self.assertEqual(self.sm.get_screen_mode(now=1030.0), ScreenMode.UNKNOWN_TAG)

        # Lifting unknown tag keeps UID visible for parent inspection
        self.sm.on_tag_removed("UNKNOWN_999", now=1031.0)
        self.assertEqual(self.sm.get_screen_mode(now=1032.0), ScreenMode.UNKNOWN_TAG)


class _FakeRect:
    """Minimal geometric substitute for pygame.Rect in headless unit tests."""

    def __init__(self, x: int, y: int, width: int, height: int) -> None:
        self.x = x
        self.y = y
        self.width = width
        self.height = height

    @property
    def centerx(self) -> int:
        return self.x + self.width // 2

    @property
    def centery(self) -> int:
        return self.y + self.height // 2

    @property
    def center(self) -> tuple[int, int]:
        return (self.centerx, self.centery)

    @property
    def topleft(self) -> tuple[int, int]:
        return (self.x, self.y)

    def collidepoint(self, pos: tuple[int, int], y: int | None = None) -> bool:
        px, py = (pos, y) if y is not None else pos
        return (self.x <= px < self.x + self.width) and (self.y <= py < self.y + self.height)


def _build_fake_pygame() -> MagicMock:
    """Create a lightweight fake pygame module for testing UI widgets/screens."""
    fake_pg = MagicMock()
    fake_pg.Rect = _FakeRect
    fake_pg.MOUSEBUTTONDOWN = 1025
    fake_pg.MOUSEMOTION = 1024
    fake_pg.MOUSEBUTTONUP = 1026
    fake_pg.QUIT = 256
    fake_pg.KEYDOWN = 768
    fake_pg.K_ESCAPE = 27
    fake_pg.FULLSCREEN = 1
    fake_pg.NOFRAME = 2
    fake_pg.Surface = object
    fake_pg.font.Font = object
    fake_pg.event.Event = object
    fake_pg.display.set_mode.return_value = MagicMock()
    fake_pg.image.load.return_value = MagicMock()
    fake_pg.transform.smoothscale.return_value = MagicMock()
    return fake_pg


class TestUIWidgetsAndScreens(unittest.TestCase):
    """Tests for UI widgets, cover caching, touch locking, and renderer dispatch."""

    def test_widgets_and_player_screen_behavior(self) -> None:
        import sys
        import types

        fake_pg = _build_fake_pygame()
        with patch.dict(sys.modules, {"pygame": fake_pg}):
            from jonibox.ui.renderer import UIRenderer
            from jonibox.ui.screens.error_screen import ErrorScreen
            from jonibox.ui.screens.idle_screen import IdleScreen
            from jonibox.ui.screens.player_screen import PlayerScreen
            from jonibox.ui.screens.unknown_tag_screen import UnknownTagScreen
            from jonibox.ui.widgets.progress_bar import ProgressBar, format_time
            from jonibox.ui.widgets.touch_button import TransportButtons
            from jonibox.ui.widgets.volume_control import VolumeControl

            self.assertEqual(os.environ.get("SDL_AUDIODRIVER"), "dummy")
            self.assertEqual(format_time(None), "00:00")
            self.assertEqual(format_time(-5), "00:00")
            self.assertEqual(format_time(125), "02:05")

            bar = ProgressBar()
            self.assertAlmostEqual(bar.handle_mouse_down((580, 215), 200.0), 100.0)
            self.assertTrue(bar.scrubbing)
            self.assertAlmostEqual(bar.handle_mouse_motion((490, 215), 200.0), 50.0)
            self.assertTrue(bar.handle_mouse_up(200.0))
            self.assertFalse(bar.scrubbing)

            buttons = TransportButtons()
            self.assertEqual(buttons.handle_click(buttons.btn_play.center), "play_pause")
            self.assertEqual(buttons.handle_click(buttons.btn_prev.center), "prev")
            self.assertEqual(buttons.handle_click(buttons.btn_next.center), "next")
            self.assertIsNone(buttons.handle_click((0, 0)))

            vol = VolumeControl()
            self.assertEqual(vol.handle_click(vol.btn_vol_down.center), -5)
            self.assertEqual(vol.handle_click(vol.btn_vol_up.center), 5)

            with tempfile.TemporaryDirectory() as tmpdir:
                cover_file = os.path.join(tmpdir, "cover.jpg")
                with open(cover_file, "wb") as handle:
                    handle.write(b"JPG")
                _create_album_dir(
                    tmpdir,
                    "Alb",
                    {"tag_id": "T1", "titel": "Titel", "interpret": "Artist"},
                    ["01.mp3"],
                    cover_name="cover.jpg",
                )
                cfg = ConfigManager(config_path=os.path.join(tmpdir, "cfg.json"))
                scanner = LibraryScanner(music_dir=tmpdir)
                audio = MagicMock(spec=AudioEngine)
                sm = StateMachine(cfg, scanner, audio)
                sm.on_tag_placed("T1")
                sm.duration = 100.0

                ps = PlayerScreen()
                screen_mock = MagicMock()
                fonts = {
                    "huge": MagicMock(),
                    "title": MagicMock(),
                    "med": MagicMock(),
                    "small": MagicMock(),
                }

                # Cover should only be loaded once across multiple draw calls
                ps.draw(screen_mock, fonts, sm, now=10.0)
                ps.draw(screen_mock, fonts, sm, now=10.1)
                self.assertEqual(fake_pg.image.load.call_count, 1)

                # Touch event while tag present triggers play/pause
                ev_play = types.SimpleNamespace(
                    type=fake_pg.MOUSEBUTTONDOWN,
                    pos=ps.transport_buttons.btn_play.center,
                )
                ps.handle_event(ev_play, sm)
                audio.pause.assert_called_once()

                # Touch event when tag missing is ignored
                audio.reset_mock()
                sm.on_tag_removed("T1", now=20.0)
                ps.handle_event(ev_play, sm)
                audio.play.assert_not_called()

                # Smoke-test auxiliary screens and renderer frame dispatch
                IdleScreen().draw(screen_mock, fonts)

                mascot_file = os.path.join(tmpdir, "mascot_wide.jpg")
                with open(mascot_file, "wb") as handle:
                    handle.write(b"JPG")

                wide_surf = MagicMock()
                wide_surf.get_size.return_value = (800, 480)
                fake_pg.image.load.return_value = wide_surf
                idle_wide = IdleScreen(mascot_paths=[mascot_file])
                screen_mock.reset_mock()
                idle_wide.draw(screen_mock, fonts)
                self.assertTrue(idle_wide._is_widescreen)
                self.assertEqual(screen_mock.blit.call_args_list[0][0][1], (0, 0))

                square_surf = MagicMock()
                square_surf.get_size.return_value = (1024, 1024)
                fake_pg.image.load.return_value = square_surf
                idle_square = IdleScreen(mascot_paths=[mascot_file])
                screen_mock.reset_mock()
                idle_square.draw(screen_mock, fonts)
                self.assertFalse(idle_square._is_widescreen)
                self.assertEqual(screen_mock.blit.call_args_list[0][0][1], (275, 70))

                UnknownTagScreen().draw(screen_mock, fonts, "123456")
                ErrorScreen().draw(screen_mock, fonts, "Fehlertext")

                renderer = UIRenderer(sm, fullscreen=False)
                renderer.initialize()
                renderer._render_frame(ScreenMode.PLAYING, 21.0)
                renderer._render_frame(ScreenMode.ERROR, 21.0)
                renderer._render_frame(ScreenMode.UNKNOWN_TAG, 21.0)
                renderer._render_frame(ScreenMode.IDLE, 21.0)

    def test_main_entrypoint_lifecycle(self) -> None:
        import sys

        fake_pg = _build_fake_pygame()
        with patch.dict(sys.modules, {"pygame": fake_pg}):
            import jonibox.main as jonibox_main

            with (
                patch.object(jonibox_main.AudioEngine, "start", return_value=True) as mock_audio_start,
                patch.object(jonibox_main.AudioEngine, "stop_process") as mock_audio_stop,
                patch.object(jonibox_main.RFIDService, "start") as mock_rfid_start,
                patch.object(jonibox_main.RFIDService, "stop") as mock_rfid_stop,
                patch.object(jonibox_main.UIRenderer, "run") as mock_ui_run,
            ):
                exit_code = jonibox_main.main()

            self.assertEqual(exit_code, 0)
            mock_audio_start.assert_called_once()
            mock_rfid_start.assert_called_once()
            mock_ui_run.assert_called_once()
            mock_rfid_stop.assert_called_once()
            mock_audio_stop.assert_called_once()


if __name__ == "__main__":
    unittest.main()
