"""Unit tests for JoniBox Cloud credentials, pairing client, unpair CLI, and PairingScreen."""

import importlib
import json
import os
import sys
import tempfile
import time
import types
import unittest
from unittest.mock import MagicMock, patch

import httpx

from jonibox.audio_engine import AudioEngine
from jonibox.cloud.credentials import CredentialsStore, DeviceCredentials, get_hardware_id
from jonibox.cloud.pairing_client import PairingClient, PairingError, PairingState
from jonibox.cloud import unpair as unpair_mod
from jonibox.config_manager import ConfigManager
from jonibox.library_scanner import LibraryScanner
from jonibox.state_machine import ScreenMode, StateMachine
from tests.test_milestone2 import _build_fake_pygame


class TestCredentialsStore(unittest.TestCase):
    """Verify atomic persistence, loading, deletion, and unpair CLI."""

    def test_save_load_delete_and_corrupt_file_resilience(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            cred_path = os.path.join(tmpdir, "device_credentials.json")
            store = CredentialsStore(path=cred_path)

            self.assertFalse(store.has_credentials())
            self.assertIsNone(store.load())

            creds = DeviceCredentials(
                device_id="0195a901-0000-7000-8000-000000000001",
                device_token="jb_dev_secret123",
                server_url="https://jonibox.example.com",
            )
            self.assertTrue(store.save(creds))
            self.assertTrue(store.has_credentials())

            loaded = store.load()
            self.assertIsNotNone(loaded)
            assert loaded is not None
            self.assertEqual(loaded.device_id, creds.device_id)
            self.assertEqual(loaded.device_token, creds.device_token)
            self.assertEqual(loaded.server_url, "https://jonibox.example.com")

            # Corrupt file falls back cleanly to None
            with open(cred_path, "w", encoding="utf-8") as handle:
                handle.write("{corrupt")
            self.assertIsNone(store.load())

            self.assertTrue(store.delete())
            self.assertFalse(os.path.exists(cred_path))
            self.assertFalse(store.delete())

    def test_unpair_cli_removes_credentials(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            cred_path = os.path.join(tmpdir, "device_credentials.json")
            store = CredentialsStore(path=cred_path)
            store.save(
                DeviceCredentials(
                    device_id="dev-1",
                    device_token="jb_dev_abc",
                    server_url="https://jonibox.example.com",
                )
            )
            with patch.dict(os.environ, {"JONIBOX_CREDENTIALS_PATH": cred_path}):
                rc = unpair_mod.main()
            self.assertEqual(rc, 0)
            self.assertFalse(os.path.exists(cred_path))

    def test_hardware_id_env_override(self) -> None:
        with patch.dict(os.environ, {"JONIBOX_HARDWARE_ID": "rpi-test-999"}):
            self.assertEqual(get_hardware_id(), "rpi-test-999")


class TestPairingClient(unittest.TestCase):
    """Verify HTTP pairing init/poll contracts and German network error handling."""

    def test_init_and_poll_lifecycle(self) -> None:
        poll_count = {"n": 0}

        def handler(request: httpx.Request) -> httpx.Response:
            if request.url.path == "/api/device/pairing/init":
                body = json.loads(request.content.decode("utf-8"))
                self.assertEqual(body["hardware_id"], "rpi-1234")
                self.assertEqual(body["software_version"], "3.0.0")
                return httpx.Response(
                    200,
                    json={
                        "pairing_id": "pair-uuid-1",
                        "code": "482-917",
                        "poll_secret": "ps_secret123",
                        "expires_in_seconds": 600,
                        "verify_url": "https://jonibox.test/pair?code=482917",
                    },
                )
            if request.url.path == "/api/device/pairing/poll":
                poll_count["n"] += 1
                if poll_count["n"] == 1:
                    return httpx.Response(200, json={"status": "pending"})
                return httpx.Response(
                    200,
                    json={
                        "status": "approved",
                        "device_id": "dev-uuid-99",
                        "device_token": "jb_dev_live_token",
                    },
                )
            return httpx.Response(404)

        transport = httpx.MockTransport(handler)
        with httpx.Client(transport=transport) as http_client:
            client = PairingClient("https://jonibox.test/", http_client=http_client)
            session = client.init_pairing("rpi-1234", "3.0.0")
            self.assertEqual(session.pairing_id, "pair-uuid-1")
            self.assertEqual(session.code, "482-917")
            self.assertEqual(session.verify_url, "https://jonibox.test/pair?code=482917")

            p1 = client.poll_once(session.pairing_id, session.poll_secret)
            self.assertEqual(p1.status, "pending")

            p2 = client.poll_once(session.pairing_id, session.poll_secret)
            self.assertEqual(p2.status, "approved")
            self.assertEqual(p2.device_id, "dev-uuid-99")
            self.assertEqual(p2.device_token, "jb_dev_live_token")

    def test_connect_error_raises_german_pairing_error(self) -> None:
        def failing_handler(_request: httpx.Request) -> httpx.Response:
            raise httpx.ConnectError("Network unreachable")

        with httpx.Client(transport=httpx.MockTransport(failing_handler)) as http_client:
            client = PairingClient("https://jonibox.test", http_client=http_client)
            with self.assertRaises(PairingError) as ctx:
                client.init_pairing("rpi-1234")
            self.assertIn("WLAN", str(ctx.exception))


class TestPairingScreenAndStateMachine(unittest.TestCase):
    """Verify QR code generation, >=60x60 touch button, and StateMachine ScreenMode.PAIRING."""

    def test_pairing_screen_qr_generation_and_touch_refresh(self) -> None:
        fake_pg = _build_fake_pygame()
        fake_pg.image = types.SimpleNamespace(
            frombuffer=MagicMock(return_value=MagicMock(convert=MagicMock(return_value=MagicMock(get_rect=MagicMock(return_value=MagicMock())))))
        )

        with patch.dict(sys.modules, {"pygame": fake_pg}):
            for mod_name in ("jonibox.ui.screens.pairing_screen",):
                if mod_name in sys.modules:
                    del sys.modules[mod_name]

            pairing_mod = importlib.import_module("jonibox.ui.screens.pairing_screen")

            # Verify Pillow QR image dimensions and non-empty RGB output.
            qr_img = pairing_mod.build_qr_pil_image("https://jonibox.test/pair?code=482917", target_size=260)
            self.assertEqual(qr_img.size, (260, 260))
            self.assertEqual(qr_img.mode, "RGB")

            # Verify touch button adheres to >= 60x60 px hardware rule.
            btn = pairing_mod.PairingScreen.REFRESH_BUTTON_RECT
            self.assertGreaterEqual(btn.width, 60)
            self.assertGreaterEqual(btn.height, 60)

            callback = MagicMock()
            screen_view = pairing_mod.PairingScreen(on_request_new_code=callback)

            fake_surface = MagicMock()
            mock_font = MagicMock()
            mock_font.render.return_value = MagicMock()
            fonts = {
                "clock": mock_font,
                "hero": mock_font,
                "huge": mock_font,
                "title": mock_font,
                "med": mock_font,
                "small": mock_font,
            }

            state = PairingState(
                status="pending",
                code="482-917",
                verify_url="https://jonibox.test/pair?code=482917",
                expires_at_monotonic=time.monotonic() + 300.0,
            )
            screen_view.draw(fake_surface, fonts, state)
            rendered_texts = [c.args[0] for c in mock_font.render.call_args_list if c.args]
            self.assertIn("JoniBox koppeln", rendered_texts)
            self.assertIn("482-917", rendered_texts)
            self.assertIn("↻ Neuen Code", rendered_texts)

            tap_event = types.SimpleNamespace(type=fake_pg.MOUSEBUTTONDOWN, button=1, pos=btn.center)
            self.assertTrue(screen_view.handle_event(tap_event))
            callback.assert_called_once()

    def test_state_machine_switches_into_and_out_of_pairing_mode(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            cm = ConfigManager(config_path=os.path.join(tmpdir, "config.json"))
            scanner = LibraryScanner(tmpdir)
            engine = MagicMock(spec=AudioEngine)
            engine.max_hardware_limit = 60
            engine.virtual_volume = 35.0
            sm = StateMachine(cm, scanner, engine)

            self.assertEqual(sm.get_screen_mode(), ScreenMode.IDLE)
            sm.is_playing = True

            sm.set_pairing_state(PairingState(status="pending", code="123-456"))
            self.assertEqual(sm.get_screen_mode(), ScreenMode.PAIRING)
            self.assertFalse(sm.is_playing)
            engine.stop.assert_called_once()

            sm.set_pairing_state(None)
            self.assertEqual(sm.get_screen_mode(), ScreenMode.IDLE)


if __name__ == "__main__":
    unittest.main()
