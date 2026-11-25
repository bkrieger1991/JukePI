"""Automated Spotify metadata, download, packaging, and deployment pipeline."""

from concurrent.futures import ThreadPoolExecutor
import glob
import io
import json
import logging
import os
import queue
import re
import shutil
import socket
import subprocess
import sys
import threading
import time
from typing import Any, Callable, Optional
from urllib.parse import urlparse

from mutagen import File as MutagenFile
from PIL import Image, ImageDraw
import requests

from jonibox.library_scanner import (
    LibraryScanner,
    RadioStation,
    _parse_bool_flag,
    derive_track_title_from_filename,
    is_valid_stream_url,
    parse_radio_stations,
)
from jonibox.nfc_utils import is_nfc_tools_serial, normalize_tag_id
from jonibox_manager.audio_normalizer import (
    AlbumNormalizationResult,
    DEFAULT_TARGET_LUFS,
    LibraryNormalizationSummary,
    normalize_album_directory as _normalize_album_directory,
    normalize_smb_library as _normalize_smb_library,
)
from jonibox_manager.models import (
    AlbumImportResult,
    ImportProgressUpdate,
    PreparedAlbumEntry,
    RadioStationEntry,
    SpotifyAlbumMetadata,
    SpotifyTrackPreview,
)
from jonibox_manager.radio_browser import generate_radio_fallback_cover
from jonibox_manager.transport import IBoxTransport, LocalNetworkTransport, TransportError

logger = logging.getLogger(__name__)

DEFAULT_SMB_SHARE_ROOT = r"\\jonibox\Musik"
MIN_COVER_SIZE = 500
DEFAULT_COVER_SIZE = 600


def get_default_staging_dir() -> str:
    """Return the default local directory for staging prepared albums."""
    local_app_data = os.environ.get("LOCALAPPDATA", "").strip()
    if local_app_data:
        return os.path.abspath(
            os.path.join(local_app_data, "JoniBoxManager", "prepared_albums")
        )
    return os.path.abspath(
        os.path.join(os.path.expanduser("~"), ".jonibox_manager", "prepared_albums")
    )


def _read_album_manifest(album_dir: str) -> dict[str, Any]:
    """Read album.json from album_dir safely, returning an empty dict on failure."""
    manifest_path = os.path.join(album_dir, "album.json")
    if not os.path.isfile(manifest_path):
        return {}
    try:
        with open(manifest_path, "r", encoding="utf-8") as handle:
            parsed = json.load(handle)
        return parsed if isinstance(parsed, dict) else {}
    except (OSError, json.JSONDecodeError):
        return {}


def _is_within_directory(base_dir: str, target_path: str) -> bool:
    """Return True when target_path resolves strictly inside base_dir."""
    real_base = os.path.realpath(base_dir)
    real_target = os.path.realpath(target_path)
    try:
        common = os.path.commonpath([real_base, real_target])
    except ValueError:
        return False
    return common == real_base and real_target != real_base

_INVALID_FS_CHARS_RE = re.compile(r'[<>:"/\\|?*\x00-\x1f]')
_WHITESPACE_RE = re.compile(r"\s+")
_WINDOWS_RESERVED_NAMES = frozenset(
    {"CON", "PRN", "AUX", "NUL"}
    | {f"COM{i}" for i in range(1, 10)}
    | {f"LPT{i}" for i in range(1, 10)}
)
_LEADING_TRACK_NUMBER_RE = re.compile(r"^(\d+)\s*[-._ ]\s*(.+)$")
_ANSI_ESCAPE_RE = re.compile(r"\x1b\[[0-9;]*[A-Za-z]")

_SPOTIFY_URI_RE = re.compile(r"^spotify:(album|playlist|track):([A-Za-z0-9]+)$", re.IGNORECASE)
_SPOTIFY_ID_RE = re.compile(r"^[A-Za-z0-9]{8,64}$")

_FOUND_SONGS_RE = re.compile(
    r"^(?:INFO:\s*)?Found\s+(\d+)\s+songs?\s+in\s+(.+?)(?:\s*\((?:Album|Playlist|Artist)\))?\s*$",
    re.IGNORECASE,
)
_COMPLETE_FRACTION_RE = re.compile(r"^\s*(\d+)\s*/\s*(\d+)\s+complete\b", re.IGNORECASE)
_DOWNLOADED_RE = re.compile(r'^(?:INFO:\s*)?Downloaded\s+"(.+?)"(?::\s*.*)?$', re.IGNORECASE)
_SKIPPING_RE = re.compile(r"^(?:INFO:\s*)?Skipping\s+(.+?)(?:\s+\(.*\))?\s*$", re.IGNORECASE)
_SONG_STAGE_RE = re.compile(
    r"^(.+?):\s*(Searching for song|Getting audio meta|Downloading|Converting|Embedding metadata|Done|Skipped|Error)\s*$",
    re.IGNORECASE,
)
_URL_ERROR_LINE_RE = re.compile(
    r"^(https?://open\.spotify\.com/track/[A-Za-z0-9]+)\s*-\s*(.+)$",
    re.IGNORECASE,
)
_ERROR_DETAIL_LINE_RE = re.compile(
    r"^(?:ERROR:\s*)?([A-Za-z0-9_]*Error)\s*:\s*(.*)$",
    re.IGNORECASE,
)
_PERCENT_RE = re.compile(r"(\d{1,3})\s*%")

_STAGE_PROGRESS_MAP: dict[str, tuple[float, str]] = {
    "searching for song": (0.25, "Suche Audioquelle"),
    "getting audio meta": (0.40, "Lade Audio-Metadaten"),
    "downloading": (0.70, "Lade Audio"),
    "converting": (0.85, "Konvertiere MP3"),
    "embedding metadata": (0.95, "Schreibe Tags & Cover"),
    "done": (1.00, "Fertig"),
    "skipped": (1.00, "Bereits vorhanden"),
    "error": (1.00, "Titel fehlgeschlagen"),
}


class SpotifyImportError(Exception):
    """Raised when validation, download, packaging, or deployment fails."""


def parse_spotify_url(raw_url: str) -> tuple[str, str, str]:
    """Validate and normalize a Spotify album, playlist, or track URL/URI.

    Returns (source_type, spotify_id, canonical_url).
    """
    text = str(raw_url or "").strip()
    if not text:
        raise SpotifyImportError("Bitte eine gültige Spotify-Album- oder Playlist-URL eingeben.")

    uri_match = _SPOTIFY_URI_RE.match(text)
    if uri_match:
        source_type = uri_match.group(1).lower()
        spotify_id = uri_match.group(2)
        return (source_type, spotify_id, f"https://open.spotify.com/{source_type}/{spotify_id}")

    candidate = text if "://" in text else f"https://{text}"
    parsed = urlparse(candidate)
    host = (parsed.hostname or "").lower()
    if host not in ("open.spotify.com", "play.spotify.com"):
        raise SpotifyImportError(
            "Ungültige Spotify-URL. Erwartet wird ein Link wie https://open.spotify.com/album/..."
        )

    parts = [part for part in parsed.path.split("/") if part]
    if parts and parts[0].lower().startswith("intl-"):
        parts = parts[1:]
    if parts and parts[0].lower() == "embed":
        parts = parts[1:]

    if len(parts) < 2:
        raise SpotifyImportError(
            "Die Spotify-URL enthält keinen gültigen Album-, Playlist- oder Track-Pfad."
        )

    source_type = parts[0].lower()
    spotify_id = parts[1]
    if source_type not in ("album", "playlist", "track"):
        raise SpotifyImportError(
            f"Der Spotify-Typ „{source_type}“ wird nicht unterstützt (nur Album, Playlist oder Track)."
        )
    if not _SPOTIFY_ID_RE.match(spotify_id):
        raise SpotifyImportError("Ungültige Spotify-ID in der eingegebenen URL.")

    canonical_url = f"https://open.spotify.com/{source_type}/{spotify_id}"
    return (source_type, spotify_id, canonical_url)


def build_album_slug(title: str, artist: str = "", fallback: str = "album") -> str:
    """Create a filesystem-safe single directory name from album title and artist."""
    clean_title = str(title or "").strip()
    clean_artist = str(artist or "").strip()

    if clean_title and clean_artist and clean_artist.lower() not in clean_title.lower():
        combined = f"{clean_artist} - {clean_title}"
    else:
        combined = clean_title or clean_artist

    sanitized = combined.replace(":", " - ").replace("/", "-").replace("\\", "-")
    sanitized = _INVALID_FS_CHARS_RE.sub("", sanitized)
    sanitized = _WHITESPACE_RE.sub(" ", sanitized).strip(" .-_")

    if not sanitized or sanitized in (".", ".."):
        sanitized = _INVALID_FS_CHARS_RE.sub("_", str(fallback or "album")).strip(" .-_")
    if not sanitized or sanitized in (".", ".."):
        sanitized = "album"

    if len(sanitized) > 96:
        sanitized = sanitized[:96].rstrip(" .-_") or "album"
    if sanitized.upper() in _WINDOWS_RESERVED_NAMES:
        sanitized = f"{sanitized}_album"
    return sanitized


def _normalize_match_text(text: str) -> str:
    """Normalize track titles or filenames for fuzzy matching across spotdl output."""
    return re.sub(r"[^0-9a-zA-ZäöüÄÖÜß]+", " ", str(text or "").lower()).strip()


def _strip_leading_track_number(filename: str) -> tuple[Optional[int], str]:
    """Return (leading_track_number_or_None, remainder_stem) for an audio filename."""
    stem = os.path.splitext(os.path.basename(filename))[0]
    match = _LEADING_TRACK_NUMBER_RE.match(stem)
    if match:
        return (int(match.group(1)), match.group(2).strip())
    return (None, stem.strip())


def _match_file_to_track(
    filename: str,
    tracks: list[SpotifyTrackPreview],
) -> Optional[SpotifyTrackPreview]:
    """Match an audio filename on disk to the best corresponding SpotifyTrackPreview."""
    if not tracks:
        return None

    leading_num, title_part = _strip_leading_track_number(filename)
    norm_part = _normalize_match_text(title_part)
    if norm_part:
        exact_matches = [
            track
            for track in tracks
            if _normalize_match_text(track.title) == norm_part
        ]
        if len(exact_matches) == 1:
            return exact_matches[0]
        if len(exact_matches) > 1 and leading_num is not None:
            for track in exact_matches:
                if track.track_number == leading_num:
                    return track
            return exact_matches[0]

        ordered_by_title_len = sorted(
            tracks,
            key=lambda track: len(_normalize_match_text(track.title)),
            reverse=True,
        )
        for track in ordered_by_title_len:
            norm_title = _normalize_match_text(track.title)
            if norm_title and (norm_title in norm_part or norm_part in norm_title):
                return track

    if leading_num is not None:
        num_matches = [track for track in tracks if track.track_number == leading_num]
        if len(num_matches) == 1:
            return num_matches[0]

    return None


def _ensure_unique_track_numbers(tracks: list[SpotifyTrackPreview]) -> None:
    """Normalize track numbers to 1..N sequentially when multi-disc duplicates exist."""
    if not tracks:
        return
    raw_nums = [int(track.track_number or 0) for track in tracks]
    if len(set(raw_nums)) < len(raw_nums) or any(num <= 0 for num in raw_nums):
        for idx, track in enumerate(tracks, start=1):
            track.track_number = idx


def normalize_track_filenames(
    album_dir: str,
    tracks: Optional[list[SpotifyTrackPreview]] = None,
) -> list[str]:
    """Zero-pad numeric track prefixes so LibraryScanner sorts tracks in order.

    When tracks are provided (including multi-disc albums where disc 2 restarts at 1),
    files matched by title are renumbered using their unique sequential track_number.
    Returns sorted absolute paths to all supported audio files in album_dir.
    """
    if not os.path.isdir(album_dir):
        return []

    audio_entries = sorted(
        entry
        for entry in os.listdir(album_dir)
        if entry.lower().endswith(LibraryScanner.SUPPORTED_AUDIO_EXTENSIONS)
        and os.path.isfile(os.path.join(album_dir, entry))
    )
    if not audio_entries:
        return []

    known_tracks = list(tracks or [])
    parsed_numbers: list[tuple[str, Optional[int], str]] = []
    max_track_num = max(len(audio_entries), max((t.track_number for t in known_tracks), default=0))
    for entry in audio_entries:
        stem, ext = os.path.splitext(entry)
        leading_num, remainder_stem = _strip_leading_track_number(entry)
        clean_remainder = f"{remainder_stem or stem}{ext}" if (remainder_stem or stem) else ""
        matched_track = _match_file_to_track(entry, known_tracks) if known_tracks else None
        if matched_track is not None and matched_track.track_number > 0:
            track_num: Optional[int] = matched_track.track_number
            max_track_num = max(max_track_num, track_num)
            parsed_numbers.append((entry, track_num, clean_remainder or entry))
        elif leading_num is not None:
            max_track_num = max(max_track_num, leading_num)
            parsed_numbers.append(
                (entry, leading_num, f"{remainder_stem}{ext}" if remainder_stem else "")
            )
        else:
            parsed_numbers.append((entry, None, entry))

    pad_width = max(2, len(str(max_track_num)))
    final_paths: list[str] = []

    for original_name, track_num, remainder in parsed_numbers:
        src_path = os.path.join(album_dir, original_name)
        if track_num is None or not remainder:
            final_paths.append(src_path)
            continue

        target_name = f"{track_num:0{pad_width}d} - {remainder}"
        if target_name == original_name:
            if src_path not in final_paths:
                final_paths.append(src_path)
            continue

        dest_path = os.path.join(album_dir, target_name)
        os.replace(src_path, dest_path)
        if dest_path not in final_paths:
            final_paths.append(dest_path)

    final_paths.sort()
    return final_paths


def normalize_cover_image(
    image_bytes: bytes,
    output_path: Optional[str] = None,
    min_size: int = MIN_COVER_SIZE,
    target_size: int = DEFAULT_COVER_SIZE,
) -> bytes:
    """Convert raw cover bytes into a square >=500x500 RGB JPEG image."""
    if not image_bytes:
        raise SpotifyImportError("Cover-Bilddaten sind leer.")

    try:
        with Image.open(io.BytesIO(image_bytes)) as src_img:
            if src_img.mode in ("RGBA", "LA") or (
                src_img.mode == "P" and "transparency" in src_img.info
            ):
                rgba = src_img.convert("RGBA")
                background = Image.new("RGB", rgba.size, (18, 21, 28))
                background.paste(rgba, mask=rgba.split()[3])
                rgb_img = background
            else:
                rgb_img = src_img.convert("RGB")

            width, height = rgb_img.size
            side = min(width, height)
            if width != height:
                left = (width - side) // 2
                top = (height - side) // 2
                rgb_img = rgb_img.crop((left, top, left + side, top + side))

            desired_min = max(1, int(min_size))
            desired_target = max(desired_min, int(target_size))
            if side < desired_min or side > 1200:
                rgb_img = rgb_img.resize(
                    (desired_target, desired_target),
                    Image.Resampling.LANCZOS,
                )

            buffer = io.BytesIO()
            rgb_img.save(buffer, format="JPEG", quality=92, optimize=True)
            jpeg_bytes = buffer.getvalue()
    except Exception as exc:
        raise SpotifyImportError(f"Cover-Bild konnte nicht verarbeitet werden: {exc}") from exc

    if output_path:
        os.makedirs(os.path.dirname(os.path.abspath(output_path)), exist_ok=True)
        with open(output_path, "wb") as handle:
            handle.write(jpeg_bytes)

    return jpeg_bytes


def generate_fallback_cover_image(
    titel: str = "JoniBox",
    interpret: str = "",
    target_size: int = DEFAULT_COVER_SIZE,
) -> bytes:
    """Render a clean square fallback JPEG cover graphic when no artwork is available."""
    size = max(MIN_COVER_SIZE, int(target_size))
    img = Image.new("RGB", (size, size), (27, 32, 43))
    draw = ImageDraw.Draw(img)

    margin = int(size * 0.08)
    draw.rounded_rectangle(
        (margin, margin, size - margin, size - margin),
        radius=int(size * 0.08),
        fill=(35, 42, 56),
        outline=(43, 125, 233),
        width=max(4, size // 100),
    )
    center = size // 2
    outer_r = int(size * 0.24)
    inner_r = int(size * 0.08)
    draw.ellipse(
        (center - outer_r, center - outer_r, center + outer_r, center + outer_r),
        fill=(43, 125, 233),
    )
    draw.ellipse(
        (center - inner_r, center - inner_r, center + inner_r, center + inner_r),
        fill=(27, 32, 43),
    )

    buffer = io.BytesIO()
    img.save(buffer, format="JPEG", quality=90)
    return buffer.getvalue()


def extract_embedded_cover_bytes(album_dir: str) -> Optional[bytes]:
    """Extract embedded cover artwork from downloaded audio tracks using mutagen."""
    if not os.path.isdir(album_dir):
        return None

    audio_files = sorted(
        entry
        for entry in os.listdir(album_dir)
        if entry.lower().endswith(LibraryScanner.SUPPORTED_AUDIO_EXTENSIONS)
        and os.path.isfile(os.path.join(album_dir, entry))
    )
    for filename in audio_files:
        file_path = os.path.join(album_dir, filename)
        try:
            audio = MutagenFile(file_path)
        except Exception:
            continue
        if audio is None:
            continue

        tags = getattr(audio, "tags", None)
        if tags is not None:
            if hasattr(tags, "getall"):
                apics = tags.getall("APIC")
                if apics:
                    data = getattr(apics[0], "data", None)
                    if data:
                        return bytes(data)
            if "covr" in tags and tags["covr"]:
                return bytes(tags["covr"][0])

        pictures = getattr(audio, "pictures", None)
        if pictures:
            data = getattr(pictures[0], "data", None)
            if data:
                return bytes(data)

    return None


def extract_audio_tags(album_dir: str) -> tuple[str, str]:
    """Read album title and artist tags from the first tagged audio file in album_dir."""
    if not os.path.isdir(album_dir):
        return ("", "")

    audio_files = sorted(
        entry
        for entry in os.listdir(album_dir)
        if entry.lower().endswith(LibraryScanner.SUPPORTED_AUDIO_EXTENSIONS)
        and os.path.isfile(os.path.join(album_dir, entry))
    )
    for filename in audio_files:
        try:
            audio = MutagenFile(os.path.join(album_dir, filename), easy=True)
        except Exception:
            continue
        if audio is None or not getattr(audio, "tags", None):
            continue
        tags = audio.tags
        album_vals = tags.get("album") or []
        artist_vals = tags.get("albumartist") or tags.get("artist") or []
        album_name = str(album_vals[0]).strip() if album_vals else ""
        artist_name = str(artist_vals[0]).strip() if artist_vals else ""
        if album_name or artist_name:
            return (album_name, artist_name)
    return ("", "")


def scan_local_album_metadata(
    folder_path: str,
    include_cover_bytes: bool = True,
) -> SpotifyAlbumMetadata:
    """Inspect a local directory of audio files and build a preview metadata object."""
    clean_path = str(folder_path or "").strip()
    if not clean_path or not os.path.isdir(clean_path):
        raise SpotifyImportError(
            "Bitte ein gültiges lokales Album- oder Hörbuch-Verzeichnis auswählen."
        )

    abs_dir = os.path.abspath(clean_path)
    folder_name = os.path.basename(os.path.normpath(abs_dir)) or "album"
    audio_entries = sorted(
        entry
        for entry in os.listdir(abs_dir)
        if entry.lower().endswith(LibraryScanner.SUPPORTED_AUDIO_EXTENSIONS)
        and os.path.isfile(os.path.join(abs_dir, entry))
    )
    if not audio_entries:
        raise SpotifyImportError(
            "Im ausgewählten Verzeichnis wurden keine unterstützten Audio-Dateien gefunden."
        )

    parsed = _read_album_manifest(abs_dir)
    manifest_tag_id = str(parsed.get("tag_id") or "").strip()
    manifest_title = str(parsed.get("titel") or "").strip()
    manifest_artist = str(parsed.get("interpret") or "").strip()
    manifest_audiobook = _parse_bool_flag(parsed.get("audiobook", False))

    tracks: list[SpotifyTrackPreview] = []
    detected_album = ""
    detected_artist = ""

    for idx, entry in enumerate(audio_entries, start=1):
        full_path = os.path.join(abs_dir, entry)
        stem = os.path.splitext(entry)[0]
        match = _LEADING_TRACK_NUMBER_RE.match(stem)
        fallback_num = int(match.group(1)) if match else idx
        fallback_title = match.group(2).strip() if match else stem

        track_title = fallback_title
        track_artist = ""
        track_num = fallback_num
        duration_secs = 0

        try:
            audio = MutagenFile(full_path, easy=True)
        except Exception:
            audio = None

        if audio is not None:
            info = getattr(audio, "info", None)
            if info is not None and getattr(info, "length", None):
                duration_secs = max(0, int(round(float(info.length))))

            tags = getattr(audio, "tags", None)
            if tags:
                title_vals = tags.get("title") or []
                if title_vals and str(title_vals[0]).strip():
                    track_title = str(title_vals[0]).strip()

                artist_vals = tags.get("artist") or tags.get("albumartist") or []
                if artist_vals and str(artist_vals[0]).strip():
                    track_artist = str(artist_vals[0]).strip()

                album_vals = tags.get("album") or []
                if not detected_album and album_vals and str(album_vals[0]).strip():
                    detected_album = str(album_vals[0]).strip()

                album_artist_vals = tags.get("albumartist") or tags.get("artist") or []
                if not detected_artist and album_artist_vals and str(album_artist_vals[0]).strip():
                    detected_artist = str(album_artist_vals[0]).strip()

                num_vals = tags.get("tracknumber") or []
                if num_vals:
                    raw_num = str(num_vals[0]).split("/", 1)[0].strip()
                    if raw_num.isdigit():
                        track_num = int(raw_num)

        tracks.append(
            SpotifyTrackPreview(
                track_number=track_num,
                title=track_title,
                artist=track_artist,
                duration_seconds=duration_secs,
                track_url=full_path,
            )
        )

    final_title = manifest_title or detected_album or folder_name
    final_artist = manifest_artist or detected_artist or "Unbekannter Künstler"

    cover_bytes: Optional[bytes] = None
    if include_cover_bytes:
        raw_cover: Optional[bytes] = None
        for cover_name in LibraryScanner.COVER_FILENAMES:
            cover_candidate = os.path.join(abs_dir, cover_name)
            if os.path.isfile(cover_candidate):
                try:
                    with open(cover_candidate, "rb") as handle:
                        raw_cover = handle.read()
                    break
                except OSError:
                    raw_cover = None
        if raw_cover is None:
            raw_cover = extract_embedded_cover_bytes(abs_dir)
        if raw_cover:
            try:
                cover_bytes = normalize_cover_image(raw_cover)
            except SpotifyImportError:
                cover_bytes = raw_cover

    return SpotifyAlbumMetadata(
        source_url=abs_dir,
        canonical_url=abs_dir,
        spotify_id=folder_name,
        source_type="local",
        title=final_title,
        artist=final_artist,
        track_count=len(tracks),
        cover_url=None,
        tracks=tracks,
        cover_image_bytes=cover_bytes,
        audiobook=manifest_audiobook,
        tag_id=manifest_tag_id,
    )


class SpotDLProgressParser:
    """Parses real-time spotdl CLI stdout lines into normalized German progress updates."""

    def __init__(
        self,
        expected_tracks: int = 0,
        tracks: Optional[list[SpotifyTrackPreview]] = None,
    ) -> None:
        self.total_tracks: int = max(0, int(expected_tracks))
        self.completed_tracks: int = 0
        self.current_track_index: int = 0
        self.current_track_title: str = ""
        self._song_progress: dict[str, float] = {}
        self._seen_order: list[str] = []
        self._last_progress: float = 0.0
        self._tracks: list[SpotifyTrackPreview] = list(tracks or [])
        self._last_error_song: Optional[str] = None
        self._pending_url_error_track: Optional[int] = None
        self.track_errors: dict[int, str] = {}
        self.succeeded_tracks: set[int] = set()

    def _match_track_number(self, song_name_or_url: str) -> Optional[int]:
        """Match a spotdl song label or Spotify track URL to a known track_number."""
        raw = str(song_name_or_url or "").strip()
        if not raw:
            return None

        if self._tracks:
            lowered = raw.lower()
            for track in self._tracks:
                if track.track_url and (
                    track.track_url.lower() == lowered
                    or track.track_url.rsplit("/", 1)[-1].lower() in lowered
                ):
                    return track.track_number

            for track in self._tracks:
                combined = f"{track.artist} - {track.title}".strip(" -").lower()
                if combined and combined == lowered:
                    return track.track_number
                if track.title and track.title.strip().lower() == lowered:
                    return track.track_number

            candidate_title = raw.split(" - ", 1)[1].strip() if " - " in raw else raw
            norm_candidate = _normalize_match_text(candidate_title)
            if norm_candidate:
                for track in self._tracks:
                    if _normalize_match_text(track.title) == norm_candidate:
                        return track.track_number
                ordered_tracks = sorted(
                    self._tracks,
                    key=lambda track: len(_normalize_match_text(track.title)),
                    reverse=True,
                )
                for track in ordered_tracks:
                    norm_title = _normalize_match_text(track.title)
                    if norm_title and (
                        norm_title in norm_candidate or norm_candidate in norm_title
                    ):
                        return track.track_number
            return None

        return self.current_track_index if self.current_track_index > 0 else None

    def _register_song(self, song_name: str, fraction: float) -> int:
        clean_name = song_name.strip()
        if clean_name not in self._song_progress:
            self._seen_order.append(clean_name)
            self._song_progress[clean_name] = 0.0
        self._song_progress[clean_name] = max(self._song_progress[clean_name], fraction)
        self.current_track_title = clean_name
        self.current_track_index = self._seen_order.index(clean_name) + 1
        return self.current_track_index

    def _compute_overall_progress(self) -> float:
        denom = max(self.total_tracks, len(self._song_progress), 1)
        summed = sum(self._song_progress.values()) / denom
        completed_ratio = self.completed_tracks / denom
        overall = max(self._last_progress, min(1.0, max(summed, completed_ratio)))
        self._last_progress = overall
        return overall

    def parse_line(self, line: str) -> Optional[ImportProgressUpdate]:
        """Parse one stdout line from spotdl; returns an update if progress changed."""
        cleaned = _ANSI_ESCAPE_RE.sub("", str(line or "")).strip()
        if not cleaned:
            return None

        found_match = _FOUND_SONGS_RE.match(cleaned)
        if found_match:
            count = int(found_match.group(1))
            self.total_tracks = max(self.total_tracks, count)
            return ImportProgressUpdate(
                stage="downloading",
                progress=self._last_progress,
                message=f"{count} Titel auf Spotify gefunden. Starte Download …",
                current_track=self.current_track_index,
                total_tracks=self.total_tracks,
                track_title=found_match.group(2).strip(),
            )

        url_err_match = _URL_ERROR_LINE_RE.match(cleaned)
        if url_err_match:
            track_url = url_err_match.group(1).strip()
            err_detail = url_err_match.group(2).strip()
            matched_num = self._match_track_number(track_url)
            self._pending_url_error_track = matched_num
            if matched_num is not None:
                self.track_errors[matched_num] = err_detail
            return ImportProgressUpdate(
                stage="downloading",
                progress=self._last_progress,
                message=f"Fehler bei Titel {matched_num or '?'}: {err_detail}",
                current_track=matched_num or self.current_track_index,
                total_tracks=self.total_tracks,
                track_title=track_url,
                track_number=matched_num,
                track_status="error",
                track_error=err_detail,
            )

        complete_match = _COMPLETE_FRACTION_RE.match(cleaned)
        if complete_match:
            done_count = int(complete_match.group(1))
            total_count = int(complete_match.group(2))
            self.total_tracks = max(self.total_tracks, total_count)
            self.completed_tracks = max(self.completed_tracks, done_count)
            overall = self._compute_overall_progress()
            pct = int(round(overall * 100))
            return ImportProgressUpdate(
                stage="downloading",
                progress=overall,
                message=f"{pct}% ({done_count} von {self.total_tracks} Titeln abgeschlossen)",
                current_track=min(self.total_tracks, max(done_count, self.current_track_index)),
                total_tracks=self.total_tracks,
                track_title=self.current_track_title,
            )

        downloaded_match = _DOWNLOADED_RE.match(cleaned)
        if downloaded_match:
            song_name = downloaded_match.group(1).strip()
            idx = self._register_song(song_name, 1.0)
            matched_num = self._match_track_number(song_name)
            if matched_num is not None:
                self.succeeded_tracks.add(matched_num)
                self.track_errors.pop(matched_num, None)
            self.completed_tracks = max(
                self.completed_tracks,
                sum(1 for val in self._song_progress.values() if val >= 1.0),
            )
            overall = self._compute_overall_progress()
            pct = int(round(overall * 100))
            total = max(self.total_tracks, idx)
            return ImportProgressUpdate(
                stage="downloading",
                progress=overall,
                message=f"{pct}% (Titel {idx} von {total} geladen: {song_name})",
                current_track=idx,
                total_tracks=total,
                track_title=song_name,
                track_number=matched_num,
                track_status="success",
            )

        skipping_match = _SKIPPING_RE.match(cleaned)
        if skipping_match:
            song_name = skipping_match.group(1).strip()
            idx = self._register_song(song_name, 1.0)
            matched_num = self._match_track_number(song_name)
            if matched_num is not None:
                self.succeeded_tracks.add(matched_num)
                self.track_errors.pop(matched_num, None)
            self.completed_tracks = max(
                self.completed_tracks,
                sum(1 for val in self._song_progress.values() if val >= 1.0),
            )
            overall = self._compute_overall_progress()
            pct = int(round(overall * 100))
            total = max(self.total_tracks, idx)
            return ImportProgressUpdate(
                stage="downloading",
                progress=overall,
                message=f"{pct}% (Titel {idx} von {total} bereits vorhanden: {song_name})",
                current_track=idx,
                total_tracks=total,
                track_title=song_name,
                track_number=matched_num,
                track_status="success",
            )

        stage_match = _SONG_STAGE_RE.match(cleaned)
        if stage_match:
            song_name = stage_match.group(1).strip()
            stage_key = stage_match.group(2).strip().lower()
            fraction, stage_label = _STAGE_PROGRESS_MAP.get(stage_key, (0.5, "Verarbeite"))
            idx = self._register_song(song_name, fraction)
            matched_num = self._match_track_number(song_name)
            if fraction >= 1.0:
                self.completed_tracks = max(
                    self.completed_tracks,
                    sum(1 for val in self._song_progress.values() if val >= 1.0),
                )
            overall = self._compute_overall_progress()
            pct = int(round(overall * 100))
            total = max(self.total_tracks, idx)

            if stage_key == "error":
                self._last_error_song = song_name
                err_msg = (
                    self.track_errors.get(matched_num, "Download fehlgeschlagen")
                    if matched_num is not None
                    else "Download fehlgeschlagen"
                )
                if matched_num is not None:
                    self.track_errors.setdefault(matched_num, err_msg)
                track_status = "error"
                track_error: Optional[str] = err_msg
            elif stage_key in ("done", "skipped"):
                self._last_error_song = None
                if matched_num is not None:
                    self.succeeded_tracks.add(matched_num)
                track_status = "success"
                track_error = None
            else:
                track_status = "active"
                track_error = None

            return ImportProgressUpdate(
                stage="downloading",
                progress=overall,
                message=f"{pct}% ({stage_label} – Titel {idx} von {total}: {song_name})",
                current_track=idx,
                total_tracks=total,
                track_title=song_name,
                track_number=matched_num,
                track_status=track_status,
                track_error=track_error,
            )

        err_detail_match = _ERROR_DETAIL_LINE_RE.match(cleaned)
        if err_detail_match:
            err_type = err_detail_match.group(1).strip()
            err_body = err_detail_match.group(2).strip()
            detail = f"{err_type}: {err_body}".rstrip(": ")
            target_track = (
                self._match_track_number(self._last_error_song)
                if self._last_error_song
                else self._pending_url_error_track
            )
            self._last_error_song = None
            if target_track is not None:
                self.track_errors[target_track] = detail
                return ImportProgressUpdate(
                    stage="downloading",
                    progress=self._last_progress,
                    message=f"Fehler bei Titel {target_track}: {detail}",
                    current_track=target_track,
                    total_tracks=self.total_tracks,
                    track_title=self.current_track_title,
                    track_number=target_track,
                    track_status="error",
                    track_error=detail,
                )

        if self._pending_url_error_track is not None and (
            "yt-dlp" in cleaned.lower() or "deno" in cleaned.lower()
        ):
            target_track = self._pending_url_error_track
            self._pending_url_error_track = None
            prev = self.track_errors.get(target_track, "")
            combined = f"{prev} {cleaned}".strip() if prev.endswith(":") else cleaned
            self.track_errors[target_track] = combined
            return ImportProgressUpdate(
                stage="downloading",
                progress=self._last_progress,
                message=f"Fehler bei Titel {target_track}: {combined}",
                current_track=target_track,
                total_tracks=self.total_tracks,
                track_title=self.current_track_title,
                track_number=target_track,
                track_status="error",
                track_error=combined,
            )

        pct_match = _PERCENT_RE.search(cleaned)
        if pct_match:
            pct_val = max(0, min(100, int(pct_match.group(1))))
            overall = max(self._last_progress, pct_val / 100.0)
            self._last_progress = overall
            return ImportProgressUpdate(
                stage="downloading",
                progress=overall,
                message=f"{int(round(overall * 100))}% ({cleaned})",
                current_track=self.current_track_index,
                total_tracks=self.total_tracks,
                track_title=self.current_track_title,
            )

        return None


def _map_progress(
    update: ImportProgressUpdate,
    progress_range: tuple[float, float],
) -> ImportProgressUpdate:
    """Scale a 0.0..1.0 parser update into an overall pipeline progress sub-range."""
    start, end = progress_range
    scaled = start + (end - start) * max(0.0, min(1.0, update.progress))
    return ImportProgressUpdate(
        stage=update.stage,
        progress=scaled,
        message=update.message,
        current_track=update.current_track,
        total_tracks=update.total_tracks,
        track_title=update.track_title,
        track_number=update.track_number,
        track_status=update.track_status,
        track_error=update.track_error,
    )


def _extract_unc_host(path: str) -> Optional[str]:
    """Return the server hostname from a Windows UNC path like \\\\jonibox\\Musik."""
    normalized = path.replace("/", "\\")
    if not normalized.startswith("\\\\"):
        return None
    parts = [segment for segment in normalized.lstrip("\\").split("\\") if segment]
    return parts[0] if parts else None


def _is_smb_host_reachable(path: str, timeout: float = 0.35) -> bool:
    """Check quickly whether a local path exists or a UNC host responds on SMB port 445."""
    host = _extract_unc_host(path)
    if host is None:
        return os.path.isdir(path)
    try:
        with socket.create_connection((host, 445), timeout=timeout):
            pass
    except OSError:
        return False
    return os.path.isdir(path)


def _fetch_spotdl_library_metadata(canonical_url: str, source_type: str, spotify_id: str) -> SpotifyAlbumMetadata:
    """Fetch album, playlist, or track metadata directly via spotdl's Spotify client."""
    from spotdl.types.album import Album as SpotDLAlbum
    from spotdl.types.playlist import Playlist as SpotDLPlaylist
    from spotdl.types.song import Song as SpotDLSong
    from spotdl.utils.config import DEFAULT_CONFIG
    from spotdl.utils.spotify import SpotifyClient

    if SpotifyClient._instance is None:
        SpotifyClient.init(
            client_id=DEFAULT_CONFIG["client_id"],
            client_secret=DEFAULT_CONFIG["client_secret"],
            no_cache=True,
        )

    if source_type == "album":
        meta, songs = SpotDLAlbum.get_metadata(canonical_url)
        raw_artist = meta.get("artist")
        if isinstance(raw_artist, dict):
            artist_name = str(raw_artist.get("name") or "").strip()
        else:
            artist_name = str(raw_artist or "").strip()
        if not artist_name and songs:
            artist_name = str(songs[0].album_artist or songs[0].artist or "").strip()

        cover_url = next((song.cover_url for song in songs if song.cover_url), None)
        raw_nums = [int(song.track_number or (idx + 1)) for idx, song in enumerate(songs)]
        use_sequential = len(set(raw_nums)) < len(raw_nums) or any(
            getattr(song, "disc_number", 1) and int(getattr(song, "disc_number", 1)) > 1
            for song in songs
        )
        previews = [
            SpotifyTrackPreview(
                track_number=(idx + 1) if use_sequential else int(song.track_number or (idx + 1)),
                title=str(song.name or f"Titel {idx + 1}"),
                artist=str(song.artist or artist_name),
                duration_seconds=max(0, int(song.duration or 0)),
                track_url=str(song.url or ""),
            )
            for idx, song in enumerate(songs)
        ]
        return SpotifyAlbumMetadata(
            source_url=canonical_url,
            canonical_url=canonical_url,
            spotify_id=spotify_id,
            source_type="album",
            title=str(meta.get("name") or (songs[0].album_name if songs else "")).strip(),
            artist=artist_name,
            track_count=len(previews),
            cover_url=cover_url,
            tracks=previews,
        )

    if source_type == "playlist":
        meta, songs = SpotDLPlaylist.get_metadata(canonical_url)
        author_name = str(meta.get("author_name") or "").strip()
        cover_url = str(meta.get("cover_url") or "").strip() or next(
            (song.cover_url for song in songs if song.cover_url),
            None,
        )
        previews = [
            SpotifyTrackPreview(
                track_number=int(song.list_position or (idx + 1)),
                title=str(song.name or f"Titel {idx + 1}"),
                artist=str(song.artist or author_name),
                duration_seconds=max(0, int(song.duration or 0)),
                track_url=str(song.url or ""),
            )
            for idx, song in enumerate(songs)
        ]
        return SpotifyAlbumMetadata(
            source_url=canonical_url,
            canonical_url=canonical_url,
            spotify_id=spotify_id,
            source_type="playlist",
            title=str(meta.get("name") or "").strip(),
            artist=author_name or "Spotify Playlist",
            track_count=len(previews),
            cover_url=cover_url,
            tracks=previews,
        )

    song = SpotDLSong.from_url(canonical_url)
    preview = SpotifyTrackPreview(
        track_number=1,
        title=str(song.name or "Unbekannter Titel"),
        artist=str(song.artist or ""),
        duration_seconds=max(0, int(song.duration or 0)),
        track_url=str(song.url or canonical_url),
    )
    return SpotifyAlbumMetadata(
        source_url=canonical_url,
        canonical_url=canonical_url,
        spotify_id=spotify_id,
        source_type="track",
        title=str(song.album_name or song.name or "").strip(),
        artist=str(song.album_artist or song.artist or "").strip(),
        track_count=1,
        cover_url=song.cover_url,
        tracks=[preview],
    )


def find_ffmpeg_executable() -> Optional[str]:
    """Locate ffmpeg in PyInstaller bundles, PATH, or standard Windows directories."""
    bundle_dirs: list[str] = []
    meipass = getattr(sys, "_MEIPASS", None)
    if meipass:
        bundle_dirs.append(str(meipass))
    if getattr(sys, "frozen", False):
        bundle_dirs.append(os.path.dirname(os.path.abspath(sys.executable)))

    for bundle_dir in bundle_dirs:
        for binary_name in ("ffmpeg.exe", "ffmpeg"):
            candidate = os.path.join(bundle_dir, binary_name)
            if os.path.isfile(candidate):
                return os.path.realpath(candidate)

    on_path = shutil.which("ffmpeg")
    if on_path:
        return os.path.realpath(on_path)

    if os.name == "nt":
        candidates: list[str] = []
        local_app_data = os.environ.get("LOCALAPPDATA") or os.path.join(
            os.path.expanduser("~"), "AppData", "Local"
        )
        user_home = os.path.expanduser("~")
        program_data = os.environ.get("ProgramData") or r"C:\ProgramData"

        candidates.append(
            os.path.join(local_app_data, "Microsoft", "WinGet", "Links", "ffmpeg.exe")
        )
        winget_pkg_pattern = os.path.join(
            local_app_data,
            "Microsoft",
            "WinGet",
            "Packages",
            "Gyan.FFmpeg*",
            "**",
            "bin",
            "ffmpeg.exe",
        )
        candidates.extend(
            sorted(glob.glob(winget_pkg_pattern, recursive=True), reverse=True)
        )
        candidates.append(os.path.join(user_home, ".spotdl", "ffmpeg.exe"))
        candidates.append(os.path.join(program_data, "chocolatey", "bin", "ffmpeg.exe"))

        for candidate in candidates:
            if candidate and os.path.isfile(candidate):
                return os.path.realpath(candidate)

    return None


class SpotifyImporter:
    """Orchestrates Spotify metadata fetching, spotdl downloading, packaging, and upload."""

    def __init__(
        self,
        transport: IBoxTransport,
        metadata_fetcher: Optional[Callable[[str], Any]] = None,
        subprocess_factory: Optional[Callable[..., subprocess.Popen[str]]] = None,
        spotdl_executable: Optional[str] = None,
        ffmpeg_executable: Optional[str] = None,
        http_session: Optional[requests.Session] = None,
        staging_dir: Optional[str] = None,
    ) -> None:
        self.transport: IBoxTransport = transport
        self._metadata_fetcher = metadata_fetcher
        self._subprocess_factory = subprocess_factory or subprocess.Popen
        self._spotdl_executable = spotdl_executable
        self._ffmpeg_executable = ffmpeg_executable
        self._http_session: requests.Session = http_session or requests.Session()
        self._owns_session: bool = http_session is None
        self.staging_dir: str = (
            os.path.abspath(staging_dir) if staging_dir else get_default_staging_dir()
        )

    def close(self) -> None:
        """Close the internal HTTP session if created by this importer."""
        if self._owns_session:
            try:
                self._http_session.close()
            except Exception:
                pass

    def resolve_ffmpeg_executable(self) -> Optional[str]:
        """Resolve the ffmpeg executable path, falling back to Windows WinGet/SpotDL paths."""
        if self._ffmpeg_executable:
            return self._ffmpeg_executable
        return find_ffmpeg_executable()

    def ensure_ffmpeg_available(self) -> Optional[str]:
        """Return an available ffmpeg path or attempt automatic download into ~/.spotdl."""
        ffmpeg_path = self.resolve_ffmpeg_executable()
        if ffmpeg_path:
            return ffmpeg_path

        try:
            from spotdl.utils.config import get_spotdl_path
            from spotdl.utils.ffmpeg import download_ffmpeg

            os.makedirs(get_spotdl_path(), exist_ok=True)
            downloaded = download_ffmpeg()
            if downloaded and os.path.isfile(str(downloaded)):
                return os.path.realpath(str(downloaded))
        except Exception as exc:
            logger.warning("Automatic ffmpeg download fallback failed: %s", exc)

        return self.resolve_ffmpeg_executable()

    def resolve_deno_executable(self) -> Optional[str]:
        """Locate the deno JS runtime on PATH or inside spotdl's local directory."""
        on_path = shutil.which("deno")
        if on_path:
            return os.path.realpath(on_path)

        binary_name = "deno.exe" if os.name == "nt" else "deno"
        local_candidate = os.path.join(os.path.expanduser("~"), ".spotdl", binary_name)
        if os.path.isfile(local_candidate):
            return os.path.realpath(local_candidate)

        try:
            from spotdl.utils.deno import get_deno_path

            found = get_deno_path()
            if found and os.path.isfile(str(found)):
                return os.path.realpath(str(found))
        except Exception:
            pass

        return None

    def ensure_deno_available(self) -> Optional[str]:
        """Return an available deno path or download it into ~/.spotdl when missing."""
        deno_path = self.resolve_deno_executable()
        if deno_path:
            return deno_path

        if self._subprocess_factory is not subprocess.Popen:
            return None

        try:
            from spotdl.utils.config import get_spotdl_path
            from spotdl.utils.deno import download_deno

            os.makedirs(get_spotdl_path(), exist_ok=True)
            downloaded = download_deno()
            if downloaded and os.path.isfile(str(downloaded)):
                return os.path.realpath(str(downloaded))
        except Exception as exc:
            logger.warning("Automatic deno download fallback failed: %s", exc)

        return self.resolve_deno_executable()

    @staticmethod
    def _summarize_spotdl_failure(recent_lines: list[str]) -> str:
        """Pick the most informative error line from recent spotdl stdout output."""
        if not recent_lines:
            return ""
        for line in reversed(recent_lines):
            lowered = line.lower()
            if any(token in lowered for token in ("error", "deno", "ffmpeg", "blocked")):
                return line[:160]
        return recent_lines[-1][:160]

    def resolve_spotdl_command(self) -> list[str]:
        """Resolve the command prefix used to invoke the spotdl CLI."""
        if self._spotdl_executable:
            return [self._spotdl_executable]

        if getattr(sys, "frozen", False):
            return [sys.executable, "--internal-spotdl"]

        venv_dir = os.path.dirname(sys.executable)
        for binary_name in ("spotdl.exe", "spotdl"):
            candidate = os.path.join(venv_dir, binary_name)
            if os.path.isfile(candidate):
                return [candidate]

        which_spotdl = shutil.which("spotdl")
        if which_spotdl:
            return [which_spotdl]

        if not getattr(sys, "frozen", False):
            import importlib.util

            if importlib.util.find_spec("spotdl") is not None:
                return [sys.executable, "-m", "spotdl"]

        raise SpotifyImportError(
            "Das Programm „spotdl“ wurde nicht gefunden. Bitte mit „pip install spotdl“ installieren."
        )

    def build_spotdl_command(
        self,
        canonical_url: str,
        output_dir: str,
        source_type: str = "album",
        track_urls: Optional[list[str]] = None,
        audio_providers: Optional[list[str]] = None,
        threads: Optional[int] = None,
    ) -> list[str]:
        """Build the spotdl CLI download argument list for a target output directory."""
        cmd = self.resolve_spotdl_command()
        output_template = os.path.join(output_dir, "{track-number} - {title}.{output-ext}")
        queries = [str(url).strip() for url in (track_urls or []) if str(url).strip()] or [
            canonical_url
        ]
        cmd.extend(
            [
                "download",
                *queries,
                "--output",
                output_template,
                "--format",
                "mp3",
                "--simple-tui",
                "--print-errors",
            ]
        )
        ffmpeg_path = self.resolve_ffmpeg_executable()
        if ffmpeg_path and (self._ffmpeg_executable or shutil.which("ffmpeg") is None):
            cmd.extend(["--ffmpeg", ffmpeg_path])
        if source_type == "playlist" and not track_urls:
            cmd.append("--playlist-numbering")
        providers = [str(p).strip() for p in (audio_providers or []) if str(p).strip()]
        if providers:
            cmd.extend(["--audio", *providers])
        if threads is not None and int(threads) > 0:
            cmd.extend(["--threads", str(int(threads))])
        return cmd

    def _download_cover_bytes(self, cover_url: str) -> Optional[bytes]:
        """Download raw cover artwork bytes from cover_url."""
        if not cover_url:
            return None
        try:
            response = self._http_session.get(cover_url, timeout=8.0)
            if response.ok and response.content:
                return bytes(response.content)
        except requests.RequestException as exc:
            logger.warning("Failed to download cover image from %s: %s", cover_url, exc)
        return None

    def _fetch_oembed_fallback(
        self,
        canonical_url: str,
        source_type: str,
        spotify_id: str,
    ) -> SpotifyAlbumMetadata:
        """Fetch basic title and cover thumbnail via Spotify's public oEmbed endpoint."""
        try:
            response = self._http_session.get(
                "https://open.spotify.com/oembed",
                params={"url": canonical_url},
                timeout=8.0,
            )
            if not response.ok:
                raise SpotifyImportError(f"HTTP {response.status_code}")
            payload = response.json()
        except Exception as exc:
            raise SpotifyImportError(
                f"Spotify-Metadaten konnten nicht abgerufen werden: {exc}"
            ) from exc

        title = str(payload.get("title") or "").strip()
        if not title:
            raise SpotifyImportError("Keine Album-Metadaten für diesen Spotify-Link gefunden.")

        return SpotifyAlbumMetadata(
            source_url=canonical_url,
            canonical_url=canonical_url,
            spotify_id=spotify_id,
            source_type=source_type,
            title=title,
            artist="",
            track_count=0,
            cover_url=str(payload.get("thumbnail_url") or "").strip() or None,
            tracks=[],
        )

    def fetch_metadata(
        self,
        spotify_url: str,
        include_cover_bytes: bool = True,
    ) -> SpotifyAlbumMetadata:
        """Load Spotify album/playlist metadata and optional cover art bytes."""
        source_type, spotify_id, canonical_url = parse_spotify_url(spotify_url)

        metadata: Optional[SpotifyAlbumMetadata] = None
        if self._metadata_fetcher is not None:
            raw = self._metadata_fetcher(canonical_url)
            if isinstance(raw, SpotifyAlbumMetadata):
                metadata = raw
            elif isinstance(raw, dict):
                merged = {
                    "source_url": spotify_url.strip(),
                    "canonical_url": canonical_url,
                    "spotify_id": spotify_id,
                    "source_type": source_type,
                    **raw,
                }
                metadata = SpotifyAlbumMetadata.from_dict(merged)
            else:
                raise SpotifyImportError("Ungültige Antwort vom Metadaten-Dienst.")
        else:
            try:
                metadata = _fetch_spotdl_library_metadata(canonical_url, source_type, spotify_id)
            except Exception as exc:
                logger.warning("Primary spotdl metadata lookup failed (%s); trying oEmbed fallback.", exc)
                metadata = self._fetch_oembed_fallback(canonical_url, source_type, spotify_id)

        if include_cover_bytes and metadata.cover_image_bytes is None and metadata.cover_url:
            raw_bytes = self._download_cover_bytes(metadata.cover_url)
            if raw_bytes:
                try:
                    metadata.cover_image_bytes = normalize_cover_image(raw_bytes)
                except SpotifyImportError:
                    metadata.cover_image_bytes = raw_bytes

        _ensure_unique_track_numbers(metadata.tracks)
        return metadata

    def adopt_last_scanned_tag(self) -> str:
        """Query the JoniBox REST API for the most recently scanned unassigned NFC tag."""
        try:
            tag = self.transport.get_last_unknown_tag()
        except TransportError as exc:
            raise SpotifyImportError(f"Verbindung zur JoniBox fehlgeschlagen: {exc}") from exc

        if not tag:
            try:
                status_payload = self.transport.get_status()
                raw_tag = status_payload.get("last_unknown_tag")
                tag = str(raw_tag).strip() if raw_tag else None
            except TransportError:
                tag = None

        if not tag:
            raise SpotifyImportError(
                "Keine neue unbekannte Kachel auf der JoniBox gefunden. "
                "Bitte zuerst eine unbespielte Kachel auf die Box legen."
            )
        return str(tag).strip()

    @staticmethod
    def _remove_excluded_audio_files(
        output_dir: str,
        excluded_track_numbers: set[int],
        tracks: Optional[list[SpotifyTrackPreview]] = None,
    ) -> None:
        """Delete any downloaded audio files matching excluded track numbers."""
        if not excluded_track_numbers or not os.path.isdir(output_dir):
            return
        known_tracks = list(tracks or [])
        for entry in list(os.listdir(output_dir)):
            if not entry.lower().endswith(LibraryScanner.SUPPORTED_AUDIO_EXTENSIONS):
                continue
            full_path = os.path.join(output_dir, entry)
            if not os.path.isfile(full_path):
                continue
            matched_track = (
                _match_file_to_track(entry, known_tracks) if known_tracks else None
            )
            if matched_track is not None:
                is_excluded = matched_track.track_number in excluded_track_numbers
            else:
                leading_num, _ = _strip_leading_track_number(entry)
                is_excluded = (
                    leading_num is not None and leading_num in excluded_track_numbers
                )
            if is_excluded:
                try:
                    os.remove(full_path)
                except OSError as exc:
                    logger.warning("Failed to remove excluded track %s: %s", full_path, exc)

    @staticmethod
    def _matched_track_numbers_in_files(
        audio_files: list[str],
        tracks: list[SpotifyTrackPreview],
    ) -> set[int]:
        """Return track numbers matched to the supplied audio file paths."""
        matched_numbers: set[int] = set()
        if not tracks:
            return matched_numbers
        for path in audio_files:
            matched = _match_file_to_track(os.path.basename(path), tracks)
            if matched is not None:
                matched_numbers.add(matched.track_number)
        return matched_numbers

    @classmethod
    def _find_missing_tracks(
        cls,
        audio_files: list[str],
        selected_tracks: list[SpotifyTrackPreview],
    ) -> list[SpotifyTrackPreview]:
        """Return selected tracks that do not yet exist in audio_files."""
        if not selected_tracks:
            return []
        present_numbers = cls._matched_track_numbers_in_files(audio_files, selected_tracks)
        return [
            track
            for track in selected_tracks
            if track.track_number not in present_numbers
        ]

    @classmethod
    def _emit_post_download_track_results(
        cls,
        audio_files: list[str],
        tracks: list[SpotifyTrackPreview],
        excluded_track_numbers: set[int],
        succeeded_tracks: set[int],
        track_errors: dict[int, str],
        on_progress: Optional[Callable[[ImportProgressUpdate], None]],
        progress_end: float,
    ) -> None:
        """Verify downloaded files against expected tracks and emit final per-track statuses."""
        if on_progress is None or not tracks:
            return

        selected_tracks = [
            track for track in tracks if track.track_number not in excluded_track_numbers
        ]
        present_numbers = cls._matched_track_numbers_in_files(audio_files, selected_tracks)

        total_tracks = len(tracks)
        for track in selected_tracks:
            if track.track_number in present_numbers:
                if track.track_number not in succeeded_tracks:
                    on_progress(
                        ImportProgressUpdate(
                            stage="downloading",
                            progress=progress_end,
                            message=f"✓ Geladen: {track.title}",
                            current_track=track.track_number,
                            total_tracks=total_tracks,
                            track_title=track.title,
                            track_number=track.track_number,
                            track_status="success",
                        )
                    )
            else:
                err_reason = (
                    track_errors.get(track.track_number)
                    or "Titel konnte nicht heruntergeladen werden"
                )
                on_progress(
                    ImportProgressUpdate(
                        stage="downloading",
                        progress=progress_end,
                        message=f"✖ Fehler bei Titel {track.track_number}: {err_reason}",
                        current_track=track.track_number,
                        total_tracks=total_tracks,
                        track_title=track.title,
                        track_number=track.track_number,
                        track_status="error",
                        track_error=err_reason,
                    )
                )

    def _run_spotdl_once(
        self,
        canonical_url: str,
        output_dir: str,
        source_type: str,
        expected_tracks: int,
        known_tracks: list[SpotifyTrackPreview],
        env: dict[str, str],
        track_urls: Optional[list[str]] = None,
        audio_providers: Optional[list[str]] = None,
        threads: Optional[int] = None,
        on_progress: Optional[Callable[[ImportProgressUpdate], None]] = None,
        cancel_event: Optional[threading.Event] = None,
        progress_range: tuple[float, float] = (0.0, 1.0),
    ) -> tuple[int, SpotDLProgressParser, list[str]]:
        """Execute a single spotdl subprocess invocation and stream parsed progress."""
        cmd = self.build_spotdl_command(
            canonical_url,
            output_dir,
            source_type=source_type,
            track_urls=track_urls,
            audio_providers=audio_providers,
            threads=threads,
        )
        creationflags = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0
        try:
            proc = self._subprocess_factory(
                cmd,
                stdout=subprocess.PIPE,
                stderr=subprocess.STDOUT,
                text=True,
                encoding="utf-8",
                errors="replace",
                bufsize=1,
                env=env,
                creationflags=creationflags,
            )
        except OSError as exc:
            raise SpotifyImportError(f"spotdl konnte nicht gestartet werden: {exc}") from exc

        parser_expected = len(track_urls) if track_urls is not None else expected_tracks
        parser = SpotDLProgressParser(
            expected_tracks=parser_expected,
            tracks=known_tracks,
        )
        recent_lines: list[str] = []
        line_queue: queue.SimpleQueue[Optional[str]] = queue.SimpleQueue()

        def _read_stdout() -> None:
            try:
                if proc.stdout is None:
                    return
                for raw_line in proc.stdout:
                    line_queue.put(raw_line.rstrip("\r\n"))
            finally:
                line_queue.put(None)

        def _handle_line(line: str) -> None:
            if line.strip():
                recent_lines.append(line.strip())
                if len(recent_lines) > 25:
                    recent_lines.pop(0)
            update = parser.parse_line(line)
            if update is not None and on_progress is not None:
                on_progress(_map_progress(update, progress_range))

        with ThreadPoolExecutor(max_workers=1) as reader_pool:
            reader_future = reader_pool.submit(_read_stdout)
            eof_seen = False
            cancelled = False
            while not (eof_seen and proc.poll() is not None):
                if cancel_event is not None and cancel_event.is_set():
                    cancelled = True
                    proc.terminate()
                    try:
                        proc.wait(timeout=3.0)
                    except subprocess.TimeoutExpired:
                        proc.kill()
                    break

                try:
                    item = line_queue.get(timeout=0.05)
                except queue.Empty:
                    continue

                if item is None:
                    eof_seen = True
                else:
                    _handle_line(item)

                while not line_queue.empty():
                    try:
                        queued = line_queue.get_nowait()
                    except queue.Empty:
                        break
                    if queued is None:
                        eof_seen = True
                    else:
                        _handle_line(queued)

            reader_future.result(timeout=5.0)

        if cancelled or (cancel_event is not None and cancel_event.is_set()):
            raise SpotifyImportError("Download wurde vom Benutzer abgebrochen.")

        return_code = proc.wait()
        return return_code, parser, recent_lines

    def download_with_spotdl(
        self,
        spotify_url: str,
        output_dir: str,
        source_type: Optional[str] = None,
        expected_tracks: int = 0,
        on_progress: Optional[Callable[[ImportProgressUpdate], None]] = None,
        cancel_event: Optional[threading.Event] = None,
        progress_range: tuple[float, float] = (0.0, 1.0),
        tracks: Optional[list[SpotifyTrackPreview]] = None,
        excluded_track_numbers: Optional[set[int]] = None,
        max_track_retries: int = 2,
        retry_delay_seconds: Optional[float] = None,
    ) -> list[str]:
        """Run spotdl as an async subprocess, retrying rate-limited/failed tracks automatically."""
        parsed_type, _spotify_id, canonical_url = parse_spotify_url(spotify_url)
        resolved_type = source_type or parsed_type
        excluded_set = {int(num) for num in (excluded_track_numbers or set())}
        known_tracks = list(tracks or [])
        _ensure_unique_track_numbers(known_tracks)

        selected_tracks: list[SpotifyTrackPreview] = []
        selected_urls: Optional[list[str]] = None
        if known_tracks:
            selected_tracks = [
                track for track in known_tracks if track.track_number not in excluded_set
            ]
            if not selected_tracks:
                raise SpotifyImportError(
                    "Bitte mindestens einen Titel für den Download auswählen."
                )
            if excluded_set and resolved_type == "album" and all(
                str(track.track_url or "").strip() for track in selected_tracks
            ):
                selected_urls = [track.track_url.strip() for track in selected_tracks]

        os.makedirs(output_dir, exist_ok=True)
        self._remove_excluded_audio_files(
            output_dir,
            excluded_set,
            tracks=known_tracks,
        )

        ffmpeg_path = self.ensure_ffmpeg_available()
        deno_path = self.ensure_deno_available()
        env = os.environ.copy()
        env["PYTHONIOENCODING"] = "utf-8"
        env["PYTHONUNBUFFERED"] = "1"
        tool_dirs: list[str] = []
        for tool_path in (ffmpeg_path, deno_path):
            if not tool_path:
                continue
            for candidate_dir in (
                os.path.dirname(tool_path),
                os.path.dirname(os.path.realpath(tool_path)),
            ):
                if candidate_dir and os.path.isdir(candidate_dir) and candidate_dir not in tool_dirs:
                    tool_dirs.append(candidate_dir)
        if tool_dirs:
            existing_path = env.get("PATH", "")
            env["PATH"] = os.pathsep.join([*tool_dirs, existing_path]) if existing_path else os.pathsep.join(tool_dirs)

        return_code, parser, recent_lines = self._run_spotdl_once(
            canonical_url=canonical_url,
            output_dir=output_dir,
            source_type=resolved_type,
            expected_tracks=expected_tracks,
            known_tracks=known_tracks,
            env=env,
            track_urls=selected_urls,
            on_progress=on_progress,
            cancel_event=cancel_event,
            progress_range=progress_range,
        )
        self._remove_excluded_audio_files(
            output_dir,
            excluded_set,
            tracks=known_tracks,
        )
        audio_files = normalize_track_filenames(output_dir, tracks=known_tracks)

        merged_succeeded = set(parser.succeeded_tracks)
        merged_errors = dict(parser.track_errors)
        last_return_code = return_code
        last_recent_lines = list(recent_lines)

        retries = max(0, int(max_track_retries))
        retry_range = (
            max(progress_range[0], progress_range[1] - 0.06),
            progress_range[1],
        )
        for attempt in range(1, retries + 1):
            missing_tracks = self._find_missing_tracks(audio_files, selected_tracks)
            retry_tracks = [
                track for track in missing_tracks if str(track.track_url or "").strip()
            ]
            if not retry_tracks:
                break

            if retry_delay_seconds is not None:
                delay = max(0.0, float(retry_delay_seconds))
            elif self._subprocess_factory is subprocess.Popen:
                delay = 2.0 * attempt
            else:
                delay = 0.0

            if delay > 0:
                if cancel_event is not None:
                    if cancel_event.wait(delay):
                        raise SpotifyImportError("Download wurde vom Benutzer abgebrochen.")
                else:
                    time.sleep(delay)

            if on_progress is not None:
                total_known = len(known_tracks) or len(retry_tracks)
                for track in retry_tracks:
                    on_progress(
                        ImportProgressUpdate(
                            stage="downloading",
                            progress=retry_range[0],
                            message=(
                                f"Wiederholungsversuch {attempt}/{retries} "
                                f"für Titel {track.track_number}: {track.title}"
                            ),
                            current_track=track.track_number,
                            total_tracks=total_known,
                            track_title=track.title,
                            track_number=track.track_number,
                            track_status="active",
                        )
                    )

            retry_urls = [track.track_url.strip() for track in retry_tracks]
            retry_rc, retry_parser, retry_lines = self._run_spotdl_once(
                canonical_url=canonical_url,
                output_dir=output_dir,
                source_type="album",
                expected_tracks=len(retry_urls),
                known_tracks=known_tracks,
                env=env,
                track_urls=retry_urls,
                audio_providers=["youtube-music", "youtube"],
                threads=1,
                on_progress=on_progress,
                cancel_event=cancel_event,
                progress_range=retry_range,
            )
            last_return_code = retry_rc
            if retry_lines:
                last_recent_lines = retry_lines
            merged_errors.update(retry_parser.track_errors)
            for track_num in retry_parser.succeeded_tracks:
                merged_succeeded.add(track_num)
                merged_errors.pop(track_num, None)

            self._remove_excluded_audio_files(
                output_dir,
                excluded_set,
                tracks=known_tracks,
            )
            audio_files = normalize_track_filenames(output_dir, tracks=known_tracks)

        self._emit_post_download_track_results(
            audio_files=audio_files,
            tracks=known_tracks,
            excluded_track_numbers=excluded_set,
            succeeded_tracks=merged_succeeded,
            track_errors=merged_errors,
            on_progress=on_progress,
            progress_end=progress_range[1],
        )

        if last_return_code != 0 and not audio_files:
            tail = (
                " | ".join(last_recent_lines[-3:])
                if last_recent_lines
                else f"Exit-Code {last_return_code}"
            )
            if "ffmpeg" in tail.lower():
                raise SpotifyImportError(
                    "FFmpeg wurde nicht gefunden oder meldet einen Fehler. "
                    "Bitte FFmpeg installieren (siehe INSTALL.md)."
                )
            raise SpotifyImportError(f"spotdl-Download fehlgeschlagen: {tail}")

        if not audio_files:
            detail = self._summarize_spotdl_failure(last_recent_lines)
            if detail:
                raise SpotifyImportError(
                    f"Es wurden keine unterstützten Audio-Dateien heruntergeladen ({detail})."
                )
            raise SpotifyImportError(
                "Es wurden keine unterstützten Audio-Dateien heruntergeladen."
            )

        return audio_files

    def assemble_package(
        self,
        album_dir: str,
        tag_id: str,
        titel: str = "",
        interpret: str = "",
        cover_bytes: Optional[bytes] = None,
        audiobook: bool = False,
        allow_empty_tag: bool = True,
        tracks: Optional[list[SpotifyTrackPreview]] = None,
    ) -> tuple[str, str, list[str], str]:
        """Finalize track ordering, cover.jpg (>=500x500), and album.json in album_dir."""
        clean_tag = normalize_tag_id(tag_id)
        if not clean_tag and not allow_empty_tag:
            raise SpotifyImportError("Bitte eine gültige NFC-Kachel-ID angeben.")
        if not os.path.isdir(album_dir):
            raise SpotifyImportError(f"Album-Verzeichnis nicht gefunden: {album_dir}")

        track_paths = normalize_track_filenames(album_dir, tracks=tracks)
        if not track_paths:
            raise SpotifyImportError("Im heruntergeladenen Ordner wurden keine Audio-Tracks gefunden.")

        tag_album, tag_artist = extract_audio_tags(album_dir)
        fallback_name = f"album_{clean_tag}" if clean_tag else "album"
        folder_fallback = os.path.basename(os.path.normpath(album_dir)) or fallback_name
        final_titel = str(titel or tag_album or folder_fallback).strip() or folder_fallback
        final_interpret = str(interpret or tag_artist or "Unbekannter Künstler").strip() or "Unbekannter Künstler"

        raw_cover = cover_bytes
        if raw_cover is None:
            existing_cover = next(
                (
                    os.path.join(album_dir, name)
                    for name in LibraryScanner.COVER_FILENAMES
                    if os.path.isfile(os.path.join(album_dir, name))
                ),
                None,
            )
            if existing_cover:
                with open(existing_cover, "rb") as handle:
                    raw_cover = handle.read()
            else:
                raw_cover = extract_embedded_cover_bytes(album_dir)

        cover_path = os.path.join(album_dir, "cover.jpg")
        if raw_cover:
            try:
                normalize_cover_image(raw_cover, output_path=cover_path)
            except SpotifyImportError:
                fallback_bytes = generate_fallback_cover_image(final_titel, final_interpret)
                normalize_cover_image(fallback_bytes, output_path=cover_path)
        else:
            fallback_bytes = generate_fallback_cover_image(final_titel, final_interpret)
            normalize_cover_image(fallback_bytes, output_path=cover_path)

        manifest_path = os.path.join(album_dir, "album.json")
        existing_manifest = _read_album_manifest(album_dir)
        tracks_manifest = self._build_tracks_manifest(
            track_paths=track_paths,
            tracks=tracks,
            existing_manifest=existing_manifest,
        )
        manifest_payload: dict[str, Any] = {
            "tag_id": clean_tag,
            "titel": final_titel,
            "interpret": final_interpret,
            "audiobook": bool(audiobook),
            "tracks": tracks_manifest,
        }
        if bool(audiobook):
            if "saved_track_index" in existing_manifest:
                manifest_payload["saved_track_index"] = existing_manifest["saved_track_index"]
            if "saved_time_pos" in existing_manifest:
                manifest_payload["saved_time_pos"] = existing_manifest["saved_time_pos"]
        with open(manifest_path, "w", encoding="utf-8") as handle:
            json.dump(manifest_payload, handle, indent=2, ensure_ascii=False)
            handle.write("\n")

        return (final_titel, final_interpret, track_paths, cover_path)

    @staticmethod
    def _build_tracks_manifest(
        track_paths: list[str],
        tracks: Optional[list[SpotifyTrackPreview]],
        existing_manifest: Optional[dict[str, Any]] = None,
    ) -> list[dict[str, Any]]:
        """Build rich album.json track entries matching normalized filenames on disk."""
        existing_by_file: dict[str, dict[str, Any]] = {}
        raw_existing = (existing_manifest or {}).get("tracks")
        if isinstance(raw_existing, list):
            for entry in raw_existing:
                if not isinstance(entry, dict):
                    continue
                fname = os.path.basename(str(entry.get("file") or "").strip())
                if fname:
                    existing_by_file[fname] = entry

        known_tracks = list(tracks or [])
        entries: list[dict[str, Any]] = []
        for path in track_paths:
            basename = os.path.basename(path)
            matched = _match_file_to_track(basename, known_tracks) if known_tracks else None
            existing = existing_by_file.get(basename)

            clean_title = ""
            duration_val = 0
            if matched is not None:
                clean_title = str(matched.title or "").strip()
                duration_val = max(0, int(round(float(matched.duration_seconds or 0))))
            elif existing is not None:
                clean_title = str(existing.get("title") or "").strip()
                try:
                    duration_val = max(0, int(round(float(existing.get("duration") or 0))))
                except (TypeError, ValueError):
                    duration_val = 0

            if not clean_title:
                clean_title = derive_track_title_from_filename(basename)

            entries.append(
                {
                    "file": basename,
                    "title": clean_title,
                    "duration": duration_val,
                }
            )
        return entries

    def assemble_radio_package(
        self,
        album_dir: str,
        tag_id: str,
        titel: str = "",
        interpret: str = "",
        stream_url: str = "",
        stations: Optional[list[dict[str, Any]]] = None,
        cover_bytes: Optional[bytes] = None,
        cover_url: Optional[str] = None,
        allow_empty_tag: bool = True,
    ) -> tuple[str, str, list[RadioStation], str]:
        """Assemble a valid audio-less web radio package (album.json + cover.jpg)."""
        clean_tag = normalize_tag_id(tag_id)
        if not clean_tag and not allow_empty_tag:
            raise SpotifyImportError("Bitte eine gültige NFC-Kachel-ID angeben.")

        os.makedirs(album_dir, exist_ok=True)
        folder_fallback = os.path.basename(os.path.normpath(album_dir)) or "webradio"
        final_titel = str(titel or folder_fallback).strip() or folder_fallback
        final_interpret = str(interpret or "Webradio").strip() or "Webradio"

        raw_station_data: dict[str, Any] = {
            "stream_url": str(stream_url or "").strip(),
            "stations": stations if isinstance(stations, list) else [],
        }
        parsed_stations = parse_radio_stations(
            raw_station_data,
            default_name=final_titel,
            default_subtitle=final_interpret,
        )
        if not parsed_stations:
            raise SpotifyImportError(
                "Bitte mindestens eine gültige Stream-URL (http:// oder https://) angeben."
            )

        raw_cover = cover_bytes
        if raw_cover is None and cover_url and is_valid_stream_url(cover_url):
            raw_cover = self._download_cover_bytes(cover_url)
        if raw_cover is None:
            existing_cover = next(
                (
                    os.path.join(album_dir, name)
                    for name in LibraryScanner.COVER_FILENAMES
                    if os.path.isfile(os.path.join(album_dir, name))
                ),
                None,
            )
            if existing_cover:
                try:
                    with open(existing_cover, "rb") as handle:
                        raw_cover = handle.read()
                except OSError:
                    raw_cover = None

        cover_path = os.path.join(album_dir, "cover.jpg")
        if raw_cover:
            try:
                normalize_cover_image(raw_cover, output_path=cover_path)
            except SpotifyImportError:
                fallback_bytes = generate_radio_fallback_cover(final_titel, final_interpret)
                normalize_cover_image(fallback_bytes, output_path=cover_path)
        else:
            fallback_bytes = generate_radio_fallback_cover(final_titel, final_interpret)
            normalize_cover_image(fallback_bytes, output_path=cover_path)

        manifest_path = os.path.join(album_dir, "album.json")
        manifest_payload = {
            "tag_id": clean_tag,
            "type": "radio",
            "titel": final_titel,
            "interpret": final_interpret,
            "audiobook": False,
            "stream_url": parsed_stations[0].stream_url,
            "stations": [station.to_dict() for station in parsed_stations],
        }
        with open(manifest_path, "w", encoding="utf-8") as handle:
            json.dump(manifest_payload, handle, indent=2, ensure_ascii=False)
            handle.write("\n")

        return (final_titel, final_interpret, parsed_stations, cover_path)

    def deploy_package(
        self,
        album_dir: str,
        tag_id: str = "",
        deploy_mode: str = "auto",
        smb_share_root: Optional[str] = None,
        on_progress: Optional[Callable[[ImportProgressUpdate], None]] = None,
    ) -> str:
        """Deploy packaged album directory via SMB copy or REST ZIP upload and rescan."""
        clean_tag = normalize_tag_id(tag_id)
        if not os.path.isdir(album_dir):
            raise SpotifyImportError(f"Album-Paket nicht gefunden: {album_dir}")

        mode = str(deploy_mode or "auto").strip().lower()
        if mode not in ("auto", "smb", "rest"):
            mode = "auto"

        fallback_folder = f"album_{clean_tag}" if clean_tag else "unassigned_album"
        folder_name = os.path.basename(os.path.normpath(album_dir)) or fallback_folder
        transport_smb = (
            self.transport.smb_share_root
            if isinstance(self.transport, LocalNetworkTransport)
            else None
        )
        candidate_smb = str(smb_share_root or "").strip() or transport_smb

        use_smb = False
        if mode == "smb":
            target_smb = candidate_smb or DEFAULT_SMB_SHARE_ROOT
            if not _is_smb_host_reachable(target_smb):
                raise SpotifyImportError(
                    f"SMB-Freigabe „{target_smb}“ ist nicht erreichbar."
                )
            candidate_smb = target_smb
            use_smb = True
        elif mode == "auto" and candidate_smb and _is_smb_host_reachable(candidate_smb):
            use_smb = True

        if use_smb and candidate_smb:
            if on_progress is not None:
                on_progress(
                    ImportProgressUpdate(
                        stage="deploying",
                        progress=0.90,
                        message=f"Kopiere Album per SMB nach {candidate_smb} …",
                    )
                )
            dest_dir = os.path.join(candidate_smb, folder_name)
            try:
                if os.path.exists(dest_dir):
                    shutil.rmtree(dest_dir)
                shutil.copytree(album_dir, dest_dir)
            except OSError as exc:
                raise SpotifyImportError(f"SMB-Kopierfehler nach {dest_dir}: {exc}") from exc

            if on_progress is not None:
                on_progress(
                    ImportProgressUpdate(
                        stage="rescanning",
                        progress=0.96,
                        message="Aktualisiere Musikbibliothek auf der JoniBox …",
                    )
                )
            if not self.transport.rescan_library():
                detail = self.transport.last_error or "Bibliotheks-Scan fehlgeschlagen."
                raise SpotifyImportError(f"Album kopiert, aber Rescan fehlgeschlagen: {detail}")
            return "smb"

        if on_progress is not None:
            on_progress(
                ImportProgressUpdate(
                    stage="deploying",
                    progress=0.90,
                    message="Übertrage Album-ZIP per REST-API an die JoniBox …",
                )
            )

        if isinstance(self.transport, LocalNetworkTransport):
            previous_smb = self.transport.smb_share_root
            self.transport.smb_share_root = None
            try:
                uploaded = self.transport.upload_album(album_dir, clean_tag)
            finally:
                self.transport.smb_share_root = previous_smb
        else:
            uploaded = self.transport.upload_album(album_dir, clean_tag)

        if not uploaded:
            detail = self.transport.last_error or "Upload zur JoniBox fehlgeschlagen."
            raise SpotifyImportError(f"Übertragung per REST-API fehlgeschlagen: {detail}")

        if on_progress is not None:
            on_progress(
                ImportProgressUpdate(
                    stage="rescanning",
                    progress=0.96,
                    message="Aktualisiere Musikbibliothek auf der JoniBox …",
                )
            )
        if not self.transport.rescan_library():
            detail = self.transport.last_error or "Bibliotheks-Scan fehlgeschlagen."
            raise SpotifyImportError(f"Upload erfolgreich, aber Rescan fehlgeschlagen: {detail}")

        return "rest"

    def fetch_local_metadata(
        self,
        folder_path: str,
        include_cover_bytes: bool = True,
    ) -> SpotifyAlbumMetadata:
        """Inspect a local album/audiobook directory and return preview metadata."""
        return scan_local_album_metadata(folder_path, include_cover_bytes=include_cover_bytes)

    @staticmethod
    def _copy_local_album_files(
        source_dir: str,
        staging_dir: str,
        on_progress: Optional[Callable[[ImportProgressUpdate], None]] = None,
        excluded_track_numbers: Optional[set[int]] = None,
        tracks: Optional[list[SpotifyTrackPreview]] = None,
    ) -> None:
        """Copy supported audio tracks and optional cover artwork into staging_dir."""
        abs_src = os.path.abspath(source_dir)
        abs_dst = os.path.abspath(staging_dir)
        excluded_set = {int(num) for num in (excluded_track_numbers or set())}

        audio_entries = sorted(
            entry
            for entry in os.listdir(abs_src)
            if entry.lower().endswith(LibraryScanner.SUPPORTED_AUDIO_EXTENSIONS)
            and os.path.isfile(os.path.join(abs_src, entry))
        )
        if not audio_entries:
            raise SpotifyImportError(
                "Im ausgewählten Verzeichnis wurden keine unterstützten Audio-Dateien gefunden."
            )

        paired_entries: list[tuple[int, str, str]] = []
        for idx, entry in enumerate(audio_entries):
            if tracks and len(tracks) == len(audio_entries):
                track_num = tracks[idx].track_number
                track_title = tracks[idx].title or entry
            else:
                stem = os.path.splitext(entry)[0]
                match = _LEADING_TRACK_NUMBER_RE.match(stem)
                track_num = int(match.group(1)) if match else (idx + 1)
                track_title = entry
            paired_entries.append((track_num, entry, track_title))

        selected_entries = [
            item for item in paired_entries if item[0] not in excluded_set
        ]
        if not selected_entries:
            raise SpotifyImportError(
                "Bitte mindestens einen Titel für den Import auswählen."
            )

        if abs_src == abs_dst:
            for track_num, entry, _title in paired_entries:
                if track_num in excluded_set:
                    excluded_path = os.path.join(abs_dst, entry)
                    if os.path.isfile(excluded_path):
                        os.remove(excluded_path)
            if on_progress is not None:
                total_sel = len(selected_entries)
                for pos, (track_num, _entry, track_title) in enumerate(selected_entries, start=1):
                    on_progress(
                        ImportProgressUpdate(
                            stage="packaging",
                            progress=0.15 + (0.65 * pos / total_sel),
                            message=f"Aktualisiere vorbereitetes Album ({pos} von {total_sel}) …",
                            current_track=pos,
                            total_tracks=total_sel,
                            track_title=track_title,
                            track_number=track_num,
                            track_status="success",
                        )
                    )
            return

        if os.path.isdir(abs_dst):
            for existing in os.listdir(abs_dst):
                existing_path = os.path.join(abs_dst, existing)
                if os.path.isdir(existing_path):
                    shutil.rmtree(existing_path)
                else:
                    os.remove(existing_path)

        total = len(selected_entries)
        for idx, (track_num, entry, track_title) in enumerate(selected_entries, start=1):
            if on_progress is not None:
                on_progress(
                    ImportProgressUpdate(
                        stage="packaging",
                        progress=0.15 + (0.65 * (idx - 0.5) / total),
                        message=f"Kopiere lokale Datei ({idx} von {total}): {track_title}",
                        current_track=idx,
                        total_tracks=total,
                        track_title=track_title,
                        track_number=track_num,
                        track_status="active",
                    )
                )
            shutil.copy2(os.path.join(abs_src, entry), os.path.join(abs_dst, entry))
            if on_progress is not None:
                progress = 0.15 + (0.65 * idx / total)
                on_progress(
                    ImportProgressUpdate(
                        stage="packaging",
                        progress=progress,
                        message=f"Bereite lokale Dateien vor ({idx} von {total}) …",
                        current_track=idx,
                        total_tracks=total,
                        track_title=track_title,
                        track_number=track_num,
                        track_status="success",
                    )
                )

        for cover_name in LibraryScanner.COVER_FILENAMES:
            src_cover = os.path.join(abs_src, cover_name)
            if os.path.isfile(src_cover):
                shutil.copy2(src_cover, os.path.join(abs_dst, cover_name))
                break

    def _run_staged_pipeline(
        self,
        clean_tag: str,
        final_titel: str,
        final_interpret: str,
        folder_name: str,
        metadata: SpotifyAlbumMetadata,
        prepare_fn: Callable[[str], None],
        deploy_mode: str,
        smb_share_root: Optional[str],
        on_progress: Optional[Callable[[ImportProgressUpdate], None]],
        work_dir: Optional[str],
        audiobook: bool = False,
        prepare_only: bool = False,
    ) -> AlbumImportResult:
        """Stage audio files, assemble package, and either keep locally staged or deploy."""
        import tempfile

        def _emit(update: ImportProgressUpdate) -> None:
            if on_progress is not None:
                on_progress(update)

        stage_only = bool(prepare_only) or str(deploy_mode or "").strip().lower() == "stage"
        target_base_dir = (
            os.path.abspath(work_dir)
            if work_dir
            else (self.staging_dir if stage_only else None)
        )

        pre_existed = False
        if target_base_dir:
            os.makedirs(target_base_dir, exist_ok=True)
            album_dir = os.path.join(target_base_dir, folder_name)
            pre_existed = os.path.isdir(album_dir)
            os.makedirs(album_dir, exist_ok=True)
            temp_ctx = None
        else:
            temp_ctx = tempfile.TemporaryDirectory(prefix="jonibox_import_")
            album_dir = os.path.join(temp_ctx.name, folder_name)
            os.makedirs(album_dir, exist_ok=True)

        try:
            prepare_fn(album_dir)

            _emit(
                ImportProgressUpdate(
                    stage="packaging",
                    progress=0.84,
                    message="Erstelle album.json und optimiere Cover-Bild …",
                    total_tracks=metadata.track_count,
                )
            )
            final_titel, final_interpret, track_files, _cover_path = self.assemble_package(
                album_dir=album_dir,
                tag_id=clean_tag,
                titel=final_titel,
                interpret=final_interpret,
                cover_bytes=metadata.cover_image_bytes,
                audiobook=audiobook,
                allow_empty_tag=stage_only,
                tracks=metadata.tracks,
            )

            ffmpeg_exe = self.resolve_ffmpeg_executable()
            if ffmpeg_exe:
                _emit(
                    ImportProgressUpdate(
                        stage="normalizing",
                        progress=0.87,
                        message="Analysiere Lautstärke (ReplayGain) …",
                        total_tracks=len(track_files),
                    )
                )
                try:
                    self.normalize_album_directory(
                        album_dir=album_dir,
                        ffmpeg_executable=ffmpeg_exe,
                        target_lufs=DEFAULT_TARGET_LUFS,
                    )
                except Exception as exc:
                    logger.warning("ReplayGain tagging skipped for %s: %s", album_dir, exc)

            if stage_only:
                _emit(
                    ImportProgressUpdate(
                        stage="completed",
                        progress=1.0,
                        message=(
                            f"Fertig! „{final_titel}“ ({len(track_files)} Titel) "
                            "wurde lokal vorbereitet."
                        ),
                        current_track=len(track_files),
                        total_tracks=len(track_files),
                    )
                )
                return AlbumImportResult(
                    success=True,
                    tag_id=clean_tag,
                    titel=final_titel,
                    interpret=final_interpret,
                    folder_name=folder_name,
                    track_count=len(track_files),
                    deploy_method="staged",
                    local_package_path=album_dir,
                    audiobook=bool(audiobook),
                )

            used_method = self.deploy_package(
                album_dir=album_dir,
                tag_id=clean_tag,
                deploy_mode=deploy_mode,
                smb_share_root=smb_share_root,
                on_progress=_emit,
            )

            _emit(
                ImportProgressUpdate(
                    stage="completed",
                    progress=1.0,
                    message=(
                        f"Fertig! „{final_titel}“ ({len(track_files)} Titel) "
                        f"wurde erfolgreich übertragen."
                    ),
                    current_track=len(track_files),
                    total_tracks=len(track_files),
                )
            )

            return AlbumImportResult(
                success=True,
                tag_id=clean_tag,
                titel=final_titel,
                interpret=final_interpret,
                folder_name=folder_name,
                track_count=len(track_files),
                deploy_method=used_method,
                local_package_path=album_dir if target_base_dir else None,
                audiobook=bool(audiobook),
            )
        except Exception:
            if stage_only and not pre_existed and os.path.isdir(album_dir):
                shutil.rmtree(album_dir, ignore_errors=True)
            raise
        finally:
            if temp_ctx is not None:
                temp_ctx.cleanup()

    def run_import_pipeline(
        self,
        spotify_url: str,
        tag_id: str = "",
        title_override: str = "",
        artist_override: str = "",
        metadata: Optional[SpotifyAlbumMetadata] = None,
        deploy_mode: str = "auto",
        smb_share_root: Optional[str] = None,
        on_progress: Optional[Callable[[ImportProgressUpdate], None]] = None,
        cancel_event: Optional[threading.Event] = None,
        work_dir: Optional[str] = None,
        audiobook: bool = False,
        prepare_only: bool = False,
        excluded_track_numbers: Optional[set[int]] = None,
    ) -> AlbumImportResult:
        """Execute the metadata -> download -> package -> (stage or deploy) workflow."""
        clean_tag = normalize_tag_id(tag_id)
        final_titel = str(title_override or "").strip()
        final_interpret = str(artist_override or "").strip()
        folder_name = ""
        stage_only = bool(prepare_only) or str(deploy_mode or "").strip().lower() == "stage"
        excluded_set = {int(num) for num in (excluded_track_numbers or set())}

        def _emit(update: ImportProgressUpdate) -> None:
            if on_progress is not None:
                on_progress(update)

        try:
            source_type, spotify_id, canonical_url = parse_spotify_url(spotify_url)

            if metadata is None or metadata.canonical_url != canonical_url:
                _emit(
                    ImportProgressUpdate(
                        stage="metadata",
                        progress=0.04,
                        message="Lade Spotify-Metadaten …",
                    )
                )
                metadata = self.fetch_metadata(canonical_url, include_cover_bytes=True)

            _ensure_unique_track_numbers(metadata.tracks)

            if excluded_set and metadata.tracks:
                remaining_tracks = [
                    t for t in metadata.tracks if t.track_number not in excluded_set
                ]
                if not remaining_tracks:
                    raise SpotifyImportError(
                        "Bitte mindestens einen Titel für den Download auswählen."
                    )

            if not final_titel:
                final_titel = (metadata.title or f"Album {spotify_id}").strip()
            if not final_interpret:
                final_interpret = (metadata.artist or "Unbekannter Künstler").strip()

            fallback_slug = f"album_{clean_tag}" if clean_tag else f"album_{spotify_id}"
            folder_name = build_album_slug(
                final_titel,
                final_interpret,
                fallback=fallback_slug,
            )

            def _prepare_spotdl(album_dir: str) -> None:
                _emit(
                    ImportProgressUpdate(
                        stage="downloading",
                        progress=0.08,
                        message=f"Starte Download für „{final_titel}“ …",
                        total_tracks=metadata.track_count,
                    )
                )
                self.download_with_spotdl(
                    canonical_url,
                    album_dir,
                    source_type=source_type,
                    expected_tracks=metadata.track_count,
                    on_progress=_emit,
                    cancel_event=cancel_event,
                    progress_range=(0.08, 0.80),
                    tracks=metadata.tracks,
                    excluded_track_numbers=excluded_set,
                )

            return self._run_staged_pipeline(
                clean_tag=clean_tag,
                final_titel=final_titel,
                final_interpret=final_interpret,
                folder_name=folder_name,
                metadata=metadata,
                prepare_fn=_prepare_spotdl,
                deploy_mode=deploy_mode,
                smb_share_root=smb_share_root,
                on_progress=_emit,
                work_dir=work_dir,
                audiobook=audiobook,
                prepare_only=stage_only,
            )

        except SpotifyImportError as exc:
            is_cancelled = cancel_event is not None and cancel_event.is_set()
            _emit(
                ImportProgressUpdate(
                    stage="cancelled" if is_cancelled else "error",
                    progress=0.0 if is_cancelled else 1.0,
                    message=str(exc),
                )
            )
            return AlbumImportResult(
                success=False,
                tag_id=clean_tag,
                titel=final_titel,
                interpret=final_interpret,
                folder_name=folder_name,
                error_message=str(exc),
                audiobook=bool(audiobook),
            )
        except Exception as exc:
            logger.exception("Unexpected Spotify import pipeline failure: %s", exc)
            msg = f"Unerwarteter Fehler beim Import: {exc}"
            _emit(ImportProgressUpdate(stage="error", progress=1.0, message=msg))
            return AlbumImportResult(
                success=False,
                tag_id=clean_tag,
                titel=final_titel,
                interpret=final_interpret,
                folder_name=folder_name,
                error_message=msg,
                audiobook=bool(audiobook),
            )

    def run_local_import_pipeline(
        self,
        local_dir: str,
        tag_id: str = "",
        title_override: str = "",
        artist_override: str = "",
        metadata: Optional[SpotifyAlbumMetadata] = None,
        deploy_mode: str = "auto",
        smb_share_root: Optional[str] = None,
        on_progress: Optional[Callable[[ImportProgressUpdate], None]] = None,
        work_dir: Optional[str] = None,
        audiobook: bool = False,
        prepare_only: bool = False,
        excluded_track_numbers: Optional[set[int]] = None,
    ) -> AlbumImportResult:
        """Package a local audio directory with album.json + cover.jpg and stage or deploy."""
        clean_tag = normalize_tag_id(tag_id)
        final_titel = str(title_override or "").strip()
        final_interpret = str(artist_override or "").strip()
        folder_name = ""
        stage_only = bool(prepare_only) or str(deploy_mode or "").strip().lower() == "stage"
        excluded_set = {int(num) for num in (excluded_track_numbers or set())}

        def _emit(update: ImportProgressUpdate) -> None:
            if on_progress is not None:
                on_progress(update)

        try:
            clean_dir = str(local_dir or "").strip()
            if not clean_dir or not os.path.isdir(clean_dir):
                raise SpotifyImportError(
                    "Bitte ein gültiges lokales Album- oder Hörbuch-Verzeichnis auswählen."
                )
            abs_dir = os.path.abspath(clean_dir)

            if (
                metadata is None
                or metadata.source_type != "local"
                or os.path.abspath(metadata.canonical_url or "") != abs_dir
            ):
                _emit(
                    ImportProgressUpdate(
                        stage="metadata",
                        progress=0.08,
                        message="Lese lokale Album-Metadaten ein …",
                    )
                )
                metadata = self.fetch_local_metadata(abs_dir, include_cover_bytes=True)

            if excluded_set and metadata.tracks:
                remaining_tracks = [
                    t for t in metadata.tracks if t.track_number not in excluded_set
                ]
                if not remaining_tracks:
                    raise SpotifyImportError(
                        "Bitte mindestens einen Titel für den Import auswählen."
                    )

            if not final_titel:
                final_titel = (metadata.title or os.path.basename(abs_dir)).strip()
            if not final_interpret:
                final_interpret = (metadata.artist or "Unbekannter Künstler").strip()

            fallback_slug = f"album_{clean_tag}" if clean_tag else "album"
            folder_name = build_album_slug(
                final_titel,
                final_interpret,
                fallback=fallback_slug,
            )

            return self._run_staged_pipeline(
                clean_tag=clean_tag,
                final_titel=final_titel,
                final_interpret=final_interpret,
                folder_name=folder_name,
                metadata=metadata,
                prepare_fn=lambda album_dir: self._copy_local_album_files(
                    abs_dir,
                    album_dir,
                    on_progress=_emit,
                    excluded_track_numbers=excluded_set,
                    tracks=metadata.tracks,
                ),
                deploy_mode=deploy_mode,
                smb_share_root=smb_share_root,
                on_progress=_emit,
                work_dir=work_dir,
                audiobook=audiobook,
                prepare_only=stage_only,
            )

        except SpotifyImportError as exc:
            _emit(ImportProgressUpdate(stage="error", progress=1.0, message=str(exc)))
            return AlbumImportResult(
                success=False,
                tag_id=clean_tag,
                titel=final_titel,
                interpret=final_interpret,
                folder_name=folder_name,
                error_message=str(exc),
                audiobook=bool(audiobook),
            )
        except Exception as exc:
            logger.exception("Unexpected local album import failure: %s", exc)
            msg = f"Unerwarteter Fehler beim lokalen Import: {exc}"
            _emit(ImportProgressUpdate(stage="error", progress=1.0, message=msg))
            return AlbumImportResult(
                success=False,
                tag_id=clean_tag,
                titel=final_titel,
                interpret=final_interpret,
                folder_name=folder_name,
                error_message=msg,
                audiobook=bool(audiobook),
            )

    def prepare_album_locally(
        self,
        spotify_url: str,
        tag_id: str = "",
        title_override: str = "",
        artist_override: str = "",
        metadata: Optional[SpotifyAlbumMetadata] = None,
        on_progress: Optional[Callable[[ImportProgressUpdate], None]] = None,
        cancel_event: Optional[threading.Event] = None,
        work_dir: Optional[str] = None,
        audiobook: bool = False,
        excluded_track_numbers: Optional[set[int]] = None,
    ) -> AlbumImportResult:
        """Download and stage a Spotify album locally without requiring a JoniBox connection."""
        return self.run_import_pipeline(
            spotify_url=spotify_url,
            tag_id=tag_id,
            title_override=title_override,
            artist_override=artist_override,
            metadata=metadata,
            deploy_mode="stage",
            on_progress=on_progress,
            cancel_event=cancel_event,
            work_dir=work_dir or self.staging_dir,
            audiobook=audiobook,
            prepare_only=True,
            excluded_track_numbers=excluded_track_numbers,
        )

    def prepare_local_folder_locally(
        self,
        local_dir: str,
        tag_id: str = "",
        title_override: str = "",
        artist_override: str = "",
        metadata: Optional[SpotifyAlbumMetadata] = None,
        on_progress: Optional[Callable[[ImportProgressUpdate], None]] = None,
        work_dir: Optional[str] = None,
        audiobook: bool = False,
        excluded_track_numbers: Optional[set[int]] = None,
    ) -> AlbumImportResult:
        """Package and stage a local directory in staging_dir without requiring a JoniBox."""
        return self.run_local_import_pipeline(
            local_dir=local_dir,
            tag_id=tag_id,
            title_override=title_override,
            artist_override=artist_override,
            metadata=metadata,
            deploy_mode="stage",
            on_progress=on_progress,
            work_dir=work_dir or self.staging_dir,
            audiobook=audiobook,
            prepare_only=True,
            excluded_track_numbers=excluded_track_numbers,
        )

    def run_radio_import_pipeline(
        self,
        stream_url: str = "",
        stations: Optional[list[Any]] = None,
        tag_id: str = "",
        title_override: str = "",
        artist_override: str = "",
        cover_bytes: Optional[bytes] = None,
        cover_url: Optional[str] = None,
        deploy_mode: str = "auto",
        smb_share_root: Optional[str] = None,
        on_progress: Optional[Callable[[ImportProgressUpdate], None]] = None,
        work_dir: Optional[str] = None,
        prepare_only: bool = False,
    ) -> AlbumImportResult:
        """Package a web radio tile (album.json + cover.jpg) and stage or deploy it."""
        import tempfile

        clean_tag = normalize_tag_id(tag_id)
        final_titel = str(title_override or "").strip()
        final_interpret = str(artist_override or "").strip()
        folder_name = ""
        stage_only = bool(prepare_only) or str(deploy_mode or "").strip().lower() == "stage"

        def _emit(update: ImportProgressUpdate) -> None:
            if on_progress is not None:
                on_progress(update)

        try:
            normalized_stations: list[dict[str, Any]] = []
            for item in stations or []:
                if isinstance(item, RadioStationEntry):
                    normalized_stations.append(item.to_dict())
                elif isinstance(item, RadioStation):
                    normalized_stations.append(item.to_dict())
                elif isinstance(item, dict):
                    normalized_stations.append(dict(item))

            parsed_preview = parse_radio_stations(
                {
                    "stream_url": str(stream_url or "").strip(),
                    "stations": normalized_stations,
                },
                default_name=final_titel or "Webradio",
                default_subtitle=final_interpret or "Webradio",
            )
            if not parsed_preview:
                raise SpotifyImportError(
                    "Bitte mindestens eine gültige Stream-URL (http:// oder https://) eingeben."
                )

            if not final_titel:
                final_titel = parsed_preview[0].name
            if not final_interpret:
                final_interpret = parsed_preview[0].subtitle or "Webradio"

            fallback_slug = f"radio_{clean_tag}" if clean_tag else "webradio"
            folder_name = build_album_slug(
                final_titel,
                "",
                fallback=fallback_slug,
            )

            _emit(
                ImportProgressUpdate(
                    stage="packaging",
                    progress=0.45,
                    message="Erstelle Radio-Kachel (album.json & Sender-Logo) …",
                    total_tracks=len(parsed_preview),
                )
            )

            target_base_dir = (
                os.path.abspath(work_dir)
                if work_dir
                else (self.staging_dir if stage_only else None)
            )
            pre_existed = False
            if target_base_dir:
                os.makedirs(target_base_dir, exist_ok=True)
                album_dir = os.path.join(target_base_dir, folder_name)
                pre_existed = os.path.isdir(album_dir)
                os.makedirs(album_dir, exist_ok=True)
                temp_ctx = None
            else:
                temp_ctx = tempfile.TemporaryDirectory(prefix="jonibox_radio_")
                album_dir = os.path.join(temp_ctx.name, folder_name)
                os.makedirs(album_dir, exist_ok=True)

            try:
                final_titel, final_interpret, final_stations, _cover_path = self.assemble_radio_package(
                    album_dir=album_dir,
                    tag_id=clean_tag,
                    titel=final_titel,
                    interpret=final_interpret,
                    stream_url=stream_url,
                    stations=[s.to_dict() for s in parsed_preview],
                    cover_bytes=cover_bytes,
                    cover_url=cover_url,
                    allow_empty_tag=stage_only,
                )

                if stage_only:
                    _emit(
                        ImportProgressUpdate(
                            stage="completed",
                            progress=1.0,
                            message=(
                                f"Fertig! Radio-Kachel „{final_titel}“ "
                                f"({len(final_stations)} Sender) lokal vorbereitet."
                            ),
                            current_track=len(final_stations),
                            total_tracks=len(final_stations),
                        )
                    )
                    return AlbumImportResult(
                        success=True,
                        tag_id=clean_tag,
                        titel=final_titel,
                        interpret=final_interpret,
                        folder_name=folder_name,
                        track_count=0,
                        deploy_method="staged",
                        local_package_path=album_dir,
                        audiobook=False,
                        media_type="radio",
                        station_count=len(final_stations),
                    )

                used_method = self.deploy_package(
                    album_dir=album_dir,
                    tag_id=clean_tag,
                    deploy_mode=deploy_mode,
                    smb_share_root=smb_share_root,
                    on_progress=_emit,
                )
                _emit(
                    ImportProgressUpdate(
                        stage="completed",
                        progress=1.0,
                        message=(
                            f"Fertig! Radio-Kachel „{final_titel}“ "
                            "wurde erfolgreich übertragen."
                        ),
                        current_track=len(final_stations),
                        total_tracks=len(final_stations),
                    )
                )
                return AlbumImportResult(
                    success=True,
                    tag_id=clean_tag,
                    titel=final_titel,
                    interpret=final_interpret,
                    folder_name=folder_name,
                    track_count=0,
                    deploy_method=used_method,
                    local_package_path=album_dir if target_base_dir else None,
                    audiobook=False,
                    media_type="radio",
                    station_count=len(final_stations),
                )
            except Exception:
                if stage_only and not pre_existed and os.path.isdir(album_dir):
                    shutil.rmtree(album_dir, ignore_errors=True)
                raise
            finally:
                if temp_ctx is not None:
                    temp_ctx.cleanup()

        except SpotifyImportError as exc:
            _emit(ImportProgressUpdate(stage="error", progress=1.0, message=str(exc)))
            return AlbumImportResult(
                success=False,
                tag_id=clean_tag,
                titel=final_titel,
                interpret=final_interpret,
                folder_name=folder_name,
                error_message=str(exc),
                audiobook=False,
                media_type="radio",
            )
        except Exception as exc:
            logger.exception("Unexpected radio import pipeline failure: %s", exc)
            msg = f"Unerwarteter Fehler beim Erstellen der Radio-Kachel: {exc}"
            _emit(ImportProgressUpdate(stage="error", progress=1.0, message=msg))
            return AlbumImportResult(
                success=False,
                tag_id=clean_tag,
                titel=final_titel,
                interpret=final_interpret,
                folder_name=folder_name,
                error_message=msg,
                audiobook=False,
                media_type="radio",
            )

    def prepare_radio_locally(
        self,
        stream_url: str = "",
        stations: Optional[list[Any]] = None,
        tag_id: str = "",
        title_override: str = "",
        artist_override: str = "",
        cover_bytes: Optional[bytes] = None,
        cover_url: Optional[str] = None,
        on_progress: Optional[Callable[[ImportProgressUpdate], None]] = None,
        work_dir: Optional[str] = None,
    ) -> AlbumImportResult:
        """Package and stage a web radio tile locally without requiring a JoniBox."""
        return self.run_radio_import_pipeline(
            stream_url=stream_url,
            stations=stations,
            tag_id=tag_id,
            title_override=title_override,
            artist_override=artist_override,
            cover_bytes=cover_bytes,
            cover_url=cover_url,
            deploy_mode="stage",
            on_progress=on_progress,
            work_dir=work_dir or self.staging_dir,
            prepare_only=True,
        )

    @staticmethod
    def fetch_prepared_radio_metadata(folder_path: str) -> dict[str, Any]:
        """Read a locally staged radio tile directory into a preview dictionary."""
        abs_dir = os.path.abspath(str(folder_path or "").strip())
        manifest = _read_album_manifest(abs_dir)
        titel = str(manifest.get("titel") or os.path.basename(abs_dir) or "Webradio").strip()
        interpret = str(manifest.get("interpret") or "Webradio").strip()
        stations = parse_radio_stations(
            manifest,
            default_name=titel,
            default_subtitle=interpret,
        )
        cover_bytes: Optional[bytes] = None
        for cover_name in LibraryScanner.COVER_FILENAMES:
            cover_candidate = os.path.join(abs_dir, cover_name)
            if os.path.isfile(cover_candidate):
                try:
                    with open(cover_candidate, "rb") as handle:
                        cover_bytes = handle.read()
                    break
                except OSError:
                    cover_bytes = None
        return {
            "folder_path": abs_dir,
            "tag_id": str(manifest.get("tag_id") or "").strip(),
            "titel": titel,
            "interpret": interpret,
            "stream_url": stations[0].stream_url if stations else str(manifest.get("stream_url") or ""),
            "stations": [s.to_dict() for s in stations],
            "cover_bytes": cover_bytes,
        }

    def _resolve_prepared_album_dir(
        self,
        folder_name_or_path: str,
        require_inside_staging: bool = False,
    ) -> str:
        """Resolve a prepared album folder name or path safely."""
        raw = str(folder_name_or_path or "").strip()
        if not raw:
            raise SpotifyImportError("Kein vorbereitetes Album angegeben.")

        if os.path.isabs(raw):
            candidate = os.path.abspath(raw)
            if require_inside_staging and not _is_within_directory(self.staging_dir, candidate):
                raise SpotifyImportError(
                    "Der Pfad liegt außerhalb des lokalen Vorbereitungsordners."
                )
            return candidate

        candidate = os.path.abspath(os.path.join(self.staging_dir, raw))
        if not _is_within_directory(self.staging_dir, candidate):
            raise SpotifyImportError(
                "Ungültiger Ordnername für das vorbereitete Album."
            )
        return candidate

    def list_prepared_albums(self) -> list[PreparedAlbumEntry]:
        """Scan self.staging_dir and return all locally prepared albums sorted by title."""
        if not os.path.isdir(self.staging_dir):
            return []

        entries: list[PreparedAlbumEntry] = []
        try:
            dir_names = sorted(os.listdir(self.staging_dir))
        except OSError as exc:
            logger.warning("Failed to list staging directory %s: %s", self.staging_dir, exc)
            return []

        for folder_name in dir_names:
            album_dir = os.path.join(self.staging_dir, folder_name)
            if not os.path.isdir(album_dir):
                continue

            try:
                dir_files = os.listdir(album_dir)
            except OSError:
                continue

            manifest = _read_album_manifest(album_dir)
            raw_type = str(manifest.get("type") or manifest.get("media_type") or "album").strip().lower()
            is_radio = raw_type == "radio"

            audio_count = sum(
                1
                for item in dir_files
                if item.lower().endswith(LibraryScanner.SUPPORTED_AUDIO_EXTENSIONS)
                and os.path.isfile(os.path.join(album_dir, item))
            )

            tag_id = str(manifest.get("tag_id") or "").strip()
            titel = str(manifest.get("titel") or "").strip()
            interpret = str(manifest.get("interpret") or "").strip()
            audiobook = False if is_radio else _parse_bool_flag(manifest.get("audiobook", False))

            radio_stations: list[RadioStation] = []
            if is_radio:
                radio_stations = parse_radio_stations(
                    manifest,
                    default_name=titel or folder_name,
                    default_subtitle=interpret or "Webradio",
                )
                if not radio_stations:
                    continue
                titel = titel or radio_stations[0].name or folder_name
                interpret = interpret or radio_stations[0].subtitle or "Webradio"
            else:
                if audio_count == 0:
                    continue
                if not titel or not interpret:
                    tag_album, tag_artist = extract_audio_tags(album_dir)
                    titel = titel or tag_album or folder_name
                    interpret = interpret or tag_artist or "Unbekannter Künstler"

            has_cover = any(
                os.path.isfile(os.path.join(album_dir, cover_name))
                for cover_name in LibraryScanner.COVER_FILENAMES
            )

            entries.append(
                PreparedAlbumEntry(
                    folder_name=folder_name,
                    folder_path=os.path.abspath(album_dir),
                    titel=titel,
                    interpret=interpret,
                    tag_id=tag_id,
                    track_count=audio_count,
                    audiobook=audiobook,
                    has_cover=has_cover,
                    media_type="radio" if is_radio else "album",
                    stream_url=radio_stations[0].stream_url if radio_stations else "",
                    station_count=len(radio_stations),
                )
            )

        entries.sort(key=lambda item: (item.titel.lower(), item.folder_name.lower()))
        return entries

    def deploy_prepared_album(
        self,
        folder_name_or_path: str,
        tag_id: Optional[str] = None,
        deploy_mode: str = "auto",
        smb_share_root: Optional[str] = None,
        on_progress: Optional[Callable[[ImportProgressUpdate], None]] = None,
        remove_after_deploy: bool = False,
    ) -> AlbumImportResult:
        """Deploy an already prepared local album package to the JoniBox."""
        def _emit(update: ImportProgressUpdate) -> None:
            if on_progress is not None:
                on_progress(update)

        clean_tag = normalize_tag_id(tag_id or "")
        stored_titel = ""
        stored_interpret = ""
        stored_audiobook = False
        folder_name = ""

        try:
            album_dir = self._resolve_prepared_album_dir(
                folder_name_or_path, require_inside_staging=False
            )
            if not os.path.isdir(album_dir):
                raise SpotifyImportError(
                    f"Vorbereitetes Album nicht gefunden: {folder_name_or_path}"
                )

            folder_name = os.path.basename(os.path.normpath(album_dir))
            manifest = _read_album_manifest(album_dir)
            raw_type = str(manifest.get("type") or manifest.get("media_type") or "album").strip().lower()
            is_radio = raw_type == "radio"
            stored_tag_id = normalize_tag_id(manifest.get("tag_id") or "")
            stored_titel = str(manifest.get("titel") or "").strip()
            stored_interpret = str(manifest.get("interpret") or "").strip()
            stored_audiobook = False if is_radio else _parse_bool_flag(manifest.get("audiobook", False))

            if not clean_tag:
                clean_tag = stored_tag_id

            _emit(
                ImportProgressUpdate(
                    stage="packaging",
                    progress=0.35,
                    message="Prüfe vorbereitetes Paket und bereite Übertragung vor …",
                )
            )
            if is_radio:
                final_titel, final_interpret, final_stations, _cover_path = self.assemble_radio_package(
                    album_dir=album_dir,
                    tag_id=clean_tag,
                    titel=stored_titel,
                    interpret=stored_interpret,
                    stream_url=str(manifest.get("stream_url") or ""),
                    stations=manifest.get("stations") if isinstance(manifest.get("stations"), list) else None,
                    allow_empty_tag=True,
                )
                track_files: list[str] = []
                station_count = len(final_stations)
            else:
                final_titel, final_interpret, track_files, _cover_path = self.assemble_package(
                    album_dir=album_dir,
                    tag_id=clean_tag,
                    titel=stored_titel,
                    interpret=stored_interpret,
                    audiobook=stored_audiobook,
                    allow_empty_tag=True,
                )
                station_count = 0

            used_method = self.deploy_package(
                album_dir=album_dir,
                tag_id=clean_tag,
                deploy_mode=deploy_mode,
                smb_share_root=smb_share_root,
                on_progress=_emit,
            )

            if remove_after_deploy:
                shutil.rmtree(album_dir, ignore_errors=True)

            item_count = station_count if is_radio else len(track_files)
            unit_label = "Sender" if is_radio else "Titel"
            _emit(
                ImportProgressUpdate(
                    stage="completed",
                    progress=1.0,
                    message=(
                        f"Fertig! „{final_titel}“ ({item_count} {unit_label}) "
                        "wurde erfolgreich übertragen."
                    ),
                    current_track=item_count,
                    total_tracks=item_count,
                )
            )
            return AlbumImportResult(
                success=True,
                tag_id=clean_tag,
                titel=final_titel,
                interpret=final_interpret,
                folder_name=folder_name,
                track_count=len(track_files),
                deploy_method=used_method,
                local_package_path=None if remove_after_deploy else album_dir,
                audiobook=stored_audiobook,
                media_type="radio" if is_radio else "album",
                station_count=station_count,
            )

        except SpotifyImportError as exc:
            _emit(ImportProgressUpdate(stage="error", progress=1.0, message=str(exc)))
            return AlbumImportResult(
                success=False,
                tag_id=clean_tag,
                titel=stored_titel,
                interpret=stored_interpret,
                folder_name=folder_name,
                error_message=str(exc),
                audiobook=stored_audiobook,
            )
        except Exception as exc:
            logger.exception("Unexpected prepared album deployment failure: %s", exc)
            msg = f"Unerwarteter Fehler beim Übertragen des vorbereiteten Albums: {exc}"
            _emit(ImportProgressUpdate(stage="error", progress=1.0, message=msg))
            return AlbumImportResult(
                success=False,
                tag_id=clean_tag,
                titel=stored_titel,
                interpret=stored_interpret,
                folder_name=folder_name,
                error_message=msg,
                audiobook=stored_audiobook,
            )

    def delete_prepared_album(self, folder_name_or_path: str) -> bool:
        """Delete a staged album folder inside self.staging_dir safely."""
        try:
            album_dir = self._resolve_prepared_album_dir(
                folder_name_or_path, require_inside_staging=True
            )
        except SpotifyImportError as exc:
            logger.warning("Refused to delete prepared album '%s': %s", folder_name_or_path, exc)
            return False

        if not os.path.isdir(album_dir):
            return False

        try:
            shutil.rmtree(album_dir)
            return True
        except OSError as exc:
            logger.warning("Failed to delete prepared album '%s': %s", album_dir, exc)
            return False

    def normalize_album_directory(
        self,
        album_dir: str,
        ffmpeg_executable: Optional[str] = None,
        target_lufs: float = DEFAULT_TARGET_LUFS,
        skip_if_tagged: bool = False,
        on_track_progress: Optional[Callable[[int, int, str], None]] = None,
        cancel_event: Optional[threading.Event] = None,
    ) -> AlbumNormalizationResult:
        """Analyze loudness and write lossless ReplayGain 2.0 tags for a single album."""
        resolved_ffmpeg = ffmpeg_executable or self.resolve_ffmpeg_executable()
        return _normalize_album_directory(
            album_dir=album_dir,
            ffmpeg_executable=resolved_ffmpeg,
            target_lufs=target_lufs,
            skip_if_tagged=skip_if_tagged,
            on_track_progress=on_track_progress,
            cancel_event=cancel_event,
        )

    def normalize_library_over_smb(
        self,
        smb_share_root: Optional[str] = None,
        target_lufs: float = DEFAULT_TARGET_LUFS,
        skip_if_tagged: bool = True,
        on_progress: Optional[Callable[[int, int, str], None]] = None,
        cancel_event: Optional[threading.Event] = None,
    ) -> LibraryNormalizationSummary:
        """Retroactively add missing ReplayGain 2.0 tags to existing albums over SMB."""
        transport_smb = (
            self.transport.smb_share_root
            if isinstance(self.transport, LocalNetworkTransport)
            else None
        )
        root_dir = str(smb_share_root or "").strip() or transport_smb or DEFAULT_SMB_SHARE_ROOT
        ffmpeg_exe = self.resolve_ffmpeg_executable()
        if not ffmpeg_exe:
            raise SpotifyImportError("FFmpeg wurde nicht gefunden (für EBU R128 Analyse erforderlich).")
        try:
            return _normalize_smb_library(
                library_root=root_dir,
                ffmpeg_executable=ffmpeg_exe,
                target_lufs=target_lufs,
                skip_if_tagged=skip_if_tagged,
                on_progress=on_progress,
                cancel_event=cancel_event,
            )
        except OSError as exc:
            raise SpotifyImportError(f"Bibliotheks-Normalisierung fehlgeschlagen: {exc}") from exc
