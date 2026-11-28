"""Complete Cloud -> Pi SyncManager: config, alarms, resumable album downloads, delta updates, and deletes."""

import hashlib
import json
import logging
import os
import re
import shutil
import subprocess
import tempfile
import threading
import time
from typing import Any, Callable, Optional
from urllib.parse import urlparse
import uuid

import httpx

from jonibox.cloud.command_handler import CommandHandler
from jonibox.cloud.credentials import CredentialsStore, DeviceCredentials
from jonibox.cloud.ota_updater import OtaUpdateError, OtaUpdater
from jonibox.cloud.protocol import (
    ACTION_LOCAL_LIBRARY_INVENTORY,
    ACTION_SYNC_JOB_RESULT,
    ACTION_SYNC_PROGRESS,
    build_installed_albums_inventory,
)
from jonibox.config_manager import ConfigManager, resolve_jonibox_home
from jonibox.library_scanner import Album

logger = logging.getLogger(__name__)

_HANDLED_JOB_TYPES: set[str] = {
    "sync_config",
    "sync_alarms",
    "sync_mascots",
    "reset_progress",
    "reset_stats",
    "download_album",
    "upload_album",
    "ota_update",
    "update_meta",
    "update_cover",
    "delete_album",
}

_MASCOT_SLOT_FILENAMES: dict[str, str] = {
    "idle_day": "idle_mascot_day.jpg",
    "idle_evening": "idle_mascot_evening.jpg",
    "bedtime": "bedtime_mascot.jpg",
    "kiosk": "jonibox_splash_800x480.png",
}

_DOWNLOAD_CHUNK_BYTES: int = 64 * 1024
_DEFAULT_UPLOAD_CHUNK_BYTES: int = 5 * 1024 * 1024
_MAX_FILE_ATTEMPTS: int = 3
_PROGRESS_MIN_INTERVAL_SECONDS: float = 0.5  # max 2 progress events / second
_UNSAFE_SEGMENT_RE = re.compile(r"[^A-Za-z0-9._\-]+")


class SyncJobError(RuntimeError):
    """Structured sync failure carrying a protocol error_code and human-readable message."""

    def __init__(self, error_code: str, message: str) -> None:
        super().__init__(message)
        self.error_code = error_code


def _default_disk_usage(path: str) -> tuple[int, int]:
    """Return (free_bytes, total_bytes) for the filesystem containing path."""
    target = path if os.path.exists(path) else (os.path.dirname(os.path.abspath(path)) or ".")
    usage = shutil.disk_usage(target)
    return int(usage.free), int(usage.total)


def _sanitize_folder_name(raw_name: str, fallback: str) -> str:
    """Return a single-segment safe directory name without path traversal or leading dots."""
    base = os.path.basename(str(raw_name or "").replace("\\", "/").strip())
    cleaned = _UNSAFE_SEGMENT_RE.sub("_", base).strip("._ ")
    if not cleaned:
        cleaned = _UNSAFE_SEGMENT_RE.sub("_", fallback).strip("._ ") or f"album_{uuid.uuid4().hex[:8]}"
    return cleaned[:160]


def _sanitize_file_name(raw_name: str) -> str:
    """Validate and return a single-segment non-hidden filename."""
    clean = os.path.basename(str(raw_name or "").replace("\\", "/").strip())
    if not clean or clean.startswith(".") or ".." in clean:
        raise SyncJobError("INVALID_MANIFEST", f"Unsafe manifest filename: {raw_name!r}")
    return clean


def _compute_sha256(file_path: str) -> str:
    """Compute lowercase hexadecimal SHA-256 digest of a file using streaming reads."""
    digest = hashlib.sha256()
    with open(file_path, "rb") as handle:
        while True:
            chunk = handle.read(_DOWNLOAD_CHUNK_BYTES)
            if not chunk:
                break
            digest.update(chunk)
    return digest.hexdigest()


def _write_json_atomic(target_path: str, data: dict[str, Any]) -> None:
    """Atomically write a JSON file with fsync + os.replace."""
    parent = os.path.dirname(os.path.abspath(target_path))
    os.makedirs(parent, exist_ok=True)
    tmp_path: Optional[str] = None
    try:
        fd, tmp_path = tempfile.mkstemp(prefix=".album_", suffix=".tmp", dir=parent)
        with os.fdopen(fd, "w", encoding="utf-8") as handle:
            json.dump(data, handle, indent=2, ensure_ascii=False)
            handle.write("\n")
            handle.flush()
            os.fsync(handle.fileno())
        os.replace(tmp_path, target_path)
    finally:
        if tmp_path and os.path.exists(tmp_path):
            try:
                os.remove(tmp_path)
            except OSError:
                pass


def _resolve_server_url(path_or_url: str, server_url: str) -> str:
    """Resolve a relative API path or same-origin URL against server_url."""
    raw = str(path_or_url or "").strip()
    base = str(server_url or "").strip().rstrip("/")
    if not raw:
        raise SyncJobError("INVALID_MANIFEST", "Empty download URL in sync manifest.")

    if raw.startswith("/"):
        if not base:
            raise SyncJobError("CONFIG_ERROR", "Cloud server_url is not configured.")
        return f"{base}{raw}"

    parsed = urlparse(raw)
    if parsed.scheme.lower() not in ("http", "https") or not parsed.netloc:
        raise SyncJobError("INVALID_MANIFEST", f"Invalid download URL: {raw}")
    if base:
        base_parsed = urlparse(base)
        if base_parsed.netloc and parsed.netloc.lower() != base_parsed.netloc.lower():
            raise SyncJobError("INVALID_MANIFEST", "Refusing to download sync file from foreign host.")
    return raw


class SyncManager:
    """Fetches and executes queued cloud SyncJobs in priority order."""

    def __init__(
        self,
        config_manager: ConfigManager,
        credentials_store: CredentialsStore,
        command_handler: CommandHandler,
        event_sender: Optional[Callable[[str, dict[str, Any]], bool]] = None,
        http_client_factory: Optional[Callable[[], httpx.Client]] = None,
        disk_usage_provider: Optional[Callable[[str], tuple[int, int]]] = None,
        monotonic_fn: Optional[Callable[[], float]] = None,
        sleep_fn: Optional[Callable[[float], None]] = None,
        on_mascots_updated: Optional[Callable[[], None]] = None,
        home_dir_provider: Optional[Callable[[], str]] = None,
        upload_chunk_bytes: int = _DEFAULT_UPLOAD_CHUNK_BYTES,
        ota_updater: Optional[OtaUpdater] = None,
        ota_restart_callback: Optional[Callable[[], None]] = None,
        ota_restart_delay_seconds: float = 1.5,
    ) -> None:
        self.config_manager = config_manager
        self.credentials_store = credentials_store
        self.command_handler = command_handler
        self.event_sender = event_sender
        self.on_mascots_updated = on_mascots_updated
        self._home_dir_provider = home_dir_provider or resolve_jonibox_home
        self._http_client_factory = http_client_factory or (
            lambda: httpx.Client(timeout=httpx.Timeout(connect=15.0, read=60.0, write=60.0, pool=15.0))
        )
        self._disk_usage_provider = disk_usage_provider or _default_disk_usage
        self._monotonic = monotonic_fn or time.monotonic
        self._sleep = sleep_fn or time.sleep
        self._upload_chunk_bytes = max(1024, int(upload_chunk_bytes))
        self._ota_updater = ota_updater or OtaUpdater(
            http_client_factory=self._http_client_factory,
            disk_usage_provider=self._disk_usage_provider,
            home_dir_provider=self._home_dir_provider,
            monotonic_fn=self._monotonic,
        )
        self._ota_restart_callback = ota_restart_callback
        self._ota_restart_delay_seconds = max(0.0, float(ota_restart_delay_seconds))

        self._run_lock = threading.Lock()
        self._pending_rerun = False
        self._worker_thread: Optional[threading.Thread] = None

    @property
    def _music_dir(self) -> str:
        return self.command_handler.library_scanner.music_dir

    @property
    def _staging_root(self) -> str:
        return os.path.join(self._music_dir, ".staging")

    def trigger_sync(self) -> None:
        """Schedule an asynchronous sync pass without blocking the caller."""
        with self._run_lock:
            if self._worker_thread is not None and self._worker_thread.is_alive():
                self._pending_rerun = True
                return
            self._pending_rerun = False
            self._worker_thread = threading.Thread(
                target=self._worker_loop,
                name="JoniBoxSyncWorker",
                daemon=True,
            )
            self._worker_thread.start()

    def _worker_loop(self) -> None:
        while True:
            try:
                self.sync_pending_jobs()
            except Exception as exc:
                logger.warning("Sync pass failed unexpectedly: %s", exc)

            with self._run_lock:
                if self._pending_rerun:
                    self._pending_rerun = False
                    continue
                self._worker_thread = None
                return

    def sync_pending_jobs(self) -> int:
        """Fetch pending jobs from GET /api/device/sync/jobs and process them in priority order."""
        credentials = self.credentials_store.load()
        if credentials is None:
            return 0

        jobs = self._fetch_jobs(credentials)
        if not jobs:
            return 0

        processed = 0
        for job in jobs:
            job_id = str(job.get("id") or "").strip()
            job_type = str(job.get("job_type") or "").strip().lower()
            album_id = job.get("album_id")
            payload = job.get("payload") if isinstance(job.get("payload"), dict) else {}

            if not job_id or job_type not in _HANDLED_JOB_TYPES:
                logger.debug("Skipping unsupported sync job %s of type '%s'.", job_id, job_type)
                continue

            effective_album_id = str(album_id or payload.get("album_id") or "").strip() or None
            try:
                meta_version, content_version, resolved_album_id = self._execute_job(
                    credentials=credentials,
                    job_id=job_id,
                    job_type=job_type,
                    album_id=effective_album_id,
                    payload=payload,
                )
                self._report_job_result(
                    job_id=job_id,
                    album_id=resolved_album_id or effective_album_id,
                    status="completed",
                    meta_version=meta_version,
                    content_version=content_version,
                )
                processed += 1
                if job_type == "ota_update":
                    # Schedule restart AFTER reporting job completion so the WebSocket frame flushes cleanly.
                    self._schedule_ota_restart()
                    break
            except (SyncJobError, OtaUpdateError) as exc:
                logger.warning("Sync job %s (%s) failed [%s]: %s", job_id, job_type, exc.error_code, exc)
                self._report_job_result(
                    job_id=job_id,
                    album_id=effective_album_id,
                    status="failed",
                    error_code=exc.error_code,
                    error_message=str(exc),
                )
            except Exception as exc:
                logger.warning("Sync job %s (%s) failed: %s", job_id, job_type, exc)
                self._report_job_result(
                    job_id=job_id,
                    album_id=effective_album_id,
                    status="failed",
                    error_code="SYNC_EXECUTION_ERROR",
                    error_message=str(exc),
                )

        return processed

    def _get_server_url(self, credentials: DeviceCredentials) -> str:
        return (
            credentials.server_url or self.config_manager.get_config().cloud.server_url
        ).strip().rstrip("/")

    def _auth_headers(self, credentials: DeviceCredentials) -> dict[str, str]:
        return {"Authorization": f"Bearer {credentials.device_token}"}

    def _fetch_jobs(self, credentials: DeviceCredentials) -> list[dict[str, Any]]:
        url = f"{self._get_server_url(credentials)}/api/device/sync/jobs"
        try:
            with self._http_client_factory() as client:
                response = client.get(url, headers=self._auth_headers(credentials))
                response.raise_for_status()
                body = response.json()
        except (httpx.HTTPError, ValueError) as exc:
            logger.warning("Failed to fetch pending sync jobs from %s: %s", url, exc)
            return []

        if isinstance(body, dict) and isinstance(body.get("jobs"), list):
            return [item for item in body["jobs"] if isinstance(item, dict)]
        if isinstance(body, list):
            return [item for item in body if isinstance(item, dict)]
        return []

    def _fetch_manifest(self, credentials: DeviceCredentials, job_id: str) -> dict[str, Any]:
        url = f"{self._get_server_url(credentials)}/api/device/sync/jobs/{job_id}/manifest"
        try:
            with self._http_client_factory() as client:
                response = client.get(url, headers=self._auth_headers(credentials))
                response.raise_for_status()
                data = response.json()
        except (httpx.HTTPError, ValueError) as exc:
            raise SyncJobError("MANIFEST_ERROR", f"Sync-Manifest konnte nicht geladen werden: {exc}") from exc

        if not isinstance(data, dict):
            raise SyncJobError("MANIFEST_ERROR", "Ungültiges Sync-Manifest vom Server erhalten.")
        return data

    def _execute_job(
        self,
        credentials: DeviceCredentials,
        job_id: str,
        job_type: str,
        album_id: Optional[str],
        payload: dict[str, Any],
    ) -> tuple[Optional[int], Optional[int], Optional[str]]:
        if job_type == "sync_config":
            self.command_handler.apply_config_payload(payload)
            return None, None, album_id
        if job_type == "sync_alarms":
            self.command_handler.apply_alarms_payload(payload)
            return None, None, album_id
        if job_type == "sync_mascots":
            self._execute_sync_mascots(credentials, payload)
            return None, None, album_id
        if job_type == "reset_progress":
            effective_payload = dict(payload)
            if album_id and not effective_payload.get("album_id"):
                effective_payload["album_id"] = album_id
            self.command_handler.reset_album_progress_payload(effective_payload)
            return None, None, album_id
        if job_type == "reset_stats":
            effective_payload = dict(payload)
            if album_id and not effective_payload.get("album_id"):
                effective_payload["album_id"] = album_id
            self.command_handler.reset_album_stats_payload(effective_payload)
            return None, None, album_id
        if job_type == "download_album":
            mv, cv = self._execute_download_album(credentials, job_id, album_id)
            return mv, cv, album_id
        if job_type == "upload_album":
            return self._execute_upload_album(credentials, job_id, payload)
        if job_type == "ota_update":
            self._execute_ota_update(credentials, job_id, payload)
            return None, None, None
        if job_type == "update_meta":
            mv, cv = self._execute_update_meta(credentials, job_id, album_id, payload)
            return mv, cv, album_id
        if job_type == "update_cover":
            mv, cv = self._execute_update_cover(credentials, job_id, album_id)
            return mv, cv, album_id
        if job_type == "delete_album":
            self._execute_delete_album(album_id, payload)
            return None, None, album_id
        return None, None, album_id

    def _execute_download_album(
        self,
        credentials: DeviceCredentials,
        job_id: str,
        album_id: Optional[str],
    ) -> tuple[int, int]:
        manifest = self._fetch_manifest(credentials, job_id)
        effective_album_id = str(manifest.get("album_id") or album_id or "").strip()
        if not effective_album_id:
            raise SyncJobError("INVALID_MANIFEST", "Manifest enthält keine album_id.")

        folder_slug = _sanitize_folder_name(
            str(manifest.get("folder_slug") or effective_album_id),
            fallback=effective_album_id,
        )
        meta_version = max(1, int(manifest.get("meta_version") or 1))
        content_version = max(1, int(manifest.get("content_version") or 1))
        album_json = manifest.get("album_json")
        if not isinstance(album_json, dict):
            raise SyncJobError("INVALID_MANIFEST", "Manifest enthält kein gültiges album_json.")

        raw_files = manifest.get("files") if isinstance(manifest.get("files"), list) else []
        files: list[dict[str, Any]] = [f for f in raw_files if isinstance(f, dict)]
        total_bytes = sum(max(0, int(f.get("size") or 0)) for f in files)
        if total_bytes <= 0:
            total_bytes = max(0, int(manifest.get("total_bytes") or 0))

        os.makedirs(self._music_dir, exist_ok=True)
        staging_dir = os.path.join(self._staging_root, _sanitize_folder_name(effective_album_id, "album"))
        os.makedirs(staging_dir, exist_ok=True)

        # Compute remaining bytes needed (accounting for already-staged files/parts on resume).
        already_staged_bytes = self._measure_staged_bytes(staging_dir, files)
        remaining_bytes = max(0, total_bytes - already_staged_bytes)

        cfg = self.config_manager.get_config()
        min_free_bytes = max(0, int(cfg.cloud.min_free_disk_mb)) * 1024 * 1024
        free_bytes, _ = self._disk_usage_provider(self._music_dir)
        if free_bytes < remaining_bytes + min_free_bytes:
            raise SyncJobError(
                "INSUFFICIENT_STORAGE",
                f"Nicht genügend SD-Speicher frei (benötigt: {remaining_bytes + min_free_bytes} B, frei: {free_bytes} B).",
            )

        progress_state = {"last_emit": 0.0, "last_stage": ""}

        def emit_progress(
            stage: str,
            current_file: str,
            completed_files: int,
            bytes_downloaded: int,
            force: bool = False,
        ) -> None:
            now = self._monotonic()
            pct = 100 if total_bytes == 0 else min(100, int((bytes_downloaded * 100) / max(1, total_bytes)))
            stage_changed = stage != progress_state["last_stage"]
            if (
                not force
                and not stage_changed
                and pct < 100
                and (now - progress_state["last_emit"]) < _PROGRESS_MIN_INTERVAL_SECONDS
            ):
                return
            progress_state["last_emit"] = now
            progress_state["last_stage"] = stage
            self._report_progress(
                job_id=job_id,
                album_id=effective_album_id,
                stage=stage,
                current_file=current_file,
                completed_files=completed_files,
                total_files=len(files),
                bytes_downloaded=min(bytes_downloaded, total_bytes) if total_bytes > 0 else bytes_downloaded,
                bytes_total=total_bytes,
                percent=pct,
            )

        emit_progress("downloading", "", 0, already_staged_bytes, force=True)

        completed_files = 0
        cumulative_bytes = 0
        server_url = self._get_server_url(credentials)
        rate_limit_kbps = max(0, int(cfg.cloud.max_download_rate_kbps))

        with self._http_client_factory() as client:
            for file_entry in files:
                file_name = _sanitize_file_name(str(file_entry.get("name") or ""))
                expected_size = max(0, int(file_entry.get("size") or 0))
                expected_sha = str(file_entry.get("sha256") or "").strip().lower()
                file_url = _resolve_server_url(
                    str(file_entry.get("url") or f"/api/device/files/{effective_album_id}/{file_name}"),
                    server_url,
                )

                downloaded_for_file = self._download_file_verified(
                    client=client,
                    credentials=credentials,
                    url=file_url,
                    staging_dir=staging_dir,
                    file_name=file_name,
                    expected_size=expected_size,
                    expected_sha256=expected_sha,
                    rate_limit_kbps=rate_limit_kbps,
                    on_bytes=lambda file_bytes, fname=file_name, base_bytes=cumulative_bytes, done_count=completed_files: emit_progress(
                        "downloading",
                        fname,
                        done_count,
                        base_bytes + file_bytes,
                        force=False,
                    ),
                )
                cumulative_bytes += downloaded_for_file
                completed_files += 1
                emit_progress("downloading", file_name, completed_files, cumulative_bytes, force=True)

        # Prepare final album.json inside staging directory.
        final_album_json = dict(album_json)
        final_album_json["album_id"] = effective_album_id
        final_album_json["meta_version"] = meta_version
        final_album_json["content_version"] = content_version

        scanner = self.command_handler.library_scanner
        existing = scanner.find_album(effective_album_id)
        target_dir = os.path.join(self._music_dir, folder_slug)

        # Preserve local statistics.json and audiobook progress when updating an existing album.
        if existing is not None and os.path.isdir(existing.path):
            stats_src = os.path.join(existing.path, "statistics.json")
            if os.path.isfile(stats_src):
                shutil.copy2(stats_src, os.path.join(staging_dir, "statistics.json"))
            if existing.audiobook and bool(final_album_json.get("audiobook", False)):
                if int(final_album_json.get("saved_track_index") or 0) == 0 and float(
                    final_album_json.get("saved_time_pos") or 0.0
                ) == 0.0:
                    final_album_json["saved_track_index"] = existing.saved_track_index
                    final_album_json["saved_time_pos"] = existing.saved_time_pos

        _write_json_atomic(os.path.join(staging_dir, "album.json"), final_album_json)

        emit_progress("committing", "album.json", completed_files, total_bytes, force=True)
        self._atomic_commit_staging_dir(staging_dir, target_dir)

        # If album moved folders, clean up old folder path.
        if existing is not None and os.path.normpath(existing.path) != os.path.normpath(target_dir):
            if os.path.isdir(existing.path):
                shutil.rmtree(existing.path, ignore_errors=True)

        self._rescan_library_and_notify()
        return meta_version, content_version

    def _execute_update_meta(
        self,
        credentials: DeviceCredentials,
        job_id: str,
        album_id: Optional[str],
        payload: dict[str, Any],
    ) -> tuple[int, Optional[int]]:
        album_json = payload.get("album_json") if isinstance(payload.get("album_json"), dict) else None
        folder_slug = str(payload.get("folder_slug") or "").strip()
        meta_version = int(payload.get("meta_version") or 1)
        effective_album_id = str(album_id or payload.get("album_id") or "").strip()

        if album_json is None:
            manifest = self._fetch_manifest(credentials, job_id)
            effective_album_id = str(manifest.get("album_id") or effective_album_id).strip()
            folder_slug = str(manifest.get("folder_slug") or folder_slug).strip()
            meta_version = max(1, int(manifest.get("meta_version") or meta_version))
            raw_aj = manifest.get("album_json")
            if isinstance(raw_aj, dict):
                album_json = raw_aj

        if not isinstance(album_json, dict):
            raise SyncJobError("INVALID_MANIFEST", "UpdateMeta enthält kein gültiges album_json.")

        album = self._locate_installed_album(effective_album_id, folder_slug)
        if album is None:
            raise SyncJobError("ALBUM_NOT_FOUND", f"Album {effective_album_id or folder_slug} ist lokal nicht installiert.")

        updated = dict(album_json)
        if effective_album_id:
            updated["album_id"] = effective_album_id
        updated["meta_version"] = max(1, meta_version)
        updated.setdefault("content_version", album.content_version)

        # Preserve local audiobook progress during metadata-only updates (e.g., title/tag rename).
        if album.audiobook and bool(updated.get("audiobook", False)):
            updated["saved_track_index"] = album.saved_track_index
            updated["saved_time_pos"] = album.saved_time_pos

        _write_json_atomic(os.path.join(album.path, "album.json"), updated)
        self._rescan_library_and_notify()
        return max(1, meta_version), None

    def _execute_update_cover(
        self,
        credentials: DeviceCredentials,
        job_id: str,
        album_id: Optional[str],
    ) -> tuple[int, Optional[int]]:
        manifest = self._fetch_manifest(credentials, job_id)
        effective_album_id = str(manifest.get("album_id") or album_id or "").strip()
        folder_slug = str(manifest.get("folder_slug") or "").strip()
        meta_version = max(1, int(manifest.get("meta_version") or 1))

        album = self._locate_installed_album(effective_album_id, folder_slug)
        if album is None:
            raise SyncJobError("ALBUM_NOT_FOUND", f"Album {effective_album_id or folder_slug} ist lokal nicht installiert.")

        raw_files = manifest.get("files") if isinstance(manifest.get("files"), list) else []
        cover_entry = next(
            (f for f in raw_files if isinstance(f, dict) and str(f.get("name") or "").lower() == "cover.jpg"),
            None,
        )
        if cover_entry is None:
            raise SyncJobError("INVALID_MANIFEST", "UpdateCover-Manifest enthält keine cover.jpg.")

        staging_dir = os.path.join(
            self._staging_root,
            f"{_sanitize_folder_name(effective_album_id or folder_slug, 'cover')}_cover",
        )
        os.makedirs(staging_dir, exist_ok=True)

        try:
            server_url = self._get_server_url(credentials)
            file_url = _resolve_server_url(
                str(cover_entry.get("url") or f"/api/device/files/{effective_album_id}/cover.jpg"),
                server_url,
            )
            with self._http_client_factory() as client:
                self._download_file_verified(
                    client=client,
                    credentials=credentials,
                    url=file_url,
                    staging_dir=staging_dir,
                    file_name="cover.jpg",
                    expected_size=max(0, int(cover_entry.get("size") or 0)),
                    expected_sha256=str(cover_entry.get("sha256") or "").strip().lower(),
                    rate_limit_kbps=0,
                    on_bytes=None,
                )

            staged_cover = os.path.join(staging_dir, "cover.jpg")
            target_cover = os.path.join(album.path, "cover.jpg")
            tmp_in_album = os.path.join(album.path, f".cover_{uuid.uuid4().hex}.tmp")
            shutil.copy2(staged_cover, tmp_in_album)
            os.replace(tmp_in_album, target_cover)

            for old_name in ("cover.png", "folder.jpg", "Cover.jpg"):
                if old_name != "cover.jpg":
                    old_path = os.path.join(album.path, old_name)
                    if os.path.isfile(old_path) and os.path.normcase(old_path) != os.path.normcase(target_cover):
                        try:
                            os.remove(old_path)
                        except OSError:
                            pass

            # Update meta_version in local album.json if present.
            manifest_path = os.path.join(album.path, "album.json")
            if os.path.isfile(manifest_path):
                try:
                    with open(manifest_path, "r", encoding="utf-8") as handle:
                        local_data = json.load(handle)
                    if isinstance(local_data, dict):
                        local_data["meta_version"] = meta_version
                        _write_json_atomic(manifest_path, local_data)
                except (OSError, json.JSONDecodeError):
                    pass
        finally:
            shutil.rmtree(staging_dir, ignore_errors=True)

        self._rescan_library_and_notify()
        return meta_version, None

    def _execute_delete_album(self, album_id: Optional[str], payload: dict[str, Any]) -> None:
        effective_album_id = str(album_id or payload.get("album_id") or "").strip()
        folder_slug = str(payload.get("folder_slug") or "").strip()

        album = self._locate_installed_album(effective_album_id, folder_slug)
        target_path: Optional[str] = album.path if album is not None else None

        if target_path is None and folder_slug:
            candidate = os.path.join(self._music_dir, _sanitize_folder_name(folder_slug, "album"))
            if os.path.isdir(candidate):
                target_path = candidate

        # Stop active playback if this album is currently playing on the JoniBox.
        state_machine = self.command_handler.state_machine
        if hasattr(state_machine, "stop_album_if_active"):
            state_machine.stop_album_if_active(album_id=effective_album_id, album_path=target_path)

        if target_path and os.path.isdir(target_path):
            shutil.rmtree(target_path, ignore_errors=False)

        if effective_album_id:
            leftover_staging = os.path.join(
                self._staging_root,
                _sanitize_folder_name(effective_album_id, "album"),
            )
            if os.path.isdir(leftover_staging):
                shutil.rmtree(leftover_staging, ignore_errors=True)

        self._rescan_library_and_notify()

    def _execute_sync_mascots(
        self,
        credentials: DeviceCredentials,
        payload: dict[str, Any],
    ) -> None:
        raw_files = payload.get("files") if isinstance(payload.get("files"), list) else []
        files = [entry for entry in raw_files if isinstance(entry, dict)]
        if not files:
            return

        home_dir = self._home_dir_provider()
        server_url = self._get_server_url(credentials)
        staging_dir = os.path.join(self._staging_root, "_mascots")
        os.makedirs(staging_dir, exist_ok=True)

        updated_any = False
        try:
            with self._http_client_factory() as client:
                for entry in files:
                    slot = str(entry.get("slot") or "").strip().lower()
                    if slot not in _MASCOT_SLOT_FILENAMES:
                        logger.debug("Skipping unknown mascot slot '%s'.", slot)
                        continue

                    target_paths = self._resolve_mascot_target_paths(slot, home_dir)
                    if not target_paths:
                        continue

                    expected_sha = str(entry.get("sha256") or "").strip().lower()
                    expected_size = max(0, int(entry.get("size") or 0))
                    primary_target = target_paths[0]

                    # Skip download if all targets already match the desired SHA-256 digest.
                    if expected_sha and all(
                        os.path.isfile(p) and _compute_sha256(p) == expected_sha
                        for p in target_paths
                    ):
                        continue

                    stage_name = _MASCOT_SLOT_FILENAMES[slot]
                    file_url = _resolve_server_url(
                        str(entry.get("url") or f"/api/device/mascots/{slot}"),
                        server_url,
                    )

                    self._download_file_verified(
                        client=client,
                        credentials=credentials,
                        url=file_url,
                        staging_dir=staging_dir,
                        file_name=stage_name,
                        expected_size=expected_size,
                        expected_sha256=expected_sha,
                        rate_limit_kbps=0,
                        on_bytes=None,
                    )

                    staged_file = os.path.join(staging_dir, stage_name)
                    for target_path in target_paths:
                        self._install_file_atomic(staged_file, target_path)

                    if slot == "kiosk":
                        self._try_update_plymouth_splash(primary_target)

                    updated_any = True
                    logger.info("Synced mascot slot '%s' to %s", slot, primary_target)
        finally:
            shutil.rmtree(staging_dir, ignore_errors=True)

        if updated_any and self.on_mascots_updated is not None:
            try:
                self.on_mascots_updated()
            except Exception as exc:
                logger.warning("Failed to trigger live mascot UI reload: %s", exc)

    def _resolve_mascot_target_paths(self, slot: str, home_dir: str) -> list[str]:
        if slot == "kiosk":
            assets_dir = os.path.join(home_dir, "assets")
            return [
                os.path.join(assets_dir, "jonibox_splash_800x480.png"),
                os.path.join(assets_dir, "jonibox_splash.png"),
            ]

        filename = _MASCOT_SLOT_FILENAMES.get(slot)
        if not filename:
            return []

        targets = [os.path.join(self._music_dir, filename)]
        home_music_target = os.path.join(home_dir, "music", filename)
        if os.path.normpath(home_music_target) != os.path.normpath(targets[0]):
            targets.append(home_music_target)
        return targets

    @staticmethod
    def _install_file_atomic(source_path: str, target_path: str) -> None:
        parent = os.path.dirname(os.path.abspath(target_path))
        os.makedirs(parent, exist_ok=True)
        tmp_path = os.path.join(parent, f".{os.path.basename(target_path)}.{uuid.uuid4().hex}.tmp")
        try:
            shutil.copy2(source_path, tmp_path)
            os.replace(tmp_path, target_path)
        finally:
            if os.path.exists(tmp_path):
                try:
                    os.remove(tmp_path)
                except OSError:
                    pass

    @staticmethod
    def _try_update_plymouth_splash(splash_path: str) -> None:
        """Best-effort update of the system Plymouth splash file if writable on Linux."""
        if os.name != "posix":
            return
        plymouth_target = "/usr/share/plymouth/themes/jonibox/splash.png"
        if not os.path.isdir(os.path.dirname(plymouth_target)):
            return
        try:
            if os.access(plymouth_target, os.W_OK) or os.access(os.path.dirname(plymouth_target), os.W_OK):
                SyncManager._install_file_atomic(splash_path, plymouth_target)
        except OSError as exc:
            logger.debug("Skipping Plymouth splash update (%s): %s", plymouth_target, exc)

    def _locate_installed_album(self, album_id: str, folder_slug: str) -> Optional[Album]:
        scanner = self.command_handler.library_scanner
        if album_id:
            found = scanner.find_album(album_id)
            if found is not None:
                return found
        if folder_slug:
            found = scanner.find_album(folder_slug)
            if found is not None:
                return found
        return None

    def _measure_staged_bytes(self, staging_dir: str, files: list[dict[str, Any]]) -> int:
        total = 0
        for entry in files:
            try:
                fname = _sanitize_file_name(str(entry.get("name") or ""))
            except SyncJobError:
                continue
            final_path = os.path.join(staging_dir, fname)
            part_path = f"{final_path}.part"
            if os.path.isfile(final_path):
                total += os.path.getsize(final_path)
            elif os.path.isfile(part_path):
                total += os.path.getsize(part_path)
        return total

    def _download_file_verified(
        self,
        client: httpx.Client,
        credentials: DeviceCredentials,
        url: str,
        staging_dir: str,
        file_name: str,
        expected_size: int,
        expected_sha256: str,
        rate_limit_kbps: int,
        on_bytes: Optional[Callable[[int], None]],
    ) -> int:
        final_path = os.path.join(staging_dir, file_name)
        part_path = f"{final_path}.part"

        # Fast-path: already verified complete file sitting in staging from a previous interrupted job.
        if os.path.isfile(final_path):
            if not expected_sha256 or _compute_sha256(final_path) == expected_sha256:
                size_on_disk = os.path.getsize(final_path)
                if on_bytes is not None:
                    on_bytes(size_on_disk)
                return size_on_disk
            os.remove(final_path)

        last_error: Optional[SyncJobError] = None
        for attempt in range(1, _MAX_FILE_ATTEMPTS + 1):
            existing_size = os.path.getsize(part_path) if os.path.isfile(part_path) else 0
            if expected_size > 0 and existing_size > expected_size:
                os.remove(part_path)
                existing_size = 0
            elif expected_size > 0 and existing_size == expected_size:
                if not expected_sha256 or _compute_sha256(part_path) == expected_sha256:
                    os.replace(part_path, final_path)
                    if on_bytes is not None:
                        on_bytes(expected_size)
                    return expected_size
                os.remove(part_path)
                existing_size = 0

            headers = self._auth_headers(credentials)
            if existing_size > 0:
                headers["Range"] = f"bytes={existing_size}-"

            try:
                with client.stream("GET", url, headers=headers) as response:
                    if response.status_code == 416:
                        if os.path.isfile(part_path):
                            os.remove(part_path)
                        last_error = SyncJobError("DOWNLOAD_ERROR", f"Range nicht erfüllbar für {file_name}.")
                        continue

                    response.raise_for_status()
                    is_partial = response.status_code == 206 and existing_size > 0
                    write_mode = "ab" if is_partial else "wb"
                    file_bytes = existing_size if is_partial else 0
                    chunk_window_start = self._monotonic()
                    window_bytes = 0

                    with open(part_path, write_mode) as handle:
                        for chunk in response.iter_bytes(chunk_size=_DOWNLOAD_CHUNK_BYTES):
                            if not chunk:
                                continue
                            handle.write(chunk)
                            file_bytes += len(chunk)
                            window_bytes += len(chunk)

                            if rate_limit_kbps > 0:
                                expected_elapsed = window_bytes / float(rate_limit_kbps * 1024)
                                actual_elapsed = self._monotonic() - chunk_window_start
                                if expected_elapsed > actual_elapsed:
                                    self._sleep(expected_elapsed - actual_elapsed)

                            if on_bytes is not None:
                                on_bytes(file_bytes)
                        handle.flush()
            except httpx.HTTPError as exc:
                last_error = SyncJobError("DOWNLOAD_ERROR", f"Download-Fehler bei {file_name}: {exc}")
                logger.warning("Download attempt %d/%d failed for %s: %s", attempt, _MAX_FILE_ATTEMPTS, file_name, exc)
                continue

            if expected_sha256:
                actual_sha = _compute_sha256(part_path)
                if actual_sha != expected_sha256:
                    logger.warning(
                        "SHA-256 mismatch for %s (attempt %d/%d): expected=%s actual=%s",
                        file_name,
                        attempt,
                        _MAX_FILE_ATTEMPTS,
                        expected_sha256,
                        actual_sha,
                    )
                    if os.path.isfile(part_path):
                        os.remove(part_path)
                    last_error = SyncJobError(
                        "CHECKSUM_MISMATCH",
                        f"Prüfsummenfehler (SHA-256) bei Datei {file_name}.",
                    )
                    continue

            final_size = os.path.getsize(part_path)
            os.replace(part_path, final_path)
            if on_bytes is not None:
                on_bytes(final_size)
            return final_size

        raise last_error or SyncJobError("DOWNLOAD_ERROR", f"Datei {file_name} konnte nicht geladen werden.")

    def _atomic_commit_staging_dir(self, staging_dir: str, target_dir: str) -> None:
        """Atomically move a staged album folder into music_dir, preserving rollback safety."""
        backup_dir: Optional[str] = None
        if os.path.exists(target_dir):
            os.makedirs(self._staging_root, exist_ok=True)
            backup_dir = os.path.join(self._staging_root, f".backup_{uuid.uuid4().hex}")
            os.replace(target_dir, backup_dir)

        try:
            os.replace(staging_dir, target_dir)
        except OSError:
            if backup_dir and os.path.exists(backup_dir) and not os.path.exists(target_dir):
                try:
                    os.replace(backup_dir, target_dir)
                except OSError:
                    pass
            raise
        else:
            if backup_dir and os.path.exists(backup_dir):
                shutil.rmtree(backup_dir, ignore_errors=True)

    def _execute_upload_album(
        self,
        credentials: DeviceCredentials,
        job_id: str,
        payload: dict[str, Any],
    ) -> tuple[int, int, str]:
        """Upload a locally stored album, audiobook, or web radio from this Pi into the Cloud library."""
        folder = str(payload.get("folder") or "").strip()
        if not folder:
            raise SyncJobError("INVALID_PAYLOAD", "Upload-Auftrag enthält keinen Ordnernamen.")

        import_tag_id = bool(payload.get("import_tag_id", True))
        scanner = self.command_handler.library_scanner
        albums_by_folder = scanner.get_albums_by_folder()
        album = albums_by_folder.get(folder)
        if album is None:
            album = scanner.find_album(folder)
        if album is None:
            raise SyncJobError("ALBUM_NOT_FOUND", f"Lokales Medium '{folder}' wurde auf der Box nicht gefunden.")

        upload_files: list[tuple[str, str, int]] = []
        if not album.is_radio:
            for file_path in album.files:
                if os.path.isfile(file_path):
                    upload_files.append((os.path.basename(file_path), file_path, os.path.getsize(file_path)))
            if not upload_files:
                raise SyncJobError("ALBUM_EMPTY", f"Album '{album.titel}' enthält keine Audiodateien.")

        if album.cover and os.path.isfile(album.cover):
            cover_ext = os.path.splitext(album.cover)[1].lower() or ".jpg"
            if cover_ext not in (".jpg", ".jpeg", ".png", ".webp"):
                cover_ext = ".jpg"
            upload_files.append((f"cover{cover_ext}", album.cover, os.path.getsize(album.cover)))

        chunk_size = self._upload_chunk_bytes
        file_descriptors: list[dict[str, Any]] = []
        total_bytes = 0
        for upload_name, _full_path, size in upload_files:
            chunk_count = max(1, (size + chunk_size - 1) // chunk_size)
            file_descriptors.append(
                {
                    "name": upload_name,
                    "size": size,
                    "chunk_count": chunk_count,
                }
            )
            total_bytes += size

        server_url = self._get_server_url(credentials)
        headers = self._auth_headers(credentials)
        progress_state = {"last_emit": 0.0, "last_stage": ""}

        def emit_progress(
            stage: str,
            current_file: str,
            completed_files: int,
            bytes_sent: int,
            force: bool = False,
        ) -> None:
            now = self._monotonic()
            pct = 100 if total_bytes == 0 else min(100, int((bytes_sent * 100) / max(1, total_bytes)))
            stage_changed = stage != progress_state["last_stage"]
            if (
                not force
                and not stage_changed
                and pct < 100
                and (now - progress_state["last_emit"]) < _PROGRESS_MIN_INTERVAL_SECONDS
            ):
                return
            progress_state["last_emit"] = now
            progress_state["last_stage"] = stage
            self._report_progress(
                job_id=job_id,
                album_id="",
                stage=stage,
                current_file=current_file,
                completed_files=completed_files,
                total_files=len(upload_files),
                bytes_downloaded=min(bytes_sent, total_bytes) if total_bytes > 0 else bytes_sent,
                bytes_total=total_bytes,
                percent=pct,
            )

        emit_progress("uploading", "", 0, 0, force=True)

        with self._http_client_factory() as client:
            init_url = f"{server_url}/api/device/import/init"
            init_body = {
                "job_id": job_id,
                "folder": folder,
                "media_type": "radio" if album.is_radio else "album",
                "files": file_descriptors,
            }
            try:
                init_resp = client.post(init_url, headers=headers, json=init_body)
            except httpx.HTTPError as exc:
                raise SyncJobError("UPLOAD_INIT_ERROR", f"Import-Upload konnte nicht gestartet werden: {exc}") from exc

            if init_resp.status_code >= 400:
                err_msg = self._extract_http_error(init_resp, "Import-Upload abgelehnt.")
                err_code = "QUOTA_EXCEEDED" if init_resp.status_code == 409 else "UPLOAD_INIT_ERROR"
                raise SyncJobError(err_code, err_msg)

            try:
                init_data = init_resp.json()
            except ValueError as exc:
                raise SyncJobError("UPLOAD_INIT_ERROR", "Ungültige Serverantwort beim Starten des Imports.") from exc

            session_id = str(init_data.get("session_id") or "").strip()
            if not session_id:
                raise SyncJobError("UPLOAD_INIT_ERROR", "Server hat keine gültige session_id zurückgegeben.")

            completed_files = 0
            cumulative_bytes = 0
            try:
                for file_idx, (upload_name, full_path, size) in enumerate(upload_files):
                    expected_chunks = int(file_descriptors[file_idx]["chunk_count"])
                    with open(full_path, "rb") as handle:
                        for chunk_idx in range(expected_chunks):
                            chunk_data = handle.read(chunk_size)
                            if size == 0 and chunk_idx == 0:
                                chunk_data = b""
                            chunk_url = (
                                f"{server_url}/api/device/import/{session_id}/files/{file_idx}/chunks/{chunk_idx}"
                            )
                            self._upload_chunk_with_retries(client, chunk_url, headers, chunk_data, upload_name)
                            cumulative_bytes += len(chunk_data)
                            emit_progress("uploading", upload_name, completed_files, cumulative_bytes, force=False)

                    completed_files += 1
                    emit_progress("uploading", upload_name, completed_files, cumulative_bytes, force=True)

                local_stats: Optional[dict[str, Any]] = None
                stats_path = os.path.join(album.path, "statistics.json")
                if os.path.isfile(stats_path):
                    try:
                        with open(stats_path, "r", encoding="utf-8") as stats_handle:
                            parsed_stats = json.load(stats_handle)
                        if isinstance(parsed_stats, dict):
                            local_stats = parsed_stats
                    except (OSError, json.JSONDecodeError):
                        local_stats = None

                emit_progress("committing", "album.json", completed_files, total_bytes, force=True)

                commit_url = f"{server_url}/api/device/import/{session_id}/commit"
                commit_body: dict[str, Any] = {
                    "job_id": job_id,
                    "folder": folder,
                    "title": album.titel,
                    "artist": album.interpret,
                    "media_type": "radio" if album.is_radio else "album",
                    "audiobook": bool(album.audiobook) and not album.is_radio,
                    "tag_id": album.tag_id,
                    "import_tag_id": import_tag_id,
                    "saved_track_index": album.saved_track_index,
                    "saved_time_pos": album.saved_time_pos,
                    "stream_url": album.stream_url,
                    "stations": [s.to_dict() for s in album.stations] if album.is_radio else [],
                    "tracks": [t.to_dict() for t in album.tracks] if not album.is_radio else [],
                    "stats": local_stats,
                }
                try:
                    commit_resp = client.post(commit_url, headers=headers, json=commit_body)
                except httpx.HTTPError as exc:
                    raise SyncJobError("UPLOAD_COMMIT_ERROR", f"Import-Abschluss fehlgeschlagen: {exc}") from exc

                if commit_resp.status_code >= 400:
                    err_msg = self._extract_http_error(commit_resp, "Import konnte nicht abgeschlossen werden.")
                    err_code = "QUOTA_EXCEEDED" if commit_resp.status_code == 409 else "UPLOAD_COMMIT_ERROR"
                    raise SyncJobError(err_code, err_msg)

                try:
                    commit_data = commit_resp.json()
                except ValueError as exc:
                    raise SyncJobError("UPLOAD_COMMIT_ERROR", "Ungültige Antwort beim Import-Abschluss.") from exc
            except Exception:
                # Best-effort cleanup of the server upload session to release reserved cloud quota immediately.
                try:
                    client.delete(f"{server_url}/api/device/import/{session_id}", headers=headers)
                except Exception:
                    pass
                raise

        new_album_id = str(commit_data.get("album_id") or "").strip()
        if not new_album_id:
            raise SyncJobError("UPLOAD_COMMIT_ERROR", "Server hat keine neue album_id zurückgegeben.")

        meta_version = max(1, int(commit_data.get("meta_version") or 1))
        content_version = max(1, int(commit_data.get("content_version") or 1))
        effective_tag_id = commit_data.get("tag_id")

        # Update local album.json atomically so this box is linked to the new household album_id.
        manifest_path = os.path.join(album.path, "album.json")
        local_data: dict[str, Any] = {}
        if os.path.isfile(manifest_path):
            try:
                with open(manifest_path, "r", encoding="utf-8") as handle:
                    parsed = json.load(handle)
                if isinstance(parsed, dict):
                    local_data = parsed
            except (OSError, json.JSONDecodeError):
                local_data = {}

        local_data.setdefault("titel", album.titel)
        local_data.setdefault("interpret", album.interpret)
        if album.is_radio:
            local_data["type"] = "radio"
        else:
            local_data.setdefault("audiobook", bool(album.audiobook))
        local_data["album_id"] = new_album_id
        local_data["meta_version"] = meta_version
        local_data["content_version"] = content_version
        if import_tag_id and isinstance(effective_tag_id, str):
            local_data["tag_id"] = effective_tag_id
        _write_json_atomic(manifest_path, local_data)

        self._rescan_library_and_notify()
        return meta_version, content_version, new_album_id

    @staticmethod
    def _extract_http_error(response: httpx.Response, fallback: str) -> str:
        try:
            body = response.json()
            if isinstance(body, dict):
                msg = str(body.get("error") or body.get("message") or "").strip()
                if msg:
                    return msg
        except ValueError:
            pass
        return f"{fallback} (HTTP {response.status_code})"

    def _upload_chunk_with_retries(
        self,
        client: httpx.Client,
        url: str,
        headers: dict[str, str],
        chunk_data: bytes,
        file_name: str,
    ) -> None:
        last_error: Optional[SyncJobError] = None
        put_headers = dict(headers)
        put_headers["Content-Type"] = "application/octet-stream"
        for attempt in range(1, _MAX_FILE_ATTEMPTS + 1):
            try:
                response = client.put(url, headers=put_headers, content=chunk_data)
                if response.status_code >= 400:
                    err_msg = self._extract_http_error(response, f"Upload-Fehler bei {file_name}.")
                    if 400 <= response.status_code < 500 and response.status_code != 408 and response.status_code != 429:
                        raise SyncJobError("UPLOAD_CHUNK_ERROR", err_msg)
                    last_error = SyncJobError("UPLOAD_CHUNK_ERROR", err_msg)
                    continue
                return
            except httpx.HTTPError as exc:
                last_error = SyncJobError("UPLOAD_CHUNK_ERROR", f"Upload-Fehler bei {file_name}: {exc}")
                logger.warning("Upload attempt %d/%d failed for %s: %s", attempt, _MAX_FILE_ATTEMPTS, file_name, exc)
                continue
        raise last_error or SyncJobError("UPLOAD_CHUNK_ERROR", f"Datei {file_name} konnte nicht hochgeladen werden.")

    def _execute_ota_update(
        self,
        credentials: DeviceCredentials,
        job_id: str,
        payload: dict[str, Any],
    ) -> None:
        target_version = str(payload.get("target_version") or "").strip() or "unknown"
        expected_sha = str(payload.get("sha256") or "").strip().lower()
        expected_size = max(0, int(payload.get("size_bytes") or 0))
        download_url = str(payload.get("download_url") or "/api/setup/bundle.tar.gz").strip()
        server_url = self._get_server_url(credentials)

        def on_progress(
            stage: str,
            current_file: str,
            bytes_done: int,
            bytes_total: int,
            percent: int,
            _force: bool,
        ) -> None:
            self._report_progress(
                job_id=job_id,
                album_id="",
                stage=stage,
                current_file=current_file,
                completed_files=1 if percent >= 100 else 0,
                total_files=1,
                bytes_downloaded=bytes_done,
                bytes_total=bytes_total,
                percent=percent,
            )

        self._ota_updater.apply_update(
            credentials=credentials,
            server_url=server_url,
            job_id=job_id,
            target_version=target_version,
            expected_sha256=expected_sha,
            expected_size_bytes=expected_size,
            download_url=download_url,
            on_progress=on_progress,
        )

    def _schedule_ota_restart(self) -> None:
        def _restart() -> None:
            if self._ota_restart_callback is not None:
                self._ota_restart_callback()
                return
            if os.name != "posix":
                logger.info("Skipping systemd OTA restart on non-POSIX host.")
                return
            logger.info("Restarting jonibox.service after successful OTA update...")
            try:
                res = subprocess.run(
                    ["sudo", "-n", "/usr/bin/systemctl", "restart", "jonibox.service"],
                    stdout=subprocess.DEVNULL,
                    stderr=subprocess.DEVNULL,
                    check=False,
                    timeout=10,
                )
                if res.returncode != 0:
                    subprocess.Popen(
                        ["sudo", "-n", "systemctl", "restart", "jonibox.service"],
                        stdout=subprocess.DEVNULL,
                        stderr=subprocess.DEVNULL,
                        start_new_session=True,
                    )
            except OSError as exc:
                logger.warning("Failed to invoke systemctl restart after OTA update: %s", exc)

        if self._ota_restart_delay_seconds <= 0.0:
            _restart()
        else:
            timer = threading.Timer(self._ota_restart_delay_seconds, _restart)
            timer.daemon = True
            timer.start()

    def _rescan_library_and_notify(self) -> None:
        self.command_handler.library_scanner.scan()
        self.command_handler.state_machine.on_library_rescanned()
        self._emit_local_library_inventory()

    def _emit_local_library_inventory(self) -> None:
        if self.event_sender is None:
            return
        try:
            installed = build_installed_albums_inventory(self.command_handler.library_scanner)
            self.event_sender(ACTION_LOCAL_LIBRARY_INVENTORY, {"installed_albums": installed})
        except Exception as exc:
            logger.debug("Failed to emit local library inventory: %s", exc)

    def _report_progress(
        self,
        job_id: str,
        album_id: str,
        stage: str,
        current_file: str,
        completed_files: int,
        total_files: int,
        bytes_downloaded: int,
        bytes_total: int,
        percent: int,
    ) -> None:
        if self.event_sender is None:
            return
        self.event_sender(
            ACTION_SYNC_PROGRESS,
            {
                "job_id": job_id,
                "album_id": album_id,
                "stage": stage,
                "current_file": current_file,
                "completed_files": completed_files,
                "total_files": total_files,
                "bytes_downloaded": bytes_downloaded,
                "bytes_total": bytes_total,
                "percent": percent,
            },
        )

    def _report_job_result(
        self,
        job_id: str,
        album_id: Optional[str],
        status: str,
        error_code: Optional[str] = None,
        error_message: Optional[str] = None,
        meta_version: Optional[int] = None,
        content_version: Optional[int] = None,
    ) -> None:
        if self.event_sender is None:
            return
        payload: dict[str, Any] = {
            "job_id": job_id,
            "album_id": album_id,
            "status": status,
            "error_code": error_code,
            "error_message": error_message,
        }
        if meta_version is not None:
            payload["meta_version"] = meta_version
        if content_version is not None:
            payload["content_version"] = content_version
        self.event_sender(ACTION_SYNC_JOB_RESULT, payload)
