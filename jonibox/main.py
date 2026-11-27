#!/usr/bin/env python3
"""Application entry point and thread/process lifecycle coordinator for JoniBox."""

import logging
import os
import signal
import sys
from types import FrameType
from typing import Optional

# Enforce dummy Pygame audio driver before any pygame import to avoid PipeWire conflicts.
os.environ["SDL_AUDIODRIVER"] = "dummy"
if os.name == "posix":
    os.environ.setdefault("DISPLAY", ":0")

_PROJECT_ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
if _PROJECT_ROOT not in sys.path:
    sys.path.insert(0, _PROJECT_ROOT)

from jonibox.alarm_manager import AlarmManager
from jonibox.announcement_manager import AnnouncementManager
from jonibox.api.server import APIServer
from jonibox.audio_engine import AudioEngine
from jonibox.config_manager import (
    ConfigManager,
    resolve_alarms_dir,
    resolve_alarms_file,
    resolve_bedtime_mascot_paths,
    resolve_ca_cert_path,
    resolve_day_mascot_paths,
    resolve_evening_mascot_paths,
    resolve_mpv_socket,
    resolve_music_dir,
    resolve_piper_dir,
)
from jonibox.display_manager import DisplayManager
from jonibox.library_scanner import LibraryScanner
from jonibox.rfid_service import RFIDService
from jonibox.state_machine import StateMachine
from jonibox.ui.renderer import UIRenderer

logger = logging.getLogger(__name__)


def _configure_logging() -> None:
    """Configure root console logging format and level."""
    logging.basicConfig(
        level=logging.INFO,
        format="%(asctime)s [%(levelname)s] %(name)s: %(message)s",
    )


def _extend_posix_path() -> None:
    """Ensure standard user and Piper installation directories exist on PATH on Linux."""
    if os.name != "posix":
        return
    current_parts = [p for p in os.environ.get("PATH", "").split(os.pathsep) if p]
    for candidate in ("/opt/piper", "/usr/local/bin", os.path.expanduser("~/.local/bin")):
        if os.path.isdir(candidate) and candidate not in current_parts:
            current_parts.append(candidate)
    os.environ["PATH"] = os.pathsep.join(current_parts)


def main() -> int:
    """Initialize all JoniBox subsystems, run the UI loop, and shut down cleanly."""
    _configure_logging()
    _extend_posix_path()
    logger.info("Starting JoniBox core application.")

    config_manager = ConfigManager()
    config = config_manager.get_config()

    library_scanner = LibraryScanner(music_dir=resolve_music_dir())
    library_scanner.scan()

    audio_engine = AudioEngine(
        socket_path=resolve_mpv_socket(),
        startup_volume=config.volume.startup_volume,
        max_hardware_limit=config.volume.max_hardware_limit,
        normalization_config=config.audio_normalization,
    )
    if not audio_engine.start():
        logger.warning("mpv audio backend could not be started cleanly.")

    display_manager = DisplayManager(config_manager=config_manager)
    alarm_manager = AlarmManager(
        alarms_file=resolve_alarms_file(),
        alarms_dir=resolve_alarms_dir(),
    )
    announcement_manager = AnnouncementManager(piper_dir=resolve_piper_dir())

    state_machine = StateMachine(
        config_manager=config_manager,
        library_scanner=library_scanner,
        audio_engine=audio_engine,
        display_manager=display_manager,
        alarm_manager=alarm_manager,
        announcement_manager=announcement_manager,
    )

    rfid_service = RFIDService(
        on_tag_placed=state_machine.on_tag_placed,
        on_tag_removed=state_machine.on_tag_removed,
    )
    rfid_service.start()

    evening_paths = resolve_evening_mascot_paths()
    renderer = UIRenderer(
        state_machine=state_machine,
        mascot_paths=evening_paths,
        bedtime_mascot_paths=resolve_bedtime_mascot_paths(),
        day_mascot_paths=resolve_day_mascot_paths(),
        evening_mascot_paths=evening_paths,
    )

    api_server = APIServer(
        config_manager=config_manager,
        state_machine=state_machine,
        library_scanner=library_scanner,
        on_restart_player=renderer.stop,
        announcement_manager=announcement_manager,
        alarm_manager=alarm_manager,
        ca_cert_path=resolve_ca_cert_path(),
    )
    if not api_server.start():
        logger.warning("REST API server could not be started cleanly.")

    def _handle_shutdown_signal(signum: int, _frame: Optional[FrameType]) -> None:
        logger.info("Received signal %d; shutting down JoniBox.", signum)
        renderer.stop()

    signal.signal(signal.SIGINT, _handle_shutdown_signal)
    if hasattr(signal, "SIGTERM"):
        signal.signal(signal.SIGTERM, _handle_shutdown_signal)

    try:
        renderer.run()
    finally:
        logger.info("Cleaning up API server, display, RFID service, and MPV audio engine.")
        api_server.stop()
        state_machine.shutdown()
        display_manager.wake()
        rfid_service.stop()
        audio_engine.stop_process()

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
