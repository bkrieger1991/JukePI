"""Recursive music library scanner for JoniBox album directories."""

from dataclasses import asdict, dataclass, field
import json
import logging
import math
import os
import re
import tempfile
import threading
from typing import Any, Optional
from urllib.parse import urlparse

from jonibox.nfc_utils import normalize_tag_id

logger = logging.getLogger(__name__)

_LEADING_TRACK_PREFIX_RE = re.compile(r"^\d+\s*[-._ ]\s*(.+)$")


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


def is_valid_stream_url(url: Any) -> bool:
    """Return True only for well-formed http:// or https:// radio stream URLs."""
    if not isinstance(url, str):
        return False
    text = url.strip()
    if not text or any(ch.isspace() or ord(ch) < 32 for ch in text):
        return False
    try:
        parsed = urlparse(text)
    except ValueError:
        return False
    return parsed.scheme.lower() in ("http", "https") and bool(parsed.netloc)


@dataclass
class RadioStation:
    """Single web radio station stream entry stored on a radio NFC tile."""

    name: str
    stream_url: str
    subtitle: str = ""

    def to_dict(self) -> dict[str, Any]:
        """Serialize station metadata into a plain dictionary."""
        return {
            "name": self.name,
            "stream_url": self.stream_url,
            "subtitle": self.subtitle,
        }


def parse_radio_stations(
    data: dict[str, Any],
    default_name: str = "",
    default_subtitle: str = "",
) -> list[RadioStation]:
    """Parse and validate radio station entries from an album.json payload."""
    stations: list[RadioStation] = []
    raw_stations = data.get("stations")
    if isinstance(raw_stations, list):
        for idx, entry in enumerate(raw_stations, start=1):
            if not isinstance(entry, dict):
                continue
            raw_url = entry.get("stream_url")
            if not is_valid_stream_url(raw_url):
                continue
            clean_url = str(raw_url).strip()
            station_name = str(entry.get("name") or default_name or f"Sender {idx}").strip()
            if not station_name:
                station_name = default_name or f"Sender {idx}"
            subtitle = str(entry.get("subtitle") or "").strip()
            stations.append(
                RadioStation(
                    name=station_name,
                    stream_url=clean_url,
                    subtitle=subtitle,
                )
            )

    if not stations:
        raw_url = data.get("stream_url")
        if is_valid_stream_url(raw_url):
            stations.append(
                RadioStation(
                    name=(default_name or "Webradio").strip() or "Webradio",
                    stream_url=str(raw_url).strip(),
                    subtitle=str(default_subtitle or "").strip(),
                )
            )

    return stations


@dataclass
class TrackMetadata:
    """Display metadata for a single local audio track or audiobook chapter."""

    file: str
    title: str
    duration: float = 0.0

    def to_dict(self) -> dict[str, Any]:
        """Serialize track metadata into a plain JSON-compatible dictionary."""
        rounded = round(max(0.0, float(self.duration)), 2)
        duration_val: int | float = int(rounded) if rounded == int(rounded) else rounded
        return {
            "file": self.file,
            "title": self.title,
            "duration": duration_val,
        }


def derive_track_title_from_filename(filename: str) -> str:
    """Derive a clean display title from an audio filename without external ID3 deps."""
    basename = os.path.basename(str(filename or "").strip())
    stem = os.path.splitext(basename)[0].strip()
    if not stem:
        return basename or "Unbekannter Titel"
    match = _LEADING_TRACK_PREFIX_RE.match(stem)
    if match:
        cleaned = match.group(1).strip()
        if cleaned:
            return cleaned
    return stem


def build_album_tracks(audio_files: list[str], raw_tracks: Any = None) -> list[TrackMetadata]:
    """Build ordered TrackMetadata list using optional album.json tracks with filename fallback."""
    by_exact_file: dict[str, dict[str, Any]] = {}
    by_lower_file: dict[str, dict[str, Any]] = {}
    indexed_entries: list[Optional[dict[str, Any]]] = []

    if isinstance(raw_tracks, list):
        for entry in raw_tracks:
            if not isinstance(entry, dict):
                indexed_entries.append(None)
                continue
            indexed_entries.append(entry)
            raw_file = str(entry.get("file") or "").strip()
            if raw_file:
                base = os.path.basename(raw_file.replace("\\", "/")).strip()
                if base:
                    by_exact_file.setdefault(base, entry)
                    by_lower_file.setdefault(base.lower(), entry)

    result: list[TrackMetadata] = []
    for idx, file_path in enumerate(audio_files):
        basename = os.path.basename(file_path)
        matched = by_exact_file.get(basename) or by_lower_file.get(basename.lower())
        if matched is None and idx < len(indexed_entries):
            candidate = indexed_entries[idx]
            if candidate is not None and not str(candidate.get("file") or "").strip():
                matched = candidate

        title = ""
        duration = 0.0
        if matched is not None:
            title = str(matched.get("title") or "").strip()
            duration = _parse_non_negative_float(matched.get("duration"), default=0.0)

        if not title:
            title = derive_track_title_from_filename(basename)

        result.append(TrackMetadata(file=basename, title=title, duration=duration))
    return result


@dataclass
class Album:
    """Metadata and local file paths or radio streams assigned to an NFC tag."""

    tag_id: str
    titel: str
    interpret: str
    files: list[str]
    cover: Optional[str]
    path: str
    audiobook: bool = False
    saved_track_index: int = 0
    saved_time_pos: float = 0.0
    media_type: str = "album"
    stream_url: Optional[str] = None
    stations: list[RadioStation] = field(default_factory=list)
    tracks: list[TrackMetadata] = field(default_factory=list)
    album_id: str = ""
    meta_version: int = 1
    content_version: int = 1

    def __post_init__(self) -> None:
        """Ensure non-radio albums always expose derived TrackMetadata entries."""
        if not self.is_radio and self.files and not self.tracks:
            self.tracks = build_album_tracks(self.files)

    @property
    def is_radio(self) -> bool:
        """Return True when this tile represents a live web radio stream."""
        return self.media_type == "radio"

    @property
    def is_multi_station(self) -> bool:
        """Return True when this radio tile holds more than one zappable station."""
        return self.is_radio and len(self.stations) > 1

    @property
    def item_count(self) -> int:
        """Return total selectable items (stations for radio, tracks for albums/audiobooks)."""
        if self.is_radio:
            return len(self.stations) if self.stations else (1 if self.stream_url else 0)
        return len(self.tracks) if self.tracks else len(self.files)

    @property
    def has_track_list(self) -> bool:
        """Return True when the tile contains more than one selectable track or station."""
        return self.item_count > 1

    @property
    def assigned(self) -> bool:
        """Return True when an NFC tag ID is assigned to this album or radio tile."""
        return bool(self.tag_id.strip())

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
        self._albums_by_folder: dict[str, Album] = {}
        self._albums_by_id: dict[str, Album] = {}

    def scan(self) -> dict[str, Album]:
        """Walk the music directory and index assigned albums by tag ID, album_id, and folder."""
        discovered_by_tag: dict[str, Album] = {}
        discovered_by_folder: dict[str, Album] = {}
        discovered_by_id: dict[str, Album] = {}
        if not os.path.isdir(self.music_dir):
            logger.warning("Music directory does not exist: %s", self.music_dir)
            with self._lock:
                self._library = discovered_by_tag
                self._albums_by_folder = discovered_by_folder
                self._albums_by_id = discovered_by_id
            return dict(discovered_by_tag)

        for root, dirs, files in os.walk(self.music_dir):
            dirs[:] = sorted(d for d in dirs if not d.startswith("."))
            if "album.json" not in files:
                continue

            album = self._load_album_dir(root)
            if album is not None:
                rel_key = os.path.relpath(root, self.music_dir).replace("\\", "/")
                discovered_by_folder[rel_key] = album
                if album.tag_id:
                    discovered_by_tag[album.tag_id] = album
                if album.album_id:
                    discovered_by_id[album.album_id] = album

        with self._lock:
            self._library = discovered_by_tag
            self._albums_by_folder = discovered_by_folder
            self._albums_by_id = discovered_by_id
        return dict(discovered_by_tag)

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
        tag_id = normalize_tag_id(str(raw_tag)) if raw_tag is not None else ""
        album_id = str(data.get("album_id") or "").strip()
        meta_version = max(1, _parse_non_negative_int(data.get("meta_version"), default=1))
        content_version = max(1, _parse_non_negative_int(data.get("content_version"), default=1))

        folder_name = os.path.basename(album_dir)
        titel = str(data.get("titel") or folder_name).strip() or folder_name
        interpret = str(data.get("interpret") or "Unbekannter Künstler").strip() or "Unbekannter Künstler"
        cover_path = self._find_cover_art(album_dir)

        raw_type = str(data.get("type") or data.get("media_type") or "album").strip().lower()
        if raw_type == "radio":
            stations = parse_radio_stations(
                data,
                default_name=titel,
                default_subtitle=interpret,
            )
            if not stations:
                logger.warning(
                    "Skipping radio tile %s with no valid http(s) stream_url.",
                    album_dir,
                )
                return None
            return Album(
                tag_id=tag_id,
                titel=titel,
                interpret=interpret,
                files=[],
                cover=cover_path,
                path=album_dir,
                audiobook=False,
                saved_track_index=0,
                saved_time_pos=0.0,
                media_type="radio",
                stream_url=stations[0].stream_url,
                stations=stations,
                album_id=album_id,
                meta_version=meta_version,
                content_version=content_version,
            )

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

        tracks = build_album_tracks(audio_files, data.get("tracks"))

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
            tracks=tracks,
            album_id=album_id,
            meta_version=meta_version,
            content_version=content_version,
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
            if entry.startswith("."):
                continue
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
        """Look up a previously indexed album by its non-empty NFC tag ID."""
        clean_tag = str(tag_id or "").strip()
        if not clean_tag:
            return None
        with self._lock:
            return self._library.get(clean_tag)

    def get_all_albums(self) -> dict[str, Album]:
        """Return a shallow copy of the tag-indexed album library (assigned tags only)."""
        with self._lock:
            return dict(self._library)

    def get_albums_by_folder(self) -> dict[str, Album]:
        """Return a shallow copy of all valid albums (assigned and unassigned) keyed by folder."""
        with self._lock:
            return dict(self._albums_by_folder)

    def get_library_entries(self) -> list[Album]:
        """Return all valid indexed albums and radio tiles including unassigned uploads."""
        with self._lock:
            return list(self._albums_by_folder.values())

    def get_album_by_id(self, album_id: str) -> Optional[Album]:
        """Look up a previously indexed album by its cloud album_id."""
        clean_id = str(album_id or "").strip()
        if not clean_id:
            return None
        with self._lock:
            return self._albums_by_id.get(clean_id)

    def find_album(self, album_id: str) -> Optional[Album]:
        """Find an album (assigned or unassigned) by cloud album_id, tag_id, relative folder, or folder basename."""
        clean_id = str(album_id or "").strip()
        if not clean_id:
            return None
        with self._lock:
            if clean_id in self._albums_by_id:
                return self._albums_by_id[clean_id]
            for album in self._albums_by_folder.values():
                if album.album_id and album.album_id == clean_id:
                    return album
            if clean_id in self._library:
                return self._library[clean_id]
            if clean_id in self._albums_by_folder:
                return self._albums_by_folder[clean_id]
            for album in self._albums_by_folder.values():
                if os.path.basename(os.path.normpath(album.path)) == clean_id:
                    return album
            return None

    def reset_audiobook_progress(self, album: Album) -> bool:
        """Reset saved_track_index and saved_time_pos to 0 in album.json for the given album."""
        with self._lock:
            album.saved_track_index = 0
            album.saved_time_pos = 0.0
            target_norm = os.path.normpath(album.path)
            for candidate in list(self._albums_by_folder.values()) + list(self._library.values()):
                if os.path.normpath(candidate.path) == target_norm:
                    candidate.saved_track_index = 0
                    candidate.saved_time_pos = 0.0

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
            if album.album_id:
                manifest["album_id"] = album.album_id
            if album.audiobook:
                manifest["audiobook"] = True
            manifest["saved_track_index"] = 0
            manifest["saved_time_pos"] = 0.0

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
                logger.warning("Failed to reset audiobook progress in %s: %s", manifest_path, exc)
                if tmp_path and os.path.exists(tmp_path):
                    try:
                        os.remove(tmp_path)
                    except OSError:
                        pass
                return False

    def save_audiobook_progress(self, tag_id: str, track_index: int, time_pos: float) -> bool:
        """Persist track index and second offset into an audiobook's album.json."""
        clean_tag = str(tag_id).strip()
        if not clean_tag:
            return False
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
            for folder_album in self._albums_by_folder.values():
                if os.path.normpath(folder_album.path) == os.path.normpath(album.path):
                    folder_album.saved_track_index = clamped_track
                    folder_album.saved_time_pos = clamped_pos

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
            if album.album_id:
                manifest["album_id"] = album.album_id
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
