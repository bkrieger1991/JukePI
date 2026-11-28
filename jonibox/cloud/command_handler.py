"""Dispatches Cloud -> Pi COMMAND envelopes onto JoniBox subsystems."""

import logging
import os
import re
import subprocess
import threading
from typing import Any, Callable, Optional
from urllib.parse import urlparse

import httpx

from jonibox.alarm_manager import AlarmManager
from jonibox.announcement_manager import (
    ALLOWED_AUDIO_EXTENSIONS,
    DEFAULT_TTS_ICON,
    DEFAULT_VOICE_ICON,
    MAX_AUDIO_UPLOAD_BYTES,
    AnnouncementManager,
)
from jonibox.cloud.credentials import CredentialsStore
from jonibox.cloud.protocol import (
    ACTION_ALARM_DISMISS,
    ACTION_ALARM_SNOOZE,
    ACTION_ALARM_TEST,
    ACTION_ANNOUNCE_AUDIO,
    ACTION_ANNOUNCE_DISMISS,
    ACTION_ANNOUNCE_TTS,
    ACTION_APPLY_ALARMS,
    ACTION_APPLY_CONFIG,
    ACTION_LOCAL_LIBRARY_INVENTORY,
    ACTION_RESCAN_LIBRARY,
    ACTION_RESET_ALBUM_PROGRESS,
    ACTION_RESET_ALBUM_STATS,
    ACTION_SET_VOLUME,
    ACTION_STATISTICS_DELTA,
    ACTION_STATUS_SNAPSHOT,
    ACTION_SYNC_WAKEUP,
    ACTION_SYSTEM_REBOOT,
    ACTION_SYSTEM_RESTART_PLAYER,
    ACTION_SYSTEM_SHUTDOWN,
    CloudEnvelope,
    build_installed_albums_inventory,
)
from jonibox.config_manager import ConfigManager
from jonibox.library_scanner import LibraryScanner
from jonibox.state_machine import StateMachine

logger = logging.getLogger(__name__)

_CONTENT_TYPE_TO_EXT: dict[str, str] = {
    "audio/webm": ".webm",
    "video/webm": ".webm",
    "audio/ogg": ".ogg",
    "application/ogg": ".ogg",
    "audio/mp4": ".m4a",
    "audio/m4a": ".m4a",
    "audio/x-m4a": ".m4a",
    "audio/aac": ".m4a",
    "audio/mpeg": ".mp3",
    "audio/mp3": ".mp3",
    "audio/wav": ".wav",
    "audio/x-wav": ".wav",
    "audio/wave": ".wav",
}
_CONTENT_DISPOSITION_FILENAME_RE = re.compile(r'filename="?([^";\r\n]+)"?', re.IGNORECASE)


def _infer_audio_filename(
    payload_filename: Optional[str],
    content_disposition: Optional[str],
    content_type: Optional[str],
    blob_id: str,
) -> str:
    """Resolve a safe filename with a supported audio extension for AnnouncementManager."""
    candidates: list[str] = []
    if payload_filename:
        candidates.append(os.path.basename(str(payload_filename).strip()))
    if content_disposition:
        match = _CONTENT_DISPOSITION_FILENAME_RE.search(content_disposition)
        if match:
            candidates.append(os.path.basename(match.group(1).strip()))

    for candidate in candidates:
        ext = os.path.splitext(candidate)[1].lower()
        if ext in ALLOWED_AUDIO_EXTENSIONS:
            return candidate

    mime = str(content_type or "").split(";")[0].strip().lower()
    ext = _CONTENT_TYPE_TO_EXT.get(mime, "")
    if ext in ALLOWED_AUDIO_EXTENSIONS:
        safe_id = "".join(ch for ch in blob_id if ch.isalnum() or ch in ("-", "_")) or "voice"
        return f"announce_{safe_id}{ext}"

    return candidates[0] if candidates else "voice.webm"


def _resolve_ephemeral_download_url(download_url: str, server_url: str) -> str:
    """Resolve a relative or same-origin absolute ephemeral blob URL against server_url."""
    raw = str(download_url or "").strip()
    base = str(server_url or "").strip().rstrip("/")
    if not raw:
        raise ValueError("Missing required field: download_url")

    if raw.startswith("/"):
        if not base:
            raise ValueError("Cloud server URL is not configured.")
        full_url = f"{base}{raw}"
    else:
        parsed = urlparse(raw)
        if parsed.scheme.lower() not in ("http", "https") or not parsed.netloc:
            raise ValueError("Invalid download_url scheme.")
        if base:
            base_parsed = urlparse(base)
            if base_parsed.netloc and parsed.netloc.lower() != base_parsed.netloc.lower():
                raise ValueError("Refusing to send device credentials to a different host.")
        full_url = raw

    return full_url


def _default_system_executor(args: list[str]) -> None:
    """Run a detached system power/service command on Raspberry Pi OS."""
    if os.name != "posix":
        logger.info("Skipping POSIX system command on non-POSIX host: %s", args)
        return
    try:
        subprocess.Popen(
            args,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            start_new_session=True,
        )
    except OSError as exc:
        logger.error("Failed to execute system command %s: %s", args, exc)


class CommandHandler:
    """Executes cloud COMMAND messages and returns protocol ACK envelopes."""

    def __init__(
        self,
        config_manager: ConfigManager,
        library_scanner: LibraryScanner,
        state_machine: StateMachine,
        alarm_manager: AlarmManager,
        announcement_manager: Optional[AnnouncementManager] = None,
        credentials_store: Optional[CredentialsStore] = None,
        sync_wakeup_callback: Optional[Callable[[], None]] = None,
        event_sender: Optional[Callable[[str, dict[str, Any]], bool]] = None,
        system_executor: Optional[Callable[[list[str]], None]] = None,
        http_client_factory: Optional[Callable[[], httpx.Client]] = None,
        system_action_delay_seconds: float = 0.75,
    ) -> None:
        self.config_manager = config_manager
        self.library_scanner = library_scanner
        self.state_machine = state_machine
        self.alarm_manager = alarm_manager
        self.announcement_manager: Optional[AnnouncementManager] = (
            announcement_manager or getattr(state_machine, "announcement_manager", None)
        )
        self.credentials_store = credentials_store
        self.sync_wakeup_callback = sync_wakeup_callback
        self.event_sender = event_sender
        self._system_executor = system_executor or _default_system_executor
        self._http_client_factory = http_client_factory or (
            lambda: httpx.Client(timeout=20.0, follow_redirects=False)
        )
        self._system_action_delay_seconds = max(0.0, float(system_action_delay_seconds))

    def __call__(self, command: CloudEnvelope) -> CloudEnvelope:
        """Handle an inbound COMMAND envelope and return the corresponding ACK."""
        return self.handle_command(command)

    def handle_command(self, command: CloudEnvelope) -> CloudEnvelope:
        """Dispatch a CloudEnvelope command to the matching subsystem method."""
        action = str(command.action or "").strip().upper()
        payload = command.payload if isinstance(command.payload, dict) else {}

        try:
            if action == ACTION_SET_VOLUME:
                result = self._handle_set_volume(payload)
            elif action == ACTION_APPLY_CONFIG:
                result = self.apply_config_payload(payload)
            elif action == ACTION_APPLY_ALARMS:
                result = self.apply_alarms_payload(payload)
            elif action == ACTION_ALARM_TEST:
                result = self._handle_alarm_test(payload)
            elif action == ACTION_ALARM_SNOOZE:
                result = self._handle_alarm_snooze()
            elif action == ACTION_ALARM_DISMISS:
                result = self._handle_alarm_dismiss()
            elif action == ACTION_ANNOUNCE_TTS:
                result = self._handle_announce_tts(payload)
            elif action == ACTION_ANNOUNCE_AUDIO:
                result = self._handle_announce_audio(payload)
            elif action == ACTION_ANNOUNCE_DISMISS:
                result = self._handle_announce_dismiss()
            elif action == ACTION_RESCAN_LIBRARY:
                result = self._handle_rescan_library()
            elif action == ACTION_RESET_ALBUM_PROGRESS:
                result = self.reset_album_progress_payload(payload)
            elif action == ACTION_RESET_ALBUM_STATS:
                result = self.reset_album_stats_payload(payload)
            elif action == ACTION_SYNC_WAKEUP:
                result = self._handle_sync_wakeup()
            elif action == ACTION_SYSTEM_REBOOT:
                result = self._schedule_system_command(["sudo", "-n", "reboot"], "reboot")
            elif action == ACTION_SYSTEM_RESTART_PLAYER:
                result = self._schedule_system_command(
                    ["sudo", "-n", "systemctl", "restart", "jonibox.service"],
                    "restart_player",
                )
            elif action == ACTION_SYSTEM_SHUTDOWN:
                result = self._schedule_system_command(["sudo", "-n", "shutdown", "-h", "now"], "shutdown")
            else:
                return CloudEnvelope.make_ack(
                    command.id,
                    action,
                    ok=False,
                    error=f"Unsupported command action: {action}",
                )

            return CloudEnvelope.make_ack(command.id, action, ok=True, payload=result)
        except Exception as exc:
            logger.warning("Command %s failed: %s", action, exc)
            return CloudEnvelope.make_ack(command.id, action, ok=False, error=str(exc))

    def _emit_status_snapshot(self) -> None:
        if self.event_sender is None:
            return
        try:
            snapshot = self.state_machine.get_status_snapshot()
            self.event_sender(ACTION_STATUS_SNAPSHOT, snapshot)
        except Exception as exc:
            logger.debug("Failed to emit status snapshot after command: %s", exc)

    def _handle_set_volume(self, payload: dict[str, Any]) -> dict[str, Any]:
        if "virtual_volume" not in payload:
            raise ValueError("Missing required field: virtual_volume")
        raw_vol = payload["virtual_volume"]
        if isinstance(raw_vol, bool):
            raise ValueError("virtual_volume must be a number")
        virtual_volume = max(0.0, min(100.0, float(raw_vol)))
        real_volume = self.state_machine.set_virtual_volume(virtual_volume, persist=True)
        self._emit_status_snapshot()
        return {
            "virtual_volume": int(round(virtual_volume)),
            "real_volume": real_volume,
        }

    def apply_config_payload(self, payload: dict[str, Any]) -> dict[str, Any]:
        """Validate, persist, and immediately apply a cloud configuration update."""
        raw_config = payload.get("config") if isinstance(payload.get("config"), dict) else payload
        if not isinstance(raw_config, dict):
            raise ValueError("Config payload must be a JSON object.")

        # Never let cloud accidentally overwrite server_url with an empty/invalid value.
        merged_update: dict[str, Any] = dict(raw_config)
        if "version" in payload and "version" not in merged_update:
            merged_update["version"] = payload["version"]

        if isinstance(merged_update.get("cloud"), dict):
            cloud_patch = dict(merged_update["cloud"])
            if not str(cloud_patch.get("server_url") or "").strip():
                cloud_patch.pop("server_url", None)
            merged_update["cloud"] = cloud_patch

        explicit_volume: Optional[float] = None
        if isinstance(merged_update.get("volume"), dict) and "current_virtual_volume" in merged_update["volume"]:
            raw_vol = merged_update["volume"]["current_virtual_volume"]
            if isinstance(raw_vol, (int, float)) and not isinstance(raw_vol, bool):
                explicit_volume = float(raw_vol)

        updated = self.config_manager.update(merged_update)
        self.state_machine.apply_config_changes(explicit_virtual_volume=explicit_volume)
        self._emit_status_snapshot()
        return {
            "version": updated.version,
            "device_name": updated.device_name,
        }

    def apply_alarms_payload(self, payload: dict[str, Any]) -> dict[str, Any]:
        """Atomically replace local alarms.json from the cloud alarm list."""
        alarms = payload.get("alarms")
        if not isinstance(alarms, list):
            raise ValueError("Missing required list field: alarms")

        replaced = self.alarm_manager.replace_alarms(alarms)
        self._emit_status_snapshot()
        return {"count": len(replaced)}

    def _handle_alarm_test(self, payload: dict[str, Any]) -> dict[str, Any]:
        alarm_id = str(payload.get("alarm_id") or "").strip()
        if not alarm_id:
            raise ValueError("Missing required field: alarm_id")
        alarm_status = self.state_machine.trigger_alarm_test(alarm_id)
        self._emit_status_snapshot()
        return {"alarm": alarm_status}

    def _handle_alarm_snooze(self) -> dict[str, Any]:
        snoozed = self.state_machine.snooze_alarm()
        self._emit_status_snapshot()
        return {"snoozed": snoozed}

    def _handle_alarm_dismiss(self) -> dict[str, Any]:
        dismissed = self.state_machine.dismiss_alarm()
        self._emit_status_snapshot()
        return {"dismissed": dismissed}

    def _handle_announce_tts(self, payload: dict[str, Any]) -> dict[str, Any]:
        if self.announcement_manager is None:
            raise RuntimeError("AnnouncementManager ist auf dieser JoniBox nicht initialisiert.")

        cfg = self.config_manager.get_config()
        if not cfg.announcement.enabled:
            raise PermissionError("Durchsagen sind in den Einstellungen deaktiviert.")

        text = str(payload.get("text") or "").strip()
        icon = str(payload.get("icon") or DEFAULT_TTS_ICON).strip() or DEFAULT_TTS_ICON
        preset_id_raw = payload.get("preset_id")
        preset_id = str(preset_id_raw).strip() if preset_id_raw is not None and str(preset_id_raw).strip() else None
        resume_playback = bool(payload.get("resume_playback", True))

        prepared = self.announcement_manager.prepare_tts_announcement(
            text=text,
            icon=icon,
            chime_enabled=cfg.announcement.chime_enabled,
            preset_id=preset_id,
            tts_engine=cfg.announcement.tts_engine,
            piper_model=cfg.announcement.piper_model,
            piper_length_scale=cfg.announcement.piper_length_scale,
        )

        try:
            announcement_status = self.state_machine.trigger_announcement(
                text=prepared.text,
                icon=prepared.icon,
                audio_files=prepared.audio_files,
                resume_playback=resume_playback,
                cleanup_paths=prepared.cleanup_paths,
            )
        except Exception:
            self.announcement_manager.cleanup_files(prepared.cleanup_paths)
            raise

        self._emit_status_snapshot()
        return {
            "announcement": announcement_status,
            "tts_backend": prepared.tts_backend,
            "source": prepared.source,
        }

    def _handle_announce_audio(self, payload: dict[str, Any]) -> dict[str, Any]:
        if self.announcement_manager is None:
            raise RuntimeError("AnnouncementManager ist auf dieser JoniBox nicht initialisiert.")

        cfg = self.config_manager.get_config()
        if not cfg.announcement.enabled:
            raise PermissionError("Durchsagen sind in den Einstellungen deaktiviert.")

        blob_id = str(payload.get("blob_id") or "").strip()
        download_url = str(payload.get("download_url") or "").strip()
        if not download_url and blob_id:
            download_url = f"/api/device/ephemeral/{blob_id}"
        if not download_url:
            raise ValueError("Fehlende Download-URL für die Sprachnachricht.")

        credentials = self.credentials_store.load() if self.credentials_store is not None else None
        server_url = (
            credentials.server_url if credentials is not None and credentials.server_url else cfg.cloud.server_url
        )
        full_url = _resolve_ephemeral_download_url(download_url, server_url)

        headers: dict[str, str] = {}
        if credentials is not None and credentials.device_token:
            headers["Authorization"] = f"Bearer {credentials.device_token}"

        audio_buffer = bytearray()
        content_disposition: Optional[str] = None
        content_type: Optional[str] = None
        try:
            with self._http_client_factory() as client:
                with client.stream("GET", full_url, headers=headers) as response:
                    response.raise_for_status()
                    content_disposition = response.headers.get("Content-Disposition")
                    content_type = response.headers.get("Content-Type")
                    for chunk in response.iter_bytes(chunk_size=65536):
                        if not chunk:
                            continue
                        audio_buffer.extend(chunk)
                        if len(audio_buffer) > MAX_AUDIO_UPLOAD_BYTES:
                            raise ValueError("Audiodatei ist zu groß (maximal 10 MB erlaubt).")
        except httpx.HTTPError as exc:
            raise RuntimeError(f"Sprachnachricht konnte nicht geladen werden: {exc}") from exc

        filename = _infer_audio_filename(
            payload_filename=payload.get("filename"),
            content_disposition=content_disposition,
            content_type=content_type,
            blob_id=blob_id,
        )
        text = str(payload.get("text") or "").strip() or None
        icon = str(payload.get("icon") or DEFAULT_VOICE_ICON).strip() or DEFAULT_VOICE_ICON
        resume_playback = bool(payload.get("resume_playback", True))

        prepared = self.announcement_manager.prepare_audio_announcement(
            filename=filename,
            audio_bytes=bytes(audio_buffer),
            text=text,
            icon=icon,
            chime_enabled=cfg.announcement.chime_enabled,
        )

        try:
            announcement_status = self.state_machine.trigger_announcement(
                text=prepared.text,
                icon=prepared.icon,
                audio_files=prepared.audio_files,
                resume_playback=resume_playback,
                cleanup_paths=prepared.cleanup_paths,
            )
        except Exception:
            self.announcement_manager.cleanup_files(prepared.cleanup_paths)
            raise

        self._emit_status_snapshot()
        return {
            "announcement": announcement_status,
            "blob_id": blob_id,
        }

    def _handle_announce_dismiss(self) -> dict[str, Any]:
        dismissed = self.state_machine.dismiss_announcement()
        self._emit_status_snapshot()
        return {"dismissed": dismissed}

    def _handle_rescan_library(self) -> dict[str, Any]:
        albums = self.library_scanner.scan()
        self.state_machine.on_library_rescanned()
        self._emit_status_snapshot()
        installed = build_installed_albums_inventory(self.library_scanner)
        if self.event_sender is not None:
            try:
                self.event_sender(
                    ACTION_LOCAL_LIBRARY_INVENTORY,
                    {"installed_albums": installed},
                )
            except Exception as exc:
                logger.debug("Failed to emit local library inventory after rescan: %s", exc)
        return {
            "assigned_album_count": len(albums),
            "installed_album_count": len(installed),
        }

    def reset_album_progress_payload(self, payload: dict[str, Any]) -> dict[str, Any]:
        """Reset audiobook playback progress in album.json and active playback state."""
        album_id = str(payload.get("album_id") or "").strip()
        if not album_id:
            raise ValueError("Missing required field: album_id")

        album = self.library_scanner.find_album(album_id)
        if album is None:
            # Album may not yet be synced onto this box; treat reset as idempotent success.
            return {"album_id": album_id, "found": False}

        self.library_scanner.reset_audiobook_progress(album)
        self.state_machine.reset_album_progress(album.path)
        self._emit_status_snapshot()
        return {"album_id": album_id, "found": True}

    def reset_album_stats_payload(self, payload: dict[str, Any]) -> dict[str, Any]:
        """Reset statistics.json and active counters for a specific album."""
        album_id = str(payload.get("album_id") or "").strip()
        if not album_id:
            raise ValueError("Missing required field: album_id")

        album = self.library_scanner.find_album(album_id)
        if album is None:
            return {"album_id": album_id, "found": False}

        self.state_machine.statistics_manager.reset_album_statistics(album)
        fresh = self.state_machine.statistics_manager.get_album_statistics(album)
        if self.event_sender is not None:
            self.event_sender(
                ACTION_STATISTICS_DELTA,
                {
                    "albums": [
                        {
                            "album_id": album.album_id or album_id,
                            "tag_id": album.tag_id,
                            "titel": album.titel,
                            "interpret": album.interpret,
                            "album_stats": fresh.album_stats.to_dict(),
                            "tracks": {
                                k: v.to_dict() for k, v in fresh.tracks.items()
                            },
                        }
                    ]
                },
            )
        return {"album_id": album_id, "found": True}

    def _handle_sync_wakeup(self) -> dict[str, Any]:
        if self.sync_wakeup_callback is not None:
            self.sync_wakeup_callback()
        return {"scheduled": self.sync_wakeup_callback is not None}

    def _schedule_system_command(self, args: list[str], action_name: str) -> dict[str, Any]:
        def _run() -> None:
            logger.info("Executing scheduled system action '%s': %s", action_name, args)
            self._system_executor(args)

        if self._system_action_delay_seconds <= 0.0:
            _run()
        else:
            timer = threading.Timer(self._system_action_delay_seconds, _run)
            timer.daemon = True
            timer.start()
        return {"scheduled": action_name}
