"""Alarm clock scheduling, local MP3 sound discovery, and atomic alarms.json persistence."""

from dataclasses import asdict, dataclass, field
from datetime import datetime, timedelta
import json
import logging
import os
import re
import tempfile
import threading
from typing import Any, Optional
import uuid

from jonibox.config_manager import resolve_alarms_dir, resolve_alarms_file

logger = logging.getLogger(__name__)

WEEKDAY_NAMES_DE: tuple[str, ...] = ("Mo", "Di", "Mi", "Do", "Fr", "Sa", "So")
_TIME_PATTERN = re.compile(r"^([01]\d|2[0-3]):([0-5]\d)$")
_SLUG_RE = re.compile(r"[^a-z0-9]+")


def _clamp_int(value: Any, default: int, min_val: int, max_val: int) -> int:
    """Parse an integer and clamp it cleanly within [min_val, max_val]."""
    if isinstance(value, bool):
        return default
    try:
        parsed = int(value)
    except (TypeError, ValueError):
        return default
    return max(min_val, min(max_val, parsed))


def _parse_bool(value: Any, default: bool) -> bool:
    """Parse a boolean flag safely."""
    if isinstance(value, bool):
        return value
    if isinstance(value, (int, float)):
        return value != 0
    if isinstance(value, str):
        lowered = value.strip().lower()
        if lowered in ("true", "1", "yes", "ja"):
            return True
        if lowered in ("false", "0", "no", "nein"):
            return False
    return default


def validate_sound_filename(filename: Any) -> str:
    """Validate that an alarm sound references a single top-level .mp3 filename."""
    if filename is None:
        return ""
    raw = str(filename).strip()
    if not raw:
        return ""
    if "/" in raw or "\\" in raw or ".." in raw:
        raise ValueError("Klingelton-Dateiname darf keinen Pfad enthalten.")
    basename = os.path.basename(raw)
    if basename != raw or basename in (".", ".."):
        raise ValueError("Ungültiger Klingelton-Dateiname.")
    if not basename.lower().endswith(".mp3"):
        raise ValueError("Als Weckton sind nur lokale .mp3-Dateien erlaubt.")
    return basename


def derive_sound_label(filename: str) -> str:
    """Build a clean German display label from an alarm MP3 filename."""
    stem = os.path.splitext(os.path.basename(str(filename or "")))[0]
    cleaned = re.sub(r"[_-]+", " ", stem).strip()
    cleaned = re.sub(r"\s+", " ", cleaned)
    if not cleaned:
        return "Weckton"
    return " ".join(part.capitalize() for part in cleaned.split(" "))


def _slugify_id(text: str) -> str:
    """Generate a URL-safe lowercase slug prefix for alarm IDs."""
    normalized = (
        str(text or "")
        .strip()
        .lower()
        .replace("ä", "ae")
        .replace("ö", "oe")
        .replace("ü", "ue")
        .replace("ß", "ss")
    )
    slug = _SLUG_RE.sub("-", normalized).strip("-")
    return slug[:32] or "wecker"


def _parse_time_hm(value: Any, strict: bool = False) -> str:
    """Validate an HH:MM 24-hour time string."""
    if isinstance(value, str):
        candidate = value.strip()
        if _TIME_PATTERN.match(candidate):
            return candidate
    if strict:
        raise ValueError("Uhrzeit muss im Format HH:MM (00:00–23:59) angegeben werden.")
    return "07:00"


def _parse_weekdays(value: Any, strict: bool = False) -> list[int]:
    """Validate and sort weekday indices (0=Monday..6=Sunday)."""
    if value is None:
        return []
    if not isinstance(value, list):
        if strict:
            raise ValueError("Wochentage müssen als Liste (0–6) angegeben werden.")
        return []

    seen: set[int] = set()
    for item in value:
        if isinstance(item, bool):
            if strict:
                raise ValueError("Ungültiger Wochentag (erwartet 0–6).")
            continue
        try:
            day = int(item)
        except (TypeError, ValueError) as exc:
            if strict:
                raise ValueError("Ungültiger Wochentag (erwartet 0–6).") from exc
            continue
        if day < 0 or day > 6:
            if strict:
                raise ValueError("Wochentag muss zwischen 0 (Mo) und 6 (So) liegen.")
            continue
        seen.add(day)
    return sorted(seen)


@dataclass(frozen=True)
class AlarmSound:
    """Metadata for a single local MP3 ringtone in Alarms/."""

    filename: str
    label: str
    path: str

    def to_dict(self) -> dict[str, str]:
        """Serialize sound metadata for REST API responses."""
        return {
            "filename": self.filename,
            "label": self.label,
        }


@dataclass
class AlarmEntry:
    """Persistent configuration of a single scheduled JoniBox alarm."""

    id: str
    label: str = "Wecker"
    enabled: bool = True
    time: str = "07:00"
    weekdays: list[int] = field(default_factory=list)
    sound: str = ""
    target_volume: int = 55
    fade_in_seconds: int = 30
    snooze_minutes: int = 5
    max_snooze_count: int = 3
    auto_stop_minutes: int = 15
    bypass_bedtime: bool = True

    @classmethod
    def from_dict(cls, data: Any, strict: bool = False) -> "AlarmEntry":
        """Build a validated AlarmEntry from a JSON dictionary."""
        if not isinstance(data, dict):
            if strict:
                raise ValueError("Wecker-Daten müssen ein JSON-Objekt sein.")
            data = {}

        raw_id = str(data.get("id") or "").strip()
        clean_id = _SLUG_RE.sub("-", raw_id.lower()).strip("-") if raw_id else ""

        raw_label = str(data.get("label") or "").strip()[:60]
        label = raw_label or "Wecker"

        time_str = _parse_time_hm(data.get("time"), strict=strict)
        weekdays = _parse_weekdays(data.get("weekdays"), strict=strict)

        try:
            sound = validate_sound_filename(data.get("sound"))
        except ValueError:
            if strict:
                raise
            sound = ""

        vol_source = data.get("target_volume")
        if vol_source is None and "volume" in data:
            vol_source = data.get("volume")

        if strict and ("target_volume" in data or "volume" in data):
            vol_raw = vol_source
            if isinstance(vol_raw, bool):
                raise ValueError("Lautstärke muss eine Zahl zwischen 5 und 100 sein.")
            try:
                vol_int = int(vol_raw)  # type: ignore[arg-type]
            except (TypeError, ValueError) as exc:
                raise ValueError("Lautstärke muss eine Zahl zwischen 5 und 100 sein.") from exc
            if vol_int < 5 or vol_int > 100:
                raise ValueError("Lautstärke muss zwischen 5 und 100 % liegen.")

        return cls(
            id=clean_id or f"wecker-{uuid.uuid4().hex[:6]}",
            label=label,
            enabled=_parse_bool(data.get("enabled"), True),
            time=time_str,
            weekdays=weekdays,
            sound=sound,
            target_volume=_clamp_int(vol_source, 55, 5, 100),
            fade_in_seconds=_clamp_int(data.get("fade_in_seconds"), 30, 0, 120),
            snooze_minutes=_clamp_int(data.get("snooze_minutes"), 5, 1, 30),
            max_snooze_count=_clamp_int(data.get("max_snooze_count"), 3, 0, 10),
            auto_stop_minutes=_clamp_int(data.get("auto_stop_minutes"), 15, 1, 60),
            bypass_bedtime=_parse_bool(data.get("bypass_bedtime"), True),
        )

    def to_dict(self) -> dict[str, Any]:
        """Serialize alarm fields for persistent alarms.json storage."""
        return asdict(self)

    def repeat_summary_de(self) -> str:
        """Return a human-readable German repeat summary."""
        days = sorted(set(self.weekdays))
        if not days:
            return "Einmalig"
        if days == [0, 1, 2, 3, 4, 5, 6]:
            return "Täglich"
        if days == [0, 1, 2, 3, 4]:
            return "Mo–Fr"
        if days == [5, 6]:
            return "Sa, So"
        return ", ".join(WEEKDAY_NAMES_DE[d] for d in days if 0 <= d <= 6)

    def to_api_dict(self) -> dict[str, Any]:
        """Serialize alarm fields enriched with computed German UI labels."""
        payload = self.to_dict()
        payload["repeat_summary"] = self.repeat_summary_de()
        payload["sound_label"] = derive_sound_label(self.sound) if self.sound else "Standard-Gong"
        return payload

    def next_trigger_datetime(self, now_dt: Optional[datetime] = None) -> Optional[datetime]:
        """Compute the next scheduled trigger datetime after now_dt, or None if disabled."""
        if not self.enabled:
            return None
        ref = datetime.now() if now_dt is None else now_dt
        hour_str, minute_str = self.time.split(":", 1)
        hour = int(hour_str)
        minute = int(minute_str)

        if not self.weekdays:
            candidate = ref.replace(hour=hour, minute=minute, second=0, microsecond=0)
            if candidate <= ref:
                candidate += timedelta(days=1)
            return candidate

        allowed = set(self.weekdays)
        for day_offset in range(0, 8):
            day_dt = (ref + timedelta(days=day_offset)).replace(
                hour=hour,
                minute=minute,
                second=0,
                microsecond=0,
            )
            if day_dt.weekday() in allowed and day_dt > ref:
                return day_dt
        return None


class AlarmManager:
    """Thread-safe manager for alarm persistence, scheduling, and local MP3 ringtones."""

    def __init__(
        self,
        alarms_file: Optional[str] = None,
        alarms_dir: Optional[str] = None,
    ) -> None:
        self.alarms_file: str = alarms_file or resolve_alarms_file()
        self.alarms_dir: str = alarms_dir or resolve_alarms_dir()
        self._lock = threading.RLock()
        self._alarms: list[AlarmEntry] = []
        self._last_fired_key: dict[str, str] = {}
        self.load()

    def load(self) -> list[AlarmEntry]:
        """Load alarms from alarms.json, defaulting to an empty list when missing."""
        with self._lock:
            if not os.path.exists(self.alarms_file):
                self._alarms = []
                return []
            try:
                with open(self.alarms_file, "r", encoding="utf-8") as handle:
                    raw = json.load(handle)
                if not isinstance(raw, dict):
                    raise ValueError("alarms.json root must be a JSON object.")
                raw_alarms = raw.get("alarms", [])
                if not isinstance(raw_alarms, list):
                    raise ValueError("'alarms' must be a list.")
                loaded: list[AlarmEntry] = []
                seen_ids: set[str] = set()
                for item in raw_alarms:
                    entry = AlarmEntry.from_dict(item, strict=False)
                    if entry.id in seen_ids:
                        entry.id = f"{entry.id}-{uuid.uuid4().hex[:4]}"
                    seen_ids.add(entry.id)
                    loaded.append(entry)
                self._alarms = loaded
            except (OSError, ValueError, json.JSONDecodeError) as exc:
                logger.warning("Failed to load alarms from %s (%s); starting empty.", self.alarms_file, exc)
                self._alarms = []
            return [AlarmEntry.from_dict(a.to_dict()) for a in self._alarms]

    def save(self) -> bool:
        """Persist all alarms atomically to alarms.json."""
        with self._lock:
            parent_dir = os.path.dirname(os.path.abspath(self.alarms_file))
            if parent_dir:
                os.makedirs(parent_dir, exist_ok=True)
            payload = {
                "version": 1,
                "alarms": [alarm.to_dict() for alarm in self._alarms],
            }
            tmp_path: Optional[str] = None
            try:
                fd, tmp_path = tempfile.mkstemp(
                    prefix=".alarms_",
                    suffix=".tmp",
                    dir=parent_dir or ".",
                )
                with os.fdopen(fd, "w", encoding="utf-8") as handle:
                    json.dump(payload, handle, indent=2, ensure_ascii=False)
                    handle.write("\n")
                    handle.flush()
                    os.fsync(handle.fileno())
                os.replace(tmp_path, self.alarms_file)
                return True
            except OSError as exc:
                logger.error("Failed to save alarms to %s: %s", self.alarms_file, exc)
                if tmp_path and os.path.exists(tmp_path):
                    try:
                        os.remove(tmp_path)
                    except OSError:
                        pass
                return False

    def list_available_sounds(self) -> list[AlarmSound]:
        """Scan Alarms/ for local top-level MP3 ringtones sorted alphabetically."""
        if not self.alarms_dir or not os.path.isdir(self.alarms_dir):
            return []
        sounds: list[AlarmSound] = []
        try:
            entries = sorted(os.listdir(self.alarms_dir), key=lambda name: name.lower())
        except OSError:
            return []

        real_root = os.path.realpath(self.alarms_dir)
        for name in entries:
            if name.startswith(".") or not name.lower().endswith(".mp3"):
                continue
            full_path = os.path.join(self.alarms_dir, name)
            real_target = os.path.realpath(full_path)
            try:
                if os.path.commonpath([real_root, real_target]) != real_root:
                    continue
            except ValueError:
                continue
            if not os.path.isfile(real_target):
                continue
            sounds.append(
                AlarmSound(
                    filename=name,
                    label=derive_sound_label(name),
                    path=real_target,
                )
            )
        return sounds

    def resolve_sound_path(self, sound_filename: str) -> Optional[str]:
        """Resolve a validated MP3 filename inside Alarms/, or fall back to the first MP3."""
        clean_name = validate_sound_filename(sound_filename)
        if not self.alarms_dir or not os.path.isdir(self.alarms_dir):
            return None

        if clean_name:
            real_root = os.path.realpath(self.alarms_dir)
            candidate = os.path.realpath(os.path.join(self.alarms_dir, clean_name))
            try:
                if os.path.commonpath([real_root, candidate]) == real_root and os.path.isfile(candidate):
                    return candidate
            except ValueError:
                return None
            return None

        available = self.list_available_sounds()
        return available[0].path if available else None

    def list_alarms(self) -> list[AlarmEntry]:
        """Return copies of all configured alarms sorted by time and label."""
        with self._lock:
            ordered = sorted(self._alarms, key=lambda item: (item.time, item.label.lower()))
            return [AlarmEntry.from_dict(item.to_dict()) for item in ordered]

    def get_alarm(self, alarm_id: str) -> Optional[AlarmEntry]:
        """Look up a configured alarm by ID."""
        clean_id = str(alarm_id or "").strip()
        if not clean_id:
            return None
        with self._lock:
            for item in self._alarms:
                if item.id == clean_id:
                    return AlarmEntry.from_dict(item.to_dict())
            return None

    def _generate_unique_id(self, requested_id: Optional[str], label: str) -> str:
        existing_ids = {item.id for item in self._alarms}
        base = _slugify_id(requested_id or label)
        if base not in existing_ids:
            return base
        idx = 2
        while f"{base}-{idx}" in existing_ids:
            idx += 1
        return f"{base}-{idx}"

    def create_alarm(self, data: dict[str, Any]) -> AlarmEntry:
        """Validate, add, and persist a new alarm."""
        with self._lock:
            entry = AlarmEntry.from_dict(data, strict=True)
            requested_id = str(data.get("id") or "").strip() if isinstance(data, dict) else ""
            entry.id = self._generate_unique_id(requested_id or None, entry.label)
            if not entry.sound:
                available = self.list_available_sounds()
                if available:
                    entry.sound = available[0].filename
            self._alarms.append(entry)
            self.save()
            return AlarmEntry.from_dict(entry.to_dict())

    def update_alarm(self, alarm_id: str, data: dict[str, Any]) -> Optional[AlarmEntry]:
        """Update an existing alarm atomically, returning None if not found."""
        clean_id = str(alarm_id or "").strip()
        if not clean_id:
            return None
        if not isinstance(data, dict):
            raise ValueError("Wecker-Daten müssen ein JSON-Objekt sein.")

        with self._lock:
            for idx, existing in enumerate(self._alarms):
                if existing.id != clean_id:
                    continue
                merged = {**existing.to_dict(), **data, "id": existing.id}
                updated = AlarmEntry.from_dict(merged, strict=True)
                self._alarms[idx] = updated
                self._last_fired_key.pop(existing.id, None)
                self.save()
                return AlarmEntry.from_dict(updated.to_dict())
            return None

    def replace_alarms(self, alarms_data: list[dict[str, Any]]) -> list[AlarmEntry]:
        """Atomically replace all configured alarms from cloud sync and persist alarms.json."""
        if not isinstance(alarms_data, list):
            raise ValueError("Wecker-Liste muss ein Array sein.")

        replaced: list[AlarmEntry] = []
        seen_ids: set[str] = set()
        for raw_item in alarms_data:
            entry = AlarmEntry.from_dict(raw_item, strict=False)
            if entry.id in seen_ids:
                entry.id = f"{entry.id}-{uuid.uuid4().hex[:4]}"
            seen_ids.add(entry.id)
            replaced.append(entry)

        with self._lock:
            existing_by_id = {item.id: item.to_dict() for item in self._alarms}
            new_by_id = {item.id: item.to_dict() for item in replaced}
            for alarm_id in list(self._last_fired_key.keys()):
                if alarm_id not in new_by_id or new_by_id[alarm_id] != existing_by_id.get(alarm_id):
                    self._last_fired_key.pop(alarm_id, None)

            self._alarms = replaced
            self.save()
            return [AlarmEntry.from_dict(item.to_dict()) for item in self._alarms]

    def delete_alarm(self, alarm_id: str) -> bool:
        """Delete an alarm by ID and persist alarms.json."""
        clean_id = str(alarm_id or "").strip()
        if not clean_id:
            return False
        with self._lock:
            before = len(self._alarms)
            self._alarms = [item for item in self._alarms if item.id != clean_id]
            if len(self._alarms) == before:
                return False
            self._last_fired_key.pop(clean_id, None)
            self.save()
            return True

    def toggle_alarm(self, alarm_id: str, enabled: Optional[bool] = None) -> Optional[AlarmEntry]:
        """Enable, disable, or flip an alarm's enabled state."""
        clean_id = str(alarm_id or "").strip()
        if not clean_id:
            return None
        with self._lock:
            for existing in self._alarms:
                if existing.id != clean_id:
                    continue
                next_state = (not existing.enabled) if enabled is None else bool(enabled)
                existing.enabled = next_state
                if next_state:
                    self._last_fired_key.pop(existing.id, None)
                self.save()
                return AlarmEntry.from_dict(existing.to_dict())
            return None

    def get_due_alarm(self, now_dt: Optional[datetime] = None) -> Optional[AlarmEntry]:
        """Return the first enabled alarm due at now_dt, preventing same-minute re-triggers."""
        current = datetime.now() if now_dt is None else now_dt
        hhmm = current.strftime("%H:%M")
        minute_key = current.strftime("%Y-%m-%d %H:%M")
        weekday = current.weekday()

        with self._lock:
            ordered = sorted(self._alarms, key=lambda item: (item.time, item.label.lower()))
            for alarm in ordered:
                if not alarm.enabled or alarm.time != hhmm:
                    continue
                if alarm.weekdays and weekday not in alarm.weekdays:
                    continue
                if self._last_fired_key.get(alarm.id) == minute_key:
                    continue

                self._last_fired_key[alarm.id] = minute_key
                snapshot = AlarmEntry.from_dict(alarm.to_dict())
                if not alarm.weekdays:
                    alarm.enabled = False
                    self.save()
                return snapshot
            return None

    def get_next_alarm_info(self, now_dt: Optional[datetime] = None) -> Optional[dict[str, Any]]:
        """Return metadata and countdown seconds for the soonest upcoming enabled alarm."""
        current = datetime.now() if now_dt is None else now_dt
        best_alarm: Optional[AlarmEntry] = None
        best_dt: Optional[datetime] = None

        with self._lock:
            for alarm in self._alarms:
                candidate = alarm.next_trigger_datetime(current)
                if candidate is None:
                    continue
                if best_dt is None or candidate < best_dt:
                    best_dt = candidate
                    best_alarm = alarm

        if best_alarm is None or best_dt is None:
            return None
        return {
            "id": best_alarm.id,
            "label": best_alarm.label,
            "time": best_alarm.time,
            "in_seconds": max(0, int(round((best_dt - current).total_seconds()))),
        }
