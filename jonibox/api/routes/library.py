"""Music library listing, rescan, multipart upload, and deletion routes."""

import json
import logging
import os
from pathlib import PurePosixPath
import re
import shutil
import tempfile
from typing import Any, Optional
import zipfile

from fastapi import APIRouter, File, Form, HTTPException, UploadFile

from jonibox.library_scanner import Album, LibraryScanner, _parse_bool_flag, parse_radio_stations
from jonibox.state_machine import StateMachine
from jonibox.statistics_manager import STATISTICS_FILENAME

logger = logging.getLogger(__name__)

_INVALID_FILENAME_CHARS_RE = re.compile(r'[<>:"/\\|?*\x00-\x1f]')
_WHITESPACE_RE = re.compile(r"\s+")


def _serialize_album(album: Album) -> dict[str, Any]:
    """Serialize an Album dataclass into an API-friendly JSON structure."""
    folder = os.path.basename(os.path.normpath(album.path))
    stations = [station.to_dict() for station in album.stations]
    return {
        "id": folder,
        "folder": folder,
        "tag_id": album.tag_id,
        "type": album.media_type,
        "media_type": album.media_type,
        "titel": album.titel,
        "interpret": album.interpret,
        "audiobook": album.audiobook,
        "stream_url": album.stream_url,
        "stations": stations,
        "station_count": len(stations) if album.is_radio else 0,
        "saved_track_index": album.saved_track_index,
        "saved_time_pos": album.saved_time_pos,
        "track_count": len(album.files),
        "files": [os.path.basename(track_path) for track_path in album.files],
        "tracks": [track.to_dict() for track in album.tracks],
        "cover": album.cover,
        "has_cover": album.cover is not None,
        "path": album.path,
    }


def _serialize_album_statistics(album: Album, state_machine: StateMachine) -> dict[str, Any]:
    """Serialize an album's playback statistics enriched with library display metadata."""
    folder = os.path.basename(os.path.normpath(album.path))
    stats = state_machine.statistics_manager.get_album_statistics(album).to_dict()
    return {
        "id": folder,
        "folder": folder,
        "type": album.media_type,
        "media_type": album.media_type,
        "audiobook": album.audiobook,
        "station_count": len(album.stations) if album.is_radio else 0,
        "track_count": len(album.files),
        **stats,
    }


def _sanitize_folder_name(raw_name: str, fallback: str) -> str:
    """Sanitize a folder name into a safe single directory segment."""
    cleaned = _INVALID_FILENAME_CHARS_RE.sub("_", str(raw_name))
    cleaned = _WHITESPACE_RE.sub(" ", cleaned).strip(" .")
    if not cleaned or cleaned in (".", ".."):
        cleaned = _INVALID_FILENAME_CHARS_RE.sub("_", str(fallback)).strip(" .")
    if not cleaned or cleaned in (".", ".."):
        return "album"
    return cleaned


def _sanitize_filename(raw_name: Optional[str]) -> str:
    """Extract and validate a safe single file name from an uploaded filename."""
    if not raw_name:
        raise HTTPException(status_code=400, detail="Uploaded file is missing a filename.")
    normalized = raw_name.replace("\\", "/")
    basename = os.path.basename(normalized).strip()
    cleaned = _INVALID_FILENAME_CHARS_RE.sub("_", basename)
    if not cleaned or cleaned in (".", ".."):
        raise HTTPException(status_code=400, detail=f"Invalid uploaded filename: {raw_name!r}")
    return cleaned


def _is_within_directory(base_dir: str, target_path: str) -> bool:
    """Return True when target_path resolves strictly inside base_dir."""
    real_base = os.path.realpath(base_dir)
    real_target = os.path.realpath(target_path)
    try:
        common = os.path.commonpath([real_base, real_target])
    except ValueError:
        return False
    return common == real_base and real_target != real_base


def _safe_extract_zip(zip_path: str, dest_dir: str) -> Optional[str]:
    """Validate and extract a ZIP archive safely into dest_dir, unwrapping a single root."""
    real_dest = os.path.realpath(dest_dir)
    try:
        with zipfile.ZipFile(zip_path, "r") as zf:
            for info in zf.infolist():
                member = info.filename.replace("\\", "/")
                if not member or member.startswith("/"):
                    raise HTTPException(status_code=400, detail="Unsafe absolute path in ZIP archive.")

                # Reject symlinks encoded in Unix file mode bits.
                unix_mode = (info.external_attr >> 16) & 0o170000
                if unix_mode == 0o120000:
                    raise HTTPException(status_code=400, detail="Symbolic links are not allowed in ZIP archive.")

                posix_parts = [part for part in PurePosixPath(member).parts if part not in ("", ".")]
                if not posix_parts:
                    continue
                if any(part == ".." or ":" in part for part in posix_parts):
                    raise HTTPException(status_code=400, detail="Path traversal detected in ZIP archive.")
                if posix_parts[0] == "__MACOSX":
                    continue

                target_path = os.path.join(dest_dir, *posix_parts)
                real_target = os.path.realpath(target_path)
                if os.path.commonpath([real_dest, real_target]) != real_dest:
                    raise HTTPException(status_code=400, detail="Path traversal detected in ZIP archive.")

                if info.is_dir():
                    os.makedirs(target_path, exist_ok=True)
                else:
                    os.makedirs(os.path.dirname(target_path), exist_ok=True)
                    with zf.open(info, "r") as src, open(target_path, "wb") as dst:
                        shutil.copyfileobj(src, dst)
    except zipfile.BadZipFile as exc:
        raise HTTPException(status_code=400, detail=f"Invalid ZIP archive: {exc}") from exc

    entries = [entry for entry in os.listdir(dest_dir) if entry != "__MACOSX"]
    if len(entries) == 1:
        only_entry = os.path.join(dest_dir, entries[0])
        if os.path.isdir(only_entry):
            for child in os.listdir(only_entry):
                shutil.move(os.path.join(only_entry, child), os.path.join(dest_dir, child))
            os.rmdir(only_entry)
            return entries[0]
    return None


def _write_upload_file(upload: UploadFile, target_path: str) -> None:
    """Persist an UploadFile stream to target_path."""
    upload.file.seek(0)
    with open(target_path, "wb") as handle:
        shutil.copyfileobj(upload.file, handle)


def _find_album(library: dict[str, Album], album_id: str) -> Optional[Album]:
    """Find an album by tag_id or by its directory folder name."""
    if album_id in library:
        return library[album_id]
    for album in library.values():
        if os.path.basename(os.path.normpath(album.path)) == album_id:
            return album
    return None


def create_library_router(
    library_scanner: LibraryScanner,
    state_machine: StateMachine,
) -> APIRouter:
    """Create the FastAPI router exposing /api/library endpoints."""
    router = APIRouter(prefix="/api/library", tags=["library"])

    @router.get("")
    def list_library() -> dict[str, Any]:
        albums = sorted(
            library_scanner.get_all_albums().values(),
            key=lambda album: album.titel.lower(),
        )
        return {
            "albums": [_serialize_album(album) for album in albums],
            "count": len(albums),
        }

    @router.get("/statistics")
    def get_library_statistics() -> dict[str, Any]:
        albums = sorted(
            library_scanner.get_all_albums().values(),
            key=lambda album: album.titel.lower(),
        )
        album_entries = [_serialize_album_statistics(album, state_machine) for album in albums]

        total_album_plays = 0
        total_album_completions = 0
        total_listen_seconds = 0.0
        albums_played = 0
        total_track_plays = 0
        total_track_completions = 0
        total_track_skips = 0
        total_track_aborts = 0

        for entry in album_entries:
            a_stats = entry.get("album_stats", {})
            play_cnt = int(a_stats.get("play_count", 0))
            total_album_plays += play_cnt
            if play_cnt > 0:
                albums_played += 1
            is_radio_entry = entry.get("media_type") == "radio"
            if not is_radio_entry:
                total_album_completions += int(a_stats.get("completed_count", 0))
            total_listen_seconds += float(a_stats.get("total_listen_seconds", 0.0))

            if not is_radio_entry:
                for t_stats in entry.get("tracks", {}).values():
                    total_track_plays += int(t_stats.get("play_count", 0))
                    total_track_completions += int(t_stats.get("completed_count", 0))
                    total_track_skips += int(t_stats.get("skipped_count", 0))
                    total_track_aborts += int(t_stats.get("aborted_count", 0))

        return {
            "status": "ok",
            "summary": {
                "total_albums": len(album_entries),
                "albums_played": albums_played,
                "total_album_plays": total_album_plays,
                "total_album_completions": total_album_completions,
                "total_listen_seconds": round(total_listen_seconds, 2),
                "total_track_plays": total_track_plays,
                "total_track_completions": total_track_completions,
                "total_track_skips": total_track_skips,
                "total_track_aborts": total_track_aborts,
            },
            "albums": album_entries,
        }

    @router.get("/{album_id}/statistics")
    def get_album_statistics(album_id: str) -> dict[str, Any]:
        library = library_scanner.get_all_albums()
        album = _find_album(library, album_id)
        if album is None:
            raise HTTPException(status_code=404, detail=f"Album '{album_id}' not found.")
        return _serialize_album_statistics(album, state_machine)

    @router.post("/rescan")
    def rescan_library() -> dict[str, Any]:
        discovered = library_scanner.scan()
        state_machine.on_library_rescanned()
        albums = sorted(discovered.values(), key=lambda album: album.titel.lower())
        return {
            "status": "ok",
            "count": len(albums),
            "albums": [_serialize_album(album) for album in albums],
        }

    @router.post("/upload")
    def upload_album(
        file: Optional[UploadFile] = File(default=None),
        archive: Optional[UploadFile] = File(default=None),
        files: Optional[list[UploadFile]] = File(default=None),
        album_json: Optional[UploadFile] = File(default=None),
        cover: Optional[UploadFile] = File(default=None),
        audio: Optional[list[UploadFile]] = File(default=None),
        tag_id: Optional[str] = Form(default=None),
        titel: Optional[str] = Form(default=None),
        interpret: Optional[str] = Form(default=None),
        folder_name: Optional[str] = Form(default=None),
        audiobook: Optional[bool] = Form(default=None),
    ) -> dict[str, Any]:
        generic_uploads: list[UploadFile] = []
        for single in (file, archive):
            if single is not None:
                generic_uploads.append(single)
        if files:
            generic_uploads.extend(files)

        has_any_upload = bool(generic_uploads or album_json or cover or audio)
        if not has_any_upload:
            raise HTTPException(status_code=400, detail="No album files or archive uploaded.")

        with tempfile.TemporaryDirectory(prefix="jonibox_upload_") as tmpdir:
            stage_dir = os.path.join(tmpdir, "album")
            os.makedirs(stage_dir, exist_ok=True)
            zip_root_folder: Optional[str] = None

            for upload in generic_uploads:
                safe_name = _sanitize_filename(upload.filename)
                if safe_name.lower().endswith(".zip"):
                    zip_path = os.path.join(tmpdir, safe_name)
                    _write_upload_file(upload, zip_path)
                    extracted_root = _safe_extract_zip(zip_path, stage_dir)
                    if extracted_root and not zip_root_folder:
                        zip_root_folder = extracted_root
                else:
                    _write_upload_file(upload, os.path.join(stage_dir, safe_name))

            if album_json is not None:
                _write_upload_file(album_json, os.path.join(stage_dir, "album.json"))

            if cover is not None:
                cover_name = _sanitize_filename(cover.filename)
                ext = os.path.splitext(cover_name)[1].lower()
                target_cover = "cover.png" if ext == ".png" else "cover.jpg"
                _write_upload_file(cover, os.path.join(stage_dir, target_cover))

            if audio:
                for track in audio:
                    track_name = _sanitize_filename(track.filename)
                    _write_upload_file(track, os.path.join(stage_dir, track_name))

            manifest_data: dict[str, Any] = {}
            manifest_path = os.path.join(stage_dir, "album.json")
            if os.path.exists(manifest_path):
                try:
                    with open(manifest_path, "r", encoding="utf-8") as handle:
                        parsed = json.load(handle)
                except (OSError, json.JSONDecodeError) as exc:
                    raise HTTPException(status_code=400, detail=f"Invalid album.json: {exc}") from exc
                if not isinstance(parsed, dict):
                    raise HTTPException(status_code=400, detail="album.json must contain a JSON object.")
                manifest_data = parsed

            resolved_tag_id = str(
                tag_id if tag_id is not None and tag_id.strip() else manifest_data.get("tag_id") or ""
            ).strip()
            if not resolved_tag_id:
                raise HTTPException(status_code=400, detail="Missing tag_id in album.json or form fields.")

            raw_type = str(
                manifest_data.get("type") or manifest_data.get("media_type") or "album"
            ).strip().lower()
            is_radio_upload = raw_type == "radio"

            raw_titel = (
                titel.strip()
                if titel is not None and titel.strip()
                else str(manifest_data.get("titel") or "").strip()
            )
            raw_interpret = (
                interpret.strip()
                if interpret is not None and interpret.strip()
                else str(manifest_data.get("interpret") or "").strip()
            )

            target_folder = _sanitize_folder_name(
                folder_name or zip_root_folder or raw_titel or f"album_{resolved_tag_id}",
                fallback=f"album_{resolved_tag_id}",
            )
            final_titel = raw_titel or target_folder
            final_interpret = raw_interpret or ("Webradio" if is_radio_upload else "Unbekannter Künstler")

            if is_radio_upload:
                radio_stations = parse_radio_stations(
                    manifest_data,
                    default_name=final_titel,
                    default_subtitle=final_interpret,
                )
                if not radio_stations:
                    raise HTTPException(
                        status_code=400,
                        detail="Radio tile requires at least one valid http:// or https:// stream_url.",
                    )
                normalized_manifest = {
                    **manifest_data,
                    "type": "radio",
                    "tag_id": resolved_tag_id,
                    "titel": final_titel,
                    "interpret": final_interpret,
                    "audiobook": False,
                    "stream_url": radio_stations[0].stream_url,
                    "stations": [station.to_dict() for station in radio_stations],
                }
            else:
                audio_files = [
                    entry
                    for entry in os.listdir(stage_dir)
                    if entry.lower().endswith(LibraryScanner.SUPPORTED_AUDIO_EXTENSIONS)
                    and os.path.isfile(os.path.join(stage_dir, entry))
                ]
                if not audio_files:
                    raise HTTPException(status_code=400, detail="No supported audio files found in upload.")

                normalized_manifest = {
                    **manifest_data,
                    "tag_id": resolved_tag_id,
                    "titel": final_titel,
                    "interpret": final_interpret,
                }
                if audiobook is not None:
                    normalized_manifest["audiobook"] = bool(audiobook)
                elif "audiobook" in normalized_manifest:
                    normalized_manifest["audiobook"] = _parse_bool_flag(normalized_manifest["audiobook"])
            with open(manifest_path, "w", encoding="utf-8") as handle:
                json.dump(normalized_manifest, handle, indent=2, ensure_ascii=False)
                handle.write("\n")

            os.makedirs(library_scanner.music_dir, exist_ok=True)
            dest_dir = os.path.join(library_scanner.music_dir, target_folder)
            if not _is_within_directory(library_scanner.music_dir, dest_dir):
                raise HTTPException(status_code=400, detail="Invalid target album directory.")

            state_machine.stop_if_playing_tag(resolved_tag_id)
            existing_stats_path = os.path.join(dest_dir, STATISTICS_FILENAME)
            staged_stats_path = os.path.join(stage_dir, STATISTICS_FILENAME)
            if os.path.isfile(existing_stats_path) and not os.path.exists(staged_stats_path):
                shutil.copy2(existing_stats_path, staged_stats_path)
            if os.path.exists(dest_dir):
                shutil.rmtree(dest_dir)
            shutil.move(stage_dir, dest_dir)

        discovered = library_scanner.scan()
        state_machine.on_library_rescanned()
        album = discovered.get(resolved_tag_id) or library_scanner.get_album(resolved_tag_id)
        if album is None:
            raise HTTPException(status_code=500, detail="Uploaded album could not be indexed.")

        logger.info("Uploaded album '%s' (tag %s) into %s", album.titel, album.tag_id, dest_dir)
        return {
            "status": "ok",
            "album": _serialize_album(album),
        }

    @router.delete("/{album_id}")
    def delete_album(album_id: str) -> dict[str, Any]:
        library = library_scanner.get_all_albums()
        album = _find_album(library, album_id)
        if album is None:
            raise HTTPException(status_code=404, detail=f"Album '{album_id}' not found.")

        if not _is_within_directory(library_scanner.music_dir, album.path):
            raise HTTPException(status_code=400, detail="Refusing to delete directory outside music root.")

        folder_name = os.path.basename(os.path.normpath(album.path))
        state_machine.stop_if_playing_tag(album.tag_id)
        try:
            shutil.rmtree(album.path)
        except OSError as exc:
            raise HTTPException(status_code=500, detail=f"Failed to delete album folder: {exc}") from exc

        library_scanner.scan()
        logger.info("Deleted album '%s' (tag %s)", folder_name, album.tag_id)
        return {
            "status": "ok",
            "deleted_tag_id": album.tag_id,
            "deleted_folder": folder_name,
        }

    return router
