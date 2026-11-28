"""Per-album and per-track playback statistics tracking and atomic JSON persistence."""

import copy
from dataclasses import dataclass, field
from datetime import datetime
import json
import logging
import os
import tempfile
import threading
import time
from typing import Any, Callable, Optional

from jonibox.library_scanner import (
    Album,
    _parse_non_negative_float,
    _parse_non_negative_int,
)

logger = logging.getLogger(__name__)

STATISTICS_FILENAME = "statistics.json"
MIN_QUALIFYING_LISTEN_SECONDS = 10.0
COMPLETION_THRESHOLD_RATIO = 0.90
AUTOSAVE_INTERVAL_SECONDS = 15.0
MAX_SINGLE_STEP_DELTA_SECONDS = 3600.0


def _format_timestamp(ts: Optional[float] = None) -> str:
    """Convert a Unix timestamp to a local ISO-8601 string with second precision."""
    epoch = time.time() if ts is None else float(ts)
    return datetime.fromtimestamp(epoch).isoformat(timespec="seconds")


def _optional_iso_str(value: Any) -> Optional[str]:
    """Return a stripped non-empty string or None."""
    if value is None:
        return None
    text = str(value).strip()
    return text if text else None


def _is_valid_number(value: Any) -> bool:
    """Return True for non-boolean int or float values."""
    return isinstance(value, (int, float)) and not isinstance(value, bool)


@dataclass
class TrackStats:
    """Accumulated playback statistics for a single audio track."""

    track_index: int
    filename: str
    play_count: int = 0
    completed_count: int = 0
    skipped_count: int = 0
    aborted_count: int = 0
    total_listen_seconds: float = 0.0
    last_played_at: Optional[str] = None

    def to_dict(self) -> dict[str, Any]:
        """Serialize track statistics into a JSON-compatible dictionary."""
        return {
            "track_index": self.track_index,
            "filename": self.filename,
            "play_count": self.play_count,
            "completed_count": self.completed_count,
            "skipped_count": self.skipped_count,
            "aborted_count": self.aborted_count,
            "total_listen_seconds": round(self.total_listen_seconds, 2),
            "last_played_at": self.last_played_at,
        }

    @classmethod
    def from_dict(
        cls,
        data: Any,
        fallback_index: int = 0,
        fallback_filename: str = "",
    ) -> "TrackStats":
        """Parse TrackStats safely from untrusted JSON dictionary data."""
        raw = data if isinstance(data, dict) else {}
        filename = _optional_iso_str(raw.get("filename")) or fallback_filename
        return cls(
            track_index=_parse_non_negative_int(raw.get("track_index"), default=fallback_index),
            filename=filename,
            play_count=_parse_non_negative_int(raw.get("play_count"), default=0),
            completed_count=_parse_non_negative_int(raw.get("completed_count"), default=0),
            skipped_count=_parse_non_negative_int(raw.get("skipped_count"), default=0),
            aborted_count=_parse_non_negative_int(raw.get("aborted_count"), default=0),
            total_listen_seconds=_parse_non_negative_float(
                raw.get("total_listen_seconds"),
                default=0.0,
            ),
            last_played_at=_optional_iso_str(raw.get("last_played_at")),
        )


@dataclass
class AlbumStats:
    """Aggregated playback statistics across an entire album."""

    play_count: int = 0
    completed_count: int = 0
    total_listen_seconds: float = 0.0
    first_played_at: Optional[str] = None
    last_played_at: Optional[str] = None

    def to_dict(self) -> dict[str, Any]:
        """Serialize album summary statistics into a JSON-compatible dictionary."""
        return {
            "play_count": self.play_count,
            "completed_count": self.completed_count,
            "total_listen_seconds": round(self.total_listen_seconds, 2),
            "first_played_at": self.first_played_at,
            "last_played_at": self.last_played_at,
        }

    @classmethod
    def from_dict(cls, data: Any) -> "AlbumStats":
        """Parse AlbumStats safely from untrusted JSON dictionary data."""
        raw = data if isinstance(data, dict) else {}
        return cls(
            play_count=_parse_non_negative_int(raw.get("play_count"), default=0),
            completed_count=_parse_non_negative_int(raw.get("completed_count"), default=0),
            total_listen_seconds=_parse_non_negative_float(
                raw.get("total_listen_seconds"),
                default=0.0,
            ),
            first_played_at=_optional_iso_str(raw.get("first_played_at")),
            last_played_at=_optional_iso_str(raw.get("last_played_at")),
        )


@dataclass
class AlbumStatistics:
    """Root statistics document persisted as statistics.json inside an album folder."""

    version: int = 1
    tag_id: str = ""
    titel: str = ""
    interpret: str = ""
    album_stats: AlbumStats = field(default_factory=AlbumStats)
    tracks: dict[str, TrackStats] = field(default_factory=dict)

    def to_dict(self) -> dict[str, Any]:
        """Serialize the full statistics document into a JSON-compatible dictionary."""
        return {
            "version": self.version,
            "tag_id": self.tag_id,
            "titel": self.titel,
            "interpret": self.interpret,
            "album_stats": self.album_stats.to_dict(),
            "tracks": {
                filename: track.to_dict() for filename, track in self.tracks.items()
            },
        }

    @classmethod
    def from_dict(cls, data: Any, album: Optional[Album] = None) -> "AlbumStatistics":
        """Parse AlbumStatistics from JSON data and synchronize track entries with album."""
        raw = data if isinstance(data, dict) else {}
        version = _parse_non_negative_int(raw.get("version"), default=1) or 1
        tag_id = album.tag_id if album is not None else str(raw.get("tag_id") or "").strip()
        titel = album.titel if album is not None else str(raw.get("titel") or "").strip()
        interpret = (
            album.interpret if album is not None else str(raw.get("interpret") or "").strip()
        )
        album_stats = AlbumStats.from_dict(raw.get("album_stats"))

        raw_tracks = raw.get("tracks")
        parsed_tracks: dict[str, TrackStats] = {}
        if isinstance(raw_tracks, dict):
            for idx, (key, entry) in enumerate(raw_tracks.items()):
                filename = str(key).strip()
                if not filename:
                    continue
                parsed_tracks[filename] = TrackStats.from_dict(
                    entry,
                    fallback_index=idx,
                    fallback_filename=filename,
                )

        if album is not None:
            ordered_tracks: dict[str, TrackStats] = {}
            if album.is_radio:
                station_names = (
                    [station.name for station in album.stations]
                    if album.stations
                    else [album.titel or album.tag_id or "Webradio"]
                )
                for index, station_name in enumerate(station_names):
                    existing = parsed_tracks.pop(station_name, None)
                    if existing is not None:
                        existing.track_index = index
                        existing.filename = station_name
                        ordered_tracks[station_name] = existing
                    else:
                        ordered_tracks[station_name] = TrackStats(
                            track_index=index,
                            filename=station_name,
                        )
            else:
                for index, file_path in enumerate(album.files):
                    filename = os.path.basename(file_path)
                    existing = parsed_tracks.pop(filename, None)
                    if existing is not None:
                        existing.track_index = index
                        existing.filename = filename
                        ordered_tracks[filename] = existing
                    else:
                        ordered_tracks[filename] = TrackStats(
                            track_index=index,
                            filename=filename,
                        )
            for filename, remaining in parsed_tracks.items():
                ordered_tracks[filename] = remaining
            tracks = ordered_tracks
        else:
            tracks = parsed_tracks

        return cls(
            version=version,
            tag_id=tag_id,
            titel=titel,
            interpret=interpret,
            album_stats=album_stats,
            tracks=tracks,
        )


@dataclass
class _ActiveTrackSession:
    """In-memory tracking state for the currently playing track within an album session."""

    track_index: int
    filename: str
    active_listen_seconds: float = 0.0
    persisted_listen_seconds: float = 0.0
    last_play_timestamp: Optional[float] = None
    last_time_pos: float = 0.0
    duration: float = 0.0
    qualified: bool = False
    reached_90_percent: bool = False
    completion_recorded: bool = False
    outcome_finalized: bool = False


class StatisticsManager:
    """Tracks listening sessions and atomically persists per-album statistics.json files."""

    def __init__(
        self,
        on_stats_saved: Optional[Callable[[Album, AlbumStatistics], None]] = None,
    ) -> None:
        self._lock = threading.RLock()
        self._current_album: Optional[Album] = None
        self._current_stats: Optional[AlbumStatistics] = None
        self._active_track_session: Optional[_ActiveTrackSession] = None
        self._album_session_qualified: bool = False
        self._last_autosave_time: float = 0.0
        self.on_stats_saved: Optional[Callable[[Album, AlbumStatistics], None]] = on_stats_saved

    def load_album_statistics(self, album: Album) -> AlbumStatistics:
        """Load statistics.json from album.path or return initialized defaults."""
        stats_path = os.path.join(album.path, STATISTICS_FILENAME)
        data: Any = {}
        if os.path.isfile(stats_path):
            try:
                with open(stats_path, "r", encoding="utf-8") as handle:
                    parsed = json.load(handle)
                if isinstance(parsed, dict):
                    data = parsed
                else:
                    logger.warning("Ignoring invalid statistics file (expected JSON object): %s", stats_path)
            except (OSError, json.JSONDecodeError) as exc:
                logger.warning("Failed to read %s: %s", stats_path, exc)
                data = {}
        return AlbumStatistics.from_dict(data, album=album)

    def save_album_statistics(self, album_path: str, stats: AlbumStatistics) -> bool:
        """Atomically persist AlbumStatistics to <album_path>/statistics.json."""
        target_path = os.path.join(album_path, STATISTICS_FILENAME)
        tmp_path: Optional[str] = None
        try:
            os.makedirs(album_path, exist_ok=True)
            fd, tmp_path = tempfile.mkstemp(prefix=".statistics_", suffix=".tmp", dir=album_path)
            with os.fdopen(fd, "w", encoding="utf-8") as handle:
                json.dump(stats.to_dict(), handle, indent=2, ensure_ascii=False)
                handle.write("\n")
                handle.flush()
                os.fsync(handle.fileno())
            os.replace(tmp_path, target_path)
            return True
        except OSError as exc:
            logger.warning("Failed to persist statistics to %s: %s", target_path, exc)
            if tmp_path and os.path.exists(tmp_path):
                try:
                    os.remove(tmp_path)
                except OSError:
                    pass
            return False

    def _begin_track_session(
        self,
        album: Album,
        stats: AlbumStatistics,
        track_index: int,
        start_time_pos: float,
        duration: float,
        current_time: float,
        is_playing: bool,
    ) -> Optional[_ActiveTrackSession]:
        """Initialize an _ActiveTrackSession for track_index and ensure TrackStats exists."""
        if album.is_radio:
            stations = album.stations
            if stations:
                clamped_index = max(0, min(len(stations) - 1, int(track_index)))
                filename = stations[clamped_index].name
            else:
                clamped_index = 0
                filename = album.titel or album.tag_id or "Webradio"
        else:
            if not album.files:
                return None
            clamped_index = max(0, min(len(album.files) - 1, int(track_index)))
            filename = os.path.basename(album.files[clamped_index])

        if filename not in stats.tracks:
            stats.tracks[filename] = TrackStats(track_index=clamped_index, filename=filename)
        else:
            stats.tracks[filename].track_index = clamped_index
            stats.tracks[filename].filename = filename

        return _ActiveTrackSession(
            track_index=clamped_index,
            filename=filename,
            last_play_timestamp=current_time if is_playing else None,
            last_time_pos=max(0.0, float(start_time_pos)),
            duration=0.0 if album.is_radio else max(0.0, float(duration)),
        )

    def _save_current(self, current_time: float) -> bool:
        """Persist current in-memory AlbumStatistics to disk and update autosave timestamp."""
        if self._current_album is None or self._current_stats is None:
            return False
        saved = self.save_album_statistics(self._current_album.path, self._current_stats)
        if saved:
            self._last_autosave_time = current_time
            if self.on_stats_saved is not None:
                try:
                    self.on_stats_saved(self._current_album, copy.deepcopy(self._current_stats))
                except Exception as exc:
                    logger.debug("on_stats_saved callback failed: %s", exc)
        return saved

    def _mark_track_completed(self, session: _ActiveTrackSession) -> bool:
        """Increment completion counters for the track and, if last track, the album."""
        if self._current_album is None or self._current_stats is None:
            return False
        if session.completion_recorded:
            return False

        session.completion_recorded = True
        track_stats = self._current_stats.tracks[session.filename]
        track_stats.completed_count += 1
        if session.track_index == len(self._current_album.files) - 1:
            self._current_stats.album_stats.completed_count += 1
        return True

    def _accumulate_and_evaluate(
        self,
        current_time: float,
        time_pos: Optional[float] = None,
        duration: Optional[float] = None,
        is_playing: bool = True,
    ) -> bool:
        """Accumulate active listening time, evaluate qualification & 90% completion."""
        session = self._active_track_session
        if session is None or self._current_album is None or self._current_stats is None:
            return False

        if _is_valid_number(time_pos) and float(time_pos) >= 0.0:  # type: ignore[arg-type]
            session.last_time_pos = float(time_pos)  # type: ignore[arg-type]
        if _is_valid_number(duration) and float(duration) > 0.0:  # type: ignore[arg-type]
            session.duration = float(duration)  # type: ignore[arg-type]

        if session.last_play_timestamp is not None:
            delta = current_time - session.last_play_timestamp
            if 0.0 < delta <= MAX_SINGLE_STEP_DELTA_SECONDS:
                session.active_listen_seconds += delta
            session.last_play_timestamp = current_time if is_playing else None
        elif is_playing:
            session.last_play_timestamp = current_time

        if (
            not self._current_album.is_radio
            and session.duration > 0.0
            and (session.last_time_pos / session.duration) >= COMPLETION_THRESHOLD_RATIO
        ):
            session.reached_90_percent = True

        dirty = False
        track_stats = self._current_stats.tracks[session.filename]
        album_stats = self._current_stats.album_stats

        if not session.qualified and session.active_listen_seconds >= MIN_QUALIFYING_LISTEN_SECONDS:
            session.qualified = True
            iso_now = _format_timestamp(current_time)
            track_stats.play_count += 1
            track_stats.last_played_at = iso_now
            if not self._album_session_qualified:
                self._album_session_qualified = True
                album_stats.play_count += 1
                if not album_stats.first_played_at:
                    album_stats.first_played_at = iso_now
            album_stats.last_played_at = iso_now
            dirty = True

        if session.qualified:
            unpersisted = session.active_listen_seconds - session.persisted_listen_seconds
            if unpersisted > 0.0:
                track_stats.total_listen_seconds += unpersisted
                album_stats.total_listen_seconds += unpersisted
                session.persisted_listen_seconds = session.active_listen_seconds

            if (
                not self._current_album.is_radio
                and session.reached_90_percent
                and not session.completion_recorded
            ):
                if self._mark_track_completed(session):
                    dirty = True

        return dirty

    def start_album_session(
        self,
        album: Album,
        start_track_index: int = 0,
        start_time_pos: float = 0.0,
        now: Optional[float] = None,
        is_playing: bool = True,
    ) -> None:
        """Start tracking a new album playback session, ending any prior session first."""
        current_time = time.time() if now is None else float(now)
        with self._lock:
            if self._current_album is not None:
                self.end_album_session(now=current_time)

            stats = self.load_album_statistics(album)
            self._current_album = album
            self._current_stats = stats
            self._album_session_qualified = False
            self._last_autosave_time = current_time
            self._active_track_session = self._begin_track_session(
                album=album,
                stats=stats,
                track_index=start_track_index,
                start_time_pos=start_time_pos,
                duration=0.0,
                current_time=current_time,
                is_playing=is_playing,
            )

    def on_playback_update(
        self,
        now: Optional[float] = None,
        time_pos: Optional[float] = None,
        duration: Optional[float] = None,
        playlist_pos: Optional[int] = None,
        is_playing: bool = True,
        mpv_paused: bool = False,
    ) -> None:
        """Update listening duration, detect natural track transitions, and autosave."""
        current_time = time.time() if now is None else float(now)
        with self._lock:
            session = self._active_track_session
            if session is None or self._current_album is None or self._current_stats is None:
                return

            valid_playlist_pos = (
                not self._current_album.is_radio
                and isinstance(playlist_pos, int)
                and not isinstance(playlist_pos, bool)
                and 0 <= playlist_pos < len(self._current_album.files)
            )
            effective_playing = bool(is_playing and not mpv_paused)

            if valid_playlist_pos and playlist_pos != session.track_index:
                self._accumulate_and_evaluate(
                    current_time,
                    time_pos=None,
                    duration=None,
                    is_playing=is_playing,
                )
                if session.qualified:
                    if not session.completion_recorded:
                        self._mark_track_completed(session)
                    session.outcome_finalized = True
                    self._save_current(current_time)

                new_time_pos = (
                    float(time_pos)
                    if _is_valid_number(time_pos) and float(time_pos) >= 0.0  # type: ignore[arg-type]
                    else 0.0
                )
                new_duration = (
                    float(duration)
                    if _is_valid_number(duration) and float(duration) > 0.0  # type: ignore[arg-type]
                    else 0.0
                )
                self._active_track_session = self._begin_track_session(
                    album=self._current_album,
                    stats=self._current_stats,
                    track_index=int(playlist_pos),  # type: ignore[arg-type]
                    start_time_pos=new_time_pos,
                    duration=new_duration,
                    current_time=current_time,
                    is_playing=effective_playing,
                )
                if self._active_track_session is not None:
                    self._accumulate_and_evaluate(
                        current_time,
                        time_pos=new_time_pos,
                        duration=new_duration,
                        is_playing=effective_playing,
                    )
                return

            dirty = self._accumulate_and_evaluate(
                current_time,
                time_pos=time_pos,
                duration=duration,
                is_playing=effective_playing,
            )
            if dirty or (
                session.qualified
                and (current_time - self._last_autosave_time) >= AUTOSAVE_INTERVAL_SECONDS
            ):
                self._save_current(current_time)

    def on_track_skipped(
        self,
        target_track_index: int,
        now: Optional[float] = None,
        time_pos: Optional[float] = None,
        duration: Optional[float] = None,
        is_playing: bool = True,
    ) -> None:
        """Finalize current track as skipped (unless >= 90% completed) and switch to target track."""
        current_time = time.time() if now is None else float(now)
        with self._lock:
            session = self._active_track_session
            if session is None or self._current_album is None or self._current_stats is None:
                return

            self._accumulate_and_evaluate(
                current_time,
                time_pos=time_pos,
                duration=duration,
                is_playing=is_playing,
            )
            if session.qualified and not session.outcome_finalized:
                session.outcome_finalized = True
                if not self._current_album.is_radio and not session.completion_recorded:
                    self._current_stats.tracks[session.filename].skipped_count += 1
                self._save_current(current_time)

            self._active_track_session = self._begin_track_session(
                album=self._current_album,
                stats=self._current_stats,
                track_index=target_track_index,
                start_time_pos=0.0,
                duration=0.0,
                current_time=current_time,
                is_playing=is_playing,
            )

    def on_position_changed(
        self,
        time_pos: float,
        duration: Optional[float] = None,
        now: Optional[float] = None,
        is_playing: bool = True,
    ) -> None:
        """Evaluate completion after a user seek or scrub action."""
        current_time = time.time() if now is None else float(now)
        with self._lock:
            if self._active_track_session is None:
                return
            dirty = self._accumulate_and_evaluate(
                current_time,
                time_pos=time_pos,
                duration=duration,
                is_playing=is_playing,
            )
            if dirty:
                self._save_current(current_time)

    def on_playback_paused(
        self,
        now: Optional[float] = None,
        time_pos: Optional[float] = None,
        duration: Optional[float] = None,
    ) -> None:
        """Pause time accumulation for the active track and persist qualified progress."""
        current_time = time.time() if now is None else float(now)
        with self._lock:
            session = self._active_track_session
            if session is None:
                return
            self._accumulate_and_evaluate(
                current_time,
                time_pos=time_pos,
                duration=duration,
                is_playing=False,
            )
            if session.qualified:
                self._save_current(current_time)

    def on_playback_resumed(
        self,
        album: Album,
        track_index: int,
        time_pos: float,
        now: Optional[float] = None,
    ) -> None:
        """Resume accumulation on an active session, or start a new session if previously ended."""
        current_time = time.time() if now is None else float(now)
        with self._lock:
            session = self._active_track_session
            if (
                session is not None
                and not session.outcome_finalized
                and self._current_album is not None
                and os.path.normpath(self._current_album.path) == os.path.normpath(album.path)
                and self._current_stats is not None
            ):
                if album.is_radio:
                    clamped_index = (
                        max(0, min(len(album.stations) - 1, int(track_index)))
                        if album.stations
                        else 0
                    )
                else:
                    clamped_index = (
                        max(0, min(len(album.files) - 1, int(track_index)))
                        if album.files
                        else 0
                    )
                if session.track_index == clamped_index:
                    session.last_play_timestamp = current_time
                    session.last_time_pos = max(0.0, float(time_pos))
                else:
                    self._active_track_session = self._begin_track_session(
                        album=album,
                        stats=self._current_stats,
                        track_index=clamped_index,
                        start_time_pos=time_pos,
                        duration=0.0,
                        current_time=current_time,
                        is_playing=True,
                    )
            else:
                self.start_album_session(
                    album=album,
                    start_track_index=track_index,
                    start_time_pos=time_pos,
                    now=current_time,
                    is_playing=True,
                )

    def end_album_session(
        self,
        now: Optional[float] = None,
        time_pos: Optional[float] = None,
        duration: Optional[float] = None,
    ) -> None:
        """Finalize the active album session, marking an unfinished qualified track as aborted."""
        current_time = time.time() if now is None else float(now)
        with self._lock:
            session = self._active_track_session
            if session is not None and self._current_stats is not None:
                self._accumulate_and_evaluate(
                    current_time,
                    time_pos=time_pos,
                    duration=duration,
                    is_playing=False,
                )
                if session.qualified and not session.outcome_finalized:
                    session.outcome_finalized = True
                    if (
                        self._current_album is not None
                        and not self._current_album.is_radio
                        and not session.completion_recorded
                    ):
                        self._current_stats.tracks[session.filename].aborted_count += 1
                    self._save_current(current_time)

            self._current_album = None
            self._current_stats = None
            self._active_track_session = None
            self._album_session_qualified = False

    def get_album_statistics(self, album: Album) -> AlbumStatistics:
        """Return a snapshot of current album statistics (live in-memory if active, else from disk)."""
        with self._lock:
            if (
                self._current_album is not None
                and os.path.normpath(self._current_album.path) == os.path.normpath(album.path)
                and self._current_stats is not None
            ):
                return copy.deepcopy(self._current_stats)
            return self.load_album_statistics(album)

    def reset_album_statistics(self, album: Album) -> bool:
        """Reset statistics.json and active in-memory counters for a single album."""
        with self._lock:
            if (
                self._current_album is not None
                and os.path.normpath(self._current_album.path) == os.path.normpath(album.path)
            ):
                self._current_album = album
                self._current_stats = AlbumStatistics.from_dict({}, album=album)
                self._album_session_qualified = False
                if self._active_track_session is not None:
                    self._active_track_session.active_listen_seconds = 0.0
                    self._active_track_session.persisted_listen_seconds = 0.0
                    self._active_track_session.qualified = False
                    self._active_track_session.reached_90_percent = False
                    self._active_track_session.completion_recorded = False
                    self._active_track_session.outcome_finalized = False
                    if self._active_track_session.last_play_timestamp is not None:
                        self._active_track_session.last_play_timestamp = time.time()

            stats_path = os.path.join(album.path, STATISTICS_FILENAME)
            if os.path.isfile(stats_path):
                try:
                    os.remove(stats_path)
                except OSError as exc:
                    logger.warning("Failed to remove statistics file %s: %s", stats_path, exc)
                    return False
            return True
