"""Comprehensive unit tests for Milestone 11: Alarm Clock (Weckerfunktion)."""

from datetime import datetime
import gc
import importlib
import json
import os
import sys
import tempfile
import types
import unittest
from unittest.mock import MagicMock, patch

import customtkinter as ctk
from fastapi.testclient import TestClient

from jonibox.alarm_manager import (
    AlarmEntry,
    AlarmManager,
    derive_sound_label,
    validate_sound_filename,
)
from jonibox.announcement_manager import AnnouncementManager
from jonibox.api.server import create_app
from jonibox.audio_engine import AudioEngine
from jonibox.config_manager import ConfigManager
from jonibox.display_manager import DisplayManager
from jonibox.library_scanner import LibraryScanner
from jonibox.state_machine import ScreenMode, StateMachine
from jonibox_manager.models import DeviceStatus
from jonibox_manager.transport import LocalNetworkTransport
from jonibox_manager.ui.views.alarms_view import AlarmsView
from jonibox_manager.ui.views.status_dashboard import StatusDashboardView
from tests.test_milestone2 import _build_fake_pygame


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


class TestAlarmManagerCore(unittest.TestCase):
    """Tests for AlarmEntry validation, Alarms/ scanning, scheduling, and persistence."""

    def test_sound_filename_validation_and_label_derivation(self) -> None:
        self.assertEqual(validate_sound_filename("vogelgezwitscher.mp3"), "vogelgezwitscher.mp3")
        self.assertEqual(validate_sound_filename("  "), "")
        self.assertEqual(derive_sound_label("sanfter_gong-01.mp3"), "Sanfter Gong 01")

        for bad in ("../evil.mp3", "sub/tone.mp3", "sub\\tone.mp3", "alarm.wav", "alarm.ogg"):
            with self.assertRaises(ValueError):
                validate_sound_filename(bad)

    def test_unlimited_crud_atomic_persistence_and_sounds_discovery(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            alarms_file = os.path.join(tmpdir, "alarms.json")
            alarms_dir = os.path.join(tmpdir, "Alarms")
            os.makedirs(alarms_dir, exist_ok=True)
            for name in ("vogelgezwitscher.mp3", "sanfter_gong.mp3", "ignore.txt", ".hidden.mp3"):
                with open(os.path.join(alarms_dir, name), "wb") as handle:
                    handle.write(b"ID3")

            mgr = AlarmManager(alarms_file=alarms_file, alarms_dir=alarms_dir)
            sounds = mgr.list_available_sounds()
            self.assertEqual([s.filename for s in sounds], ["sanfter_gong.mp3", "vogelgezwitscher.mp3"])
            self.assertEqual(sounds[0].label, "Sanfter Gong")

            created_ids: list[str] = []
            for idx in range(5):
                entry = mgr.create_alarm(
                    {
                        "label": f"Wecker {idx}",
                        "time": f"{6 + idx:02d}:15",
                        "weekdays": [0, 1, 2, 3, 4] if idx % 2 == 0 else [],
                        "sound": "vogelgezwitscher.mp3",
                        "target_volume": 65,
                        "fade_in_seconds": 20,
                    }
                )
                created_ids.append(entry.id)

            self.assertEqual(len(mgr.list_alarms()), 5)

            reloaded = AlarmManager(alarms_file=alarms_file, alarms_dir=alarms_dir)
            self.assertEqual(len(reloaded.list_alarms()), 5)

            toggled = reloaded.toggle_alarm(created_ids[0], enabled=False)
            self.assertIsNotNone(toggled)
            assert toggled is not None
            self.assertFalse(toggled.enabled)

            updated = reloaded.update_alarm(
                created_ids[1],
                {"label": "Wochenende", "weekdays": [5, 6], "time": "08:30"},
            )
            self.assertIsNotNone(updated)
            assert updated is not None
            self.assertEqual(updated.repeat_summary_de(), "Sa, So")

            self.assertTrue(reloaded.delete_alarm(created_ids[4]))
            self.assertEqual(len(reloaded.list_alarms()), 4)

    def test_scheduling_oneshot_autodisable_and_same_minute_dedup(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            alarms_file = os.path.join(tmpdir, "alarms.json")
            alarms_dir = os.path.join(tmpdir, "Alarms")
            os.makedirs(alarms_dir, exist_ok=True)
            mgr = AlarmManager(alarms_file=alarms_file, alarms_dir=alarms_dir)

            oneshot = mgr.create_alarm(
                {"label": "Einmal", "time": "07:10", "weekdays": [], "enabled": True}
            )
            weekday_alarm = mgr.create_alarm(
                {
                    "label": "Schule",
                    "time": "06:45",
                    "weekdays": [0, 1, 2, 3, 4],
                    "enabled": True,
                }
            )

            # Wednesday 06:45 -> weekday_alarm triggers once, not twice in same minute.
            wed_0645 = datetime(2026, 11, 25, 6, 45, 5)
            due1 = mgr.get_due_alarm(wed_0645)
            self.assertIsNotNone(due1)
            assert due1 is not None
            self.assertEqual(due1.id, weekday_alarm.id)
            self.assertIsNone(mgr.get_due_alarm(datetime(2026, 11, 25, 6, 45, 45)))

            # Saturday 06:45 -> weekday alarm must not trigger.
            sat_0645 = datetime(2026, 11, 28, 6, 45, 0)
            self.assertIsNone(mgr.get_due_alarm(sat_0645))

            # One-shot at 07:10 triggers and automatically disables itself on disk.
            wed_0710 = datetime(2026, 11, 25, 7, 10, 0)
            due_one = mgr.get_due_alarm(wed_0710)
            self.assertIsNotNone(due_one)
            assert due_one is not None
            self.assertEqual(due_one.id, oneshot.id)
            reloaded_one = mgr.get_alarm(oneshot.id)
            assert reloaded_one is not None
            self.assertFalse(reloaded_one.enabled)

            next_info = mgr.get_next_alarm_info(datetime(2026, 11, 25, 6, 0, 0))
            self.assertIsNotNone(next_info)
            assert next_info is not None
            self.assertEqual(next_info["id"], weekday_alarm.id)
            self.assertEqual(next_info["in_seconds"], 2700)


class TestStateMachineAlarmLifecycle(unittest.TestCase):
    """Tests for alarm triggering, fade-in, chime fallback, snooze, auto-stop, and deferral."""

    def _build_sm(
        self,
        tmpdir: str,
        create_mp3: bool = True,
        config_overrides: dict | None = None,
    ) -> tuple[StateMachine, AlarmManager, MagicMock, str]:
        cfg_path = os.path.join(tmpdir, "config.json")
        music_dir = os.path.join(tmpdir, "music")
        alarms_dir = os.path.join(tmpdir, "Alarms")
        alarms_file = os.path.join(tmpdir, "alarms.json")
        os.makedirs(music_dir, exist_ok=True)
        os.makedirs(alarms_dir, exist_ok=True)

        mp3_path = os.path.join(alarms_dir, "sanfter_gong.mp3")
        if create_mp3:
            with open(mp3_path, "wb") as handle:
                handle.write(b"ID3")

        alb_dir = os.path.join(music_dir, "Album1")
        os.makedirs(alb_dir, exist_ok=True)
        with open(os.path.join(alb_dir, "album.json"), "w", encoding="utf-8") as handle:
            json.dump({"tag_id": "TAG_1", "titel": "Kinderhits", "interpret": "Band"}, handle)
        with open(os.path.join(alb_dir, "01 - Lied.mp3"), "wb") as handle:
            handle.write(b"ID3")

        cm = ConfigManager(config_path=cfg_path)
        if config_overrides:
            cm.update(config_overrides)

        scanner = LibraryScanner(music_dir=music_dir)
        scanner.scan()

        engine = MagicMock(spec=AudioEngine)
        engine.max_hardware_limit = cm.get_config().volume.max_hardware_limit
        engine.virtual_volume = float(cm.get_config().volume.startup_volume)
        engine.get_property.return_value = 0

        dm = DisplayManager(config_manager=cm)
        alarm_mgr = AlarmManager(alarms_file=alarms_file, alarms_dir=alarms_dir)
        ann_mgr = AnnouncementManager(temp_dir=os.path.join(tmpdir, "ann_tmp"))
        sm = StateMachine(
            config_manager=cm,
            library_scanner=scanner,
            audio_engine=engine,
            display_manager=dm,
            alarm_manager=alarm_mgr,
            announcement_manager=ann_mgr,
        )
        return (sm, alarm_mgr, engine, mp3_path)

    def test_scheduled_alarm_fade_in_bedtime_bypass_snooze_and_dismiss(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            sm, alarm_mgr, engine, mp3_path = self._build_sm(
                tmpdir,
                create_mp3=True,
                config_overrides={
                    "volume": {"max_hardware_limit": 60, "startup_volume": 30},
                    "usage_limits": {
                        "enabled": True,
                        "morning_start": "07:00",
                        "evening_end": "20:00",
                        "weekend_morning_start": "08:00",
                        "weekend_evening_end": "21:00",
                    },
                },
            )
            alarm = alarm_mgr.create_alarm(
                {
                    "label": "Schultag",
                    "time": "06:45",
                    "weekdays": [0, 1, 2, 3, 4],
                    "sound": "sanfter_gong.mp3",
                    "target_volume": 65,
                    "fade_in_seconds": 30,
                    "snooze_minutes": 5,
                    "max_snooze_count": 2,
                    "auto_stop_minutes": 10,
                    "bypass_bedtime": True,
                }
            )

            # 06:45 is inside bedtime lock, yet bypass_bedtime=True still triggers alarm.
            t0 = datetime(2026, 11, 25, 6, 45, 0).timestamp()
            sm.display_manager.is_sleeping = True
            sm.update(now=t0)

            self.assertTrue(sm.is_alarm_active())
            self.assertFalse(sm.display_manager.is_sleeping)
            st = sm.get_alarm_status(now=t0)
            self.assertEqual(st["state"], "ringing")
            self.assertEqual(st["active_alarm_id"], alarm.id)
            self.assertFalse(st["using_chime_fallback"])

            engine.load_alarm_file.assert_called_with(os.path.realpath(mp3_path), loop=True)
            engine.set_virtual_volume.assert_any_call(5.0, 60)

            # Halfway through 30s fade-in -> 35% virtual volume.
            sm.update(now=t0 + 15.0)
            engine.set_virtual_volume.assert_any_call(35.0, 60)

            # End of 30s fade-in -> target 65%.
            sm.update(now=t0 + 30.0)
            engine.set_virtual_volume.assert_any_call(65.0, 60)

            # Snooze once -> silences audio and schedules +5 minutes.
            self.assertTrue(sm.snooze_alarm(now=t0 + 32.0))
            engine.clear_loop.assert_called()
            engine.stop.assert_called()
            self.assertEqual(sm.get_alarm_status(now=t0 + 32.0)["state"], "snoozed")
            self.assertEqual(sm.get_alarm_status(now=t0 + 32.0)["snooze_count"], 1)

            # Re-ring after 5 minutes.
            engine.load_alarm_file.reset_mock()
            sm.update(now=t0 + 32.0 + 300.0)
            self.assertEqual(sm.get_alarm_status(now=t0 + 332.0)["state"], "ringing")
            engine.load_alarm_file.assert_called_once()

            # Dismiss restores child volume (30%).
            self.assertTrue(sm.dismiss_alarm(now=t0 + 335.0))
            self.assertFalse(sm.is_alarm_active())
            self.assertEqual(sm.volume_val, 30.0)
            engine.set_virtual_volume.assert_any_call(30.0, 60)

    def test_chime_fallback_auto_stop_and_announcement_deferral(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            sm, alarm_mgr, engine, _ = self._build_sm(tmpdir, create_mp3=False)
            alarm = alarm_mgr.create_alarm(
                {
                    "label": "Früh",
                    "time": "07:00",
                    "weekdays": [2],
                    "sound": "nicht_vorhanden.mp3",
                    "fade_in_seconds": 0,
                    "auto_stop_minutes": 1,
                }
            )
            # Trigger announcement at 06:59:58.
            t_ann = datetime(2026, 11, 25, 6, 59, 58).timestamp()
            sm.trigger_announcement("Durchsage", audio_files=[], now=t_ann)
            self.assertTrue(sm.is_announcement_active())

            # At 07:00:00 alarm becomes due, deferred until announcement finishes.
            t_due = datetime(2026, 11, 25, 7, 0, 0).timestamp()
            sm.update(now=t_due)
            self.assertTrue(sm.is_announcement_active())
            self.assertFalse(sm.is_alarm_active())

            # Dismiss announcement -> pending alarm rings immediately with chime fallback.
            sm.dismiss_announcement(now=t_due + 1.0)
            self.assertTrue(sm.is_alarm_active())
            st = sm.get_alarm_status(now=t_due + 1.0)
            self.assertTrue(st["using_chime_fallback"])
            self.assertEqual(st["active_alarm_id"], alarm.id)
            loaded_path = engine.load_alarm_file.call_args.args[0]
            self.assertTrue(loaded_path.endswith("chime.wav"))

            # Auto-stop after auto_stop_minutes (60s).
            sm.update(now=t_due + 62.0)
            self.assertFalse(sm.is_alarm_active())


class TestAlarmOverlayAPIAndManager(unittest.TestCase):
    """Tests for AlarmOverlay, /api/alarms REST routes, and JoniBox Manager integration."""

    def test_alarm_overlay_draw_and_touch_controls(self) -> None:
        fake_pg = _build_fake_pygame()
        with patch.dict(sys.modules, {"pygame": fake_pg}):
            for mod_name in ("jonibox.ui.widgets.alarm_overlay", "jonibox.ui.renderer"):
                if mod_name in sys.modules:
                    del sys.modules[mod_name]

            renderer_mod = importlib.import_module("jonibox.ui.renderer")
            overlay_mod = importlib.import_module("jonibox.ui.widgets.alarm_overlay")

            with tempfile.TemporaryDirectory() as tmpdir:
                cfg_mgr = ConfigManager(config_path=os.path.join(tmpdir, "config.json"))
                scanner = LibraryScanner(tmpdir)
                engine = MagicMock(spec=AudioEngine)
                engine.max_hardware_limit = 60
                engine.virtual_volume = 35.0
                alarm_mgr = AlarmManager(
                    alarms_file=os.path.join(tmpdir, "alarms.json"),
                    alarms_dir=os.path.join(tmpdir, "Alarms"),
                )
                created = alarm_mgr.create_alarm(
                    {
                        "label": "Schultag",
                        "time": "06:45",
                        "snooze_minutes": 7,
                        "max_snooze_count": 1,
                    }
                )
                sm = StateMachine(cfg_mgr, scanner, engine, alarm_manager=alarm_mgr)
                sm.trigger_alarm_test(created.id, now=datetime(2026, 11, 25, 6, 45).timestamp())

                renderer = renderer_mod.UIRenderer(sm, fullscreen=False)
                renderer._screen = MagicMock()
                mock_font = MagicMock()
                mock_font.render.return_value = MagicMock()
                renderer._fonts = {
                    "clock": mock_font,
                    "huge": mock_font,
                    "title": mock_font,
                    "med": mock_font,
                    "small": mock_font,
                }

                renderer._render_frame(ScreenMode.IDLE, now=datetime(2026, 11, 25, 6, 45).timestamp())
                rendered_texts = [c.args[0] for c in mock_font.render.call_args_list if c.args]
                self.assertIn("⏰ Schultag", rendered_texts)
                self.assertIn("06:45", rendered_texts)
                self.assertIn("☀️ Aufstehen / Aus", rendered_texts)
                self.assertIn("💤 Noch 7 Min", rendered_texts)

                # Tap snooze button.
                snooze_rect = overlay_mod.AlarmOverlay.SNOOZE_BUTTON_RECT
                fake_pg.event.get.return_value = [
                    types.SimpleNamespace(type=fake_pg.MOUSEBUTTONDOWN, pos=snooze_rect.center)
                ]
                renderer._process_events(ScreenMode.IDLE)
                self.assertEqual(sm.get_alarm_status()["state"], "snoozed")

                # When snoozed, full-width dismiss button stops alarm.
                dismiss_full = overlay_mod.AlarmOverlay.DISMISS_FULL_BUTTON_RECT
                fake_pg.event.get.return_value = [
                    types.SimpleNamespace(type=fake_pg.MOUSEBUTTONDOWN, pos=dismiss_full.center)
                ]
                renderer._process_events(ScreenMode.IDLE)
                self.assertFalse(sm.is_alarm_active())

    def test_alarm_rest_api_and_manager_views(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            alarms_dir = os.path.join(tmpdir, "Alarms")
            os.makedirs(alarms_dir, exist_ok=True)
            with open(os.path.join(alarms_dir, "guten_morgen.mp3"), "wb") as handle:
                handle.write(b"ID3")

            cm = ConfigManager(config_path=os.path.join(tmpdir, "config.json"))
            cm.update({"network": {"api_token": "secret"}})
            scanner = LibraryScanner(tmpdir)
            engine = MagicMock(spec=AudioEngine)
            engine.max_hardware_limit = 60
            engine.virtual_volume = 35.0
            alarm_mgr = AlarmManager(
                alarms_file=os.path.join(tmpdir, "alarms.json"),
                alarms_dir=alarms_dir,
            )
            sm = StateMachine(cm, scanner, engine, alarm_manager=alarm_mgr)
            app = create_app(cm, sm, scanner, alarm_manager=alarm_mgr)
            client = TestClient(app)

            self.assertEqual(client.get("/api/alarms").status_code, 401)
            headers = {"X-API-Token": "secret"}

            sounds_resp = client.get("/api/alarms/sounds", headers=headers)
            self.assertEqual(sounds_resp.status_code, 200)
            self.assertEqual(sounds_resp.json()["sounds"][0]["filename"], "guten_morgen.mp3")

            create_resp = client.post(
                "/api/alarms",
                headers=headers,
                json={
                    "label": "Schultag",
                    "time": "06:45",
                    "weekdays": [0, 1, 2, 3, 4],
                    "sound": "guten_morgen.mp3",
                    "target_volume": 60,
                },
            )
            self.assertEqual(create_resp.status_code, 200)
            alarm_id = create_resp.json()["alarm"]["id"]

            # Reject path traversal or non-mp3 sound.
            bad_sound = client.post(
                "/api/alarms",
                headers=headers,
                json={"label": "Bad", "time": "07:00", "sound": "../hack.mp3"},
            )
            self.assertEqual(bad_sound.status_code, 400)

            self.assertEqual(
                client.post(f"/api/alarms/{alarm_id}/test", headers=headers).status_code,
                200,
            )
            status_json = client.get("/api/status", headers=headers).json()
            self.assertEqual(status_json["alarm"]["state"], "ringing")

            # Verify Manager telemetry model & views.
            parsed_status = DeviceStatus.from_dict(status_json)
            self.assertEqual(parsed_status.alarm.state, "ringing")
            self.assertEqual(parsed_status.alarm.label, "Schultag")

            root = ctk.CTk()
            root.withdraw()
            self.addCleanup(lambda: _destroy_ctk_safely(root))

            dash = StatusDashboardView(root)
            dash.update_status(parsed_status)
            self.assertIn("Schultag", dash.alarm_status_label.cget("text"))
            self.assertEqual(str(dash.alarm_dismiss_button.cget("state")), "normal")

            alarms_view = AlarmsView(root)
            alarms_view.update_sounds(sounds_resp.json()["sounds"])
            alarms_view.update_alarms([create_resp.json()["alarm"]])
            payload = alarms_view.build_alarm_payload()
            self.assertEqual(payload["time"], "07:00")

            # Dismiss via API.
            self.assertEqual(client.post("/api/alarms/dismiss", headers=headers).status_code, 200)
            self.assertFalse(sm.is_alarm_active())

            # Transport alarm methods.
            transport = LocalNetworkTransport(host="192.168.178.50", port=8080, api_token="tok")
            mock_sess = MagicMock()
            ok_resp = MagicMock(status_code=200, ok=True)
            ok_resp.json.return_value = {"status": "ok", "alarms": [], "sounds": []}
            mock_sess.request.return_value = ok_resp
            transport._session = mock_sess
            transport.get_alarms()
            self.assertTrue(mock_sess.request.call_args.kwargs["url"].endswith("/api/alarms"))
            transport.get_alarm_sounds()
            self.assertTrue(mock_sess.request.call_args.kwargs["url"].endswith("/api/alarms/sounds"))
            transport.snooze_alarm()
            self.assertTrue(mock_sess.request.call_args.kwargs["url"].endswith("/api/alarms/snooze"))
            transport.dismiss_alarm()
            self.assertTrue(mock_sess.request.call_args.kwargs["url"].endswith("/api/alarms/dismiss"))
            transport.close()


if __name__ == "__main__":
    unittest.main()
