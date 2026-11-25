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
    PreparedAlbumEntry,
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
    get_default_staging_dir,
    is_nfc_tools_serial,
    normalize_cover_image,
    normalize_tag_id,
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

    def test_offline_prepare_gui_preview_and_later_box_deploy(self) -> None:
        tmpdir = tempfile.TemporaryDirectory()
        self.addCleanup(tmpdir.cleanup)
        staging_dir = os.path.join(tmpdir.name, "prepared_albums")

        offline_transport = LocalNetworkTransport(
            host="127.0.0.1",
            port=1,
            timeout=0.2,
        )
        self.addCleanup(offline_transport.close)

        helper_suite = TestSpotifyImporterWithLiveBackend()
        helper_suite.transport = offline_transport
        importer = helper_suite._build_importer_with_mock_spotdl(
            _make_png_bytes(420, 420, "RGB"),
            track_count=3,
        )
        importer.staging_dir = staging_dir

        app = JoniBoxManagerApp(
            transport=offline_transport,
            importer=importer,
            auto_connect=False,
            confirm_actions=False,
        )
        app.withdraw()
        self.addCleanup(lambda: _destroy_ctk_safely(app))

        app.switch_view("importer")
        app.spotify_importer_view.set_spotify_url(
            "https://open.spotify.com/album/4xK1abcDEF9876543210"
        )
        loaded = app.load_spotify_metadata_now()
        self.assertIsNotNone(loaded)
        app.spotify_importer_view.set_audiobook(True)
        self.assertEqual(app.spotify_importer_view.get_tag_id(), "")

        # Prepare offline without JoniBox connection and without tag_id
        prep_result = app.prepare_album_locally_now()
        self.assertIsNotNone(prep_result)
        assert prep_result is not None
        self.assertTrue(prep_result.success, prep_result.error_message)
        self.assertEqual(prep_result.deploy_method, "staged")
        self.assertEqual(prep_result.tag_id, "")
        self.assertTrue(prep_result.audiobook)
        self.assertIn(
            "1 vorbereitetes Album lokal verfügbar",
            app.spotify_importer_view.prepared_count_label.cget("text"),
        )

        # Disconnecting must keep locally prepared albums visible
        app.spotify_importer_view.set_disconnected()
        self.assertIn(
            "1 vorbereitetes Album lokal verfügbar",
            app.spotify_importer_view.prepared_count_label.cget("text"),
        )

        prepared_entries = app.importer.list_prepared_albums()
        self.assertEqual(len(prepared_entries), 1)
        entry = prepared_entries[0]
        self.assertFalse(entry.has_tag)

        # Load prepared album back into preview
        preview_meta = app.load_prepared_album_into_preview_now(entry.folder_path)
        self.assertIsNotNone(preview_meta)
        self.assertEqual(app.spotify_importer_view.get_source_mode(), "local")
        self.assertEqual(app.spotify_importer_view.get_local_directory(), entry.folder_path)
        self.assertTrue(app.spotify_importer_view.is_audiobook())
        self.assertEqual(app.spotify_importer_view.get_tag_id(), "")

        # Connect to live JoniBox later, adopt scanned tag, and deploy without re-downloading
        backend = _LiveBackendHarness(os.path.join(tmpdir.name, "pi"))
        self.addCleanup(backend.stop)
        offline_transport.configure(host="127.0.0.1", port=backend.port)
        offline_transport.timeout = 3.0
        app.connection_bar.set_connection_params("127.0.0.1", backend.port, "")
        health = app.connect_manual_now()
        self.assertTrue(health.connected, health.error_message)

        backend.state_machine.on_tag_placed("PREP_TAG_88", now=5000.0)
        adopted = app.adopt_last_unknown_tag_now()
        self.assertEqual(adopted, "PREP_TAG_88")

        # Ensure spotdl subprocess is not invoked again during prepared album upload
        importer._subprocess_factory = MagicMock(
            side_effect=AssertionError("spotdl must not run when uploading prepared album")
        )
        app.spotify_importer_view.set_transfer_mode("rest")
        deploy_result = app.deploy_prepared_album_now(entry.folder_name)
        self.assertIsNotNone(deploy_result)
        assert deploy_result is not None
        self.assertTrue(deploy_result.success, deploy_result.error_message)
        self.assertEqual(deploy_result.tag_id, "PREP_TAG_88")
        self.assertEqual(deploy_result.deploy_method, "rest")
        self.assertIn("1 Album", app.spotify_importer_view.library_count_label.cget("text"))

        # Prepared album remains locally with updated tag until explicitly deleted
        updated_entries = app.importer.list_prepared_albums()
        self.assertEqual(len(updated_entries), 1)
        self.assertEqual(updated_entries[0].tag_id, "PREP_TAG_88")

        indexed = backend.library_scanner.get_album("PREP_TAG_88")
        self.assertIsNotNone(indexed)
        assert indexed is not None
        self.assertTrue(indexed.audiobook)

        self.assertTrue(app.delete_prepared_album_now(entry.folder_name))
        self.assertIn(
            "0 vorbereitete Alben lokal verfügbar",
            app.spotify_importer_view.prepared_count_label.cget("text"),
        )


class TestOfflineAlbumPreparation(unittest.TestCase):
    """Unit and integration tests for offline album staging and delayed deployment."""

    def test_prepared_album_model_and_default_staging_dir(self) -> None:
        entry = PreparedAlbumEntry.from_dict(
            {
                "folder_name": "Die drei - Das Bergmonster",
                "folder_path": "/tmp/prepared/Die drei - Das Bergmonster",
                "titel": "Das Bergmonster",
                "interpret": "Die drei ???",
                "tag_id": "",
                "track_count": 5,
                "audiobook": "true",
                "has_cover": True,
            }
        )
        self.assertFalse(entry.has_tag)
        self.assertTrue(entry.audiobook)
        self.assertEqual(entry.track_count, 5)
        self.assertEqual(entry.to_dict()["titel"], "Das Bergmonster")

        with tempfile.TemporaryDirectory() as tmpdir:
            with patch.dict(os.environ, {"LOCALAPPDATA": tmpdir}, clear=False):
                self.assertEqual(
                    get_default_staging_dir(),
                    os.path.abspath(
                        os.path.join(tmpdir, "JoniBoxManager", "prepared_albums")
                    ),
                )

    def test_offline_spotify_and_local_staging_listing_inplace_update_and_delete(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            staging_dir = os.path.join(tmpdir, "staging")
            local_source_dir = os.path.join(tmpdir, "raw_local_album")
            os.makedirs(local_source_dir, exist_ok=True)
            for idx in (1, 2):
                mp3_path = os.path.join(local_source_dir, f"{idx} - Kapitel {idx}.mp3")
                with open(mp3_path, "wb") as handle:
                    handle.write(_make_minimal_mp3_bytes())

            never_called_transport = MagicMock()
            never_called_transport.upload_album.side_effect = AssertionError(
                "Transport must not be called during offline preparation"
            )
            never_called_transport.rescan_library.side_effect = AssertionError(
                "Transport must not be called during offline preparation"
            )

            helper = TestSpotifyImporterWithLiveBackend()
            helper.transport = never_called_transport
            spotify_importer = helper._build_importer_with_mock_spotdl(
                _make_png_bytes(350, 350, "RGB"),
                track_count=2,
            )
            spotify_importer.staging_dir = staging_dir

            # 1. Stage Spotify album offline without tag_id
            spot_updates: list[ImportProgressUpdate] = []
            spot_res = spotify_importer.prepare_album_locally(
                spotify_url="https://open.spotify.com/album/4xK1abcDEF9876543210",
                tag_id="",
                audiobook=True,
                on_progress=spot_updates.append,
            )
            self.assertTrue(spot_res.success, spot_res.error_message)
            self.assertEqual(spot_res.deploy_method, "staged")
            self.assertEqual(spot_res.tag_id, "")
            self.assertEqual(spot_updates[-1].stage, "completed")
            assert spot_res.local_package_path is not None
            self.assertTrue(os.path.isfile(os.path.join(spot_res.local_package_path, "cover.jpg")))

            # 2. Stage local folder offline without tag_id
            local_res = spotify_importer.prepare_local_folder_locally(
                local_dir=local_source_dir,
                tag_id="",
                title_override="Meine Gutenachtgeschichten",
                artist_override="Erzähler",
                audiobook=False,
            )
            self.assertTrue(local_res.success, local_res.error_message)
            self.assertEqual(local_res.deploy_method, "staged")
            self.assertFalse(os.path.exists(os.path.join(local_source_dir, "album.json")))

            # 3. List staged albums sorted by title
            entries = spotify_importer.list_prepared_albums()
            self.assertEqual(len(entries), 2)
            self.assertEqual(
                [e.titel for e in entries],
                ["Das Gespensterschloss", "Meine Gutenachtgeschichten"],
            )
            self.assertTrue(all(e.has_cover for e in entries))
            self.assertFalse(any(e.has_tag for e in entries))

            # 4. In-place re-preparation of an already staged folder updates tag_id cleanly
            staged_local_dir = local_res.local_package_path
            assert staged_local_dir is not None
            re_prep = spotify_importer.prepare_local_folder_locally(
                local_dir=staged_local_dir,
                tag_id="TAG_INLINE_01",
                title_override="Meine Gutenachtgeschichten",
                artist_override="Erzähler",
                audiobook=True,
            )
            self.assertTrue(re_prep.success, re_prep.error_message)
            meta_reloaded = scan_local_album_metadata(staged_local_dir)
            self.assertEqual(meta_reloaded.tag_id, "TAG_INLINE_01")
            self.assertTrue(meta_reloaded.audiobook)

            # 5. Path traversal protection on delete and safe removal
            outside_dir = os.path.join(tmpdir, "outside_keep")
            os.makedirs(outside_dir, exist_ok=True)
            self.assertFalse(spotify_importer.delete_prepared_album("../outside_keep"))
            self.assertTrue(os.path.isdir(outside_dir))

            self.assertTrue(spotify_importer.delete_prepared_album(local_res.folder_name))
            self.assertEqual(len(spotify_importer.list_prepared_albums()), 1)

            # 6. Deploying a prepared album without tag_id succeeds as an unassigned upload (Milestone 12)
            backend = _LiveBackendHarness(os.path.join(tmpdir, "pi"))
            self.addCleanup(backend.stop)
            live_transport = LocalNetworkTransport(
                host="127.0.0.1", port=backend.port, timeout=3.0
            )
            self.addCleanup(live_transport.close)
            spotify_importer.transport = live_transport

            unassigned_deploy = spotify_importer.deploy_prepared_album(
                spot_res.folder_name,
                deploy_mode="rest",
            )
            self.assertTrue(unassigned_deploy.success, unassigned_deploy.error_message)
            self.assertEqual(unassigned_deploy.tag_id, "")
            self.assertIsNone(backend.library_scanner.get_album(""))
            unassigned_album = backend.library_scanner.find_album(spot_res.folder_name)
            self.assertIsNotNone(unassigned_album)
            assert unassigned_album is not None
            self.assertFalse(unassigned_album.assigned)

            # 7. Assign a tag_id later via deploy_prepared_album and verify RFID playback
            deployed = spotify_importer.deploy_prepared_album(
                spot_res.folder_name,
                tag_id="OFFLINE_TO_BOX_99",
                deploy_mode="rest",
            )
            self.assertTrue(deployed.success, deployed.error_message)
            self.assertEqual(deployed.deploy_method, "rest")
            self.assertEqual(deployed.tag_id, "OFFLINE_TO_BOX_99")

            album_on_box = backend.library_scanner.get_album("OFFLINE_TO_BOX_99")
            self.assertIsNotNone(album_on_box)
            assert album_on_box is not None
            self.assertEqual(album_on_box.titel, "Das Gespensterschloss")
            self.assertTrue(album_on_box.audiobook)

            backend.state_machine.on_tag_placed("OFFLINE_TO_BOX_99", now=6000.0)
            self.assertEqual(backend.state_machine.get_screen_mode(), ScreenMode.PLAYING)

    def test_nfc_tools_serial_normalization_and_ui_pipeline(self) -> None:
        # 7-byte NTAG215 serials in all common formats -> SimpleMFRC522 decimal ID
        expected_7byte_id = "584191142244"
        for serial in (
            "04:81:69:72:A1:B2:C3",
            "04-81-69-72-a1-b2-c3",
            "04 81 69 72 A1 B2 C3",
            "04816972A1B2C3",
        ):
            self.assertTrue(is_nfc_tools_serial(serial))
            self.assertEqual(normalize_tag_id(serial), expected_7byte_id)

        # 4-byte Mifare serial separated by ':', '-', or spaces
        self.assertTrue(is_nfc_tools_serial("A1:B2:C3:D4"))
        self.assertEqual(normalize_tag_id("A1:B2:C3:D4"), "694488912900")
        self.assertEqual(normalize_tag_id("a1-b2-c3-d4"), "694488912900")

        # Existing JoniBox decimal IDs and custom/legacy identifiers remain unchanged
        for passthrough in ("584191142244", "04A23B5C", "TAG_001", "DEAD_BEEF_99", ""):
            self.assertFalse(is_nfc_tools_serial(passthrough))
            self.assertEqual(normalize_tag_id(passthrough), passthrough)

        # View converts NFC Tools serial on get_tag_id / FocusOut and updates hint label
        root = ctk.CTk()
        root.withdraw()
        self.addCleanup(lambda: _destroy_ctk_safely(root))

        view = SpotifyImporterView(root)
        view.set_tag_id("04:81:69:72:A1:B2:C3")
        converted = view.get_tag_id()
        self.assertEqual(converted, expected_7byte_id)
        self.assertEqual(view.tag_id_entry.get().strip(), expected_7byte_id)
        self.assertIn(expected_7byte_id, view.last_unknown_tag_hint_label.cget("text"))

        # End-to-end offline staging + deployment accepts 7-byte serial and stores decimal ID
        with tempfile.TemporaryDirectory() as tmpdir:
            staging_dir = os.path.join(tmpdir, "staging")
            backend = _LiveBackendHarness(os.path.join(tmpdir, "pi"))
            self.addCleanup(backend.stop)
            transport = LocalNetworkTransport(
                host="127.0.0.1", port=backend.port, timeout=3.0
            )
            self.addCleanup(transport.close)

            helper = TestSpotifyImporterWithLiveBackend()
            helper.transport = transport
            importer = helper._build_importer_with_mock_spotdl(
                _make_png_bytes(400, 400, "RGB"),
                track_count=2,
            )
            importer.staging_dir = staging_dir

            prep_res = importer.prepare_album_locally(
                spotify_url="https://open.spotify.com/album/4xK1abcDEF9876543210",
                tag_id="04:81:69:72:A1:B2:C3",
            )
            self.assertTrue(prep_res.success, prep_res.error_message)
            self.assertEqual(prep_res.tag_id, expected_7byte_id)

            entries = importer.list_prepared_albums()
            self.assertEqual(len(entries), 1)
            self.assertEqual(entries[0].tag_id, expected_7byte_id)

            deploy_res = importer.deploy_prepared_album(
                entries[0].folder_name,
                deploy_mode="rest",
            )
            self.assertTrue(deploy_res.success, deploy_res.error_message)
            self.assertEqual(deploy_res.tag_id, expected_7byte_id)
            self.assertIsNotNone(backend.library_scanner.get_album(expected_7byte_id))

    def test_ensure_deno_available_and_zero_file_error_details(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            spotdl_home = os.path.join(tmpdir, ".spotdl")
            os.makedirs(spotdl_home, exist_ok=True)
            fake_deno = os.path.join(
                spotdl_home, "deno.exe" if os.name == "nt" else "deno"
            )

            def _fake_download_deno():
                from pathlib import Path

                with open(fake_deno, "wb") as handle:
                    handle.write(b"DENO")
                return Path(fake_deno)

            importer = SpotifyImporter(transport=MagicMock())
            with patch(
                "jonibox_manager.spotify_importer.shutil.which", return_value=None
            ), patch(
                "jonibox_manager.spotify_importer.os.path.expanduser",
                return_value=tmpdir,
            ), patch(
                "spotdl.utils.deno.get_deno_path", return_value=None
            ), patch(
                "spotdl.utils.config.get_spotdl_path", return_value=spotdl_home
            ), patch(
                "spotdl.utils.deno.download_deno", side_effect=_fake_download_deno
            ) as dl_mock:
                resolved = importer.ensure_deno_available()
                dl_mock.assert_called_once()
                self.assertEqual(resolved, os.path.realpath(fake_deno))

            # Verify zero-file exit surfaces spotdl error line
            def _fake_zero_file_popen(cmd, **_kwargs):
                out_dir = os.path.dirname(cmd[cmd.index("--output") + 1])
                os.makedirs(out_dir, exist_ok=True)
                return _FakeSpotDLProcess(
                    stdout_lines=[
                        "Found 1 songs in Test (Album)",
                        "Some YouTube downloads require Deno.",
                        "AudioProviderError: YT-DLP download error - https://music.youtube.com/watch?v=test",
                    ],
                    returncode=0,
                )

            err_importer = SpotifyImporter(
                transport=MagicMock(),
                subprocess_factory=_fake_zero_file_popen,
                spotdl_executable="spotdl",
            )
            with self.assertRaises(SpotifyImportError) as ctx:
                err_importer.download_with_spotdl(
                    "https://open.spotify.com/album/4xK1abcDEF9876543210",
                    os.path.join(tmpdir, "out"),
                )
            self.assertIn("AudioProviderError", str(ctx.exception))

    def test_track_checklist_selection_per_track_colors_and_errors(self) -> None:
        tracks = [
            SpotifyTrackPreview(
                1, "Kapitel 1", "Die drei ???", 120, "https://open.spotify.com/track/trk00000001"
            ),
            SpotifyTrackPreview(
                2, "Kapitel 2", "Die drei ???", 150, "https://open.spotify.com/track/trk00000002"
            ),
            SpotifyTrackPreview(
                3, "Kapitel 3", "Die drei ???", 180, "https://open.spotify.com/track/trk00000003"
            ),
        ]

        # 1. SpotDLProgressParser emits per-track active, success, and error updates
        parser = SpotDLProgressParser(expected_tracks=3, tracks=tracks)
        u_act = parser.parse_line("Die drei ??? - Kapitel 1: Downloading")
        self.assertIsNotNone(u_act)
        assert u_act is not None
        self.assertEqual(u_act.track_number, 1)
        self.assertEqual(u_act.track_status, "active")

        u_ok = parser.parse_line('Downloaded "Die drei ??? - Kapitel 1": https://audio.test/1')
        self.assertIsNotNone(u_ok)
        assert u_ok is not None
        self.assertEqual(u_ok.track_number, 1)
        self.assertEqual(u_ok.track_status, "success")

        u_err = parser.parse_line(
            "https://open.spotify.com/track/trk00000002 - AudioProviderError: YT-DLP download error"
        )
        self.assertIsNotNone(u_err)
        assert u_err is not None
        self.assertEqual(u_err.track_number, 2)
        self.assertEqual(u_err.track_status, "error")
        self.assertIn("AudioProviderError", u_err.track_error or "")

        # 2. GUI checklist supports unchecking, color states (blue/green/red), and error text
        root = ctk.CTk()
        root.withdraw()
        self.addCleanup(lambda: _destroy_ctk_safely(root))

        view = SpotifyImporterView(root)
        meta = SpotifyAlbumMetadata(
            source_url="https://open.spotify.com/album/4xK1abcDEF9876543210",
            canonical_url="https://open.spotify.com/album/4xK1abcDEF9876543210",
            spotify_id="4xK1abcDEF9876543210",
            title="Das Gespensterschloss",
            artist="Die drei ???",
            track_count=3,
            tracks=tracks,
            cover_image_bytes=normalize_cover_image(_make_png_bytes(500, 500, "RGB")),
        )
        view.display_metadata(meta)
        self.assertEqual(view.get_selected_track_numbers(), {1, 2, 3})
        self.assertEqual(view.get_excluded_track_numbers(), set())

        view.set_track_checked(2, False)
        self.assertEqual(view.get_selected_track_numbers(), {1, 3})
        self.assertEqual(view.get_excluded_track_numbers(), {2})
        self.assertEqual(view._track_rows[2].status, "excluded")

        view.update_progress(
            ImportProgressUpdate(
                stage="downloading",
                progress=0.3,
                message="30% (Lade Audio – Titel 1 von 2: Kapitel 1)",
                track_number=1,
                track_status="active",
            )
        )
        self.assertEqual(view._track_rows[1].frame.cget("fg_color"), "#1E3A5F")
        self.assertEqual(view._track_rows[1].status, "active")

        view.update_progress(
            ImportProgressUpdate(
                stage="downloading",
                progress=0.6,
                message="60% (Titel 1 von 2 geladen)",
                track_number=1,
                track_status="success",
            )
        )
        self.assertEqual(view._track_rows[1].frame.cget("fg_color"), "#193829")
        self.assertEqual(view._track_rows[1].status, "success")

        view.update_progress(
            ImportProgressUpdate(
                stage="downloading",
                progress=0.8,
                message="Fehler bei Titel 3",
                track_number=3,
                track_status="error",
                track_error="AudioProviderError: YT-DLP download error",
            )
        )
        self.assertEqual(view._track_rows[3].frame.cget("fg_color"), "#3D1E24")
        self.assertIn(
            "AudioProviderError",
            view._track_rows[3].status_label.cget("text"),
        )

        # 3. Selective download omits unchecked track 2 and surfaces per-track error on missing track 3
        with tempfile.TemporaryDirectory() as tmpdir:
            staging_dir = os.path.join(tmpdir, "staging")
            captured_cmds: list[list[str]] = []

            def _selective_popen(cmd, **_kwargs):
                captured_cmds.append(list(cmd))
                out_dir = os.path.dirname(cmd[cmd.index("--output") + 1])
                os.makedirs(out_dir, exist_ok=True)
                # Only track 1 succeeds when requested; track 3 fails with AudioProviderError
                if "https://open.spotify.com/track/trk00000001" in cmd:
                    with open(os.path.join(out_dir, "1 - Kapitel 1.mp3"), "wb") as handle:
                        handle.write(_make_minimal_mp3_bytes())
                return _FakeSpotDLProcess(
                    stdout_lines=[
                        *(
                            [
                                "Die drei ??? - Kapitel 1: Downloading",
                                'Downloaded "Die drei ??? - Kapitel 1": https://audio.test/1',
                            ]
                            if "https://open.spotify.com/track/trk00000001" in cmd
                            else []
                        ),
                        "Die drei ??? - Kapitel 3: Downloading",
                        "Die drei ??? - Kapitel 3: Error",
                        "AudioProviderError: Video unavailable",
                        "https://open.spotify.com/track/trk00000003 - AudioProviderError: Video unavailable",
                    ],
                    returncode=0,
                )

            importer = SpotifyImporter(
                transport=MagicMock(),
                metadata_fetcher=lambda _url: meta,
                subprocess_factory=_selective_popen,
                spotdl_executable="spotdl",
                staging_dir=staging_dir,
            )

            updates: list[ImportProgressUpdate] = []
            app = JoniBoxManagerApp(
                transport=MagicMock(),
                importer=importer,
                auto_connect=False,
                confirm_actions=False,
            )
            app.withdraw()
            self.addCleanup(lambda: _destroy_ctk_safely(app))

            app.spotify_importer_view.display_metadata(meta)
            app.spotify_importer_view.set_track_checked(2, False)

            # Hook progress updates to verify backend emitted green/red per-track updates
            orig_update = app.spotify_importer_view.update_progress

            def _record_and_apply(upd: ImportProgressUpdate) -> None:
                updates.append(upd)
                orig_update(upd)

            app.spotify_importer_view.update_progress = _record_and_apply  # type: ignore[method-assign]
            prep_res = app.prepare_album_locally_now(
                spotify_url="https://open.spotify.com/album/4xK1abcDEF9876543210",
            )
            self.assertIsNotNone(prep_res)
            assert prep_res is not None
            self.assertTrue(prep_res.success, prep_res.error_message)
            self.assertEqual(prep_res.track_count, 1)

            # spotdl initial call only included track 1 and track 3 URLs (never track 2),
            # then retries only missing track 3 with single-threaded fallback providers
            self.assertGreaterEqual(len(captured_cmds), 2)
            self.assertIn("https://open.spotify.com/track/trk00000001", captured_cmds[0])
            self.assertNotIn("https://open.spotify.com/track/trk00000002", captured_cmds[0])
            self.assertIn("https://open.spotify.com/track/trk00000003", captured_cmds[0])
            for retry_cmd in captured_cmds[1:]:
                self.assertIn("https://open.spotify.com/track/trk00000003", retry_cmd)
                self.assertNotIn("https://open.spotify.com/track/trk00000001", retry_cmd)
                self.assertNotIn("https://open.spotify.com/track/trk00000002", retry_cmd)
                self.assertIn("--threads", retry_cmd)
                self.assertEqual(retry_cmd[retry_cmd.index("--threads") + 1], "1")
                self.assertIn("--audio", retry_cmd)
                audio_idx = retry_cmd.index("--audio")
                self.assertEqual(retry_cmd[audio_idx + 1 : audio_idx + 3], ["youtube-music", "youtube"])

            # Track 1 row is green, Track 2 row is excluded, Track 3 row is red with error
            self.assertEqual(app.spotify_importer_view._track_rows[1].status, "success")
            self.assertEqual(app.spotify_importer_view._track_rows[2].status, "excluded")
            self.assertEqual(app.spotify_importer_view._track_rows[3].status, "error")
            self.assertIn(
                "Video unavailable",
                app.spotify_importer_view._track_rows[3].status_label.cget("text"),
            )

            # Selecting zero tracks fails cleanly
            app.spotify_importer_view.deselect_all_tracks()
            empty_res = app.prepare_album_locally_now(
                spotify_url="https://open.spotify.com/album/4xK1abcDEF9876543210",
            )
            self.assertIsNotNone(empty_res)
            assert empty_res is not None
            self.assertFalse(empty_res.success)
            self.assertIn("mindestens einen Titel", empty_res.error_message or "")

            # Local directory selective exclusion skips unchecked track 2
            local_dir = os.path.join(tmpdir, "local_src")
            os.makedirs(local_dir, exist_ok=True)
            for idx in (1, 2, 3):
                with open(os.path.join(local_dir, f"{idx} - Spur {idx}.mp3"), "wb") as handle:
                    handle.write(_make_minimal_mp3_bytes())
            local_res = importer.prepare_local_folder_locally(
                local_dir=local_dir,
                title_override="Lokal Selektiv",
                artist_override="Tester",
                excluded_track_numbers={2},
            )
            self.assertTrue(local_res.success, local_res.error_message)
            self.assertEqual(local_res.track_count, 2)
            assert local_res.local_package_path is not None
            packaged_files = sorted(
                f for f in os.listdir(local_res.local_package_path) if f.endswith(".mp3")
            )
            self.assertEqual(packaged_files, ["01 - Spur 1.mp3", "03 - Spur 3.mp3"])

    def test_multidisc_track_renumbering_and_stale_excluded_cleanup(self) -> None:
        raw_multidisc_tracks = [
            SpotifyTrackPreview(
                1, "Giraffenaffenzeit", "Giraffenaffen", 120, "https://open.spotify.com/track/disc1trk01"
            ),
            SpotifyTrackPreview(
                2, "Lied Zwei", "Giraffenaffen", 130, "https://open.spotify.com/track/disc1trk02"
            ),
            SpotifyTrackPreview(
                1,
                "Giraffenaffenzeit - Sing mit",
                "Giraffenaffen",
                120,
                "https://open.spotify.com/track/disc2trk01",
            ),
            SpotifyTrackPreview(
                2,
                "Lied Zwei - Sing mit",
                "Giraffenaffen",
                130,
                "https://open.spotify.com/track/disc2trk02",
            ),
        ]
        meta = SpotifyAlbumMetadata(
            source_url="https://open.spotify.com/album/5VZGaclaVcOskXydrnfbRd",
            canonical_url="https://open.spotify.com/album/5VZGaclaVcOskXydrnfbRd",
            spotify_id="5VZGaclaVcOskXydrnfbRd",
            title="Giraffenaffen 3",
            artist="Giraffenaffen",
            track_count=4,
            tracks=list(raw_multidisc_tracks),
            cover_image_bytes=_make_png_bytes(500, 500, "RGB"),
        )

        with tempfile.TemporaryDirectory() as tmpdir:
            staging_dir = os.path.join(tmpdir, "staging")
            slug = build_album_slug("Giraffenaffen 3", "Giraffenaffen")
            album_dir = os.path.join(staging_dir, slug)
            os.makedirs(album_dir, exist_ok=True)
            # Simulate leftover files from an earlier full run where Disc 2 used leading 01/02
            stale_files = [
                "01 - Giraffenaffenzeit.mp3",
                "01 - Giraffenaffenzeit - Sing mit.mp3",
                "02 - Lied Zwei - Sing mit.mp3",
            ]
            for name in stale_files:
                with open(os.path.join(album_dir, name), "wb") as handle:
                    handle.write(_make_minimal_mp3_bytes())

            captured_cmds: list[list[str]] = []

            def _selective_multidisc_popen(cmd, **_kwargs):
                captured_cmds.append(list(cmd))
                out_dir = os.path.dirname(cmd[cmd.index("--output") + 1])
                os.makedirs(out_dir, exist_ok=True)
                with open(os.path.join(out_dir, "02 - Lied Zwei.mp3"), "wb") as handle:
                    handle.write(_make_minimal_mp3_bytes())
                return _FakeSpotDLProcess(
                    stdout_lines=[
                        'Skipping "Giraffenaffen - Giraffenaffenzeit" (file already exists)',
                        'Downloaded "Giraffenaffen - Lied Zwei": https://audio.test/2',
                    ],
                    returncode=0,
                )

            importer = SpotifyImporter(
                transport=MagicMock(),
                metadata_fetcher=lambda _url: meta,
                subprocess_factory=_selective_multidisc_popen,
                spotdl_executable="spotdl",
                staging_dir=staging_dir,
            )

            # Uncheck Disc 2 ("Sing mit", normalized tracks 3 and 4)
            res = importer.prepare_album_locally(
                spotify_url=meta.canonical_url,
                metadata=meta,
                excluded_track_numbers={3, 4},
            )
            self.assertTrue(res.success, res.error_message)
            self.assertEqual([t.track_number for t in meta.tracks], [1, 2, 3, 4])
            self.assertEqual(len(captured_cmds), 1)
            self.assertIn("https://open.spotify.com/track/disc1trk01", captured_cmds[0])
            self.assertIn("https://open.spotify.com/track/disc1trk02", captured_cmds[0])
            self.assertNotIn("https://open.spotify.com/track/disc2trk01", captured_cmds[0])
            self.assertNotIn("https://open.spotify.com/track/disc2trk02", captured_cmds[0])

            remaining_mp3s = sorted(
                f for f in os.listdir(album_dir) if f.lower().endswith(".mp3")
            )
            self.assertEqual(
                remaining_mp3s,
                ["01 - Giraffenaffenzeit.mp3", "02 - Lied Zwei.mp3"],
            )

            # When all tracks of a 2-disc album are kept, Disc 2 files (01/02 - ... Sing mit) renumber to 03/04
            full_dir = os.path.join(tmpdir, "full_multidisc")
            os.makedirs(full_dir, exist_ok=True)
            for fname in [
                "01 - Giraffenaffenzeit.mp3",
                "02 - Lied Zwei.mp3",
                "01 - Giraffenaffenzeit - Sing mit.mp3",
                "02 - Lied Zwei - Sing mit.mp3",
            ]:
                with open(os.path.join(full_dir, fname), "wb") as handle:
                    handle.write(_make_minimal_mp3_bytes())

            _titel, _artist, renumbered, _cover = importer.assemble_package(
                album_dir=full_dir,
                tag_id="1234567890",
                titel="Giraffenaffen 3",
                interpret="Giraffenaffen",
                cover_bytes=_make_png_bytes(500, 500, "RGB"),
                allow_empty_tag=True,
                tracks=meta.tracks,
            )
            self.assertEqual(
                sorted(os.path.basename(p) for p in renumbered),
                [
                    "01 - Giraffenaffenzeit.mp3",
                    "02 - Lied Zwei.mp3",
                    "03 - Giraffenaffenzeit - Sing mit.mp3",
                    "04 - Lied Zwei - Sing mit.mp3",
                ],
            )

    def test_rate_limit_automatic_track_retry_recovers_failed_song(self) -> None:
        tracks = [
            SpotifyTrackPreview(
                1, "Track Eins", "Tester", 120, "https://open.spotify.com/track/rtrk0001"
            ),
            SpotifyTrackPreview(
                2, "Track Zwei", "Tester", 120, "https://open.spotify.com/track/rtrk0002"
            ),
            SpotifyTrackPreview(
                3, "Track Drei", "Tester", 120, "https://open.spotify.com/track/rtrk0003"
            ),
        ]

        with tempfile.TemporaryDirectory() as tmpdir:
            out_dir = os.path.join(tmpdir, "album")
            captured_cmds: list[list[str]] = []

            def _retry_recover_popen(cmd, **_kwargs):
                captured_cmds.append(list(cmd))
                call_num = len(captured_cmds)
                os.makedirs(out_dir, exist_ok=True)
                if call_num == 1:
                    # Attempt 1 downloads 1 & 2, fails 3 due to YT-DLP rate limit
                    for fname in ["01 - Track Eins.mp3", "02 - Track Zwei.mp3"]:
                        with open(os.path.join(out_dir, fname), "wb") as handle:
                            handle.write(_make_minimal_mp3_bytes())
                    return _FakeSpotDLProcess(
                        stdout_lines=[
                            'Downloaded "Tester - Track Eins": https://audio.test/1',
                            'Downloaded "Tester - Track Zwei": https://audio.test/2',
                            "Tester - Track Drei: Downloading",
                            "Tester - Track Drei: Error",
                            "https://open.spotify.com/track/rtrk0003 - AudioProviderError: YT-DLP download error - HTTP Error 429",
                        ],
                        returncode=0,
                    )

                # Retry round succeeds for track 3 with single thread + fallback providers
                with open(os.path.join(out_dir, "03 - Track Drei.mp3"), "wb") as handle:
                    handle.write(_make_minimal_mp3_bytes())
                return _FakeSpotDLProcess(
                    stdout_lines=[
                        'Downloaded "Tester - Track Drei": https://audio.test/3',
                    ],
                    returncode=0,
                )

            importer = SpotifyImporter(
                transport=MagicMock(),
                subprocess_factory=_retry_recover_popen,
                spotdl_executable="spotdl",
            )

            updates: list[ImportProgressUpdate] = []
            files = importer.download_with_spotdl(
                spotify_url="https://open.spotify.com/album/4xK1abcDEF9876543210",
                output_dir=out_dir,
                source_type="album",
                expected_tracks=3,
                on_progress=updates.append,
                tracks=tracks,
                retry_delay_seconds=0.0,
            )

            self.assertEqual(
                [os.path.basename(f) for f in files],
                ["01 - Track Eins.mp3", "02 - Track Zwei.mp3", "03 - Track Drei.mp3"],
            )
            self.assertEqual(len(captured_cmds), 2)
            retry_cmd = captured_cmds[1]
            self.assertIn("https://open.spotify.com/track/rtrk0003", retry_cmd)
            self.assertNotIn("https://open.spotify.com/track/rtrk0001", retry_cmd)
            self.assertNotIn("https://open.spotify.com/track/rtrk0002", retry_cmd)
            self.assertIn("--threads", retry_cmd)
            self.assertEqual(retry_cmd[retry_cmd.index("--threads") + 1], "1")
            audio_idx = retry_cmd.index("--audio")
            self.assertEqual(retry_cmd[audio_idx + 1 : audio_idx + 3], ["youtube-music", "youtube"])

            track3_statuses = [
                u.track_status for u in updates if u.track_number == 3 and u.track_status
            ]
            # Track 3 transitions error -> active (retrying) -> success
            self.assertIn("error", track3_statuses)
            self.assertIn("active", track3_statuses)
            self.assertEqual(track3_statuses[-1], "success")

            # Also verify recovering when attempt 1 produced zero audio files
            out_dir_zero = os.path.join(tmpdir, "album_zero_first")
            zero_calls: list[list[str]] = []

            def _zero_then_ok_popen(cmd, **_kwargs):
                zero_calls.append(list(cmd))
                os.makedirs(out_dir_zero, exist_ok=True)
                if len(zero_calls) == 1:
                    return _FakeSpotDLProcess(
                        stdout_lines=[
                            "https://open.spotify.com/track/rtrk0001 - AudioProviderError: YT-DLP download error - HTTP Error 429",
                        ],
                        returncode=1,
                    )
                for fname in [
                    "01 - Track Eins.mp3",
                    "02 - Track Zwei.mp3",
                    "03 - Track Drei.mp3",
                ]:
                    with open(os.path.join(out_dir_zero, fname), "wb") as handle:
                        handle.write(_make_minimal_mp3_bytes())
                return _FakeSpotDLProcess(
                    stdout_lines=[
                        'Downloaded "Tester - Track Eins": https://audio.test/1',
                        'Downloaded "Tester - Track Zwei": https://audio.test/2',
                        'Downloaded "Tester - Track Drei": https://audio.test/3',
                    ],
                    returncode=0,
                )

            zero_importer = SpotifyImporter(
                transport=MagicMock(),
                subprocess_factory=_zero_then_ok_popen,
                spotdl_executable="spotdl",
            )
            recovered = zero_importer.download_with_spotdl(
                spotify_url="https://open.spotify.com/album/4xK1abcDEF9876543210",
                output_dir=out_dir_zero,
                source_type="album",
                expected_tracks=3,
                tracks=tracks,
                retry_delay_seconds=0.0,
            )
            self.assertEqual(len(zero_calls), 2)
            self.assertEqual(len(recovered), 3)


if __name__ == "__main__":
    unittest.main()
