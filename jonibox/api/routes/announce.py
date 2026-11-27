"""FastAPI routes for parent smartphone and desktop announcements."""

from typing import Any, Optional

from fastapi import APIRouter, File, Form, HTTPException, UploadFile
from pydantic import BaseModel, Field

from jonibox.announcement_manager import (
    DEFAULT_TTS_ICON,
    DEFAULT_VOICE_ICON,
    MAX_AUDIO_UPLOAD_BYTES,
    AnnouncementManager,
)
from jonibox.config_manager import ConfigManager
from jonibox.state_machine import StateMachine


class TTSAnnouncementRequest(BaseModel):
    """Payload for triggering a preset or free-text TTS parent announcement."""

    text: str = Field(default="")
    preset_id: Optional[str] = Field(default=None)
    icon: str = Field(default=DEFAULT_TTS_ICON)
    resume_playback: bool = Field(default=True)


def create_announce_api_router(
    config_manager: ConfigManager,
    state_machine: StateMachine,
    announcement_manager: AnnouncementManager,
) -> APIRouter:
    """Create the authenticated /api/announce endpoints for parent announcements."""
    router = APIRouter(prefix="/api/announce", tags=["announce"])

    @router.get("/presets")
    def get_presets() -> dict[str, Any]:
        cfg = config_manager.get_config()
        return {
            "presets": announcement_manager.get_presets(),
            "tts": announcement_manager.get_tts_diagnostics(
                tts_engine=cfg.announcement.tts_engine,
                piper_model=cfg.announcement.piper_model,
            ),
        }

    @router.post("/tts")
    def trigger_tts_announcement(payload: TTSAnnouncementRequest) -> dict[str, Any]:
        cfg = config_manager.get_config()
        if not cfg.announcement.enabled:
            raise HTTPException(
                status_code=403,
                detail="Durchsagen sind in den Einstellungen deaktiviert.",
            )

        try:
            prepared = announcement_manager.prepare_tts_announcement(
                text=payload.text,
                icon=payload.icon,
                chime_enabled=cfg.announcement.chime_enabled,
                preset_id=payload.preset_id,
                tts_engine=cfg.announcement.tts_engine,
                piper_model=cfg.announcement.piper_model,
                piper_length_scale=cfg.announcement.piper_length_scale,
            )
            ann_status = state_machine.trigger_announcement(
                text=prepared.text,
                icon=prepared.icon,
                audio_files=prepared.audio_files,
                resume_playback=payload.resume_playback,
                cleanup_paths=prepared.cleanup_paths,
            )
        except PermissionError as exc:
            raise HTTPException(status_code=403, detail=str(exc)) from exc
        except ValueError as exc:
            raise HTTPException(status_code=400, detail=str(exc)) from exc

        return {
            "status": "ok",
            "source": prepared.source,
            "tts_backend": prepared.tts_backend or "chime_only",
            "announcement": ann_status,
        }

    @router.post("/audio")
    async def trigger_audio_announcement(
        file: UploadFile = File(...),
        text: str = Form(default=""),
        icon: str = Form(default=DEFAULT_VOICE_ICON),
        resume_playback: bool = Form(default=True),
    ) -> dict[str, Any]:
        cfg = config_manager.get_config()
        if not cfg.announcement.enabled:
            raise HTTPException(
                status_code=403,
                detail="Durchsagen sind in den Einstellungen deaktiviert.",
            )

        audio_bytes = await file.read(MAX_AUDIO_UPLOAD_BYTES + 1)
        if len(audio_bytes) > MAX_AUDIO_UPLOAD_BYTES:
            raise HTTPException(
                status_code=413,
                detail="Audiodatei ist zu groß (maximal 10 MB erlaubt).",
            )

        try:
            prepared = announcement_manager.prepare_audio_announcement(
                filename=file.filename or "voice.webm",
                audio_bytes=audio_bytes,
                text=text,
                icon=icon,
                chime_enabled=cfg.announcement.chime_enabled,
            )
            ann_status = state_machine.trigger_announcement(
                text=prepared.text,
                icon=prepared.icon,
                audio_files=prepared.audio_files,
                resume_playback=resume_playback,
                cleanup_paths=prepared.cleanup_paths,
            )
        except PermissionError as exc:
            raise HTTPException(status_code=403, detail=str(exc)) from exc
        except ValueError as exc:
            raise HTTPException(status_code=400, detail=str(exc)) from exc

        return {
            "status": "ok",
            "source": prepared.source,
            "announcement": ann_status,
        }

    @router.post("/dismiss")
    def dismiss_announcement() -> dict[str, Any]:
        dismissed = state_machine.dismiss_announcement()
        return {
            "status": "ok",
            "dismissed": dismissed,
            "announcement": state_machine.get_announcement_status(),
        }

    return router
