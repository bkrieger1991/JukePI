"""Non-blocking WiFi and local IP telemetry helper for the Raspberry Pi device agent."""

import logging
import os
import re
import socket
import subprocess
import time
from typing import Any, Optional

logger = logging.getLogger(__name__)

_CACHE_TTL_SECONDS = 10.0
_cached_wifi: Optional[dict[str, Any]] = None
_cached_at: float = 0.0

_ESSID_RE = re.compile(r'ESSID:"([^"]*)"')
_SIGNAL_DBM_RE = re.compile(r"Signal level=\s*(-?\d+)\s*dBm", re.IGNORECASE)
_QUALITY_RE = re.compile(r"Link Quality=(\d+)\s*/\s*(\d+)", re.IGNORECASE)


def dbm_to_percent(signal_dbm: int) -> int:
    """Convert WiFi RSSI in dBm (typically -100 to -30) into a 0-100 percentage."""
    if signal_dbm <= -100:
        return 0
    if signal_dbm >= -50:
        return 100
    return int(round(2 * (signal_dbm + 100)))


def _detect_local_ip() -> str:
    """Determine the primary outbound IPv4 address without sending network traffic."""
    sock: Optional[socket.socket] = None
    try:
        sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        sock.settimeout(0.2)
        sock.connect(("8.8.8.8", 80))
        return str(sock.getsockname()[0])
    except OSError:
        try:
            hostname_ip = socket.gethostbyname(socket.gethostname())
            if hostname_ip and not hostname_ip.startswith("127."):
                return hostname_ip
        except OSError:
            pass
        return ""
    finally:
        if sock is not None:
            try:
                sock.close()
            except OSError:
                pass


def _run_short_command(cmd: list[str], timeout: float = 1.0) -> str:
    """Execute a short-lived local read-only command and return stdout or empty string."""
    try:
        completed = subprocess.run(
            cmd,
            capture_output=True,
            text=True,
            timeout=timeout,
            check=False,
        )
        if completed.returncode == 0:
            return completed.stdout.strip()
    except (OSError, subprocess.SubprocessError):
        pass
    return ""


def _read_linux_wifi_status() -> dict[str, Any]:
    """Read SSID and signal metrics on Linux (Raspberry Pi OS)."""
    ssid = ""
    signal_dbm: Optional[int] = None
    signal_percent: Optional[int] = None

    # 1. Try iwgetid -r (fast, standard on Raspberry Pi OS)
    ssid_out = _run_short_command(["iwgetid", "-r"])
    if ssid_out:
        ssid = ssid_out.splitlines()[0].strip()

    # 2. Try iwconfig wlan0 for signal level and fallback SSID
    iwconfig_out = _run_short_command(["iwconfig", "wlan0"])
    if iwconfig_out:
        if not ssid:
            essid_match = _ESSID_RE.search(iwconfig_out)
            if essid_match:
                ssid = essid_match.group(1).strip()
        dbm_match = _SIGNAL_DBM_RE.search(iwconfig_out)
        if dbm_match:
            signal_dbm = int(dbm_match.group(1))
            signal_percent = dbm_to_percent(signal_dbm)
        else:
            qual_match = _QUALITY_RE.search(iwconfig_out)
            if qual_match:
                num = int(qual_match.group(1))
                den = max(1, int(qual_match.group(2)))
                signal_percent = max(0, min(100, int(round((num / den) * 100))))

    # 3. Fallback to /proc/net/wireless for signal level
    if signal_dbm is None and os.path.isfile("/proc/net/wireless"):
        try:
            with open("/proc/net/wireless", "r", encoding="utf-8") as handle:
                lines = handle.readlines()
            for line in lines[2:]:
                if ":" not in line:
                    continue
                parts = line.split(":", 1)[1].split()
                if len(parts) >= 3:
                    raw_level = float(parts[2].rstrip("."))
                    if raw_level < 0:
                        signal_dbm = int(round(raw_level))
                        signal_percent = dbm_to_percent(signal_dbm)
                        break
        except (OSError, ValueError):
            pass

    ip_address = _detect_local_ip()
    connected = bool(ssid or ip_address)
    return {
        "connected": connected,
        "ssid": ssid,
        "signal_dbm": signal_dbm,
        "signal_percent": signal_percent,
        "ip_address": ip_address,
    }


def get_wifi_status(force_refresh: bool = False) -> dict[str, Any]:
    """Return cached WiFi/network telemetry dictionary in snake_case."""
    global _cached_wifi, _cached_at

    now = time.monotonic()
    if not force_refresh and _cached_wifi is not None and (now - _cached_at) < _CACHE_TTL_SECONDS:
        return dict(_cached_wifi)

    if os.name == "posix":
        status = _read_linux_wifi_status()
    else:
        ip_address = _detect_local_ip()
        status = {
            "connected": bool(ip_address),
            "ssid": "",
            "signal_dbm": None,
            "signal_percent": None,
            "ip_address": ip_address,
        }

    _cached_wifi = status
    _cached_at = now
    return dict(status)
