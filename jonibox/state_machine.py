"""Central deterministic playback and display state machine for JoniBox."""

from dataclasses import dataclass, field
from datetime import datetime, timezone
from enum import Enum
import logging
import os
import re
import threading
import time
from typing import Any, Callable, Optional

from jonibox.alarm_manager import AlarmEntry, AlarmManager
from jonibox.announcement_manager import AnnouncementManager
from jonibox.audio_engine import AudioEngine
from jonibox.cloud.protocol import (
    ACTION_PROGRESS_UPDATED,
    ACTION_STATISTICS_DELTA,
    ACTION_STATUS_SNAPSHOT,
    ACTION_UNKNOWN_TAG_SCANNED,
)
from jonibox.config_manager import (
    ConfigManager,
    DisplayConfig,
    UsageLimitsConfig,
    resolve_alarms_dir,
)
from jonibox.display_manager import DisplayManager
from jonibox.library_scanner import Album, LibraryScanner, RadioStation
from jonibox.statistics_manager import AlbumStatistics, StatisticsManager

logger = logging.getLogger(__name__)

_TIME_RE = re.compile(r"^([01]\d|2[0-3]):([0-5]\d)$")


class ScreenMode(Enum):
    """High-level display modes rendered by the JoniBox UI."""

    IDLE = "idle"
    PLAYING = "playing"
    TAG_REMOVED_GRACE = "tag_removed_grace"
    UNKNOWN_TAG = "unknown_tag"
    BEDTIME = "bedtime"
    PAIRING = "pairing"
    ERROR = "error"


@dataclass
class _ActiveAnnouncement:
    """Transient state for an active parent announcement and interrupted playback snapshot."""

    text: str
    icon: str
    phase: str
    resume_playback: bool
    started_at: float
    audio_finished_at: float
    hold_seconds: float
    cleanup_paths: list[str] = field(default_factory=list)
    previous_virtual_volume: float = 35.0
    was_playing: bool = False
    was_radio: bool = False
    saved_tag_id: Optional[str] = None
    saved_track_index: int = 0
    saved_time_pos: float = 0.0
    saved_radio_station_index: int = 0


@dataclass
class _ActiveAlarm:
    """Transient state for a ringing or snoozed JoniBox alarm."""

    alarm: AlarmEntry
    state: str
    started_at: float
    ring_started_at: float
    snooze_count: int = 0
    snooze_until: Optional[float] = None
    previous_virtual_volume: float = 35.0
    is_test: bool = False
    using_chime_fallback: bool = False
    last_fade_volume: float = 5.0


def _time_str_to_minutes(time_str: str, default_minutes: int) -> int:
    """Convert an HH:MM 24-hour string into minutes since midnight."""
    match = _TIME_RE.match(time_str.strip()) if isinstance(time_str, str) else None
    if not match:
        return default_minutes
    return int(match.group(1)) * 60 + int(match.group(2))


def _is_in_time_window(start_minutes: int, end_minutes: int, current_minutes: int) -> bool:
    """Return True when current_minutes lies within the [start, end) clock window."""
    if start_minutes == end_minutes:
        return False
    if start_minutes < end_minutes:
        return start_minutes <= current_minutes < end_minutes
    return current_minutes >= start_minutes or current_minutes < end_minutes


def is_within_usage_hours(limits: UsageLimitsConfig, dt: Optional[datetime] = None) -> bool:
    """Return True when the given datetime falls inside permitted listening hours."""
    if not limits.enabled:
        return True

    current_dt = datetime.now() if dt is None else dt
    is_weekend = current_dt.weekday() >= 5
    start_str = limits.weekend_morning_start if is_weekend else limits.morning_start
    end_str = limits.weekend_evening_end if is_weekend else limits.evening_end

    start_minutes = _time_str_to_minutes(start_str, 8 * 60 if is_weekend else 7 * 60)
    end_minutes = _time_str_to_minutes(end_str, 21 * 60 if is_weekend else 20 * 60)
    current_minutes = current_dt.hour * 60 + current_dt.minute
    return _is_in_time_window(start_minutes, end_minutes, current_minutes)


def is_daytime_mascot_hours(display_cfg: DisplayConfig, dt: Optional[datetime] = None) -> bool:
    """Return True when the given datetime falls inside the daytime mascot window."""
    current_dt = datetime.now() if dt is None else dt
    start_minutes = _time_str_to_minutes(display_cfg.day_mascot_start, 8 * 60)
    end_minutes = _time_str_to_minutes(display_cfg.day_mascot_end, 17 * 60)
    current_minutes = current_dt.hour * 60 + current_dt.minute
    return _is_in_time_window(start_minutes, end_minutes, current_minutes)


class StateMachine:
    """Coordinates RFID events, music library lookup, and MPV playback state."""

    STATUS_POLL_INTERVAL_SECONDS: float = 0.4
    AUDIOBOOK_RESUME_REWIND_SECONDS: float = 10.0
    AUDIOBOOK_AUTOSAVE_INTERVAL_SECONDS: float = 5.0

    def __init__(
        self,
        config_manager: ConfigManager,
        library_scanner: LibraryScanner,
        audio_engine: AudioEngine,
        display_manager: Optional[DisplayManager] = None,
        statistics_manager: Optional[StatisticsManager] = None,
        alarm_manager: Optional[AlarmManager] = None,
        announcement_manager: Optional[AnnouncementManager] = None,
    ) -> None:
        self.config_manager: ConfigManager = config_manager
        self.library_scanner: LibraryScanner = library_scanner
        self.audio_engine: AudioEngine = audio_engine
        self.display_manager: DisplayManager = display_manager or DisplayManager(config_manager)
        self.statistics_manager: StatisticsManager = statistics_manager or StatisticsManager()
        if alarm_manager is not None:
            self.alarm_manager: AlarmManager = alarm_manager
        else:
            cfg_dir = os.path.dirname(os.path.abspath(config_manager.config_path))
            self.alarm_manager = AlarmManager(
                alarms_file=os.path.join(cfg_dir, "alarms.json"),
                alarms_dir=resolve_alarms_dir(),
            )
        self.announcement_manager: AnnouncementManager = announcement_manager or AnnouncementManager()
        self._lock = threading.RLock()

        config = self.config_manager.get_config()

        self.current_tag: Optional[str] = None
        self.current_album: Optional[Album] = None
        self.is_playing: bool = False
        self.tag_present: bool = False
        self.tag_removed_time: float = 0.0

        self.saved_track_index: int = 0
        self.saved_time_pos: float = 0.0

        self.unknown_tag_display: Optional[str] = None
        self.last_unknown_tag: Optional[str] = None
        self.error_message: Optional[str] = None
        self.pairing_state: Optional[Any] = None

        self._grace_expired_committed: bool = False
        self.committed_resume_state: Optional[tuple[str, int, float]] = None

        self.track_title: str = ""
        self.track_artist: str = ""
        self.track_album: str = ""
        self.time_pos: float = 0.0
        self.duration: float = 0.0
        self.volume_val: float = float(config.volume.startup_volume)
        self._applied_hardware_limit: int = config.volume.max_hardware_limit
        self.last_poll_time: float = 0.0
        self._last_audiobook_save_time: float = 0.0

        self.radio_state: Optional[str] = None
        self.radio_error_message: Optional[str] = None
        self.radio_station_index: int = 0
        self._radio_reconnect_attempts: int = 0
        self._radio_next_reconnect_time: float = 0.0
        self._radio_connect_started_at: float = 0.0
        self._radio_last_live_tick: float = 0.0

        self._announcement: Optional[_ActiveAnnouncement] = None
        self._announcement_last_poll: float = 0.0

        self._active_alarm: Optional[_ActiveAlarm] = None
        self._pending_alarm: Optional[AlarmEntry] = None
        self._last_alarm_check_second: int = -1

        self._cloud_event_sink: Optional[Callable[[str, dict[str, Any]], Any]] = None
        self._last_status_fingerprint: Optional[tuple[Any, ...]] = None
        self._last_status_push_time: float = 0.0
        self.statistics_manager.on_stats_saved = self._on_statistics_saved

        self.audio_engine.max_hardware_limit = self._applied_hardware_limit
        self.audio_engine.virtual_volume = self.volume_val
        if hasattr(self.audio_engine, "normalization_config"):
            self.audio_engine.normalization_config = config.audio_normalization
        if hasattr(self.audio_engine, "_applied_replaygain_props") and hasattr(
            self.audio_engine, "build_mpv_replaygain_properties"
        ):
            self.audio_engine._applied_replaygain_props = (
                self.audio_engine.build_mpv_replaygain_properties(config.audio_normalization)
            )

    def set_cloud_event_sink(
        self,
        sink: Optional[Callable[[str, dict[str, Any]], Any]],
    ) -> None:
        """Attach or detach an outbound cloud event sink callback(action, payload)."""
        with self._lock:
            self._cloud_event_sink = sink
            self._last_status_fingerprint = None
            self._last_status_push_time = 0.0

    def _emit_cloud_event(self, action: str, payload: dict[str, Any]) -> None:
        """Forward a cloud event to the attached sink without raising."""
        sink = self._cloud_event_sink
        if sink is None:
            return
        try:
            sink(action, payload)
        except Exception as exc:
            logger.debug("Cloud event sink failed for %s: %s", action, exc)

    def _on_statistics_saved(self, album: Album, stats: AlbumStatistics) -> None:
        """Emit STATISTICS_DELTA whenever album statistics are persisted."""
        if self._cloud_event_sink is None:
            return
        self._emit_cloud_event(
            ACTION_STATISTICS_DELTA,
            {
                "albums": [
                    {
                        "album_id": album.album_id,
                        "tag_id": album.tag_id,
                        "titel": album.titel,
                        "interpret": album.interpret,
                        "album_stats": stats.album_stats.to_dict(),
                        "tracks": {
                            filename: track.to_dict()
                            for filename, track in stats.tracks.items()
                        },
                    }
                ]
            },
        )

    def _status_fingerprint(self, snapshot: dict[str, Any]) -> tuple[Any, ...]:
        alarm_info = snapshot.get("alarm") if isinstance(snapshot.get("alarm"), dict) else {}
        ann_info = (
            snapshot.get("announcement")
            if isinstance(snapshot.get("announcement"), dict)
            else {}
        )
        return (
            snapshot.get("screen_mode"),
            snapshot.get("is_playing"),
            snapshot.get("is_bedtime"),
            snapshot.get("is_sleeping"),
            snapshot.get("tag_present"),
            snapshot.get("current_tag"),
            snapshot.get("last_unknown_tag"),
            snapshot.get("error_message"),
            snapshot.get("radio_state"),
            snapshot.get("station_name"),
            snapshot.get("station_index"),
            snapshot.get("track_title"),
            snapshot.get("track_artist"),
            snapshot.get("track_album"),
            snapshot.get("track_index"),
            snapshot.get("virtual_volume"),
            snapshot.get("max_hardware_limit"),
            alarm_info.get("state"),
            alarm_info.get("active_alarm_id"),
            ann_info.get("active"),
            ann_info.get("phase"),
            ann_info.get("text"),
            ann_info.get("icon"),
        )

    def _maybe_emit_status_snapshot(
        self,
        now: Optional[float] = None,
        force: bool = False,
    ) -> None:
        """Emit STATUS_SNAPSHOT when state changed or periodically while playing."""
        if self._cloud_event_sink is None:
            return
        current_time = time.time() if now is None else float(now)
        snapshot = self.get_status_snapshot(current_time)
        fingerprint = self._status_fingerprint(snapshot)
        periodic_playing = (
            self.is_playing
            and (current_time - self._last_status_push_time) >= 5.0
        )
        if force or fingerprint != self._last_status_fingerprint or periodic_playing:
            self._last_status_fingerprint = fingerprint
            self._last_status_push_time = current_time
            self._emit_cloud_event(ACTION_STATUS_SNAPSHOT, snapshot)

    def _reset_radio_state(self) -> None:
        """Reset all transient live web radio playback and reconnect state."""
        self.radio_state = None
        self.radio_error_message = None
        self.radio_station_index = 0
        self._radio_reconnect_attempts = 0
        self._radio_next_reconnect_time = 0.0
        self._radio_connect_started_at = 0.0
        self._radio_last_live_tick = 0.0

    def is_radio_active(self) -> bool:
        """Return True when the currently loaded tile is a live web radio tile."""
        with self._lock:
            return self.current_album is not None and self.current_album.is_radio

    def get_current_radio_station(self) -> Optional[RadioStation]:
        """Return the active RadioStation for the loaded radio tile, if any."""
        with self._lock:
            album = self.current_album
            if album is None or not album.is_radio:
                return None
            if album.stations:
                idx = max(0, min(len(album.stations) - 1, int(self.radio_station_index)))
                return album.stations[idx]
            if album.stream_url:
                return RadioStation(
                    name=album.titel,
                    stream_url=album.stream_url,
                    subtitle=album.interpret,
                )
            return None

    def _start_radio_station(
        self,
        station_index: int,
        now: float,
        reset_retries: bool = True,
    ) -> None:
        """Start or reconnect a specific station index on the active radio tile."""
        album = self.current_album
        if album is None or not album.is_radio:
            return
        stations = album.stations
        if not stations and album.stream_url:
            stations = [
                RadioStation(
                    name=album.titel,
                    stream_url=album.stream_url,
                    subtitle=album.interpret,
                )
            ]
        if not stations:
            self.radio_state = "error"
            self.radio_error_message = "Kein gültiger Livestream hinterlegt."
            self.is_playing = False
            return

        clamped_idx = max(0, min(len(stations) - 1, int(station_index)))
        station = stations[clamped_idx]
        self.radio_station_index = clamped_idx
        self.saved_track_index = clamped_idx
        self.saved_time_pos = 0.0
        self.time_pos = 0.0
        self.duration = 0.0
        self.error_message = None
        self.radio_error_message = None
        if reset_retries:
            self._radio_reconnect_attempts = 0
            self._radio_next_reconnect_time = 0.0
        self._radio_connect_started_at = now
        self._radio_last_live_tick = now

        self.track_artist = station.name
        self.track_title = station.subtitle or "Verbinde …"
        self.track_album = album.titel

        cfg = self.config_manager.get_config()
        if self.audio_engine.load_stream(
            station.stream_url,
            connect_timeout_seconds=cfg.radio.connect_timeout_seconds,
        ):
            self.radio_state = "connecting"
            self.is_playing = True
        else:
            self.radio_state = "error"
            self.radio_error_message = "Ungültige Stream-Adresse."
            self.is_playing = False

    def retry_radio_stream(self, now: Optional[float] = None) -> None:
        """Manually retry connecting the active radio stream after an error."""
        current_time = time.time() if now is None else float(now)
        with self._lock:
            if not self.tag_present or self.current_album is None or not self.current_album.is_radio:
                return
            if self.is_bedtime(current_time):
                return
            cfg = self.config_manager.get_config()
            if not cfg.radio.enabled:
                self.error_message = "Webradio ist gerade ausgeschaltet."
                return
            self._start_radio_station(self.radio_station_index, current_time, reset_retries=True)
            self.statistics_manager.on_playback_resumed(
                self.current_album,
                self.radio_station_index,
                0.0,
                now=current_time,
            )

    def is_bedtime(self, now: Optional[float] = None) -> bool:
        """Return True if usage limits are active and current time is outside allowed hours."""
        limits = self.config_manager.get_config().usage_limits
        if not limits.enabled:
            return False
        current_dt = datetime.now() if now is None else datetime.fromtimestamp(float(now))
        return not is_within_usage_hours(limits, current_dt)

    def is_day_mascot_active(self, now: Optional[float] = None) -> bool:
        """Return True when the daytime idle mascot should be shown."""
        display_cfg = self.config_manager.get_config().display
        current_dt = datetime.now() if now is None else datetime.fromtimestamp(float(now))
        return is_daytime_mascot_hours(display_cfg, current_dt)

    def notify_user_activity(self, now: Optional[float] = None) -> bool:
        """Record touch/interaction activity and return True if it woke the screen."""
        return self.display_manager.notify_activity(now=now)

    def get_real_volume(self) -> float:
        """Return the hardware-capped mpv volume corresponding to current virtual volume."""
        with self._lock:
            limit = self.config_manager.get_config().volume.max_hardware_limit
            return AudioEngine.virtual_to_real_volume(self.volume_val, limit)

    def set_virtual_volume(self, virtual_volume: float, persist: bool = False) -> float:
        """Set virtual volume (0-100%) and apply the mapped limit to the audio engine."""
        with self._lock:
            clamped = max(0.0, min(100.0, float(virtual_volume)))
            self.volume_val = clamped
            if persist:
                updated_cfg = self.config_manager.update(
                    {"volume": {"current_virtual_volume": int(round(clamped))}}
                )
                max_limit = updated_cfg.volume.max_hardware_limit
            else:
                cfg = self.config_manager.get_config()
                cfg.volume.current_virtual_volume = int(round(clamped))
                max_limit = cfg.volume.max_hardware_limit

            self._applied_hardware_limit = max_limit
            real_vol = self.audio_engine.set_virtual_volume(clamped, max_limit)
            self._maybe_emit_status_snapshot()
            return real_vol

    def _persist_audiobook_progress(self, now: Optional[float] = None) -> None:
        """Persist current track index and timestamp to album.json for audiobooks."""
        if self.current_album is not None and self.current_album.audiobook:
            self.current_album.saved_track_index = self.saved_track_index
            self.current_album.saved_time_pos = self.saved_time_pos
            self.library_scanner.save_audiobook_progress(
                self.current_album.tag_id,
                self.saved_track_index,
                self.saved_time_pos,
            )
            self._last_audiobook_save_time = time.time() if now is None else float(now)
            self._emit_cloud_event(
                ACTION_PROGRESS_UPDATED,
                {
                    "album_id": self.current_album.album_id,
                    "tag_id": self.current_album.tag_id,
                    "saved_track_index": self.saved_track_index,
                    "saved_time_pos": round(self.saved_time_pos, 2),
                },
            )

    @staticmethod
    def _resolve_track_index(
        album: Optional[Album],
        playlist_pos: int,
        media_path: Optional[str],
    ) -> int:
        """Resolve the true 0-based album track index using mpv's active file path first."""
        if album is not None and not album.is_radio and album.files:
            if media_path:
                target_norm = os.path.normpath(media_path)
                for idx, candidate in enumerate(album.files):
                    if os.path.normpath(candidate) == target_norm:
                        return idx
                target_base = os.path.basename(media_path)
                if target_base:
                    for idx, candidate in enumerate(album.files):
                        if os.path.basename(candidate) == target_base:
                            return idx
            return max(0, min(len(album.files) - 1, int(playlist_pos)))
        return max(0, int(playlist_pos))

    def _pause_and_save_position(self, now: Optional[float] = None) -> None:
        """Save current track index and timestamp from mpv and pause playback."""
        if self.current_album is not None:
            if self.current_album.is_radio:
                self.audio_engine.stop()
                self.radio_state = "paused"
                self._radio_next_reconnect_time = 0.0
                self.statistics_manager.on_playback_paused(
                    now=now,
                    time_pos=self.time_pos,
                    duration=0.0,
                )
            else:
                pos_now = self.audio_engine.get_property("time-pos", self.saved_time_pos)
                idx_now = self.audio_engine.get_property("playlist-pos", self.saved_track_index)
                path_now = self.audio_engine.get_property("path", None)
                if isinstance(pos_now, (int, float)) and not isinstance(pos_now, bool):
                    self.saved_time_pos = max(0.0, float(pos_now))
                parsed_idx = (
                    int(idx_now)
                    if isinstance(idx_now, (int, float)) and not isinstance(idx_now, bool)
                    else self.saved_track_index
                )
                self.saved_track_index = self._resolve_track_index(
                    self.current_album,
                    parsed_idx,
                    path_now if isinstance(path_now, str) else None,
                )
                self.audio_engine.pause()
                self._persist_audiobook_progress(now=now)
                self.statistics_manager.on_playback_paused(
                    now=now,
                    time_pos=self.saved_time_pos,
                    duration=self.duration,
                )

        self.is_playing = False

    def _controls_locked(self, now: Optional[float] = None) -> bool:
        """Return True when touch playback controls must ignore input."""
        if self._announcement is not None or self._active_alarm is not None:
            return True
        return not self.tag_present or self.current_album is None or self.is_bedtime(now)

    def is_announcement_active(self) -> bool:
        """Return True while a parent announcement overlay or audio is active."""
        with self._lock:
            return self._announcement is not None

    def get_announcement_status(self) -> dict[str, Any]:
        """Return a JSON-serializable summary of the active announcement state."""
        with self._lock:
            if self._announcement is None:
                return {
                    "active": False,
                    "text": "",
                    "icon": "",
                    "phase": None,
                }
            return {
                "active": True,
                "text": self._announcement.text,
                "icon": self._announcement.icon,
                "phase": self._announcement.phase,
            }

    @staticmethod
    def _cleanup_announcement_files(paths: list[str]) -> None:
        """Remove temporary TTS or uploaded voice files while preserving chime and preset cache."""
        for path in paths:
            if not path:
                continue
            try:
                basename = os.path.basename(path)
                if basename == "chime.wav":
                    continue
                parent_name = os.path.basename(os.path.dirname(os.path.abspath(path)))
                if parent_name == "cache" and basename.startswith("preset_"):
                    continue
                if os.path.isfile(path):
                    os.remove(path)
            except OSError as exc:
                logger.debug("Could not delete announcement temp file %s: %s", path, exc)

    def _finish_announcement(self, current_time: float, stop_audio: bool = True) -> None:
        """Tear down active announcement, restore volume, and resume interrupted playback."""
        ann = self._announcement
        if ann is None:
            return
        self._announcement = None
        self._announcement_last_poll = 0.0

        if stop_audio:
            self.audio_engine.stop()

        cfg = self.config_manager.get_config()
        max_limit = cfg.volume.max_hardware_limit
        self._applied_hardware_limit = max_limit
        self.volume_val = ann.previous_virtual_volume
        self.audio_engine.set_virtual_volume(self.volume_val, max_limit)

        self._cleanup_announcement_files(ann.cleanup_paths)

        if self._pending_alarm is not None:
            pending = self._pending_alarm
            self._pending_alarm = None
            self._start_alarm(
                pending,
                current_time,
                is_test=False,
                override_previous_volume=ann.previous_virtual_volume,
            )
            return

        should_resume = (
            ann.was_playing
            and ann.resume_playback
            and self.tag_present
            and not self.is_bedtime(current_time)
            and self.current_album is not None
            and self.current_tag == ann.saved_tag_id
        )
        if not should_resume or self.current_album is None:
            return

        if ann.was_radio and self.current_album.is_radio:
            if not cfg.radio.enabled:
                self.radio_state = "error"
                self.error_message = "Webradio ist gerade ausgeschaltet."
                return
            self._start_radio_station(
                ann.saved_radio_station_index,
                current_time,
                reset_retries=True,
            )
            self.statistics_manager.on_playback_resumed(
                self.current_album,
                ann.saved_radio_station_index,
                0.0,
                now=current_time,
            )
            return

        if not self.current_album.is_radio and self.current_album.files:
            target_idx = max(0, min(len(self.current_album.files) - 1, int(ann.saved_track_index)))
            target_pos = max(0.0, float(ann.saved_time_pos))
            self.saved_track_index = target_idx
            self.saved_time_pos = target_pos
            self.time_pos = target_pos
            self.last_poll_time = 0.0
            self.audio_engine.load_album_files(
                self.current_album.files,
                start_index=target_idx,
                start_time_pos=target_pos,
            )
            self.is_playing = True
            if self.current_album.audiobook:
                self._last_audiobook_save_time = current_time
            self.statistics_manager.on_playback_resumed(
                self.current_album,
                target_idx,
                target_pos,
                now=current_time,
            )

    def trigger_announcement(
        self,
        text: str,
        icon: str = "📢",
        audio_files: Optional[list[str]] = None,
        resume_playback: bool = True,
        cleanup_paths: Optional[list[str]] = None,
        now: Optional[float] = None,
    ) -> dict[str, Any]:
        """Interrupt active playback, display a fullscreen announcement, and queue audio."""
        current_time = time.time() if now is None else float(now)
        with self._lock:
            cfg = self.config_manager.get_config()
            if not cfg.announcement.enabled:
                raise PermissionError("Durchsagen sind in den Einstellungen deaktiviert.")

            clean_text = str(text or "").strip()[:200]
            if not clean_text:
                raise ValueError("Durchsage-Text darf nicht leer sein.")
            clean_icon = str(icon or "").strip() or "📢"

            if self._announcement is not None:
                prev = self._announcement
                previous_virtual_volume = prev.previous_virtual_volume
                was_playing = prev.was_playing
                was_radio = prev.was_radio
                saved_tag_id = prev.saved_tag_id
                saved_track_index = prev.saved_track_index
                saved_time_pos = prev.saved_time_pos
                saved_radio_station_index = prev.saved_radio_station_index
                self.audio_engine.stop()
                self._cleanup_announcement_files(prev.cleanup_paths)
            else:
                previous_virtual_volume = self.volume_val
                was_playing = self.is_playing
                was_radio = bool(self.current_album is not None and self.current_album.is_radio)
                saved_tag_id = self.current_tag
                saved_radio_station_index = self.radio_station_index
                if self.current_album is not None and self.is_playing:
                    self._pause_and_save_position(now=current_time)
                saved_track_index = self.saved_track_index
                saved_time_pos = self.saved_time_pos

            self.display_manager.notify_activity(now=current_time)

            boosted_virtual_vol = max(previous_virtual_volume, float(cfg.announcement.min_volume))
            max_limit = cfg.volume.max_hardware_limit
            self._applied_hardware_limit = max_limit
            self.audio_engine.set_virtual_volume(boosted_virtual_vol, max_limit)

            clean_files = [
                path.strip()
                for path in (audio_files or [])
                if isinstance(path, str) and path.strip()
            ]
            if clean_files:
                self.audio_engine.load_album_files(clean_files, start_index=0, start_time_pos=0.0)
                phase = "playing"
                audio_finished_at = 0.0
            else:
                phase = "holding"
                audio_finished_at = current_time

            self._announcement_last_poll = 0.0
            self._announcement = _ActiveAnnouncement(
                text=clean_text,
                icon=clean_icon,
                phase=phase,
                resume_playback=bool(resume_playback),
                started_at=current_time,
                audio_finished_at=audio_finished_at,
                hold_seconds=float(cfg.announcement.display_hold_seconds),
                cleanup_paths=list(cleanup_paths or []),
                previous_virtual_volume=previous_virtual_volume,
                was_playing=was_playing,
                was_radio=was_radio,
                saved_tag_id=saved_tag_id,
                saved_track_index=saved_track_index,
                saved_time_pos=saved_time_pos,
                saved_radio_station_index=saved_radio_station_index,
            )
            logger.info("Triggered parent announcement (%s): %s", phase, clean_text)
            self._maybe_emit_status_snapshot(now=current_time)
            return self.get_announcement_status()

    def dismiss_announcement(self, now: Optional[float] = None) -> bool:
        """Dismiss the active announcement immediately and restore interrupted playback."""
        current_time = time.time() if now is None else float(now)
        with self._lock:
            if self._announcement is None:
                return False
            self.display_manager.notify_activity(now=current_time)
            self._finish_announcement(current_time, stop_audio=True)
            logger.info("Dismissed active parent announcement.")
            self._maybe_emit_status_snapshot(now=current_time)
            return True

    def is_alarm_active(self) -> bool:
        """Return True while an alarm is actively ringing or snoozed."""
        with self._lock:
            return self._active_alarm is not None

    def get_alarm_status(self, now: Optional[float] = None) -> dict[str, Any]:
        """Return a JSON-serializable summary of active alarm and next schedule telemetry."""
        current_time = time.time() if now is None else float(now)
        now_dt = datetime.fromtimestamp(current_time)
        with self._lock:
            next_alarm = self.alarm_manager.get_next_alarm_info(now_dt)
            active = self._active_alarm
            if active is None:
                return {
                    "state": "idle",
                    "active_alarm_id": None,
                    "label": "",
                    "time": "",
                    "sound": "",
                    "snooze_count": 0,
                    "max_snooze_count": 0,
                    "snooze_minutes": 0,
                    "snooze_until": None,
                    "using_chime_fallback": False,
                    "next_alarm": next_alarm,
                }
            snooze_until_iso = (
                datetime.fromtimestamp(active.snooze_until).strftime("%H:%M")
                if active.snooze_until is not None
                else None
            )
            return {
                "state": active.state,
                "active_alarm_id": active.alarm.id,
                "label": active.alarm.label,
                "time": active.alarm.time,
                "sound": active.alarm.sound,
                "snooze_count": active.snooze_count,
                "max_snooze_count": active.alarm.max_snooze_count,
                "snooze_minutes": active.alarm.snooze_minutes,
                "snooze_until": snooze_until_iso,
                "using_chime_fallback": active.using_chime_fallback,
                "next_alarm": next_alarm,
            }

    def _resolve_alarm_audio_and_ring(self, active: _ActiveAlarm, now: float) -> None:
        """Resolve local MP3 or built-in chime fallback and start looped alarm audio."""
        cfg = self.config_manager.get_config()
        max_limit = cfg.volume.max_hardware_limit
        self._applied_hardware_limit = max_limit

        sound_path = self.alarm_manager.resolve_sound_path(active.alarm.sound)
        if sound_path is not None:
            active.using_chime_fallback = False
        else:
            sound_path = self.announcement_manager.ensure_chime_file()
            active.using_chime_fallback = True
            logger.info("No MP3 ringtone found for alarm '%s'; using chime fallback.", active.alarm.id)

        target_vol = float(active.alarm.target_volume)
        initial_vol = target_vol if active.alarm.fade_in_seconds <= 0 else min(5.0, target_vol)
        active.last_fade_volume = initial_vol
        active.ring_started_at = now
        self.audio_engine.set_virtual_volume(initial_vol, max_limit)
        self.audio_engine.load_alarm_file(sound_path, loop=True)

    def _start_alarm(
        self,
        alarm: AlarmEntry,
        now: float,
        is_test: bool = False,
        override_previous_volume: Optional[float] = None,
    ) -> None:
        """Interrupt playback, wake display, and begin ringing an alarm."""
        if self._active_alarm is not None:
            prev_vol = self._active_alarm.previous_virtual_volume
            self.audio_engine.clear_loop()
            self.audio_engine.stop()
        else:
            prev_vol = (
                float(override_previous_volume)
                if override_previous_volume is not None
                else self.volume_val
            )
            if self.current_album is not None and self.is_playing:
                self._pause_and_save_position(now=now)
                self.statistics_manager.end_album_session(
                    now=now,
                    time_pos=self.saved_time_pos,
                    duration=self.duration,
                )

        self.display_manager.notify_activity(now=now)
        active = _ActiveAlarm(
            alarm=alarm,
            state="ringing",
            started_at=now,
            ring_started_at=now,
            snooze_count=0,
            snooze_until=None,
            previous_virtual_volume=prev_vol,
            is_test=is_test,
        )
        self._active_alarm = active
        self._resolve_alarm_audio_and_ring(active, now)
        logger.info("Started alarm '%s' (%s, test=%s).", alarm.id, alarm.label, is_test)

    def trigger_alarm_test(self, alarm_id: str, now: Optional[float] = None) -> dict[str, Any]:
        """Trigger an immediate test ring for a configured alarm."""
        current_time = time.time() if now is None else float(now)
        with self._lock:
            alarm = self.alarm_manager.get_alarm(alarm_id)
            if alarm is None:
                raise KeyError(f"Wecker '{alarm_id}' nicht gefunden.")
            if self._announcement is not None:
                self._cleanup_announcement_files(self._announcement.cleanup_paths)
                prev_vol = self._announcement.previous_virtual_volume
                self._announcement = None
                self.audio_engine.stop()
                self._start_alarm(
                    alarm,
                    current_time,
                    is_test=True,
                    override_previous_volume=prev_vol,
                )
            else:
                self._start_alarm(alarm, current_time, is_test=True)
            return self.get_alarm_status(current_time)

    def snooze_alarm(self, now: Optional[float] = None) -> bool:
        """Silence a ringing alarm temporarily and schedule re-ring after snooze_minutes."""
        current_time = time.time() if now is None else float(now)
        with self._lock:
            active = self._active_alarm
            if active is None or active.state != "ringing":
                return False
            if active.snooze_count >= active.alarm.max_snooze_count:
                return False

            self.display_manager.notify_activity(now=current_time)
            self.audio_engine.clear_loop()
            self.audio_engine.stop()
            cfg = self.config_manager.get_config()
            self._applied_hardware_limit = cfg.volume.max_hardware_limit
            self.audio_engine.set_virtual_volume(
                active.previous_virtual_volume,
                self._applied_hardware_limit,
            )
            active.state = "snoozed"
            active.snooze_count += 1
            active.snooze_until = current_time + float(active.alarm.snooze_minutes) * 60.0
            logger.info(
                "Snoozed alarm '%s' (%d/%d) for %d min.",
                active.alarm.id,
                active.snooze_count,
                active.alarm.max_snooze_count,
                active.alarm.snooze_minutes,
            )
            self._maybe_emit_status_snapshot(now=current_time)
            return True

    def dismiss_alarm(self, now: Optional[float] = None) -> bool:
        """Stop an active or snoozed alarm and restore the child's virtual volume."""
        current_time = time.time() if now is None else float(now)
        with self._lock:
            active = self._active_alarm
            if active is None:
                return False
            self._active_alarm = None
            self.display_manager.notify_activity(now=current_time)
            self.audio_engine.clear_loop()
            self.audio_engine.stop()
            cfg = self.config_manager.get_config()
            max_limit = cfg.volume.max_hardware_limit
            self._applied_hardware_limit = max_limit
            self.volume_val = active.previous_virtual_volume
            self.audio_engine.set_virtual_volume(self.volume_val, max_limit)
            logger.info("Dismissed alarm '%s'.", active.alarm.id)
            self._maybe_emit_status_snapshot(now=current_time)
            return True

    def _update_active_alarm(self, current_time: float) -> None:
        """Progress alarm fade-in, snooze countdown, and auto-stop safety timeout."""
        active = self._active_alarm
        if active is None:
            return

        cfg = self.config_manager.get_config()
        max_limit = cfg.volume.max_hardware_limit
        self._applied_hardware_limit = max_limit

        if active.state == "ringing":
            self.display_manager.update(is_active_playback=True, now=current_time)
            max_ring_seconds = (
                20.0 if active.is_test else float(active.alarm.auto_stop_minutes) * 60.0
            )
            elapsed_ring = max(0.0, current_time - active.ring_started_at)
            if elapsed_ring >= max_ring_seconds:
                logger.info("Auto-stopping alarm '%s' after safety timeout.", active.alarm.id)
                self.dismiss_alarm(now=current_time)
                return

            if active.alarm.fade_in_seconds > 0:
                target_vol = float(active.alarm.target_volume)
                start_vol = min(5.0, target_vol)
                ratio = min(1.0, elapsed_ring / float(active.alarm.fade_in_seconds))
                desired = round(start_vol + (target_vol - start_vol) * ratio, 1)
                if abs(desired - active.last_fade_volume) >= 0.5:
                    active.last_fade_volume = desired
                    self.audio_engine.set_virtual_volume(desired, max_limit)
            return

        self.display_manager.update(is_active_playback=False, now=current_time)
        if active.state == "snoozed" and active.snooze_until is not None:
            if current_time >= active.snooze_until:
                self.display_manager.notify_activity(now=current_time)
                active.state = "ringing"
                active.snooze_until = None
                self._resolve_alarm_audio_and_ring(active, current_time)

    def on_tag_placed(self, tag_id: str, now: Optional[float] = None) -> None:
        """Handle placement of an NFC tile onto the JoniBox reader."""
        normalized_id = str(tag_id).strip()
        if not normalized_id:
            return

        current_time = time.time() if now is None else float(now)
        with self._lock:
            if self._announcement is not None:
                self.display_manager.notify_activity(now=current_time)
                if normalized_id == self._announcement.saved_tag_id:
                    self.tag_present = True
                    self.tag_removed_time = 0.0
                return

            if self._active_alarm is not None:
                self.display_manager.notify_activity(now=current_time)
                if normalized_id == self.current_tag:
                    self.tag_present = True
                    self.tag_removed_time = 0.0
                return

            grace_period = float(self.config_manager.get_config().playback.grace_period_seconds)
            was_removed_past_grace = (
                not self.tag_present
                and self.tag_removed_time > 0.0
                and (current_time - self.tag_removed_time) >= grace_period
            ) or self._grace_expired_committed

            self.display_manager.notify_activity(now=current_time)
            self.tag_present = True
            self.tag_removed_time = 0.0
            self.error_message = None
            self._grace_expired_committed = False

            if self.is_bedtime(current_time):
                if self.is_playing:
                    self._pause_and_save_position(now=current_time)
                self.statistics_manager.end_album_session(
                    now=current_time,
                    time_pos=self.saved_time_pos,
                    duration=self.duration,
                )
                logger.info("Tag %s placed during bedtime; playback blocked.", normalized_id)
                return

            if normalized_id != self.current_tag:
                if self.current_album is not None:
                    if self.current_album.audiobook:
                        if self.is_playing:
                            self._pause_and_save_position(now=current_time)
                        else:
                            self._persist_audiobook_progress(now=current_time)
                    elif self.is_playing:
                        pos_now = self.audio_engine.get_property("time-pos", self.saved_time_pos)
                        if isinstance(pos_now, (int, float)) and not isinstance(pos_now, bool):
                            self.saved_time_pos = max(0.0, float(pos_now))
                    self.statistics_manager.end_album_session(
                        now=current_time,
                        time_pos=self.saved_time_pos,
                        duration=self.duration,
                    )

                library = self.library_scanner.scan()
                if normalized_id in library:
                    album = library[normalized_id]
                    if album.is_radio:
                        self.unknown_tag_display = None
                        self.committed_resume_state = None
                        self.current_tag = normalized_id
                        self.current_album = album
                        self._reset_radio_state()
                        self.saved_track_index = 0
                        self.saved_time_pos = 0.0
                        self.time_pos = 0.0
                        self.duration = 0.0
                        self.last_poll_time = 0.0

                        cfg = self.config_manager.get_config()
                        if not cfg.radio.enabled:
                            self.audio_engine.stop()
                            self.is_playing = False
                            self.radio_state = "error"
                            self.error_message = "Webradio ist gerade ausgeschaltet."
                            self.track_artist = album.interpret
                            self.track_title = album.titel
                            self.track_album = album.titel
                            logger.info("Radio tile %s blocked because radio is disabled.", normalized_id)
                            return

                        max_limit = cfg.volume.max_hardware_limit
                        self._applied_hardware_limit = max_limit
                        self.audio_engine.set_virtual_volume(self.volume_val, max_limit)
                        logger.info("Starting radio tile: %s (tag %s)", album.titel, normalized_id)
                        self._start_radio_station(0, current_time, reset_retries=True)
                        self.statistics_manager.start_album_session(
                            album,
                            start_track_index=0,
                            start_time_pos=0.0,
                            now=current_time,
                            is_playing=self.is_playing,
                        )
                        self._maybe_emit_status_snapshot(now=current_time)
                        return

                    self._reset_radio_state()
                    resume_track_index = 0
                    resume_time_pos = 0.0
                    if album.audiobook and (album.saved_track_index > 0 or album.saved_time_pos > 0.0):
                        resume_track_index = max(
                            0,
                            min(len(album.files) - 1, int(album.saved_track_index)),
                        )
                        resume_time_pos = max(
                            0.0,
                            float(album.saved_time_pos) - self.AUDIOBOOK_RESUME_REWIND_SECONDS,
                        )

                    self.unknown_tag_display = None
                    self.committed_resume_state = None
                    self.current_tag = normalized_id
                    self.current_album = album
                    self.saved_track_index = resume_track_index
                    self.saved_time_pos = resume_time_pos
                    self.time_pos = resume_time_pos
                    self.duration = 0.0
                    self.track_title = ""
                    self.track_artist = album.interpret
                    self.track_album = album.titel
                    self.last_poll_time = 0.0
                    self._last_audiobook_save_time = current_time

                    max_limit = self.config_manager.get_config().volume.max_hardware_limit
                    self._applied_hardware_limit = max_limit
                    self.audio_engine.set_virtual_volume(self.volume_val, max_limit)

                    if resume_track_index > 0 or resume_time_pos > 0.0:
                        logger.info(
                            "Resuming audiobook: %s (tag %s, track %d, %.1fs)",
                            album.titel,
                            normalized_id,
                            resume_track_index,
                            resume_time_pos,
                        )
                        self.audio_engine.load_album_files(
                            album.files,
                            start_index=resume_track_index,
                            start_time_pos=resume_time_pos,
                        )
                    else:
                        logger.info("Starting new album: %s (tag %s)", album.titel, normalized_id)
                        self.audio_engine.load_album_files(album.files)
                    self.is_playing = True
                    self.statistics_manager.start_album_session(
                        album,
                        start_track_index=resume_track_index,
                        start_time_pos=resume_time_pos,
                        now=current_time,
                        is_playing=True,
                    )
                else:
                    logger.info("Unknown NFC tag detected: %s", normalized_id)
                    if self.current_album is not None:
                        self.audio_engine.stop()
                    self._reset_radio_state()
                    self.current_tag = None
                    self.current_album = None
                    self.is_playing = False
                    self.unknown_tag_display = normalized_id
                    self.last_unknown_tag = normalized_id
                    scanned_at = (
                        datetime.fromtimestamp(current_time, tz=timezone.utc)
                        .isoformat()
                        .replace("+00:00", "Z")
                    )
                    self._emit_cloud_event(
                        ACTION_UNKNOWN_TAG_SCANNED,
                        {
                            "tag_id": normalized_id,
                            "scanned_at": scanned_at,
                        },
                    )
            else:
                if was_removed_past_grace:
                    self.statistics_manager.end_album_session(
                        now=current_time,
                        time_pos=self.saved_time_pos,
                        duration=self.duration,
                    )
                if self.current_album is not None and self.current_album.is_radio:
                    cfg = self.config_manager.get_config()
                    if not cfg.radio.enabled:
                        self.is_playing = False
                        self.radio_state = "error"
                        self.error_message = "Webradio ist gerade ausgeschaltet."
                        return
                    if not self.is_playing:
                        logger.info("Radio tile returned -> reconnecting live stream.")
                        self._start_radio_station(
                            self.radio_station_index,
                            current_time,
                            reset_retries=True,
                        )
                        self.statistics_manager.on_playback_resumed(
                            self.current_album,
                            self.radio_station_index,
                            0.0,
                            now=current_time,
                        )
                elif self.current_album is not None and not self.is_playing:
                    logger.info(
                        "Same tile returned -> resuming at %ds.",
                        int(self.saved_time_pos),
                    )
                    self.audio_engine.play()
                    self.is_playing = True
                    if self.current_album.audiobook:
                        self._last_audiobook_save_time = current_time
                    self.statistics_manager.on_playback_resumed(
                        self.current_album,
                        self.saved_track_index,
                        self.saved_time_pos,
                        now=current_time,
                    )
            self._maybe_emit_status_snapshot(now=current_time)

    def on_tag_removed(self, tag_id: str = "", now: Optional[float] = None) -> None:
        """Handle debounced removal of the active NFC tile."""
        current_time = time.time() if now is None else float(now)
        with self._lock:
            self.display_manager.notify_activity(now=current_time)
            self.tag_present = False
            self.tag_removed_time = current_time
            self._grace_expired_committed = False
            if self.error_message == "Webradio ist gerade ausgeschaltet.":
                self.error_message = None
            if self._announcement is not None:
                logger.info("Tag %s removed during active announcement; keeping announcement audio.", tag_id)
                return
            if self._active_alarm is not None:
                logger.info("Tag %s removed during active alarm; keeping alarm active.", tag_id)
                return
            self._pause_and_save_position(now=current_time)
            logger.info("Tag %s removed -> playback paused at %.1fs.", tag_id, self.saved_time_pos)
            self._maybe_emit_status_snapshot(now=current_time)

    def get_time_since_removal(self, now: Optional[float] = None) -> float:
        """Return elapsed seconds since tag removal, or 0.0 if a tag is present."""
        current_time = time.time() if now is None else float(now)
        with self._lock:
            if not self.tag_present and self.tag_removed_time > 0.0:
                return max(0.0, current_time - self.tag_removed_time)
            return 0.0

    def should_show_player(self, now: Optional[float] = None) -> bool:
        """Return True while an album is active or within the post-removal grace window."""
        current_time = time.time() if now is None else float(now)
        grace_period = float(self.config_manager.get_config().playback.grace_period_seconds)
        with self._lock:
            if self.current_album is None:
                return False
            return self.tag_present or (self.get_time_since_removal(current_time) < grace_period)

    def set_pairing_state(self, pairing_state: Optional[Any]) -> None:
        """Enter, update, or exit cloud pairing mode on the display."""
        with self._lock:
            entering_pairing = self.pairing_state is None and pairing_state is not None
            self.pairing_state = pairing_state
            if entering_pairing:
                self.display_manager.wake()
                if self.is_playing:
                    self.audio_engine.stop()
                    self.is_playing = False

    def get_pairing_state(self) -> Optional[Any]:
        """Return the current cloud pairing state, or None when paired."""
        with self._lock:
            return self.pairing_state

    def get_screen_mode(self, now: Optional[float] = None) -> ScreenMode:
        """Determine the active UI screen mode from current device state."""
        current_time = time.time() if now is None else float(now)
        with self._lock:
            if self.pairing_state is not None:
                return ScreenMode.PAIRING
            if self.error_message:
                return ScreenMode.ERROR
            if self.is_bedtime(current_time):
                return ScreenMode.BEDTIME
            if self.should_show_player(current_time):
                return ScreenMode.PLAYING if self.tag_present else ScreenMode.TAG_REMOVED_GRACE
            if self.unknown_tag_display:
                return ScreenMode.UNKNOWN_TAG
            return ScreenMode.IDLE

    def update(self, now: Optional[float] = None, is_scrubbing: bool = False) -> None:
        """Refresh MPV status, enforce bedtime/grace transitions, and update display sleep."""
        current_time = time.time() if now is None else float(now)
        with self._lock:
            config = self.config_manager.get_config()
            if config.volume.max_hardware_limit != self._applied_hardware_limit:
                self._applied_hardware_limit = config.volume.max_hardware_limit
                if self._announcement is not None:
                    boosted_vol = max(
                        self._announcement.previous_virtual_volume,
                        float(config.announcement.min_volume),
                    )
                    self.audio_engine.set_virtual_volume(boosted_vol, self._applied_hardware_limit)
                elif self._active_alarm is not None and self._active_alarm.state == "ringing":
                    self.audio_engine.set_virtual_volume(
                        self._active_alarm.last_fade_volume,
                        self._applied_hardware_limit,
                    )
                else:
                    self.audio_engine.set_virtual_volume(self.volume_val, self._applied_hardware_limit)

            sec_now = int(current_time)
            if sec_now != self._last_alarm_check_second:
                self._last_alarm_check_second = sec_now
                if self._active_alarm is None and self._pending_alarm is None:
                    due_alarm = self.alarm_manager.get_due_alarm(
                        datetime.fromtimestamp(current_time)
                    )
                    if due_alarm is not None and (
                        due_alarm.bypass_bedtime or not self.is_bedtime(current_time)
                    ):
                        if self._announcement is not None:
                            self._pending_alarm = due_alarm
                        else:
                            self._start_alarm(due_alarm, current_time, is_test=False)

            if self._announcement is not None:
                ann = self._announcement
                self.display_manager.update(is_active_playback=True, now=current_time)
                if ann.phase == "playing":
                    if (
                        self._announcement_last_poll == 0.0
                        or (current_time - self._announcement_last_poll) >= 0.2
                    ):
                        self._announcement_last_poll = current_time
                        status = self.audio_engine.poll_status(fallback_time_pos=0.0)
                        if status.eof_reached or status.idle_active or (current_time - ann.started_at) > 120.0:
                            ann.phase = "holding"
                            ann.audio_finished_at = current_time
                if ann.phase == "holding":
                    if (current_time - ann.audio_finished_at) >= ann.hold_seconds:
                        self._finish_announcement(current_time, stop_audio=True)
                self._maybe_emit_status_snapshot(now=current_time)
                return

            if self._active_alarm is not None:
                self._update_active_alarm(current_time)
                self._maybe_emit_status_snapshot(now=current_time)
                return

            if self.is_bedtime(current_time):
                if self.is_playing:
                    logger.info("Bedtime reached -> pausing playback and saving position.")
                    self._pause_and_save_position(now=current_time)
                self.statistics_manager.end_album_session(
                    now=current_time,
                    time_pos=self.saved_time_pos,
                    duration=self.duration,
                )
                self.display_manager.update(is_active_playback=False, now=current_time)
                self._maybe_emit_status_snapshot(now=current_time)
                return

            if (
                not self.tag_present
                and self.current_album is not None
                and not self._grace_expired_committed
            ):
                grace_period = float(config.playback.grace_period_seconds)
                if self.get_time_since_removal(current_time) >= grace_period:
                    self._grace_expired_committed = True
                    self.committed_resume_state = (
                        self.current_tag or "",
                        self.saved_track_index,
                        self.saved_time_pos,
                    )
                    self.statistics_manager.end_album_session(
                        now=current_time,
                        time_pos=self.saved_time_pos,
                        duration=self.duration,
                    )
                    logger.info(
                        "Grace period expired for tag %s -> committed resume state (track %d, %.1fs).",
                        self.current_tag,
                        self.saved_track_index,
                        self.saved_time_pos,
                    )

            self.display_manager.update(is_active_playback=self.is_playing, now=current_time)

            is_radio = self.current_album is not None and self.current_album.is_radio
            if is_radio and not config.radio.enabled:
                if self.is_playing:
                    self._pause_and_save_position(now=current_time)
                self.radio_state = "error"
                self.error_message = "Webradio ist gerade ausgeschaltet."
                self.display_manager.update(is_active_playback=False, now=current_time)
                return

            if (
                is_radio
                and self.tag_present
                and self.is_playing
                and self._radio_next_reconnect_time > 0.0
                and current_time >= self._radio_next_reconnect_time
            ):
                station = self.get_current_radio_station()
                self._radio_next_reconnect_time = 0.0
                if station is not None:
                    self.radio_state = "connecting"
                    self._radio_connect_started_at = current_time
                    self.audio_engine.load_stream(
                        station.stream_url,
                        connect_timeout_seconds=config.radio.connect_timeout_seconds,
                    )

            if not self.should_show_player(current_time):
                self._maybe_emit_status_snapshot(now=current_time)
                return
            if current_time - self.last_poll_time <= self.STATUS_POLL_INTERVAL_SECONDS:
                return

            self.last_poll_time = current_time
            status = self.audio_engine.poll_status(fallback_time_pos=self.saved_time_pos)

            valid_time_pos = (
                float(status.time_pos)
                if isinstance(status.time_pos, (int, float)) and not isinstance(status.time_pos, bool)
                else self.saved_time_pos
            )
            valid_duration = (
                float(status.duration)
                if isinstance(status.duration, (int, float)) and not isinstance(status.duration, bool)
                else self.duration
            )
            valid_playlist_pos = (
                int(status.playlist_pos)
                if isinstance(status.playlist_pos, int) and not isinstance(status.playlist_pos, bool)
                else self.saved_track_index
            )
            valid_paused = status.paused if isinstance(status.paused, bool) else False

            if is_radio:
                album = self.current_album
                assert album is not None
                self.duration = 0.0
                icy_title = getattr(status, "icy_title", None)
                paused_for_cache = bool(getattr(status, "paused_for_cache", False))
                idle_active = bool(getattr(status, "idle_active", False))
                eof_reached = bool(getattr(status, "eof_reached", False))
                raw_media_title = status.media_title.strip() if status.media_title else ""
                clean_media_title = (
                    ""
                    if raw_media_title.lower().startswith(("http://", "https://"))
                    else raw_media_title
                )

                if self.is_playing:
                    if self._radio_next_reconnect_time > 0.0:
                        self.radio_state = "connecting"
                    elif paused_for_cache:
                        self.radio_state = "buffering"
                    elif idle_active or eof_reached or (
                        self.radio_state == "connecting"
                        and self._radio_connect_started_at > 0.0
                        and (current_time - self._radio_connect_started_at)
                        > float(config.radio.connect_timeout_seconds)
                    ):
                        if self._radio_reconnect_attempts < config.radio.reconnect_attempts:
                            self._radio_reconnect_attempts += 1
                            self._radio_next_reconnect_time = (
                                current_time + float(config.radio.reconnect_delay_seconds)
                            )
                            self.radio_state = "connecting"
                            logger.warning(
                                "Radio stream interrupted -> scheduling reconnect %d/%d.",
                                self._radio_reconnect_attempts,
                                config.radio.reconnect_attempts,
                            )
                        else:
                            self.audio_engine.stop()
                            self.is_playing = False
                            self.radio_state = "error"
                            self.radio_error_message = "Sender schläft gerade oder kein WLAN."
                            self.statistics_manager.on_playback_paused(
                                now=current_time,
                                time_pos=self.time_pos,
                                duration=0.0,
                            )
                    elif valid_time_pos > 0.0 or icy_title or clean_media_title:
                        self.radio_state = "live"
                        self._radio_reconnect_attempts = 0
                        self._radio_next_reconnect_time = 0.0
                        self.radio_error_message = None

                if valid_time_pos > 0.0:
                    self.time_pos = valid_time_pos
                elif self.is_playing and self.radio_state == "live":
                    delta = (
                        max(0.0, current_time - self._radio_last_live_tick)
                        if self._radio_last_live_tick > 0.0
                        else 0.0
                    )
                    self.time_pos += min(delta, 5.0)
                self._radio_last_live_tick = current_time

                station = self.get_current_radio_station()
                station_name = station.name if station is not None else album.interpret
                station_subtitle = station.subtitle if station is not None else ""
                self.track_artist = station_name
                self.track_title = (
                    icy_title
                    or clean_media_title
                    or station_subtitle
                    or (
                        "Verbinde …"
                        if self.radio_state in ("connecting", "buffering")
                        else "Livestream"
                    )
                )
                self.track_album = album.titel

                self.statistics_manager.on_playback_update(
                    now=current_time,
                    time_pos=self.time_pos,
                    duration=0.0,
                    playlist_pos=self.radio_station_index,
                    is_playing=(self.is_playing and self.radio_state == "live"),
                    mpv_paused=valid_paused,
                )
                self._maybe_emit_status_snapshot(now=current_time)
                return

            if not is_scrubbing:
                self.time_pos = status.time_pos
                resolved_track_idx = self._resolve_track_index(
                    self.current_album,
                    valid_playlist_pos,
                    getattr(status, "media_path", None),
                )
                if self.is_playing:
                    prev_track = self.saved_track_index
                    if isinstance(status.time_pos, (int, float)) and not isinstance(status.time_pos, bool):
                        self.saved_time_pos = max(0.0, float(status.time_pos))
                    if (
                        isinstance(status.playlist_pos, int) and not isinstance(status.playlist_pos, bool)
                    ) or getattr(status, "media_path", None):
                        self.saved_track_index = resolved_track_idx
                    if self.current_album is not None and self.current_album.audiobook:
                        if self.saved_track_index != prev_track or (
                            current_time - self._last_audiobook_save_time
                            >= self.AUDIOBOOK_AUTOSAVE_INTERVAL_SECONDS
                        ):
                            self._persist_audiobook_progress(now=current_time)
                self.statistics_manager.on_playback_update(
                    now=current_time,
                    time_pos=valid_time_pos,
                    duration=valid_duration,
                    playlist_pos=resolved_track_idx,
                    is_playing=self.is_playing,
                    mpv_paused=valid_paused,
                )
            self.duration = status.duration

            album = self.current_album
            self.track_title = status.media_title if status.media_title else "Titel lädt..."
            self.track_artist = status.artist if status.artist else (album.interpret if album else "")
            self.track_album = status.album if status.album else (album.titel if album else "")
            self._maybe_emit_status_snapshot(now=current_time)

    def toggle_play_pause(self, now: Optional[float] = None) -> None:
        """Toggle playback pause state when controls are unlocked."""
        current_time = time.time() if now is None else float(now)
        with self._lock:
            if self._controls_locked(current_time):
                return
            if self.current_album is not None and self.current_album.is_radio:
                if self.is_playing:
                    self.audio_engine.stop()
                    self.is_playing = False
                    self.radio_state = "paused"
                    self._radio_next_reconnect_time = 0.0
                    self.statistics_manager.on_playback_paused(
                        now=current_time,
                        time_pos=self.time_pos,
                        duration=0.0,
                    )
                else:
                    cfg = self.config_manager.get_config()
                    if not cfg.radio.enabled:
                        self.error_message = "Webradio ist gerade ausgeschaltet."
                        return
                    self._start_radio_station(
                        self.radio_station_index,
                        current_time,
                        reset_retries=True,
                    )
                    self.statistics_manager.on_playback_resumed(
                        self.current_album,
                        self.radio_station_index,
                        0.0,
                        now=current_time,
                    )
                return

            if self.is_playing:
                if self.current_album is not None and self.current_album.audiobook:
                    self._pause_and_save_position(now=current_time)
                else:
                    self.audio_engine.pause()
                    self.is_playing = False
                    self.statistics_manager.on_playback_paused(
                        now=current_time,
                        time_pos=self.time_pos,
                        duration=self.duration,
                    )
            else:
                self.audio_engine.play()
                self.is_playing = True
                if self.current_album is not None:
                    if self.current_album.audiobook:
                        self._last_audiobook_save_time = current_time
                    self.statistics_manager.on_playback_resumed(
                        self.current_album,
                        self.saved_track_index,
                        self.saved_time_pos,
                        now=current_time,
                    )

    def _skip_track(self, delta: int, now: Optional[float] = None) -> None:
        """Advance or rewind the playlist by delta tracks and record skip statistics."""
        current_time = time.time() if now is None else float(now)
        with self._lock:
            if self._controls_locked(current_time):
                return
            if self.current_album is not None and self.current_album.is_radio:
                if len(self.current_album.stations) <= 1:
                    return
                step = 1 if delta >= 0 else -1
                target_idx = (self.radio_station_index + step) % len(self.current_album.stations)
                self.statistics_manager.on_track_skipped(
                    target_track_index=target_idx,
                    now=current_time,
                    time_pos=self.time_pos,
                    duration=0.0,
                    is_playing=self.is_playing,
                )
                self._start_radio_station(target_idx, current_time, reset_retries=True)
                return

            if delta >= 0:
                self.audio_engine.next_track()
            else:
                self.audio_engine.prev_track()
            if self.current_album is not None:
                max_idx = max(0, len(self.current_album.files) - 1)
                target_idx = max(0, min(max_idx, self.saved_track_index + delta))
                self.statistics_manager.on_track_skipped(
                    target_track_index=target_idx,
                    now=current_time,
                    time_pos=self.time_pos,
                    duration=self.duration,
                    is_playing=self.is_playing,
                )
                self.saved_track_index = target_idx
                self.saved_time_pos = 0.0
                self.time_pos = 0.0
                if self.current_album.audiobook:
                    self._persist_audiobook_progress(now=current_time)

    def next_track(self, now: Optional[float] = None) -> None:
        """Skip to the next track when controls are unlocked."""
        self._skip_track(1, now=now)

    def prev_track(self, now: Optional[float] = None) -> None:
        """Return to the previous track when controls are unlocked."""
        self._skip_track(-1, now=now)

    def select_track(self, index: int, now: Optional[float] = None) -> bool:
        """Select a specific track, audiobook chapter, or radio station directly."""
        current_time = time.time() if now is None else float(now)
        with self._lock:
            self.display_manager.notify_activity(now=current_time)
            if (
                self._controls_locked(current_time)
                or self.error_message
                or self.get_screen_mode(current_time) != ScreenMode.PLAYING
            ):
                return False

            album = self.current_album
            assert album is not None

            if album.is_radio:
                cfg = self.config_manager.get_config()
                if not cfg.radio.enabled:
                    self.error_message = "Webradio ist gerade ausgeschaltet."
                    return False
                if not album.stations:
                    return False

                target_idx = max(0, min(len(album.stations) - 1, int(index)))
                if (
                    target_idx == self.radio_station_index
                    and self.is_playing
                    and self.radio_state in ("live", "connecting", "buffering")
                ):
                    return True

                if target_idx != self.radio_station_index:
                    self.statistics_manager.on_track_skipped(
                        target_track_index=target_idx,
                        now=current_time,
                        time_pos=self.time_pos,
                        duration=0.0,
                        is_playing=self.is_playing,
                    )
                else:
                    self.statistics_manager.on_playback_resumed(
                        album,
                        target_idx,
                        0.0,
                        now=current_time,
                    )
                self._start_radio_station(target_idx, current_time, reset_retries=True)
                return True

            track_total = len(album.files)
            if track_total <= 0:
                return False

            target_idx = max(0, min(track_total - 1, int(index)))
            was_playing = self.is_playing
            prev_idx = self.saved_track_index

            if target_idx != prev_idx:
                self.statistics_manager.on_track_skipped(
                    target_track_index=target_idx,
                    now=current_time,
                    time_pos=self.time_pos,
                    duration=self.duration,
                    is_playing=was_playing,
                )

            if getattr(self.audio_engine, "_process", None) is not None:
                playlist_count = self.audio_engine.get_property("playlist-count")
                if isinstance(playlist_count, int) and playlist_count != track_total:
                    logger.warning(
                        "Detected mpv playlist-count mismatch (%d != %d); reloading album before selecting track %d.",
                        playlist_count,
                        track_total,
                        target_idx,
                    )
                    self.audio_engine.load_album_files(album.files, start_index=target_idx)
                else:
                    self.audio_engine.select_track(target_idx, playlist_count=track_total)
            else:
                self.audio_engine.select_track(target_idx, playlist_count=track_total)
            self.is_playing = True
            self.saved_track_index = target_idx
            self.saved_time_pos = 0.0
            self.time_pos = 0.0

            if 0 <= target_idx < len(album.tracks):
                selected_meta = album.tracks[target_idx]
                self.track_title = selected_meta.title
                if selected_meta.duration > 0.0:
                    self.duration = selected_meta.duration

            if not was_playing and target_idx == prev_idx:
                self.statistics_manager.on_playback_resumed(
                    album,
                    target_idx,
                    0.0,
                    now=current_time,
                )

            if album.audiobook:
                self._persist_audiobook_progress(now=current_time)

            self.last_poll_time = 0.0
            return True

    def _apply_seek(self, target_seconds: float, now: Optional[float] = None) -> None:
        """Apply an absolute seek position, persist progress, and update statistics."""
        clamped = max(0.0, float(target_seconds))
        self.time_pos = clamped
        self.saved_time_pos = clamped
        self.audio_engine.seek_absolute(clamped)
        self._persist_audiobook_progress(now=now)
        self.statistics_manager.on_position_changed(
            time_pos=self.time_pos,
            duration=self.duration,
            now=now,
            is_playing=self.is_playing,
        )

    def seek(self, target_seconds: float, now: Optional[float] = None) -> None:
        """Seek to an absolute position in seconds when controls are unlocked."""
        with self._lock:
            if self._controls_locked(now) or self.is_radio_active():
                return
            self._apply_seek(target_seconds, now=now)

    def seek_forward(self, now: Optional[float] = None) -> None:
        """Seek forward by configured seek_step_seconds when controls are unlocked."""
        with self._lock:
            if self._controls_locked(now) or self.is_radio_active():
                return
            step = float(self.config_manager.get_config().playback.seek_step_seconds)
            target = self.time_pos + step
            if self.duration > 0:
                target = min(self.duration, target)
            self._apply_seek(target, now=now)

    def seek_backward(self, now: Optional[float] = None) -> None:
        """Seek backward by configured seek_step_seconds when controls are unlocked."""
        with self._lock:
            if self._controls_locked(now) or self.is_radio_active():
                return
            step = float(self.config_manager.get_config().playback.seek_step_seconds)
            self._apply_seek(max(0.0, self.time_pos - step), now=now)

    def set_scrub_preview(self, target_seconds: float, now: Optional[float] = None) -> None:
        """Update displayed playback position while dragging the scrubber."""
        with self._lock:
            if self._controls_locked(now) or self.is_radio_active():
                return
            self.time_pos = max(0.0, float(target_seconds))

    def _adjust_volume(self, delta: int, now: Optional[float] = None) -> None:
        """Apply a virtual volume step while keeping hardware ceiling synchronized."""
        with self._lock:
            if self._controls_locked(now):
                return
            cfg = self.config_manager.get_config()
            self._applied_hardware_limit = cfg.volume.max_hardware_limit
            self.audio_engine.max_hardware_limit = self._applied_hardware_limit
            self.audio_engine.virtual_volume = self.volume_val
            self.volume_val = max(0.0, min(100.0, self.volume_val + float(delta)))
            cfg.volume.current_virtual_volume = int(round(self.volume_val))
            self.audio_engine.add_volume(delta)
            self._maybe_emit_status_snapshot(now=now)

    def volume_up(self, now: Optional[float] = None) -> None:
        """Increase playback virtual volume by 5 steps when controls are unlocked."""
        self._adjust_volume(5, now=now)

    def volume_down(self, now: Optional[float] = None) -> None:
        """Decrease playback virtual volume by 5 steps when controls are unlocked."""
        self._adjust_volume(-5, now=now)

    def set_error(self, message: Optional[str]) -> None:
        """Set or clear a user-visible error message."""
        with self._lock:
            self.error_message = message

    def get_status_snapshot(self, now: Optional[float] = None) -> dict[str, Any]:
        """Return a thread-safe snapshot of current state without blocking IPC calls."""
        current_time = time.time() if now is None else float(now)
        with self._lock:
            cfg = self.config_manager.get_config()
            is_radio = self.current_album is not None and self.current_album.is_radio
            station = self.get_current_radio_station() if is_radio else None
            station_count = (
                len(self.current_album.stations)
                if (self.current_album is not None and is_radio and self.current_album.stations)
                else (1 if is_radio else 0)
            )
            return {
                "screen_mode": self.get_screen_mode(current_time).value,
                "is_playing": self.is_playing,
                "is_bedtime": self.is_bedtime(current_time),
                "is_sleeping": self.display_manager.is_sleeping,
                "tag_present": self.tag_present,
                "current_tag": self.current_tag,
                "last_unknown_tag": self.last_unknown_tag,
                "unknown_tag_display": self.unknown_tag_display,
                "error_message": self.error_message,
                "current_album": self.current_album.to_dict() if self.current_album else None,
                "media_type": self.current_album.media_type if self.current_album else "album",
                "is_live": is_radio,
                "radio_state": self.radio_state if is_radio else None,
                "radio_error_message": self.radio_error_message if is_radio else None,
                "station_name": station.name if station is not None else "",
                "station_index": self.radio_station_index if is_radio else 0,
                "station_count": station_count,
                "track_title": self.track_title,
                "track_artist": self.track_artist,
                "track_album": self.track_album,
                "time_pos": round(self.time_pos, 2),
                "duration": round(self.duration, 2),
                "track_index": self.saved_track_index,
                "virtual_volume": int(round(self.volume_val)),
                "real_volume": self.get_real_volume(),
                "max_hardware_limit": cfg.volume.max_hardware_limit,
                "announcement": self.get_announcement_status(),
                "alarm": self.get_alarm_status(current_time),
            }

    def apply_config_changes(self, explicit_virtual_volume: Optional[float] = None) -> None:
        """Synchronize updated configuration values immediately with the audio engine."""
        with self._lock:
            cfg = self.config_manager.get_config()
            if explicit_virtual_volume is not None:
                self.volume_val = max(0.0, min(100.0, float(explicit_virtual_volume)))
            if hasattr(self.audio_engine, "apply_normalization_config"):
                radio_playing = (
                    self.is_radio_active()
                    and self.is_playing
                    and not self.is_announcement_active()
                    and not self.is_alarm_active()
                )
                self.audio_engine.apply_normalization_config(
                    cfg.audio_normalization,
                    is_radio_active=radio_playing,
                )
            max_limit = cfg.volume.max_hardware_limit
            self._applied_hardware_limit = max_limit
            self.audio_engine.set_virtual_volume(self.volume_val, max_limit)

    def on_library_rescanned(self, now: Optional[float] = None) -> None:
        """Update unknown-tag UI state if the unassigned tag is now in the library."""
        with self._lock:
            unknown_tag = self.unknown_tag_display
            if not unknown_tag:
                return
            albums = self.library_scanner.get_all_albums()
            if unknown_tag in albums:
                if self.tag_present:
                    self.on_tag_placed(unknown_tag, now=now)
                else:
                    self.unknown_tag_display = None

    def stop_if_playing_tag(self, tag_id: str) -> None:
        """Stop playback and clear active album state if the given tag is currently loaded."""
        clean_tag = str(tag_id or "").strip()
        if not clean_tag:
            return
        with self._lock:
            if self.current_tag == clean_tag:
                self.statistics_manager.end_album_session(
                    time_pos=self.saved_time_pos,
                    duration=self.duration,
                )
                self.audio_engine.stop()
                self._reset_radio_state()
                self.current_tag = None
                self.current_album = None
                self.is_playing = False
                self.time_pos = 0.0
                self.duration = 0.0
                self.track_title = ""
                self.track_artist = ""
                self.track_album = ""
                self.saved_track_index = 0
                self.saved_time_pos = 0.0
                self.committed_resume_state = None

    def on_album_edited(
        self,
        album_path: str,
        old_tag_id: str,
        updated_album: Optional[Album],
        now: Optional[float] = None,
    ) -> None:
        """Sync active playback state after album metadata or tag assignment is edited."""
        current_time = time.time() if now is None else float(now)
        target_norm = os.path.normpath(album_path)
        with self._lock:
            if (
                self.current_album is not None
                and os.path.normpath(self.current_album.path) == target_norm
            ):
                if (
                    updated_album is None
                    or not updated_album.tag_id
                    or updated_album.tag_id != self.current_tag
                ):
                    self.statistics_manager.end_album_session(
                        now=current_time,
                        time_pos=self.saved_time_pos,
                        duration=self.duration,
                    )
                    self.audio_engine.stop()
                    self._reset_radio_state()
                    self.current_tag = None
                    self.current_album = None
                    self.is_playing = False
                    self.time_pos = 0.0
                    self.duration = 0.0
                    self.track_title = ""
                    self.track_artist = ""
                    self.track_album = ""
                    self.saved_track_index = 0
                    self.saved_time_pos = 0.0
                    self.committed_resume_state = None
                else:
                    self.current_album = updated_album
                    self.track_album = updated_album.titel
                    if not updated_album.is_radio:
                        self.track_artist = updated_album.interpret
                        if 0 <= self.saved_track_index < len(updated_album.tracks):
                            self.track_title = updated_album.tracks[self.saved_track_index].title
                    else:
                        station = self.get_current_radio_station()
                        if station is not None:
                            self.track_artist = station.name

            if (
                self.committed_resume_state is not None
                and old_tag_id
                and self.committed_resume_state[0] == old_tag_id
                and (updated_album is None or updated_album.tag_id != old_tag_id)
            ):
                self.committed_resume_state = None

            self.on_library_rescanned(now=current_time)

    def reset_album_progress(self, album_path: str, now: Optional[float] = None) -> None:
        """Reset live playback and resume state when an album's saved progress is cleared."""
        current_time = time.time() if now is None else float(now)
        target_norm = os.path.normpath(album_path)
        with self._lock:
            if self.committed_resume_state is not None:
                committed_tag = self.committed_resume_state[0]
                if (
                    self.current_album is not None
                    and os.path.normpath(self.current_album.path) == target_norm
                    and committed_tag == self.current_tag
                ):
                    self.committed_resume_state = None

            if (
                self.current_album is not None
                and os.path.normpath(self.current_album.path) == target_norm
                and not self.current_album.is_radio
            ):
                self.current_album.saved_track_index = 0
                self.current_album.saved_time_pos = 0.0
                self.saved_track_index = 0
                self.saved_time_pos = 0.0
                self.time_pos = 0.0
                if self.is_playing and self.current_album.files:
                    self.audio_engine.load_album_files(
                        self.current_album.files,
                        start_index=0,
                        start_time_pos=0.0,
                    )
                    self.last_poll_time = 0.0
                    self.statistics_manager.on_playback_resumed(
                        self.current_album,
                        0,
                        0.0,
                        now=current_time,
                    )
                self._emit_cloud_event(
                    ACTION_PROGRESS_UPDATED,
                    {
                        "album_id": self.current_album.album_id,
                        "tag_id": self.current_album.tag_id,
                        "saved_track_index": 0,
                        "saved_time_pos": 0.0,
                    },
                )

    def stop_album_if_active(
        self,
        album_id: Optional[str] = None,
        album_path: Optional[str] = None,
        now: Optional[float] = None,
    ) -> bool:
        """Stop playback and clear active album state if the deleted album is currently loaded."""
        current_time = time.time() if now is None else float(now)
        clean_id = str(album_id or "").strip()
        clean_path = os.path.normpath(album_path) if album_path else ""
        with self._lock:
            if self.current_album is None:
                return False
            matches_id = bool(clean_id and self.current_album.album_id == clean_id)
            matches_path = bool(clean_path and os.path.normpath(self.current_album.path) == clean_path)
            if not matches_id and not matches_path:
                return False

            logger.info("Stopping playback for deleted album '%s'.", self.current_album.titel)
            self.audio_engine.stop()
            self.is_playing = False
            self._reset_radio_state()
            self.current_album = None
            self.current_tag = None
            self.track_title = ""
            self.track_artist = ""
            self.track_album = ""
            self.time_pos = 0.0
            self.duration = 0.0
            self.track_index = 0
            self.saved_track_index = 0
            self.saved_time_pos = 0.0
            self._maybe_emit_status_snapshot(now=current_time)
            return True

    def shutdown(self, now: Optional[float] = None) -> None:
        """Persist active audiobook progress and finalize open playback statistics."""
        current_time = time.time() if now is None else float(now)
        with self._lock:
            if self._announcement is not None:
                self._cleanup_announcement_files(self._announcement.cleanup_paths)
                self._announcement = None
                self.audio_engine.stop()
            if self._active_alarm is not None:
                self.volume_val = self._active_alarm.previous_virtual_volume
                self._active_alarm = None
                self.audio_engine.clear_loop()
                self.audio_engine.stop()
            if self.current_album is not None:
                if self.is_playing:
                    self._pause_and_save_position(now=current_time)
                else:
                    self._persist_audiobook_progress(now=current_time)
                self.statistics_manager.end_album_session(
                    now=current_time,
                    time_pos=self.saved_time_pos,
                    duration=self.duration,
                )
