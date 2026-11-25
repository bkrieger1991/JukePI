"""Unit and integration tests for Milestone 13: Lean Local Metadata & State Backup / Restore."""

import io
import json
import os
import tempfile
import unittest
from unittest.mock import MagicMock
import zipfile

from fastapi.testclient import TestClient

from jonibox.alarm_manager import AlarmEntry, AlarmManager
from jonibox.api.server import APIServer, create_app
from jonibox.backup_manager import BackupManager
from jonibox.config_manager import ConfigManager
from jonibox.library_scanner import LibraryScanner
from jonibox.state_machine import StateMachine
from jonibox_manager.transport import LocalNetworkTransport


def _make_minimal_mp3_bytes() -> bytes:
    """Return minimal valid MPEG-1 Layer III frames."""
    return (b"\xff\xfb\x90\x00" + b"\x00" * 413) * 2


def _make_dummy_jpeg_bytes() -> bytes:
    """Return minimal JPEG-like bytes for cover/mascot tests."""
    return b"\xff\xd8\xff\xe0" + b"\x00" * 64 + b"\xff\xd9"


class TestBackupManagerAndAPI(unittest.TestCase):
    """Verify snapshot export, redaction, dry-run preview, selective restore, and transport."""

    def setUp(self) -> None:
        self.tmp_dir = tempfile.TemporaryDirectory()
        self.root = self.tmp_dir.name
        self.config_path = os.path.join(self.root, "config.json")
        self.alarms_path = os.path.join(self.root, "alarms.json")
        self.alarms_dir = os.path.join(self.root, "Alarms")
        self.music_dir = os.path.join(self.root, "music")
        os.makedirs(self.alarms_dir, exist_ok=True)
        os.makedirs(self.music_dir, exist_ok=True)

        self.config_manager = ConfigManager(self.config_path)
        self.config_manager.update(
            {
                "device_name": "JoniBox-Test",
                "volume": {"max_hardware_limit": 55, "current_virtual_volume": 45},
                "network": {"api_token": "super-secret-token-123"},
            }
        )

        self.alarm_manager = AlarmManager(
            alarms_file=self.alarms_path,
            alarms_dir=self.alarms_dir,
        )
        self.alarm_manager.create_alarm(
            {
                "label": "Schultag",
                "time": "06:45",
                "weekdays": [0, 1, 2, 3, 4],
                "enabled": True,
            }
        )

        # Create a regular album with audio, album.json, cover.jpg, and statistics.json
        self.album_dir = os.path.join(self.music_dir, "Die_drei_Fragezeichen")
        os.makedirs(self.album_dir, exist_ok=True)
        with open(os.path.join(self.album_dir, "album.json"), "w", encoding="utf-8") as handle:
            json.dump(
                {
                    "tag_id": "123456789",
                    "titel": "Das Gespensterschloss",
                    "interpret": "Die drei ???",
                    "audiobook": True,
                    "saved_track_index": 1,
                    "saved_time_pos": 42.5,
                },
                handle,
            )
        with open(os.path.join(self.album_dir, "01 - Intro.mp3"), "wb") as handle:
            handle.write(_make_minimal_mp3_bytes())
        with open(os.path.join(self.album_dir, "02 - Kapitel 2.mp3"), "wb") as handle:
            handle.write(_make_minimal_mp3_bytes())
        with open(os.path.join(self.album_dir, "cover.jpg"), "wb") as handle:
            handle.write(_make_dummy_jpeg_bytes())
        with open(os.path.join(self.album_dir, "statistics.json"), "w", encoding="utf-8") as handle:
            json.dump({"album_stats": {"play_count": 7, "total_listen_seconds": 321.5}}, handle)

        # Create a radio tile
        self.radio_dir = os.path.join(self.music_dir, "Radio_TEDDY")
        os.makedirs(self.radio_dir, exist_ok=True)
        with open(os.path.join(self.radio_dir, "album.json"), "w", encoding="utf-8") as handle:
            json.dump(
                {
                    "tag_id": "987654321",
                    "type": "radio",
                    "titel": "Radio TEDDY",
                    "interpret": "Kinderradio",
                    "stream_url": "https://stream.radioteddy.de/live/mp3-192/direktlink/",
                },
                handle,
            )

        # Create a custom mascot
        with open(os.path.join(self.music_dir, "idle_mascot_day.jpg"), "wb") as handle:
            handle.write(_make_dummy_jpeg_bytes())

        self.scanner = LibraryScanner(self.music_dir)
        self.scanner.scan()

        self.state_machine = MagicMock(spec=StateMachine)
        self.app = create_app(
            config_manager=self.config_manager,
            state_machine=self.state_machine,
            library_scanner=self.scanner,
            alarm_manager=self.alarm_manager,
        )
        self.client = TestClient(self.app)
        self.auth_headers = {"X-API-Token": "super-secret-token-123"}

    def tearDown(self) -> None:
        self.tmp_dir.cleanup()

    def test_snapshot_excludes_audio_and_redacts_api_token_by_default(self) -> None:
        resp = self.client.get("/api/backup/snapshot", headers=self.auth_headers)
        self.assertEqual(resp.status_code, 200)
        self.assertEqual(resp.headers["content-type"], "application/zip")
        self.assertIn("jonibox-snapshot-", resp.headers["content-disposition"])

        with zipfile.ZipFile(io.BytesIO(resp.content), "r") as zf:
            names = set(zf.namelist())
            self.assertIn("snapshot_meta.json", names)
            self.assertIn("config.json", names)
            self.assertIn("alarms.json", names)
            self.assertIn("manifest.json", names)
            self.assertIn("library/Die_drei_Fragezeichen/album.json", names)
            self.assertIn("library/Die_drei_Fragezeichen/statistics.json", names)
            self.assertIn("library/Die_drei_Fragezeichen/cover.jpg", names)
            self.assertIn("library/Radio_TEDDY/album.json", names)
            self.assertIn("mascots/idle_mascot_day.jpg", names)

            # Audio files must never be included in the lean snapshot
            for name in names:
                self.assertFalse(name.endswith(".mp3"), f"Unexpected audio file in snapshot: {name}")

            # JPEGs stored uncompressed for Pi CPU efficiency
            cover_info = zf.getinfo("library/Die_drei_Fragezeichen/cover.jpg")
            self.assertEqual(cover_info.compress_type, zipfile.ZIP_STORED)

            # API token must be redacted
            cfg_data = json.loads(zf.read("config.json").decode("utf-8"))
            self.assertEqual(cfg_data["network"]["api_token"], "")
            self.assertEqual(cfg_data["volume"]["max_hardware_limit"], 55)

            # Manifest records audio inventory
            manifest = json.loads(zf.read("manifest.json").decode("utf-8"))
            self.assertEqual(manifest["album_count"], 2)
            self.assertEqual(manifest["total_audio_files"], 2)

    def test_dry_run_preview_and_selective_restore(self) -> None:
        snap_resp = self.client.get("/api/backup/snapshot", headers=self.auth_headers)
        self.assertEqual(snap_resp.status_code, 200)
        zip_bytes = snap_resp.content

        # Mutate config, alarms, album metadata, stats, and delete radio tile folder
        self.config_manager.update({"volume": {"max_hardware_limit": 80}})
        for alarm in self.alarm_manager.list_alarms():
            self.alarm_manager.delete_alarm(alarm.id)
        with open(os.path.join(self.album_dir, "album.json"), "w", encoding="utf-8") as handle:
            json.dump({"tag_id": "", "titel": "Geändert", "interpret": "X", "audiobook": False}, handle)
        with open(os.path.join(self.album_dir, "statistics.json"), "w", encoding="utf-8") as handle:
            json.dump({"album_stats": {"play_count": 0, "total_listen_seconds": 0.0}}, handle)
        os.remove(os.path.join(self.radio_dir, "album.json"))
        os.rmdir(self.radio_dir)
        self.scanner.scan()

        # 1. Dry-run preview must not mutate anything on disk
        dry_resp = self.client.post(
            "/api/backup/restore",
            headers=self.auth_headers,
            files={"file": ("snapshot.zip", zip_bytes, "application/zip")},
            data={"dry_run": "true"},
        )
        self.assertEqual(dry_resp.status_code, 200)
        preview = dry_resp.json()
        self.assertTrue(preview["dry_run"])
        self.assertEqual(len(preview["matched_albums"]), 1)
        self.assertEqual(len(preview["radio_tiles"]), 1)
        self.assertEqual(len(preview["missing_audio_albums"]), 0)
        self.assertEqual(preview["alarms"]["snapshot_count"], 1)
        self.assertIn("volume", preview["config"]["changes"])
        self.assertEqual(self.config_manager.get_config().volume.max_hardware_limit, 80)
        self.assertEqual(len(self.alarm_manager.list_alarms()), 0)

        # 2. Selective restore (restore everything)
        restore_resp = self.client.post(
            "/api/backup/restore",
            headers=self.auth_headers,
            files={"file": ("snapshot.zip", zip_bytes, "application/zip")},
            data={
                "restore_config": "true",
                "restore_alarms": "true",
                "restore_library_metadata": "true",
                "restore_statistics": "true",
                "dry_run": "false",
            },
        )
        self.assertEqual(restore_resp.status_code, 200)
        res_data = restore_resp.json()
        self.assertFalse(res_data["dry_run"])
        self.assertTrue(res_data["restored"]["config"])
        self.assertTrue(res_data["restored"]["alarms"])
        self.assertEqual(res_data["restored"]["albums"], 1)
        self.assertEqual(res_data["restored"]["radio_tiles"], 1)
        self.assertEqual(res_data["restored"]["statistics"], 1)

        # Config restored AND existing API token preserved
        restored_cfg = self.config_manager.get_config()
        self.assertEqual(restored_cfg.volume.max_hardware_limit, 55)
        self.assertEqual(restored_cfg.network.api_token, "super-secret-token-123")

        # Alarms restored
        self.assertEqual(len(self.alarm_manager.list_alarms()), 1)
        self.assertEqual(self.alarm_manager.list_alarms()[0].label, "Schultag")

        # Library metadata & radio tile restored
        restored_album = self.scanner.get_album("123456789")
        self.assertIsNotNone(restored_album)
        assert restored_album is not None
        self.assertEqual(restored_album.titel, "Das Gespensterschloss")
        self.assertEqual(restored_album.saved_track_index, 1)
        self.assertIsNotNone(self.scanner.get_album("987654321"))

        # Statistics restored
        with open(os.path.join(self.album_dir, "statistics.json"), "r", encoding="utf-8") as handle:
            stats_data = json.load(handle)
        self.assertEqual(stats_data["album_stats"]["play_count"], 7)

    def test_restore_rejects_zip_slip_and_corrupt_archive(self) -> None:
        bad_zip = io.BytesIO()
        with zipfile.ZipFile(bad_zip, "w") as zf:
            zf.writestr("../../evil.txt", "pwned")

        resp = self.client.post(
            "/api/backup/restore",
            headers=self.auth_headers,
            files={"file": ("evil.zip", bad_zip.getvalue(), "application/zip")},
        )
        self.assertEqual(resp.status_code, 400)

        corrupt_resp = self.client.post(
            "/api/backup/restore",
            headers=self.auth_headers,
            files={"file": ("corrupt.zip", b"not-a-zip", "application/zip")},
        )
        self.assertEqual(corrupt_resp.status_code, 400)

    def test_missing_audio_album_is_flagged_and_not_created_as_empty_folder(self) -> None:
        snap_resp = self.client.get("/api/backup/snapshot", headers=self.auth_headers)
        zip_bytes = snap_resp.content

        # Remove the local album folder completely
        for fname in os.listdir(self.album_dir):
            os.remove(os.path.join(self.album_dir, fname))
        os.rmdir(self.album_dir)

        dry_resp = self.client.post(
            "/api/backup/restore",
            headers=self.auth_headers,
            files={"file": ("snapshot.zip", zip_bytes, "application/zip")},
            data={"dry_run": "true"},
        )
        self.assertEqual(dry_resp.status_code, 200)
        preview = dry_resp.json()
        self.assertEqual(len(preview["missing_audio_albums"]), 1)
        self.assertEqual(preview["missing_audio_albums"][0]["folder"], "Die_drei_Fragezeichen")
        self.assertEqual(preview["missing_audio_albums"][0]["expected_audio_files"], 2)

        apply_resp = self.client.post(
            "/api/backup/restore",
            headers=self.auth_headers,
            files={"file": ("snapshot.zip", zip_bytes, "application/zip")},
            data={"dry_run": "false"},
        )
        self.assertEqual(apply_resp.status_code, 200)
        self.assertFalse(os.path.exists(self.album_dir))

    def test_local_network_transport_backup_roundtrip(self) -> None:
        server = APIServer(
            config_manager=self.config_manager,
            state_machine=self.state_machine,
            library_scanner=self.scanner,
            host="127.0.0.1",
            port=0,
            alarm_manager=self.alarm_manager,
        )
        self.assertTrue(server.start())
        try:
            transport = LocalNetworkTransport(
                host="127.0.0.1",
                port=server.bound_port,
                api_token="super-secret-token-123",
            )
            zip_bytes, filename = transport.download_backup_snapshot()
            self.assertTrue(filename.startswith("jonibox-snapshot-"))
            self.assertTrue(filename.endswith(".zip"))
            self.assertGreater(len(zip_bytes), 100)

            preview = transport.restore_backup_snapshot(zip_bytes, dry_run=True)
            self.assertTrue(preview["dry_run"])
            self.assertEqual(len(preview["matched_albums"]), 1)
            transport.close()
        finally:
            server.stop()


if __name__ == "__main__":
    unittest.main()
