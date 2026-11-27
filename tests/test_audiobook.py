"""Unit and integration tests for audiobook progress persistence and 10s resume rewind."""

import json
import os
import tempfile
import unittest
from unittest.mock import MagicMock

from fastapi.testclient import TestClient

from jonibox.api.server import create_app
from jonibox.audio_engine import AudioEngine, PlaybackStatus
from jonibox.config_manager import ConfigManager
from jonibox.library_scanner import LibraryScanner
from jonibox.state_machine import ScreenMode, StateMachine


def _make_minimal_mp3_bytes() -> bytes:
    """Return valid minimal MPEG-1 Layer III frames for mutagen and scanner tests."""
    return (b"\xff\xfb\x90\x00" + b"\x00" * 413) * 3


def _create_album_dir(
    root_dir: str,
    folder_name: str,
    manifest: dict,
    tracks: tuple[str, ...] = ("01 - Kapitel 1.mp3", "02 - Kapitel 2.mp3", "03 - Kapitel 3.mp3"),
) -> str:
    """Create an album folder with album.json and dummy audio tracks."""
    album_dir = os.path.join(root_dir, folder_name)
    os.makedirs(album_dir, exist_ok=True)
    with open(os.path.join(album_dir, "album.json"), "w", encoding="utf-8") as handle:
        json.dump(manifest, handle, indent=2)
    for track in tracks:
        with open(os.path.join(album_dir, track), "wb") as handle:
            handle.write(_make_minimal_mp3_bytes())
    return album_dir


class TestLibraryScannerAudiobook(unittest.TestCase):
    """Tests for audiobook flag parsing, bounds validation, and atomic progress writes."""

    def test_scan_parses_audiobook_and_validates_saved_progress(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            _create_album_dir(
                tmpdir,
                "BookValid",
                {
                    "tag_id": "BOOK_1",
                    "titel": "Momo",
                    "interpret": "Michael Ende",
                    "audiobook": True,
                    "saved_track_index": 2,
                    "saved_time_pos": 134.567,
                    "custom_note": "keep-me",
                },
            )
            _create_album_dir(
                tmpdir,
                "BookOutOfBounds",
                {
                    "tag_id": "BOOK_OOB",
                    "titel": "Kaputte Position",
                    "interpret": "Autor",
                    "audiobook": "true",
                    "saved_track_index": 99,
                    "saved_time_pos": 88.0,
                },
            )
            _create_album_dir(
                tmpdir,
                "RegularAlbum",
                {
                    "tag_id": "MUSIC_1",
                    "titel": "Musikalbum",
                    "interpret": "Band",
                    "audiobook": False,
                    "saved_track_index": 1,
                    "saved_time_pos": 50.0,
                },
            )

            scanner = LibraryScanner(music_dir=tmpdir)
            library = scanner.scan()

            book = library["BOOK_1"]
            self.assertTrue(book.audiobook)
            self.assertEqual(book.saved_track_index, 2)
            self.assertAlmostEqual(book.saved_time_pos, 134.57)

            oob = library["BOOK_OOB"]
            self.assertTrue(oob.audiobook)
            self.assertEqual(oob.saved_track_index, 0)
            self.assertEqual(oob.saved_time_pos, 0.0)

            music = library["MUSIC_1"]
            self.assertFalse(music.audiobook)
            self.assertEqual(music.saved_track_index, 0)
            self.assertEqual(music.saved_time_pos, 0.0)

            # save_audiobook_progress persists atomically and preserves unrelated keys
            self.assertTrue(scanner.save_audiobook_progress("BOOK_1", 1, 77.346))
            with open(os.path.join(book.path, "album.json"), "r", encoding="utf-8") as handle:
                persisted = json.load(handle)
            self.assertTrue(persisted["audiobook"])
            self.assertEqual(persisted["saved_track_index"], 1)
            self.assertAlmostEqual(persisted["saved_time_pos"], 77.35)
            self.assertEqual(persisted["custom_note"], "keep-me")

            # Non-audiobooks and missing tags are not written
            self.assertFalse(scanner.save_audiobook_progress("MUSIC_1", 1, 20.0))
            self.assertFalse(scanner.save_audiobook_progress("UNKNOWN", 0, 10.0))


class TestAudioEngineResume(unittest.TestCase):
    """Tests for starting playback at a specific track index and timestamp."""

    def test_load_album_files_with_start_index_and_seek(self) -> None:
        engine = AudioEngine(socket_path="/tmp/mock_mpv", startup_volume=35)
        commands: list[list] = []

        def fake_send(cmd: list, timeout: float = 0.2) -> dict:
            commands.append(cmd)
            return {"error": "success"}

        engine.send_command = fake_send  # type: ignore[method-assign]
        engine.load_album_files(
            ["/music/01.mp3", "/music/02.mp3", "/music/03.mp3"],
            start_index=2,
            start_time_pos=145.5,
        )

        self.assertEqual(
            commands,
            [
                ["stop"],
                ["loadfile", "/music/01.mp3", "replace"],
                ["loadfile", "/music/02.mp3", "append"],
                ["loadfile", "/music/03.mp3", "append"],
                ["set_property", "playlist-pos", 2],
                ["set_property", "pause", False],
                ["seek", 145.5, "absolute"],
            ],
        )


class TestStateMachineAudiobookResume(unittest.TestCase):
    """Tests for persistent audiobook saving, exact same-tag resume, and 10s rewind on switch."""

    def setUp(self) -> None:
        self.tmpdir = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmpdir.cleanup)
        self.book_dir = _create_album_dir(
            self.tmpdir.name,
            "Die_drei_Fragezeichen",
            {
                "tag_id": "BOOK_A",
                "titel": "Das Gespensterschloss",
                "interpret": "Die drei ???",
                "audiobook": True,
            },
        )
        self.other_book_dir = _create_album_dir(
            self.tmpdir.name,
            "TKKG",
            {
                "tag_id": "BOOK_B",
                "titel": "Nachts im Nebel",
                "interpret": "TKKG",
                "audiobook": True,
            },
        )
        self.music_dir = _create_album_dir(
            self.tmpdir.name,
            "Musik_Album",
            {
                "tag_id": "MUSIC_A",
                "titel": "Kinderlieder",
                "interpret": "Chor",
                "audiobook": False,
            },
        )

        self.config_manager = ConfigManager(config_path=os.path.join(self.tmpdir.name, "config.json"))
        self.scanner = LibraryScanner(music_dir=self.tmpdir.name)
        self.audio = MagicMock(spec=AudioEngine)
        self.current_mpv_pos = 0.0
        self.current_mpv_track = 0
        self.audio.get_property.side_effect = lambda prop, default=None: {
            "time-pos": self.current_mpv_pos,
            "playlist-pos": self.current_mpv_track,
        }.get(prop, default)
        self.audio.poll_status.side_effect = lambda fallback_time_pos=0.0: PlaybackStatus(
            time_pos=self.current_mpv_pos,
            duration=300.0,
            playlist_pos=self.current_mpv_track,
            media_title="Kapitel",
            volume=21.0,
        )
        def _fake_load_files(_files, start_index: int = 0, start_time_pos: float = 0.0) -> None:
            self.current_mpv_track = start_index
            self.current_mpv_pos = start_time_pos

        def _fake_next_track() -> None:
            self.current_mpv_track += 1
            self.current_mpv_pos = 0.0

        def _fake_prev_track() -> None:
            self.current_mpv_track = max(0, self.current_mpv_track - 1)
            self.current_mpv_pos = 0.0

        self.audio.load_album_files.side_effect = _fake_load_files
        self.audio.next_track.side_effect = _fake_next_track
        self.audio.prev_track.side_effect = _fake_prev_track
        self.audio.seek_absolute.side_effect = lambda pos: setattr(
            self, "current_mpv_pos", float(pos)
        )
        self.sm = StateMachine(self.config_manager, self.scanner, self.audio)

    def _read_manifest(self, album_dir: str) -> dict:
        with open(os.path.join(album_dir, "album.json"), "r", encoding="utf-8") as handle:
            return json.load(handle)

    def test_audiobook_saves_progress_and_rewinds_10s_after_other_album(self) -> None:
        # 1. Start Audiobook A from the beginning
        self.sm.on_tag_placed("BOOK_A", now=100.0)
        self.assertEqual(self.audio.load_album_files.call_count, 1)
        self.assertEqual(self.audio.load_album_files.call_args.kwargs, {})

        # Simulate playback advancing into track 1, 75.0s; autosave persists on update >= 5s
        self.current_mpv_track = 1
        self.current_mpv_pos = 75.0
        self.sm.update(now=106.0)
        manifest = self._read_manifest(self.book_dir)
        self.assertEqual(manifest["saved_track_index"], 1)
        self.assertAlmostEqual(manifest["saved_time_pos"], 75.0)

        # Remove tag at 83.4s -> pauses & updates album.json immediately
        self.current_mpv_pos = 83.4
        self.sm.on_tag_removed("BOOK_A", now=115.0)
        manifest = self._read_manifest(self.book_dir)
        self.assertEqual(manifest["saved_track_index"], 1)
        self.assertAlmostEqual(manifest["saved_time_pos"], 83.4)

        # Wait past grace period (10s -> IDLE), then return SAME tag without playing another album
        self.sm.update(now=126.0)
        self.assertEqual(self.sm.get_screen_mode(now=126.0), ScreenMode.IDLE)
        self.audio.reset_mock()
        self.sm.on_tag_placed("BOOK_A", now=130.0)
        self.audio.load_album_files.assert_not_called()
        self.audio.play.assert_called_once()
        self.assertAlmostEqual(self.sm.saved_time_pos, 83.4)

        # Advance to track 2, 42.0s and switch directly to MUSIC_A
        self.current_mpv_track = 2
        self.current_mpv_pos = 42.0
        self.audio.reset_mock()
        self.sm.on_tag_placed("MUSIC_A", now=150.0)
        manifest = self._read_manifest(self.book_dir)
        self.assertEqual(manifest["saved_track_index"], 2)
        self.assertAlmostEqual(manifest["saved_time_pos"], 42.0)
        self.assertEqual(self.sm.current_tag, "MUSIC_A")

        # Regular music album does not persist progress into its album.json
        self.current_mpv_track = 1
        self.current_mpv_pos = 95.0
        self.sm.on_tag_removed("MUSIC_A", now=160.0)
        music_manifest = self._read_manifest(self.music_dir)
        self.assertNotIn("saved_track_index", music_manifest)
        self.assertNotIn("saved_time_pos", music_manifest)

        # Resume Audiobook A after playing MUSIC_A -> starts at track 2, 42.0 - 10.0 = 32.0s!
        self.audio.reset_mock()
        self.sm.on_tag_placed("BOOK_A", now=170.0)
        self.assertEqual(self.sm.saved_track_index, 2)
        self.assertAlmostEqual(self.sm.saved_time_pos, 32.0)
        self.assertAlmostEqual(self.sm.time_pos, 32.0)
        self.audio.load_album_files.assert_called_once()
        self.assertEqual(
            self.audio.load_album_files.call_args.kwargs,
            {"start_index": 2, "start_time_pos": 32.0},
        )

    def test_audiobook_rewind_clamps_to_zero_and_persists_across_restart(self) -> None:
        # Place BOOK_A, seek to 6.0s on track 1, pause and switch to BOOK_B
        self.sm.on_tag_placed("BOOK_A", now=10.0)
        self.sm.duration = 200.0
        self.sm.next_track(now=11.0)
        self.sm.seek(6.0, now=12.0)
        self.sm.toggle_play_pause(now=13.0)  # pauses audiobook & saves 6.0s

        manifest_a = self._read_manifest(self.book_dir)
        self.assertEqual(manifest_a["saved_track_index"], 1)
        self.assertAlmostEqual(manifest_a["saved_time_pos"], 6.0)

        # Play BOOK_B, then simulate a full player restart (fresh StateMachine + LibraryScanner)
        self.sm.on_tag_placed("BOOK_B", now=20.0)
        fresh_scanner = LibraryScanner(music_dir=self.tmpdir.name)
        fresh_sm = StateMachine(self.config_manager, fresh_scanner, self.audio)
        self.audio.reset_mock()

        fresh_sm.on_tag_placed("BOOK_A", now=30.0)
        self.assertEqual(fresh_sm.saved_track_index, 1)
        self.assertAlmostEqual(fresh_sm.saved_time_pos, 0.0)
        self.audio.load_album_files.assert_called_once()
        self.assertEqual(
            self.audio.load_album_files.call_args.kwargs,
            {"start_index": 1, "start_time_pos": 0.0},
        )


class TestAudiobookUploadAPI(unittest.TestCase):
    """Tests for uploading audiobooks with audiobook=true via the REST API."""

    def test_api_upload_audiobook_flag(self) -> None:
        tmpdir = tempfile.TemporaryDirectory()
        self.addCleanup(tmpdir.cleanup)

        music_dir = os.path.join(tmpdir.name, "music")
        os.makedirs(music_dir, exist_ok=True)
        config_manager = ConfigManager(config_path=os.path.join(tmpdir.name, "config.json"))
        config_manager.save()
        scanner = LibraryScanner(music_dir=music_dir)
        scanner.scan()

        audio_engine = AudioEngine(socket_path=os.path.join(tmpdir.name, "mpvsocket"))
        audio_engine.send_command = lambda cmd, timeout=0.2: {"error": "success"}  # type: ignore[method-assign]
        audio_engine.poll_status = lambda fallback_time_pos=0.0: PlaybackStatus()  # type: ignore[method-assign]
        sm = StateMachine(config_manager, scanner, audio_engine)

        # Direct API upload with audiobook form parameter
        app_fastapi = create_app(
            config_manager=config_manager,
            state_machine=sm,
            library_scanner=scanner,
        )
        client = TestClient(app_fastapi)
        upload_resp = client.post(
            "/api/library/upload",
            data={
                "tag_id": "API_BOOK",
                "titel": "API Hörbuch",
                "interpret": "Sprecher",
                "audiobook": "true",
            },
            files={"audio": ("01 - Start.mp3", _make_minimal_mp3_bytes(), "audio/mpeg")},
        )
        self.assertEqual(upload_resp.status_code, 200)
        self.assertTrue(upload_resp.json()["album"]["audiobook"])


if __name__ == "__main__":
    unittest.main()
