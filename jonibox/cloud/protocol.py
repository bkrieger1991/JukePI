"""Pi <-> Cloud WebSocket JSON envelope and action constants."""

from dataclasses import dataclass, field
from datetime import datetime, timezone
import json
from typing import Any, Optional
import uuid

PROTOCOL_VERSION: int = 1
CLOSE_CODE_DEVICE_REVOKED: int = 4001

TYPE_COMMAND: str = "COMMAND"
TYPE_EVENT: str = "EVENT"
TYPE_ACK: str = "ACK"

# Events (Pi -> Cloud)
ACTION_DEVICE_HELLO: str = "DEVICE_HELLO"
ACTION_STATUS_SNAPSHOT: str = "STATUS_SNAPSHOT"
ACTION_HEARTBEAT: str = "HEARTBEAT"
ACTION_UNKNOWN_TAG_SCANNED: str = "UNKNOWN_TAG_SCANNED"
ACTION_SYNC_PROGRESS: str = "SYNC_PROGRESS"
ACTION_SYNC_JOB_RESULT: str = "SYNC_JOB_RESULT"
ACTION_PROGRESS_UPDATED: str = "PROGRESS_UPDATED"
ACTION_STATISTICS_DELTA: str = "STATISTICS_DELTA"
ACTION_ANNOUNCEMENT_REPLY: str = "ANNOUNCEMENT_REPLY"

# Commands (Cloud -> Pi)
ACTION_SYNC_WAKEUP: str = "SYNC_WAKEUP"
ACTION_SET_VOLUME: str = "SET_VOLUME"
ACTION_APPLY_CONFIG: str = "APPLY_CONFIG"
ACTION_APPLY_ALARMS: str = "APPLY_ALARMS"
ACTION_ALARM_TEST: str = "ALARM_TEST"
ACTION_ALARM_SNOOZE: str = "ALARM_SNOOZE"
ACTION_ALARM_DISMISS: str = "ALARM_DISMISS"
ACTION_ANNOUNCE_TTS: str = "ANNOUNCE_TTS"
ACTION_ANNOUNCE_AUDIO: str = "ANNOUNCE_AUDIO"
ACTION_ANNOUNCE_DISMISS: str = "ANNOUNCE_DISMISS"
ACTION_RESET_ALBUM_PROGRESS: str = "RESET_ALBUM_PROGRESS"
ACTION_RESET_ALBUM_STATS: str = "RESET_ALBUM_STATS"
ACTION_RESCAN_LIBRARY: str = "RESCAN_LIBRARY"
ACTION_SYSTEM_REBOOT: str = "SYSTEM_REBOOT"
ACTION_SYSTEM_RESTART_PLAYER: str = "SYSTEM_RESTART_PLAYER"
ACTION_SYSTEM_SHUTDOWN: str = "SYSTEM_SHUTDOWN"


def _utc_now_iso() -> str:
    return datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")


@dataclass
class CloudEnvelope:
    """Versioned JSON message envelope exchanged over /ws/device."""

    v: int = PROTOCOL_VERSION
    id: str = field(default_factory=lambda: str(uuid.uuid4()))
    type: str = TYPE_EVENT
    action: str = ""
    ts: str = field(default_factory=_utc_now_iso)
    reply_to: Optional[str] = None
    ok: Optional[bool] = True
    error: Optional[str] = None
    payload: dict[str, Any] = field(default_factory=dict)

    def to_dict(self) -> dict[str, Any]:
        """Serialize envelope into a snake_case dictionary."""
        return {
            "v": self.v,
            "id": self.id,
            "type": self.type,
            "action": self.action,
            "ts": self.ts,
            "reply_to": self.reply_to,
            "ok": self.ok,
            "error": self.error,
            "payload": self.payload,
        }

    def to_json(self) -> str:
        """Serialize envelope into a compact UTF-8 JSON string."""
        return json.dumps(self.to_dict(), ensure_ascii=False, separators=(",", ":"))

    @classmethod
    def from_dict(cls, data: dict[str, Any]) -> "CloudEnvelope":
        """Deserialize an envelope from a parsed JSON dictionary."""
        payload = data.get("payload")
        return cls(
            v=int(data.get("v", PROTOCOL_VERSION)),
            id=str(data.get("id") or str(uuid.uuid4())),
            type=str(data.get("type") or TYPE_EVENT),
            action=str(data.get("action") or ""),
            ts=str(data.get("ts") or _utc_now_iso()),
            reply_to=data.get("reply_to"),
            ok=data.get("ok"),
            error=data.get("error"),
            payload=payload if isinstance(payload, dict) else {},
        )

    @classmethod
    def from_json(cls, raw: str) -> "CloudEnvelope":
        """Parse a JSON string into a CloudEnvelope."""
        parsed = json.loads(raw)
        if not isinstance(parsed, dict):
            raise ValueError("Cloud envelope root must be a JSON object.")
        return cls.from_dict(parsed)

    @classmethod
    def make_event(cls, action: str, payload: Optional[dict[str, Any]] = None) -> "CloudEnvelope":
        """Construct an outbound EVENT envelope."""
        return cls(
            type=TYPE_EVENT,
            action=action,
            ok=True,
            error=None,
            payload=payload or {},
        )

    @classmethod
    def make_ack(
        cls,
        reply_to: str,
        action: str,
        ok: bool = True,
        error: Optional[str] = None,
        payload: Optional[dict[str, Any]] = None,
    ) -> "CloudEnvelope":
        """Construct an outbound ACK envelope replying to a COMMAND."""
        return cls(
            type=TYPE_ACK,
            action=action,
            reply_to=reply_to,
            ok=ok,
            error=error,
            payload=payload or {},
        )
