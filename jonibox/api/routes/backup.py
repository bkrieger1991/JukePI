"""Backup snapshot export and selective restore REST API routes."""

import logging
import os
import tempfile
from typing import Any, Iterator

from fastapi import APIRouter, File, Form, HTTPException, Query, UploadFile
from fastapi.responses import StreamingResponse

from jonibox.backup_manager import BackupManager, MAX_RESTORE_UPLOAD_BYTES

logger = logging.getLogger(__name__)

_STREAM_CHUNK_BYTES = 64 * 1024


def _stream_and_cleanup(file_path: str) -> Iterator[bytes]:
    """Stream a temporary ZIP file in chunks and delete it once finished."""
    try:
        with open(file_path, "rb") as handle:
            while True:
                chunk = handle.read(_STREAM_CHUNK_BYTES)
                if not chunk:
                    break
                yield chunk
    finally:
        if os.path.exists(file_path):
            try:
                os.unlink(file_path)
            except OSError:
                logger.warning("Failed to remove temporary snapshot file %s", file_path)


def create_backup_router(backup_manager: BackupManager) -> APIRouter:
    """Create the FastAPI router exposing /api/backup/snapshot and /api/backup/restore."""
    router = APIRouter(prefix="/api/backup", tags=["backup"])

    @router.get("/snapshot")
    def download_snapshot(
        include_secrets: bool = Query(default=False),
    ) -> StreamingResponse:
        result = backup_manager.create_snapshot_file(include_secrets=include_secrets)
        headers = {
            "Content-Disposition": f'attachment; filename="{result.filename}"',
            "X-JoniBox-Album-Count": str(result.album_count),
            "X-JoniBox-Audio-Files": str(result.audio_file_count),
        }
        return StreamingResponse(
            _stream_and_cleanup(result.file_path),
            media_type="application/zip",
            headers=headers,
        )

    @router.post("/restore")
    async def restore_snapshot(
        file: UploadFile = File(...),
        restore_config: bool = Form(default=True),
        restore_alarms: bool = Form(default=True),
        restore_library_metadata: bool = Form(default=True),
        restore_statistics: bool = Form(default=True),
        dry_run: bool = Form(default=False),
    ) -> dict[str, Any]:
        fd, tmp_path = tempfile.mkstemp(prefix="jonibox_restore_upload_", suffix=".zip")
        total_bytes = 0
        try:
            with os.fdopen(fd, "wb") as handle:
                while True:
                    chunk = await file.read(_STREAM_CHUNK_BYTES)
                    if not chunk:
                        break
                    total_bytes += len(chunk)
                    if total_bytes > MAX_RESTORE_UPLOAD_BYTES:
                        raise HTTPException(
                            status_code=413,
                            detail="Snapshot-Datei überschreitet das Maximum von 50 MB.",
                        )
                    handle.write(chunk)

            if total_bytes == 0:
                raise HTTPException(status_code=400, detail="Hochgeladene Snapshot-Datei ist leer.")

            summary = backup_manager.restore_snapshot(
                tmp_path,
                restore_config=restore_config,
                restore_alarms=restore_alarms,
                restore_library_metadata=restore_library_metadata,
                restore_statistics=restore_statistics,
                dry_run=dry_run,
            )
            return summary.to_dict()
        except ValueError as exc:
            raise HTTPException(status_code=400, detail=str(exc)) from exc
        finally:
            await file.close()
            if os.path.exists(tmp_path):
                try:
                    os.unlink(tmp_path)
                except OSError:
                    pass

    return router
