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

from jonibox.config_manager import AudioNormalizationConfig
from jonibox.library_scanner import is_valid_stream_url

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
    icy_title: Optional[str] = None
    paused_for_cache: bool = False
    idle_active: bool = False
    eof_reached: bool = False
    media_path: Optional[str] = None


class AudioEngine:
    """Controls audio playback exclusively through an external mpv IPC socket."""

    def __init__(
        self,
        socket_path: str = "/tmp/mpvsocket",
        startup_volume: int = 35,
        max_hardware_limit: int = 100,
        normalization_config: Optional[AudioNormalizationConfig] = None,
    ) -> None:
        self.socket_path: str = socket_path
        self.startup_volume: int = max(0, min(100, int(startup_volume)))
        self.virtual_volume: float = float(self.startup_volume)
        self.max_hardware_limit: int = max(1, min(100, int(max_hardware_limit)))
        self.normalization_config: AudioNormalizationConfig = (
            normalization_config or AudioNormalizationConfig()
        )
        self._applied_replaygain_props: dict[str, Any] = self.build_mpv_replaygain_properties(
            self.normalization_config
        )
        self._active_audio_filter: str = ""
        self._process: Optional[subprocess.Popen[bytes]] = None
        self._lock = threading.RLock()

    @staticmethod
    def build_mpv_replaygain_properties(config: AudioNormalizationConfig) -> dict[str, Any]:
        """Translate AudioNormalizationConfig into mpv ReplayGain property values."""
        mode = config.mode if config.mode in ("album", "track") else "album"
        return {
            "replaygain": mode if config.enabled else "no",
            "replaygain-preamp": round(float(config.preamp_db), 2),
            "replaygain-fallback": round(float(config.untagged_fallback_db), 2),
            "replaygain-clip": "no" if config.prevent_clipping else "yes",
        }

    @staticmethod
    def build_radio_audio_filter(config: AudioNormalizationConfig) -> str:
        """Build a conservative dynaudnorm filter chain exclusively for live web radio."""
        if not config.enabled or not config.radio_leveling_enabled:
            return ""
        chain: list[str] = []
        gain_db = float(config.radio_gain_db)
        if abs(gain_db) >= 0.05:
            chain.append(f"volume={gain_db:+.1f}dB")
        chain.append("dynaudnorm=f=500:g=31:p=0.9:m=6.0:s=12.0")
        return f"lavfi=[{','.join(chain)}]"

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
            replaygain_props = self.build_mpv_replaygain_properties(self.normalization_config)
            cmd = [
                "mpv",
                "--idle=yes",
                "--keep-open=yes",
                f"--input-ipc-server={self.socket_path}",
                "--no-video",
                f"--volume={initial_real_volume}",
                f"--replaygain={replaygain_props['replaygain']}",
                f"--replaygain-preamp={replaygain_props['replaygain-preamp']}",
                f"--replaygain-fallback={replaygain_props['replaygain-fallback']}",
                f"--replaygain-clip={replaygain_props['replaygain-clip']}",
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
        """Send a JSON IPC command to mpv and wait for its command reply (ignoring events)."""
        with self._lock:
            if not os.path.exists(self.socket_path):
                return None

            address_family = getattr(socket, "AF_UNIX", socket.AF_INET)
            payload = json.dumps({"command": command}) + "\n"
            effective_timeout = max(0.05, float(timeout))
            deadline = time.monotonic() + effective_timeout
            buffer = ""
            try:
                with socket.socket(address_family, socket.SOCK_STREAM) as client:
                    client.settimeout(effective_timeout)
                    client.connect(self.socket_path)
                    client.sendall(payload.encode("utf-8"))

                    while True:
                        remaining = deadline - time.monotonic()
                        if remaining <= 0.0:
                            break
                        client.settimeout(max(0.01, remaining))
                        chunk = client.recv(4096)
                        if not chunk:
                            break
                        buffer += chunk.decode("utf-8", errors="replace")

                        while "\n" in buffer:
                            line, buffer = buffer.split("\n", 1)
                            stripped = line.strip()
                            if not stripped:
                                continue
                            try:
                                parsed = json.loads(stripped)
                            except json.JSONDecodeError:
                                continue
                            if isinstance(parsed, dict) and "event" not in parsed:
                                return parsed
            except OSError:
                return None

            trailing = buffer.strip()
            if trailing:
                try:
                    parsed = json.loads(trailing)
                except json.JSONDecodeError:
                    parsed = None
                if isinstance(parsed, dict) and "event" not in parsed:
                    return parsed
            return None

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

    def _load_playlist_entries(
        self,
        files: list[str],
        command_timeout: float = 2.0,
    ) -> bool:
        """Stop current playback and enqueue all album files sequentially with retry."""
        self.send_command(["stop"], timeout=command_timeout)
        all_ok = True
        for index, file_path in enumerate(files):
            mode = "replace" if index == 0 else "append"
            resp = self.send_command(["loadfile", file_path, mode], timeout=command_timeout)
            if resp is None or resp.get("error") not in (None, "success"):
                logger.warning(
                    "mpv loadfile (%s) for %s returned %r; retrying once.",
                    mode,
                    file_path,
                    resp,
                )
                time.sleep(0.05)
                retry_resp = self.send_command(
                    ["loadfile", file_path, mode],
                    timeout=command_timeout,
                )
                if retry_resp is None or retry_resp.get("error") not in (None, "success"):
                    logger.error(
                        "mpv loadfile retry failed for %s: %r",
                        file_path,
                        retry_resp,
                    )
                    all_ok = False
        return all_ok

    def clear_audio_filter(self, force: bool = False) -> None:
        """Clear any active mpv audio filter chain (e.g. when leaving web radio)."""
        with self._lock:
            if force or self._active_audio_filter:
                self.set_property("af", "")
                self._active_audio_filter = ""

    def apply_normalization_config(
        self,
        config: AudioNormalizationConfig,
        is_radio_active: bool = False,
        force: bool = False,
    ) -> None:
        """Apply ReplayGain and radio leveling settings dynamically over mpv IPC."""
        with self._lock:
            self.normalization_config = config
            target_props = self.build_mpv_replaygain_properties(config)
            if force or target_props != self._applied_replaygain_props:
                for prop_name, prop_value in target_props.items():
                    self.set_property(prop_name, prop_value)
                self._applied_replaygain_props = target_props

            if is_radio_active:
                target_af = self.build_radio_audio_filter(config)
                if target_af != self._active_audio_filter:
                    self.set_property("af", target_af)
                    self._active_audio_filter = target_af
            elif self._active_audio_filter:
                self.clear_audio_filter()

    def load_album_files(
        self,
        files: list[str],
        start_index: int = 0,
        start_time_pos: float = 0.0,
    ) -> None:
        """Replace the current mpv playlist with files and start playback."""
        if not files:
            return
        self.clear_audio_filter()
        clamped_index = max(0, min(len(files) - 1, int(start_index)))
        clamped_pos = max(0.0, float(start_time_pos))

        self._load_playlist_entries(files)
        if self._process is not None:
            loaded_count = self.get_property("playlist-count")
            if isinstance(loaded_count, int) and loaded_count != len(files):
                logger.warning(
                    "mpv playlist-count mismatch (%d != %d); reloading playlist.",
                    loaded_count,
                    len(files),
                )
                self._load_playlist_entries(files)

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

    def clear_loop(self) -> None:
        """Reset mpv file looping back to disabled after alarm playback stops."""
        self.set_property("loop-file", "no")

    def load_alarm_file(self, file_path: str, loop: bool = True) -> bool:
        """Stop active playback and play a local alarm audio file (looped by default)."""
        if not file_path:
            return False
        self.clear_audio_filter()
        self.send_command(["stop"])
        self.set_property("loop-file", "inf" if loop else "no")
        self.send_command(["loadfile", file_path, "replace"])
        self.play()
        return True

    def load_stream(self, url: str, connect_timeout_seconds: int = 10) -> bool:
        """Stop active playback and connect mpv to a live HTTP/HTTPS radio stream."""
        if not is_valid_stream_url(url):
            logger.warning("Rejected invalid radio stream URL: %r", url)
            return False

        clean_url = url.strip()
        timeout_val = max(2, int(connect_timeout_seconds))
        self.send_command(["stop"])
        radio_af = self.build_radio_audio_filter(self.normalization_config)
        if radio_af:
            self.set_property("af", radio_af)
            self._active_audio_filter = radio_af
        else:
            self.clear_audio_filter()
        self.set_property("network-timeout", timeout_val)
        self.send_command(["loadfile", clean_url, "replace"])
        self.play()
        return True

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

    def select_track(self, index: int, playlist_count: Optional[int] = None) -> bool:
        """Jump directly to the given 0-based playlist index and ensure playback is active."""
        target = max(0, int(index))
        if playlist_count is not None and playlist_count > 0:
            target = min(int(playlist_count) - 1, target)
        self.set_property("playlist-pos", target)
        self.play()
        return True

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
        raw_paused_for_cache = self.get_property("paused-for-cache", False)
        raw_idle_active = self.get_property("idle-active", False)
        raw_eof_reached = self.get_property("eof-reached", False)

        return PlaybackStatus(
            time_pos=_safe_float(raw_time_pos, fallback_time_pos),
            duration=_safe_float(raw_duration, 0.0),
            playlist_pos=_safe_int(raw_playlist_pos, 0),
            media_title=_optional_str(self.get_property("media-title")),
            artist=_optional_str(self.get_property("metadata/by-key/artist")),
            album=_optional_str(self.get_property("metadata/by-key/album")),
            volume=_safe_float(raw_volume, float(self.startup_volume)),
            paused=bool(raw_paused),
            icy_title=_optional_str(self.get_property("metadata/by-key/icy-title")),
            paused_for_cache=bool(raw_paused_for_cache),
            idle_active=bool(raw_idle_active),
            eof_reached=bool(raw_eof_reached),
            media_path=_optional_str(self.get_property("path")),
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
