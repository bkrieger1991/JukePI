"""Cloud sync job runner (Part 1: SyncConfig, SyncAlarms, ResetProgress, ResetStats)."""

import logging
import threading
from typing import Any, Callable, Optional

import httpx

from jonibox.cloud.command_handler import CommandHandler
from jonibox.cloud.credentials import CredentialsStore, DeviceCredentials
from jonibox.cloud.protocol import ACTION_SYNC_JOB_RESULT
from jonibox.config_manager import ConfigManager

logger = logging.getLogger(__name__)

_HANDLED_PART1_JOB_TYPES: set[str] = {
    "sync_config",
    "sync_alarms",
    "reset_progress",
    "reset_stats",
}


class SyncManager:
    """Fetches and executes queued cloud SyncJobs in priority order."""

    def __init__(
        self,
        config_manager: ConfigManager,
        credentials_store: CredentialsStore,
        command_handler: CommandHandler,
        event_sender: Optional[Callable[[str, dict[str, Any]], bool]] = None,
        http_client_factory: Optional[Callable[[], httpx.Client]] = None,
    ) -> None:
        self.config_manager = config_manager
        self.credentials_store = credentials_store
        self.command_handler = command_handler
        self.event_sender = event_sender
        self._http_client_factory = http_client_factory or (lambda: httpx.Client(timeout=20.0))

        self._run_lock = threading.Lock()
        self._pending_rerun = False
        self._worker_thread: Optional[threading.Thread] = None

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
        """Fetch pending jobs from GET /api/device/sync/jobs and process supported ones."""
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

            if not job_id or job_type not in _HANDLED_PART1_JOB_TYPES:
                logger.debug("Skipping sync job %s of type '%s' in Part 1 runner.", job_id, job_type)
                continue

            try:
                self._execute_job(job_type, album_id, payload)
                self._report_job_result(
                    job_id=job_id,
                    album_id=album_id,
                    status="completed",
                )
                processed += 1
            except Exception as exc:
                logger.warning("Sync job %s (%s) failed: %s", job_id, job_type, exc)
                self._report_job_result(
                    job_id=job_id,
                    album_id=album_id,
                    status="failed",
                    error_code="SYNC_EXECUTION_ERROR",
                    error_message=str(exc),
                )

        return processed

    def _fetch_jobs(self, credentials: DeviceCredentials) -> list[dict[str, Any]]:
        server_url = (
            credentials.server_url or self.config_manager.get_config().cloud.server_url
        ).strip().rstrip("/")
        url = f"{server_url}/api/device/sync/jobs"
        headers = {"Authorization": f"Bearer {credentials.device_token}"}

        try:
            with self._http_client_factory() as client:
                response = client.get(url, headers=headers)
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

    def _execute_job(
        self,
        job_type: str,
        album_id: Optional[str],
        payload: dict[str, Any],
    ) -> None:
        if job_type == "sync_config":
            self.command_handler.apply_config_payload(payload)
        elif job_type == "sync_alarms":
            self.command_handler.apply_alarms_payload(payload)
        elif job_type == "reset_progress":
            effective_payload = dict(payload)
            if album_id and not effective_payload.get("album_id"):
                effective_payload["album_id"] = album_id
            self.command_handler.reset_album_progress_payload(effective_payload)
        elif job_type == "reset_stats":
            effective_payload = dict(payload)
            if album_id and not effective_payload.get("album_id"):
                effective_payload["album_id"] = album_id
            self.command_handler.reset_album_stats_payload(effective_payload)

    def _report_job_result(
        self,
        job_id: str,
        album_id: Optional[str],
        status: str,
        error_code: Optional[str] = None,
        error_message: Optional[str] = None,
    ) -> None:
        if self.event_sender is None:
            return
        self.event_sender(
            ACTION_SYNC_JOB_RESULT,
            {
                "job_id": job_id,
                "album_id": album_id,
                "status": status,
                "error_code": error_code,
                "error_message": error_message,
            },
        )
