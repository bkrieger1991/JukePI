"""Unit and integration tests for JoniBox Milestone 5 (Spotify All-in-One Importer)."""

import gc
import io
import json
import os
import sys
import tempfile
import threading
import time
import unittest
from unittest.mock import MagicMock, patch

import customtkinter as ctk
from mutagen.id3 import APIC, ID3, TALB, TIT2, TPE1, TRCK
from PIL import Image

from jonibox.api.server import APIServer
from jonibox.audio_engine import AudioEngine, PlaybackStatus
from jonibox.config_manager import ConfigManager
from jonibox.library_scanner import LibraryScanner
from jonibox.state_machine import ScreenMode, StateMachine
from jonibox_manager.models import (
    AlbumImportResult,
    ImportProgressUpdate,
    SpotifyAlbumMetadata,
    SpotifyTrackPreview,
)
from jonibox_manager.spotify_importer import (
    SpotDLProgressParser,
    SpotifyImportError,
    SpotifyImporter,
    build_album_slug,
    extract_audio_tags,
    extract_embedded_cover_bytes,
    find_ffmpeg_executable,
    generate_fallback_cover_image,
    normalize_cover_image,
    normalize_track_filenames,
    parse_spotify_url,
    scan_local_album_metadata,
)
from jonibox_manager.transport import LocalNetworkTransport
from jonibox_manager.ui.app import JoniBoxManagerApp
from jonibox_manager.ui.views.spotify_importer_view import SpotifyImporterView


def _make_minimal_mp3_bytes() -> bytes:
    """Return 3 valid 417-byte MPEG-1 Layer III 128kbps 44.1kHz frames."""
    return (b"\xff\xfb\x90\x00" + b"\x00" * 413) * 3


def _make_png_bytes(width: int, height: int, mode: str = "RGBA") -> bytes:
    """Create in-memory PNG bytes with the requested size and color mode."""
    color = (43, 125, 233, 255) if mode == "RGBA" else (43, 125, 233)
    img = Image.new(mode, (width, height), color)
    buf = io.BytesIO()
    img.save(buf, format="PNG")
    return buf.getvalue()


def _destroy_ctk_safely(window: ctk.CTk) -> None:
    """Cancel pending after-callbacks and finalize CustomTkinter cleanly."""
    try:
        pending = window.tk.call("after", "info")
        for after_id in pending:
            try:
                window.after_cancel(after_id)
            except Exception:
                pass
    except Exception:
        pass
    try:
        window.destroy()
    finally:
        gc.collect()


class _FakeSpotDLProcess:
    """Simulates a spotdl CLI subprocess streaming stdout lines in real time."""

    def __init__(
        self,
        stdout_lines: list[str],
        returncode: int = 0,
        line_delay: float = 0.0,
        block_until_terminated: bool = False,
    ) -> None:
        self._lines = stdout_lines
        self._returncode = returncode
        self._line_delay = line_delay
        self._block_until_terminated = block_until_terminated
        self._terminated = threading.Event()
        self._done = False
        self.stdout = self._iter_lines()

    def _iter_lines(self):
        for line in self._lines:
            if self._terminated.is_set():
                break
            if self._line_delay > 0:
                time.sleep(self._line_delay)
            yield f"{line}\n"
        if self._block_until_terminated:
            self._terminated.wait(timeout=2.0)
        self._done = True

    def poll(self):
        if self._terminated.is_set():
            return -15
        return self._returncode if self._done else None

    def wait(self, timeout=None):
        if self._terminated.is_set():
            return -15
        self._done = True
        return self._returncode

    def terminate(self) -> None:
        self._terminated.set()

    def kill(self) -> None:
        self._terminated.set()


class _LiveBackendHarness:
    """Starts a real JoniBox FastAPI/Uvicorn APIServer on 127.0.0.1:0 for Milestone 5 tests."""

    def __init__(self, tmpdir: str) -> None:
        self.tmpdir = tmpdir
        self.music_dir = os.path.join(tmpdir, "music")
        os.makedirs(self.music_dir, exist_ok=True)
        self.config_path = os.path.join(tmpdir, "config.json")
        self.config_manager = ConfigManager(config_path=self.config_path)
        self.config_manager.save()

        self.library_scanner = LibraryScanner(music_dir=self.music_dir)
        self.library_scanner.scan()

        self.audio_engine = AudioEngine(
            socket_path=os.path.join(tmpdir, "mpvsocket"),
            startup_volume=35,
            max_hardware_limit=self.config_manager.get_config().volume.max_hardware_limit,
        )
        self.sent_commands: list[list] = []
        self.audio_engine.send_command = lambda cmd, timeout=0.2: (  # type: ignore[method-assign]
            self.sent_commands.append(cmd),
            {"error": "success"},
        )[1]
        self.audio_engine.poll_status = lambda fallback_time_pos=0.0: PlaybackStatus(  # type: ignore[method-assign]
            time_pos=0.0,
            duration=180.0,
            playlist_pos=0,
            media_title="Kapitel 1",
            artist="Die drei ???",
            album="Das Gespensterschloss",
            volume=21.0,
        )

        self.state_machine = StateMachine(
            config_manager=self.config_manager,
            library_scanner=self.library_scanner,
            audio_engine=self.audio_engine,
        )
        self.server = APIServer(
            config_manager=self.config_manager,
            state_machine=self.state_machine,
            library_scanner=self.library_scanner,
            host="127.0.0.1",
            port=0,
        )
        if not self.server.start(startup_timeout=3.0):
            raise RuntimeError("Failed to start live APIServer for Milestone 5 tests.")
        self.port = self.server.bound_port

    def stop(self) -> None:
        self.server.stop(timeout=3.0)


class TestSpotifyUrlAndPackageHelpers(unittest.TestCase):
    """Unit tests for URL validation, slug building, track padding, and cover processing."""

    def test_parse_spotify_url_variants_and_errors(self) -> None:
        self.assertEqual(
            parse_spotify_url("https://open.spotify.com/album/4xK1abcDEF9876543210"),
            ("album", "4xK1abcDEF9876543210", "https://open.spotify.com/album/4xK1abcDEF9876543210"),
        )
        self.assertEqual(
            parse_spotify_url("https://open.spotify.com/intl-de/album/4xK1abcDEF9876543210?si=xyz123"),
            ("album", "4xK1abcDEF9876543210", "https://open.spotify.com/album/4xK1abcDEF9876543210"),
        )
        self.assertEqual(
            parse_spotify_url("https://open.spotify.com/embed/playlist/37i9dQZF1DXcBWIGoYBM5M"),
            ("playlist", "37i9dQZF1DXcBWIGoYBM5M", "https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M"),
        )
        self.assertEqual(
            parse_spotify_url("spotify:track:1234567890abcdef"),
            ("track", "1234567890abcdef", "https://open.spotify.com/track/1234567890abcdef"),
        )

        for invalid in (
            "",
            "https://example.com/album/4xK1abcDEF9876543210",
            "https://open.spotify.com/artist/4xK1abcDEF9876543210",
            "https://open.spotify.com/album/bad",
        ):
            with self.assertRaises(SpotifyImportError):
                parse_spotify_url(invalid)

    def test_build_album_slug_and_zero_padded_tracks(self) -> None:
        self.assertEqual(
            build_album_slug("Das Gespensterschloss", "Die drei ???"),
            "Die drei - Das Gespensterschloss",
        )
        self.assertEqual(
            build_album_slug("Die drei ???: Das Gespensterschloss", "Die drei ???"),
            "Die drei - Das Gespensterschloss",
        )
        self.assertEqual(build_album_slug("CON", ""), "CON_album")
        self.assertLessEqual(len(build_album_slug("A" * 150, "Artist")), 96)

        with tempfile.TemporaryDirectory() as tmpdir:
            for idx in (1, 2, 10):
                with open(os.path.join(tmpdir, f"{idx} - Kapitel {idx}.mp3"), "wb") as handle:
                    handle.write(b"DATA")
            with open(os.path.join(tmpdir, "Bonus.mp3"), "wb") as handle:
                handle.write(b"BONUS")

            normalized = normalize_track_filenames(tmpdir)
            basenames = [os.path.basename(path) for path in normalized]
            self.assertEqual(
                basenames,
                [
                    "01 - Kapitel 1.mp3",
                    "02 - Kapitel 2.mp3",
                    "10 - Kapitel 10.mp3",
                    "Bonus.mp3",
                ],
            )

    def test_cover_normalization_fallback_and_mutagen_extraction(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            cover_path = os.path.join(tmpdir, "cover.jpg")
            small_rgba_png = _make_png_bytes(200, 150, mode="RGBA")
            normalized_bytes = normalize_cover_image(small_rgba_png, output_path=cover_path)

            with Image.open(io.BytesIO(normalized_bytes)) as img:
                self.assertEqual(img.mode, "RGB")
                self.assertEqual(img.width, img.height)
                self.assertGreaterEqual(img.width, 500)

            self.assertTrue(os.path.isfile(cover_path))

            fallback = generate_fallback_cover_image("Hörspiel", "Sprecher")
            with Image.open(io.BytesIO(fallback)) as fb_img:
                self.assertEqual(fb_img.mode, "RGB")
                self.assertGreaterEqual(fb_img.width, 500)

            mp3_path = os.path.join(tmpdir, "1 - Intro.mp3")
            with open(mp3_path, "wb") as handle:
                handle.write(_make_minimal_mp3_bytes())
            tags = ID3()
            tags.add(TALB(encoding=3, text="Das Bergmonster"))
            tags.add(TPE1(encoding=3, text="Die drei ???"))
            tags.add(
                APIC(
                    encoding=3,
                    mime="image/jpeg",
                    type=3,
                    desc="Cover",
                    data=normalized_bytes,
                )
            )
            tags.save(mp3_path)

            extracted_cover = extract_embedded_cover_bytes(tmpdir)
            self.assertEqual(extracted_cover, normalized_bytes)
            self.assertEqual(extract_audio_tags(tmpdir), ("Das Bergmonster", "Die drei ???"))

    def test_spotdl_progress_parser_and_models(self) -> None:
        meta = SpotifyAlbumMetadata.from_dict(
            {
                "source_url": "https://open.spotify.com/album/4xK1abcDEF9876543210",
                "spotify_id": "4xK1abcDEF9876543210",
                "title": "Das Gespensterschloss",
                "artist": "Die drei ???",
                "tracks": [
                    {"track_number": 1, "title": "Kapitel 1", "duration_seconds": 120},
                    {"track_number": 2, "title": "Kapitel 2", "duration_seconds": 180},
                ],
            }
        )
        self.assertEqual(meta.track_count, 2)
        self.assertEqual(meta.total_duration_seconds, 300)

        clamped = ImportProgressUpdate(stage="downloading", progress=1.5, message="Test")
        self.assertEqual(clamped.progress, 1.0)

        parser = SpotDLProgressParser(expected_tracks=2)
        u1 = parser.parse_line("Found 2 songs in Das Gespensterschloss (Album)")
        self.assertIsNotNone(u1)
        self.assertEqual(parser.total_tracks, 2)

        u2 = parser.parse_line("Die drei ??? - Kapitel 1: Searching for song")
        self.assertIsNotNone(u2)
        self.assertGreater(u2.progress, 0.0)

        u3 = parser.parse_line("Die drei ??? - Kapitel 1: Downloading")
        u4 = parser.parse_line('Downloaded "Die drei ??? - Kapitel 1": https://example.test')
        u5 = parser.parse_line("1/2 complete")
        u6 = parser.parse_line("Skipping Die drei ??? - Kapitel 2 (file already exists)")
        u7 = parser.parse_line("2/2 complete")

        assert u3 and u4 and u5 and u6 and u7
        self.assertGreaterEqual(u4.progress, u3.progress)
        self.assertAlmostEqual(u7.progress, 1.0)
        self.assertIn("Kapitel", u4.message)

    def test_ffmpeg_windows_fallback_discovery_and_subprocess_injection(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            winget_links_dir = os.path.join(tmpdir, "Microsoft", "WinGet", "Links")
            os.makedirs(winget_links_dir, exist_ok=True)
            fake_ffmpeg = os.path.join(winget_links_dir, "ffmpeg.exe")
            with open(fake_ffmpeg, "wb") as handle:
                handle.write(b"MZ")

            with patch.dict(os.environ, {"LOCALAPPDATA": tmpdir}, clear=False), patch(
                "jonibox_manager.spotify_importer.os.name", "nt"
            ), patch("jonibox_manager.spotify_importer.shutil.which", return_value=None):
                discovered = find_ffmpeg_executable()
                self.assertEqual(discovered, os.path.realpath(fake_ffmpeg))

                captured: dict = {}

                def _capture_popen(cmd, **kwargs):
                    captured["cmd"] = cmd
                    captured["env"] = kwargs.get("env", {})
                    out_dir = os.path.dirname(cmd[cmd.index("--output") + 1])
                    os.makedirs(out_dir, exist_ok=True)
                    with open(os.path.join(out_dir, "1 - Track.mp3"), "wb") as mp3_file:
                        mp3_file.write(_make_minimal_mp3_bytes())
                    return _FakeSpotDLProcess(["Found 1 songs in Test (Album)", "1/1 complete"])

                importer = SpotifyImporter(
                    transport=MagicMock(),
                    subprocess_factory=_capture_popen,
                    spotdl_executable="spotdl",
                )
                out_dir = os.path.join(tmpdir, "out")
                files = importer.download_with_spotdl(
                    "https://open.spotify.com/album/4xK1abcDEF9876543210",
                    out_dir,
                )
                self.assertEqual(len(files), 1)
                self.assertIn("--ffmpeg", captured["cmd"])
                ffmpeg_arg = captured["cmd"][captured["cmd"].index("--ffmpeg") + 1]
                self.assertEqual(ffmpeg_arg, os.path.realpath(fake_ffmpeg))
                self.assertTrue(
                    captured["env"]["PATH"].startswith(os.path.dirname(os.path.realpath(fake_ffmpeg)))
                )

    def test_frozen_bundle_ffmpeg_and_internal_spotdl_runner(self) -> None:
        from jonibox_manager import main as manager_main

        with tempfile.TemporaryDirectory() as tmpdir:
            bundled_ffmpeg = os.path.join(tmpdir, "ffmpeg.exe")
            with open(bundled_ffmpeg, "wb") as handle:
                handle.write(b"MZ")

            with patch.object(sys, "_MEIPASS", tmpdir, create=True):
                self.assertEqual(find_ffmpeg_executable(), os.path.realpath(bundled_ffmpeg))

        importer = SpotifyImporter(transport=MagicMock())
        with patch.object(sys, "frozen", True, create=True):
            self.assertEqual(
                importer.resolve_spotdl_command(),
                [sys.executable, manager_main.INTERNAL_SPOTDL_FLAG],
            )

        observed_argv: list[str] = []

        def _fake_spotdl_entry() -> None:
            observed_argv.extend(sys.argv)
            raise SystemExit(0)

        with patch("spotdl.console.console_entry_point", side_effect=_fake_spotdl_entry), patch(
            "jonibox_manager.main.JoniBoxManagerApp"
        ) as app_cls:
            exit_code = manager_main.main(["--internal-spotdl", "--version"])
            self.assertEqual(exit_code, 0)
            self.assertEqual(observed_argv, ["spotdl", "--version"])
            app_cls.assert_not_called()


class TestSpotifyImporterWithLiveBackend(unittest.TestCase):
    """End-to-end tests of SpotifyImporter against a live JoniBox APIServer."""

    def setUp(self) -> None:
        self.tmpdir = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmpdir.cleanup)
        self.backend = _LiveBackendHarness(self.tmpdir.name)
        self.addCleanup(self.backend.stop)
        self.transport = LocalNetworkTransport(
            host="127.0.0.1",
            port=self.backend.port,
            timeout=3.0,
        )
        self.addCleanup(self.transport.close)

    def _build_importer_with_mock_spotdl(
        self,
        cover_bytes: bytes,
        track_count: int = 10,
        cancel_block: bool = False,
    ) -> SpotifyImporter:
        mock_http = MagicMock()
        cover_resp = MagicMock(ok=True, content=cover_bytes)
        mock_http.get.return_value = cover_resp

        def _fake_metadata(canonical_url: str) -> dict:
            return {
                "title": "Das Gespensterschloss",
                "artist": "Die drei ???",
                "cover_url": "https://i.scdn.co/image/fake_cover",
                "tracks": [
                    {
                        "track_number": i,
                        "title": f"Kapitel {i}",
                        "artist": "Die drei ???",
                        "duration_seconds": 120,
                        "track_url": f"https://open.spotify.com/track/trk{i:08d}",
                    }
                    for i in range(1, track_count + 1)
                ],
            }

        def _fake_popen(cmd, **_kwargs):
            out_idx = cmd.index("--output") + 1
            output_dir = os.path.dirname(cmd[out_idx])
            os.makedirs(output_dir, exist_ok=True)
            lines = [f"Found {track_count} songs in Das Gespensterschloss (Album)"]
            for i in range(1, track_count + 1):
                track_file = os.path.join(output_dir, f"{i} - Kapitel {i}.mp3")
                with open(track_file, "wb") as handle:
                    handle.write(_make_minimal_mp3_bytes())
                lines.append(f"Die drei ??? - Kapitel {i}: Downloading")
                lines.append(f'Downloaded "Die drei ??? - Kapitel {i}": https://audio.test/{i}')
                lines.append(f"{i}/{track_count} complete")
            return _FakeSpotDLProcess(
                stdout_lines=lines,
                returncode=0,
                line_delay=0.01 if cancel_block else 0.0,
                block_until_terminated=cancel_block,
            )

        return SpotifyImporter(
            transport=self.transport,
            metadata_fetcher=_fake_metadata,
            subprocess_factory=_fake_popen,
            spotdl_executable="spotdl",
            http_session=mock_http,
        )

    def test_adopt_tag_metadata_oembed_fallback_and_rest_deployment(self) -> None:
        importer = self._build_importer_with_mock_spotdl(_make_png_bytes(320, 240, "RGBA"), track_count=10)

        with self.assertRaises(SpotifyImportError):
            importer.adopt_last_scanned_tag()

        self.backend.state_machine.on_tag_placed("04A23B5C", now=1000.0)
        adopted = importer.adopt_last_scanned_tag()
        self.assertEqual(adopted, "04A23B5C")

        updates: list[ImportProgressUpdate] = []
        result = importer.run_import_pipeline(
            spotify_url="https://open.spotify.com/intl-de/album/4xK1abcDEF9876543210?si=demo",
            tag_id=adopted,
            deploy_mode="rest",
            on_progress=updates.append,
        )
        self.assertTrue(result.success, result.error_message)
        self.assertEqual(result.deploy_method, "rest")
        self.assertEqual(result.track_count, 10)
        self.assertTrue(any(u.stage == "downloading" for u in updates))
        self.assertEqual(updates[-1].stage, "completed")
        self.assertAlmostEqual(updates[-1].progress, 1.0)

        # Verify album is indexed on the Pi, cover.jpg >= 500x500, and tracks zero-padded
        album = self.backend.library_scanner.get_album("04A23B5C")
        self.assertIsNotNone(album)
        assert album is not None
        self.assertEqual(album.titel, "Das Gespensterschloss")
        self.assertEqual(album.interpret, "Die drei ???")
        self.assertEqual(len(album.files), 10)
        self.assertTrue(os.path.basename(album.files[0]).startswith("01 - "))
        self.assertTrue(os.path.basename(album.files[-1]).startswith("10 - "))
        self.assertIsNotNone(album.cover)
        assert album.cover is not None
        with Image.open(album.cover) as deployed_cover:
            self.assertEqual(deployed_cover.mode, "RGB")
            self.assertEqual(deployed_cover.width, deployed_cover.height)
            self.assertGreaterEqual(deployed_cover.width, 500)

        # Verify placing the tag immediately starts playback on the JoniBox StateMachine
        self.backend.state_machine.on_tag_placed("04A23B5C", now=1010.0)
        self.assertEqual(self.backend.state_machine.get_screen_mode(), ScreenMode.PLAYING)
        self.assertEqual(self.backend.state_machine.current_tag, "04A23B5C")

    def test_smb_deployment_and_oembed_fallback_and_cancel(self) -> None:
        importer = self._build_importer_with_mock_spotdl(_make_png_bytes(640, 640, "RGB"), track_count=3)
        result = importer.run_import_pipeline(
            spotify_url="https://open.spotify.com/album/4xK1abcDEF9876543210",
            tag_id="SMB_TAG_77",
            deploy_mode="smb",
            smb_share_root=self.backend.music_dir,
        )
        self.assertTrue(result.success, result.error_message)
        self.assertEqual(result.deploy_method, "smb")
        self.assertIsNotNone(self.backend.library_scanner.get_album("SMB_TAG_77"))

        self.backend.state_machine.on_tag_placed("SMB_TAG_77", now=2000.0)
        self.assertEqual(self.backend.state_machine.get_screen_mode(), ScreenMode.PLAYING)

        # Test oEmbed fallback when spotdl lookup fails
        fallback_http = MagicMock()
        fallback_http.get.side_effect = [
            MagicMock(
                ok=True,
                json=lambda: {
                    "title": "Bibi Blocksberg - Hexerei",
                    "thumbnail_url": "https://i.scdn.co/image/thumb",
                },
            ),
            MagicMock(ok=True, content=_make_png_bytes(300, 300, "RGB")),
        ]
        oembed_importer = SpotifyImporter(transport=self.transport, http_session=fallback_http)
        oembed_meta = oembed_importer._fetch_oembed_fallback(
            "https://open.spotify.com/album/4xK1abcDEF9876543210",
            "album",
            "4xK1abcDEF9876543210",
        )
        self.assertEqual(oembed_meta.title, "Bibi Blocksberg - Hexerei")
        self.assertEqual(oembed_meta.cover_url, "https://i.scdn.co/image/thumb")

        # Test cancel_event stops spotdl subprocess cleanly
        cancel_importer = self._build_importer_with_mock_spotdl(
            _make_png_bytes(600, 600, "RGB"),
            track_count=3,
            cancel_block=True,
        )
        cancel_event = threading.Event()
        threading.Timer(0.05, cancel_event.set).start()
        cancelled_result = cancel_importer.run_import_pipeline(
            spotify_url="https://open.spotify.com/album/4xK1abcDEF9876543210",
            tag_id="CANCEL_TAG",
            cancel_event=cancel_event,
        )
        self.assertFalse(cancelled_result.success)
        self.assertIn("abgebrochen", cancelled_result.error_message or "")


class TestSpotifyImporterGUI(unittest.TestCase):
    """Headless CustomTkinter GUI tests for SpotifyImporterView and JoniBoxManagerApp."""

    def test_importer_view_standalone(self) -> None:
        root = ctk.CTk()
        root.withdraw()
        self.addCleanup(lambda: _destroy_ctk_safely(root))

        deleted_ids: list[str] = []
        view = SpotifyImporterView(root, on_delete_album=deleted_ids.append)
        view.set_spotify_url("https://open.spotify.com/album/4xK1abcDEF9876543210")
        self.assertEqual(view.get_spotify_url(), "https://open.spotify.com/album/4xK1abcDEF9876543210")

        meta = SpotifyAlbumMetadata(
            source_url="https://open.spotify.com/album/4xK1abcDEF9876543210",
            canonical_url="https://open.spotify.com/album/4xK1abcDEF9876543210",
            spotify_id="4xK1abcDEF9876543210",
            title="TKKG - Nachts im Nebel",
            artist="TKKG",
            track_count=2,
            tracks=[
                SpotifyTrackPreview(1, "Spur 1", "TKKG", 110),
                SpotifyTrackPreview(2, "Spur 2", "TKKG", 140),
            ],
            cover_image_bytes=normalize_cover_image(_make_png_bytes(500, 500, "RGB")),
        )
        view.display_metadata(meta)
        self.assertEqual(view.get_album_overrides(), ("TKKG - Nachts im Nebel", "TKKG"))
        self.assertIn("2 Titel", view.track_summary_label.cget("text"))

        view.set_transfer_mode("rest")
        self.assertEqual(view.get_transfer_mode(), "rest")
        view.update_progress(ImportProgressUpdate("downloading", 0.78, "78% (Lade Titel 9)"))
        self.assertEqual(view.progress_percent_label.cget("text"), "78%")

        view.update_library_list(
            [
                {
                    "id": "TKKG",
                    "tag_id": "TAG_77",
                    "titel": "TKKG - Nachts im Nebel",
                    "interpret": "TKKG",
                    "track_count": 2,
                }
            ]
        )
        self.assertIn("1 Album", view.library_count_label.cget("text"))
        view._delete_album_clicked("TKKG")
        self.assertEqual(deleted_ids, ["TKKG"])

    def test_app_importer_end_to_end_with_live_server(self) -> None:
        tmpdir = tempfile.TemporaryDirectory()
        self.addCleanup(tmpdir.cleanup)
        backend = _LiveBackendHarness(tmpdir.name)
        self.addCleanup(backend.stop)

        transport = LocalNetworkTransport(host="127.0.0.1", port=backend.port, timeout=3.0)
        self.addCleanup(transport.close)

        helper_suite = TestSpotifyImporterWithLiveBackend()
        helper_suite.transport = transport
        importer = helper_suite._build_importer_with_mock_spotdl(
            _make_png_bytes(400, 400, "RGB"),
            track_count=4,
        )

        app = JoniBoxManagerApp(
            transport=transport,
            importer=importer,
            auto_connect=False,
            confirm_actions=False,
        )
        app.withdraw()
        self.addCleanup(lambda: _destroy_ctk_safely(app))

        self.assertEqual(app._active_view, "dashboard")
        app.status_dashboard.open_importer_button.invoke()
        self.assertEqual(app._active_view, "importer")

        health = app.connect_manual_now()
        self.assertTrue(health.connected)

        app.spotify_importer_view.set_spotify_url("https://open.spotify.com/album/4xK1abcDEF9876543210")
        loaded = app.load_spotify_metadata_now()
        self.assertIsNotNone(loaded)
        self.assertEqual(
            app.spotify_importer_view.get_album_overrides(),
            ("Das Gespensterschloss", "Die drei ???"),
        )

        backend.state_machine.on_tag_placed("DEAD_BEEF_99", now=3000.0)
        adopted_uid = app.adopt_last_unknown_tag_now()
        self.assertEqual(adopted_uid, "DEAD_BEEF_99")
        self.assertEqual(app.spotify_importer_view.get_tag_id(), "DEAD_BEEF_99")

        app.spotify_importer_view.set_transfer_mode("rest")
        result = app.deploy_spotify_album_now()
        self.assertIsNotNone(result)
        assert result is not None
        self.assertTrue(result.success, result.error_message)
        self.assertEqual(result.track_count, 4)
        self.assertIn("1 Album", app.spotify_importer_view.library_count_label.cget("text"))

        self.assertTrue(app.delete_library_album_now("DEAD_BEEF_99"))
        self.assertIn("0 Alben", app.spotify_importer_view.library_count_label.cget("text"))

    def test_local_directory_metadata_and_gui_end_to_end(self) -> None:
        tmpdir = tempfile.TemporaryDirectory()
        self.addCleanup(tmpdir.cleanup)
        local_album_dir = os.path.join(tmpdir.name, "local_hoerbuch")
        os.makedirs(local_album_dir, exist_ok=True)

        empty_dir = os.path.join(tmpdir.name, "empty_dir")
        os.makedirs(empty_dir, exist_ok=True)
        with self.assertRaises(SpotifyImportError):
            scan_local_album_metadata(empty_dir)

        cover_bytes = normalize_cover_image(_make_png_bytes(300, 300, "RGB"))
        for idx in (1, 2, 10):
            mp3_path = os.path.join(local_album_dir, f"{idx} - Kapitel {idx}.mp3")
            with open(mp3_path, "wb") as handle:
                handle.write(_make_minimal_mp3_bytes())
            tags = ID3()
            tags.add(TALB(encoding=3, text="Der Zauberlehrling"))
            tags.add(TPE1(encoding=3, text="Kiddinx"))
            tags.add(TIT2(encoding=3, text=f"Szene {idx}"))
            tags.add(TRCK(encoding=3, text=f"{idx}/10"))
            if idx == 1:
                tags.add(
                    APIC(
                        encoding=3,
                        mime="image/jpeg",
                        type=3,
                        desc="Cover",
                        data=cover_bytes,
                    )
                )
            tags.save(mp3_path)

        scanned = scan_local_album_metadata(local_album_dir)
        self.assertEqual(scanned.source_type, "local")
        self.assertEqual(scanned.title, "Der Zauberlehrling")
        self.assertEqual(scanned.artist, "Kiddinx")
        self.assertEqual(scanned.track_count, 3)
        self.assertIsNotNone(scanned.cover_image_bytes)
        self.assertEqual(scanned.tracks[0].title, "Szene 1")

        backend = _LiveBackendHarness(os.path.join(tmpdir.name, "pi"))
        self.addCleanup(backend.stop)
        transport = LocalNetworkTransport(host="127.0.0.1", port=backend.port, timeout=3.0)
        self.addCleanup(transport.close)

        app = JoniBoxManagerApp(
            transport=transport,
            auto_connect=False,
            confirm_actions=False,
        )
        app.withdraw()
        self.addCleanup(lambda: _destroy_ctk_safely(app))

        app.connect_manual_now()
        app.switch_view("importer")

        with patch(
            "jonibox_manager.ui.views.spotify_importer_view.filedialog.askdirectory",
            return_value=local_album_dir,
        ):
            # Wire browse callback to invoke synchronous metadata load in test
            app.spotify_importer_view._on_load_metadata = lambda: app.load_spotify_metadata_now()
            chosen = app.spotify_importer_view.browse_local_directory()

        self.assertEqual(chosen, local_album_dir)
        self.assertEqual(app.spotify_importer_view.get_source_mode(), "local")
        self.assertEqual(
            app.spotify_importer_view.get_album_overrides(),
            ("Der Zauberlehrling", "Kiddinx"),
        )

        backend.state_machine.on_tag_placed("LOCAL_TAG_42", now=4000.0)
        self.assertEqual(app.adopt_last_unknown_tag_now(), "LOCAL_TAG_42")

        app.spotify_importer_view.set_transfer_mode("rest")
        result = app.deploy_spotify_album_now()
        self.assertIsNotNone(result)
        assert result is not None
        self.assertTrue(result.success, result.error_message)
        self.assertEqual(result.deploy_method, "rest")
        self.assertEqual(result.track_count, 3)

        # Original local directory remains clean (album.json was only created in staging)
        self.assertFalse(os.path.exists(os.path.join(local_album_dir, "album.json")))

        # Album is indexed and immediately playable on JoniBox StateMachine
        indexed = backend.library_scanner.get_album("LOCAL_TAG_42")
        self.assertIsNotNone(indexed)
        assert indexed is not None
        self.assertEqual(indexed.titel, "Der Zauberlehrling")
        self.assertTrue(os.path.basename(indexed.files[0]).startswith("01 - "))
        self.assertTrue(os.path.basename(indexed.files[-1]).startswith("10 - "))

        backend.state_machine.on_tag_placed("LOCAL_TAG_42", now=4010.0)
        self.assertEqual(backend.state_machine.get_screen_mode(), ScreenMode.PLAYING)


if __name__ == "__main__":
    unittest.main()
