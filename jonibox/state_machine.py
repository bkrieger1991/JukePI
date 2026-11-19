"""Central deterministic playback and display state machine for JoniBox."""

from enum import Enum
import logging
import threading
import time
from typing import Optional

from jonibox.audio_engine import AudioEngine
from jonibox.config_manager import ConfigManager
from jonibox.library_scanner import Album, LibraryScanner

logger = logging.getLogger(__name__)


class ScreenMode(Enum):
    """High-level display modes rendered by the JoniBox UI."""

    IDLE = "idle"
    PLAYING = "playing"
    TAG_REMOVED_GRACE = "tag_removed_grace"
    UNKNOWN_TAG = "unknown_tag"
    ERROR = "error"


class StateMachine:
    """Coordinates RFID events, music library lookup, and MPV playback state."""

    STATUS_POLL_INTERVAL_SECONDS: float = 0.4

    def __init__(
        self,
        config_manager: ConfigManager,
        library_scanner: LibraryScanner,
        audio_engine: AudioEngine,
    ) -> None:
        self.config_manager: ConfigManager = config_manager
        self.library_scanner: LibraryScanner = library_scanner
        self.audio_engine: AudioEngine = audio_engine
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
        self.error_message: Optional[str] = None

        self.track_title: str = ""
        self.track_artist: str = ""
        self.track_album: str = ""
        self.time_pos: float = 0.0
        self.duration: float = 0.0
        self.volume_val: float = float(config.volume.startup_volume)
        self.last_poll_time: float = 0.0

    def on_tag_placed(self, tag_id: str) -> None:
        """Handle placement of an NFC tile onto the JoniBox reader."""
        normalized_id = str(tag_id).strip()
        if not normalized_id:
            return

        with self._lock:
            self.tag_present = True
            self.tag_removed_time = 0.0
            self.error_message = None

            if normalized_id != self.current_tag:
                library = self.library_scanner.scan()
                if normalized_id in library:
                    album = library[normalized_id]
                    self.unknown_tag_display = None
                    self.current_tag = normalized_id
                    self.current_album = album
                    self.saved_track_index = 0
                    self.saved_time_pos = 0.0
                    self.time_pos = 0.0
                    self.duration = 0.0
                    self.track_title = ""
                    self.track_artist = album.interpret
                    self.track_album = album.titel
                    self.last_poll_time = 0.0

                    logger.info("Starting new album: %s (tag %s)", album.titel, normalized_id)
                    self.audio_engine.load_album_files(album.files)
                    self.is_playing = True
                else:
                    logger.info("Unknown NFC tag detected: %s", normalized_id)
                    if self.current_album is not None:
                        self.audio_engine.stop()
                    self.current_tag = None
                    self.current_album = None
                    self.is_playing = False
                    self.unknown_tag_display = normalized_id
            else:
                if self.current_album is not None and not self.is_playing:
                    logger.info(
                        "Same tile returned -> resuming at %ds.",
                        int(self.saved_time_pos),
                    )
                    self.audio_engine.play()
                    self.is_playing = True

    def on_tag_removed(self, tag_id: str = "", now: Optional[float] = None) -> None:
        """Handle debounced removal of the active NFC tile."""
        current_time = time.time() if now is None else float(now)
        with self._lock:
            self.tag_present = False
            self.tag_removed_time = current_time

            if self.current_album is not None:
                pos_now = self.audio_engine.get_property("time-pos", 0.0)
                idx_now = self.audio_engine.get_property("playlist-pos", 0)
                if pos_now is not None:
                    try:
                        self.saved_time_pos = float(pos_now)
                    except (TypeError, ValueError):
                        pass
                if idx_now is not None:
                    try:
                        self.saved_track_index = int(idx_now)
                    except (TypeError, ValueError):
                        pass
                self.audio_engine.pause()

            self.is_playing = False
            logger.info("Tag %s removed -> playback paused at %.1fs.", tag_id, self.saved_time_pos)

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

    def get_screen_mode(self, now: Optional[float] = None) -> ScreenMode:
        """Determine the active UI screen mode from current device state."""
        current_time = time.time() if now is None else float(now)
        with self._lock:
            if self.error_message:
                return ScreenMode.ERROR
            if self.should_show_player(current_time):
                return ScreenMode.PLAYING if self.tag_present else ScreenMode.TAG_REMOVED_GRACE
            if self.unknown_tag_display:
                return ScreenMode.UNKNOWN_TAG
            return ScreenMode.IDLE

    def update(self, now: Optional[float] = None, is_scrubbing: bool = False) -> None:
        """Refresh MPV playback status periodically while the player view is visible."""
        current_time = time.time() if now is None else float(now)
        with self._lock:
            if not self.should_show_player(current_time):
                return
            if current_time - self.last_poll_time <= self.STATUS_POLL_INTERVAL_SECONDS:
                return

            self.last_poll_time = current_time
            status = self.audio_engine.poll_status(fallback_time_pos=self.saved_time_pos)

            if not is_scrubbing:
                self.time_pos = status.time_pos
            self.duration = status.duration
            self.volume_val = status.volume

            album = self.current_album
            self.track_title = status.media_title if status.media_title else "Titel lädt..."
            self.track_artist = status.artist if status.artist else (album.interpret if album else "")
            self.track_album = status.album if status.album else (album.titel if album else "")

    def toggle_play_pause(self) -> None:
        """Toggle playback pause state when controls are unlocked."""
        with self._lock:
            if not self.tag_present or self.current_album is None:
                return
            if self.is_playing:
                self.audio_engine.pause()
                self.is_playing = False
            else:
                self.audio_engine.play()
                self.is_playing = True

    def next_track(self) -> None:
        """Skip to the next track when controls are unlocked."""
        with self._lock:
            if not self.tag_present or self.current_album is None:
                return
            self.audio_engine.next_track()

    def prev_track(self) -> None:
        """Return to the previous track when controls are unlocked."""
        with self._lock:
            if not self.tag_present or self.current_album is None:
                return
            self.audio_engine.prev_track()

    def seek(self, target_seconds: float) -> None:
        """Seek to an absolute position in seconds when controls are unlocked."""
        with self._lock:
            if not self.tag_present or self.current_album is None:
                return
            clamped = max(0.0, float(target_seconds))
            self.time_pos = clamped
            self.audio_engine.seek_absolute(clamped)

    def set_scrub_preview(self, target_seconds: float) -> None:
        """Update displayed playback position while dragging the scrubber."""
        with self._lock:
            if not self.tag_present or self.current_album is None:
                return
            self.time_pos = max(0.0, float(target_seconds))

    def volume_up(self) -> None:
        """Increase playback volume by 5 steps when controls are unlocked."""
        with self._lock:
            if not self.tag_present or self.current_album is None:
                return
            self.audio_engine.add_volume(5)
            self.volume_val = min(100.0, self.volume_val + 5.0)

    def volume_down(self) -> None:
        """Decrease playback volume by 5 steps when controls are unlocked."""
        with self._lock:
            if not self.tag_present or self.current_album is None:
                return
            self.audio_engine.add_volume(-5)
            self.volume_val = max(0.0, self.volume_val - 5.0)

    def set_error(self, message: Optional[str]) -> None:
        """Set or clear a user-visible error message."""
        with self._lock:
            self.error_message = message
