"""FastAPI routes for JoniBox alarm clock schedules, local MP3 sounds, and runtime controls."""

from typing import Any, Optional

from fastapi import APIRouter, Body, HTTPException
from pydantic import BaseModel, Field

from jonibox.alarm_manager import AlarmManager
from jonibox.state_machine import StateMachine


class AlarmPayload(BaseModel):
    """Validated request body for creating or updating an alarm."""

    id: Optional[str] = Field(default=None)
    label: str = Field(default="Wecker")
    enabled: bool = Field(default=True)
    time: str = Field(default="07:00")
    weekdays: list[int] = Field(default_factory=list)
    sound: str = Field(default="")
    target_volume: int = Field(default=55)
    fade_in_seconds: int = Field(default=30)
    snooze_minutes: int = Field(default=5)
    max_snooze_count: int = Field(default=3)
    auto_stop_minutes: int = Field(default=15)
    bypass_bedtime: bool = Field(default=True)


class AlarmToggleRequest(BaseModel):
    """Optional explicit enabled flag for toggling an alarm."""

    enabled: Optional[bool] = Field(default=None)


def create_alarms_router(
    alarm_manager: AlarmManager,
    state_machine: StateMachine,
) -> APIRouter:
    """Create the authenticated /api/alarms REST router."""
    router = APIRouter(prefix="/api/alarms", tags=["alarms"])

    @router.get("")
    def list_alarms() -> dict[str, Any]:
        alarms = [alarm.to_api_dict() for alarm in alarm_manager.list_alarms()]
        return {
            "status": "ok",
            "alarms": alarms,
            "count": len(alarms),
            "runtime": state_machine.get_alarm_status(),
        }

    @router.get("/sounds")
    def list_alarm_sounds() -> dict[str, Any]:
        sounds = [sound.to_dict() for sound in alarm_manager.list_available_sounds()]
        return {
            "status": "ok",
            "sounds": sounds,
            "count": len(sounds),
            "fallback_available": True,
        }

    @router.post("")
    def create_alarm(payload: AlarmPayload) -> dict[str, Any]:
        try:
            created = alarm_manager.create_alarm(payload.model_dump(exclude_none=True))
        except ValueError as exc:
            raise HTTPException(status_code=400, detail=str(exc)) from exc
        return {
            "status": "ok",
            "alarm": created.to_api_dict(),
        }

    @router.post("/snooze")
    def snooze_active_alarm() -> dict[str, Any]:
        snoozed = state_machine.snooze_alarm()
        return {
            "status": "ok",
            "snoozed": snoozed,
            "alarm": state_machine.get_alarm_status(),
        }

    @router.post("/dismiss")
    def dismiss_active_alarm() -> dict[str, Any]:
        dismissed = state_machine.dismiss_alarm()
        return {
            "status": "ok",
            "dismissed": dismissed,
            "alarm": state_machine.get_alarm_status(),
        }

    @router.put("/{alarm_id}")
    def update_alarm(alarm_id: str, payload: dict[str, Any] = Body(...)) -> dict[str, Any]:
        try:
            updated = alarm_manager.update_alarm(alarm_id, payload)
        except ValueError as exc:
            raise HTTPException(status_code=400, detail=str(exc)) from exc
        if updated is None:
            raise HTTPException(status_code=404, detail=f"Wecker '{alarm_id}' nicht gefunden.")
        return {
            "status": "ok",
            "alarm": updated.to_api_dict(),
        }

    @router.delete("/{alarm_id}")
    def delete_alarm(alarm_id: str) -> dict[str, Any]:
        active = state_machine.get_alarm_status()
        if active.get("active_alarm_id") == alarm_id:
            state_machine.dismiss_alarm()
        deleted = alarm_manager.delete_alarm(alarm_id)
        if not deleted:
            raise HTTPException(status_code=404, detail=f"Wecker '{alarm_id}' nicht gefunden.")
        return {
            "status": "ok",
            "deleted_id": alarm_id,
        }

    @router.post("/{alarm_id}/toggle")
    def toggle_alarm(
        alarm_id: str,
        payload: Optional[AlarmToggleRequest] = Body(default=None),
    ) -> dict[str, Any]:
        requested = payload.enabled if payload is not None else None
        updated = alarm_manager.toggle_alarm(alarm_id, enabled=requested)
        if updated is None:
            raise HTTPException(status_code=404, detail=f"Wecker '{alarm_id}' nicht gefunden.")
        return {
            "status": "ok",
            "alarm": updated.to_api_dict(),
        }

    @router.post("/{alarm_id}/test")
    def test_alarm(alarm_id: str) -> dict[str, Any]:
        try:
            runtime = state_machine.trigger_alarm_test(alarm_id)
        except KeyError as exc:
            raise HTTPException(status_code=404, detail=str(exc)) from exc
        return {
            "status": "ok",
            "alarm": runtime,
        }

    return router
