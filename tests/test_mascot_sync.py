"""Tests for Pi mascot/kiosk image sync and live IdleScreen reload."""

import hashlib
import os
import tempfile
import unittest
from unittest.mock import MagicMock, patch

import httpx

from jonibox.alarm_manager import AlarmManager
from jonibox.cloud.command_handler import CommandHandler
from jonibox.cloud.credentials import CredentialsStore, DeviceCredentials
from jonibox.cloud.sync_manager import SyncManager
from jonibox.config_manager import ConfigManager
from jonibox.library_scanner import LibraryScanner
from jonibox.state_machine import StateMachine


class TestMascotSyncAndReload(unittest.TestCase):
    def _build_sync_env(self, tmpdir: str, transport: httpx.MockTransport, on_mascots_updated=None):
        home_dir = os.path.join(tmpdir, "home")
        music_dir = os.path.join(home_dir, "music")
        os.makedirs(music_dir, exist_ok=True)

        cm = ConfigManager(config_path=os.path.join(home_dir, "config.json"))
        creds_store = CredentialsStore(path=os.path.join(home_dir, "device_credentials.json"))
        creds_store.save(
            DeviceCredentials(
                device_id="dev-1",
                device_token="jb_dev_secret",
                server_url="https://jukepi.test",
            )
        )
        scanner = LibraryScanner(music_dir=music_dir)
        alarm_mgr = AlarmManager(
            alarms_file=os.path.join(home_dir, "alarms.json"),
            alarms_dir=os.path.join(home_dir, "Alarms"),
        )
        sm = MagicMock(spec=StateMachine)
        cmd_handler = CommandHandler(
            config_manager=cm,
            library_scanner=scanner,
            state_machine=sm,
            alarm_manager=alarm_mgr,
            credentials_store=creds_store,
        )
        events: list[tuple[str, dict]] = []

        def send_event(action: str, payload: dict) -> bool:
            events.append((action, payload))
            return True

        sync_mgr = SyncManager(
            config_manager=cm,
            credentials_store=creds_store,
            command_handler=cmd_handler,
            event_sender=send_event,
            http_client_factory=lambda: httpx.Client(transport=transport),
            on_mascots_updated=on_mascots_updated,
            home_dir_provider=lambda: home_dir,
        )
        return home_dir, music_dir, sync_mgr, events

    def test_sync_mascots_downloads_all_four_slots_and_skips_unchanged_on_second_pass(self) -> None:
        slot_bytes = {
            "idle_day": b"\xff\xd8\xff\xe0DAY_MASCOT_BYTES",
            "idle_evening": b"\xff\xd8\xff\xe0EVENING_MASCOT_BYTES",
            "bedtime": b"\xff\xd8\xff\xe0BEDTIME_MASCOT_BYTES",
            "kiosk": b"\x89PNG\r\n\x1a\nKIOSK_SPLASH_BYTES",
        }
        download_calls: list[str] = []

        files_payload = [
            {
                "slot": slot,
                "filename": f"{slot}.bin",
                "size": len(data),
                "sha256": hashlib.sha256(data).hexdigest(),
                "url": f"/api/device/mascots/{slot}",
                "is_custom": True,
            }
            for slot, data in slot_bytes.items()
        ]

        def handler(request: httpx.Request) -> httpx.Response:
            self.assertEqual(request.headers.get("Authorization"), "Bearer jb_dev_secret")
            if request.url.path == "/api/device/sync/jobs":
                return httpx.Response(
                    200,
                    json={
                        "jobs": [
                            {
                                "id": "job-mascots-1",
                                "job_type": "sync_mascots",
                                "album_id": None,
                                "priority": 15,
                                "status": "pending",
                                "payload": {"files": files_payload},
                            }
                        ]
                    },
                )
            for slot, data in slot_bytes.items():
                if request.url.path == f"/api/device/mascots/{slot}":
                    download_calls.append(slot)
                    return httpx.Response(200, content=data)
            return httpx.Response(404)

        reloaded = MagicMock()
        with tempfile.TemporaryDirectory() as tmpdir:
            home_dir, music_dir, sync_mgr, events = self._build_sync_env(
                tmpdir,
                httpx.MockTransport(handler),
                on_mascots_updated=reloaded,
            )

            processed = sync_mgr.sync_pending_jobs()
            self.assertEqual(processed, 1)
            self.assertEqual(sorted(download_calls), sorted(slot_bytes.keys()))
            reloaded.assert_called_once()

            # Verify exact local file placements
            with open(os.path.join(music_dir, "idle_mascot_day.jpg"), "rb") as fh:
                self.assertEqual(fh.read(), slot_bytes["idle_day"])
            with open(os.path.join(music_dir, "idle_mascot_evening.jpg"), "rb") as fh:
                self.assertEqual(fh.read(), slot_bytes["idle_evening"])
            with open(os.path.join(music_dir, "bedtime_mascot.jpg"), "rb") as fh:
                self.assertEqual(fh.read(), slot_bytes["bedtime"])
            with open(os.path.join(home_dir, "assets", "jonibox_splash_800x480.png"), "rb") as fh:
                self.assertEqual(fh.read(), slot_bytes["kiosk"])
            with open(os.path.join(home_dir, "assets", "jonibox_splash.png"), "rb") as fh:
                self.assertEqual(fh.read(), slot_bytes["kiosk"])

            result_events = [p for a, p in events if a == "SYNC_JOB_RESULT"]
            self.assertEqual(len(result_events), 1)
            self.assertEqual(result_events[0]["status"], "completed")

            # Second sync with identical SHA-256 must skip all downloads and not trigger reload again
            download_calls.clear()
            reloaded.reset_mock()
            processed_second = sync_mgr.sync_pending_jobs()
            self.assertEqual(processed_second, 1)
            self.assertEqual(download_calls, [])
            reloaded.assert_not_called()

    def test_sync_mascots_rejects_corrupted_sha256_without_overwriting_existing_file(self) -> None:
        good_existing = b"EXISTING_VALID_DAY_MASCOT"
        corrupted = b"CORRUPTED_TRANSFER"

        def handler(request: httpx.Request) -> httpx.Response:
            if request.url.path == "/api/device/sync/jobs":
                return httpx.Response(
                    200,
                    json={
                        "jobs": [
                            {
                                "id": "job-mascots-bad",
                                "job_type": "sync_mascots",
                                "album_id": None,
                                "priority": 15,
                                "status": "pending",
                                "payload": {
                                    "files": [
                                        {
                                            "slot": "idle_day",
                                            "filename": "idle_mascot_day.jpg",
                                            "size": len(corrupted),
                                            "sha256": hashlib.sha256(b"EXPECTED_DIFFERENT").hexdigest(),
                                            "url": "/api/device/mascots/idle_day",
                                        }
                                    ]
                                },
                            }
                        ]
                    },
                )
            if request.url.path == "/api/device/mascots/idle_day":
                return httpx.Response(200, content=corrupted)
            return httpx.Response(404)

        reloaded = MagicMock()
        with tempfile.TemporaryDirectory() as tmpdir:
            _, music_dir, sync_mgr, events = self._build_sync_env(
                tmpdir,
                httpx.MockTransport(handler),
                on_mascots_updated=reloaded,
            )
            existing_path = os.path.join(music_dir, "idle_mascot_day.jpg")
            with open(existing_path, "wb") as fh:
                fh.write(good_existing)

            processed = sync_mgr.sync_pending_jobs()
            self.assertEqual(processed, 0)
            reloaded.assert_not_called()

            # Existing file remained completely intact
            with open(existing_path, "rb") as fh:
                self.assertEqual(fh.read(), good_existing)

            result_events = [p for a, p in events if a == "SYNC_JOB_RESULT"]
            self.assertEqual(len(result_events), 1)
            self.assertEqual(result_events[0]["status"], "failed")
            self.assertEqual(result_events[0]["error_code"], "CHECKSUM_MISMATCH")

    def test_idle_screen_request_reload_clears_cached_surfaces(self) -> None:
        with patch.dict("sys.modules", {"pygame": MagicMock()}):
            from jonibox.ui.screens.idle_screen import IdleScreen

            idle = IdleScreen()
            idle._loaded = True
            idle._day_loaded = True
            idle._bedtime_loaded = True
            idle._mascot_surface = MagicMock()
            idle._day_surface = MagicMock()
            idle._bedtime_surface = MagicMock()

            idle.request_reload()
            idle._apply_pending_reload()

            self.assertFalse(idle._loaded)
            self.assertFalse(idle._day_loaded)
            self.assertFalse(idle._bedtime_loaded)
            self.assertIsNone(idle._mascot_surface)
            self.assertIsNone(idle._day_surface)
            self.assertIsNone(idle._bedtime_surface)


if __name__ == "__main__":
    unittest.main()
