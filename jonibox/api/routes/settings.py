"""Configuration read and partial/full update API routes."""

from typing import Any

from fastapi import APIRouter, Body

from jonibox.config_manager import ConfigManager
from jonibox.state_machine import StateMachine


def create_settings_router(
    config_manager: ConfigManager,
    state_machine: StateMachine,
) -> APIRouter:
    """Create the FastAPI router exposing /api/settings endpoints."""
    router = APIRouter(prefix="/api/settings", tags=["settings"])

    @router.get("")
    def get_settings() -> dict[str, Any]:
        return config_manager.get_config().to_dict()

    @router.post("")
    def update_settings(payload: dict[str, Any] = Body(...)) -> dict[str, Any]:
        volume_payload = payload.get("volume")
        has_virtual_volume = (
            isinstance(volume_payload, dict)
            and "current_virtual_volume" in volume_payload
        )
        updated = config_manager.update(payload)
        state_machine.apply_config_changes(
            explicit_virtual_volume=(
                float(updated.volume.current_virtual_volume)
                if has_virtual_volume
                else None
            )
        )
        return updated.to_dict()

    return router
