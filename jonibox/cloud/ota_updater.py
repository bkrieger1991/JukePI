"""Atomic, SHA-256-verified, rollback-safe OTA updater for JoniBox Raspberry Pi installations."""

from dataclasses import dataclass
import hashlib
import logging
import os
import py_compile
import re
import shutil
import stat
import tarfile
import tempfile
import time
from typing import Any, Callable, Optional
from urllib.parse import urlparse
import uuid

import httpx

from jonibox.cloud.credentials import DeviceCredentials
from jonibox.config_manager import resolve_jonibox_home

logger = logging.getLogger(__name__)

INSTALLED_BUNDLE_SHA256_FILENAME: str = ".installed_bundle_sha256"
_SHA256_HEX_RE = re.compile(r"^[0-9a-f]{64}$")
_DOWNLOAD_CHUNK_BYTES: int = 64 * 1024
_MAX_DOWNLOAD_ATTEMPTS: int = 3
_MIN_OTA_FREE_BYTES: int = 50 * 1024 * 1024  # 50 MiB safety margin
_PROGRESS_MIN_INTERVAL_SECONDS: float = 0.5

# Non-destructive merge directories: only copy files that do NOT already exist on the Pi
# (preserves custom mascots, custom kiosk splash, offline Piper ONNX models, and custom alarm sounds).
_ADD_ONLY_DIRS: tuple[str, ...] = ("assets", "Alarms")


class OtaUpdateError(RuntimeError):
    """Structured OTA update failure carrying a protocol error_code and German message."""

    def __init__(self, error_code: str, message: str) -> None:
        super().__init__(message)
        self.error_code = error_code


@dataclass(frozen=True)
class OtaUpdateResult:
    """Summary of a successfully applied OTA update before process restart."""

    target_version: str
    sha256: str
    backup_dir: Optional[str]


def is_valid_sha256_hex(value: Any) -> bool:
    """Return True if value is a 64-character hexadecimal SHA-256 digest."""
    if not isinstance(value, str):
        return False
    return bool(_SHA256_HEX_RE.match(value.strip().lower()))


def read_installed_bundle_sha256(home_dir: Optional[str] = None) -> str:
    """Read the last installed bundle SHA-256 marker from JONIBOX_HOME, or empty string."""
    base = home_dir or resolve_jonibox_home()
    marker_path = os.path.join(base, INSTALLED_BUNDLE_SHA256_FILENAME)
    if not os.path.isfile(marker_path):
        return ""
    try:
        with open(marker_path, "r", encoding="utf-8") as handle:
            raw = handle.read().strip().lower()
        return raw if is_valid_sha256_hex(raw) else ""
    except OSError:
        return ""


def write_installed_bundle_sha256(home_dir: str, sha256_hex: str) -> None:
    """Atomically persist the installed bundle SHA-256 marker into JONIBOX_HOME."""
    clean = sha256_hex.strip().lower()
    if not is_valid_sha256_hex(clean):
        return
    marker_path = os.path.join(home_dir, INSTALLED_BUNDLE_SHA256_FILENAME)
    tmp_path: Optional[str] = None
    try:
        os.makedirs(home_dir, exist_ok=True)
        fd, tmp_path = tempfile.mkstemp(prefix=".ota_sha_", suffix=".tmp", dir=home_dir)
        with os.fdopen(fd, "w", encoding="utf-8") as handle:
            handle.write(clean + "\n")
            handle.flush()
            os.fsync(handle.fileno())
        os.replace(tmp_path, marker_path)
    finally:
        if tmp_path and os.path.exists(tmp_path):
            try:
                os.remove(tmp_path)
            except OSError:
                pass


def _default_disk_usage(path: str) -> tuple[int, int]:
    target = path if os.path.exists(path) else (os.path.dirname(os.path.abspath(path)) or ".")
    usage = shutil.disk_usage(target)
    return int(usage.free), int(usage.total)


def _resolve_ota_download_url(download_url: str, server_url: str) -> str:
    raw = str(download_url or "").strip() or "/api/setup/bundle.tar.gz"
    base = str(server_url or "").strip().rstrip("/")
    if raw.startswith("/"):
        if not base:
            raise OtaUpdateError("CONFIG_ERROR", "Cloud server_url ist nicht konfiguriert.")
        return f"{base}{raw}"

    parsed = urlparse(raw)
    if parsed.scheme.lower() not in ("http", "https") or not parsed.netloc:
        raise OtaUpdateError("INVALID_PAYLOAD", f"Ungültige OTA-Download-URL: {raw}")
    if base:
        base_parsed = urlparse(base)
        if base_parsed.netloc and parsed.netloc.lower() != base_parsed.netloc.lower():
            raise OtaUpdateError("INVALID_PAYLOAD", "OTA-Download von fremdem Host wird aus Sicherheitsgründen abgelehnt.")
    return raw


def _compute_file_sha256(file_path: str) -> str:
    digest = hashlib.sha256()
    with open(file_path, "rb") as handle:
        while True:
            chunk = handle.read(_DOWNLOAD_CHUNK_BYTES)
            if not chunk:
                break
            digest.update(chunk)
    return digest.hexdigest()


def _safe_extract_tar_gz(archive_path: str, dest_dir: str) -> None:
    """Safely extract a .tar.gz archive, blocking path traversal, symlinks, and special files."""
    dest_real = os.path.realpath(dest_dir)
    try:
        with tarfile.open(archive_path, mode="r:gz") as tf:
            members = tf.getmembers()
            for member in members:
                name = member.name
                if not name or name == ".":
                    continue
                if member.issym() or member.islnk() or member.ischr() or member.isblk() or member.isfifo() or member.isdev():
                    raise OtaUpdateError(
                        "TAR_SECURITY_ERROR",
                        f"Unsicherer Archiv-Eintrag (Link/Gerätedatei) abgelehnt: {name}",
                    )
                if os.path.isabs(name) or name.startswith("\\") or ".." in name.replace("\\", "/").split("/"):
                    raise OtaUpdateError(
                        "TAR_SECURITY_ERROR",
                        f"Unsicherer Archiv-Pfad (Path Traversal) abgelehnt: {name}",
                    )
                target_path = os.path.realpath(os.path.join(dest_real, name))
                if target_path != dest_real and not target_path.startswith(dest_real + os.sep):
                    raise OtaUpdateError(
                        "TAR_SECURITY_ERROR",
                        f"Archiv-Eintrag zeigt außerhalb des Zielverzeichnisses: {name}",
                    )

            for member in members:
                name = member.name
                if not name or name == ".":
                    continue
                target_path = os.path.join(dest_real, name)
                if member.isdir():
                    os.makedirs(target_path, exist_ok=True)
                elif member.isfile():
                    os.makedirs(os.path.dirname(target_path), exist_ok=True)
                    src = tf.extractfile(member)
                    if src is None:
                        continue
                    with src, open(target_path, "wb") as out:
                        shutil.copyfileobj(src, out, length=_DOWNLOAD_CHUNK_BYTES)
                    if os.name == "posix" and member.mode:
                        # Preserve safe user/group read/write/exec bits without setuid/setgid.
                        safe_mode = member.mode & 0o777
                        if safe_mode:
                            try:
                                os.chmod(target_path, safe_mode)
                            except OSError:
                                pass
    except OtaUpdateError:
        raise
    except (tarfile.TarError, OSError) as exc:
        raise OtaUpdateError("EXTRACT_ERROR", f"Update-Paket konnte nicht entpackt werden: {exc}") from exc


def _verify_extracted_python_package(extracted_dir: str) -> str:
    """Ensure jonibox/ package exists and every Python file compiles cleanly before swap."""
    pkg_dir = os.path.join(extracted_dir, "jonibox")
    init_py = os.path.join(pkg_dir, "__init__.py")
    main_py = os.path.join(pkg_dir, "main.py")
    if not os.path.isdir(pkg_dir) or not os.path.isfile(init_py) or not os.path.isfile(main_py):
        raise OtaUpdateError(
            "INVALID_BUNDLE",
            "Update-Paket ist unvollständig (jonibox/__init__.py oder jonibox/main.py fehlt).",
        )

    for root, _dirs, files in os.walk(pkg_dir):
        for fname in files:
            if not fname.endswith(".py"):
                continue
            py_path = os.path.join(root, fname)
            try:
                py_compile.compile(py_path, doraise=True)
            except py_compile.PyCompileError as exc:
                raise OtaUpdateError(
                    "SYNTAX_CHECK_FAILED",
                    f"Syntaxfehler im Update-Paket ({fname}): {exc.msg}",
                ) from exc

    return pkg_dir


def _copy_file_atomic(src_path: str, dst_path: str, executable: bool = False) -> None:
    parent = os.path.dirname(os.path.abspath(dst_path))
    os.makedirs(parent, exist_ok=True)
    tmp_path = os.path.join(parent, f".{os.path.basename(dst_path)}.{uuid.uuid4().hex}.tmp")
    try:
        shutil.copy2(src_path, tmp_path)
        if os.name == "posix" and executable:
            st = os.stat(tmp_path)
            os.chmod(tmp_path, st.st_mode | stat.S_IXUSR | stat.S_IXGRP | stat.S_IXOTH)
        os.replace(tmp_path, dst_path)
    finally:
        if os.path.exists(tmp_path):
            try:
                os.remove(tmp_path)
            except OSError:
                pass


class OtaUpdater:
    """Downloads, verifies, stages, syntax-checks, and atomically installs Pi OTA bundles."""

    def __init__(
        self,
        http_client_factory: Optional[Callable[[], httpx.Client]] = None,
        disk_usage_provider: Optional[Callable[[str], tuple[int, int]]] = None,
        home_dir_provider: Optional[Callable[[], str]] = None,
        monotonic_fn: Optional[Callable[[], float]] = None,
    ) -> None:
        self._http_client_factory = http_client_factory or (
            lambda: httpx.Client(timeout=httpx.Timeout(connect=15.0, read=120.0, write=15.0, pool=15.0))
        )
        self._disk_usage_provider = disk_usage_provider or _default_disk_usage
        self._home_dir_provider = home_dir_provider or resolve_jonibox_home
        self._monotonic = monotonic_fn or time.monotonic

    def apply_update(
        self,
        credentials: DeviceCredentials,
        server_url: str,
        job_id: str,
        target_version: str,
        expected_sha256: str,
        expected_size_bytes: int = 0,
        download_url: str = "/api/setup/bundle.tar.gz",
        on_progress: Optional[Callable[[str, str, int, int, int, bool], None]] = None,
    ) -> OtaUpdateResult:
        """Execute a full verified OTA update and return metadata prior to service restart."""
        clean_sha = str(expected_sha256 or "").strip().lower()
        if not is_valid_sha256_hex(clean_sha):
            raise OtaUpdateError("INVALID_PAYLOAD", "OTA-Auftrag enthält keine gültige SHA-256-Prüfsumme.")

        clean_version = str(target_version or "").strip() or "unknown"
        resolved_url = _resolve_ota_download_url(download_url, server_url)
        home_dir = os.path.abspath(self._home_dir_provider())
        os.makedirs(home_dir, exist_ok=True)

        required_free = max(_MIN_OTA_FREE_BYTES, max(0, int(expected_size_bytes)) * 4)
        free_bytes, _ = self._disk_usage_provider(home_dir)
        if free_bytes < required_free:
            raise OtaUpdateError(
                "INSUFFICIENT_STORAGE",
                f"Nicht genügend SD-Speicher für das OTA-Update frei (benötigt: {required_free} B, frei: {free_bytes} B).",
            )

        staging_root = os.path.join(home_dir, ".ota_staging")
        safe_job_seg = re.sub(r"[^A-Za-z0-9._-]+", "_", str(job_id or uuid.uuid4().hex))[:64]
        work_dir = os.path.join(staging_root, safe_job_seg)
        if os.path.exists(work_dir):
            shutil.rmtree(work_dir, ignore_errors=True)
        os.makedirs(work_dir, exist_ok=True)

        archive_path = os.path.join(work_dir, "jonibox-pi-bundle.tar.gz")
        extracted_dir = os.path.join(work_dir, "extracted")
        os.makedirs(extracted_dir, exist_ok=True)

        progress_state = {"last_emit": 0.0, "last_stage": ""}

        def report(stage: str, current_file: str, bytes_done: int, bytes_total: int, percent: int, force: bool = False) -> None:
            if on_progress is None:
                return
            now = self._monotonic()
            stage_changed = stage != progress_state["last_stage"]
            if not force and not stage_changed and percent < 100 and (now - progress_state["last_emit"]) < _PROGRESS_MIN_INTERVAL_SECONDS:
                return
            progress_state["last_emit"] = now
            progress_state["last_stage"] = stage
            on_progress(stage, current_file, bytes_done, bytes_total, max(0, min(100, percent)), force)

        try:
            report("downloading", "jonibox-pi-bundle.tar.gz", 0, max(0, expected_size_bytes), 0, True)
            downloaded_bytes = self._download_bundle(
                credentials=credentials,
                url=resolved_url,
                archive_path=archive_path,
                expected_sha256=clean_sha,
                expected_size_bytes=max(0, expected_size_bytes),
                report=report,
            )

            report("extracting", "jonibox-pi-bundle.tar.gz", downloaded_bytes, downloaded_bytes, 65, True)
            _safe_extract_tar_gz(archive_path, extracted_dir)

            report("verifying", "jonibox/main.py", downloaded_bytes, downloaded_bytes, 75, True)
            new_pkg_dir = _verify_extracted_python_package(extracted_dir)

            report("installing", "jonibox/", downloaded_bytes, downloaded_bytes, 85, True)
            backup_dir = self._atomic_install(home_dir, extracted_dir, new_pkg_dir)

            write_installed_bundle_sha256(home_dir, clean_sha)
            self._prune_old_backups(os.path.join(home_dir, ".ota_backup"), keep=1)

            report("restarting", f"v{clean_version}", downloaded_bytes, downloaded_bytes, 100, True)
            logger.info("OTA update to v%s (sha256=%s) installed successfully.", clean_version, clean_sha[:12])
            return OtaUpdateResult(target_version=clean_version, sha256=clean_sha, backup_dir=backup_dir)
        finally:
            shutil.rmtree(work_dir, ignore_errors=True)

    def _download_bundle(
        self,
        credentials: DeviceCredentials,
        url: str,
        archive_path: str,
        expected_sha256: str,
        expected_size_bytes: int,
        report: Callable[[str, str, int, int, int, bool], None],
    ) -> int:
        headers = {"Authorization": f"Bearer {credentials.device_token}"}
        last_error: Optional[OtaUpdateError] = None

        with self._http_client_factory() as client:
            for attempt in range(1, _MAX_DOWNLOAD_ATTEMPTS + 1):
                try:
                    downloaded = 0
                    with client.stream("GET", url, headers=headers) as response:
                        response.raise_for_status()
                        content_len_header = response.headers.get("Content-Length")
                        total = expected_size_bytes
                        if content_len_header and content_len_header.isdigit():
                            total = max(total, int(content_len_header))

                        with open(archive_path, "wb") as handle:
                            for chunk in response.iter_bytes(chunk_size=_DOWNLOAD_CHUNK_BYTES):
                                if not chunk:
                                    continue
                                handle.write(chunk)
                                downloaded += len(chunk)
                                pct = 60 if total <= 0 else min(60, int((downloaded * 60) / max(1, total)))
                                report("downloading", "jonibox-pi-bundle.tar.gz", downloaded, total, pct, False)
                            handle.flush()
                            os.fsync(handle.fileno())
                except httpx.HTTPError as exc:
                    last_error = OtaUpdateError("DOWNLOAD_ERROR", f"Update-Download fehlgeschlagen: {exc}")
                    logger.warning("OTA download attempt %d/%d failed: %s", attempt, _MAX_DOWNLOAD_ATTEMPTS, exc)
                    continue

                actual_sha = _compute_file_sha256(archive_path)
                if actual_sha != expected_sha256:
                    logger.warning(
                        "OTA SHA-256 mismatch (attempt %d/%d): expected=%s actual=%s",
                        attempt,
                        _MAX_DOWNLOAD_ATTEMPTS,
                        expected_sha256,
                        actual_sha,
                    )
                    if os.path.isfile(archive_path):
                        os.remove(archive_path)
                    last_error = OtaUpdateError(
                        "CHECKSUM_MISMATCH",
                        "Prüfsummenfehler (SHA-256) beim Herunterladen des Update-Pakets.",
                    )
                    continue

                return os.path.getsize(archive_path)

        raise last_error or OtaUpdateError("DOWNLOAD_ERROR", "Update-Paket konnte nicht heruntergeladen werden.")

    def _atomic_install(self, home_dir: str, extracted_dir: str, new_pkg_dir: str) -> Optional[str]:
        """Atomically swap jonibox/ with rollback protection and safely update auxiliary runtime files."""
        live_pkg_dir = os.path.join(home_dir, "jonibox")
        backup_root = os.path.join(home_dir, ".ota_backup")
        os.makedirs(backup_root, exist_ok=True)
        backup_dir = os.path.join(backup_root, f"backup_{int(time.time())}_{uuid.uuid4().hex[:6]}")
        os.makedirs(backup_dir, exist_ok=True)

        backup_pkg_dir = os.path.join(backup_dir, "jonibox")
        moved_old = False

        try:
            if os.path.exists(live_pkg_dir):
                os.replace(live_pkg_dir, backup_pkg_dir)
                moved_old = True

            os.replace(new_pkg_dir, live_pkg_dir)
        except OSError as exc:
            # Automatic rollback: restore previous jonibox/ immediately if swap failed.
            if moved_old and os.path.exists(backup_pkg_dir) and not os.path.exists(live_pkg_dir):
                try:
                    os.replace(backup_pkg_dir, live_pkg_dir)
                except OSError as rb_exc:
                    logger.error("CRITICAL: OTA rollback failed: %s", rb_exc)
            raise OtaUpdateError("INSTALL_ERROR", f"Update konnte nicht atomar installiert werden: {exc}") from exc

        # Ensure jonibox/main.py stays executable on POSIX.
        main_py = os.path.join(live_pkg_dir, "main.py")
        if os.name == "posix" and os.path.isfile(main_py):
            try:
                st = os.stat(main_py)
                os.chmod(main_py, st.st_mode | stat.S_IXUSR | stat.S_IXGRP | stat.S_IXOTH)
            except OSError:
                pass

        # Update runtime scripts & top-level metadata files (never touching config.json or device_credentials.json!).
        extracted_scripts = os.path.join(extracted_dir, "scripts")
        if os.path.isdir(extracted_scripts):
            target_scripts = os.path.join(home_dir, "scripts")
            os.makedirs(target_scripts, exist_ok=True)
            for fname in os.listdir(extracted_scripts):
                src = os.path.join(extracted_scripts, fname)
                if os.path.isfile(src):
                    _copy_file_atomic(src, os.path.join(target_scripts, fname), executable=fname.endswith(".sh"))

        for top_file, is_exec in (("jonibox-install.sh", True), ("requirements.txt", False)):
            src = os.path.join(extracted_dir, top_file)
            if os.path.isfile(src):
                _copy_file_atomic(src, os.path.join(home_dir, top_file), executable=is_exec)

        # Add-only merge for Alarms/ and assets/ (never overwrite custom mascots, splash, or Piper models!).
        for rel_dir in _ADD_ONLY_DIRS:
            src_root = os.path.join(extracted_dir, rel_dir)
            if not os.path.isdir(src_root):
                continue
            dst_root = os.path.join(home_dir, rel_dir)
            for root, _dirs, files in os.walk(src_root):
                rel_sub = os.path.relpath(root, src_root)
                target_sub = dst_root if rel_sub == "." else os.path.join(dst_root, rel_sub)
                os.makedirs(target_sub, exist_ok=True)
                for fname in files:
                    dst_file = os.path.join(target_sub, fname)
                    if not os.path.exists(dst_file):
                        _copy_file_atomic(os.path.join(root, fname), dst_file)

        # Add-only merge for default mascot images in music/ (never overwrite user mascots or albums!).
        src_music = os.path.join(extracted_dir, "music")
        if os.path.isdir(src_music):
            dst_music = os.path.join(home_dir, "music")
            os.makedirs(dst_music, exist_ok=True)
            for fname in os.listdir(src_music):
                if fname.lower().endswith(".jpg"):
                    src_file = os.path.join(src_music, fname)
                    dst_file = os.path.join(dst_music, fname)
                    if os.path.isfile(src_file) and not os.path.exists(dst_file):
                        _copy_file_atomic(src_file, dst_file)

        return backup_dir if moved_old else None

    @staticmethod
    def _prune_old_backups(backup_root: str, keep: int = 1) -> None:
        if not os.path.isdir(backup_root):
            return
        try:
            entries = [
                os.path.join(backup_root, name)
                for name in os.listdir(backup_root)
                if os.path.isdir(os.path.join(backup_root, name))
            ]
            entries.sort(key=lambda p: os.path.getmtime(p), reverse=True)
            for stale in entries[max(0, keep):]:
                shutil.rmtree(stale, ignore_errors=True)
        except OSError:
            pass
