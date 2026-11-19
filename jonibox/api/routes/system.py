"""System maintenance routes (reboot, restart player, shutdown)."""

import logging
import os
import signal
import subprocess
from typing import Callable, Optional

from fastapi import APIRouter, BackgroundTasks

from jonibox.state_machine import StateMachine

logger = logging.getLogger(__name__)


def _default_command_runner(command: list[str]) -> bool:
    """Execute a privileged system command on POSIX or log simulation on dev OS."""
    if os.name != "posix":
        logger.info("Simulated system command on %s: %s", os.name, " ".join(command))
        return True

    try:
        result = subprocess.run(command, check=False, timeout=5.0)
        if result.returncode != 0:
            logger.warning(
                "System command %s exited with code %d.",
                " ".join(command),
                result.returncode,
            )
            return False
        return True
    except (OSError, subprocess.SubprocessError) as exc:
        logger.error("Failed to execute system command %s: %s", " ".join(command), exc)
        return False


def create_system_router(
    state_machine: StateMachine,
    on_restart_player: Optional[Callable[[], None]] = None,
    command_runner: Optional[Callable[[list[str]], bool]] = None,
) -> APIRouter:
    """Create the FastAPI router exposing /api/system maintenance endpoints."""
    router = APIRouter(prefix="/api/system", tags=["system"])
    runner = command_runner or _default_command_runner

    def _perform_restart_player() -> None:
        if on_restart_player is not None:
            on_restart_player()
            return
        if command_runner is not None:
            command_runner(["sudo", "systemctl", "restart", "jonibox.service"])
            return
        if os.name == "posix":
            if not _default_command_runner(["sudo", "systemctl", "restart", "jonibox.service"]):
                os.kill(os.getpid(), signal.SIGTERM)
        else:
            logger.info("Simulated player restart on %s.", os.name)

    @router.post("/reboot")
    def reboot_device(background_tasks: BackgroundTasks) -> dict[str, str]:
        state_machine.audio_engine.stop()
        background_tasks.add_task(runner, ["sudo", "systemctl", "reboot"])
        logger.info("Scheduled device reboot via REST API.")
        return {"status": "ok", "action": "reboot"}

    @router.post("/restart-player")
    def restart_player(background_tasks: BackgroundTasks) -> dict[str, str]:
        state_machine.audio_engine.stop()
        background_tasks.add_task(_perform_restart_player)
        logger.info("Scheduled JoniBox player restart via REST API.")
        return {"status": "ok", "action": "restart-player"}

    @router.post("/shutdown")
    def shutdown_device(background_tasks: BackgroundTasks) -> dict[str, str]:
        state_machine.audio_engine.stop()
        background_tasks.add_task(runner, ["sudo", "systemctl", "poweroff"])
        logger.info("Scheduled device shutdown via REST API.")
        return {"status": "ok", "action": "shutdown"}

    return router
