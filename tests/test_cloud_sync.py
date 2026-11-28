"""Unit tests for Phase C5 Pi SyncManager (Range-Resume, SHA-256, Disk-Full, Delta-Sync, Delete)."""

import hashlib
import json
import os
import tempfile
import unittest
from unittest.mock import MagicMock

import httpx

from jonibox.alarm_manager import AlarmManager
from jonibox.audio_engine import AudioEngine, PlaybackStatus
from jonibox.cloud.command_handler import CommandHandler
from jonibox.cloud.credentials import CredentialsStore, DeviceCredentials
from jonibox.cloud.protocol import ACTION_SYNC_JOB_RESULT, ACTION_SYNC_PROGRESS
from jonibox.cloud.sync_manager import SyncManager
from jonibox.config_manager import ConfigManager
from jonibox.library_scanner import LibraryScanner
from jonibox.state_machine import StateMachine


def _sha256(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


class TestCloudSyncPhaseC5(unittest.TestCase):
    """Verify resumable album downloads, checksum verification, disk-full guard, atomic updates, and deletes."""

    def _build_env(
        self,
        tmpdir: str,
        handler_fn,
        disk_free_bytes: int = 10 * 1024 * 1024 * 1024,
    ):
        music_dir = os.path.join(tmpdir, "music")
        os.makedirs(music_dir, exist_ok=True)

        cm = ConfigManager(config_path=os.path.join(tmpdir, "config.json"))
        cm.update({"cloud": {"server_url": "https://jonibox.test", "min_free_disk_mb": 100}})
        scanner = LibraryScanner(music_dir)
        engine = MagicMock(spec=AudioEngine)
        engine.max_hardware_limit = 60
        engine.virtual_volume = 35.0
        engine.set_virtual_volume.side_effect = lambda v, limit: round((v / 100.0) * limit, 1)
        engine.get_property.return_value = 0.0
        engine.poll_status.return_value = PlaybackStatus()

        alarm_manager = AlarmManager(
            alarms_file=os.path.join(tmpdir, "alarms.json"),
            alarms_dir=os.path.join(tmpdir, "Alarms"),
        )
        sm = StateMachine(cm, scanner, engine, alarm_manager=alarm_manager)
        cmd_handler = CommandHandler(
            config_manager=cm,
            library_scanner=scanner,
            state_machine=sm,
            alarm_manager=alarm_manager,
        )

        cred_store = CredentialsStore(path=os.path.join(tmpdir, "device_credentials.json"))
        cred_store.save(
            DeviceCredentials(
                device_id="dev-sync-c5",
                device_token="jb_dev_sync_secret",
                server_url="https://jonibox.test",
            )
        )

        events: list[tuple[str, dict]] = []
        transport = httpx.MockTransport(handler_fn)
        sync_manager = SyncManager(
            config_manager=cm,
            credentials_store=cred_store,
            command_handler=cmd_handler,
            event_sender=lambda act, payload: events.append((act, payload)) or True,
            http_client_factory=lambda: httpx.Client(transport=transport),
            disk_usage_provider=lambda _p: (disk_free_bytes, 32 * 1024 * 1024 * 1024),
            sleep_fn=lambda _s: None,
        )
        return music_dir, scanner, engine, sm, sync_manager, events

    def test_resumable_download_after_partial_interruption_and_library_lookup(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            album_id = "0195c500-0001-7000-8000-000000000001"
            track1 = b"ID3" + (b"A" * 1024) + (b"B" * 1024)
            cover = b"\xff\xd8\xff\xe0FAKEJPEGCOVERDATA"
            range_headers_seen: list[str | None] = []

            manifest = {
                "job_id": "job-dl-1",
                "job_type": "download_album",
                "album_id": album_id,
                "folder_slug": "kinderhits",
                "meta_version": 2,
                "content_version": 1,
                "total_bytes": len(track1) + len(cover),
                "album_json": {
                    "album_id": album_id,
                    "tag_id": "584191175012",
                    "titel": "Kinderhits",
                    "interpret": "Die Band",
                    "audiobook": False,
                    "tracks": [{"file": "01 - Lied.mp3", "title": "Lied", "duration": 95}],
                },
                "files": [
                    {
                        "name": "01 - Lied.mp3",
                        "size": len(track1),
                        "sha256": _sha256(track1),
                        "url": f"/api/device/files/{album_id}/01%20-%20Lied.mp3",
                    },
                    {
                        "name": "cover.jpg",
                        "size": len(cover),
                        "sha256": _sha256(cover),
                        "url": f"/api/device/files/{album_id}/cover.jpg",
                    },
                ],
            }

            def mock_http(request: httpx.Request) -> httpx.Response:
                self.assertEqual(request.headers.get("Authorization"), "Bearer jb_dev_sync_secret")
                if request.url.path == "/api/device/sync/jobs":
                    return httpx.Response(
                        200,
                        json={
                            "jobs": [
                                {
                                    "id": "job-dl-1",
                                    "job_type": "download_album",
                                    "album_id": album_id,
                                    "priority": 40,
                                    "status": "pending",
                                    "payload": {},
                                }
                            ]
                        },
                    )
                if request.url.path == "/api/device/sync/jobs/job-dl-1/manifest":
                    return httpx.Response(200, json=manifest)
                if request.url.path.endswith("01%20-%20Lied.mp3") or request.url.path.endswith("01 - Lied.mp3"):
                    rng = request.headers.get("Range")
                    range_headers_seen.append(rng)
                    if rng and rng.startswith("bytes="):
                        start = int(rng.split("=")[1].split("-")[0])
                        return httpx.Response(
                            206,
                            content=track1[start:],
                            headers={"Content-Range": f"bytes {start}-{len(track1) - 1}/{len(track1)}"},
                        )
                    return httpx.Response(200, content=track1)
                if request.url.path.endswith("cover.jpg"):
                    return httpx.Response(200, content=cover)
                return httpx.Response(404)

            music_dir, scanner, _, _, sync_manager, events = self._build_env(tmpdir, mock_http)

            # Pre-populate a partial .part file in .staging/<album_id>/ to simulate WLAN disconnect mid-transfer!
            staging_dir = os.path.join(music_dir, ".staging", album_id)
            os.makedirs(staging_dir, exist_ok=True)
            partial_len = 700
            with open(os.path.join(staging_dir, "01 - Lied.mp3.part"), "wb") as handle:
                handle.write(track1[:partial_len])

            # LibraryScanner must completely ignore .staging/!
            scanner.scan()
            self.assertEqual(len(scanner.get_library_entries()), 0)

            processed = sync_manager.sync_pending_jobs()
            self.assertEqual(processed, 1)
            self.assertEqual(range_headers_seen, [f"bytes={partial_len}-"])

            # Verify album committed atomically and indexed by album_id AND tag_id!
            found = scanner.get_album_by_id(album_id)
            self.assertIsNotNone(found)
            assert found is not None
            self.assertEqual(found.titel, "Kinderhits")
            self.assertEqual(found.tag_id, "584191175012")
            self.assertEqual(found.meta_version, 2)
            self.assertTrue(os.path.isfile(os.path.join(found.path, "01 - Lied.mp3")))
            with open(os.path.join(found.path, "01 - Lied.mp3"), "rb") as handle:
                self.assertEqual(handle.read(), track1)
            self.assertFalse(os.path.exists(staging_dir))

            progress_events = [p for a, p in events if a == ACTION_SYNC_PROGRESS]
            result_events = [p for a, p in events if a == ACTION_SYNC_JOB_RESULT]
            self.assertGreaterEqual(len(progress_events), 2)
            self.assertEqual(len(result_events), 1)
            self.assertEqual(result_events[0]["status"], "completed")
            self.assertEqual(result_events[0]["meta_version"], 2)

    def test_sha256_mismatch_retries_and_reports_checksum_failure_after_3_attempts(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            album_id = "0195c500-0002-7000-8000-000000000002"
            good_bytes = b"ID3-valid-audio"
            attempts = {"count": 0}

            def mock_http(request: httpx.Request) -> httpx.Response:
                if request.url.path == "/api/device/sync/jobs":
                    return httpx.Response(
                        200,
                        json={"jobs": [{"id": "job-sha", "job_type": "download_album", "album_id": album_id, "payload": {}}]},
                    )
                if request.url.path == "/api/device/sync/jobs/job-sha/manifest":
                    return httpx.Response(
                        200,
                        json={
                            "job_id": "job-sha",
                            "job_type": "download_album",
                            "album_id": album_id,
                            "folder_slug": "corrupt_album",
                            "meta_version": 1,
                            "content_version": 1,
                            "total_bytes": len(good_bytes),
                            "album_json": {"album_id": album_id, "tag_id": "111", "titel": "Test", "interpret": "Art"},
                            "files": [
                                {
                                    "name": "01.mp3",
                                    "size": len(good_bytes),
                                    "sha256": _sha256(good_bytes),
                                    "url": f"/api/device/files/{album_id}/01.mp3",
                                }
                            ],
                        },
                    )
                if request.url.path.endswith("01.mp3"):
                    attempts["count"] += 1
                    return httpx.Response(200, content=b"CORRUPTED-PAYLOAD")
                return httpx.Response(404)

            music_dir, scanner, _, _, sync_manager, events = self._build_env(tmpdir, mock_http)
            processed = sync_manager.sync_pending_jobs()
            self.assertEqual(processed, 0)
            self.assertEqual(attempts["count"], 3)
            self.assertIsNone(scanner.get_album_by_id(album_id))
            self.assertFalse(os.path.exists(os.path.join(music_dir, "corrupt_album")))

            results = [p for a, p in events if a == ACTION_SYNC_JOB_RESULT]
            self.assertEqual(len(results), 1)
            self.assertEqual(results[0]["status"], "failed")
            self.assertEqual(results[0]["error_code"], "CHECKSUM_MISMATCH")

    def test_disk_full_aborts_before_downloading_with_insufficient_storage_code(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            album_id = "0195c500-0003-7000-8000-000000000003"
            file_downloads = {"count": 0}

            def mock_http(request: httpx.Request) -> httpx.Response:
                if request.url.path == "/api/device/sync/jobs":
                    return httpx.Response(
                        200,
                        json={"jobs": [{"id": "job-full", "job_type": "download_album", "album_id": album_id, "payload": {}}]},
                    )
                if request.url.path == "/api/device/sync/jobs/job-full/manifest":
                    return httpx.Response(
                        200,
                        json={
                            "job_id": "job-full",
                            "job_type": "download_album",
                            "album_id": album_id,
                            "folder_slug": "huge_album",
                            "meta_version": 1,
                            "content_version": 1,
                            "total_bytes": 50 * 1024 * 1024,
                            "album_json": {"album_id": album_id, "tag_id": "222", "titel": "Huge", "interpret": "Art"},
                            "files": [
                                {
                                    "name": "01.mp3",
                                    "size": 50 * 1024 * 1024,
                                    "sha256": "deadbeef",
                                    "url": f"/api/device/files/{album_id}/01.mp3",
                                }
                            ],
                        },
                    )
                file_downloads["count"] += 1
                return httpx.Response(200, content=b"should-never-be-called")

            # Only 20 MB free while min_free_disk_mb=100 MB + 50 MB album -> INSUFFICIENT_STORAGE!
            _, _, _, _, sync_manager, events = self._build_env(
                tmpdir,
                mock_http,
                disk_free_bytes=20 * 1024 * 1024,
            )

            processed = sync_manager.sync_pending_jobs()
            self.assertEqual(processed, 0)
            self.assertEqual(file_downloads["count"], 0)
            results = [p for a, p in events if a == ACTION_SYNC_JOB_RESULT]
            self.assertEqual(results[0]["status"], "failed")
            self.assertEqual(results[0]["error_code"], "INSUFFICIENT_STORAGE")

    def test_delta_update_meta_cover_atomic_stats_preservation_and_delete_while_playing(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            album_id = "0195c500-0004-7000-8000-000000000004"
            new_cover_bytes = b"\xff\xd8\xff\xe0NEWCOVER600X600"
            jobs_queue: list[dict] = []

            def mock_http(request: httpx.Request) -> httpx.Response:
                if request.url.path == "/api/device/sync/jobs":
                    return httpx.Response(200, json={"jobs": list(jobs_queue)})
                if request.url.path == "/api/device/sync/jobs/job-cov/manifest":
                    return httpx.Response(
                        200,
                        json={
                            "job_id": "job-cov",
                            "job_type": "update_cover",
                            "album_id": album_id,
                            "folder_slug": "pumuckl",
                            "meta_version": 3,
                            "content_version": 1,
                            "total_bytes": len(new_cover_bytes),
                            "album_json": {"album_id": album_id, "tag_id": "999000", "titel": "Pumuckl Neu", "interpret": "BR"},
                            "files": [
                                {
                                    "name": "cover.jpg",
                                    "size": len(new_cover_bytes),
                                    "sha256": _sha256(new_cover_bytes),
                                    "url": f"/api/device/files/{album_id}/cover.jpg",
                                }
                            ],
                        },
                    )
                if request.url.path.endswith("cover.jpg"):
                    return httpx.Response(200, content=new_cover_bytes)
                return httpx.Response(404)

            music_dir, scanner, engine, sm, sync_manager, events = self._build_env(tmpdir, mock_http)

            # Seed existing album with audiobook progress & statistics.json
            album_dir = os.path.join(music_dir, "pumuckl")
            os.makedirs(album_dir, exist_ok=True)
            with open(os.path.join(album_dir, "01 - Folge.mp3"), "wb") as handle:
                handle.write(b"ID3audio")
            with open(os.path.join(album_dir, "cover.jpg"), "wb") as handle:
                handle.write(b"OLDCOVER")
            with open(os.path.join(album_dir, "statistics.json"), "w", encoding="utf-8") as handle:
                json.dump({"album_stats": {"play_count": 9}}, handle)
            with open(os.path.join(album_dir, "album.json"), "w", encoding="utf-8") as handle:
                json.dump(
                    {
                        "album_id": album_id,
                        "tag_id": "111222",
                        "titel": "Pumuckl Alt",
                        "interpret": "BR",
                        "audiobook": True,
                        "saved_track_index": 0,
                        "saved_time_pos": 42.5,
                    },
                    handle,
                )
            scanner.scan()

            # 1. Delta UpdateMeta: updates title & NFC tag while preserving audiobook resume position!
            jobs_queue[:] = [
                {
                    "id": "job-meta",
                    "job_type": "update_meta",
                    "album_id": album_id,
                    "payload": {
                        "album_id": album_id,
                        "folder_slug": "pumuckl",
                        "meta_version": 2,
                        "album_json": {
                            "album_id": album_id,
                            "tag_id": "999000",
                            "titel": "Pumuckl Neu",
                            "interpret": "BR",
                            "audiobook": True,
                        },
                    },
                },
                {
                    "id": "job-cov",
                    "job_type": "update_cover",
                    "album_id": album_id,
                    "payload": {"album_id": album_id, "folder_slug": "pumuckl"},
                },
            ]
            self.assertEqual(sync_manager.sync_pending_jobs(), 2)
            updated = scanner.get_album_by_id(album_id)
            self.assertIsNotNone(updated)
            assert updated is not None
            self.assertEqual(updated.titel, "Pumuckl Neu")
            self.assertEqual(updated.tag_id, "999000")
            self.assertEqual(updated.saved_time_pos, 42.5)
            with open(os.path.join(album_dir, "cover.jpg"), "rb") as handle:
                self.assertEqual(handle.read(), new_cover_bytes)
            self.assertTrue(os.path.isfile(os.path.join(album_dir, "statistics.json")))

            # 2. Start playing the album, then execute DeleteAlbum -> playback stops & folder removed!
            sm.on_tag_placed("999000", now=100.0)
            self.assertTrue(sm.is_playing)
            jobs_queue[:] = [
                {
                    "id": "job-del",
                    "job_type": "delete_album",
                    "album_id": album_id,
                    "payload": {"album_id": album_id, "folder_slug": "pumuckl"},
                }
            ]
            self.assertEqual(sync_manager.sync_pending_jobs(), 1)
            self.assertFalse(sm.is_playing)
            self.assertIsNone(sm.current_album)
            self.assertFalse(os.path.exists(album_dir))
            self.assertIsNone(scanner.get_album_by_id(album_id))
            engine.stop.assert_called()


if __name__ == "__main__":
    unittest.main()
