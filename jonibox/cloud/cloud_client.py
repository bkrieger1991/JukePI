"""Persistent outbound WSS client with pairing flow, exponential backoff, and 4001 revoke handling."""

import asyncio
import logging
import os
import random
import shutil
import threading
import time
from typing import Any, Callable, Optional
from urllib.parse import urlparse

import websockets
from websockets.exceptions import ConnectionClosed, InvalidStatus

from jonibox.cloud.credentials import CredentialsStore, DeviceCredentials, get_hardware_id
from jonibox.cloud.pairing_client import PairingClient, PairingError, PairingState
from jonibox.cloud.protocol import (
    ACTION_DEVICE_HELLO,
    ACTION_HEARTBEAT,
    ACTION_STATUS_SNAPSHOT,
    CLOSE_CODE_DEVICE_REVOKED,
    TYPE_COMMAND,
    CloudEnvelope,
)
from jonibox.cloud.wifi_info import get_wifi_status
from jonibox.config_manager import ConfigManager, resolve_music_dir

logger = logging.getLogger(__name__)

SOFTWARE_VERSION: str = "3.0.0"
BACKOFF_SCHEDULE_SECONDS: tuple[float, ...] = (1.0, 2.0, 5.0, 10.0, 30.0, 60.0)


def build_websocket_url(server_url: str) -> str:
    """Convert an HTTP(S) cloud server URL into the corresponding WS(S) /ws/device URL."""
    cleaned = server_url.strip().rstrip("/")
    parsed = urlparse(cleaned)
    ws_scheme = "wss" if parsed.scheme.lower() == "https" else "ws"
    base_path = parsed.path.rstrip("/")
    return f"{ws_scheme}://{parsed.netloc}{base_path}/ws/device"


def compute_backoff_seconds(attempt: int, rng: Optional[random.Random] = None) -> float:
    """Return exponential backoff delay with 0-20% positive jitter, capped at 60s."""
    idx = max(0, min(attempt, len(BACKOFF_SCHEDULE_SECONDS) - 1))
    base = BACKOFF_SCHEDULE_SECONDS[idx]
    generator = rng or random
    jitter = base * 0.2 * generator.random()
    return round(base + jitter, 3)


def _get_disk_usage(path: str) -> tuple[int, int]:
    """Return (free_bytes, total_bytes) for the filesystem containing path."""
    try:
        usage = shutil.disk_usage(path)
        return int(usage.free), int(usage.total)
    except OSError:
        return 0, 0


class CloudClient:
    """Background daemon coordinating device pairing and the persistent WSS cloud link."""

    def __init__(
        self,
        config_manager: ConfigManager,
        credentials_store: Optional[CredentialsStore] = None,
        state_machine: Any = None,
        alarm_manager: Any = None,
        command_handler: Optional[Callable[[CloudEnvelope], Optional[CloudEnvelope]]] = None,
        sync_manager: Any = None,
        wifi_status_provider: Optional[Callable[[], dict[str, Any]]] = None,
        pairing_client_factory: Optional[Callable[[str], PairingClient]] = None,
        ws_connect: Any = None,
        hardware_id: Optional[str] = None,
        software_version: str = SOFTWARE_VERSION,
        pairing_poll_interval: float = 2.5,
        pairing_retry_interval: float = 5.0,
    ) -> None:
        self.config_manager: ConfigManager = config_manager
        self.credentials_store: CredentialsStore = credentials_store or CredentialsStore()
        self.state_machine: Any = state_machine
        self.alarm_manager: Any = alarm_manager
        self.command_handler = command_handler
        self.sync_manager: Any = sync_manager
        self._wifi_status_provider: Callable[[], dict[str, Any]] = (
            wifi_status_provider or get_wifi_status
        )
        self._pairing_client_factory = pairing_client_factory or (lambda url: PairingClient(url))
        self._ws_connect = ws_connect or websockets.connect
        self.hardware_id: str = hardware_id or get_hardware_id()
        self.software_version: str = software_version
        self.pairing_poll_interval: float = max(0.05, float(pairing_poll_interval))
        self.pairing_retry_interval: float = max(0.05, float(pairing_retry_interval))

        if self.state_machine is not None and hasattr(self.state_machine, "set_cloud_event_sink"):
            self.state_machine.set_cloud_event_sink(self.send_event)

        self._thread: Optional[threading.Thread] = None
        self._loop: Optional[asyncio.AbstractEventLoop] = None
        self._stop_event: Optional[asyncio.Event] = None
        self._new_code_event: Optional[asyncio.Event] = None
        self._send_queue: Optional[asyncio.Queue[CloudEnvelope]] = None

        self._running: bool = False
        self._connected: bool = False
        self._started_monotonic: float = time.monotonic()

    @property
    def is_connected(self) -> bool:
        """Return True while the outbound WebSocket connection is open."""
        return self._connected

    def start(self) -> bool:
        """Start the background asyncio thread managing pairing and cloud connectivity."""
        if self._running:
            return True

        self._running = True
        self._started_monotonic = time.monotonic()
        self._thread = threading.Thread(
            target=self._run_thread,
            name="JoniBoxCloudAgent",
            daemon=True,
        )
        self._thread.start()
        return True

    def stop(self, timeout: float = 5.0) -> None:
        """Stop the background cloud loop cleanly."""
        self._running = False
        loop = self._loop
        stop_event = self._stop_event
        if loop is not None and stop_event is not None and not loop.is_closed():
            try:
                loop.call_soon_threadsafe(stop_event.set)
            except RuntimeError:
                pass

        if self._thread is not None and self._thread.is_alive():
            self._thread.join(timeout=timeout)
        self._thread = None
        self._connected = False

    def request_new_pairing_code(self) -> None:
        """Signal the pairing loop to immediately request a fresh 6-digit pairing code."""
        loop = self._loop
        ev = self._new_code_event
        if loop is not None and ev is not None and not loop.is_closed():
            try:
                loop.call_soon_threadsafe(ev.set)
            except RuntimeError:
                pass

    def send_event(self, action: str, payload: Optional[dict[str, Any]] = None) -> bool:
        """Thread-safely enqueue an outbound EVENT envelope if connected."""
        loop = self._loop
        queue = self._send_queue
        if not self._connected or loop is None or queue is None or loop.is_closed():
            return False

        effective_payload = dict(payload or {})
        if action == ACTION_STATUS_SNAPSHOT and "wifi" not in effective_payload:
            try:
                effective_payload["wifi"] = self._wifi_status_provider()
            except Exception:
                pass

        envelope = CloudEnvelope.make_event(action, effective_payload)
        try:
            loop.call_soon_threadsafe(queue.put_nowait, envelope)
            return True
        except (RuntimeError, asyncio.QueueFull):
            return False

    def _update_pairing_ui(self, state: Optional[PairingState]) -> None:
        if self.state_machine is not None and hasattr(self.state_machine, "set_pairing_state"):
            self.state_machine.set_pairing_state(state)

    def _run_thread(self) -> None:
        loop = asyncio.new_event_loop()
        asyncio.set_event_loop(loop)
        self._loop = loop
        try:
            loop.run_until_complete(self._main_loop())
        except Exception as exc:
            logger.exception("Unhandled error in CloudClient loop: %s", exc)
        finally:
            try:
                pending = asyncio.all_tasks(loop)
                for task in pending:
                    task.cancel()
                if pending:
                    loop.run_until_complete(asyncio.gather(*pending, return_exceptions=True))
            finally:
                loop.close()
                self._loop = None
                self._stop_event = None
                self._new_code_event = None
                self._send_queue = None
                self._connected = False

    async def _main_loop(self) -> None:
        self._stop_event = asyncio.Event()
        self._new_code_event = asyncio.Event()
        self._send_queue = asyncio.Queue(maxsize=256)

        backoff_attempt = 0

        while self._running and not self._stop_event.is_set():
            credentials = self.credentials_store.load()
            if credentials is None:
                backoff_attempt = 0
                paired = await self._run_pairing_cycle()
                if not paired:
                    continue
                credentials = self.credentials_store.load()
                if credentials is None:
                    continue

            self._update_pairing_ui(None)
            outcome = await self._run_websocket_session(credentials)
            self._connected = False

            if outcome == "revoked":
                logger.warning("Device credentials revoked by cloud (4001/401). Returning to PairingScreen.")
                self.credentials_store.delete()
                backoff_attempt = 0
                continue

            if outcome == "stopped" or self._stop_event.is_set():
                break

            if outcome == "connected_then_dropped":
                backoff_attempt = 0

            delay = compute_backoff_seconds(backoff_attempt)
            backoff_attempt += 1
            logger.info("Reconnecting to JoniBox Cloud in %.1f seconds (attempt %d).", delay, backoff_attempt)
            await self._wait_or_stop(delay)

    async def _run_pairing_cycle(self) -> bool:
        """Initialize pairing, update UI with QR & code, and poll until approved or reset."""
        assert self._stop_event is not None
        assert self._new_code_event is not None

        self._new_code_event.clear()
        server_url = self.config_manager.get_config().cloud.server_url
        pairing_client = self._pairing_client_factory(server_url)

        self._update_pairing_ui(PairingState(status="initializing"))

        try:
            session = await asyncio.to_thread(
                pairing_client.init_pairing,
                self.hardware_id,
                self.software_version,
            )
        except PairingError as exc:
            logger.warning("Pairing init failed: %s", exc)
            self._update_pairing_ui(
                PairingState(status="error", error_message=str(exc))
            )
            await self._wait_or_new_code(self.pairing_retry_interval)
            return False

        expires_at = session.created_at_monotonic + float(session.expires_in_seconds)
        self._update_pairing_ui(
            PairingState(
                status="pending",
                code=session.code,
                verify_url=session.verify_url,
                expires_at_monotonic=expires_at,
            )
        )

        while self._running and not self._stop_event.is_set():
            if self._new_code_event.is_set():
                self._new_code_event.clear()
                return False

            if time.monotonic() >= expires_at:
                self._update_pairing_ui(
                    PairingState(
                        status="expired",
                        code=session.code,
                        verify_url=session.verify_url,
                        expires_at_monotonic=expires_at,
                        error_message="Code abgelaufen – tippe auf „Neuen Code“.",
                    )
                )
                await self._wait_for_new_code_indefinitely()
                return False

            try:
                poll_res = await asyncio.to_thread(
                    pairing_client.poll_once,
                    session.pairing_id,
                    session.poll_secret,
                )
            except PairingError as exc:
                logger.warning("Pairing poll network error: %s", exc)
                self._update_pairing_ui(
                    PairingState(
                        status="error",
                        code=session.code,
                        verify_url=session.verify_url,
                        expires_at_monotonic=expires_at,
                        error_message=str(exc),
                    )
                )
                await self._wait_or_new_code(self.pairing_retry_interval)
                continue

            if poll_res.status == "approved" and poll_res.device_id and poll_res.device_token:
                creds = DeviceCredentials(
                    device_id=poll_res.device_id,
                    device_token=poll_res.device_token,
                    server_url=server_url,
                )
                self.credentials_store.save(creds)
                self._update_pairing_ui(None)
                logger.info("Device paired successfully as device_id=%s.", creds.device_id)
                return True

            if poll_res.status == "expired":
                self._update_pairing_ui(
                    PairingState(
                        status="expired",
                        code=session.code,
                        verify_url=session.verify_url,
                        expires_at_monotonic=expires_at,
                        error_message="Code abgelaufen – tippe auf „Neuen Code“.",
                    )
                )
                await self._wait_for_new_code_indefinitely()
                return False

            # Still pending: keep showing QR + code and wait before next poll.
            self._update_pairing_ui(
                PairingState(
                    status="pending",
                    code=session.code,
                    verify_url=session.verify_url,
                    expires_at_monotonic=expires_at,
                )
            )
            await self._wait_or_new_code(self.pairing_poll_interval)

        return False

    async def _run_websocket_session(self, credentials: DeviceCredentials) -> str:
        """Connect to /ws/device and run send/receive/heartbeat tasks until closed."""
        assert self._stop_event is not None
        assert self._send_queue is not None

        server_url = credentials.server_url or self.config_manager.get_config().cloud.server_url
        ws_url = build_websocket_url(server_url)
        headers = {"Authorization": f"Bearer {credentials.device_token}"}

        was_connected = False
        try:
            async with self._ws_connect(
                ws_url,
                additional_headers=headers,
                ping_interval=20,
                ping_timeout=20,
                close_timeout=5,
            ) as ws:
                self._connected = True
                was_connected = True
                logger.info("Connected to JoniBox Cloud WebSocket at %s.", ws_url)

                # Send initial DEVICE_HELLO snapshot immediately upon connect.
                hello = CloudEnvelope.make_event(ACTION_DEVICE_HELLO, self._build_hello_payload())
                await ws.send(hello.to_json())

                if self.sync_manager is not None and hasattr(self.sync_manager, "trigger_sync"):
                    self.sync_manager.trigger_sync()

                recv_task = asyncio.create_task(self._recv_loop(ws))
                send_task = asyncio.create_task(self._send_loop(ws))
                hb_task = asyncio.create_task(self._heartbeat_loop(ws))
                stop_task = asyncio.create_task(self._stop_event.wait())

                done, pending = await asyncio.wait(
                    {recv_task, send_task, hb_task, stop_task},
                    return_when=asyncio.FIRST_COMPLETED,
                )

                for task in pending:
                    task.cancel()
                await asyncio.gather(*pending, return_exceptions=True)

                if stop_task in done:
                    await ws.close()
                    return "stopped"

                # Inspect completed tasks for ConnectionClosed(4001) or other exceptions.
                for task in done:
                    exc = task.exception()
                    if isinstance(exc, ConnectionClosed):
                        code = exc.rcvd.code if exc.rcvd is not None else getattr(exc, "code", None)
                        if code == CLOSE_CODE_DEVICE_REVOKED:
                            return "revoked"
                    elif exc is not None:
                        logger.warning("Cloud WebSocket task ended with error: %s", exc)

                if getattr(ws, "close_code", None) == CLOSE_CODE_DEVICE_REVOKED:
                    return "revoked"

                return "connected_then_dropped"

        except InvalidStatus as exc:
            status_code = getattr(getattr(exc, "response", None), "status_code", None)
            if status_code == 401:
                return "revoked"
            logger.warning("WebSocket handshake rejected with HTTP %s.", status_code)
            return "failed"
        except ConnectionClosed as exc:
            code = exc.rcvd.code if exc.rcvd is not None else getattr(exc, "code", None)
            if code == CLOSE_CODE_DEVICE_REVOKED:
                return "revoked"
            logger.info("Cloud WebSocket closed (code=%s).", code)
            return "connected_then_dropped" if was_connected else "failed"
        except Exception as exc:
            logger.warning("Cloud WebSocket connection error: %s", exc)
            return "connected_then_dropped" if was_connected else "failed"

    async def _recv_loop(self, ws: Any) -> None:
        async for raw in ws:
            if not isinstance(raw, str):
                continue
            try:
                envelope = CloudEnvelope.from_json(raw)
            except (ValueError, TypeError) as exc:
                logger.warning("Ignoring malformed cloud frame: %s", exc)
                continue

            if envelope.type == TYPE_COMMAND:
                await self._dispatch_command(ws, envelope)

    async def _dispatch_command(self, ws: Any, command: CloudEnvelope) -> None:
        if self.command_handler is not None:
            try:
                ack = await asyncio.to_thread(self.command_handler, command)
                if ack is None:
                    ack = CloudEnvelope.make_ack(command.id, command.action, ok=True)
            except Exception as exc:
                logger.exception("Command %s failed: %s", command.action, exc)
                ack = CloudEnvelope.make_ack(
                    command.id,
                    command.action,
                    ok=False,
                    error=str(exc),
                )
        else:
            ack = CloudEnvelope.make_ack(
                command.id,
                command.action,
                ok=False,
                error="Command handler not initialized.",
            )
        await ws.send(ack.to_json())

    async def _send_loop(self, ws: Any) -> None:
        assert self._send_queue is not None
        while True:
            envelope = await self._send_queue.get()
            await ws.send(envelope.to_json())

    async def _heartbeat_loop(self, ws: Any) -> None:
        while True:
            interval = max(5, int(self.config_manager.get_config().cloud.heartbeat_interval_seconds))
            await asyncio.sleep(interval)
            hb = CloudEnvelope.make_event(ACTION_HEARTBEAT, self._build_heartbeat_payload())
            await ws.send(hb.to_json())

    def _build_hello_payload(self) -> dict[str, Any]:
        free_bytes, total_bytes = _get_disk_usage(resolve_music_dir())
        cfg = self.config_manager.get_config()

        alarm_sounds: list[dict[str, Any]] = []
        if self.alarm_manager is not None:
            try:
                if hasattr(self.alarm_manager, "list_available_sounds"):
                    for sound in self.alarm_manager.list_available_sounds():
                        alarm_sounds.append(
                            {
                                "id": sound.filename,
                                "name": sound.label,
                                "filename": sound.filename,
                            }
                        )
                elif hasattr(self.alarm_manager, "list_sounds"):
                    alarm_sounds = list(self.alarm_manager.list_sounds())
            except Exception:
                alarm_sounds = []

        wifi_info: dict[str, Any] = {}
        try:
            wifi_info = self._wifi_status_provider()
        except Exception:
            wifi_info = {}

        status: dict[str, Any] = {}
        if self.state_machine is not None and hasattr(self.state_machine, "get_status_snapshot"):
            try:
                status = dict(self.state_machine.get_status_snapshot())
            except Exception:
                status = {}
        if wifi_info:
            status["wifi"] = wifi_info

        installed_albums: list[dict[str, Any]] = []
        scanner = getattr(self.state_machine, "library_scanner", None)
        if scanner is not None and hasattr(scanner, "get_library_entries"):
            try:
                for album in scanner.get_library_entries():
                    installed_albums.append(
                        {
                            "album_id": getattr(album, "album_id", ""),
                            "folder": os.path.basename(os.path.normpath(album.path)),
                            "meta_version": getattr(album, "meta_version", 1),
                            "content_version": getattr(album, "content_version", 1),
                        }
                    )
            except Exception:
                installed_albums = []

        return {
            "software_version": self.software_version,
            "disk_free_bytes": free_bytes,
            "disk_total_bytes": total_bytes,
            "config_version": cfg.version,
            "config": cfg.to_dict(),
            "alarms_version": 1,
            "alarm_sounds": alarm_sounds,
            "installed_albums": installed_albums,
            "status": status,
        }

    def _build_heartbeat_payload(self) -> dict[str, Any]:
        free_bytes, total_bytes = _get_disk_usage(resolve_music_dir())
        wifi_info: dict[str, Any] = {}
        try:
            wifi_info = self._wifi_status_provider()
        except Exception:
            wifi_info = {}
        return {
            "wifi": wifi_info,
            "uptime_seconds": int(max(0.0, time.monotonic() - self._started_monotonic)),
            "disk_free_bytes": free_bytes,
            "disk_total_bytes": total_bytes,
        }

    async def _wait_or_stop(self, seconds: float) -> None:
        assert self._stop_event is not None
        try:
            await asyncio.wait_for(self._stop_event.wait(), timeout=seconds)
        except asyncio.TimeoutError:
            pass

    async def _wait_or_new_code(self, seconds: float) -> None:
        assert self._stop_event is not None
        assert self._new_code_event is not None
        stop_task = asyncio.create_task(self._stop_event.wait())
        new_code_task = asyncio.create_task(self._new_code_event.wait())
        try:
            await asyncio.wait(
                {stop_task, new_code_task},
                timeout=seconds,
                return_when=asyncio.FIRST_COMPLETED,
            )
        finally:
            stop_task.cancel()
            new_code_task.cancel()
            await asyncio.gather(stop_task, new_code_task, return_exceptions=True)

    async def _wait_for_new_code_indefinitely(self) -> None:
        assert self._stop_event is not None
        assert self._new_code_event is not None
        stop_task = asyncio.create_task(self._stop_event.wait())
        new_code_task = asyncio.create_task(self._new_code_event.wait())
        try:
            await asyncio.wait(
                {stop_task, new_code_task},
                return_when=asyncio.FIRST_COMPLETED,
            )
            if self._new_code_event.is_set():
                self._new_code_event.clear()
        finally:
            stop_task.cancel()
            new_code_task.cancel()
            await asyncio.gather(stop_task, new_code_task, return_exceptions=True)
