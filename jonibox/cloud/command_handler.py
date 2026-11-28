"""Dispatches Cloud -> Pi COMMAND envelopes onto JoniBox subsystems."""

import logging
import os
import subprocess
import threading
from typing import Any, Callable, Optional

from jonibox.alarm_manager import AlarmManager
from jonibox.cloud.protocol import (
    ACTION_ALARM_DISMISS,
    ACTION_ALARM_SNOOZE,
    ACTION_ALARM_TEST,
    ACTION_APPLY_ALARMS,
    ACTION_APPLY_CONFIG,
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
)
from jonibox.config_manager import ConfigManager
from jonibox.library_scanner import LibraryScanner
from jonibox.state_machine import StateMachine

logger = logging.getLogger(__name__)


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
        sync_wakeup_callback: Optional[Callable[[], None]] = None,
        event_sender: Optional[Callable[[str, dict[str, Any]], bool]] = None,
        system_executor: Optional[Callable[[list[str]], None]] = None,
        system_action_delay_seconds: float = 0.75,
    ) -> None:
        self.config_manager = config_manager
        self.library_scanner = library_scanner
        self.state_machine = state_machine
        self.alarm_manager = alarm_manager
        self.sync_wakeup_callback = sync_wakeup_callback
        self.event_sender = event_sender
        self._system_executor = system_executor or _default_system_executor
        self._system_action_delay_seconds = max(0.0, float(system_action_delay_seconds))

    def __call__(self, command: CloudEnvelope) -> CloudEnvelope:
        """Handle an inbound COMMAND envelope and return the corresponding ACK."""
        return self.handle_command(command)

    def handle_command(self, command: CloudEnvelope) -> CloudEnvelope:
        """Dispatch a CloudEnvelope command to the matching subsystem method."""
        action = command.action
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

    def _handle_rescan_library(self) -> dict[str, Any]:
        albums = self.library_scanner.scan()
        self.state_machine.on_library_rescanned()
        self._emit_status_snapshot()
        return {"assigned_album_count": len(albums)}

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
