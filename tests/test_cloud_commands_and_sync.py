"""Unit tests for Phase C3 Pi CommandHandler, SyncManager (Part 1), and StateMachine cloud hooks."""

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
    ACTION_ALARM_DISMISS,
    ACTION_ALARM_SNOOZE,
    ACTION_ALARM_TEST,
    ACTION_APPLY_ALARMS,
    ACTION_APPLY_CONFIG,
    ACTION_PROGRESS_UPDATED,
    ACTION_RESCAN_LIBRARY,
    ACTION_RESET_ALBUM_PROGRESS,
    ACTION_RESET_ALBUM_STATS,
    ACTION_SET_VOLUME,
    ACTION_STATISTICS_DELTA,
    ACTION_STATUS_SNAPSHOT,
    ACTION_SYNC_JOB_RESULT,
    ACTION_SYNC_WAKEUP,
    ACTION_SYSTEM_REBOOT,
    ACTION_SYSTEM_RESTART_PLAYER,
    ACTION_SYSTEM_SHUTDOWN,
    ACTION_UNKNOWN_TAG_SCANNED,
    TYPE_ACK,
    TYPE_COMMAND,
    CloudEnvelope,
)
from jonibox.cloud.sync_manager import SyncManager
from jonibox.config_manager import ConfigManager
from jonibox.library_scanner import LibraryScanner
from jonibox.state_machine import StateMachine


def _create_test_album(
    music_dir: str,
    folder: str,
    tag_id: str,
    album_id: str = "",
    audiobook: bool = False,
    saved_track_index: int = 0,
    saved_time_pos: float = 0.0,
) -> str:
    album_dir = os.path.join(music_dir, folder)
    os.makedirs(album_dir, exist_ok=True)
    with open(os.path.join(album_dir, "01 - Track One.mp3"), "wb") as handle:
        handle.write(b"ID3testaudio1")
    with open(os.path.join(album_dir, "02 - Track Two.mp3"), "wb") as handle:
        handle.write(b"ID3testaudio2")
    manifest = {
        "tag_id": tag_id,
        "titel": "Test Album",
        "interpret": "Test Artist",
        "audiobook": audiobook,
        "saved_track_index": saved_track_index,
        "saved_time_pos": saved_time_pos,
    }
    if album_id:
        manifest["album_id"] = album_id
    with open(os.path.join(album_dir, "album.json"), "w", encoding="utf-8") as handle:
        json.dump(manifest, handle)
    return album_dir


class TestCommandHandlerAndSyncPart1(unittest.TestCase):
    """Verify every Phase C3 command, SyncManager Part 1 job type, and StateMachine event hook."""

    def _build_stack(self, tmpdir: str):
        music_dir = os.path.join(tmpdir, "music")
        os.makedirs(music_dir, exist_ok=True)
        alarms_dir = os.path.join(tmpdir, "Alarms")
        os.makedirs(alarms_dir, exist_ok=True)
        with open(os.path.join(alarms_dir, "kuckuck.mp3"), "wb") as handle:
            handle.write(b"ID3ringtone")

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
            alarms_dir=alarms_dir,
        )
        sm = StateMachine(cm, scanner, engine, alarm_manager=alarm_manager)
        events: list[tuple[str, dict]] = []

        def record_event(action: str, payload: dict) -> bool:
            events.append((action, payload))
            return True

        sm.set_cloud_event_sink(record_event)
        system_cmds: list[list[str]] = []
        wakeups: list[bool] = []

        handler = CommandHandler(
            config_manager=cm,
            library_scanner=scanner,
            state_machine=sm,
            alarm_manager=alarm_manager,
            sync_wakeup_callback=lambda: wakeups.append(True),
            event_sender=record_event,
            system_executor=lambda args: system_cmds.append(args),
            system_action_delay_seconds=0.0,
        )
        return music_dir, cm, scanner, engine, alarm_manager, sm, handler, events, system_cmds, wakeups

    def test_set_volume_apply_config_and_alarms_commands(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            _, cm, _, _, alarm_manager, sm, handler, events, _, _ = self._build_stack(tmpdir)

            # 1. SET_VOLUME
            vol_cmd = CloudEnvelope(
                id="c-vol",
                type=TYPE_COMMAND,
                action=ACTION_SET_VOLUME,
                payload={"virtual_volume": 72},
            )
            ack = handler(vol_cmd)
            self.assertEqual(ack.type, TYPE_ACK)
            self.assertTrue(ack.ok)
            self.assertEqual(ack.reply_to, "c-vol")
            self.assertEqual(int(round(sm.volume_val)), 72)
            self.assertEqual(cm.get_config().volume.current_virtual_volume, 72)

            # 2. APPLY_CONFIG
            cfg_cmd = CloudEnvelope(
                id="c-cfg",
                type=TYPE_COMMAND,
                action=ACTION_APPLY_CONFIG,
                payload={
                    "version": 4,
                    "config": {
                        "device_name": "Kinderzimmer Box",
                        "volume": {"max_hardware_limit": 45, "startup_volume": 25},
                        "usage_limits": {"enabled": True, "evening_end": "19:30"},
                        "display": {"ambient_ui_enabled": False},
                    },
                },
            )
            ack_cfg = handler(cfg_cmd)
            self.assertTrue(ack_cfg.ok)
            cfg = cm.get_config()
            self.assertEqual(cfg.version, 4)
            self.assertEqual(cfg.device_name, "Kinderzimmer Box")
            self.assertEqual(cfg.volume.max_hardware_limit, 45)
            self.assertTrue(cfg.usage_limits.enabled)
            self.assertEqual(cfg.usage_limits.evening_end, "19:30")
            self.assertFalse(cfg.display.ambient_ui_enabled)
            # server_url preserved even when omitted in patch
            self.assertEqual(cfg.cloud.server_url, "https://jonibox.test")

            # 3. APPLY_ALARMS + ALARM_TEST + SNOOZE + DISMISS
            alarms_cmd = CloudEnvelope(
                id="c-alarms",
                type=TYPE_COMMAND,
                action=ACTION_APPLY_ALARMS,
                payload={
                    "alarms": [
                        {
                            "id": "0195a8f2-1111-7000-8000-000000000001",
                            "label": "Schule",
                            "time": "06:45",
                            "enabled": True,
                            "weekdays": [0, 1, 2, 3, 4],
                            "sound": "kuckuck.mp3",
                            "volume": 65,
                            "fade_in_seconds": 15,
                            "snooze_minutes": 5,
                            "max_snooze_count": 2,
                        }
                    ]
                },
            )
            ack_alarms = handler(alarms_cmd)
            self.assertTrue(ack_alarms.ok)
            self.assertEqual(ack_alarms.payload["count"], 1)
            stored = alarm_manager.list_alarms()
            self.assertEqual(len(stored), 1)
            self.assertEqual(stored[0].id, "0195a8f2-1111-7000-8000-000000000001")
            self.assertEqual(stored[0].target_volume, 65)

            ack_test = handler(
                CloudEnvelope(
                    id="c-test",
                    type=TYPE_COMMAND,
                    action=ACTION_ALARM_TEST,
                    payload={"alarm_id": "0195a8f2-1111-7000-8000-000000000001"},
                )
            )
            self.assertTrue(ack_test.ok)
            self.assertTrue(sm.is_alarm_active())

            ack_snooze = handler(CloudEnvelope(id="c-snz", type=TYPE_COMMAND, action=ACTION_ALARM_SNOOZE))
            self.assertTrue(ack_snooze.ok)
            self.assertTrue(ack_snooze.payload["snoozed"])

            ack_dismiss = handler(CloudEnvelope(id="c-dis", type=TYPE_COMMAND, action=ACTION_ALARM_DISMISS))
            self.assertTrue(ack_dismiss.ok)
            self.assertTrue(ack_dismiss.payload["dismissed"])
            self.assertFalse(sm.is_alarm_active())
            self.assertTrue(any(act == ACTION_STATUS_SNAPSHOT for act, _ in events))

    def test_rescan_reset_progress_reset_stats_and_system_commands(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            music_dir, _, scanner, _, _, sm, handler, events, system_cmds, wakeups = self._build_stack(tmpdir)

            # Create hidden .staging folder (must be ignored by LibraryScanner!)
            _create_test_album(music_dir, ".staging/temp_album", "999", album_id="staging-id")
            album_dir = _create_test_album(
                music_dir,
                "hoerbuch_1",
                "123456",
                album_id="alb-guid-1",
                audiobook=True,
                saved_track_index=1,
                saved_time_pos=42.5,
            )

            ack_rescan = handler(CloudEnvelope(id="c-rescan", type=TYPE_COMMAND, action=ACTION_RESCAN_LIBRARY))
            self.assertTrue(ack_rescan.ok)
            self.assertEqual(ack_rescan.payload["assigned_album_count"], 1)
            found = scanner.find_album("alb-guid-1")
            self.assertIsNotNone(found)
            assert found is not None
            self.assertEqual(found.saved_track_index, 1)

            # Write stats file to verify RESET_ALBUM_STATS removes it and emits delta
            stats = sm.statistics_manager.load_album_statistics(found)
            stats.album_stats.play_count = 7
            sm.statistics_manager.save_album_statistics(album_dir, stats)

            ack_reset_prog = handler(
                CloudEnvelope(
                    id="c-rp",
                    type=TYPE_COMMAND,
                    action=ACTION_RESET_ALBUM_PROGRESS,
                    payload={"album_id": "alb-guid-1"},
                )
            )
            self.assertTrue(ack_reset_prog.ok)
            with open(os.path.join(album_dir, "album.json"), "r", encoding="utf-8") as handle:
                saved_manifest = json.load(handle)
            self.assertEqual(saved_manifest["saved_track_index"], 0)
            self.assertEqual(saved_manifest["saved_time_pos"], 0.0)
            self.assertEqual(saved_manifest["album_id"], "alb-guid-1")

            ack_reset_stats = handler(
                CloudEnvelope(
                    id="c-rs",
                    type=TYPE_COMMAND,
                    action=ACTION_RESET_ALBUM_STATS,
                    payload={"album_id": "alb-guid-1"},
                )
            )
            self.assertTrue(ack_reset_stats.ok)
            self.assertFalse(os.path.exists(os.path.join(album_dir, "statistics.json")))
            self.assertTrue(any(act == ACTION_STATISTICS_DELTA for act, _ in events))

            # Wakeup & system commands
            self.assertTrue(handler(CloudEnvelope(id="c-wk", type=TYPE_COMMAND, action=ACTION_SYNC_WAKEUP)).ok)
            self.assertEqual(len(wakeups), 1)

            self.assertTrue(handler(CloudEnvelope(id="c-rb", type=TYPE_COMMAND, action=ACTION_SYSTEM_REBOOT)).ok)
            self.assertTrue(handler(CloudEnvelope(id="c-rp2", type=TYPE_COMMAND, action=ACTION_SYSTEM_RESTART_PLAYER)).ok)
            self.assertTrue(handler(CloudEnvelope(id="c-sd", type=TYPE_COMMAND, action=ACTION_SYSTEM_SHUTDOWN)).ok)
            self.assertEqual(len(system_cmds), 3)

    def test_state_machine_cloud_hooks_emit_unknown_tag_progress_and_stats_delta(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            music_dir, _, scanner, engine, _, sm, _, events, _, _ = self._build_stack(tmpdir)
            _create_test_album(
                music_dir,
                "buch",
                "TAG_BOOK",
                album_id="alb-book-1",
                audiobook=True,
            )
            scanner.scan()

            # Unknown tag emits UNKNOWN_TAG_SCANNED
            sm.on_tag_placed("UNKNOWN_999", now=1000.0)
            unknown_events = [p for a, p in events if a == ACTION_UNKNOWN_TAG_SCANNED]
            self.assertEqual(len(unknown_events), 1)
            self.assertEqual(unknown_events[0]["tag_id"], "UNKNOWN_999")

            # Known audiobook placed, played >= 10s, then removed -> emits PROGRESS_UPDATED & STATISTICS_DELTA
            sm.on_tag_placed("TAG_BOOK", now=1005.0)
            engine.poll_status.return_value = PlaybackStatus(
                time_pos=18.0,
                duration=120.0,
                playlist_pos=0,
                paused=False,
                media_title="Kapitel 1",
            )
            sm.update(now=1018.0)
            engine.get_property.side_effect = lambda prop, default=None: (
                22.0 if prop == "time-pos" else (0 if prop == "playlist-pos" else None)
            )
            sm.on_tag_removed("TAG_BOOK", now=1022.0)

            prog_events = [p for a, p in events if a == ACTION_PROGRESS_UPDATED]
            stats_events = [p for a, p in events if a == ACTION_STATISTICS_DELTA]
            self.assertGreaterEqual(len(prog_events), 1)
            self.assertEqual(prog_events[-1]["album_id"], "alb-book-1")
            self.assertEqual(prog_events[-1]["saved_time_pos"], 22.0)
            self.assertGreaterEqual(len(stats_events), 1)
            self.assertEqual(stats_events[-1]["albums"][0]["album_id"], "alb-book-1")
            self.assertEqual(stats_events[-1]["albums"][0]["album_stats"]["play_count"], 1)

    def test_sync_manager_part1_processes_queued_jobs_and_reports_results(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            music_dir, cm, scanner, _, alarm_manager, _, handler, events, _, _ = self._build_stack(tmpdir)
            _create_test_album(
                music_dir,
                "buch_sync",
                "TAG_SYNC",
                album_id="alb-sync-1",
                audiobook=True,
                saved_track_index=1,
                saved_time_pos=50.0,
            )
            scanner.scan()

            cred_store = CredentialsStore(path=os.path.join(tmpdir, "device_credentials.json"))
            cred_store.save(
                DeviceCredentials(
                    device_id="dev-1",
                    device_token="jb_dev_secret",
                    server_url="https://jonibox.test",
                )
            )

            queued_jobs = {
                "jobs": [
                    {
                        "id": "job-1",
                        "job_type": "sync_config",
                        "album_id": None,
                        "priority": 10,
                        "status": "pending",
                        "payload": {"version": 2, "config": {"volume": {"max_hardware_limit": 50}}},
                    },
                    {
                        "id": "job-2",
                        "job_type": "sync_alarms",
                        "album_id": None,
                        "priority": 10,
                        "status": "pending",
                        "payload": {
                            "alarms": [
                                {"id": "alarm-1", "label": "Aufstehen", "time": "07:15", "enabled": True}
                            ]
                        },
                    },
                    {
                        "id": "job-3",
                        "job_type": "reset_progress",
                        "album_id": "alb-sync-1",
                        "priority": 20,
                        "status": "pending",
                        "payload": {},
                    },
                    {
                        "id": "job-4",
                        "job_type": "reset_stats",
                        "album_id": "alb-sync-1",
                        "priority": 20,
                        "status": "pending",
                        "payload": {},
                    },
                ]
            }

            def mock_handler(request: httpx.Request) -> httpx.Response:
                self.assertEqual(request.url.path, "/api/device/sync/jobs")
                self.assertEqual(request.headers.get("Authorization"), "Bearer jb_dev_secret")
                return httpx.Response(200, json=queued_jobs)

            transport = httpx.MockTransport(mock_handler)
            sync_events: list[tuple[str, dict]] = []
            sync_manager = SyncManager(
                config_manager=cm,
                credentials_store=cred_store,
                command_handler=handler,
                event_sender=lambda act, payload: sync_events.append((act, payload)) or True,
                http_client_factory=lambda: httpx.Client(transport=transport),
            )

            count = sync_manager.sync_pending_jobs()
            self.assertEqual(count, 4)
            self.assertEqual(cm.get_config().volume.max_hardware_limit, 50)
            self.assertEqual(len(alarm_manager.list_alarms()), 1)
            self.assertEqual(alarm_manager.list_alarms()[0].time, "07:15")

            results = [p for act, p in sync_events if act == ACTION_SYNC_JOB_RESULT]
            self.assertEqual(len(results), 4)
            self.assertTrue(all(r["status"] == "completed" for r in results))
            self.assertEqual([r["job_id"] for r in results], ["job-1", "job-2", "job-3", "job-4"])


if __name__ == "__main__":
    unittest.main()
