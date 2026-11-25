"""Unit and integration tests for Milestone 12: Library Editor & Smartphone PWA NFC Tagging."""

import gc
import io
import json
import os
import tempfile
import unittest
from unittest.mock import MagicMock, patch

import customtkinter as ctk
from fastapi.testclient import TestClient
from PIL import Image

from jonibox.api.server import APIServer, create_app
from jonibox.audio_engine import AudioEngine, PlaybackStatus
from jonibox.config_manager import ConfigManager
from jonibox.library_scanner import LibraryScanner
from jonibox.nfc_utils import is_nfc_tools_serial, normalize_tag_id
from jonibox.state_machine import ScreenMode, StateMachine
from jonibox_manager.radio_browser import StreamCheckResult
from jonibox_manager.spotify_importer import SpotifyImporter
from jonibox_manager.transport import LocalNetworkTransport, TransportError
from jonibox_manager.ui.app import JoniBoxManagerApp
from jonibox_manager.ui.views.spotify_importer_view import SpotifyImporterView
from jonibox_manager.ui.views.statistics_view import StatisticsDashboardView
from jonibox_manager.ui.widgets.library_editor_dialog import LibraryEditorDialog


def _make_png_bytes(width: int = 300, height: int = 200, color: tuple[int, int, int, int] = (20, 110, 220, 255)) -> bytes:
    """Create in-memory RGBA PNG bytes."""
    img = Image.new("RGBA", (width, height), color)
    buf = io.BytesIO()
    img.save(buf, format="PNG")
    return buf.getvalue()


def _make_minimal_mp3_bytes() -> bytes:
    """Return minimal valid MPEG-1 Layer III frames."""
    return (b"\xff\xfb\x90\x00" + b"\x00" * 413) * 3


def _create_album(
    root_dir: str,
    folder_name: str,
    manifest: dict,
    tracks: tuple[str, ...] = ("01 - Intro.mp3", "02 - Finale.mp3"),
    cover_bytes: bytes | None = None,
    cover_filename: str = "cover.jpg",
) -> str:
    """Create a temporary album directory with album.json, dummy tracks, and optional cover."""
    album_dir = os.path.join(root_dir, folder_name)
    os.makedirs(album_dir, exist_ok=True)
    with open(os.path.join(album_dir, "album.json"), "w", encoding="utf-8") as handle:
        json.dump(manifest, handle, indent=2)
    for trk in tracks:
        with open(os.path.join(album_dir, trk), "wb") as handle:
            handle.write(_make_minimal_mp3_bytes())
    if cover_bytes is not None:
        with open(os.path.join(album_dir, cover_filename), "wb") as handle:
            handle.write(cover_bytes)
    return album_dir


def _destroy_ctk_safely(window: ctk.CTk) -> None:
    """Cancel pending after-callbacks and tear down CustomTkinter cleanly."""
    try:
        for after_id in window.tk.call("after", "info"):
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


class TestNFCUtilsAndDualIndexScanner(unittest.TestCase):
    """Tests for shared NFC normalization and dual-index LibraryScanner behavior."""

    def test_nfc_utils_web_nfc_and_nfc_tools_formats(self) -> None:
        expected_7byte = "584191142244"
        for sample in (
            "04:a2:3b:5c:12:34:56",
            "04:81:69:72:A1:B2:C3",
            "04-81-69-72-a1-b2-c3",
            "04 81 69 72 A1 B2 C3",
            "04816972A1B2C3",
        ):
            self.assertTrue(is_nfc_tools_serial(sample))
        self.assertEqual(normalize_tag_id("04:81:69:72:A1:B2:C3"), expected_7byte)
        self.assertEqual(normalize_tag_id("04:a2:3b:5c:12:34:56"), normalize_tag_id("04-A2-3B-5C-12-34-56"))
        self.assertEqual(normalize_tag_id("04:81:69:72:A1:B2:C3:D4:E5:F6"), expected_7byte)
        self.assertEqual(normalize_tag_id("a1:b2:c3:d4"), "694488912900")
        self.assertEqual(normalize_tag_id(""), "")
        self.assertEqual(normalize_tag_id("TAG_CUSTOM_1"), "TAG_CUSTOM_1")

    def test_dual_index_scanner_keeps_unassigned_separate_from_rfid_lookup(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            _create_album(
                tmpdir,
                "AssignedAlbum",
                {"tag_id": "TAG_100", "titel": "Zugewiesen", "interpret": "Band"},
            )
            _create_album(
                tmpdir,
                "UnassignedAlbum",
                {"tag_id": "", "titel": "Ohne Kachel", "interpret": "Erzähler", "audiobook": True},
            )
            _create_album(
                tmpdir,
                "UnassignedRadio",
                {
                    "tag_id": "",
                    "type": "radio",
                    "titel": "Radio Ohne Tag",
                    "stream_url": "https://example.org/stream.mp3",
                },
                tracks=(),
            )

            scanner = LibraryScanner(tmpdir)
            rfid_map = scanner.scan()

            self.assertEqual(set(rfid_map.keys()), {"TAG_100"})
            self.assertEqual(set(scanner.get_all_albums().keys()), {"TAG_100"})
            self.assertIsNone(scanner.get_album(""))
            self.assertEqual(len(scanner.get_library_entries()), 3)

            found_unassigned = scanner.find_album("UnassignedAlbum")
            self.assertIsNotNone(found_unassigned)
            assert found_unassigned is not None
            self.assertFalse(found_unassigned.assigned)
            self.assertTrue(found_unassigned.audiobook)

            found_radio = scanner.find_album("UnassignedRadio")
            self.assertIsNotNone(found_radio)
            assert found_radio is not None
            self.assertTrue(found_radio.is_radio)
            self.assertFalse(found_radio.assigned)

            # Empty tag read must never match an unassigned album
            cfg = ConfigManager(config_path=os.path.join(tmpdir, "cfg.json"))
            audio = MagicMock(spec=AudioEngine)
            sm = StateMachine(cfg, scanner, audio)
            sm.on_tag_placed("")
            self.assertIsNone(sm.current_album)
            self.assertEqual(sm.get_screen_mode(), ScreenMode.IDLE)


class TestLibraryEditorRESTEndpoints(unittest.TestCase):
    """Tests for tag-free upload, cover GET/PUT, PATCH editing, collision 409, and resets."""

    def setUp(self) -> None:
        self.tmpdir = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmpdir.cleanup)
        self.music_dir = os.path.join(self.tmpdir.name, "music")
        os.makedirs(self.music_dir, exist_ok=True)
        self.config_manager = ConfigManager(
            config_path=os.path.join(self.tmpdir.name, "config.json")
        )
        self.config_manager.save()

        _create_album(
            self.music_dir,
            "Album_One",
            {
                "tag_id": "TAG_ONE",
                "titel": "Album Eins",
                "interpret": "Künstler Eins",
                "audiobook": True,
                "saved_track_index": 1,
                "saved_time_pos": 45.5,
            },
            cover_bytes=_make_png_bytes(120, 120),
            cover_filename="cover.png",
        )
        _create_album(
            self.music_dir,
            "Album_Two",
            {
                "tag_id": "",
                "titel": "Ohne Tag Album",
                "interpret": "Künstler Zwei",
            },
        )
        _create_album(
            self.music_dir,
            "Radio_Tile",
            {
                "tag_id": "TAG_RADIO",
                "type": "radio",
                "titel": "Kinder Radio",
                "interpret": "Live",
                "stream_url": "https://example.org/one.mp3",
                "stations": [
                    {"name": "Sender 1", "stream_url": "https://example.org/one.mp3", "subtitle": "A"}
                ],
            },
            tracks=(),
        )

        self.scanner = LibraryScanner(self.music_dir)
        self.scanner.scan()
        self.audio = MagicMock(spec=AudioEngine)
        self.audio.get_property.return_value = 0.0
        self.audio.poll_status.return_value = PlaybackStatus(time_pos=15.0, duration=120.0)
        self.sm = StateMachine(self.config_manager, self.scanner, self.audio)
        self.app = create_app(self.config_manager, self.sm, self.scanner)
        self.client = TestClient(self.app)

    def test_tag_free_upload_and_cover_etag_token_auth(self) -> None:
        # Tag-free upload succeeds and exposes assigned=False in /api/library and count in /api/status
        up = self.client.post(
            "/api/library/upload",
            data={"titel": "Frisch Hochgeladen", "interpret": "Mama"},
            files={"audio": ("01 - Lied.mp3", _make_minimal_mp3_bytes(), "audio/mpeg")},
        )
        self.assertEqual(up.status_code, 200)
        up_album = up.json()["album"]
        self.assertEqual(up_album["tag_id"], "")
        self.assertFalse(up_album["assigned"])

        status_data = self.client.get("/api/status").json()
        self.assertEqual(status_data["system"]["library_album_count"], 4)

        # Cover GET returns ETag and 304 on If-None-Match
        cover_resp = self.client.get("/api/library/Album_One/cover")
        self.assertEqual(cover_resp.status_code, 200)
        etag = cover_resp.headers.get("etag")
        self.assertTrue(etag)
        not_mod = self.client.get("/api/library/Album_One/cover", headers={"If-None-Match": etag})
        self.assertEqual(not_mod.status_code, 304)

        # Missing cover returns 404
        self.assertEqual(self.client.get("/api/library/Album_Two/cover").status_code, 404)

        # Query ?token= auth works for browser <img> tags while rejecting unauthenticated calls
        self.config_manager.update({"network": {"api_token": "secret-tok"}})
        self.assertEqual(self.client.get("/api/library/Album_One/cover").status_code, 401)
        self.assertEqual(
            self.client.get("/api/library/Album_One/cover?token=secret-tok").status_code,
            200,
        )

    def test_patch_metadata_web_nfc_collision_409_force_reassign_and_active_guard(self) -> None:
        # Place unknown tile on JoniBox; assigning that UID via PATCH starts playback automatically
        self.sm.on_tag_placed("04:a2:3b:5c:12:34:56", now=100.0)
        expected_uid = normalize_tag_id("04:a2:3b:5c:12:34:56")
        self.sm.unknown_tag_display = expected_uid

        patch_ok = self.client.patch(
            "/api/library/Album_Two",
            json={
                "titel": "Umbenanntes Album",
                "interpret": "Neuer Interpret",
                "audiobook": True,
                "tag_id": "04:a2:3b:5c:12:34:56",
                "tracks": [
                    {"file": "01 - Intro.mp3", "title": "Kapitel Eins", "duration": 60},
                    {"file": "02 - Finale.mp3", "title": "Kapitel Zwei", "duration": 90},
                ],
            },
        )
        self.assertEqual(patch_ok.status_code, 200)
        alb_two = patch_ok.json()["album"]
        self.assertEqual(alb_two["tag_id"], expected_uid)
        self.assertTrue(alb_two["assigned"])
        self.assertEqual(alb_two["tracks"][0]["title"], "Kapitel Eins")
        self.assertEqual(self.sm.current_tag, expected_uid)

        # Duplicate tag assignment returns 409 Conflict with conflict details
        conflict = self.client.patch(
            "/api/library/Album_One",
            json={"tag_id": expected_uid},
        )
        self.assertEqual(conflict.status_code, 409)
        conflict_json = conflict.json()
        self.assertEqual(conflict_json["code"], "tag_conflict")
        self.assertEqual(conflict_json["conflict_id"], "Album_Two")

        # force_reassign=True clears Album_Two's tag, stops Album_Two playback, and binds Album_One
        reassigned = self.client.patch(
            "/api/library/Album_One",
            json={"tag_id": expected_uid, "force_reassign": True, "titel": "Album Eins Neu"},
        )
        self.assertEqual(reassigned.status_code, 200)
        data = reassigned.json()["album"]
        self.assertEqual(data["tag_id"], expected_uid)
        self.assertEqual(data["saved_track_index"], 1)
        self.assertAlmostEqual(data["saved_time_pos"], 45.5)
        self.assertEqual(self.scanner.find_album("Album_Two").tag_id, "")
        self.audio.stop.assert_called()

        # Radio PATCH updates stations and rejects invalid URL schemes
        bad_radio = self.client.patch(
            "/api/library/Radio_Tile",
            json={"stream_url": "file:///etc/passwd"},
        )
        self.assertEqual(bad_radio.status_code, 400)

        good_radio = self.client.patch(
            "/api/library/Radio_Tile",
            json={
                "stations": [
                    {"name": "Maus", "stream_url": "https://example.org/maus.mp3", "subtitle": "WDR"},
                    {"name": "Teddy", "stream_url": "https://example.org/teddy.mp3", "subtitle": "Hits"},
                ]
            },
        )
        self.assertEqual(good_radio.status_code, 200)
        self.assertEqual(good_radio.json()["album"]["station_count"], 2)

    def test_put_cover_and_reset_progress_and_statistics(self) -> None:
        # Upload non-square RGBA PNG cover -> normalized 600x600 RGB cover.jpg, removes cover.png
        put_res = self.client.put(
            "/api/library/Album_One/cover",
            files={"file": ("photo.png", _make_png_bytes(800, 500), "image/png")},
        )
        self.assertEqual(put_res.status_code, 200)
        updated = put_res.json()["album"]
        self.assertTrue(updated["cover"].endswith("cover.jpg"))
        self.assertFalse(os.path.exists(os.path.join(self.music_dir, "Album_One", "cover.png")))
        with Image.open(updated["cover"]) as img:
            self.assertEqual(img.size, (600, 600))
            self.assertEqual(img.mode, "RGB")

        # Reject invalid or empty cover upload
        self.assertEqual(
            self.client.put(
                "/api/library/Album_One/cover",
                files={"file": ("broken.jpg", b"not-an-image", "image/jpeg")},
            ).status_code,
            400,
        )

        # Reset progress clears saved_track_index / saved_time_pos and live StateMachine state
        self.sm.on_tag_placed("TAG_ONE", now=500.0)
        reset_prog = self.client.post("/api/library/Album_One/reset-progress")
        self.assertEqual(reset_prog.status_code, 200)
        self.assertEqual(reset_prog.json()["album"]["saved_track_index"], 0)
        self.assertEqual(reset_prog.json()["album"]["saved_time_pos"], 0.0)
        self.assertEqual(self.sm.saved_track_index, 0)
        self.assertEqual(self.sm.saved_time_pos, 0.0)

        # Record statistics, then reset via POST /api/library/{id}/reset-statistics
        self.sm.update(now=512.0)
        self.sm.on_tag_removed("TAG_ONE", now=513.0)
        self.sm.update(now=525.0)
        before_stats = self.client.get("/api/library/Album_One/statistics").json()
        self.assertGreaterEqual(before_stats["album_stats"]["play_count"], 1)

        reset_stats = self.client.post("/api/library/Album_One/reset-statistics")
        self.assertEqual(reset_stats.status_code, 200)
        self.assertEqual(reset_stats.json()["statistics"]["album_stats"]["play_count"], 0)

    def test_pwa_library_editor_and_web_nfc_assets_served(self) -> None:
        lib_js = self.client.get("/web/views/library.js")
        self.assertEqual(lib_js.status_code, 200)
        self.assertIn("NDEFReader", lib_js.text)
        self.assertIn("Ohne Kachel", lib_js.text)
        self.assertIn("Kachel auf JoniBox legen", lib_js.text)

        api_js = self.client.get("/web/api.js")
        self.assertEqual(api_js.status_code, 200)
        self.assertIn("updateAlbum", api_js.text)
        self.assertIn("uploadAlbumCover", api_js.text)
        self.assertIn("resetAlbumProgress", api_js.text)
        self.assertIn("buildCoverUrl", api_js.text)


class TestManagerLibraryEditorGUI(unittest.TestCase):
    """Headless CustomTkinter tests for tag-free upload, filtering, and LibraryEditorDialog."""

    def test_library_editor_dialog_album_radio_and_app_integration(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            music_dir = os.path.join(tmpdir, "music")
            os.makedirs(music_dir, exist_ok=True)
            _create_album(
                music_dir,
                "Album_Edit",
                {
                    "tag_id": "",
                    "titel": "Editierbares Album",
                    "interpret": "Tester",
                    "audiobook": True,
                    "saved_track_index": 1,
                    "saved_time_pos": 33.0,
                    "tracks": [
                        {"file": "01 - Intro.mp3", "title": "Intro", "duration": 40},
                        {"file": "02 - Finale.mp3", "title": "Finale", "duration": 80},
                    ],
                },
                cover_bytes=_make_png_bytes(300, 300),
            )
            _create_album(
                music_dir,
                "Radio_Edit",
                {
                    "tag_id": "TAG_R_EXIST",
                    "type": "radio",
                    "titel": "Mein Radio",
                    "interpret": "Kinderradio",
                    "stream_url": "https://example.org/s1.mp3",
                    "stations": [
                        {"name": "Sender 1", "stream_url": "https://example.org/s1.mp3", "subtitle": "Sub"}
                    ],
                },
                tracks=(),
            )

            cfg = ConfigManager(config_path=os.path.join(tmpdir, "cfg.json"))
            cfg.save()
            scanner = LibraryScanner(music_dir)
            scanner.scan()
            audio = MagicMock(spec=AudioEngine)
            sm = StateMachine(cfg, scanner, audio)
            server = APIServer(cfg, sm, scanner, host="127.0.0.1", port=0)
            self.assertTrue(server.start(startup_timeout=3.0))
            self.addCleanup(lambda: server.stop(timeout=3.0))

            transport = LocalNetworkTransport(host="127.0.0.1", port=server.bound_port, timeout=3.0)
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
            app.update()

            self.assertIn("ohne Kachel", app.spotify_importer_view.library_count_label.cget("text"))
            app.spotify_importer_view.library_filter_menu.set("⚠️ Ohne Kachel")
            app.spotify_importer_view._render_library_rows()
            self.assertEqual(len(app.spotify_importer_view._library_rows), 1)

            # Open editor dialog for unassigned album, edit track title + assign tag + cover
            albums = transport.get_library()
            target_album = next(a for a in albums if a["id"] == "Album_Edit")
            dlg = app.open_library_editor_dialog(target_album)
            dlg.withdraw()
            dlg.titel_entry.delete(0, "end")
            dlg.titel_entry.insert(0, "Neuer Buchtitel")
            dlg.set_tag_id("04:81:69:72:A1:B2:C3")
            dlg._track_entries[0][2].delete(0, "end")
            dlg._track_entries[0][2].insert(0, "Erstes Kapitel")
            dlg._pending_cover_bytes = _make_png_bytes(500, 500, (90, 180, 70, 255))
            self.assertTrue(dlg.save_changes())

            updated = scanner.find_album("Album_Edit")
            self.assertIsNotNone(updated)
            assert updated is not None
            self.assertEqual(updated.titel, "Neuer Buchtitel")
            self.assertEqual(updated.tag_id, "584191142244")
            self.assertEqual(updated.tracks[0].title, "Erstes Kapitel")

            # Open editor dialog in multi-station radio mode
            radio_album = next(a for a in transport.get_library() if a["id"] == "Radio_Edit")
            rdlg = app.open_library_editor_dialog(radio_album)
            rdlg.withdraw()
            rdlg.add_radio_station_row("Sender 2", "https://example.org/s2.mp3", "Neu")
            self.assertTrue(rdlg.save_changes())
            updated_radio = scanner.find_album("Radio_Edit")
            self.assertIsNotNone(updated_radio)
            assert updated_radio is not None
            self.assertEqual(len(updated_radio.stations), 2)

            # Statistics view reset button
            self.assertIsInstance(app.statistics_view, StatisticsDashboardView)
            self.assertTrue(app.reset_album_statistics_now("Album_Edit"))


if __name__ == "__main__":
    unittest.main()
