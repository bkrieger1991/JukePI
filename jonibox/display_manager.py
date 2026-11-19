"""Display backlight power management and inactivity sleep handler for JoniBox."""

import errno
import logging
import os
import shutil
import subprocess
import threading
import time
from typing import Callable, Optional

from jonibox.config_manager import ConfigManager

logger = logging.getLogger(__name__)


class DisplayManager:
    """Tracks user/playback activity and controls display backlight sleep state."""

    _TOUCH_WAKE_DEVICE: str = "/dev/input/mice"
    _POWER_ON_COMMANDS: tuple[list[str], ...] = (
        ["wlopm", "--on", "*"],
        ["wlr-randr", "--output", "HDMI-A-1", "--on"],
        ["xset", "dpms", "force", "on"],
        ["vcgencmd", "display_power", "1"],
    )
    _POWER_OFF_COMMANDS: tuple[list[str], ...] = (
        ["wlopm", "--off", "*"],
        ["wlr-randr", "--output", "HDMI-A-1", "--off"],
        ["xset", "dpms", "force", "off"],
        ["vcgencmd", "display_power", "0"],
    )

    def __init__(
        self,
        config_manager: ConfigManager,
        now: Optional[float] = None,
        power_controller: Optional[Callable[[bool], bool]] = None,
    ) -> None:
        self.config_manager: ConfigManager = config_manager
        self._lock = threading.RLock()
        self.is_sleeping: bool = False
        self.last_activity_time: float = time.time() if now is None else float(now)
        self._power_controller: Optional[Callable[[bool], bool]] = power_controller
        self._touch_wake_fd: Optional[int] = None

    def notify_activity(self, now: Optional[float] = None) -> bool:
        """Record user or RFID activity; return True if this woke a sleeping display."""
        current_time = time.time() if now is None else float(now)
        with self._lock:
            self.last_activity_time = current_time
            if self.is_sleeping:
                return self.wake(now=current_time)
            return False

    def wake(self, now: Optional[float] = None) -> bool:
        """Power on the display backlight if currently asleep."""
        current_time = time.time() if now is None else float(now)
        with self._lock:
            self.last_activity_time = current_time
            if not self.is_sleeping:
                return False
            self.is_sleeping = False
            self._close_touch_wake_fd()
            self._apply_backlight_power(True)
            logger.info("Display woken from sleep.")
            return True

    def sleep(self, now: Optional[float] = None) -> bool:
        """Power off the display backlight due to inactivity."""
        _ = now
        with self._lock:
            if self.is_sleeping:
                return False
            self.is_sleeping = True
            self._apply_backlight_power(False)
            self._open_touch_wake_fd()
            logger.info("Display entered sleep mode after inactivity timeout.")
            return True

    def get_idle_seconds(self, now: Optional[float] = None) -> float:
        """Return elapsed seconds since the last recorded activity."""
        current_time = time.time() if now is None else float(now)
        with self._lock:
            return max(0.0, current_time - self.last_activity_time)

    def update(self, is_active_playback: bool = False, now: Optional[float] = None) -> bool:
        """Evaluate sleep timeout rules and return whether the display is sleeping."""
        current_time = time.time() if now is None else float(now)
        display_cfg = self.config_manager.get_config().display

        with self._lock:
            if not display_cfg.sleep_mode_enabled:
                if self.is_sleeping:
                    self.wake(now=current_time)
                return self.is_sleeping

            if is_active_playback:
                self.last_activity_time = current_time
                if self.is_sleeping:
                    self.wake(now=current_time)
                return self.is_sleeping

            if self.is_sleeping:
                if self._poll_touch_wake():
                    self.wake(now=current_time)
                return self.is_sleeping

            if (current_time - self.last_activity_time) >= float(display_cfg.idle_timeout_seconds):
                self.sleep(now=current_time)

            return self.is_sleeping

    def _build_display_env(self) -> dict[str, str]:
        """Return subprocess environment with DISPLAY, XDG_RUNTIME_DIR, and WAYLAND_DISPLAY."""
        env = dict(os.environ)
        env.setdefault("DISPLAY", ":0")

        if not env.get("XDG_RUNTIME_DIR") and os.name == "posix" and hasattr(os, "getuid"):
            env["XDG_RUNTIME_DIR"] = f"/run/user/{os.getuid()}"

        if not env.get("WAYLAND_DISPLAY"):
            runtime_dir = env.get("XDG_RUNTIME_DIR", "")
            if runtime_dir:
                for candidate in ("wayland-0", "wayland-1"):
                    if os.path.exists(os.path.join(runtime_dir, candidate)):
                        env["WAYLAND_DISPLAY"] = candidate
                        break
        return env

    def _open_touch_wake_fd(self) -> None:
        """Open the Linux input device non-blockingly to detect wake taps while output is off."""
        if (
            self._touch_wake_fd is not None
            or os.name != "posix"
            or self._power_controller is not None
            or not os.path.exists(self._TOUCH_WAKE_DEVICE)
        ):
            return

        flags = os.O_RDONLY | getattr(os, "O_NONBLOCK", 0)
        try:
            fd = os.open(self._TOUCH_WAKE_DEVICE, flags)
        except OSError as exc:
            logger.debug("Could not open %s for touch wake: %s", self._TOUCH_WAKE_DEVICE, exc)
            return

        self._touch_wake_fd = fd
        self._drain_touch_wake_fd()

    def _drain_touch_wake_fd(self) -> bool:
        """Read all pending bytes from the raw input fd; return True if any data arrived."""
        if self._touch_wake_fd is None:
            return False

        had_data = False
        while True:
            try:
                chunk = os.read(self._touch_wake_fd, 256)
                if not chunk:
                    break
                had_data = True
            except BlockingIOError:
                break
            except OSError as exc:
                if exc.errno in (errno.EAGAIN, errno.EWOULDBLOCK):
                    break
                logger.debug("Touch wake read failed: %s", exc)
                self._close_touch_wake_fd()
                break
        return had_data

    def _poll_touch_wake(self) -> bool:
        """Return True if a physical touch/pointer event occurred while sleeping."""
        return self._drain_touch_wake_fd()

    def _close_touch_wake_fd(self) -> None:
        """Close the non-blocking touch wake descriptor if open."""
        fd = self._touch_wake_fd
        self._touch_wake_fd = None
        if fd is not None:
            try:
                os.close(fd)
            except OSError:
                pass

    def _apply_backlight_power(self, power_on: bool) -> bool:
        """Apply physical backlight power using an injected controller or Linux CLI tools."""
        if self._power_controller is not None:
            return bool(self._power_controller(power_on))

        if os.name != "posix":
            return False

        env = self._build_display_env()
        candidates = self._POWER_ON_COMMANDS if power_on else self._POWER_OFF_COMMANDS
        for cmd in candidates:
            if shutil.which(cmd[0]) is None:
                continue
            try:
                result = subprocess.run(
                    cmd,
                    env=env,
                    stdout=subprocess.PIPE,
                    stderr=subprocess.DEVNULL,
                    text=True,
                    timeout=1.5,
                    check=False,
                )
                if result.returncode == 0:
                    if cmd[0] == "vcgencmd" and not power_on:
                        if "display_power=0" not in (result.stdout or ""):
                            continue
                    return True
            except (OSError, subprocess.SubprocessError) as exc:
                logger.debug("Display power command %s failed: %s", cmd[0], exc)
        return False
