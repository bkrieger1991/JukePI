"""Unit tests for CloudClient WSS connection, envelope protocol, backoff, and 4001 revoke handling."""

import asyncio
import os
import random
import tempfile
import time
import unittest
from unittest.mock import MagicMock

from websockets.exceptions import ConnectionClosed, InvalidStatus
from websockets.frames import Close
from websockets.http11 import Response

from jonibox.audio_engine import AudioEngine
from jonibox.cloud.cloud_client import (
    CloudClient,
    build_websocket_url,
    compute_backoff_seconds,
)
from jonibox.cloud.credentials import CredentialsStore, DeviceCredentials
from jonibox.cloud.pairing_client import PairingPollResponse, PairingSessionInfo, PairingState
from jonibox.cloud.protocol import (
    ACTION_DEVICE_HELLO,
    ACTION_SET_VOLUME,
    CLOSE_CODE_DEVICE_REVOKED,
    TYPE_ACK,
    TYPE_COMMAND,
    TYPE_EVENT,
    CloudEnvelope,
)
from jonibox.config_manager import ConfigManager
from jonibox.library_scanner import LibraryScanner
from jonibox.state_machine import ScreenMode, StateMachine


class _FakeWebSocket:
    """In-memory async WebSocket stub for deterministic CloudClient tests."""

    def __init__(
        self,
        incoming_messages: list[str],
        close_code_after_drain: int = 1000,
    ) -> None:
        self.incoming_messages = list(incoming_messages)
        self.close_code_after_drain = close_code_after_drain
        self.sent_messages: list[str] = []
        self.close_code: int | None = None
        self.closed: bool = False

    async def __aenter__(self) -> "_FakeWebSocket":
        return self

    async def __aexit__(self, _exc_type: object, _exc: object, _tb: object) -> bool:
        return False

    async def send(self, message: str) -> None:
        self.sent_messages.append(message)

    async def close(self) -> None:
        self.closed = True

    def __aiter__(self) -> "_FakeWebSocket":
        return self

    async def __anext__(self) -> str:
        if self.incoming_messages:
            return self.incoming_messages.pop(0)
        if self.close_code_after_drain == CLOSE_CODE_DEVICE_REVOKED:
            self.close_code = CLOSE_CODE_DEVICE_REVOKED
            raise ConnectionClosed(Close(CLOSE_CODE_DEVICE_REVOKED, "Device revoked"), None)
        await asyncio.sleep(0.05)
        raise StopAsyncIteration


class TestProtocolAndHelpers(unittest.TestCase):
    """Verify envelope JSON contract, WS URL builder, and exponential backoff schedule."""

    def test_envelope_roundtrip_uses_snake_case(self) -> None:
        event = CloudEnvelope.make_event(ACTION_DEVICE_HELLO, {"software_version": "3.0.0"})
        raw = event.to_json()
        parsed = CloudEnvelope.from_json(raw)
        self.assertEqual(parsed.v, 1)
        self.assertEqual(parsed.type, TYPE_EVENT)
        self.assertEqual(parsed.action, ACTION_DEVICE_HELLO)
        self.assertEqual(parsed.payload["software_version"], "3.0.0")
        self.assertIn('"reply_to":null', raw)

        ack = CloudEnvelope.make_ack(event.id, ACTION_DEVICE_HELLO, ok=True)
        self.assertEqual(ack.type, TYPE_ACK)
        self.assertEqual(ack.reply_to, event.id)
        self.assertTrue(ack.ok)

    def test_build_websocket_url(self) -> None:
        self.assertEqual(
            build_websocket_url("https://jonibox.example.com"),
            "wss://jonibox.example.com/ws/device",
        )
        self.assertEqual(
            build_websocket_url("http://localhost:8080/"),
            "ws://localhost:8080/ws/device",
        )

    def test_backoff_schedule_and_cap(self) -> None:
        rng = random.Random(42)
        d0 = compute_backoff_seconds(0, rng)
        d1 = compute_backoff_seconds(1, rng)
        d5 = compute_backoff_seconds(5, rng)
        d20 = compute_backoff_seconds(20, rng)
        self.assertGreaterEqual(d0, 1.0)
        self.assertLessEqual(d0, 1.2)
        self.assertGreaterEqual(d1, 2.0)
        self.assertLessEqual(d1, 2.4)
        self.assertGreaterEqual(d5, 60.0)
        self.assertLessEqual(d5, 72.0)
        self.assertLessEqual(d20, 72.0)


class TestCloudClientLifecycle(unittest.TestCase):
    """Verify pairing -> WSS connect -> command dispatch -> 4001/401 revoke -> PairingScreen."""

    def _wait_until(self, predicate, timeout: float = 4.0) -> bool:
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            if predicate():
                return True
            time.sleep(0.02)
        return False

    def test_unpaired_device_pairs_connects_sends_hello_and_handles_command(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            cm = ConfigManager(config_path=os.path.join(tmpdir, "config.json"))
            cm.update({"cloud": {"server_url": "https://jonibox.test"}})
            scanner = LibraryScanner(tmpdir)
            engine = MagicMock(spec=AudioEngine)
            engine.max_hardware_limit = 60
            engine.virtual_volume = 35.0
            sm = StateMachine(cm, scanner, engine)
            cred_store = CredentialsStore(path=os.path.join(tmpdir, "device_credentials.json"))

            fake_pairing = MagicMock()
            fake_pairing.init_pairing.return_value = PairingSessionInfo(
                pairing_id="pair-1",
                code="111-222",
                poll_secret="ps_123",
                expires_in_seconds=600,
                verify_url="https://jonibox.test/pair?code=111222",
                created_at_monotonic=time.monotonic(),
            )
            fake_pairing.poll_once.side_effect = [
                PairingPollResponse(status="pending"),
                PairingPollResponse(
                    status="approved",
                    device_id="dev-42",
                    device_token="jb_dev_token42",
                ),
            ]

            inbound_cmd = CloudEnvelope(
                id="cmd-99",
                type=TYPE_COMMAND,
                action=ACTION_SET_VOLUME,
                payload={"virtual_volume": 50},
            ).to_json()

            captured_headers: dict[str, str] = {}
            fake_ws = _FakeWebSocket([inbound_cmd])

            def fake_ws_connect(url: str, **kwargs):
                captured_headers.update(kwargs.get("additional_headers") or {})
                return fake_ws

            handled_commands: list[str] = []

            def cmd_handler(env: CloudEnvelope) -> CloudEnvelope:
                handled_commands.append(env.action)
                return CloudEnvelope.make_ack(env.id, env.action, ok=True)

            client = CloudClient(
                config_manager=cm,
                credentials_store=cred_store,
                state_machine=sm,
                command_handler=cmd_handler,
                pairing_client_factory=lambda _url: fake_pairing,
                ws_connect=fake_ws_connect,
                pairing_poll_interval=0.05,
                pairing_retry_interval=0.05,
            )

            try:
                client.start()
                ok = self._wait_until(lambda: len(fake_ws.sent_messages) >= 2, timeout=4.0)
                self.assertTrue(ok, f"Expected HELLO + ACK messages, got: {fake_ws.sent_messages}")
            finally:
                client.stop()

            # Credentials were persisted and Bearer header was sent.
            saved = cred_store.load()
            self.assertIsNotNone(saved)
            assert saved is not None
            self.assertEqual(saved.device_id, "dev-42")
            self.assertEqual(captured_headers.get("Authorization"), "Bearer jb_dev_token42")

            # StateMachine exited pairing mode after approval.
            self.assertEqual(sm.get_screen_mode(), ScreenMode.IDLE)

            # Verify DEVICE_HELLO and command ACK envelopes.
            envelopes = [CloudEnvelope.from_json(m) for m in fake_ws.sent_messages]
            self.assertEqual(envelopes[0].action, ACTION_DEVICE_HELLO)
            self.assertEqual(envelopes[1].type, TYPE_ACK)
            self.assertEqual(envelopes[1].reply_to, "cmd-99")
            self.assertTrue(envelopes[1].ok)
            self.assertEqual(handled_commands, [ACTION_SET_VOLUME])

    def test_close_code_4001_deletes_credentials_and_returns_to_pairing_screen(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            cm = ConfigManager(config_path=os.path.join(tmpdir, "config.json"))
            cm.update({"cloud": {"server_url": "https://jonibox.test"}})
            scanner = LibraryScanner(tmpdir)
            engine = MagicMock(spec=AudioEngine)
            engine.max_hardware_limit = 60
            engine.virtual_volume = 35.0
            sm = StateMachine(cm, scanner, engine)
            cred_store = CredentialsStore(path=os.path.join(tmpdir, "device_credentials.json"))
            cred_store.save(
                DeviceCredentials(
                    device_id="dev-revoked",
                    device_token="jb_dev_old",
                    server_url="https://jonibox.test",
                )
            )

            fake_pairing = MagicMock()
            fake_pairing.init_pairing.return_value = PairingSessionInfo(
                pairing_id="pair-new",
                code="999-888",
                poll_secret="ps_new",
                expires_in_seconds=600,
                verify_url="https://jonibox.test/pair?code=999888",
                created_at_monotonic=time.monotonic(),
            )
            fake_pairing.poll_once.return_value = PairingPollResponse(status="pending")

            revoking_ws = _FakeWebSocket([], close_code_after_drain=CLOSE_CODE_DEVICE_REVOKED)

            client = CloudClient(
                config_manager=cm,
                credentials_store=cred_store,
                state_machine=sm,
                pairing_client_factory=lambda _url: fake_pairing,
                ws_connect=lambda _url, **_kw: revoking_ws,
                pairing_poll_interval=0.1,
                pairing_retry_interval=0.1,
            )

            try:
                client.start()
                reentered_pairing = self._wait_until(
                    lambda: (
                        not cred_store.has_credentials()
                        and sm.get_screen_mode() == ScreenMode.PAIRING
                        and sm.get_pairing_state() is not None
                        and sm.get_pairing_state().code == "999-888"
                    ),
                    timeout=4.0,
                )
                self.assertTrue(reentered_pairing, "Device did not delete credentials and enter PairingScreen after 4001")
            finally:
                client.stop()

    def test_handshake_http_401_deletes_credentials_and_enters_pairing(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            cm = ConfigManager(config_path=os.path.join(tmpdir, "config.json"))
            cm.update({"cloud": {"server_url": "https://jonibox.test"}})
            scanner = LibraryScanner(tmpdir)
            engine = MagicMock(spec=AudioEngine)
            engine.max_hardware_limit = 60
            engine.virtual_volume = 35.0
            sm = StateMachine(cm, scanner, engine)
            cred_store = CredentialsStore(path=os.path.join(tmpdir, "device_credentials.json"))
            cred_store.save(
                DeviceCredentials(
                    device_id="dev-401",
                    device_token="jb_dev_invalid",
                    server_url="https://jonibox.test",
                )
            )

            fake_pairing = MagicMock()
            fake_pairing.init_pairing.return_value = PairingSessionInfo(
                pairing_id="pair-401",
                code="777-666",
                poll_secret="ps_401",
                expires_in_seconds=600,
                verify_url="https://jonibox.test/pair?code=777666",
                created_at_monotonic=time.monotonic(),
            )
            fake_pairing.poll_once.return_value = PairingPollResponse(status="pending")

            class _Reject401Ctx:
                async def __aenter__(self):
                    raise InvalidStatus(Response(401, "Unauthorized", headers={}))

                async def __aexit__(self, *_args):
                    return False

            client = CloudClient(
                config_manager=cm,
                credentials_store=cred_store,
                state_machine=sm,
                pairing_client_factory=lambda _url: fake_pairing,
                ws_connect=lambda _url, **_kw: _Reject401Ctx(),
                pairing_poll_interval=0.1,
                pairing_retry_interval=0.1,
            )

            try:
                client.start()
                reentered = self._wait_until(
                    lambda: (
                        not cred_store.has_credentials()
                        and sm.get_screen_mode() == ScreenMode.PAIRING
                    ),
                    timeout=4.0,
                )
                self.assertTrue(reentered)
            finally:
                client.stop()


if __name__ == "__main__":
    unittest.main()
