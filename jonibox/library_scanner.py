"""Recursive music library scanner for JoniBox album directories."""

from dataclasses import asdict, dataclass
import json
import logging
import os
import threading
from typing import Any, Optional

logger = logging.getLogger(__name__)


@dataclass
class Album:
    """Metadata and local file paths for a single album assigned to an NFC tag."""

    tag_id: str
    titel: str
    interpret: str
    files: list[str]
    cover: Optional[str]
    path: str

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

        cover_path = self._find_cover_art(album_dir)
        return Album(
            tag_id=tag_id,
            titel=titel,
            interpret=interpret,
            files=audio_files,
            cover=cover_path,
            path=album_dir,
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
