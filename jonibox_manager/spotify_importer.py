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
from typing import Any, Callable, Optional
from urllib.parse import urlparse

from mutagen import File as MutagenFile
from PIL import Image, ImageDraw
import requests

from jonibox.library_scanner import LibraryScanner, _parse_bool_flag
from jonibox_manager.models import (
    AlbumImportResult,
    ImportProgressUpdate,
    SpotifyAlbumMetadata,
    SpotifyTrackPreview,
)
from jonibox_manager.transport import IBoxTransport, LocalNetworkTransport, TransportError

logger = logging.getLogger(__name__)

DEFAULT_SMB_SHARE_ROOT = r"\\jonibox\Musik"
MIN_COVER_SIZE = 500
DEFAULT_COVER_SIZE = 600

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


def normalize_track_filenames(album_dir: str) -> list[str]:
    """Zero-pad numeric track prefixes so LibraryScanner sorts tracks in order.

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

    parsed_numbers: list[tuple[str, Optional[int], str]] = []
    max_track_num = len(audio_entries)
    for entry in audio_entries:
        match = _LEADING_TRACK_NUMBER_RE.match(entry)
        if match:
            track_num = int(match.group(1))
            max_track_num = max(max_track_num, track_num)
            parsed_numbers.append((entry, track_num, match.group(2).strip()))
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
            final_paths.append(src_path)
            continue

        dest_path = os.path.join(album_dir, target_name)
        if os.path.exists(dest_path):
            final_paths.append(src_path)
            continue

        os.replace(src_path, dest_path)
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

    manifest_title = ""
    manifest_artist = ""
    manifest_audiobook = False
    manifest_path = os.path.join(abs_dir, "album.json")
    if os.path.isfile(manifest_path):
        try:
            with open(manifest_path, "r", encoding="utf-8") as handle:
                parsed = json.load(handle)
            if isinstance(parsed, dict):
                manifest_title = str(parsed.get("titel") or "").strip()
                manifest_artist = str(parsed.get("interpret") or "").strip()
                manifest_audiobook = _parse_bool_flag(parsed.get("audiobook", False))
        except (OSError, json.JSONDecodeError):
            pass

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

    final_title = detected_album or manifest_title or folder_name
    final_artist = detected_artist or manifest_artist or "Unbekannter Künstler"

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
    )


class SpotDLProgressParser:
    """Parses real-time spotdl CLI stdout lines into normalized German progress updates."""

    def __init__(self, expected_tracks: int = 0) -> None:
        self.total_tracks: int = max(0, int(expected_tracks))
        self.completed_tracks: int = 0
        self.current_track_index: int = 0
        self.current_track_title: str = ""
        self._song_progress: dict[str, float] = {}
        self._seen_order: list[str] = []
        self._last_progress: float = 0.0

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
            )

        skipping_match = _SKIPPING_RE.match(cleaned)
        if skipping_match:
            song_name = skipping_match.group(1).strip()
            idx = self._register_song(song_name, 1.0)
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
            )

        stage_match = _SONG_STAGE_RE.match(cleaned)
        if stage_match:
            song_name = stage_match.group(1).strip()
            stage_key = stage_match.group(2).strip().lower()
            fraction, stage_label = _STAGE_PROGRESS_MAP.get(stage_key, (0.5, "Verarbeite"))
            idx = self._register_song(song_name, fraction)
            if fraction >= 1.0:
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
                message=f"{pct}% ({stage_label} – Titel {idx} von {total}: {song_name})",
                current_track=idx,
                total_tracks=total,
                track_title=song_name,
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
        previews = [
            SpotifyTrackPreview(
                track_number=int(song.track_number or (idx + 1)),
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
    ) -> None:
        self.transport: IBoxTransport = transport
        self._metadata_fetcher = metadata_fetcher
        self._subprocess_factory = subprocess_factory or subprocess.Popen
        self._spotdl_executable = spotdl_executable
        self._ffmpeg_executable = ffmpeg_executable
        self._http_session: requests.Session = http_session or requests.Session()
        self._owns_session: bool = http_session is None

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
    ) -> list[str]:
        """Build the spotdl CLI download argument list for a target output directory."""
        cmd = self.resolve_spotdl_command()
        output_template = os.path.join(output_dir, "{track-number} - {title}.{output-ext}")
        cmd.extend(
            [
                "download",
                canonical_url,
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
        if source_type == "playlist":
            cmd.append("--playlist-numbering")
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

    def download_with_spotdl(
        self,
        spotify_url: str,
        output_dir: str,
        source_type: Optional[str] = None,
        expected_tracks: int = 0,
        on_progress: Optional[Callable[[ImportProgressUpdate], None]] = None,
        cancel_event: Optional[threading.Event] = None,
        progress_range: tuple[float, float] = (0.0, 1.0),
    ) -> list[str]:
        """Run spotdl as an async subprocess and parse real-time download progress."""
        parsed_type, _spotify_id, canonical_url = parse_spotify_url(spotify_url)
        resolved_type = source_type or parsed_type
        os.makedirs(output_dir, exist_ok=True)

        ffmpeg_path = self.ensure_ffmpeg_available()
        cmd = self.build_spotdl_command(canonical_url, output_dir, source_type=resolved_type)
        env = os.environ.copy()
        env["PYTHONIOENCODING"] = "utf-8"
        env["PYTHONUNBUFFERED"] = "1"
        if ffmpeg_path:
            ffmpeg_dirs: list[str] = []
            for candidate_dir in (
                os.path.dirname(ffmpeg_path),
                os.path.dirname(os.path.realpath(ffmpeg_path)),
            ):
                if candidate_dir and os.path.isdir(candidate_dir) and candidate_dir not in ffmpeg_dirs:
                    ffmpeg_dirs.append(candidate_dir)
            if ffmpeg_dirs:
                existing_path = env.get("PATH", "")
                env["PATH"] = os.pathsep.join([*ffmpeg_dirs, existing_path]) if existing_path else os.pathsep.join(ffmpeg_dirs)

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

        parser = SpotDLProgressParser(expected_tracks=expected_tracks)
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
        audio_files = normalize_track_filenames(output_dir)

        if return_code != 0 and not audio_files:
            tail = " | ".join(recent_lines[-3:]) if recent_lines else f"Exit-Code {return_code}"
            if "ffmpeg" in tail.lower():
                raise SpotifyImportError(
                    "FFmpeg wurde nicht gefunden oder meldet einen Fehler. "
                    "Bitte FFmpeg installieren (siehe INSTALL.md)."
                )
            raise SpotifyImportError(f"spotdl-Download fehlgeschlagen: {tail}")

        if not audio_files:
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
    ) -> tuple[str, str, list[str], str]:
        """Finalize track ordering, cover.jpg (>=500x500), and album.json in album_dir."""
        clean_tag = str(tag_id or "").strip()
        if not clean_tag:
            raise SpotifyImportError("Bitte eine gültige NFC-Kachel-ID angeben.")
        if not os.path.isdir(album_dir):
            raise SpotifyImportError(f"Album-Verzeichnis nicht gefunden: {album_dir}")

        track_paths = normalize_track_filenames(album_dir)
        if not track_paths:
            raise SpotifyImportError("Im heruntergeladenen Ordner wurden keine Audio-Tracks gefunden.")

        tag_album, tag_artist = extract_audio_tags(album_dir)
        folder_fallback = os.path.basename(os.path.normpath(album_dir)) or f"album_{clean_tag}"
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
        manifest_payload = {
            "tag_id": clean_tag,
            "titel": final_titel,
            "interpret": final_interpret,
            "audiobook": bool(audiobook),
        }
        with open(manifest_path, "w", encoding="utf-8") as handle:
            json.dump(manifest_payload, handle, indent=2, ensure_ascii=False)
            handle.write("\n")

        return (final_titel, final_interpret, track_paths, cover_path)

    def deploy_package(
        self,
        album_dir: str,
        tag_id: str,
        deploy_mode: str = "auto",
        smb_share_root: Optional[str] = None,
        on_progress: Optional[Callable[[ImportProgressUpdate], None]] = None,
    ) -> str:
        """Deploy packaged album directory via SMB copy or REST ZIP upload and rescan."""
        clean_tag = str(tag_id or "").strip()
        if not clean_tag:
            raise SpotifyImportError("Keine gültige NFC-Kachel-ID für die Übertragung.")
        if not os.path.isdir(album_dir):
            raise SpotifyImportError(f"Album-Paket nicht gefunden: {album_dir}")

        mode = str(deploy_mode or "auto").strip().lower()
        if mode not in ("auto", "smb", "rest"):
            mode = "auto"

        folder_name = os.path.basename(os.path.normpath(album_dir)) or f"album_{clean_tag}"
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
    ) -> None:
        """Copy supported audio tracks and optional cover artwork into staging_dir."""
        audio_entries = sorted(
            entry
            for entry in os.listdir(source_dir)
            if entry.lower().endswith(LibraryScanner.SUPPORTED_AUDIO_EXTENSIONS)
            and os.path.isfile(os.path.join(source_dir, entry))
        )
        if not audio_entries:
            raise SpotifyImportError(
                "Im ausgewählten Verzeichnis wurden keine unterstützten Audio-Dateien gefunden."
            )

        total = len(audio_entries)
        for idx, entry in enumerate(audio_entries, start=1):
            shutil.copy2(os.path.join(source_dir, entry), os.path.join(staging_dir, entry))
            if on_progress is not None:
                progress = 0.15 + (0.65 * idx / total)
                on_progress(
                    ImportProgressUpdate(
                        stage="packaging",
                        progress=progress,
                        message=f"Bereite lokale Dateien vor ({idx} von {total}) …",
                        current_track=idx,
                        total_tracks=total,
                        track_title=entry,
                    )
                )

        for cover_name in LibraryScanner.COVER_FILENAMES:
            src_cover = os.path.join(source_dir, cover_name)
            if os.path.isfile(src_cover):
                shutil.copy2(src_cover, os.path.join(staging_dir, cover_name))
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
    ) -> AlbumImportResult:
        """Stage audio files, assemble package, deploy to JoniBox, and trigger rescan."""
        import tempfile

        def _emit(update: ImportProgressUpdate) -> None:
            if on_progress is not None:
                on_progress(update)

        if work_dir:
            album_dir = os.path.join(work_dir, folder_name)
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
                local_package_path=album_dir if work_dir else None,
                audiobook=bool(audiobook),
            )
        finally:
            if temp_ctx is not None:
                temp_ctx.cleanup()

    def run_import_pipeline(
        self,
        spotify_url: str,
        tag_id: str,
        title_override: str = "",
        artist_override: str = "",
        metadata: Optional[SpotifyAlbumMetadata] = None,
        deploy_mode: str = "auto",
        smb_share_root: Optional[str] = None,
        on_progress: Optional[Callable[[ImportProgressUpdate], None]] = None,
        cancel_event: Optional[threading.Event] = None,
        work_dir: Optional[str] = None,
        audiobook: bool = False,
    ) -> AlbumImportResult:
        """Execute the full metadata -> download -> package -> deploy -> rescan workflow."""
        clean_tag = str(tag_id or "").strip()
        final_titel = str(title_override or "").strip()
        final_interpret = str(artist_override or "").strip()
        folder_name = ""

        def _emit(update: ImportProgressUpdate) -> None:
            if on_progress is not None:
                on_progress(update)

        try:
            if not clean_tag:
                raise SpotifyImportError("Bitte zuerst eine NFC-Kachel-ID eingeben oder übernehmen.")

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

            if not final_titel:
                final_titel = (metadata.title or f"Album {spotify_id}").strip()
            if not final_interpret:
                final_interpret = (metadata.artist or "Unbekannter Künstler").strip()

            folder_name = build_album_slug(
                final_titel,
                final_interpret,
                fallback=f"album_{clean_tag}",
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
        tag_id: str,
        title_override: str = "",
        artist_override: str = "",
        metadata: Optional[SpotifyAlbumMetadata] = None,
        deploy_mode: str = "auto",
        smb_share_root: Optional[str] = None,
        on_progress: Optional[Callable[[ImportProgressUpdate], None]] = None,
        work_dir: Optional[str] = None,
        audiobook: bool = False,
    ) -> AlbumImportResult:
        """Package a local audio directory with album.json + cover.jpg and deploy to JoniBox."""
        clean_tag = str(tag_id or "").strip()
        final_titel = str(title_override or "").strip()
        final_interpret = str(artist_override or "").strip()
        folder_name = ""

        def _emit(update: ImportProgressUpdate) -> None:
            if on_progress is not None:
                on_progress(update)

        try:
            if not clean_tag:
                raise SpotifyImportError("Bitte zuerst eine NFC-Kachel-ID eingeben oder übernehmen.")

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

            if not final_titel:
                final_titel = (metadata.title or os.path.basename(abs_dir)).strip()
            if not final_interpret:
                final_interpret = (metadata.artist or "Unbekannter Künstler").strip()

            folder_name = build_album_slug(
                final_titel,
                final_interpret,
                fallback=f"album_{clean_tag}",
            )

            return self._run_staged_pipeline(
                clean_tag=clean_tag,
                final_titel=final_titel,
                final_interpret=final_interpret,
                folder_name=folder_name,
                metadata=metadata,
                prepare_fn=lambda album_dir: self._copy_local_album_files(
                    abs_dir, album_dir, on_progress=_emit
                ),
                deploy_mode=deploy_mode,
                smb_share_root=smb_share_root,
                on_progress=_emit,
                work_dir=work_dir,
                audiobook=audiobook,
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
