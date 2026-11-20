"""Unit and integration tests for JoniBox Milestone 4 (Windows Companion App)."""

import gc
import json
import os
import tempfile
import time
import types
import unittest
from typing import Callable
from unittest.mock import MagicMock, patch

import customtkinter as ctk

from jonibox.api.server import APIServer
from jonibox.audio_engine import AudioEngine, PlaybackStatus
from jonibox.config_manager import ConfigManager, JoniBoxConfig
from jonibox.library_scanner import LibraryScanner
from jonibox.state_machine import StateMachine
from jonibox_manager.discovery import JoniBoxDiscovery
from jonibox_manager.main import parse_args
from jonibox_manager.models import ConnectionHealth, DeviceStatus, WifiTelemetry
from jonibox_manager.transport import (
    CloudRelayTransport,
    LocalNetworkTransport,
    normalize_host_port,
)
from jonibox_manager.ui.app import JoniBoxManagerApp
from jonibox_manager.ui.theme import (
    calculate_real_volume_preview,
    format_duration_mmss,
    format_idle_timeout_de,
    format_screen_mode_de,
    format_uptime_de,
    format_wifi_summary_de,
)
from jonibox_manager.ui.views.settings_view import SettingsView
from jonibox_manager.ui.views.status_dashboard import StatusDashboardView
from jonibox_manager.ui.widgets.scrollable_panel import ScrollablePanel
from jonibox_manager.ui.widgets.time_picker import TimePicker


def _wait_until(predicate: Callable[[], bool], timeout: float = 1.0) -> bool:
    """Poll predicate briefly for ASGI BackgroundTasks executing after HTTP 200."""
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if predicate():
            return True
        time.sleep(0.01)
    return bool(predicate())


def _create_album_dir(
    root_dir: str,
    folder_name: str,
    tag_id: str,
    titel: str,
    interpret: str,
) -> str:
    """Create a temporary album folder with manifest, audio file, and cover."""
    album_dir = os.path.join(root_dir, folder_name)
    os.makedirs(album_dir, exist_ok=True)
    with open(os.path.join(album_dir, "album.json"), "w", encoding="utf-8") as handle:
        json.dump({"tag_id": tag_id, "titel": titel, "interpret": interpret}, handle)
    with open(os.path.join(album_dir, "01 - Intro.mp3"), "wb") as handle:
        handle.write(b"ID3DATA")
    with open(os.path.join(album_dir, "cover.jpg"), "wb") as handle:
        handle.write(b"JPGDATA")
    return album_dir


class _LiveBackendHarness:
    """Starts a real JoniBox FastAPI/Uvicorn APIServer on 127.0.0.1:0 for tests."""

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
            time_pos=65.0,
            duration=240.0,
            playlist_pos=0,
            media_title="Kapitel 1 - Die Ankunft",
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
        self.server = APIServer(
            config_manager=self.config_manager,
            state_machine=self.state_machine,
            library_scanner=self.library_scanner,
            host="127.0.0.1",
            port=0,
            on_restart_player=self.restart_mock,
            system_command_runner=lambda cmd: (self.system_commands.append(cmd), True)[1],
        )
        started = self.server.start(startup_timeout=3.0)
        if not started:
            raise RuntimeError("Failed to start live APIServer for test harness.")
        self.port = self.server.bound_port

    def stop(self) -> None:
        self.server.stop(timeout=3.0)


class TestModelsAndThemeHelpers(unittest.TestCase):
    """Tests for telemetry model parsing and German UI formatting utilities."""

    def test_device_status_from_dict_and_connection_health(self) -> None:
        health = ConnectionHealth(connected=True, host="192.168.178.50", port=8080)
        self.assertEqual(health.base_url, "http://192.168.178.50:8080")

        status = DeviceStatus.from_dict(
            {
                "status": "ok",
                "device_name": "JoniBox Kinderzimmer",
                "screen_mode": "playing",
                "is_playing": True,
                "tag_present": True,
                "current_tag": "TAG_001",
                "last_unknown_tag": "04A23B5C",
                "playback": {
                    "track_title": "Kapitel 1",
                    "track_artist": "Autor",
                    "track_album": "Hörspiel",
                    "time_pos": 75.5,
                    "duration": 300.0,
                    "track_index": 2,
                },
                "volume": {
                    "virtual_volume": 50,
                    "real_volume": 30.0,
                    "max_hardware_limit": 60,
                },
                "wifi": {
                    "connected": True,
                    "ssid": "FamilienWLAN",
                    "signal_dbm": -52,
                    "signal_percent": 96,
                    "ip_address": "192.168.178.50",
                    "hostname": "jonibox",
                },
                "system": {
                    "uptime_seconds": 4500,
                    "platform": "posix",
                    "library_album_count": 12,
                },
            }
        )
        self.assertEqual(status.device_name, "JoniBox Kinderzimmer")
        self.assertEqual(status.playback.track_title, "Kapitel 1")
        self.assertEqual(status.volume.virtual_volume, 50)
        self.assertEqual(status.wifi.ssid, "FamilienWLAN")
        self.assertEqual(status.system.library_album_count, 12)

    def test_german_theme_formatting_and_volume_preview(self) -> None:
        self.assertIn("Wiedergabe aktiv", format_screen_mode_de("playing", is_playing=True))
        self.assertIn("pausiert", format_screen_mode_de("playing", is_playing=False))
        self.assertIn("Wartezeit", format_screen_mode_de("tag_removed_grace"))
        self.assertIn("Display aus", format_screen_mode_de("idle", is_sleeping=True))
        self.assertIn("Schlafenszeit", format_screen_mode_de("bedtime"))
        self.assertIn("Unbekannte Kachel", format_screen_mode_de("unknown_tag"))
        self.assertIn("Fehler", format_screen_mode_de("error"))

        self.assertEqual(format_duration_mmss(65), "01:05")
        self.assertEqual(format_duration_mmss(3665), "01:01:05")
        self.assertEqual(format_uptime_de(45), "45 Sek.")
        self.assertEqual(format_uptime_de(7500), "2 Std. 5 Min.")
        self.assertEqual(format_idle_timeout_de(300), "5 Min. (300 Sek.)")
        self.assertEqual(calculate_real_volume_preview(50, 60), 30.0)

        wifi_text = format_wifi_summary_de(
            WifiTelemetry(
                connected=True,
                ssid="FamilienWLAN",
                signal_dbm=-52,
                signal_percent=96,
                ip_address="192.168.178.50",
            )
        )
        self.assertIn("FamilienWLAN", wifi_text)
        self.assertIn("96%", wifi_text)
        self.assertIn("192.168.178.50", wifi_text)


class TestJoniBoxDiscovery(unittest.TestCase):
    """Tests for host normalization, mDNS resolution, Zeroconf browse, and probing."""

    def setUp(self) -> None:
        self.tmpdir = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmpdir.cleanup)
        self.backend = _LiveBackendHarness(self.tmpdir.name)
        self.addCleanup(self.backend.stop)

    def test_normalize_host_port_and_cli_args(self) -> None:
        self.assertEqual(normalize_host_port("http://jonibox.local:8080/"), ("jonibox.local", 8080))
        self.assertEqual(normalize_host_port("192.168.178.50:9000", 8080), ("192.168.178.50", 9000))
        self.assertEqual(normalize_host_port("", 8080), ("jonibox.local", 8080))

        args = parse_args(["--host", "192.168.178.50", "--port", "8085", "--token", "abc", "--no-auto-connect"])
        self.assertEqual(args.host, "192.168.178.50")
        self.assertEqual(args.port, 8085)
        self.assertEqual(args.token, "abc")
        self.assertTrue(args.no_auto_connect)

    def test_discovery_finds_live_server_via_zeroconf_and_mdns_probe(self) -> None:
        discovery = JoniBoxDiscovery(
            default_hosts=("nonexistent-jonibox.invalid",),
            default_port=self.backend.port,
        )

        # When Zeroconf returns the live test server's address/port, discovery connects
        with patch.object(
            discovery,
            "discover_zeroconf_hosts",
            return_value=[("127.0.0.1", self.backend.port)],
        ):
            health = discovery.discover_jonibox(
                port=self.backend.port,
                timeout=1.0,
                use_zeroconf=True,
            )

        self.assertTrue(health.connected)
        self.assertEqual(health.host, "127.0.0.1")
        self.assertEqual(health.port, self.backend.port)
        self.assertEqual(health.device_name, "JoniBox")
        self.assertIsNotNone(health.latency_ms)

        # Unreachable device returns clean German error
        with patch.object(discovery, "discover_zeroconf_hosts", return_value=[]):
            offline = discovery.discover_jonibox(port=self.backend.port, timeout=0.3, use_zeroconf=True)
        self.assertFalse(offline.connected)
        self.assertIn("Keine JoniBox", offline.error_message or "")

    def test_discovery_detects_auth_required_and_resolves_hostname(self) -> None:
        self.backend.config_manager.update({"network": {"api_token": "secret-xyz"}})
        discovery = JoniBoxDiscovery(default_hosts=("127.0.0.1",), default_port=self.backend.port)

        health_no_token = discovery.discover_jonibox(
            port=self.backend.port,
            api_token="",
            use_zeroconf=False,
        )
        self.assertFalse(health_no_token.connected)
        self.assertTrue(health_no_token.auth_required)

        health_with_token = discovery.discover_jonibox(
            port=self.backend.port,
            api_token="secret-xyz",
            use_zeroconf=False,
        )
        self.assertTrue(health_with_token.connected)

        with patch(
            "jonibox_manager.discovery.socket.getaddrinfo",
            return_value=[(2, 1, 6, "", ("192.168.178.50", 8080))],
        ):
            self.assertEqual(
                JoniBoxDiscovery.resolve_mdns_hostname("jonibox.local", 8080),
                "192.168.178.50",
            )


class TestTransportAgainstLiveAPIServer(unittest.TestCase):
    """Integration tests verifying LocalNetworkTransport and CloudRelayTransport."""

    def setUp(self) -> None:
        self.tmpdir = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmpdir.cleanup)
        self.backend = _LiveBackendHarness(self.tmpdir.name)
        self.addCleanup(self.backend.stop)
        self.transport = LocalNetworkTransport(
            host="127.0.0.1",
            port=self.backend.port,
            timeout=2.0,
        )
        self.addCleanup(self.transport.close)

    def test_settings_roundtrip_status_library_and_system_actions(self) -> None:
        health = self.transport.check_connection()
        self.assertTrue(health.connected)

        # Settings read & update -> verified in StateMachine and persisted config.json
        cfg = self.transport.get_config_object()
        self.assertEqual(cfg.volume.max_hardware_limit, 60)

        self.assertTrue(
            self.transport.update_settings(
                {
                    "volume": {"max_hardware_limit": 50, "current_virtual_volume": 80},
                    "usage_limits": {"enabled": True, "evening_end": "19:30"},
                }
            )
        )
        self.assertEqual(self.backend.state_machine.volume_val, 80.0)
        self.assertEqual(self.backend.state_machine.get_real_volume(), 40.0)
        reloaded = ConfigManager(config_path=self.backend.config_path).get_config()
        self.assertEqual(reloaded.volume.max_hardware_limit, 50)
        self.assertTrue(reloaded.usage_limits.enabled)
        self.assertEqual(reloaded.usage_limits.evening_end, "19:30")

        # Disable bedtime before placing tags at fixed test timestamp (1000.0)
        self.transport.update_settings({"usage_limits": {"enabled": False}})
        self.backend.state_machine.on_tag_placed("UNKNOWN_CAFE", now=1000.0)
        self.assertEqual(self.transport.get_last_unknown_tag(), "UNKNOWN_CAFE")

        # Valid tag starts playback cleanly
        self.backend.state_machine.on_tag_placed("TAG_001", now=1005.0)
        self.backend.state_machine.update(now=1006.0)
        status = self.transport.get_device_status()
        self.assertTrue(status.is_playing)
        self.assertEqual(status.playback.track_title, "Kapitel 1 - Die Ankunft")

        # Library list & rescan
        albums = self.transport.get_library()
        self.assertEqual(len(albums), 1)
        self.assertTrue(self.transport.rescan_library())

        # System maintenance actions (ASGI BackgroundTasks execute just after response)
        self.assertTrue(self.transport.restart_player())
        self.assertTrue(_wait_until(lambda: self.backend.restart_mock.call_count == 1))
        self.assertTrue(self.transport.reboot_device())
        self.assertTrue(
            _wait_until(lambda: ["sudo", "systemctl", "reboot"] in self.backend.system_commands)
        )
        self.assertTrue(self.transport.shutdown_device())
        self.assertTrue(
            _wait_until(lambda: ["sudo", "systemctl", "poweroff"] in self.backend.system_commands)
        )

    def test_upload_album_via_rest_zip_and_smb_share(self) -> None:
        source_root = os.path.join(self.tmpdir.name, "staging")
        album_folder = _create_album_dir(
            source_root,
            "Bibi_Hexerei",
            "OLD_TAG",
            "Bibi Blocksberg",
            "Kiddinx",
        )

        # 1. REST ZIP upload overrides tag_id cleanly
        self.assertTrue(self.transport.upload_album(album_folder, "NEW_ZIP_TAG"))
        albums = self.transport.get_library()
        tag_ids = {item["tag_id"] for item in albums}
        self.assertIn("NEW_ZIP_TAG", tag_ids)
        self.assertTrue(self.transport.delete_album("NEW_ZIP_TAG"))

        # 2. Direct SMB share deployment copies folder and triggers rescan
        smb_transport = LocalNetworkTransport(
            host="127.0.0.1",
            port=self.backend.port,
            smb_share_root=self.backend.music_dir,
        )
        self.addCleanup(smb_transport.close)
        self.assertTrue(smb_transport.upload_album(album_folder, "SMB_TAG_99"))
        self.assertTrue(
            os.path.exists(os.path.join(self.backend.music_dir, "Bibi_Hexerei", "album.json"))
        )
        smb_tags = {item["tag_id"] for item in smb_transport.get_library()}
        self.assertIn("SMB_TAG_99", smb_tags)

    def test_cloud_relay_transport_placeholder(self) -> None:
        relay = CloudRelayTransport(relay_url="wss://relay.example", device_id="box-1")
        with self.assertRaises(NotImplementedError):
            relay.get_status()
        with self.assertRaises(NotImplementedError):
            relay.update_settings({})
        with self.assertRaises(NotImplementedError):
            relay.upload_album(".", "TAG")


def _destroy_ctk_safely(window: ctk.CTk) -> None:
    """Cancel any pending CustomTkinter after-callbacks and finalize Tkinter vars."""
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


class TestCompanionGUI(unittest.TestCase):
    """Headless CustomTkinter UI tests for widgets, views, and JoniBoxManagerApp."""

    def test_time_picker_and_views_standalone(self) -> None:
        root = ctk.CTk()
        root.withdraw()
        self.addCleanup(lambda: _destroy_ctk_safely(root))

        picker = TimePicker(root, initial_time="08:15")
        self.assertEqual(picker.get_time(), "08:15")
        picker.set_time("19:37")
        self.assertEqual(picker.get_time(), "19:37")
        picker.set_enabled(False)
        self.assertEqual(picker.hour_menu.cget("state"), "disabled")
        picker.set_enabled(True)
        self.assertEqual(picker.minute_menu.cget("state"), "normal")

        settings_view = SettingsView(root)
        cfg = JoniBoxConfig.from_dict(
            {
                "volume": {"max_hardware_limit": 55, "startup_volume": 30, "current_virtual_volume": 45},
                "playback": {"grace_period_seconds": 12, "seek_step_seconds": 20},
                "display": {
                    "sleep_mode_enabled": False,
                    "idle_timeout_seconds": 600,
                    "day_mascot_start": "09:00",
                    "day_mascot_end": "18:00",
                },
                "usage_limits": {
                    "enabled": True,
                    "morning_start": "07:30",
                    "evening_end": "19:45",
                    "weekend_morning_start": "08:30",
                    "weekend_evening_end": "20:45",
                },
            }
        )
        settings_view.load_from_config(cfg)
        payload = settings_view.build_settings_payload()
        self.assertEqual(payload["volume"]["max_hardware_limit"], 55)
        self.assertEqual(payload["playback"]["seek_step_seconds"], 20)
        self.assertFalse(payload["display"]["sleep_mode_enabled"])
        self.assertEqual(payload["display"]["idle_timeout_seconds"], 600)
        self.assertEqual(payload["display"]["day_mascot_start"], "09:00")
        self.assertTrue(payload["usage_limits"]["enabled"])
        self.assertEqual(payload["usage_limits"]["evening_end"], "19:45")

        rescan_cb = MagicMock()
        dashboard = StatusDashboardView(root, on_rescan_library=rescan_cb)
        dashboard.update_status(
            DeviceStatus.from_dict(
                {
                    "screen_mode": "tag_removed_grace",
                    "is_playing": False,
                    "tag_present": False,
                    "current_tag": "TAG_001",
                    "last_unknown_tag": "04A23B5C",
                    "playback": {
                        "track_title": "Kapitel 2",
                        "track_artist": "Die drei ???",
                        "track_album": "Das Gespensterschloss",
                        "time_pos": 30.0,
                        "duration": 120.0,
                    },
                    "volume": {"virtual_volume": 50, "real_volume": 27.5, "max_hardware_limit": 55},
                    "wifi": {
                        "connected": True,
                        "ssid": "Heimnetz",
                        "signal_percent": 90,
                        "signal_dbm": -55,
                        "ip_address": "192.168.178.50",
                        "hostname": "jonibox",
                    },
                    "system": {"uptime_seconds": 620, "library_album_count": 3},
                }
            )
        )
        self.assertIn("Kachel entfernt", dashboard.mode_badge_label.cget("text"))
        self.assertIn("TAG_001 (entfernt)", dashboard.active_tag_label.cget("text"))
        self.assertIn("04A23B5C", dashboard.unknown_tag_label.cget("text"))
        dashboard.rescan_button.invoke()
        rescan_cb.assert_called_once()

    def test_app_end_to_end_with_live_api_server(self) -> None:
        tmpdir = tempfile.TemporaryDirectory()
        self.addCleanup(tmpdir.cleanup)
        backend = _LiveBackendHarness(tmpdir.name)
        self.addCleanup(backend.stop)
        self.backend = backend

        transport = LocalNetworkTransport(host="127.0.0.1", port=self.backend.port, timeout=2.0)
        self.addCleanup(transport.close)
        app = JoniBoxManagerApp(
            transport=transport,
            auto_connect=False,
            confirm_actions=False,
        )
        app.withdraw()
        self.addCleanup(lambda: _destroy_ctk_safely(app))

        # 1. Connect and load initial telemetry + settings
        health = app.connect_manual_now()
        self.assertTrue(health.connected)
        self.assertIn("Verbunden mit JoniBox", app.connection_bar.health_text_label.cget("text"))
        self.assertEqual(app.settings_view.build_settings_payload()["volume"]["max_hardware_limit"], 60)

        # 2. Adjust settings in the UI and save back to Pi config.json
        app.settings_view.max_limit_slider.set(45)
        app.settings_view.virtual_vol_slider.set(80)
        app.settings_view._on_volume_slider_changed()
        app.settings_view.usage_enabled_var.set(True)
        app.settings_view.weekday_start_picker.set_time("07:30")
        app.settings_view.weekday_end_picker.set_time("19:45")
        app.settings_view.idle_timeout_slider.set(600)
        app.settings_view._on_display_playback_slider_changed()

        self.assertTrue(app.save_settings_now())
        persisted = ConfigManager(config_path=self.backend.config_path).get_config()
        self.assertEqual(persisted.volume.max_hardware_limit, 45)
        self.assertEqual(persisted.volume.current_virtual_volume, 80)
        self.assertTrue(persisted.usage_limits.enabled)
        self.assertEqual(persisted.usage_limits.morning_start, "07:30")
        self.assertEqual(persisted.usage_limits.evening_end, "19:45")
        self.assertEqual(persisted.display.idle_timeout_seconds, 600)
        self.assertAlmostEqual(self.backend.state_machine.get_real_volume(), 36.0)

        # 3. Disable bedtime so playback starts, refresh live dashboard
        self.backend.config_manager.update({"usage_limits": {"enabled": False}})
        self.backend.state_machine.on_tag_placed("TAG_001", now=2000.0)
        self.backend.state_machine.update(now=2001.0)
        status = app.refresh_status_now()
        self.assertIsNotNone(status)
        self.assertIn("Wiedergabe aktiv", app.status_dashboard.mode_badge_label.cget("text"))
        self.assertEqual(app.status_dashboard.track_title_label.cget("text"), "Kapitel 1 - Die Ankunft")

        # 4. Trigger maintenance actions cleanly
        self.assertTrue(app.trigger_rescan_now())
        self.assertTrue(app.trigger_restart_player_now())
        self.assertTrue(_wait_until(lambda: self.backend.restart_mock.call_count == 1))
        self.assertTrue(app.trigger_reboot_now())
        self.assertTrue(
            _wait_until(lambda: ["sudo", "systemctl", "reboot"] in self.backend.system_commands)
        )

    def test_both_columns_scroll_with_mouse_wheel_when_focus_is_elsewhere(self) -> None:
        app = JoniBoxManagerApp(auto_connect=False, confirm_actions=False)
        self.addCleanup(lambda: _destroy_ctk_safely(app))

        self.assertIsInstance(app.settings_view, ScrollablePanel)
        self.assertIsInstance(app.status_dashboard, ScrollablePanel)
        self.assertIsInstance(app.statistics_view, ScrollablePanel)

        app.geometry("780x480")
        app.update()

        # Verify pointer-based wheel routing works even when keyboard focus is on host_entry
        app.connection_bar.host_entry.focus_set()
        app.update()

        def _assert_panel_scrolls(panel: ScrollablePanel, hover_widget: ctk.CTkBaseClass) -> None:
            self.assertTrue(panel._check_if_valid_scroll(hover_widget))
            panel.scroll_to_top()
            app.update()
            self.assertEqual(panel._parent_canvas.yview()[0], 0.0)

            target_x = hover_widget.winfo_rootx() + max(5, hover_widget.winfo_width() // 2)
            target_y = hover_widget.winfo_rooty() + max(5, hover_widget.winfo_height() // 2)

            wheel_down = types.SimpleNamespace(
                widget=app.connection_bar.host_entry,
                delta=-120,
                num=5,
                x_root=target_x,
                y_root=target_y,
            )
            panel._mouse_wheel_all(wheel_down)
            app.update()
            self.assertGreater(panel._parent_canvas.yview()[0], 0.0)

            wheel_up = types.SimpleNamespace(
                widget=app.connection_bar.host_entry,
                delta=120,
                num=4,
                x_root=target_x,
                y_root=target_y,
            )
            panel._mouse_wheel_all(wheel_up)
            app.update()
            self.assertEqual(panel._parent_canvas.yview()[0], 0.0)

        for panel, hover_widget in (
            (app.status_dashboard, app.status_dashboard.mode_badge_label),
            (app.statistics_view, app.statistics_view.total_listen_time_label),
        ):
            _assert_panel_scrolls(panel, hover_widget)

        app.switch_view("settings")
        app.update()
        _assert_panel_scrolls(app.settings_view, app.settings_view.max_limit_slider)


if __name__ == "__main__":
    unittest.main()
