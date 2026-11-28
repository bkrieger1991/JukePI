"""Configuration loading, validation, and path resolution for JoniBox."""

from dataclasses import asdict, dataclass, field
import json
import logging
import math
import os
import re
import tempfile
import threading
from typing import Any, Optional

logger = logging.getLogger(__name__)

_TIME_PATTERN = re.compile(r"^([01]\d|2[0-3]):([0-5]\d)$")
_REPO_ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

VALID_TTS_ENGINES: tuple[str, ...] = (
    "auto",
    "piper",
    "pico2wave",
    "espeak-ng",
    "chime_only",
)
DEFAULT_PIPER_MODEL_PATH: str = "/home/jonibox/assets/piper/de_DE-thorsten-medium.onnx"


def _clamp_int(value: Any, default: int, min_val: int, max_val: Optional[int] = None) -> int:
    """Parse an integer from untrusted input and clamp it to safe bounds."""
    if isinstance(value, bool):
        return default
    try:
        parsed = int(value)
    except (TypeError, ValueError):
        return default
    if parsed < min_val:
        parsed = min_val
    if max_val is not None and parsed > max_val:
        parsed = max_val
    return parsed


def _clamp_float(value: Any, default: float, min_val: float, max_val: float) -> float:
    """Parse a finite float from untrusted input and clamp it to safe bounds."""
    if isinstance(value, bool):
        return default
    try:
        parsed = float(value)
    except (TypeError, ValueError):
        return default
    if not math.isfinite(parsed):
        return default
    if parsed < min_val:
        return min_val
    if parsed > max_val:
        return max_val
    return round(parsed, 2)


def _parse_bool(value: Any, default: bool) -> bool:
    """Parse a boolean value safely, falling back to default if invalid."""
    if isinstance(value, bool):
        return value
    if isinstance(value, str):
        lowered = value.strip().lower()
        if lowered in ("true", "1", "yes"):
            return True
        if lowered in ("false", "0", "no"):
            return False
    return default


def _parse_time_str(value: Any, default: str) -> str:
    """Validate an HH:MM 24-hour time string."""
    if isinstance(value, str):
        candidate = value.strip()
        if _TIME_PATTERN.match(candidate):
            return candidate
    return default


def _deep_merge(base: dict[str, Any], updates: dict[str, Any]) -> dict[str, Any]:
    """Recursively merge partial dictionary updates into a copy of base."""
    merged = dict(base)
    for key, value in updates.items():
        if isinstance(value, dict) and isinstance(merged.get(key), dict):
            merged[key] = _deep_merge(merged[key], value)
        else:
            merged[key] = value
    return merged


@dataclass
class VolumeConfig:
    """Audio volume settings and hardware ceiling configuration."""

    max_hardware_limit: int = 60
    current_virtual_volume: int = 40
    startup_volume: int = 35

    @classmethod
    def from_dict(cls, data: Any) -> "VolumeConfig":
        """Build a validated VolumeConfig from a raw dictionary."""
        raw = data if isinstance(data, dict) else {}
        return cls(
            max_hardware_limit=_clamp_int(raw.get("max_hardware_limit"), 60, 1, 100),
            current_virtual_volume=_clamp_int(raw.get("current_virtual_volume"), 40, 0, 100),
            startup_volume=_clamp_int(raw.get("startup_volume"), 35, 0, 100),
        )


@dataclass
class PlaybackConfig:
    """Playback timing and seeking behavior configuration."""

    grace_period_seconds: int = 10
    seek_step_seconds: int = 15

    @classmethod
    def from_dict(cls, data: Any) -> "PlaybackConfig":
        """Build a validated PlaybackConfig from a raw dictionary."""
        raw = data if isinstance(data, dict) else {}
        return cls(
            grace_period_seconds=_clamp_int(raw.get("grace_period_seconds"), 10, 1),
            seek_step_seconds=_clamp_int(raw.get("seek_step_seconds"), 15, 1),
        )


@dataclass
class DisplayConfig:
    """Display power-saving, sleep timeout, daytime mascot, and ambient UI settings."""

    idle_timeout_seconds: int = 300
    sleep_mode_enabled: bool = True
    day_mascot_start: str = "08:00"
    day_mascot_end: str = "17:00"
    ambient_ui_enabled: bool = True

    @classmethod
    def from_dict(cls, data: Any) -> "DisplayConfig":
        """Build a validated DisplayConfig from a raw dictionary."""
        raw = data if isinstance(data, dict) else {}
        return cls(
            idle_timeout_seconds=_clamp_int(raw.get("idle_timeout_seconds"), 300, 10),
            sleep_mode_enabled=_parse_bool(raw.get("sleep_mode_enabled"), True),
            day_mascot_start=_parse_time_str(raw.get("day_mascot_start"), "08:00"),
            day_mascot_end=_parse_time_str(raw.get("day_mascot_end"), "17:00"),
            ambient_ui_enabled=_parse_bool(raw.get("ambient_ui_enabled"), True),
        )


@dataclass
class UsageLimitsConfig:
    """Bedtime / permitted listening hours configuration."""

    enabled: bool = False
    morning_start: str = "07:00"
    evening_end: str = "20:00"
    weekend_morning_start: str = "08:00"
    weekend_evening_end: str = "21:00"

    @classmethod
    def from_dict(cls, data: Any) -> "UsageLimitsConfig":
        """Build a validated UsageLimitsConfig from a raw dictionary."""
        raw = data if isinstance(data, dict) else {}
        return cls(
            enabled=_parse_bool(raw.get("enabled"), False),
            morning_start=_parse_time_str(raw.get("morning_start"), "07:00"),
            evening_end=_parse_time_str(raw.get("evening_end"), "20:00"),
            weekend_morning_start=_parse_time_str(raw.get("weekend_morning_start"), "08:00"),
            weekend_evening_end=_parse_time_str(raw.get("weekend_evening_end"), "21:00"),
        )


@dataclass
class CloudConfig:
    """Outbound JoniBox Cloud server connection and sync throttling configuration."""

    server_url: str = "https://jonibox.example.com"
    heartbeat_interval_seconds: int = 30
    max_download_rate_kbps: int = 0
    min_free_disk_mb: int = 500

    @classmethod
    def from_dict(cls, data: Any) -> "CloudConfig":
        """Build a validated CloudConfig from a raw dictionary."""
        raw = data if isinstance(data, dict) else {}
        raw_url = str(raw.get("server_url") or "https://jonibox.example.com").strip().rstrip("/")
        if not raw_url.startswith(("http://", "https://")):
            raw_url = "https://jonibox.example.com"
        return cls(
            server_url=raw_url,
            heartbeat_interval_seconds=_clamp_int(
                raw.get("heartbeat_interval_seconds"), 30, 5, 300
            ),
            max_download_rate_kbps=_clamp_int(
                raw.get("max_download_rate_kbps"), 0, 0, 100000
            ),
            min_free_disk_mb=_clamp_int(
                raw.get("min_free_disk_mb"), 500, 50, 50000
            ),
        )


@dataclass
class RadioConfig:
    """Web radio playback, reconnect, and timeout configuration."""

    enabled: bool = True
    reconnect_attempts: int = 3
    reconnect_delay_seconds: int = 3
    connect_timeout_seconds: int = 10

    @classmethod
    def from_dict(cls, data: Any) -> "RadioConfig":
        """Build a validated RadioConfig from a raw dictionary."""
        raw = data if isinstance(data, dict) else {}
        return cls(
            enabled=_parse_bool(raw.get("enabled"), True),
            reconnect_attempts=_clamp_int(raw.get("reconnect_attempts"), 3, 0, 10),
            reconnect_delay_seconds=_clamp_int(raw.get("reconnect_delay_seconds"), 3, 1, 30),
            connect_timeout_seconds=_clamp_int(raw.get("connect_timeout_seconds"), 10, 2, 60),
        )


@dataclass
class AnnouncementConfig:
    """Parent smartphone and desktop announcement behavior configuration."""

    enabled: bool = True
    min_volume: int = 60
    chime_enabled: bool = True
    display_hold_seconds: int = 6
    tts_engine: str = "auto"
    piper_model: str = DEFAULT_PIPER_MODEL_PATH
    piper_length_scale: float = 1.0

    @classmethod
    def from_dict(cls, data: Any) -> "AnnouncementConfig":
        """Build a validated AnnouncementConfig from a raw dictionary."""
        raw = data if isinstance(data, dict) else {}
        raw_engine = str(raw.get("tts_engine", "auto") or "auto").strip().lower()
        tts_engine = raw_engine if raw_engine in VALID_TTS_ENGINES else "auto"

        raw_model = raw.get("piper_model", DEFAULT_PIPER_MODEL_PATH)
        piper_model = str(raw_model).strip() if raw_model is not None else ""
        if not piper_model or "\x00" in piper_model:
            piper_model = DEFAULT_PIPER_MODEL_PATH

        return cls(
            enabled=_parse_bool(raw.get("enabled"), True),
            min_volume=_clamp_int(raw.get("min_volume"), 60, 0, 100),
            chime_enabled=_parse_bool(raw.get("chime_enabled"), True),
            display_hold_seconds=_clamp_int(raw.get("display_hold_seconds"), 6, 1, 60),
            tts_engine=tts_engine,
            piper_model=piper_model,
            piper_length_scale=_clamp_float(raw.get("piper_length_scale"), 1.0, 0.5, 2.0),
        )


@dataclass
class AudioNormalizationConfig:
    """Automatic volume normalization settings for ReplayGain and live web radio."""

    enabled: bool = True
    mode: str = "album"
    target_lufs: float = -18.0
    preamp_db: float = 0.0
    untagged_fallback_db: float = -3.0
    radio_leveling_enabled: bool = True
    radio_gain_db: float = -4.0
    prevent_clipping: bool = True

    @classmethod
    def from_dict(cls, data: Any) -> "AudioNormalizationConfig":
        """Build a validated AudioNormalizationConfig from a raw dictionary."""
        raw = data if isinstance(data, dict) else {}
        raw_mode = str(raw.get("mode", "album") or "album").strip().lower()
        mode = raw_mode if raw_mode in ("album", "track") else "album"
        return cls(
            enabled=_parse_bool(raw.get("enabled"), True),
            mode=mode,
            target_lufs=_clamp_float(raw.get("target_lufs"), -18.0, -30.0, -8.0),
            preamp_db=_clamp_float(raw.get("preamp_db"), 0.0, -15.0, 15.0),
            untagged_fallback_db=_clamp_float(raw.get("untagged_fallback_db"), -3.0, -15.0, 15.0),
            radio_leveling_enabled=_parse_bool(raw.get("radio_leveling_enabled"), True),
            radio_gain_db=_clamp_float(raw.get("radio_gain_db"), -4.0, -15.0, 6.0),
            prevent_clipping=_parse_bool(raw.get("prevent_clipping"), True),
        )


@dataclass
class JoniBoxConfig:
    """Top-level persistent JoniBox device configuration."""

    version: int = 1
    device_name: str = "JoniBox"
    volume: VolumeConfig = field(default_factory=VolumeConfig)
    playback: PlaybackConfig = field(default_factory=PlaybackConfig)
    display: DisplayConfig = field(default_factory=DisplayConfig)
    usage_limits: UsageLimitsConfig = field(default_factory=UsageLimitsConfig)
    cloud: CloudConfig = field(default_factory=CloudConfig)
    radio: RadioConfig = field(default_factory=RadioConfig)
    announcement: AnnouncementConfig = field(default_factory=AnnouncementConfig)
    audio_normalization: AudioNormalizationConfig = field(default_factory=AudioNormalizationConfig)

    @classmethod
    def from_dict(cls, data: dict[str, Any]) -> "JoniBoxConfig":
        """Validate and deserialize a complete or partial configuration dictionary."""
        raw = data if isinstance(data, dict) else {}
        device_name = str(raw.get("device_name") or "JoniBox").strip() or "JoniBox"
        return cls(
            version=_clamp_int(raw.get("version"), 1, 1),
            device_name=device_name,
            volume=VolumeConfig.from_dict(raw.get("volume")),
            playback=PlaybackConfig.from_dict(raw.get("playback")),
            display=DisplayConfig.from_dict(raw.get("display")),
            usage_limits=UsageLimitsConfig.from_dict(raw.get("usage_limits")),
            cloud=CloudConfig.from_dict(raw.get("cloud")),
            radio=RadioConfig.from_dict(raw.get("radio")),
            announcement=AnnouncementConfig.from_dict(raw.get("announcement")),
            audio_normalization=AudioNormalizationConfig.from_dict(
                raw.get("audio_normalization")
            ),
        )

    def to_dict(self) -> dict[str, Any]:
        """Serialize configuration dataclasses into a plain JSON-compatible dict."""
        return asdict(self)


def resolve_jonibox_home() -> str:
    """Resolve the active JoniBox installation directory.

    Priority:
    1. Explicit ``JONIBOX_HOME`` environment variable (set by jonibox.service).
    2. ``_REPO_ROOT`` if it contains ``config.json`` or ``device_credentials.json``
       (ensures installations under custom usernames like ``/home/pi`` take
       precedence even if ``/home/jonibox`` also exists).
    3. Legacy ``/home/jonibox`` if present.
    4. ``_REPO_ROOT`` fallback.
    """
    env_home = os.environ.get("JONIBOX_HOME", "").strip()
    if env_home:
        return env_home
    if os.path.isfile(os.path.join(_REPO_ROOT, "config.json")) or os.path.isfile(
        os.path.join(_REPO_ROOT, "device_credentials.json")
    ):
        return _REPO_ROOT
    pi_home = "/home/jonibox"
    if os.path.isdir(pi_home):
        return pi_home
    return _REPO_ROOT


def resolve_config_path() -> str:
    """Resolve the active config.json path for Pi or development environments."""
    env_path = os.environ.get("JONIBOX_CONFIG_PATH")
    if env_path:
        return env_path
    return os.path.join(resolve_jonibox_home(), "config.json")


def resolve_music_dir() -> str:
    """Resolve the root directory containing album folders."""
    env_path = os.environ.get("JONIBOX_MUSIC_DIR")
    if env_path:
        return env_path
    home_music = os.path.join(resolve_jonibox_home(), "music")
    if os.path.isdir(home_music):
        return home_music
    pi_music = "/home/jonibox/music"
    if os.path.isdir(pi_music):
        return pi_music
    return home_music


def resolve_mpv_socket() -> str:
    """Resolve the IPC socket path used to communicate with mpv."""
    return os.environ.get("JONIBOX_MPV_SOCKET") or "/tmp/mpvsocket"


def resolve_alarms_dir() -> str:
    """Resolve the directory containing local MP3 alarm ringtones."""
    env_path = os.environ.get("JONIBOX_ALARMS_DIR")
    if env_path:
        return env_path
    return os.path.join(resolve_jonibox_home(), "Alarms")


def resolve_alarms_file() -> str:
    """Resolve the persistent alarms.json path for Pi or development environments."""
    env_path = os.environ.get("JONIBOX_ALARMS_FILE")
    if env_path:
        return env_path
    return os.path.join(resolve_jonibox_home(), "alarms.json")


def resolve_credentials_path() -> str:
    """Resolve the persistent device_credentials.json path (chmod 600 on POSIX)."""
    env_path = os.environ.get("JONIBOX_CREDENTIALS_PATH")
    if env_path:
        return env_path
    return os.path.join(resolve_jonibox_home(), "device_credentials.json")


def resolve_piper_dir() -> str:
    """Resolve the directory storing offline Piper TTS ONNX voice models."""
    env_path = os.environ.get("JONIBOX_PIPER_DIR")
    if env_path:
        return env_path
    return os.path.join(resolve_jonibox_home(), "assets", "piper")


def _resolve_asset_paths(filename: str) -> list[str]:
    """Return ordered, deduplicated candidate file paths for a mascot asset."""
    home_dir = resolve_jonibox_home()
    candidates = [
        os.path.join(home_dir, "music", filename),
        os.path.join(home_dir, filename),
        os.path.join(resolve_music_dir(), filename),
        os.path.join(home_dir, "assets", filename),
        os.path.join(_REPO_ROOT, "assets", filename),
        f"/home/jonibox/music/{filename}",
        f"/home/jonibox/{filename}",
    ]
    deduped: list[str] = []
    for path in candidates:
        if path not in deduped:
            deduped.append(path)
    return deduped


def resolve_day_mascot_paths() -> list[str]:
    """Return ordered candidate file paths for the daytime idle mascot illustration."""
    return _resolve_asset_paths("idle_mascot_day.jpg")


def resolve_evening_mascot_paths() -> list[str]:
    """Return ordered candidate file paths for the evening idle mascot illustration."""
    deduped: list[str] = []
    for path in (
        _resolve_asset_paths("idle_mascot_evening.jpg")
        + _resolve_asset_paths("idle_mascot.jpg")
    ):
        if path not in deduped:
            deduped.append(path)
    return deduped


def resolve_mascot_paths() -> list[str]:
    """Return ordered candidate file paths for the idle mascot illustration."""
    return resolve_evening_mascot_paths()


def resolve_bedtime_mascot_paths() -> list[str]:
    """Return ordered candidate file paths for the bedtime mascot illustration."""
    return _resolve_asset_paths("bedtime_mascot.jpg")


class ConfigManager:
    """Thread-safe manager for loading, validating, and persisting config.json."""

    def __init__(self, config_path: Optional[str] = None) -> None:
        self.config_path: str = config_path or resolve_config_path()
        self._lock = threading.RLock()
        self._config: JoniBoxConfig = self.load()

    def load(self) -> JoniBoxConfig:
        """Load and validate configuration from disk, creating defaults if missing."""
        with self._lock:
            if not os.path.exists(self.config_path):
                logger.info("Config file %s not found; using default configuration.", self.config_path)
                self._config = JoniBoxConfig()
                return self._config

            try:
                with open(self.config_path, "r", encoding="utf-8") as handle:
                    raw_data = json.load(handle)
                if not isinstance(raw_data, dict):
                    raise ValueError("Configuration root must be a JSON object.")
                self._config = JoniBoxConfig.from_dict(raw_data)
            except (OSError, ValueError, json.JSONDecodeError) as exc:
                logger.warning("Failed to load config from %s (%s); falling back to defaults.", self.config_path, exc)
                self._config = JoniBoxConfig()
            return self._config

    def save(self, config: Optional[JoniBoxConfig] = None) -> bool:
        """Persist the active or supplied configuration atomically to disk."""
        with self._lock:
            target = config if config is not None else self._config
            self._config = target
            parent_dir = os.path.dirname(os.path.abspath(self.config_path))
            if parent_dir:
                os.makedirs(parent_dir, exist_ok=True)

            tmp_path: Optional[str] = None
            try:
                fd, tmp_path = tempfile.mkstemp(prefix=".config_", suffix=".tmp", dir=parent_dir or ".")
                with os.fdopen(fd, "w", encoding="utf-8") as handle:
                    json.dump(target.to_dict(), handle, indent=2, ensure_ascii=False)
                    handle.write("\n")
                    handle.flush()
                    os.fsync(handle.fileno())
                os.replace(tmp_path, self.config_path)
                return True
            except OSError as exc:
                logger.error("Failed to save configuration to %s: %s", self.config_path, exc)
                if tmp_path and os.path.exists(tmp_path):
                    try:
                        os.remove(tmp_path)
                    except OSError:
                        pass
                return False

    def update(self, partial_data: dict[str, Any]) -> JoniBoxConfig:
        """Merge partial dictionary updates, validate them, and persist to disk."""
        with self._lock:
            merged = _deep_merge(self._config.to_dict(), partial_data)
            validated = JoniBoxConfig.from_dict(merged)
            self.save(validated)
            return self._config

    def get_config(self) -> JoniBoxConfig:
        """Return the current in-memory validated configuration."""
        with self._lock:
            return self._config
