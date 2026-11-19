"""MPV subprocess lifecycle manager and JSON IPC audio controller."""

from dataclasses import dataclass
import json
import logging
import os
import socket
import subprocess
import threading
import time
from typing import Any, Optional

logger = logging.getLogger(__name__)


@dataclass
class PlaybackStatus:
    """Snapshot of the current MPV playback state and track metadata."""

    time_pos: float = 0.0
    duration: float = 0.0
    playlist_pos: int = 0
    media_title: Optional[str] = None
    artist: Optional[str] = None
    album: Optional[str] = None
    volume: float = 35.0
    paused: bool = False


class AudioEngine:
    """Controls audio playback exclusively through an external mpv IPC socket."""

    def __init__(
        self,
        socket_path: str = "/tmp/mpvsocket",
        startup_volume: int = 35,
        max_hardware_limit: int = 100,
    ) -> None:
        self.socket_path: str = socket_path
        self.startup_volume: int = max(0, min(100, int(startup_volume)))
        self.virtual_volume: float = float(self.startup_volume)
        self.max_hardware_limit: int = max(1, min(100, int(max_hardware_limit)))
        self._process: Optional[subprocess.Popen[bytes]] = None
        self._lock = threading.RLock()

    @staticmethod
    def virtual_to_real_volume(virtual_volume: float, max_hardware_limit: int) -> float:
        """Map a 0-100% virtual volume linearly onto the physical hardware limit."""
        clamped_virtual = max(0.0, min(100.0, float(virtual_volume)))
        clamped_limit = max(1, min(100, int(max_hardware_limit)))
        return round(clamped_virtual * (clamped_limit / 100.0), 2)

    @staticmethod
    def real_to_virtual_volume(real_volume: float, max_hardware_limit: int) -> float:
        """Map a physical mpv volume back onto the 0-100% virtual volume scale."""
        clamped_limit = max(1, min(100, int(max_hardware_limit)))
        clamped_real = max(0.0, min(float(clamped_limit), float(real_volume)))
        return round((clamped_real / float(clamped_limit)) * 100.0, 2)

    def start(self) -> bool:
        """Launch the background mpv daemon and wait briefly for its IPC socket."""
        with self._lock:
            if self._process is not None and self._process.poll() is None:
                return True

            self._remove_stale_socket()
            initial_real_volume = int(
                round(self.virtual_to_real_volume(self.virtual_volume, self.max_hardware_limit))
            )
            cmd = [
                "mpv",
                "--idle=yes",
                "--keep-open=yes",
                f"--input-ipc-server={self.socket_path}",
                "--no-video",
                f"--volume={initial_real_volume}",
            ]
            try:
                self._process = subprocess.Popen(
                    cmd,
                    stdout=subprocess.DEVNULL,
                    stderr=subprocess.DEVNULL,
                )
                logger.info("Started mpv with PID %d on socket %s", self._process.pid, self.socket_path)
            except OSError as exc:
                logger.error("Failed to start mpv process: %s", exc)
                self._process = None
                return False

            deadline = time.monotonic() + 0.5
            while time.monotonic() < deadline:
                if os.path.exists(self.socket_path):
                    return True
                time.sleep(0.05)

            return True

    def stop_process(self) -> None:
        """Terminate the mpv subprocess gracefully and remove the IPC socket."""
        with self._lock:
            proc = self._process
            self._process = None
            if proc is not None:
                try:
                    if proc.poll() is None:
                        proc.terminate()
                        try:
                            proc.wait(timeout=2.0)
                        except subprocess.TimeoutExpired:
                            logger.warning("mpv did not terminate in time; forcing kill.")
                            proc.kill()
                            proc.wait(timeout=1.0)
                except OSError as exc:
                    logger.warning("Error while stopping mpv process: %s", exc)

            self._remove_stale_socket()

    def _remove_stale_socket(self) -> None:
        """Delete an existing IPC socket path if present."""
        if os.path.exists(self.socket_path):
            try:
                os.remove(self.socket_path)
            except OSError:
                pass

    def send_command(self, command: list[Any], timeout: float = 0.2) -> Optional[dict[str, Any]]:
        """Send a JSON IPC command to mpv and return the parsed response dict."""
        with self._lock:
            if not os.path.exists(self.socket_path):
                return None

            address_family = getattr(socket, "AF_UNIX", socket.AF_INET)
            payload = json.dumps({"command": command}) + "\n"
            try:
                with socket.socket(address_family, socket.SOCK_STREAM) as client:
                    client.settimeout(timeout)
                    client.connect(self.socket_path)
                    client.sendall(payload.encode("utf-8"))
                    raw_response = client.recv(4096)
            except OSError:
                return None

            if not raw_response:
                return None

            decoded = raw_response.decode("utf-8", errors="replace")
            fallback_obj: Optional[dict[str, Any]] = None
            for line in decoded.splitlines():
                stripped = line.strip()
                if not stripped:
                    continue
                try:
                    parsed = json.loads(stripped)
                except json.JSONDecodeError:
                    continue
                if isinstance(parsed, dict):
                    if "event" not in parsed:
                        return parsed
                    if fallback_obj is None:
                        fallback_obj = parsed
            return fallback_obj

    def get_property(self, prop_name: str, default: Any = None) -> Any:
        """Fetch an mpv property value via IPC, returning default on failure."""
        response = self.send_command(["get_property", prop_name])
        if response and "data" in response and response["data"] is not None:
            return response["data"]
        return default

    def set_property(self, prop_name: str, value: Any) -> bool:
        """Set an mpv property value via IPC."""
        response = self.send_command(["set_property", prop_name, value])
        if response is None:
            return False
        error = response.get("error")
        return error in (None, "success")

    def load_album_files(
        self,
        files: list[str],
        start_index: int = 0,
        start_time_pos: float = 0.0,
    ) -> None:
        """Replace the current mpv playlist with files and start playback."""
        if not files:
            return
        clamped_index = max(0, min(len(files) - 1, int(start_index)))
        clamped_pos = max(0.0, float(start_time_pos))

        self.send_command(["stop"])
        for index, file_path in enumerate(files):
            mode = "replace" if index == 0 else "append"
            self.send_command(["loadfile", file_path, mode])
        if clamped_index > 0:
            self.set_property("playlist-pos", clamped_index)
        self.play()
        if clamped_pos > 0.0:
            resp = self.send_command(["seek", clamped_pos, "absolute"])
            if (
                self._process is not None
                and (resp is None or resp.get("error") not in (None, "success"))
            ):
                deadline = time.monotonic() + 0.5
                while time.monotonic() < deadline:
                    time.sleep(0.03)
                    retry_resp = self.send_command(["seek", clamped_pos, "absolute"])
                    if retry_resp is not None and retry_resp.get("error") in (None, "success"):
                        break

    def play(self) -> None:
        """Resume or start playback."""
        self.set_property("pause", False)

    def pause(self) -> None:
        """Pause playback immediately."""
        self.set_property("pause", True)

    def stop(self) -> None:
        """Stop playback and clear the active item."""
        self.send_command(["stop"])

    def next_track(self) -> None:
        """Advance to the next track in the current playlist."""
        self.send_command(["playlist-next"])

    def prev_track(self) -> None:
        """Return to the previous track in the current playlist."""
        self.send_command(["playlist-prev"])

    def seek_absolute(self, target_seconds: float) -> None:
        """Seek to an absolute timestamp in seconds within the current track."""
        clamped = max(0.0, float(target_seconds))
        self.send_command(["seek", clamped, "absolute"])

    def set_virtual_volume(
        self,
        virtual_volume: float,
        max_hardware_limit: Optional[int] = None,
    ) -> float:
        """Set virtual volume (0-100%) and apply the hardware-capped level to mpv."""
        with self._lock:
            if max_hardware_limit is not None:
                self.max_hardware_limit = max(1, min(100, int(max_hardware_limit)))
            self.virtual_volume = max(0.0, min(100.0, float(virtual_volume)))
            real_volume = self.virtual_to_real_volume(self.virtual_volume, self.max_hardware_limit)
            self.set_property("volume", real_volume)
            return real_volume

    def set_max_hardware_limit(self, max_hardware_limit: int) -> float:
        """Update the hardware ceiling and rescale active mpv playback volume."""
        return self.set_virtual_volume(self.virtual_volume, max_hardware_limit=max_hardware_limit)

    def add_volume(self, delta: int) -> float:
        """Adjust virtual volume by delta steps and apply the scaled level to mpv."""
        return self.set_virtual_volume(self.virtual_volume + float(delta))

    def set_volume(self, volume: float) -> None:
        """Set virtual playback volume (0-100%) mapped onto the hardware limit."""
        self.set_virtual_volume(volume)

    def poll_status(self, fallback_time_pos: float = 0.0) -> PlaybackStatus:
        """Query mpv properties to build a consolidated PlaybackStatus snapshot."""
        raw_time_pos = self.get_property("time-pos", fallback_time_pos)
        raw_duration = self.get_property("duration", 0.0)
        raw_playlist_pos = self.get_property("playlist-pos", 0)
        raw_volume = self.get_property("volume", float(self.startup_volume))
        raw_paused = self.get_property("pause", False)

        return PlaybackStatus(
            time_pos=_safe_float(raw_time_pos, fallback_time_pos),
            duration=_safe_float(raw_duration, 0.0),
            playlist_pos=_safe_int(raw_playlist_pos, 0),
            media_title=_optional_str(self.get_property("media-title")),
            artist=_optional_str(self.get_property("metadata/by-key/artist")),
            album=_optional_str(self.get_property("metadata/by-key/album")),
            volume=_safe_float(raw_volume, float(self.startup_volume)),
            paused=bool(raw_paused),
        )


def _safe_float(value: Any, default: float) -> float:
    """Convert value to float, falling back to default on conversion errors."""
    try:
        return float(value)
    except (TypeError, ValueError):
        return default


def _safe_int(value: Any, default: int) -> int:
    """Convert value to int, falling back to default on conversion errors."""
    try:
        return int(value)
    except (TypeError, ValueError):
        return default


def _optional_str(value: Any) -> Optional[str]:
    """Convert truthy non-empty metadata values to str."""
    if value is None:
        return None
    text = str(value).strip()
    return text if text else None
