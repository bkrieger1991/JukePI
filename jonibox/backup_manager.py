"""Lean local metadata & state snapshot backup and restore manager."""

from dataclasses import asdict, dataclass, field
from datetime import datetime
import json
import logging
import os
import shutil
import socket
import tempfile
from typing import Any, Optional
import zipfile

from jonibox.alarm_manager import AlarmManager
from jonibox.config_manager import ConfigManager, JoniBoxConfig
from jonibox.library_scanner import LibraryScanner

logger = logging.getLogger(__name__)

SNAPSHOT_SCHEMA_VERSION = 1
MAX_RESTORE_UPLOAD_BYTES = 50 * 1024 * 1024
MASCOT_FILENAMES: tuple[str, ...] = (
    "idle_mascot_day.jpg",
    "idle_mascot_evening.jpg",
    "idle_mascot.jpg",
    "bedtime_mascot.jpg",
)
_UNCOMPRESSED_EXTENSIONS: tuple[str, ...] = (".jpg", ".jpeg", ".png", ".webp")


def _atomic_write_bytes(target_path: str, data: bytes) -> None:
    """Write raw bytes to target_path atomically via a same-directory temp file."""
    parent_dir = os.path.dirname(os.path.abspath(target_path))
    os.makedirs(parent_dir, exist_ok=True)
    fd, tmp_path = tempfile.mkstemp(prefix=".jonibox_restore_", dir=parent_dir)
    try:
        with os.fdopen(fd, "wb") as handle:
            handle.write(data)
            handle.flush()
            os.fsync(handle.fileno())
        os.replace(tmp_path, target_path)
    finally:
        if os.path.exists(tmp_path):
            try:
                os.unlink(tmp_path)
            except OSError:
                pass


def _sanitize_zip_member(member_name: str) -> str:
    """Validate and normalize a ZIP member path, rejecting path traversal."""
    normalized = str(member_name or "").replace("\\", "/").strip("/")
    if not normalized:
        raise ValueError("Leerer ZIP-Eintrag im Snapshot.")
    parts = normalized.split("/")
    for part in parts:
        if not part or part in (".", "..") or ":" in part:
            raise ValueError(f"Ungültiger Pfad im Snapshot: {member_name}")
    return normalized


def _is_valid_cover_name(filename: str) -> bool:
    """Return True if filename is an allowed cover art filename."""
    lower = filename.lower()
    return lower in ("cover.jpg", "cover.jpeg", "cover.png", "folder.jpg")


@dataclass
class BackupResult:
    """Metadata describing a created snapshot archive."""

    file_path: str
    filename: str
    album_count: int
    audio_file_count: int
    mascot_count: int
    include_secrets: bool


@dataclass
class RestoreSummary:
    """Structured preview or execution result of a snapshot restore operation."""

    dry_run: bool
    snapshot_meta: dict[str, Any] = field(default_factory=dict)
    config: dict[str, Any] = field(default_factory=dict)
    alarms: dict[str, Any] = field(default_factory=dict)
    matched_albums: list[dict[str, Any]] = field(default_factory=list)
    radio_tiles: list[dict[str, Any]] = field(default_factory=list)
    missing_audio_albums: list[dict[str, Any]] = field(default_factory=list)
    mascots: list[str] = field(default_factory=list)
    restored: dict[str, Any] = field(default_factory=dict)

    def to_dict(self) -> dict[str, Any]:
        """Serialize RestoreSummary into a JSON-compatible dictionary."""
        return asdict(self)


class BackupManager:
    """Creates and restores compact metadata & state snapshots without audio blobs."""

    def __init__(
        self,
        config_manager: ConfigManager,
        alarm_manager: AlarmManager,
        library_scanner: LibraryScanner,
        state_machine: Optional[Any] = None,
    ) -> None:
        self.config_manager: ConfigManager = config_manager
        self.alarm_manager: AlarmManager = alarm_manager
        self.library_scanner: LibraryScanner = library_scanner
        self.state_machine: Optional[Any] = state_machine

    def create_snapshot_file(self, include_secrets: bool = False) -> BackupResult:
        """Build a compact snapshot ZIP in a temporary file and return its metadata."""
        now = datetime.now()
        filename = f"jonibox-snapshot-{now.strftime('%Y-%m-%d_%H%M')}.zip"
        fd, tmp_path = tempfile.mkstemp(prefix="jonibox_snapshot_", suffix=".zip")
        os.close(fd)

        try:
            config = self.config_manager.get_config()
            config_dict = config.to_dict()
            redacted_fields: list[str] = []
            if not include_secrets:
                if isinstance(config_dict.get("network"), dict):
                    if config_dict["network"].get("api_token"):
                        redacted_fields.append("network.api_token")
                    config_dict["network"]["api_token"] = ""

            snapshot_meta = {
                "schema_version": SNAPSHOT_SCHEMA_VERSION,
                "created_at": now.isoformat(timespec="seconds"),
                "device_name": config.device_name,
                "pi_hostname": socket.gethostname(),
                "include_secrets": bool(include_secrets),
                "redacted_fields": redacted_fields,
            }

            alarms_payload = self._read_alarms_payload()
            manifest_albums: list[dict[str, Any]] = []
            total_audio_files = 0
            mascot_count = 0

            with zipfile.ZipFile(tmp_path, "w") as zf:
                zf.writestr(
                    "snapshot_meta.json",
                    json.dumps(snapshot_meta, indent=2, ensure_ascii=False),
                    compress_type=zipfile.ZIP_DEFLATED,
                )
                zf.writestr(
                    "config.json",
                    json.dumps(config_dict, indent=2, ensure_ascii=False),
                    compress_type=zipfile.ZIP_DEFLATED,
                )
                zf.writestr(
                    "alarms.json",
                    json.dumps(alarms_payload, indent=2, ensure_ascii=False),
                    compress_type=zipfile.ZIP_DEFLATED,
                )

                music_dir = self.library_scanner.music_dir
                if os.path.isdir(music_dir):
                    for root, dirs, files in os.walk(music_dir):
                        dirs.sort()
                        if "album.json" not in files:
                            continue

                        rel_folder = os.path.relpath(root, music_dir).replace("\\", "/")
                        if rel_folder == ".":
                            continue

                        album_meta = self._read_json_safe(os.path.join(root, "album.json")) or {}
                        media_type = str(
                            album_meta.get("type") or album_meta.get("media_type") or "album"
                        ).strip().lower()
                        titel = str(album_meta.get("titel") or os.path.basename(root))
                        tag_id = str(album_meta.get("tag_id") or "")

                        # Write album.json
                        zf.write(
                            os.path.join(root, "album.json"),
                            arcname=f"library/{rel_folder}/album.json",
                            compress_type=zipfile.ZIP_DEFLATED,
                        )

                        # Write statistics.json if present
                        stats_path = os.path.join(root, "statistics.json")
                        if os.path.isfile(stats_path):
                            zf.write(
                                stats_path,
                                arcname=f"library/{rel_folder}/statistics.json",
                                compress_type=zipfile.ZIP_DEFLATED,
                            )

                        # Write cover image if present (stored uncompressed for Pi CPU efficiency)
                        cover_path = self._find_cover_file(root, files)
                        if cover_path is not None:
                            cover_ext = os.path.splitext(cover_path)[1].lower()
                            target_cover_name = "cover.jpg" if cover_ext in (".jpg", ".jpeg") else os.path.basename(cover_path)
                            compress = (
                                zipfile.ZIP_STORED
                                if cover_ext in _UNCOMPRESSED_EXTENSIONS
                                else zipfile.ZIP_DEFLATED
                            )
                            zf.write(
                                cover_path,
                                arcname=f"library/{rel_folder}/{target_cover_name}",
                                compress_type=compress,
                            )

                        # Record audio file inventory in manifest.json without archiving audio bytes
                        audio_entries: list[dict[str, Any]] = []
                        for fname in sorted(files):
                            if fname.lower().endswith(LibraryScanner.SUPPORTED_AUDIO_EXTENSIONS):
                                full_audio = os.path.join(root, fname)
                                try:
                                    st = os.stat(full_audio)
                                    audio_entries.append(
                                        {
                                            "relative_path": fname,
                                            "size_bytes": int(st.st_size),
                                            "mtime_epoch": round(float(st.st_mtime), 3),
                                        }
                                    )
                                except OSError:
                                    continue

                        total_audio_files += len(audio_entries)
                        manifest_albums.append(
                            {
                                "folder": rel_folder,
                                "media_type": media_type,
                                "titel": titel,
                                "tag_id": tag_id,
                                "audio_files": audio_entries,
                            }
                        )

                    # Include custom mascot illustrations if present
                    mascot_dirs = [music_dir]
                    cfg_dir = os.path.dirname(os.path.abspath(self.config_manager.config_path))
                    if cfg_dir not in mascot_dirs:
                        mascot_dirs.append(cfg_dir)

                    seen_mascots: set[str] = set()
                    for m_dir in mascot_dirs:
                        for m_name in MASCOT_FILENAMES:
                            if m_name in seen_mascots:
                                continue
                            m_path = os.path.join(m_dir, m_name)
                            if os.path.isfile(m_path):
                                seen_mascots.add(m_name)
                                mascot_count += 1
                                zf.write(
                                    m_path,
                                    arcname=f"mascots/{m_name}",
                                    compress_type=zipfile.ZIP_STORED,
                                )

                manifest_payload = {
                    "schema_version": SNAPSHOT_SCHEMA_VERSION,
                    "generated_at": now.isoformat(timespec="seconds"),
                    "album_count": len(manifest_albums),
                    "total_audio_files": total_audio_files,
                    "albums": manifest_albums,
                }
                zf.writestr(
                    "manifest.json",
                    json.dumps(manifest_payload, indent=2, ensure_ascii=False),
                    compress_type=zipfile.ZIP_DEFLATED,
                )

            return BackupResult(
                file_path=tmp_path,
                filename=filename,
                album_count=len(manifest_albums),
                audio_file_count=total_audio_files,
                mascot_count=mascot_count,
                include_secrets=include_secrets,
            )
        except Exception:
            if os.path.exists(tmp_path):
                try:
                    os.unlink(tmp_path)
                except OSError:
                    pass
            raise

    def restore_snapshot(
        self,
        zip_path: str,
        *,
        restore_config: bool = True,
        restore_alarms: bool = True,
        restore_library_metadata: bool = True,
        restore_statistics: bool = True,
        dry_run: bool = False,
    ) -> RestoreSummary:
        """Preview or apply a snapshot ZIP restore selectively and atomically."""
        if not os.path.isfile(zip_path):
            raise ValueError("Snapshot-Datei wurde nicht gefunden.")

        try:
            zf_ctx = zipfile.ZipFile(zip_path, "r")
        except zipfile.BadZipFile as exc:
            raise ValueError("Die hochgeladene Datei ist kein gültiges ZIP-Archiv.") from exc

        with zf_ctx as zf:
            members: dict[str, zipfile.ZipInfo] = {}
            for info in zf.infolist():
                if info.is_dir():
                    continue
                clean_name = _sanitize_zip_member(info.filename)
                members[clean_name] = info

            has_known_content = any(
                name in members
                for name in ("snapshot_meta.json", "config.json", "alarms.json", "manifest.json")
            ) or any(name.startswith("library/") for name in members)
            if not has_known_content:
                raise ValueError("Das ZIP-Archiv enthält keinen gültigen JoniBox-Snapshot.")

            snapshot_meta = self._read_zip_json(zf, members, "snapshot_meta.json") or {}
            manifest = self._read_zip_json(zf, members, "manifest.json") or {}
            manifest_audio_counts: dict[str, int] = {}
            for entry in manifest.get("albums", []) if isinstance(manifest.get("albums"), list) else []:
                if isinstance(entry, dict) and entry.get("folder"):
                    audio_list = entry.get("audio_files")
                    manifest_audio_counts[str(entry["folder"])] = len(audio_list) if isinstance(audio_list, list) else 0

            # 1. Inspect & optionally restore config.json
            config_summary = self._handle_config_restore(
                zf=zf,
                members=members,
                restore_config=restore_config,
                dry_run=dry_run,
            )

            # 2. Inspect & optionally restore alarms.json
            alarms_summary = self._handle_alarms_restore(
                zf=zf,
                members=members,
                restore_alarms=restore_alarms,
                dry_run=dry_run,
            )

            # 3. Inspect & optionally restore library/<folder>/ and mascots/
            library_folders: dict[str, dict[str, str]] = {}
            mascot_members: list[tuple[str, str]] = []
            for clean_name in sorted(members.keys()):
                if clean_name.startswith("library/"):
                    rel_part = clean_name[len("library/"):]
                    if "/" not in rel_part:
                        continue
                    folder_part, file_part = rel_part.rsplit("/", 1)
                    if not folder_part or not file_part:
                        continue
                    library_folders.setdefault(folder_part, {})[file_part] = clean_name
                elif clean_name.startswith("mascots/"):
                    m_name = clean_name[len("mascots/"):]
                    if "/" not in m_name and m_name.lower().endswith((".jpg", ".jpeg", ".png")):
                        mascot_members.append((m_name, clean_name))

            music_dir = self.library_scanner.music_dir
            matched_albums: list[dict[str, Any]] = []
            radio_tiles: list[dict[str, Any]] = []
            missing_audio_albums: list[dict[str, Any]] = []
            restored_albums_count = 0
            restored_radio_count = 0
            restored_stats_count = 0
            restored_mascots_count = 0

            for folder in sorted(library_folders.keys()):
                files_map = library_folders[folder]
                target_dir = os.path.join(music_dir, *folder.split("/"))
                exists_on_disk = os.path.isdir(target_dir)

                album_json_bytes: Optional[bytes] = None
                album_data: dict[str, Any] = {}
                if "album.json" in files_map:
                    album_json_bytes = zf.read(files_map["album.json"])
                    try:
                        parsed = json.loads(album_json_bytes.decode("utf-8"))
                        if isinstance(parsed, dict):
                            album_data = parsed
                    except (UnicodeDecodeError, json.JSONDecodeError) as exc:
                        raise ValueError(f"Ungültige album.json im Snapshot ({folder}): {exc}") from exc

                media_type = str(
                    album_data.get("type") or album_data.get("media_type") or "album"
                ).strip().lower()
                is_radio = media_type == "radio"
                titel = str(album_data.get("titel") or os.path.basename(folder))
                tag_id = str(album_data.get("tag_id") or "")
                cover_key = next((k for k in files_map if _is_valid_cover_name(k)), None)
                has_cover = cover_key is not None
                has_stats = "statistics.json" in files_map

                if is_radio:
                    radio_tiles.append(
                        {
                            "folder": folder,
                            "titel": titel,
                            "tag_id": tag_id,
                            "exists_on_disk": exists_on_disk,
                            "has_cover": has_cover,
                            "has_statistics": has_stats,
                        }
                    )
                    if not dry_run and restore_library_metadata:
                        os.makedirs(target_dir, exist_ok=True)
                        exists_on_disk = True
                        if album_json_bytes is not None:
                            _atomic_write_bytes(os.path.join(target_dir, "album.json"), album_json_bytes)
                        if cover_key is not None:
                            _atomic_write_bytes(
                                os.path.join(target_dir, cover_key),
                                zf.read(files_map[cover_key]),
                            )
                        restored_radio_count += 1
                elif exists_on_disk:
                    matched_albums.append(
                        {
                            "folder": folder,
                            "titel": titel,
                            "tag_id": tag_id,
                            "has_cover": has_cover,
                            "has_statistics": has_stats,
                        }
                    )
                    if not dry_run and restore_library_metadata:
                        if album_json_bytes is not None:
                            _atomic_write_bytes(os.path.join(target_dir, "album.json"), album_json_bytes)
                        if cover_key is not None:
                            _atomic_write_bytes(
                                os.path.join(target_dir, cover_key),
                                zf.read(files_map[cover_key]),
                            )
                        restored_albums_count += 1
                else:
                    missing_audio_albums.append(
                        {
                            "folder": folder,
                            "titel": titel,
                            "tag_id": tag_id,
                            "expected_audio_files": manifest_audio_counts.get(folder, 0),
                        }
                    )

                if has_stats and not dry_run and restore_statistics and os.path.isdir(target_dir):
                    stats_bytes = zf.read(files_map["statistics.json"])
                    try:
                        parsed_stats = json.loads(stats_bytes.decode("utf-8"))
                        if not isinstance(parsed_stats, dict):
                            raise ValueError("statistics.json muss ein JSON-Objekt sein.")
                    except (UnicodeDecodeError, json.JSONDecodeError, ValueError) as exc:
                        raise ValueError(f"Ungültige statistics.json im Snapshot ({folder}): {exc}") from exc
                    _atomic_write_bytes(os.path.join(target_dir, "statistics.json"), stats_bytes)
                    restored_stats_count += 1

            mascot_names = [m_name for m_name, _ in mascot_members]
            if not dry_run and restore_library_metadata and mascot_members:
                os.makedirs(music_dir, exist_ok=True)
                for m_name, zip_key in mascot_members:
                    _atomic_write_bytes(os.path.join(music_dir, m_name), zf.read(zip_key))
                    restored_mascots_count += 1

            if not dry_run and (restore_library_metadata or restore_statistics):
                self.library_scanner.scan()

            restored_info = {}
            if not dry_run:
                restored_info = {
                    "config": bool(config_summary.get("applied")),
                    "alarms": bool(alarms_summary.get("applied")),
                    "albums": restored_albums_count,
                    "radio_tiles": restored_radio_count,
                    "statistics": restored_stats_count,
                    "mascots": restored_mascots_count,
                }

            return RestoreSummary(
                dry_run=dry_run,
                snapshot_meta=snapshot_meta,
                config=config_summary,
                alarms=alarms_summary,
                matched_albums=matched_albums,
                radio_tiles=radio_tiles,
                missing_audio_albums=missing_audio_albums,
                mascots=mascot_names,
                restored=restored_info,
            )

    def _read_alarms_payload(self) -> dict[str, Any]:
        """Return the current alarms.json payload from disk or AlarmManager."""
        alarms_file = self.alarm_manager.alarms_file
        if os.path.isfile(alarms_file):
            loaded = self._read_json_safe(alarms_file)
            if isinstance(loaded, dict):
                return loaded
        return {
            "version": 1,
            "alarms": [alarm.to_dict() for alarm in self.alarm_manager.list_alarms()],
        }

    def _read_json_safe(self, path: str) -> Optional[dict[str, Any]]:
        """Read a JSON object from disk, returning None on error."""
        try:
            with open(path, "r", encoding="utf-8") as handle:
                data = json.load(handle)
            return data if isinstance(data, dict) else None
        except (OSError, json.JSONDecodeError):
            return None

    def _read_zip_json(
        self,
        zf: zipfile.ZipFile,
        members: dict[str, zipfile.ZipInfo],
        name: str,
    ) -> Optional[dict[str, Any]]:
        """Read and parse a JSON object from a ZIP archive member."""
        if name not in members:
            return None
        try:
            raw = zf.read(members[name]).decode("utf-8")
            parsed = json.loads(raw)
        except (UnicodeDecodeError, json.JSONDecodeError) as exc:
            raise ValueError(f"Ungültige JSON-Datei im Snapshot ({name}): {exc}") from exc
        if not isinstance(parsed, dict):
            raise ValueError(f"Ungültige JSON-Struktur in {name} (Objekt erwartet).")
        return parsed

    def _find_cover_file(self, album_dir: str, files: list[str]) -> Optional[str]:
        """Return the path to the first recognized cover file in album_dir."""
        files_set = set(files)
        for candidate in LibraryScanner.COVER_FILENAMES:
            if candidate in files_set:
                return os.path.join(album_dir, candidate)
        return None

    def _handle_config_restore(
        self,
        zf: zipfile.ZipFile,
        members: dict[str, zipfile.ZipInfo],
        restore_config: bool,
        dry_run: bool,
    ) -> dict[str, Any]:
        """Inspect diff and optionally restore config.json while preserving redacted secrets."""
        snap_cfg = self._read_zip_json(zf, members, "config.json")
        if snap_cfg is None:
            return {"included": False, "will_restore": False, "applied": False, "changes": []}

        current_cfg = self.config_manager.get_config()
        current_dict = current_cfg.to_dict()

        # Preserve active API token if the snapshot redacted it
        snap_network = snap_cfg.get("network")
        if isinstance(snap_network, dict):
            if not str(snap_network.get("api_token") or "").strip():
                snap_network["api_token"] = current_cfg.network.api_token

        validated_cfg = JoniBoxConfig.from_dict(snap_cfg)
        target_dict = validated_cfg.to_dict()
        changed_sections = [
            key
            for key in target_dict.keys()
            if target_dict.get(key) != current_dict.get(key)
        ]

        applied = False
        if restore_config and not dry_run:
            self.config_manager.save(validated_cfg)
            if self.state_machine is not None:
                self.state_machine.apply_config_changes(
                    explicit_virtual_volume=float(validated_cfg.volume.current_virtual_volume)
                )
            applied = True

        return {
            "included": True,
            "will_restore": bool(restore_config),
            "applied": applied,
            "changes": changed_sections,
        }

    def _handle_alarms_restore(
        self,
        zf: zipfile.ZipFile,
        members: dict[str, zipfile.ZipInfo],
        restore_alarms: bool,
        dry_run: bool,
    ) -> dict[str, Any]:
        """Inspect and optionally restore alarms.json atomically."""
        snap_alarms = self._read_zip_json(zf, members, "alarms.json")
        if snap_alarms is None:
            return {
                "included": False,
                "will_restore": False,
                "applied": False,
                "snapshot_count": 0,
                "current_count": len(self.alarm_manager.list_alarms()),
            }

        alarms_list = snap_alarms.get("alarms")
        if alarms_list is not None and not isinstance(alarms_list, list):
            raise ValueError("Ungültiges alarms.json im Snapshot ('alarms' muss eine Liste sein).")

        snapshot_count = len(alarms_list) if isinstance(alarms_list, list) else 0
        applied = False
        if restore_alarms and not dry_run:
            payload_bytes = json.dumps(snap_alarms, indent=2, ensure_ascii=False).encode("utf-8")
            _atomic_write_bytes(self.alarm_manager.alarms_file, payload_bytes)
            self.alarm_manager.load()
            applied = True

        return {
            "included": True,
            "will_restore": bool(restore_alarms),
            "applied": applied,
            "snapshot_count": snapshot_count,
            "current_count": len(self.alarm_manager.list_alarms()),
        }
