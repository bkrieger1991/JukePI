"""Tests for Box -> Cloud media import (inventory reporting, chunked upload, radio import, error handling)."""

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
from jonibox.cloud.protocol import (
    ACTION_LOCAL_LIBRARY_INVENTORY,
    ACTION_RESCAN_LIBRARY,
    ACTION_SYNC_JOB_RESULT,
    ACTION_SYNC_PROGRESS,
    CloudEnvelope,
    build_installed_albums_inventory,
)
from jonibox.cloud.sync_manager import SyncManager
from jonibox.config_manager import ConfigManager
from jonibox.library_scanner import LibraryScanner
from jonibox.state_machine import StateMachine


class TestBoxMediaImportPi(unittest.TestCase):
    """Verify Pi local inventory reporting and upload_album SyncJob execution."""

    def _build_env(
        self,
        tmpdir: str,
        handler_fn,
        upload_chunk_bytes: int = 1024,
    ):
        music_dir = os.path.join(tmpdir, "music")
        os.makedirs(music_dir, exist_ok=True)

        cm = ConfigManager(config_path=os.path.join(tmpdir, "config.json"))
        cm.update({"cloud": {"server_url": "https://jonibox.test"}})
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
        events: list[tuple[str, dict]] = []
        event_sender = lambda act, payload: events.append((act, payload)) or True

        cmd_handler = CommandHandler(
            config_manager=cm,
            library_scanner=scanner,
            state_machine=sm,
            alarm_manager=alarm_manager,
            event_sender=event_sender,
        )

        cred_store = CredentialsStore(path=os.path.join(tmpdir, "device_credentials.json"))
        cred_store.save(
            DeviceCredentials(
                device_id="dev-box-import",
                device_token="jb_dev_import_secret",
                server_url="https://jonibox.test",
            )
        )

        transport = httpx.MockTransport(handler_fn)
        sync_manager = SyncManager(
            config_manager=cm,
            credentials_store=cred_store,
            command_handler=cmd_handler,
            event_sender=event_sender,
            http_client_factory=lambda: httpx.Client(transport=transport),
            sleep_fn=lambda _s: None,
            upload_chunk_bytes=upload_chunk_bytes,
        )
        return music_dir, scanner, cmd_handler, sync_manager, events

    def test_inventory_and_rescan_report_albums_audiobooks_and_radios(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            music_dir, scanner, cmd_handler, _, events = self._build_env(
                tmpdir,
                lambda _req: httpx.Response(404),
            )

            # 1. Music album
            album_dir = os.path.join(music_dir, "kinderlieder")
            os.makedirs(album_dir)
            with open(os.path.join(album_dir, "01 - Lied.mp3"), "wb") as f:
                f.write(b"A" * 500)
            with open(os.path.join(album_dir, "cover.jpg"), "wb") as f:
                f.write(b"\xff\xd8\xff\xe0COVER")
            with open(os.path.join(album_dir, "album.json"), "w", encoding="utf-8") as f:
                json.dump(
                    {
                        "album_id": "old-hh-album-1",
                        "tag_id": "111222333",
                        "titel": "Kinderlieder",
                        "interpret": "Die Band",
                    },
                    f,
                )

            # 2. Audiobook with resume position
            book_dir = os.path.join(music_dir, "pumuckl")
            os.makedirs(book_dir)
            with open(os.path.join(book_dir, "01 - Folge.mp3"), "wb") as f:
                f.write(b"B" * 800)
            with open(os.path.join(book_dir, "02 - Folge.mp3"), "wb") as f:
                f.write(b"C" * 700)
            with open(os.path.join(book_dir, "album.json"), "w", encoding="utf-8") as f:
                json.dump(
                    {
                        "tag_id": "444555666",
                        "titel": "Pumuckl",
                        "interpret": "BR",
                        "audiobook": True,
                        "saved_track_index": 1,
                        "saved_time_pos": 37.5,
                    },
                    f,
                )

            # 3. Multi-station web radio
            radio_dir = os.path.join(music_dir, "radio-kinder")
            os.makedirs(radio_dir)
            with open(os.path.join(radio_dir, "album.json"), "w", encoding="utf-8") as f:
                json.dump(
                    {
                        "type": "radio",
                        "tag_id": "777888999",
                        "titel": "Kinderradio",
                        "interpret": "2 Sender",
                        "stations": [
                            {"name": "KIRAKA", "stream_url": "https://stream.example.test/kiraka"},
                            {"name": "TEDDY", "stream_url": "https://stream.example.test/teddy"},
                        ],
                    },
                    f,
                )

            ack = cmd_handler.handle_command(CloudEnvelope(action=ACTION_RESCAN_LIBRARY))
            self.assertTrue(ack.ok)
            self.assertEqual(ack.payload["installed_album_count"], 3)

            inv_events = [p for a, p in events if a == ACTION_LOCAL_LIBRARY_INVENTORY]
            self.assertEqual(len(inv_events), 1)
            by_folder = {item["folder"]: item for item in inv_events[0]["installed_albums"]}
            self.assertEqual(set(by_folder.keys()), {"kinderlieder", "pumuckl", "radio-kinder"})

            self.assertEqual(by_folder["kinderlieder"]["media_type"], "album")
            self.assertFalse(by_folder["kinderlieder"]["audiobook"])
            self.assertEqual(by_folder["kinderlieder"]["track_count"], 1)
            self.assertTrue(by_folder["kinderlieder"]["has_cover"])
            self.assertEqual(by_folder["kinderlieder"]["total_bytes"], 500 + len(b"\xff\xd8\xff\xe0COVER"))

            self.assertEqual(by_folder["pumuckl"]["media_type"], "album")
            self.assertTrue(by_folder["pumuckl"]["audiobook"])
            self.assertEqual(by_folder["pumuckl"]["track_count"], 2)
            self.assertEqual(by_folder["pumuckl"]["saved_track_index"], 1)
            self.assertEqual(by_folder["pumuckl"]["saved_time_pos"], 37.5)

            self.assertEqual(by_folder["radio-kinder"]["media_type"], "radio")
            self.assertEqual(by_folder["radio-kinder"]["station_count"], 2)
            self.assertEqual(by_folder["radio-kinder"]["total_bytes"], 0)

    def test_upload_album_job_chunks_files_commits_metadata_and_rewrites_local_album_json(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            track_bytes = b"ID3" + (b"X" * 2500) + b"END"
            cover_bytes = b"\xff\xd8\xff\xe0COVERBYTES"
            new_album_id = "0195f000-0001-7000-8000-000000000099"
            uploaded_chunks: dict[int, dict[int, bytes]] = {}
            init_payloads: list[dict] = []
            commit_payloads: list[dict] = []

            def mock_http(request: httpx.Request) -> httpx.Response:
                self.assertEqual(request.headers.get("Authorization"), "Bearer jb_dev_import_secret")
                if request.url.path == "/api/device/sync/jobs":
                    return httpx.Response(
                        200,
                        json={
                            "jobs": [
                                {
                                    "id": "job-up-1",
                                    "job_type": "upload_album",
                                    "album_id": None,
                                    "priority": 35,
                                    "status": "pending",
                                    "payload": {"folder": "pumuckl-alt", "import_tag_id": True},
                                }
                            ]
                        },
                    )
                if request.url.path == "/api/device/import/init":
                    init_payloads.append(json.loads(request.content.decode("utf-8")))
                    return httpx.Response(
                        200,
                        json={"ok": True, "session_id": "sess-1", "chunk_size_bytes": 1024},
                    )
                if request.url.path.startswith("/api/device/import/sess-1/files/"):
                    parts = request.url.path.split("/")
                    file_idx = int(parts[6])
                    chunk_idx = int(parts[8])
                    uploaded_chunks.setdefault(file_idx, {})[chunk_idx] = bytes(request.content)
                    return httpx.Response(200, json={"ok": True})
                if request.url.path == "/api/device/import/sess-1/commit":
                    commit_payloads.append(json.loads(request.content.decode("utf-8")))
                    return httpx.Response(
                        200,
                        json={
                            "ok": True,
                            "album_id": new_album_id,
                            "folder_slug": "br-pumuckl-abc123",
                            "meta_version": 1,
                            "content_version": 1,
                            "tag_id": "584193293077",
                            "total_bytes": len(track_bytes) + len(cover_bytes),
                        },
                    )
                return httpx.Response(404)

            music_dir, scanner, _, sync_manager, events = self._build_env(
                tmpdir,
                mock_http,
                upload_chunk_bytes=1024,
            )

            album_dir = os.path.join(music_dir, "pumuckl-alt")
            os.makedirs(album_dir)
            with open(os.path.join(album_dir, "01 - Spuk.mp3"), "wb") as f:
                f.write(track_bytes)
            with open(os.path.join(album_dir, "cover.jpg"), "wb") as f:
                f.write(cover_bytes)
            with open(os.path.join(album_dir, "statistics.json"), "w", encoding="utf-8") as f:
                json.dump({"album_stats": {"play_count": 7}, "tracks": {}}, f)
            with open(os.path.join(album_dir, "album.json"), "w", encoding="utf-8") as f:
                json.dump(
                    {
                        "album_id": "00000000-0000-0000-0000-000000000001",
                        "tag_id": "584193293077",
                        "titel": "Pumuckl Folge 1",
                        "interpret": "BR",
                        "audiobook": True,
                        "saved_track_index": 0,
                        "saved_time_pos": 42.5,
                        "tracks": [{"file": "01 - Spuk.mp3", "title": "Spuk in der Werkstatt", "duration": 180}],
                    },
                    f,
                )
            scanner.scan()

            processed = sync_manager.sync_pending_jobs()
            self.assertEqual(processed, 1)

            # Verify multi-chunk transfer reassembles cleanly
            self.assertEqual(len(init_payloads), 1)
            self.assertEqual(init_payloads[0]["files"][0]["chunk_count"], 3)
            reassembled_track = b"".join(uploaded_chunks[0][i] for i in sorted(uploaded_chunks[0]))
            reassembled_cover = b"".join(uploaded_chunks[1][i] for i in sorted(uploaded_chunks[1]))
            self.assertEqual(reassembled_track, track_bytes)
            self.assertEqual(reassembled_cover, cover_bytes)

            # Verify commit payload preserved audiobook state & statistics
            self.assertEqual(len(commit_payloads), 1)
            cp = commit_payloads[0]
            self.assertEqual(cp["title"], "Pumuckl Folge 1")
            self.assertTrue(cp["audiobook"])
            self.assertEqual(cp["saved_time_pos"], 42.5)
            self.assertEqual(cp["tag_id"], "584193293077")
            self.assertEqual(cp["stats"]["album_stats"]["play_count"], 7)

            # Verify local album.json was atomically updated with new album_id
            with open(os.path.join(album_dir, "album.json"), "r", encoding="utf-8") as f:
                updated_json = json.load(f)
            self.assertEqual(updated_json["album_id"], new_album_id)
            self.assertEqual(updated_json["meta_version"], 1)
            self.assertEqual(updated_json["content_version"], 1)

            # Scanner now indexes the album under the new household album_id
            found = scanner.get_album_by_id(new_album_id)
            self.assertIsNotNone(found)

            # Progress, inventory update, and completion result events emitted
            self.assertTrue(any(a == ACTION_SYNC_PROGRESS and p["stage"] == "uploading" for a, p in events))
            self.assertTrue(any(a == ACTION_LOCAL_LIBRARY_INVENTORY for a, _ in events))
            results = [p for a, p in events if a == ACTION_SYNC_JOB_RESULT]
            self.assertEqual(len(results), 1)
            self.assertEqual(results[0]["status"], "completed")
            self.assertEqual(results[0]["album_id"], new_album_id)

    def test_upload_radio_without_cover_and_error_cleanup(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            new_radio_id = "0195f000-0002-7000-8000-000000000088"
            deleted_sessions: list[str] = []
            jobs_queue: list[dict] = []

            def mock_http(request: httpx.Request) -> httpx.Response:
                if request.url.path == "/api/device/sync/jobs":
                    return httpx.Response(200, json={"jobs": list(jobs_queue)})
                if request.url.path == "/api/device/import/init":
                    body = json.loads(request.content.decode("utf-8"))
                    if body["folder"] == "quota-fail":
                        return httpx.Response(409, json={"ok": False, "error": "Speicherlimit erreicht."})
                    return httpx.Response(
                        200,
                        json={"ok": True, "session_id": f"sess-{body['folder']}", "chunk_size_bytes": 1024},
                    )
                if request.method == "PUT" and "sess-chunk-fail" in request.url.path:
                    return httpx.Response(400, json={"ok": False, "error": "Ungültiger Chunk"})
                if request.method == "DELETE" and request.url.path.startswith("/api/device/import/"):
                    deleted_sessions.append(request.url.path.rsplit("/", 1)[-1])
                    return httpx.Response(200, json={"ok": True})
                if request.url.path == "/api/device/import/sess-radio-nocover/commit":
                    body = json.loads(request.content.decode("utf-8"))
                    self.assertEqual(body["media_type"], "radio")
                    self.assertEqual(len(body["stations"]), 1)
                    return httpx.Response(
                        200,
                        json={
                            "ok": True,
                            "album_id": new_radio_id,
                            "meta_version": 1,
                            "content_version": 1,
                            "tag_id": "9001",
                        },
                    )
                return httpx.Response(404)

            music_dir, scanner, _, sync_manager, events = self._build_env(tmpdir, mock_http)

            # Radio without cover
            radio_dir = os.path.join(music_dir, "radio-nocover")
            os.makedirs(radio_dir)
            with open(os.path.join(radio_dir, "album.json"), "w", encoding="utf-8") as f:
                json.dump(
                    {
                        "type": "radio",
                        "tag_id": "9001",
                        "titel": "WDR Maus",
                        "interpret": "WDR",
                        "stream_url": "https://stream.example.test/maus",
                    },
                    f,
                )

            # Albums for quota & chunk failure scenarios
            for name in ("quota-fail", "chunk-fail"):
                d = os.path.join(music_dir, name)
                os.makedirs(d)
                with open(os.path.join(d, "01.mp3"), "wb") as f:
                    f.write(b"ID3DATA")
                with open(os.path.join(d, "album.json"), "w", encoding="utf-8") as f:
                    json.dump({"titel": name, "interpret": "Test"}, f)

            scanner.scan()

            jobs_queue[:] = [
                {"id": "j-radio", "job_type": "upload_album", "payload": {"folder": "radio-nocover"}},
                {"id": "j-quota", "job_type": "upload_album", "payload": {"folder": "quota-fail"}},
                {"id": "j-chunk", "job_type": "upload_album", "payload": {"folder": "chunk-fail"}},
            ]

            processed = sync_manager.sync_pending_jobs()
            self.assertEqual(processed, 1)
            self.assertIsNotNone(scanner.get_album_by_id(new_radio_id))
            self.assertIn("sess-chunk-fail", deleted_sessions)

            results_by_job = {p["job_id"]: p for a, p in events if a == ACTION_SYNC_JOB_RESULT}
            self.assertEqual(results_by_job["j-radio"]["status"], "completed")
            self.assertEqual(results_by_job["j-quota"]["status"], "failed")
            self.assertEqual(results_by_job["j-quota"]["error_code"], "QUOTA_EXCEEDED")
            self.assertEqual(results_by_job["j-chunk"]["status"], "failed")
            self.assertEqual(results_by_job["j-chunk"]["error_code"], "UPLOAD_CHUNK_ERROR")


if __name__ == "__main__":
    unittest.main()
