"""Music library listing, editing, cover serving/upload, progress/stats reset, and deletion routes."""

import io
import json
import logging
import os
from pathlib import PurePosixPath
import re
import shutil
import tempfile
from typing import Any, Optional
from urllib.parse import quote
import zipfile

from fastapi import APIRouter, File, Form, Header, HTTPException, UploadFile
from fastapi.responses import FileResponse, JSONResponse, Response
from pydantic import BaseModel

from jonibox.library_scanner import (
    Album,
    LibraryScanner,
    _parse_bool_flag,
    build_album_tracks,
    parse_radio_stations,
)
from jonibox.nfc_utils import normalize_tag_id
from jonibox.state_machine import StateMachine
from jonibox.statistics_manager import STATISTICS_FILENAME

logger = logging.getLogger(__name__)

_INVALID_FILENAME_CHARS_RE = re.compile(r'[<>:"/\\|?*\x00-\x1f]')
_WHITESPACE_RE = re.compile(r"\s+")
_MAX_COVER_UPLOAD_BYTES = 10 * 1024 * 1024
_COVER_TARGET_SIZE = 600


class AlbumUpdateRequest(BaseModel):
    """Partial metadata and NFC tag assignment payload for PATCH /api/library/{id}."""

    titel: Optional[str] = None
    interpret: Optional[str] = None
    audiobook: Optional[bool] = None
    tag_id: Optional[str] = None
    force_reassign: bool = False
    tracks: Optional[list[dict[str, Any]]] = None
    stream_url: Optional[str] = None
    stations: Optional[list[dict[str, Any]]] = None


def _serialize_album(album: Album) -> dict[str, Any]:
    """Serialize an Album dataclass into an API-friendly JSON structure."""
    folder = os.path.basename(os.path.normpath(album.path))
    stations = [station.to_dict() for station in album.stations]
    cover_url: Optional[str] = None
    has_cover = bool(album.cover and os.path.isfile(album.cover))
    if has_cover and album.cover is not None:
        try:
            mtime_ms = int(os.stat(album.cover).st_mtime_ns // 1_000_000)
        except OSError:
            mtime_ms = 0
        cover_url = f"/api/library/{quote(folder, safe='')}/cover?v={mtime_ms}"

    return {
        "id": folder,
        "folder": folder,
        "tag_id": album.tag_id,
        "assigned": album.assigned,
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
        "has_cover": has_cover,
        "cover_url": cover_url,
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


def _read_manifest_dict(album_dir: str) -> dict[str, Any]:
    """Read album.json from album_dir as a dict, raising HTTPException on corrupt JSON."""
    manifest_path = os.path.join(album_dir, "album.json")
    if not os.path.isfile(manifest_path):
        return {}
    try:
        with open(manifest_path, "r", encoding="utf-8") as handle:
            parsed = json.load(handle)
    except (OSError, json.JSONDecodeError) as exc:
        raise HTTPException(status_code=500, detail=f"album.json konnte nicht gelesen werden: {exc}") from exc
    if not isinstance(parsed, dict):
        raise HTTPException(status_code=500, detail="album.json hat ein ungültiges Format.")
    return parsed


def _atomic_write_json(target_path: str, payload: dict[str, Any]) -> None:
    """Atomically write a JSON dictionary to disk using mkstemp + fsync + replace."""
    target_dir = os.path.dirname(os.path.abspath(target_path))
    tmp_path: Optional[str] = None
    try:
        os.makedirs(target_dir, exist_ok=True)
        fd, tmp_path = tempfile.mkstemp(prefix=".album_", suffix=".tmp", dir=target_dir)
        with os.fdopen(fd, "w", encoding="utf-8") as handle:
            json.dump(payload, handle, indent=2, ensure_ascii=False)
            handle.write("\n")
            handle.flush()
            os.fsync(handle.fileno())
        os.replace(tmp_path, target_path)
    except OSError as exc:
        if tmp_path and os.path.exists(tmp_path):
            try:
                os.remove(tmp_path)
            except OSError:
                pass
        raise HTTPException(status_code=500, detail=f"Datei konnte nicht gespeichert werden: {exc}") from exc


def _normalize_uploaded_cover_to_jpeg(raw_bytes: bytes, target_size: int = _COVER_TARGET_SIZE) -> bytes:
    """Decode uploaded image bytes, center-crop to square, and encode as 600x600 RGB JPEG."""
    if not raw_bytes:
        raise HTTPException(status_code=400, detail="Die hochgeladene Bilddatei ist leer.")

    try:
        from PIL import Image, ImageOps

        with Image.open(io.BytesIO(raw_bytes)) as opened:
            transposed = ImageOps.exif_transpose(opened)
            if transposed.mode in ("RGBA", "LA") or (
                transposed.mode == "P" and "transparency" in transposed.info
            ):
                rgba = transposed.convert("RGBA")
                bg = Image.new("RGB", rgba.size, (18, 21, 28))
                bg.paste(rgba, mask=rgba.split()[3])
                rgb_img = bg
            else:
                rgb_img = transposed.convert("RGB")

            width, height = rgb_img.size
            if width <= 0 or height <= 0:
                raise ValueError("Bildabmessungen ungültig.")
            side = min(width, height)
            if width != height:
                left = (width - side) // 2
                top = (height - side) // 2
                rgb_img = rgb_img.crop((left, top, left + side, top + side))

            rgb_img = rgb_img.resize((target_size, target_size), Image.Resampling.LANCZOS)
            out_buf = io.BytesIO()
            rgb_img.save(out_buf, format="JPEG", quality=92, optimize=True)
            return out_buf.getvalue()
    except ImportError:
        pass
    except HTTPException:
        raise
    except Exception as exc:
        raise HTTPException(status_code=400, detail=f"Ungültige Bilddatei: {exc}") from exc

    # Fallback when Pillow is absent (e.g. minimal Raspberry Pi image with pygame only)
    try:
        os.environ.setdefault("SDL_VIDEODRIVER", "dummy")
        os.environ.setdefault("SDL_AUDIODRIVER", "dummy")
        import pygame

        if not pygame.get_init():
            pygame.init()
        surface = pygame.image.load(io.BytesIO(raw_bytes))
        width, height = surface.get_size()
        if width <= 0 or height <= 0:
            raise ValueError("Bildabmessungen ungültig.")
        side = min(width, height)
        if width != height:
            left = (width - side) // 2
            top = (height - side) // 2
            cropped = pygame.Surface((side, side))
            cropped.blit(surface, (0, 0), (left, top, side, side))
            surface = cropped
        scaled = pygame.transform.smoothscale(surface, (target_size, target_size))
        with tempfile.NamedTemporaryFile(suffix=".jpg", delete=False) as tmp:
            tmp_jpg = tmp.name
        try:
            pygame.image.save(scaled, tmp_jpg)
            with open(tmp_jpg, "rb") as handle:
                return handle.read()
        finally:
            if os.path.exists(tmp_jpg):
                os.remove(tmp_jpg)
    except Exception as exc:
        raise HTTPException(status_code=400, detail=f"Cover-Bild konnte nicht verarbeitet werden: {exc}") from exc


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


def create_library_router(
    library_scanner: LibraryScanner,
    state_machine: StateMachine,
) -> APIRouter:
    """Create the FastAPI router exposing /api/library endpoints."""
    router = APIRouter(prefix="/api/library", tags=["library"])

    @router.get("")
    def list_library() -> dict[str, Any]:
        albums = sorted(
            library_scanner.get_library_entries(),
            key=lambda album: album.titel.lower(),
        )
        return {
            "albums": [_serialize_album(album) for album in albums],
            "count": len(albums),
        }

    @router.get("/statistics")
    def get_library_statistics() -> dict[str, Any]:
        albums = sorted(
            library_scanner.get_library_entries(),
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

    @router.post("/rescan")
    def rescan_library() -> dict[str, Any]:
        library_scanner.scan()
        state_machine.on_library_rescanned()
        albums = sorted(
            library_scanner.get_library_entries(),
            key=lambda album: album.titel.lower(),
        )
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
                    try:
                        extracted_root = _safe_extract_zip(zip_path, stage_dir)
                    finally:
                        try:
                            os.unlink(zip_path)
                        except OSError:
                            pass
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

            raw_tag = (
                tag_id.strip()
                if tag_id is not None and tag_id.strip()
                else str(manifest_data.get("tag_id") or "").strip()
            )
            resolved_tag_id = normalize_tag_id(raw_tag)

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

            audio_files: list[str] = []
            if not is_radio_upload:
                audio_files = sorted(
                    entry
                    for entry in os.listdir(stage_dir)
                    if entry.lower().endswith(LibraryScanner.SUPPORTED_AUDIO_EXTENSIONS)
                    and os.path.isfile(os.path.join(stage_dir, entry))
                )
                if not audio_files:
                    raise HTTPException(status_code=400, detail="No supported audio files found in upload.")

            fallback_name = (
                f"album_{resolved_tag_id}"
                if resolved_tag_id
                else (
                    os.path.splitext(audio_files[0])[0]
                    if audio_files
                    else ("webradio" if is_radio_upload else "unassigned_album")
                )
            )
            target_folder = _sanitize_folder_name(
                folder_name or zip_root_folder or raw_titel or fallback_name,
                fallback=fallback_name,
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

            if resolved_tag_id:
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
        album = (
            (discovered.get(resolved_tag_id) if resolved_tag_id else None)
            or library_scanner.find_album(target_folder)
        )
        if album is None:
            raise HTTPException(status_code=500, detail="Uploaded album could not be indexed.")

        logger.info(
            "Uploaded album '%s' (tag %s) into %s",
            album.titel,
            album.tag_id or "<unassigned>",
            dest_dir,
        )
        return {
            "status": "ok",
            "album": _serialize_album(album),
        }

    @router.get("/{album_id}/statistics")
    def get_album_statistics(album_id: str) -> dict[str, Any]:
        album = library_scanner.find_album(album_id)
        if album is None:
            raise HTTPException(status_code=404, detail=f"Album '{album_id}' not found.")
        return _serialize_album_statistics(album, state_machine)

    @router.get("/{album_id}/cover")
    def get_album_cover(
        album_id: str,
        if_none_match: Optional[str] = Header(default=None),
    ) -> Response:
        album = library_scanner.find_album(album_id)
        if album is None or not album.cover or not os.path.isfile(album.cover):
            raise HTTPException(status_code=404, detail="Cover-Bild nicht gefunden.")
        if not _is_within_directory(library_scanner.music_dir, album.cover):
            raise HTTPException(status_code=400, detail="Ungültiger Cover-Pfad.")

        stat_res = os.stat(album.cover)
        etag = f'"{stat_res.st_size}-{stat_res.st_mtime_ns}"'
        if if_none_match and if_none_match.strip() == etag:
            return Response(
                status_code=304,
                headers={
                    "ETag": etag,
                    "Cache-Control": "private, max-age=60, must-revalidate",
                },
            )

        ext = os.path.splitext(album.cover)[1].lower()
        media_type = "image/png" if ext == ".png" else "image/jpeg"
        return FileResponse(
            album.cover,
            media_type=media_type,
            headers={
                "ETag": etag,
                "Cache-Control": "private, max-age=60, must-revalidate",
            },
        )

    @router.patch("/{album_id}")
    def update_album(album_id: str, payload: AlbumUpdateRequest) -> Response:
        album = library_scanner.find_album(album_id)
        if album is None:
            raise HTTPException(status_code=404, detail=f"Album '{album_id}' not found.")
        if not _is_within_directory(library_scanner.music_dir, album.path):
            raise HTTPException(status_code=400, detail="Refusing to edit directory outside music root.")

        folder_name = os.path.basename(os.path.normpath(album.path))
        old_tag_id = album.tag_id
        manifest = _read_manifest_dict(album.path)

        new_tag_id = old_tag_id
        if payload.tag_id is not None:
            new_tag_id = normalize_tag_id(payload.tag_id)
            if new_tag_id:
                conflict = library_scanner.get_album(new_tag_id)
                if (
                    conflict is not None
                    and os.path.normpath(conflict.path) != os.path.normpath(album.path)
                ):
                    conflict_folder = os.path.basename(os.path.normpath(conflict.path))
                    if not payload.force_reassign:
                        return JSONResponse(
                            status_code=409,
                            content={
                                "detail": f"Kachel „{new_tag_id}“ ist bereits „{conflict.titel}“ zugewiesen.",
                                "code": "tag_conflict",
                                "tag_id": new_tag_id,
                                "conflict_id": conflict_folder,
                                "conflict_titel": conflict.titel,
                                "conflict_interpret": conflict.interpret,
                            },
                        )

                    conflict_manifest_path = os.path.join(conflict.path, "album.json")
                    conflict_manifest = _read_manifest_dict(conflict.path)
                    conflict_manifest["tag_id"] = ""
                    _atomic_write_json(conflict_manifest_path, conflict_manifest)
                    state_machine.on_album_edited(
                        conflict.path,
                        old_tag_id=conflict.tag_id,
                        updated_album=None,
                    )

        if payload.titel is not None:
            clean_titel = payload.titel.strip()
            if not clean_titel:
                raise HTTPException(status_code=400, detail="Der Titel darf nicht leer sein.")
            manifest["titel"] = clean_titel
        else:
            manifest.setdefault("titel", album.titel)

        if payload.interpret is not None:
            fallback_artist = "Webradio" if album.is_radio else "Unbekannter Künstler"
            manifest["interpret"] = payload.interpret.strip() or fallback_artist
        else:
            manifest.setdefault("interpret", album.interpret)

        if payload.tag_id is not None:
            manifest["tag_id"] = new_tag_id
        else:
            manifest["tag_id"] = old_tag_id

        if album.is_radio:
            manifest["type"] = "radio"
            manifest["audiobook"] = False
            if payload.stations is not None or payload.stream_url is not None:
                candidate_data: dict[str, Any] = {
                    "stations": payload.stations if payload.stations is not None else [],
                    "stream_url": (
                        payload.stream_url.strip()
                        if payload.stream_url is not None
                        else (album.stream_url or "")
                    ),
                }
                parsed_stations = parse_radio_stations(
                    candidate_data,
                    default_name=str(manifest.get("titel") or album.titel),
                    default_subtitle=str(manifest.get("interpret") or album.interpret),
                )
                if not parsed_stations:
                    raise HTTPException(
                        status_code=400,
                        detail="Radio-Kachel benötigt mindestens eine gültige http://- oder https://-Stream-URL.",
                    )
                manifest["stream_url"] = parsed_stations[0].stream_url
                manifest["stations"] = [station.to_dict() for station in parsed_stations]
        else:
            if payload.audiobook is not None:
                manifest["audiobook"] = bool(payload.audiobook)
            else:
                manifest["audiobook"] = bool(album.audiobook)
            if payload.tracks is not None:
                normalized_tracks = build_album_tracks(album.files, payload.tracks)
                manifest["tracks"] = [track.to_dict() for track in normalized_tracks]

        manifest_path = os.path.join(album.path, "album.json")
        _atomic_write_json(manifest_path, manifest)

        library_scanner.scan()
        updated_album = library_scanner.find_album(folder_name)
        if updated_album is None:
            raise HTTPException(status_code=500, detail="Aktualisiertes Album konnte nicht eingelesen werden.")

        state_machine.on_album_edited(
            album.path,
            old_tag_id=old_tag_id,
            updated_album=updated_album,
        )
        logger.info(
            "Updated album '%s' (tag: %s -> %s)",
            updated_album.titel,
            old_tag_id or "<unassigned>",
            updated_album.tag_id or "<unassigned>",
        )
        return JSONResponse(
            status_code=200,
            content={"status": "ok", "album": _serialize_album(updated_album)},
        )

    @router.put("/{album_id}/cover")
    async def upload_album_cover(
        album_id: str,
        file: Optional[UploadFile] = File(default=None),
        cover: Optional[UploadFile] = File(default=None),
    ) -> dict[str, Any]:
        album = library_scanner.find_album(album_id)
        if album is None:
            raise HTTPException(status_code=404, detail=f"Album '{album_id}' not found.")
        if not _is_within_directory(library_scanner.music_dir, album.path):
            raise HTTPException(status_code=400, detail="Refusing to edit directory outside music root.")

        upload = file or cover
        if upload is None:
            raise HTTPException(status_code=400, detail="Keine Cover-Bilddatei hochgeladen.")

        raw_bytes = await upload.read(_MAX_COVER_UPLOAD_BYTES + 1)
        if len(raw_bytes) > _MAX_COVER_UPLOAD_BYTES:
            raise HTTPException(status_code=413, detail="Cover-Bild darf maximal 10 MB groß sein.")

        jpeg_bytes = _normalize_uploaded_cover_to_jpeg(raw_bytes)
        dest_cover = os.path.join(album.path, "cover.jpg")
        previous_mtime_ns = 0
        if os.path.isfile(dest_cover):
            try:
                previous_mtime_ns = os.stat(dest_cover).st_mtime_ns
            except OSError:
                previous_mtime_ns = 0

        tmp_path: Optional[str] = None
        try:
            fd, tmp_path = tempfile.mkstemp(prefix=".cover_", suffix=".tmp", dir=album.path)
            with os.fdopen(fd, "wb") as handle:
                handle.write(jpeg_bytes)
                handle.flush()
                os.fsync(handle.fileno())
            os.replace(tmp_path, dest_cover)
        except OSError as exc:
            if tmp_path and os.path.exists(tmp_path):
                try:
                    os.remove(tmp_path)
                except OSError:
                    pass
            raise HTTPException(status_code=500, detail=f"Cover konnte nicht gespeichert werden: {exc}") from exc

        # Ensure mtime strictly advances so ETag and AmbientThemeCache invalidate immediately.
        try:
            st = os.stat(dest_cover)
            if previous_mtime_ns > 0 and st.st_mtime_ns <= previous_mtime_ns:
                os.utime(dest_cover, ns=(st.st_atime_ns, previous_mtime_ns + 1_000_000))
        except OSError:
            pass

        stale_png = os.path.join(album.path, "cover.png")
        if os.path.isfile(stale_png):
            try:
                os.remove(stale_png)
            except OSError:
                pass

        folder_name = os.path.basename(os.path.normpath(album.path))
        library_scanner.scan()
        updated_album = library_scanner.find_album(folder_name)
        if updated_album is None:
            raise HTTPException(status_code=500, detail="Aktualisiertes Album konnte nicht eingelesen werden.")

        state_machine.on_album_edited(
            album.path,
            old_tag_id=album.tag_id,
            updated_album=updated_album,
        )
        return {"status": "ok", "album": _serialize_album(updated_album)}

    @router.post("/{album_id}/reset-progress")
    def reset_album_progress(album_id: str) -> dict[str, Any]:
        album = library_scanner.find_album(album_id)
        if album is None:
            raise HTTPException(status_code=404, detail=f"Album '{album_id}' not found.")
        if not _is_within_directory(library_scanner.music_dir, album.path):
            raise HTTPException(status_code=400, detail="Refusing to edit directory outside music root.")

        manifest_path = os.path.join(album.path, "album.json")
        manifest = _read_manifest_dict(album.path)
        manifest["saved_track_index"] = 0
        manifest["saved_time_pos"] = 0.0
        _atomic_write_json(manifest_path, manifest)

        folder_name = os.path.basename(os.path.normpath(album.path))
        library_scanner.scan()
        updated_album = library_scanner.find_album(folder_name)
        if updated_album is None:
            raise HTTPException(status_code=500, detail="Aktualisiertes Album konnte nicht eingelesen werden.")

        state_machine.reset_album_progress(album.path)
        logger.info("Reset saved progress for album '%s'.", updated_album.titel)
        return {"status": "ok", "album": _serialize_album(updated_album)}

    @router.post("/{album_id}/reset-statistics")
    def reset_album_statistics(album_id: str) -> dict[str, Any]:
        album = library_scanner.find_album(album_id)
        if album is None:
            raise HTTPException(status_code=404, detail=f"Album '{album_id}' not found.")
        if not _is_within_directory(library_scanner.music_dir, album.path):
            raise HTTPException(status_code=400, detail="Refusing to edit directory outside music root.")

        if not state_machine.statistics_manager.reset_album_statistics(album):
            raise HTTPException(status_code=500, detail="Statistik konnte nicht zurückgesetzt werden.")
        return {
            "status": "ok",
            "statistics": _serialize_album_statistics(album, state_machine),
        }

    @router.delete("/{album_id}")
    def delete_album(album_id: str) -> dict[str, Any]:
        album = library_scanner.find_album(album_id)
        if album is None:
            raise HTTPException(status_code=404, detail=f"Album '{album_id}' not found.")

        if not _is_within_directory(library_scanner.music_dir, album.path):
            raise HTTPException(status_code=400, detail="Refusing to delete directory outside music root.")

        folder_name = os.path.basename(os.path.normpath(album.path))
        if album.tag_id:
            state_machine.stop_if_playing_tag(album.tag_id)
        else:
            state_machine.on_album_edited(album.path, old_tag_id="", updated_album=None)
        try:
            shutil.rmtree(album.path)
        except OSError as exc:
            raise HTTPException(status_code=500, detail=f"Failed to delete album folder: {exc}") from exc

        library_scanner.scan()
        logger.info("Deleted album '%s' (tag %s)", folder_name, album.tag_id or "<unassigned>")
        return {
            "status": "ok",
            "deleted_tag_id": album.tag_id,
            "deleted_folder": folder_name,
        }

    return router
