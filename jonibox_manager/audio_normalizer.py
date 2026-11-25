"""Lossless EBU R128 loudness analysis and ReplayGain 2.0 tagger for JoniBox Manager."""

from dataclasses import dataclass, field
import json
import logging
import math
import os
import re
import subprocess
import threading
from typing import Any, Callable, Optional

from mutagen import File as MutagenFile
from mutagen.id3 import ID3, ID3NoHeaderError, TXXX
from mutagen.mp4 import AtomDataType, MP4, MP4FreeForm

logger = logging.getLogger(__name__)

DEFAULT_TARGET_LUFS: float = -18.0
TAGGABLE_AUDIO_EXTENSIONS: tuple[str, ...] = (".mp3", ".ogg", ".flac", ".m4a")

_SUMMARY_MARKER_RE = re.compile(r"\bSummary:\s*$", re.MULTILINE)
_INTEGRATED_LUFS_RE = re.compile(r"Integrated loudness:\s*\r?\n\s*I:\s*([-+]?\d+(?:\.\d+)?|-inf)\s*LUFS", re.IGNORECASE)
_TRUE_PEAK_RE = re.compile(r"True peak:\s*\r?\n\s*Peak:\s*([-+]?\d+(?:\.\d+)?|-inf)\s*dBFS", re.IGNORECASE)

_MP4_RG_KEYS: dict[str, str] = {
    "REPLAYGAIN_TRACK_GAIN": "----:com.apple.iTunes:replaygain_track_gain",
    "REPLAYGAIN_TRACK_PEAK": "----:com.apple.iTunes:replaygain_track_peak",
    "REPLAYGAIN_ALBUM_GAIN": "----:com.apple.iTunes:replaygain_album_gain",
    "REPLAYGAIN_ALBUM_PEAK": "----:com.apple.iTunes:replaygain_album_peak",
}


@dataclass
class TrackLoudnessMeasurement:
    """Measured EBU R128 loudness and peak data for a single audio track."""

    file_path: str
    integrated_lufs: float
    true_peak_dbtp: float
    peak_linear: float
    track_gain_db: float


@dataclass
class AlbumNormalizationResult:
    """Outcome summary for ReplayGain analysis and tagging of a single album directory."""

    album_dir: str
    total_files: int
    tagged_files: int
    skipped_files: int
    failed_files: int
    album_lufs: Optional[float] = None
    album_gain_db: Optional[float] = None
    album_peak: Optional[float] = None
    errors: list[str] = field(default_factory=list)


@dataclass
class LibraryNormalizationSummary:
    """Aggregated outcome summary across all albums in a music library root."""

    library_root: str
    total_albums: int
    processed_albums: int
    tagged_files: int
    skipped_files: int
    failed_files: int
    errors: list[str] = field(default_factory=list)


def dbtp_to_linear_peak(true_peak_dbtp: float) -> float:
    """Convert true peak dBFS/dBTP to a positive linear peak amplitude ratio."""
    if not math.isfinite(true_peak_dbtp):
        return 0.0
    linear = 10.0 ** (float(true_peak_dbtp) / 20.0)
    return max(0.0, round(linear, 6))


def compute_replaygain_db(
    integrated_lufs: float,
    target_lufs: float = DEFAULT_TARGET_LUFS,
) -> float:
    """Calculate the ReplayGain gain offset in dB relative to target_lufs."""
    if not math.isfinite(integrated_lufs) or not math.isfinite(target_lufs):
        return 0.0
    return round(float(target_lufs) - float(integrated_lufs), 2)


def format_replaygain_gain(gain_db: float) -> str:
    """Format a ReplayGain gain value according to the ReplayGain 2.0 spec."""
    return f"{float(gain_db):+.2f} dB"


def format_replaygain_peak(peak_linear: float) -> str:
    """Format a linear sample peak value according to the ReplayGain 2.0 spec."""
    clamped = max(0.0, float(peak_linear))
    return f"{clamped:.6f}"


def parse_ffmpeg_ebur128_output(stderr_text: str) -> Optional[tuple[float, float]]:
    """Extract (integrated_lufs, true_peak_dbtp) from ffmpeg ebur128 stderr output."""
    if not stderr_text:
        return None
    summary_match = _SUMMARY_MARKER_RE.search(stderr_text)
    segment = stderr_text[summary_match.start():] if summary_match else stderr_text

    lufs_match = _INTEGRATED_LUFS_RE.search(segment)
    if not lufs_match:
        return None
    raw_lufs = lufs_match.group(1).strip().lower()
    if raw_lufs == "-inf":
        return None
    try:
        integrated_lufs = float(raw_lufs)
    except ValueError:
        return None
    if not math.isfinite(integrated_lufs):
        return None

    true_peak_dbtp = 0.0
    peak_match = _TRUE_PEAK_RE.search(segment)
    if peak_match:
        raw_peak = peak_match.group(1).strip().lower()
        if raw_peak == "-inf":
            true_peak_dbtp = -120.0
        else:
            try:
                parsed_peak = float(raw_peak)
                if math.isfinite(parsed_peak):
                    true_peak_dbtp = parsed_peak
            except ValueError:
                true_peak_dbtp = 0.0

    return (integrated_lufs, true_peak_dbtp)


def compute_album_loudness(
    measurements: list[TrackLoudnessMeasurement],
) -> tuple[float, float]:
    """Compute energy-averaged album LUFS and maximum linear peak across tracks."""
    if not measurements:
        raise ValueError("At least one track measurement is required for album loudness.")
    energies = [10.0 ** (m.integrated_lufs / 10.0) for m in measurements if math.isfinite(m.integrated_lufs)]
    if not energies:
        raise ValueError("No finite LUFS measurements available.")
    mean_energy = sum(energies) / float(len(energies))
    album_lufs = 10.0 * math.log10(max(mean_energy, 1e-12))
    album_peak = max((m.peak_linear for m in measurements), default=0.0)
    return (round(album_lufs, 2), round(album_peak, 6))


def analyze_track_loudness(
    file_path: str,
    ffmpeg_executable: str,
    target_lufs: float = DEFAULT_TARGET_LUFS,
    runner: Callable[..., Any] = subprocess.run,
    timeout_seconds: float = 120.0,
) -> Optional[TrackLoudnessMeasurement]:
    """Run FFmpeg EBU R128 loudness analysis on a single audio file without re-encoding."""
    if not os.path.isfile(file_path) or not ffmpeg_executable:
        return None

    cmd = [
        ffmpeg_executable,
        "-hide_banner",
        "-nostats",
        "-i",
        file_path,
        "-af",
        "ebur128=peak=true",
        "-f",
        "null",
        "-",
    ]
    kwargs: dict[str, Any] = {
        "capture_output": True,
        "text": True,
        "encoding": "utf-8",
        "errors": "replace",
        "timeout": max(5.0, float(timeout_seconds)),
    }
    if os.name == "nt":
        kwargs["creationflags"] = getattr(subprocess, "CREATE_NO_WINDOW", 0)

    try:
        completed = runner(cmd, **kwargs)
    except (OSError, subprocess.SubprocessError) as exc:
        logger.warning("FFmpeg ebur128 analysis failed for %s: %s", file_path, exc)
        return None

    returncode = getattr(completed, "returncode", 1)
    stderr_text = str(getattr(completed, "stderr", "") or "")
    if returncode != 0:
        logger.debug("FFmpeg returned exit code %s for %s", returncode, file_path)
        return None

    parsed = parse_ffmpeg_ebur128_output(stderr_text)
    if parsed is None:
        return None

    integrated_lufs, true_peak_dbtp = parsed
    peak_linear = dbtp_to_linear_peak(true_peak_dbtp)
    track_gain_db = compute_replaygain_db(integrated_lufs, target_lufs=target_lufs)
    return TrackLoudnessMeasurement(
        file_path=file_path,
        integrated_lufs=integrated_lufs,
        true_peak_dbtp=true_peak_dbtp,
        peak_linear=peak_linear,
        track_gain_db=track_gain_db,
    )


def has_replaygain_tags(file_path: str) -> bool:
    """Return True when both track and album ReplayGain gain tags already exist."""
    if not os.path.isfile(file_path):
        return False
    ext = os.path.splitext(file_path)[1].lower()
    try:
        if ext == ".mp3":
            try:
                tags = ID3(file_path)
            except ID3NoHeaderError:
                return False
            txxx_descs = {
                str(frame.desc).strip().upper()
                for frame in tags.getall("TXXX")
                if getattr(frame, "text", None)
            }
            return "REPLAYGAIN_TRACK_GAIN" in txxx_descs and "REPLAYGAIN_ALBUM_GAIN" in txxx_descs

        if ext == ".m4a":
            mp4 = MP4(file_path)
            if not mp4.tags:
                return False
            return (
                _MP4_RG_KEYS["REPLAYGAIN_TRACK_GAIN"] in mp4.tags
                and _MP4_RG_KEYS["REPLAYGAIN_ALBUM_GAIN"] in mp4.tags
            )

        if ext in (".flac", ".ogg"):
            audio = MutagenFile(file_path)
            if audio is None or audio.tags is None:
                return False
            upper_keys = {str(key).strip().upper() for key in audio.tags.keys()}
            return "REPLAYGAIN_TRACK_GAIN" in upper_keys and "REPLAYGAIN_ALBUM_GAIN" in upper_keys
    except Exception as exc:
        logger.debug("Failed to inspect ReplayGain tags on %s: %s", file_path, exc)
    return False


def write_replaygain_tags(
    file_path: str,
    track_gain_db: float,
    track_peak: float,
    album_gain_db: float,
    album_peak: float,
) -> bool:
    """Write standard ReplayGain 2.0 metadata tags without altering audio frames."""
    ext = os.path.splitext(file_path)[1].lower()
    if ext not in TAGGABLE_AUDIO_EXTENSIONS or not os.path.isfile(file_path):
        return False

    tag_values = {
        "REPLAYGAIN_TRACK_GAIN": format_replaygain_gain(track_gain_db),
        "REPLAYGAIN_TRACK_PEAK": format_replaygain_peak(track_peak),
        "REPLAYGAIN_ALBUM_GAIN": format_replaygain_gain(album_gain_db),
        "REPLAYGAIN_ALBUM_PEAK": format_replaygain_peak(album_peak),
    }

    try:
        if ext == ".mp3":
            try:
                tags = ID3(file_path)
            except ID3NoHeaderError:
                tags = ID3()
            for desc, value in tag_values.items():
                for existing_key in [
                    key
                    for key in list(tags.keys())
                    if key.upper() == f"TXXX:{desc}"
                ]:
                    del tags[existing_key]
                tags.add(TXXX(encoding=3, desc=desc, text=[value]))
            tags.save(file_path)
            return True

        if ext == ".m4a":
            mp4 = MP4(file_path)
            if mp4.tags is None:
                mp4.add_tags()
            assert mp4.tags is not None
            for desc, value in tag_values.items():
                atom_key = _MP4_RG_KEYS[desc]
                mp4.tags[atom_key] = [MP4FreeForm(value.encode("utf-8"), atomformat=AtomDataType.UTF8)]
            mp4.save()
            return True

        audio = MutagenFile(file_path)
        if audio is None:
            return False
        if audio.tags is None:
            audio.add_tags()
        if audio.tags is None:
            return False
        for desc, value in tag_values.items():
            for existing_key in [
                key
                for key in list(audio.tags.keys())
                if str(key).strip().upper() == desc
            ]:
                if existing_key != desc:
                    del audio.tags[existing_key]
            audio.tags[desc] = [value]
        audio.save()
        return True
    except Exception as exc:
        logger.warning("Failed to write ReplayGain tags to %s: %s", file_path, exc)
        return False


def _collect_taggable_audio_files(album_dir: str) -> list[str]:
    """Return sorted taggable audio files directly inside album_dir."""
    if not os.path.isdir(album_dir):
        return []
    files: list[str] = []
    for entry in sorted(os.listdir(album_dir), key=lambda name: name.lower()):
        full_path = os.path.join(album_dir, entry)
        if os.path.isfile(full_path) and os.path.splitext(entry)[1].lower() in TAGGABLE_AUDIO_EXTENSIONS:
            files.append(full_path)
    return files


def normalize_album_directory(
    album_dir: str,
    ffmpeg_executable: Optional[str] = None,
    target_lufs: float = DEFAULT_TARGET_LUFS,
    skip_if_tagged: bool = False,
    on_track_progress: Optional[Callable[[int, int, str], None]] = None,
    cancel_event: Optional[threading.Event] = None,
    runner: Callable[..., Any] = subprocess.run,
) -> AlbumNormalizationResult:
    """Measure EBU R128 loudness for all tracks in album_dir and write ReplayGain 2.0 tags."""
    audio_files = _collect_taggable_audio_files(album_dir)
    total_files = len(audio_files)
    if total_files == 0:
        return AlbumNormalizationResult(
            album_dir=album_dir,
            total_files=0,
            tagged_files=0,
            skipped_files=0,
            failed_files=0,
        )

    if skip_if_tagged and all(has_replaygain_tags(path) for path in audio_files):
        return AlbumNormalizationResult(
            album_dir=album_dir,
            total_files=total_files,
            tagged_files=0,
            skipped_files=total_files,
            failed_files=0,
        )

    if not ffmpeg_executable:
        return AlbumNormalizationResult(
            album_dir=album_dir,
            total_files=total_files,
            tagged_files=0,
            skipped_files=0,
            failed_files=total_files,
            errors=["FFmpeg wurde nicht gefunden."],
        )

    measurements: list[TrackLoudnessMeasurement] = []
    errors: list[str] = []
    failed_files = 0

    for idx, file_path in enumerate(audio_files, start=1):
        if cancel_event is not None and cancel_event.is_set():
            break
        if on_track_progress is not None:
            on_track_progress(idx, total_files, os.path.basename(file_path))

        measured = analyze_track_loudness(
            file_path=file_path,
            ffmpeg_executable=ffmpeg_executable,
            target_lufs=target_lufs,
            runner=runner,
        )
        if measured is None:
            failed_files += 1
            errors.append(f"Analyse fehlgeschlagen: {os.path.basename(file_path)}")
        else:
            measurements.append(measured)

    if not measurements:
        return AlbumNormalizationResult(
            album_dir=album_dir,
            total_files=total_files,
            tagged_files=0,
            skipped_files=0,
            failed_files=failed_files,
            errors=errors,
        )

    album_lufs, album_peak = compute_album_loudness(measurements)
    album_gain_db = compute_replaygain_db(album_lufs, target_lufs=target_lufs)

    tagged_files = 0
    for measured in measurements:
        if cancel_event is not None and cancel_event.is_set():
            break
        ok = write_replaygain_tags(
            file_path=measured.file_path,
            track_gain_db=measured.track_gain_db,
            track_peak=measured.peak_linear,
            album_gain_db=album_gain_db,
            album_peak=album_peak,
        )
        if ok:
            tagged_files += 1
        else:
            failed_files += 1
            errors.append(f"Tagging fehlgeschlagen: {os.path.basename(measured.file_path)}")

    return AlbumNormalizationResult(
        album_dir=album_dir,
        total_files=total_files,
        tagged_files=tagged_files,
        skipped_files=0,
        failed_files=failed_files,
        album_lufs=album_lufs,
        album_gain_db=album_gain_db,
        album_peak=album_peak,
        errors=errors,
    )


def _is_radio_album_dir(album_dir: str) -> bool:
    """Return True if album.json in album_dir explicitly declares type == 'radio'."""
    manifest_path = os.path.join(album_dir, "album.json")
    if not os.path.isfile(manifest_path):
        return False
    try:
        with open(manifest_path, "r", encoding="utf-8") as handle:
            raw = json.load(handle)
        if isinstance(raw, dict):
            return str(raw.get("type", "album") or "album").strip().lower() == "radio"
    except (OSError, json.JSONDecodeError):
        pass
    return False


def normalize_smb_library(
    library_root: str,
    ffmpeg_executable: Optional[str] = None,
    target_lufs: float = DEFAULT_TARGET_LUFS,
    skip_if_tagged: bool = True,
    on_progress: Optional[Callable[[int, int, str], None]] = None,
    cancel_event: Optional[threading.Event] = None,
    runner: Callable[..., Any] = subprocess.run,
) -> LibraryNormalizationSummary:
    """Scan all album folders under library_root and add missing ReplayGain 2.0 tags."""
    if not library_root or not os.path.isdir(library_root):
        raise FileNotFoundError(f"Bibliotheks-Verzeichnis nicht gefunden: {library_root}")

    album_dirs: list[str] = []
    for entry in sorted(os.listdir(library_root), key=lambda name: name.lower()):
        candidate = os.path.join(library_root, entry)
        if not os.path.isdir(candidate):
            continue
        if _is_radio_album_dir(candidate):
            continue
        if not _collect_taggable_audio_files(candidate):
            continue
        album_dirs.append(candidate)

    total_albums = len(album_dirs)
    processed_albums = 0
    tagged_files = 0
    skipped_files = 0
    failed_files = 0
    errors: list[str] = []

    for index, album_dir in enumerate(album_dirs, start=1):
        if cancel_event is not None and cancel_event.is_set():
            break
        folder_name = os.path.basename(album_dir)
        if on_progress is not None:
            on_progress(index, total_albums, folder_name)

        result = normalize_album_directory(
            album_dir=album_dir,
            ffmpeg_executable=ffmpeg_executable,
            target_lufs=target_lufs,
            skip_if_tagged=skip_if_tagged,
            cancel_event=cancel_event,
            runner=runner,
        )
        processed_albums += 1
        tagged_files += result.tagged_files
        skipped_files += result.skipped_files
        failed_files += result.failed_files
        errors.extend(result.errors)

    return LibraryNormalizationSummary(
        library_root=library_root,
        total_albums=total_albums,
        processed_albums=processed_albums,
        tagged_files=tagged_files,
        skipped_files=skipped_files,
        failed_files=failed_files,
        errors=errors,
    )
