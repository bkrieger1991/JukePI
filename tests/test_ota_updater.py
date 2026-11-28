"""Tests for Pi OTA updater (atomic swap, SHA-256 verification, tar security, syntax check, rollback, SyncManager)."""

import hashlib
import io
import json
import os
import tarfile
import tempfile
import unittest
from unittest.mock import MagicMock

import httpx

from jonibox.alarm_manager import AlarmManager
from jonibox.audio_engine import AudioEngine, PlaybackStatus
from jonibox.cloud.command_handler import CommandHandler
from jonibox.cloud.credentials import CredentialsStore, DeviceCredentials
from jonibox.cloud.ota_updater import (
    INSTALLED_BUNDLE_SHA256_FILENAME,
    OtaUpdateError,
    OtaUpdater,
    read_installed_bundle_sha256,
)
from jonibox.cloud.protocol import ACTION_SYNC_JOB_RESULT, ACTION_SYNC_PROGRESS
from jonibox.cloud.sync_manager import SyncManager
from jonibox.config_manager import ConfigManager
from jonibox.library_scanner import LibraryScanner
from jonibox.state_machine import StateMachine


def _build_tar_gz_bytes(files: dict[str, bytes], extra_members: list[tarfile.TarInfo] | None = None) -> tuple[bytes, str]:
    buf = io.BytesIO()
    with tarfile.open(fileobj=buf, mode="w:gz") as tf:
        for rel_path, content in files.items():
            info = tarfile.TarInfo(name=rel_path)
            info.size = len(content)
            info.mode = 0o644
            tf.addfile(info, io.BytesIO(content))
        if extra_members:
            for member in extra_members:
                tf.addfile(member)
    data = buf.getvalue()
    return data, hashlib.sha256(data).hexdigest()


class TestPiOtaUpdater(unittest.TestCase):
    """Verify secure, atomic, rollback-safe Pi OTA updates and SyncManager orchestration."""

    def test_version_txt_is_single_source_of_truth(self) -> None:
        import jonibox
        from jonibox.cloud.cloud_client import SOFTWARE_VERSION

        version_file = os.path.join(os.path.dirname(jonibox.__file__), "version.txt")
        self.assertTrue(os.path.isfile(version_file))
        with open(version_file, "r", encoding="utf-8") as handle:
            expected = handle.read().strip()
        self.assertTrue(expected)
        self.assertEqual(jonibox.__version__, expected)
        self.assertEqual(SOFTWARE_VERSION, expected)

    def _seed_live_home(self, home_dir: str) -> None:
        os.makedirs(os.path.join(home_dir, "jonibox"), exist_ok=True)
        os.makedirs(os.path.join(home_dir, "music", "my_album"), exist_ok=True)
        os.makedirs(os.path.join(home_dir, "assets", "piper"), exist_ok=True)
        os.makedirs(os.path.join(home_dir, "Alarms"), exist_ok=True)
        os.makedirs(os.path.join(home_dir, "scripts"), exist_ok=True)

        with open(os.path.join(home_dir, "jonibox", "__init__.py"), "w", encoding="utf-8") as f:
            f.write('VERSION = "3.1.0"\n')
        with open(os.path.join(home_dir, "jonibox", "main.py"), "w", encoding="utf-8") as f:
            f.write("def main():\n    return 0\n")
        with open(os.path.join(home_dir, "config.json"), "w", encoding="utf-8") as f:
            json.dump({"device_name": "Kinderzimmer", "version": 7}, f)
        with open(os.path.join(home_dir, "device_credentials.json"), "w", encoding="utf-8") as f:
            json.dump({"device_id": "dev-1", "device_token": "jb_dev_keep"}, f)
        with open(os.path.join(home_dir, "alarms.json"), "w", encoding="utf-8") as f:
            json.dump([{"id": "a1", "time": "07:00"}], f)
        with open(os.path.join(home_dir, "music", "my_album", "01.mp3"), "wb") as f:
            f.write(b"USER-MUSIC-DATA")
        with open(os.path.join(home_dir, "music", "idle_mascot_day.jpg"), "wb") as f:
            f.write(b"CUSTOM-MASCOT-DAY")
        with open(os.path.join(home_dir, "assets", "jonibox_splash_800x480.png"), "wb") as f:
            f.write(b"CUSTOM-SPLASH")
        with open(os.path.join(home_dir, "assets", "piper", "de_DE-thorsten-medium.onnx"), "wb") as f:
            f.write(b"PIPER-ONNX-MODEL")

    def test_ota_update_via_sync_manager_replaces_code_preserves_user_data_and_restarts_after_result(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            self._seed_live_home(tmpdir)

            bundle_bytes, bundle_sha = _build_tar_gz_bytes(
                {
                    "jonibox/__init__.py": b'VERSION = "3.2.0"\n',
                    "jonibox/main.py": b"def main():\n    return 42\n",
                    "jonibox/new_feature.py": b"FEATURE = 'ota'\n",
                    "scripts/setup_piper.sh": b"#!/usr/bin/env bash\necho updated\n",
                    "jonibox-install.sh": b"#!/usr/bin/env bash\necho install\n",
                    "requirements.txt": b"httpx>=0.27.0\n",
                    "config.json": b'{"device_name": "DEFAULT_SHOULD_NOT_OVERWRITE"}',
                    "music/idle_mascot_day.jpg": b"DEFAULT-MASCOT-DAY",
                    "music/idle_mascot_evening.jpg": b"DEFAULT-MASCOT-EVENING",
                    "assets/jonibox_splash_800x480.png": b"DEFAULT-SPLASH",
                    "assets/new_asset.png": b"NEW-ASSET",
                    "Alarms/new_chime.mp3": b"NEW-CHIME",
                }
            )

            def mock_http(request: httpx.Request) -> httpx.Response:
                self.assertEqual(request.headers.get("Authorization"), "Bearer jb_dev_ota_tok")
                if request.url.path == "/api/device/sync/jobs":
                    return httpx.Response(
                        200,
                        json={
                            "jobs": [
                                {
                                    "id": "job-ota-1",
                                    "job_type": "ota_update",
                                    "album_id": None,
                                    "priority": 5,
                                    "status": "pending",
                                    "payload": {
                                        "target_version": "3.2.0",
                                        "sha256": bundle_sha,
                                        "size_bytes": len(bundle_bytes),
                                        "download_url": "/api/setup/bundle.tar.gz",
                                    },
                                }
                            ]
                        },
                    )
                if request.url.path == "/api/setup/bundle.tar.gz":
                    return httpx.Response(
                        200,
                        content=bundle_bytes,
                        headers={"Content-Length": str(len(bundle_bytes))},
                    )
                return httpx.Response(404)

            cm = ConfigManager(config_path=os.path.join(tmpdir, "config.json"))
            cm.update({"cloud": {"server_url": "https://jonibox.test"}})
            scanner = LibraryScanner(os.path.join(tmpdir, "music"))
            engine = MagicMock(spec=AudioEngine)
            engine.max_hardware_limit = 60
            engine.virtual_volume = 35.0
            engine.poll_status.return_value = PlaybackStatus()
            alarm_mgr = AlarmManager(
                alarms_file=os.path.join(tmpdir, "alarms.json"),
                alarms_dir=os.path.join(tmpdir, "Alarms"),
            )
            sm = StateMachine(cm, scanner, engine, alarm_manager=alarm_mgr)
            cmd_handler = CommandHandler(cm, scanner, sm, alarm_mgr)

            cred_store = CredentialsStore(path=os.path.join(tmpdir, "device_credentials.json"))
            cred_store.save(
                DeviceCredentials(
                    device_id="dev-ota",
                    device_token="jb_dev_ota_tok",
                    server_url="https://jonibox.test",
                )
            )

            timeline: list[str] = []
            events: list[tuple[str, dict]] = []

            def record_event(act: str, payload: dict) -> bool:
                events.append((act, payload))
                if act == ACTION_SYNC_JOB_RESULT:
                    timeline.append("job_result_sent")
                return True

            def on_restart() -> None:
                timeline.append("restart_triggered")

            transport = httpx.MockTransport(mock_http)
            sync_manager = SyncManager(
                config_manager=cm,
                credentials_store=cred_store,
                command_handler=cmd_handler,
                event_sender=record_event,
                http_client_factory=lambda: httpx.Client(transport=transport),
                disk_usage_provider=lambda _p: (10 * 1024 * 1024 * 1024, 32 * 1024 * 1024 * 1024),
                home_dir_provider=lambda: tmpdir,
                ota_restart_callback=on_restart,
                ota_restart_delay_seconds=0.0,
            )

            processed = sync_manager.sync_pending_jobs()
            self.assertEqual(processed, 1)

            # Restart MUST happen strictly AFTER SYNC_JOB_RESULT was sent!
            self.assertEqual(timeline, ["job_result_sent", "restart_triggered"])

            # Verify new code was installed atomically
            with open(os.path.join(tmpdir, "jonibox", "__init__.py"), "r", encoding="utf-8") as f:
                self.assertIn("3.2.0", f.read())
            self.assertTrue(os.path.isfile(os.path.join(tmpdir, "jonibox", "new_feature.py")))
            self.assertEqual(read_installed_bundle_sha256(tmpdir), bundle_sha)

            # Verify backup of previous jonibox/ exists
            backup_root = os.path.join(tmpdir, ".ota_backup")
            self.assertTrue(os.path.isdir(backup_root))
            self.assertEqual(len(os.listdir(backup_root)), 1)

            # Verify user data was NOT overwritten
            with open(os.path.join(tmpdir, "config.json"), "r", encoding="utf-8") as f:
                self.assertEqual(json.load(f)["device_name"], "Kinderzimmer")
            with open(os.path.join(tmpdir, "music", "my_album", "01.mp3"), "rb") as f:
                self.assertEqual(f.read(), b"USER-MUSIC-DATA")
            with open(os.path.join(tmpdir, "music", "idle_mascot_day.jpg"), "rb") as f:
                self.assertEqual(f.read(), b"CUSTOM-MASCOT-DAY")
            with open(os.path.join(tmpdir, "assets", "jonibox_splash_800x480.png"), "rb") as f:
                self.assertEqual(f.read(), b"CUSTOM-SPLASH")
            with open(os.path.join(tmpdir, "assets", "piper", "de_DE-thorsten-medium.onnx"), "rb") as f:
                self.assertEqual(f.read(), b"PIPER-ONNX-MODEL")

            # Verify missing default files WERE merged in
            self.assertTrue(os.path.isfile(os.path.join(tmpdir, "music", "idle_mascot_evening.jpg")))
            self.assertTrue(os.path.isfile(os.path.join(tmpdir, "assets", "new_asset.png")))
            self.assertTrue(os.path.isfile(os.path.join(tmpdir, "Alarms", "new_chime.mp3")))

            # Verify progress stages and completion result
            stages = [p["stage"] for a, p in events if a == ACTION_SYNC_PROGRESS]
            self.assertIn("downloading", stages)
            self.assertIn("extracting", stages)
            self.assertIn("verifying", stages)
            self.assertIn("installing", stages)
            self.assertIn("restarting", stages)
            results = [p for a, p in events if a == ACTION_SYNC_JOB_RESULT]
            self.assertEqual(len(results), 1)
            self.assertEqual(results[0]["status"], "completed")

    def test_ota_rejects_checksum_mismatch_tar_traversal_syntax_error_and_low_disk(self) -> None:
        creds = DeviceCredentials(device_id="d1", device_token="jb_dev_t", server_url="https://jonibox.test")

        # 1. Checksum mismatch leaves live jonibox untouched
        with tempfile.TemporaryDirectory() as tmpdir:
            self._seed_live_home(tmpdir)
            bad_bytes, _ = _build_tar_gz_bytes({"jonibox/__init__.py": b"", "jonibox/main.py": b""})
            transport = httpx.MockTransport(lambda _r: httpx.Response(200, content=bad_bytes))
            updater = OtaUpdater(
                http_client_factory=lambda: httpx.Client(transport=transport),
                disk_usage_provider=lambda _p: (10 * 1024 * 1024 * 1024, 32 * 1024 * 1024 * 1024),
                home_dir_provider=lambda: tmpdir,
            )
            with self.assertRaises(OtaUpdateError) as ctx:
                updater.apply_update(creds, "https://jonibox.test", "j1", "3.2.0", "a" * 64)
            self.assertEqual(ctx.exception.error_code, "CHECKSUM_MISMATCH")
            with open(os.path.join(tmpdir, "jonibox", "__init__.py"), "r", encoding="utf-8") as f:
                self.assertIn("3.1.0", f.read())

        # 2. Tar path traversal rejected
        with tempfile.TemporaryDirectory() as tmpdir:
            self._seed_live_home(tmpdir)
            evil_bytes, evil_sha = _build_tar_gz_bytes({"../escape.txt": b"pwned"})
            transport = httpx.MockTransport(lambda _r: httpx.Response(200, content=evil_bytes))
            updater = OtaUpdater(
                http_client_factory=lambda: httpx.Client(transport=transport),
                disk_usage_provider=lambda _p: (10 * 1024 * 1024 * 1024, 32 * 1024 * 1024 * 1024),
                home_dir_provider=lambda: tmpdir,
            )
            with self.assertRaises(OtaUpdateError) as ctx:
                updater.apply_update(creds, "https://jonibox.test", "j2", "3.2.0", evil_sha)
            self.assertEqual(ctx.exception.error_code, "TAR_SECURITY_ERROR")

        # 3. Symlink entry rejected
        with tempfile.TemporaryDirectory() as tmpdir:
            self._seed_live_home(tmpdir)
            sym = tarfile.TarInfo(name="jonibox/evil_link")
            sym.type = tarfile.SYMTYPE
            sym.linkname = "/etc/passwd"
            sym_bytes, sym_sha = _build_tar_gz_bytes({"jonibox/__init__.py": b"", "jonibox/main.py": b""}, [sym])
            transport = httpx.MockTransport(lambda _r: httpx.Response(200, content=sym_bytes))
            updater = OtaUpdater(
                http_client_factory=lambda: httpx.Client(transport=transport),
                disk_usage_provider=lambda _p: (10 * 1024 * 1024 * 1024, 32 * 1024 * 1024 * 1024),
                home_dir_provider=lambda: tmpdir,
            )
            with self.assertRaises(OtaUpdateError) as ctx:
                updater.apply_update(creds, "https://jonibox.test", "j3", "3.2.0", sym_sha)
            self.assertEqual(ctx.exception.error_code, "TAR_SECURITY_ERROR")

        # 4. Syntax error in new Python code rejected BEFORE touching live jonibox/
        with tempfile.TemporaryDirectory() as tmpdir:
            self._seed_live_home(tmpdir)
            broken_bytes, broken_sha = _build_tar_gz_bytes(
                {
                    "jonibox/__init__.py": b'VERSION = "3.2.0"\n',
                    "jonibox/main.py": b"def broken(:\n    pass\n",
                }
            )
            transport = httpx.MockTransport(lambda _r: httpx.Response(200, content=broken_bytes))
            updater = OtaUpdater(
                http_client_factory=lambda: httpx.Client(transport=transport),
                disk_usage_provider=lambda _p: (10 * 1024 * 1024 * 1024, 32 * 1024 * 1024 * 1024),
                home_dir_provider=lambda: tmpdir,
            )
            with self.assertRaises(OtaUpdateError) as ctx:
                updater.apply_update(creds, "https://jonibox.test", "j4", "3.2.0", broken_sha)
            self.assertEqual(ctx.exception.error_code, "SYNTAX_CHECK_FAILED")
            with open(os.path.join(tmpdir, "jonibox", "__init__.py"), "r", encoding="utf-8") as f:
                self.assertIn("3.1.0", f.read())

        # 5. Low disk space rejected before download
        with tempfile.TemporaryDirectory() as tmpdir:
            self._seed_live_home(tmpdir)
            updater = OtaUpdater(
                http_client_factory=lambda: httpx.Client(transport=httpx.MockTransport(lambda _r: httpx.Response(500))),
                disk_usage_provider=lambda _p: (5 * 1024 * 1024, 32 * 1024 * 1024 * 1024),
                home_dir_provider=lambda: tmpdir,
            )
            with self.assertRaises(OtaUpdateError) as ctx:
                updater.apply_update(creds, "https://jonibox.test", "j5", "3.2.0", "b" * 64)
            self.assertEqual(ctx.exception.error_code, "INSUFFICIENT_STORAGE")
            self.assertFalse(os.path.exists(os.path.join(tmpdir, INSTALLED_BUNDLE_SHA256_FILENAME)))


if __name__ == "__main__":
    unittest.main()
