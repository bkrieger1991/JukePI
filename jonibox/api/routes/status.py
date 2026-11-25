"""Status, playback telemetry, WiFi health, and unknown-tag API routes."""

import os
import shutil
import socket
import subprocess
import threading
import time
from typing import Any, Optional

from fastapi import APIRouter

from jonibox.config_manager import ConfigManager
from jonibox.library_scanner import LibraryScanner
from jonibox.state_machine import StateMachine

_APP_START_MONOTONIC = time.monotonic()
_WIFI_CACHE_TTL_SECONDS = 5.0
_wifi_cache_lock = threading.Lock()
_wifi_cache_timestamp: float = 0.0
_wifi_cache_data: Optional[dict[str, Any]] = None


def _resolve_ip_address() -> str:
    """Resolve the primary local LAN IPv4 address without blocking DNS lookups."""
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    try:
        sock.settimeout(0.2)
        sock.connect(("10.255.255.255", 1))
        ip = sock.getsockname()[0]
        return str(ip) if ip else "127.0.0.1"
    except OSError:
        return "127.0.0.1"
    finally:
        sock.close()


def _read_linux_wireless_signal() -> tuple[Optional[int], Optional[int]]:
    """Parse /proc/net/wireless on Linux for signal dBm and derived percentage."""
    wireless_path = "/proc/net/wireless"
    if os.name != "posix" or not os.path.exists(wireless_path):
        return (None, None)

    try:
        with open(wireless_path, "r", encoding="utf-8", errors="replace") as handle:
            lines = handle.readlines()
    except OSError:
        return (None, None)

    for line in lines[2:]:
        if ":" not in line:
            continue
        _, metrics = line.split(":", 1)
        fields = metrics.split()
        if len(fields) < 3:
            continue
        try:
            signal_dbm = int(round(float(fields[2])))
        except ValueError:
            continue
        signal_percent = min(100, max(0, 2 * (signal_dbm + 100)))
        return (signal_dbm, signal_percent)

    return (None, None)


def _read_linux_ssid() -> Optional[str]:
    """Query the active WiFi SSID using iwgetid on Linux if installed."""
    if os.name != "posix" or not shutil.which("iwgetid"):
        return None
    try:
        result = subprocess.run(
            ["iwgetid", "-r"],
            capture_output=True,
            text=True,
            timeout=0.5,
            check=False,
        )
    except (OSError, subprocess.SubprocessError):
        return None

    if result.returncode != 0:
        return None
    ssid = result.stdout.strip()
    return ssid if ssid else None


def get_wifi_status(use_cache: bool = True) -> dict[str, Any]:
    """Return cached local network and WiFi signal information."""
    global _wifi_cache_timestamp, _wifi_cache_data

    now = time.monotonic()
    with _wifi_cache_lock:
        if (
            use_cache
            and _wifi_cache_data is not None
            and (now - _wifi_cache_timestamp) < _WIFI_CACHE_TTL_SECONDS
        ):
            return dict(_wifi_cache_data)

    hostname = socket.gethostname()
    ip_address = _resolve_ip_address()
    signal_dbm, signal_percent = _read_linux_wireless_signal()
    ssid = _read_linux_ssid()
    connected = bool(ssid) or (signal_dbm is not None) or (
        ip_address not in ("", "127.0.0.1", "0.0.0.0")
    )

    payload: dict[str, Any] = {
        "connected": connected,
        "ssid": ssid,
        "signal_dbm": signal_dbm,
        "signal_percent": signal_percent,
        "ip_address": ip_address,
        "hostname": hostname,
    }

    with _wifi_cache_lock:
        _wifi_cache_timestamp = now
        _wifi_cache_data = dict(payload)

    return payload


def _get_system_uptime_seconds() -> int:
    """Return OS uptime on Linux when readable, falling back to app uptime."""
    proc_uptime = "/proc/uptime"
    if os.name == "posix" and os.path.exists(proc_uptime):
        try:
            with open(proc_uptime, "r", encoding="utf-8") as handle:
                first_token = handle.read().strip().split()[0]
                return max(0, int(float(first_token)))
        except (OSError, IndexError, ValueError):
            pass
    return max(0, int(time.monotonic() - _APP_START_MONOTONIC))


def create_status_router(
    state_machine: StateMachine,
    config_manager: ConfigManager,
    library_scanner: LibraryScanner,
) -> APIRouter:
    """Create the FastAPI router exposing /api/status endpoints."""
    router = APIRouter(prefix="/api/status", tags=["status"])

    @router.get("")
    def get_status() -> dict[str, Any]:
        snapshot = state_machine.get_status_snapshot()
        config = config_manager.get_config()
        album_count = len(library_scanner.get_library_entries())
        wifi = get_wifi_status()

        return {
            "status": "ok",
            "device_name": config.device_name,
            **snapshot,
            "playback": {
                "track_title": snapshot["track_title"],
                "track_artist": snapshot["track_artist"],
                "track_album": snapshot["track_album"],
                "time_pos": snapshot["time_pos"],
                "duration": snapshot["duration"],
                "track_index": snapshot["track_index"],
                "media_type": snapshot["media_type"],
                "is_live": snapshot["is_live"],
                "radio_state": snapshot["radio_state"],
                "station_name": snapshot["station_name"],
                "station_index": snapshot["station_index"],
                "station_count": snapshot["station_count"],
            },
            "volume": {
                "virtual_volume": snapshot["virtual_volume"],
                "real_volume": snapshot["real_volume"],
                "max_hardware_limit": snapshot["max_hardware_limit"],
            },
            "wifi": wifi,
            "system": {
                "uptime_seconds": _get_system_uptime_seconds(),
                "platform": os.name,
                "library_album_count": album_count,
            },
            "announcement": snapshot.get(
                "announcement",
                {"active": False, "text": "", "icon": "", "phase": None},
            ),
            "alarm": snapshot.get(
                "alarm",
                {
                    "state": "idle",
                    "active_alarm_id": None,
                    "label": "",
                    "time": "",
                    "sound": "",
                    "snooze_count": 0,
                    "max_snooze_count": 0,
                    "snooze_minutes": 0,
                    "snooze_until": None,
                    "using_chime_fallback": False,
                    "next_alarm": None,
                },
            ),
        }

    @router.get("/last-unknown-tag")
    def get_last_unknown_tag() -> dict[str, Any]:
        snapshot = state_machine.get_status_snapshot()
        last_tag = snapshot["last_unknown_tag"]
        return {
            "tag_id": last_tag,
            "last_unknown_tag": last_tag,
            "has_unknown_tag": last_tag is not None,
        }

    return router
