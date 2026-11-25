"""Unit and integration tests for JoniBox Milestone 3 FastAPI REST backend."""

from datetime import datetime
import io
import json
import os
import tempfile
import unittest
from unittest.mock import MagicMock, mock_open, patch
import zipfile

from fastapi.testclient import TestClient
import httpx

from jonibox.api.routes.status import get_wifi_status
from jonibox.api.server import APIServer, create_app
from jonibox.audio_engine import AudioEngine, PlaybackStatus
from jonibox.config_manager import ConfigManager
from jonibox.library_scanner import LibraryScanner
from jonibox.state_machine import ScreenMode, StateMachine


def _create_album_dir(
    root_dir: str,
    folder_name: str,
    tag_id: str,
    titel: str,
    interpret: str,
    tracks: tuple[str, ...] = ("01 - Intro.mp3", "02 - Kapitel.mp3"),
    with_cover: bool = True,
) -> str:
    """Create a temporary album directory with album.json, dummy audio, and optional cover."""
    album_dir = os.path.join(root_dir, folder_name)
    os.makedirs(album_dir, exist_ok=True)
    with open(os.path.join(album_dir, "album.json"), "w", encoding="utf-8") as handle:
        json.dump({"tag_id": tag_id, "titel": titel, "interpret": interpret}, handle)
    for track in tracks:
        with open(os.path.join(album_dir, track), "wb") as handle:
            handle.write(b"ID3")
    if with_cover:
        with open(os.path.join(album_dir, "cover.jpg"), "wb") as handle:
            handle.write(b"JPG")
    return album_dir


def _build_zip_bytes(entries: dict[str, bytes]) -> bytes:
    """Create an in-memory ZIP archive from a mapping of archive member paths to bytes."""
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w", compression=zipfile.ZIP_DEFLATED) as zf:
        for member_name, data in entries.items():
            zf.writestr(member_name, data)
    return buf.getvalue()


class _ApiTestHarness:
    """Self-contained test environment wiring ConfigManager, LibraryScanner, StateMachine, and FastAPI."""

    def __init__(self, tmpdir: str) -> None:
        self.tmpdir = tmpdir
        self.music_dir = os.path.join(tmpdir, "music")
        os.makedirs(self.music_dir, exist_ok=True)
        self.config_path = os.path.join(tmpdir, "config.json")
        self.config_manager = ConfigManager(config_path=self.config_path)
        self.config_manager.save()

        _create_album_dir(
            self.music_dir,
            "Die_drei_Fragezeichen",
            "TAG_001",
            "Die drei ??? - Das Gespensterschloss",
            "Die drei ???",
        )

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
            time_pos=42.5,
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
        self.restart_mock = MagicMock()
        self.system_commands: list[list[str]] = []
        self.app = create_app(
            config_manager=self.config_manager,
            state_machine=self.state_machine,
            library_scanner=self.library_scanner,
            on_restart_player=self.restart_mock,
            system_command_runner=lambda cmd: (self.system_commands.append(cmd), True)[1],
        )
        self.client = TestClient(self.app)


class TestStatusAndUnknownTagEndpoints(unittest.TestCase):
    """Tests for GET /api/status and GET /api/status/last-unknown-tag."""

    def setUp(self) -> None:
        self.tmpdir = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmpdir.cleanup)
        self.env = _ApiTestHarness(self.tmpdir.name)

    def test_status_idle_playing_and_bedtime_snapshots(self) -> None:
        idle_resp = self.env.client.get("/api/status")
        self.assertEqual(idle_resp.status_code, 200)
        idle_data = idle_resp.json()
        self.assertEqual(idle_data["status"], "ok")
        self.assertEqual(idle_data["device_name"], "JoniBox")
        self.assertEqual(idle_data["screen_mode"], ScreenMode.IDLE.value)
        self.assertFalse(idle_data["is_playing"])
        self.assertEqual(idle_data["volume"]["virtual_volume"], 35)
        self.assertEqual(idle_data["volume"]["max_hardware_limit"], 60)
        self.assertEqual(idle_data["volume"]["real_volume"], 21.0)
        self.assertEqual(idle_data["system"]["library_album_count"], 1)
        self.assertIn("ip_address", idle_data["wifi"])
        self.assertIn("hostname", idle_data["wifi"])

        # Start playback and poll once so track telemetry populates
        self.env.state_machine.on_tag_placed("TAG_001", now=1000.0)
        self.env.state_machine.update(now=1001.0)

        playing_resp = self.env.client.get("/api/status")
        self.assertEqual(playing_resp.status_code, 200)
        playing_data = playing_resp.json()
        self.assertEqual(playing_data["screen_mode"], ScreenMode.PLAYING.value)
        self.assertTrue(playing_data["is_playing"])
        self.assertEqual(playing_data["current_tag"], "TAG_001")
        self.assertEqual(playing_data["playback"]["track_title"], "Kapitel 1")
        self.assertAlmostEqual(playing_data["playback"]["time_pos"], 42.5)
        self.assertAlmostEqual(playing_data["playback"]["duration"], 180.0)

        # Enable bedtime covering current hour -> status reflects bedtime mode
        now_dt = datetime.now()
        next_minute = (now_dt.hour * 60 + now_dt.minute + 1) % (24 * 60)
        end_minute = (next_minute + 60) % (24 * 60)
        start_str = f"{next_minute // 60:02d}:{next_minute % 60:02d}"
        end_str = f"{end_minute // 60:02d}:{end_minute % 60:02d}"
        self.env.config_manager.update(
            {
                "usage_limits": {
                    "enabled": True,
                    "morning_start": start_str,
                    "evening_end": end_str,
                    "weekend_morning_start": start_str,
                    "weekend_evening_end": end_str,
                }
            }
        )
        bedtime_data = self.env.client.get("/api/status").json()
        self.assertTrue(bedtime_data["is_bedtime"])
        self.assertEqual(bedtime_data["screen_mode"], ScreenMode.BEDTIME.value)

    def test_last_unknown_tag_tracking_and_persistence_after_removal(self) -> None:
        empty_resp = self.env.client.get("/api/status/last-unknown-tag")
        self.assertEqual(empty_resp.status_code, 200)
        self.assertEqual(
            empty_resp.json(),
            {"tag_id": None, "last_unknown_tag": None, "has_unknown_tag": False},
        )

        # Scan an unassigned NFC tag and lift it away
        self.env.state_machine.on_tag_placed("04A23B5C", now=1000.0)
        self.env.state_machine.on_tag_removed("04A23B5C", now=1002.0)

        found_resp = self.env.client.get("/api/status/last-unknown-tag")
        self.assertEqual(found_resp.status_code, 200)
        self.assertEqual(
            found_resp.json(),
            {
                "tag_id": "04A23B5C",
                "last_unknown_tag": "04A23B5C",
                "has_unknown_tag": True,
            },
        )

    def test_linux_wifi_status_parsing(self) -> None:
        wireless_content = (
            "Inter-| sta-|   Quality        |   Discarded packets               | Missed | WE\n"
            " face | tus | link level noise |  nwid  crypt   frag  retry   misc | beacon | 22\n"
            " wlan0: 0000   58.  -52.  -256        0      0      0      0      0        0\n"
        )
        iwgetid_res = MagicMock(returncode=0, stdout="FamilienWLAN\n")
        with (
            patch("jonibox.api.routes.status.os.name", "posix"),
            patch("jonibox.api.routes.status.os.path.exists", side_effect=lambda p: p == "/proc/net/wireless"),
            patch("builtins.open", mock_open(read_data=wireless_content)),
            patch("jonibox.api.routes.status.shutil.which", return_value="/sbin/iwgetid"),
            patch("jonibox.api.routes.status.subprocess.run", return_value=iwgetid_res),
            patch("jonibox.api.routes.status._resolve_ip_address", return_value="192.168.178.50"),
        ):
            wifi = get_wifi_status(use_cache=False)

        self.assertTrue(wifi["connected"])
        self.assertEqual(wifi["ssid"], "FamilienWLAN")
        self.assertEqual(wifi["signal_dbm"], -52)
        self.assertEqual(wifi["signal_percent"], 96)
        self.assertEqual(wifi["ip_address"], "192.168.178.50")


class TestSettingsEndpoints(unittest.TestCase):
    """Tests for GET/POST /api/settings validation, persistence, and live audio sync."""

    def setUp(self) -> None:
        self.tmpdir = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmpdir.cleanup)
        self.env = _ApiTestHarness(self.tmpdir.name)

    def test_get_and_partial_post_settings_syncs_audio_and_persists(self) -> None:
        get_resp = self.env.client.get("/api/settings")
        self.assertEqual(get_resp.status_code, 200)
        self.assertEqual(get_resp.json()["volume"]["max_hardware_limit"], 60)

        # Partial update clamps invalid values, preserves untouched fields, and syncs mpv
        post_resp = self.env.client.post(
            "/api/settings",
            json={
                "volume": {"max_hardware_limit": 50, "current_virtual_volume": 80},
                "display": {"idle_timeout_seconds": 600},
                "usage_limits": {"enabled": True, "evening_end": "19:30"},
            },
        )
        self.assertEqual(post_resp.status_code, 200)
        updated = post_resp.json()
        self.assertEqual(updated["volume"]["max_hardware_limit"], 50)
        self.assertEqual(updated["volume"]["current_virtual_volume"], 80)
        self.assertEqual(updated["volume"]["startup_volume"], 35)
        self.assertEqual(updated["display"]["idle_timeout_seconds"], 600)
        self.assertTrue(updated["usage_limits"]["enabled"])
        self.assertEqual(updated["usage_limits"]["evening_end"], "19:30")

        # StateMachine and AudioEngine must immediately receive scaled 80% * (50/100) = 40.0
        self.assertEqual(self.env.state_machine.volume_val, 80.0)
        self.assertEqual(self.env.state_machine.get_real_volume(), 40.0)
        self.assertEqual(self.env.sent_commands[-1], ["set_property", "volume", 40.0])

        # Verify persisted to config.json on disk
        reloaded = ConfigManager(config_path=self.env.config_path).get_config()
        self.assertEqual(reloaded.volume.max_hardware_limit, 50)
        self.assertEqual(reloaded.display.idle_timeout_seconds, 600)

        # Updating only max_hardware_limit rescales current virtual volume automatically
        post_limit = self.env.client.post(
            "/api/settings",
            json={"volume": {"max_hardware_limit": 250}},
        )
        self.assertEqual(post_limit.status_code, 200)
        self.assertEqual(post_limit.json()["volume"]["max_hardware_limit"], 100)
        self.assertEqual(self.env.sent_commands[-1], ["set_property", "volume", 80.0])

    def test_post_settings_rejects_non_object_body(self) -> None:
        resp = self.env.client.post("/api/settings", json=["not", "an", "object"])
        self.assertEqual(resp.status_code, 422)


class TestLibraryEndpoints(unittest.TestCase):
    """Tests for /api/library listing, rescan, multipart upload, and delete."""

    def setUp(self) -> None:
        self.tmpdir = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmpdir.cleanup)
        self.env = _ApiTestHarness(self.tmpdir.name)

    def test_list_and_rescan_discovers_new_album_and_updates_unknown_tag_ui(self) -> None:
        list_resp = self.env.client.get("/api/library")
        self.assertEqual(list_resp.status_code, 200)
        data = list_resp.json()
        self.assertEqual(data["count"], 1)
        self.assertEqual(data["albums"][0]["tag_id"], "TAG_001")

        # Simulate child placing an unassigned tag that stays on the box
        self.env.state_machine.on_tag_placed("NEW_TAG_777", now=1000.0)
        self.assertEqual(self.env.state_machine.get_screen_mode(now=1001.0), ScreenMode.UNKNOWN_TAG)

        # Parent drops a matching album folder via SMB and triggers rescan
        _create_album_dir(
            self.env.music_dir,
            "Bibi_Blocksberg",
            "NEW_TAG_777",
            "Bibi Blocksberg - Hexerei",
            "Bibi Blocksberg",
        )
        rescan_resp = self.env.client.post("/api/library/rescan")
        self.assertEqual(rescan_resp.status_code, 200)
        self.assertEqual(rescan_resp.json()["count"], 2)

        # Because tag was still present on the reader, playback starts automatically
        self.assertEqual(self.env.state_machine.get_screen_mode(now=1002.0), ScreenMode.PLAYING)
        self.assertEqual(self.env.state_machine.current_tag, "NEW_TAG_777")

    def test_upload_zip_bundle_with_root_folder_and_auto_clear_unknown_tag(self) -> None:
        # Place unknown tag and lift it off before uploading
        self.env.state_machine.on_tag_placed("ZIP_TAG_42", now=1000.0)
        self.env.state_machine.on_tag_removed("ZIP_TAG_42", now=1001.0)
        self.assertEqual(self.env.state_machine.get_screen_mode(now=1002.0), ScreenMode.UNKNOWN_TAG)

        manifest = json.dumps(
            {
                "tag_id": "ZIP_TAG_42",
                "titel": "Benjamin Blümchen im Zoo",
                "interpret": "Benjamin Blümchen",
            }
        ).encode("utf-8")
        zip_bytes = _build_zip_bytes(
            {
                "Benjamin_Zoo/album.json": manifest,
                "Benjamin_Zoo/cover.jpg": b"FAKEJPG",
                "Benjamin_Zoo/01 - Tor.mp3": b"ID3TRACK1",
                "Benjamin_Zoo/02 - Elefant.mp3": b"ID3TRACK2",
            }
        )

        resp = self.env.client.post(
            "/api/library/upload",
            files={"file": ("benjamin.zip", zip_bytes, "application/zip")},
        )
        self.assertEqual(resp.status_code, 200)
        payload = resp.json()
        self.assertEqual(payload["status"], "ok")
        self.assertEqual(payload["album"]["tag_id"], "ZIP_TAG_42")
        self.assertEqual(payload["album"]["folder"], "Benjamin_Zoo")
        self.assertEqual(payload["album"]["track_count"], 2)
        self.assertTrue(payload["album"]["has_cover"])

        # Unknown tag prompt clears back to IDLE because tile was already lifted
        self.assertEqual(self.env.state_machine.get_screen_mode(now=1003.0), ScreenMode.IDLE)

    def test_upload_individual_multipart_files_with_form_metadata(self) -> None:
        resp = self.env.client.post(
            "/api/library/upload",
            data={
                "tag_id": "FORM_TAG_99",
                "titel": "Petterson und Findus",
                "interpret": "Sven Nordqvist",
                "folder_name": "Petterson_Findus",
            },
            files=[
                ("cover", ("artwork.png", b"PNGDATA", "image/png")),
                ("audio", ("01 - Kuchen.mp3", b"ID3A", "audio/mpeg")),
                ("audio", ("02 - Fuchs.flac", b"FLACB", "audio/flac")),
            ],
        )
        self.assertEqual(resp.status_code, 200)
        album = resp.json()["album"]
        self.assertEqual(album["tag_id"], "FORM_TAG_99")
        self.assertEqual(album["folder"], "Petterson_Findus")
        self.assertEqual(album["files"], ["01 - Kuchen.mp3", "02 - Fuchs.flac"])
        self.assertTrue(album["cover"].endswith("cover.png"))

        # Explicit album.json file upload via files[] also works cleanly
        manifest = json.dumps({"tag_id": "RAW_TAG_12", "titel": "Raw Album", "interpret": "Tester"}).encode("utf-8")
        raw_resp = self.env.client.post(
            "/api/library/upload",
            files=[
                ("files", ("album.json", manifest, "application/json")),
                ("files", ("01.ogg", b"OGGDATA", "audio/ogg")),
            ],
        )
        self.assertEqual(raw_resp.status_code, 200)
        self.assertEqual(raw_resp.json()["album"]["tag_id"], "RAW_TAG_12")

    def test_upload_rejects_zip_traversal_and_invalid_bundles(self) -> None:
        traversal_zip = _build_zip_bytes(
            {
                "../../evil.txt": b"pwned",
                "album.json": b'{"tag_id": "EVIL"}',
                "01.mp3": b"ID3",
            }
        )
        resp_trav = self.env.client.post(
            "/api/library/upload",
            files={"file": ("evil.zip", traversal_zip, "application/zip")},
        )
        self.assertEqual(resp_trav.status_code, 400)

        abs_zip = _build_zip_bytes({"/etc/passwd": b"nope", "01.mp3": b"ID3"})
        resp_abs = self.env.client.post(
            "/api/library/upload",
            files={"file": ("abs.zip", abs_zip, "application/zip")},
        )
        self.assertEqual(resp_abs.status_code, 400)

        # Missing audio files -> 400
        no_audio = self.env.client.post(
            "/api/library/upload",
            data={"tag_id": "NO_AUDIO"},
            files={"cover": ("cover.jpg", b"JPG", "image/jpeg")},
        )
        self.assertEqual(no_audio.status_code, 400)

        # Omitted tag_id -> succeeds as an unassigned upload (Milestone 12)
        no_tag = self.env.client.post(
            "/api/library/upload",
            data={"titel": "Ohne Kachel", "interpret": "Tester"},
            files={"audio": ("01.mp3", b"ID3", "audio/mpeg")},
        )
        self.assertEqual(no_tag.status_code, 200)
        self.assertEqual(no_tag.json()["album"]["tag_id"], "")
        self.assertFalse(no_tag.json()["album"]["assigned"])

    def test_delete_album_stops_active_playback_and_removes_files(self) -> None:
        _create_album_dir(
            self.env.music_dir,
            "DeleteMe",
            "TAG_DEL",
            "Zum Loeschen",
            "Test",
        )
        self.env.library_scanner.scan()

        # Start playing TAG_DEL before deleting it
        self.env.state_machine.on_tag_placed("TAG_DEL", now=1000.0)
        self.assertTrue(self.env.state_machine.is_playing)
        self.env.sent_commands.clear()

        del_resp = self.env.client.delete("/api/library/TAG_DEL")
        self.assertEqual(del_resp.status_code, 200)
        self.assertEqual(del_resp.json()["deleted_tag_id"], "TAG_DEL")
        self.assertEqual(del_resp.json()["deleted_folder"], "DeleteMe")
        self.assertFalse(os.path.exists(os.path.join(self.env.music_dir, "DeleteMe")))
        self.assertFalse(self.env.state_machine.is_playing)
        self.assertIsNone(self.env.state_machine.current_tag)
        self.assertIn(["stop"], self.env.sent_commands)

        # Deleting by folder name works too
        del_folder_resp = self.env.client.delete("/api/library/Die_drei_Fragezeichen")
        self.assertEqual(del_folder_resp.status_code, 200)
        self.assertEqual(self.env.client.get("/api/library").json()["count"], 0)

        # Missing album -> 404
        missing_resp = self.env.client.delete("/api/library/NON_EXISTENT")
        self.assertEqual(missing_resp.status_code, 404)


class TestSystemAuthAndServerLifecycle(unittest.TestCase):
    """Tests for system maintenance endpoints, API token auth, and live APIServer."""

    def setUp(self) -> None:
        self.tmpdir = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmpdir.cleanup)
        self.env = _ApiTestHarness(self.tmpdir.name)

    def test_system_maintenance_endpoints(self) -> None:
        self.env.state_machine.on_tag_placed("TAG_001", now=1000.0)
        self.env.sent_commands.clear()

        restart_resp = self.env.client.post("/api/system/restart-player")
        self.assertEqual(restart_resp.status_code, 200)
        self.assertEqual(restart_resp.json(), {"status": "ok", "action": "restart-player"})
        self.env.restart_mock.assert_called_once()
        self.assertIn(["stop"], self.env.sent_commands)

        reboot_resp = self.env.client.post("/api/system/reboot")
        self.assertEqual(reboot_resp.status_code, 200)
        self.assertEqual(reboot_resp.json(), {"status": "ok", "action": "reboot"})
        self.assertIn(["sudo", "systemctl", "reboot"], self.env.system_commands)

        shutdown_resp = self.env.client.post("/api/system/shutdown")
        self.assertEqual(shutdown_resp.status_code, 200)
        self.assertEqual(shutdown_resp.json(), {"status": "ok", "action": "shutdown"})
        self.assertIn(["sudo", "systemctl", "poweroff"], self.env.system_commands)

    def test_optional_api_token_authentication(self) -> None:
        # Empty token -> open access
        self.assertEqual(self.env.client.get("/api/status").status_code, 200)

        # Configure secret token -> requests without token get 401
        self.env.config_manager.update({"network": {"api_token": "geheim-123"}})
        self.assertEqual(self.env.client.get("/api/status").status_code, 401)
        self.assertEqual(
            self.env.client.get("/api/settings", headers={"Authorization": "Bearer wrong"}).status_code,
            401,
        )

        # Valid Bearer or X-API-Token header succeeds
        self.assertEqual(
            self.env.client.get(
                "/api/status",
                headers={"Authorization": "Bearer geheim-123"},
            ).status_code,
            200,
        )
        self.assertEqual(
            self.env.client.get(
                "/api/library",
                headers={"X-API-Token": "geheim-123"},
            ).status_code,
            200,
        )

    def test_live_api_server_background_thread_and_shutdown(self) -> None:
        server = APIServer(
            config_manager=self.env.config_manager,
            state_machine=self.env.state_machine,
            library_scanner=self.env.library_scanner,
            host="127.0.0.1",
            port=0,
        )
        started = server.start(startup_timeout=3.0)
        try:
            self.assertTrue(started)
            self.assertTrue(server.is_running)
            port = server.bound_port
            self.assertGreater(port, 0)

            response = httpx.get(f"http://127.0.0.1:{port}/api/status", timeout=2.0)
            self.assertEqual(response.status_code, 200)
            self.assertEqual(response.json()["device_name"], "JoniBox")
        finally:
            server.stop(timeout=3.0)

        self.assertFalse(server.is_running)


if __name__ == "__main__":
    unittest.main()
