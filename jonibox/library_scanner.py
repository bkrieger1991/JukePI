"""Recursive music library scanner for JoniBox album directories."""

from dataclasses import asdict, dataclass
import json
import logging
import math
import os
import tempfile
import threading
from typing import Any, Optional

logger = logging.getLogger(__name__)


def _parse_bool_flag(value: Any) -> bool:
    """Parse a boolean flag from JSON/form values safely."""
    if isinstance(value, bool):
        return value
    if isinstance(value, (int, float)):
        return value != 0
    if isinstance(value, str):
        lowered = value.strip().lower()
        if lowered in ("true", "1", "yes", "ja"):
            return True
        if lowered in ("false", "0", "no", "nein", ""):
            return False
    return False


def _parse_non_negative_int(value: Any, default: int = 0) -> int:
    """Parse a non-negative integer from JSON metadata, returning default on error."""
    if value is None or isinstance(value, bool):
        return default
    try:
        parsed = int(value)
    except (TypeError, ValueError):
        return default
    return max(0, parsed)


def _parse_non_negative_float(value: Any, default: float = 0.0) -> float:
    """Parse a finite non-negative float from JSON metadata, returning default on error."""
    if value is None or isinstance(value, bool):
        return default
    try:
        parsed = float(value)
    except (TypeError, ValueError):
        return default
    if not math.isfinite(parsed):
        return default
    return max(0.0, parsed)


@dataclass
class Album:
    """Metadata and local file paths for a single album assigned to an NFC tag."""

    tag_id: str
    titel: str
    interpret: str
    files: list[str]
    cover: Optional[str]
    path: str
    audiobook: bool = False
    saved_track_index: int = 0
    saved_time_pos: float = 0.0

    def __getitem__(self, key: str) -> Any:
        """Allow dictionary-style field access for backward compatibility."""
        if hasattr(self, key):
            return getattr(self, key)
        raise KeyError(key)

    def get(self, key: str, default: Any = None) -> Any:
        """Return field value by name or default if the attribute does not exist."""
        return getattr(self, key, default)

    def to_dict(self) -> dict[str, Any]:
        """Serialize album metadata into a plain dictionary."""
        return asdict(self)


class LibraryScanner:
    """Scans a music directory tree for album.json descriptors and audio tracks."""

    SUPPORTED_AUDIO_EXTENSIONS: tuple[str, ...] = (".mp3", ".ogg", ".flac", ".wav", ".m4a")
    COVER_FILENAMES: tuple[str, ...] = ("cover.jpg", "cover.png", "folder.jpg", "Cover.jpg")

    def __init__(self, music_dir: str) -> None:
        self.music_dir: str = music_dir
        self._lock = threading.RLock()
        self._library: dict[str, Album] = {}

    def scan(self) -> dict[str, Album]:
        """Walk the music directory and index all valid albums by NFC tag ID."""
        discovered: dict[str, Album] = {}
        if not os.path.isdir(self.music_dir):
            logger.warning("Music directory does not exist: %s", self.music_dir)
            with self._lock:
                self._library = discovered
            return dict(discovered)

        for root, _dirs, files in os.walk(self.music_dir):
            if "album.json" not in files:
                continue

            album = self._load_album_dir(root)
            if album is not None:
                discovered[album.tag_id] = album

        with self._lock:
            self._library = discovered
        return dict(discovered)

    def _load_album_dir(self, album_dir: str) -> Optional[Album]:
        """Parse album.json and discover audio tracks and cover art in one folder."""
        manifest_path = os.path.join(album_dir, "album.json")
        try:
            with open(manifest_path, "r", encoding="utf-8") as handle:
                data = json.load(handle)
        except (OSError, json.JSONDecodeError) as exc:
            logger.warning("Failed to read %s: %s", manifest_path, exc)
            return None

        if not isinstance(data, dict):
            logger.warning("Ignoring invalid manifest (expected JSON object): %s", manifest_path)
            return None

        raw_tag = data.get("tag_id")
        tag_id = str(raw_tag).strip() if raw_tag is not None else ""
        if not tag_id:
            logger.warning("Skipping album without tag_id in %s", manifest_path)
            return None

        folder_name = os.path.basename(album_dir)
        titel = str(data.get("titel") or folder_name).strip() or folder_name
        interpret = str(data.get("interpret") or "Unbekannter Künstler").strip() or "Unbekannter Künstler"

        audio_files = self._collect_audio_files(album_dir)
        if not audio_files:
            logger.warning("Skipping album %s with no supported audio files.", album_dir)
            return None

        audiobook = _parse_bool_flag(data.get("audiobook", False))
        saved_track_index = 0
        saved_time_pos = 0.0
        if audiobook:
            raw_track: Any = 0
            for key in ("saved_track_index", "track_index", "resume_track", "track"):
                if key in data and data[key] is not None:
                    raw_track = data[key]
                    break

            raw_pos: Any = 0.0
            for key in ("saved_time_pos", "time_pos", "resume_pos", "second", "seconds", "position"):
                if key in data and data[key] is not None:
                    raw_pos = data[key]
                    break

            parsed_track = _parse_non_negative_int(raw_track, default=0)
            parsed_pos = _parse_non_negative_float(raw_pos, default=0.0)
            if 0 <= parsed_track < len(audio_files):
                saved_track_index = parsed_track
                saved_time_pos = round(max(0.0, parsed_pos), 2)
            else:
                saved_track_index = 0
                saved_time_pos = 0.0

        cover_path = self._find_cover_art(album_dir)
        return Album(
            tag_id=tag_id,
            titel=titel,
            interpret=interpret,
            files=audio_files,
            cover=cover_path,
            path=album_dir,
            audiobook=audiobook,
            saved_track_index=saved_track_index,
            saved_time_pos=saved_time_pos,
        )

    def _collect_audio_files(self, album_dir: str) -> list[str]:
        """List and sort supported audio files without glob wildcard issues."""
        try:
            entries = os.listdir(album_dir)
        except OSError as exc:
            logger.warning("Failed to list directory %s: %s", album_dir, exc)
            return []

        audio_paths: list[str] = []
        for entry in entries:
            if not entry.lower().endswith(self.SUPPORTED_AUDIO_EXTENSIONS):
                continue
            full_path = os.path.join(album_dir, entry)
            if os.path.isfile(full_path):
                audio_paths.append(full_path)

        audio_paths.sort()
        return audio_paths

    def _find_cover_art(self, album_dir: str) -> Optional[str]:
        """Return the first matching cover image path in album_dir, if any."""
        for candidate in self.COVER_FILENAMES:
            candidate_path = os.path.join(album_dir, candidate)
            if os.path.isfile(candidate_path):
                return candidate_path
        return None

    def get_album(self, tag_id: str) -> Optional[Album]:
        """Look up a previously indexed album by its NFC tag ID."""
        with self._lock:
            return self._library.get(tag_id)

    def get_all_albums(self) -> dict[str, Album]:
        """Return a shallow copy of the indexed album library."""
        with self._lock:
            return dict(self._library)

    def save_audiobook_progress(self, tag_id: str, track_index: int, time_pos: float) -> bool:
        """Persist track index and second offset into an audiobook's album.json."""
        clean_tag = str(tag_id).strip()
        with self._lock:
            album = self._library.get(clean_tag)
            if album is None or not album.audiobook:
                return False

            if album.files:
                clamped_track = max(0, min(len(album.files) - 1, int(track_index)))
            else:
                clamped_track = max(0, int(track_index))
            clamped_pos = round(max(0.0, float(time_pos)), 2)

            album.saved_track_index = clamped_track
            album.saved_time_pos = clamped_pos

            manifest_path = os.path.join(album.path, "album.json")
            manifest: dict[str, Any] = {}
            if os.path.isfile(manifest_path):
                try:
                    with open(manifest_path, "r", encoding="utf-8") as handle:
                        parsed = json.load(handle)
                    if isinstance(parsed, dict):
                        manifest = parsed
                except (OSError, json.JSONDecodeError):
                    manifest = {}

            manifest["tag_id"] = album.tag_id
            manifest["titel"] = album.titel
            manifest["interpret"] = album.interpret
            manifest["audiobook"] = True
            manifest["saved_track_index"] = clamped_track
            manifest["saved_time_pos"] = clamped_pos

            tmp_path: Optional[str] = None
            try:
                os.makedirs(album.path, exist_ok=True)
                fd, tmp_path = tempfile.mkstemp(prefix=".album_", suffix=".tmp", dir=album.path)
                with os.fdopen(fd, "w", encoding="utf-8") as handle:
                    json.dump(manifest, handle, indent=2, ensure_ascii=False)
                    handle.write("\n")
                    handle.flush()
                    os.fsync(handle.fileno())
                os.replace(tmp_path, manifest_path)
                return True
            except OSError as exc:
                logger.warning("Failed to persist audiobook progress to %s: %s", manifest_path, exc)
                if tmp_path and os.path.exists(tmp_path):
                    try:
                        os.remove(tmp_path)
                    except OSError:
                        pass
                return False
