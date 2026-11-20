"""Network transport abstraction and LAN/Cloud implementations for JoniBox Manager."""

from abc import ABC, abstractmethod
import io
import json
import logging
import os
import shutil
import time
from typing import Any, NoReturn, Optional
from urllib.parse import urlparse
import zipfile

import requests

from jonibox.config_manager import JoniBoxConfig
from jonibox_manager.models import (
    ConnectionHealth,
    DeviceStatus,
    LibraryStatisticsOverview,
)

logger = logging.getLogger(__name__)


class TransportError(Exception):
    """Raised when communication with the JoniBox backend fails."""


def normalize_host_port(host: str, port: int = 8080) -> tuple[str, int]:
    """Normalize a user-supplied hostname, IP, or URL into a clean (host, port) tuple."""
    raw = str(host or "").strip()
    if not raw:
        return ("jonibox.local", max(1, min(65535, int(port))))

    parsed = urlparse(raw if "://" in raw else f"http://{raw}")
    parsed_host = (parsed.hostname or "").strip()
    try:
        parsed_port = parsed.port if parsed.port is not None else int(port)
    except ValueError:
        parsed_port = int(port)

    clean_host = parsed_host or raw.strip("/")
    clean_port = max(1, min(65535, int(parsed_port)))
    return (clean_host, clean_port)


class IBoxTransport(ABC):
    """Abstract communication interface supporting LAN and future Cloud Relay transports."""

    last_error: Optional[str] = None

    @abstractmethod
    def check_connection(self) -> ConnectionHealth:
        """Probe device reachability, authentication status, and round-trip latency."""

    @abstractmethod
    def get_status(self) -> dict[str, Any]:
        """Fetch raw status telemetry from the JoniBox backend."""

    @abstractmethod
    def get_settings(self) -> dict[str, Any]:
        """Fetch the active configuration dictionary from the JoniBox backend."""

    @abstractmethod
    def update_settings(self, settings: dict[str, Any]) -> bool:
        """Apply partial or complete settings updates and return True on success."""

    @abstractmethod
    def upload_album(self, folder_path: str, tag_id: str) -> bool:
        """Deploy a local album folder with an assigned NFC tag ID to the JoniBox."""

    @abstractmethod
    def get_last_unknown_tag(self) -> Optional[str]:
        """Return the most recently scanned unassigned NFC tag UID, if any."""

    @abstractmethod
    def get_library(self) -> list[dict[str, Any]]:
        """List all indexed albums currently available on the JoniBox."""

    @abstractmethod
    def get_statistics(self) -> dict[str, Any]:
        """Fetch aggregated playback statistics across all albums."""

    @abstractmethod
    def get_album_statistics(self, album_id: str) -> dict[str, Any]:
        """Fetch playback statistics for a single album identified by tag_id or folder."""

    @abstractmethod
    def rescan_library(self) -> bool:
        """Trigger a music library rescan on the JoniBox."""

    @abstractmethod
    def reboot_device(self) -> bool:
        """Trigger a safe operating system reboot on the JoniBox."""

    @abstractmethod
    def restart_player(self) -> bool:
        """Trigger a restart of the JoniBox player process/service."""

    @abstractmethod
    def shutdown_device(self) -> bool:
        """Trigger a safe operating system shutdown on the JoniBox."""

    def close(self) -> None:
        """Release any underlying network sessions or open resources."""
        return


class LocalNetworkTransport(IBoxTransport):
    """HTTP REST + optional SMB LAN transport targeting a local JoniBox device."""

    def __init__(
        self,
        host: str = "jonibox.local",
        port: int = 8080,
        api_token: str = "",
        timeout: float = 3.0,
        smb_share_root: Optional[str] = None,
        session: Optional[requests.Session] = None,
    ) -> None:
        self.host: str
        self.port: int
        self.host, self.port = normalize_host_port(host, port)
        self.api_token: str = str(api_token or "").strip()
        self.timeout: float = max(0.2, float(timeout))
        self.smb_share_root: Optional[str] = smb_share_root
        self._session: requests.Session = session or requests.Session()
        self.last_error: Optional[str] = None
        self.last_updated_settings: Optional[dict[str, Any]] = None

    @property
    def base_url(self) -> str:
        """Return the active HTTP base URL for API requests."""
        return f"http://{self.host}:{self.port}"

    def configure(
        self,
        host: Optional[str] = None,
        port: Optional[int] = None,
        api_token: Optional[str] = None,
        smb_share_root: Optional[str] = None,
    ) -> None:
        """Update connection parameters in place."""
        if host is not None or port is not None:
            target_host = self.host if host is None else host
            target_port = self.port if port is None else port
            self.host, self.port = normalize_host_port(target_host, target_port)
        if api_token is not None:
            self.api_token = str(api_token).strip()
        if smb_share_root is not None:
            self.smb_share_root = smb_share_root

    def _build_headers(self) -> dict[str, str]:
        """Build HTTP headers including optional API token authentication."""
        headers: dict[str, str] = {}
        if self.api_token:
            headers["Authorization"] = f"Bearer {self.api_token}"
            headers["X-API-Token"] = self.api_token
        return headers

    def close(self) -> None:
        """Close the underlying requests session and free socket connections."""
        self._session.close()

    def _request_json(
        self,
        method: str,
        path: str,
        json_body: Optional[dict[str, Any]] = None,
        files: Optional[dict[str, Any]] = None,
        data: Optional[dict[str, Any]] = None,
        timeout: Optional[float] = None,
    ) -> dict[str, Any]:
        """Execute an HTTP request against the Pi REST API and return parsed JSON."""
        url = f"{self.base_url}{path}"
        req_timeout = self.timeout if timeout is None else max(0.2, float(timeout))
        try:
            response = self._session.request(
                method=method,
                url=url,
                json=json_body,
                files=files,
                data=data,
                headers=self._build_headers(),
                timeout=req_timeout,
            )
        except requests.RequestException as exc:
            self.last_error = f"Verbindung zu {self.base_url} fehlgeschlagen: {exc}"
            raise TransportError(self.last_error) from exc

        if response.status_code == 401:
            self.last_error = "API-Token erforderlich oder ungültig (HTTP 401)."
            raise TransportError(self.last_error)

        if not response.ok:
            detail = self._extract_error_detail(response)
            self.last_error = f"HTTP {response.status_code}: {detail}"
            raise TransportError(self.last_error)

        try:
            payload = response.json()
        except ValueError as exc:
            self.last_error = f"Ungültige JSON-Antwort von {url}: {exc}"
            raise TransportError(self.last_error) from exc

        if not isinstance(payload, dict):
            self.last_error = f"Unerwartetes Antwortformat von {url}."
            raise TransportError(self.last_error)

        self.last_error = None
        return payload

    @staticmethod
    def _extract_error_detail(response: requests.Response) -> str:
        """Extract a human-readable error message from a failed HTTP response."""
        try:
            body = response.json()
            if isinstance(body, dict) and "detail" in body:
                return str(body["detail"])
        except ValueError:
            pass
        return response.text.strip() or response.reason or "Unbekannter Fehler"

    def _post_action(self, path: str) -> bool:
        """Invoke a POST action endpoint and return True on success, False on failure."""
        try:
            self._request_json("POST", path)
            return True
        except TransportError as exc:
            logger.warning("Action %s failed on %s: %s", path, self.base_url, exc)
            return False

    def check_connection(self) -> ConnectionHealth:
        """Measure latency and verify that a JoniBox REST server responds on /api/status."""
        url = f"{self.base_url}/api/status"
        started = time.perf_counter()
        try:
            response = self._session.get(
                url,
                headers=self._build_headers(),
                timeout=self.timeout,
            )
        except requests.RequestException as exc:
            msg = f"Nicht erreichbar ({self.base_url}): {exc}"
            self.last_error = msg
            return ConnectionHealth(
                connected=False,
                host=self.host,
                port=self.port,
                error_message=msg,
            )

        latency_ms = round((time.perf_counter() - started) * 1000.0, 1)
        if response.status_code == 401:
            msg = "API-Token erforderlich oder ungültig (401)."
            self.last_error = msg
            return ConnectionHealth(
                connected=False,
                host=self.host,
                port=self.port,
                latency_ms=latency_ms,
                auth_required=True,
                error_message=msg,
            )

        if not response.ok:
            detail = self._extract_error_detail(response)
            msg = f"HTTP {response.status_code}: {detail}"
            self.last_error = msg
            return ConnectionHealth(
                connected=False,
                host=self.host,
                port=self.port,
                latency_ms=latency_ms,
                error_message=msg,
            )

        try:
            payload = response.json()
        except ValueError:
            msg = "Ungültige Status-Antwort vom Gerät."
            self.last_error = msg
            return ConnectionHealth(
                connected=False,
                host=self.host,
                port=self.port,
                latency_ms=latency_ms,
                error_message=msg,
            )

        if not isinstance(payload, dict) or "screen_mode" not in payload:
            msg = "Antwortendes Gerät ist keine kompatible JoniBox."
            self.last_error = msg
            return ConnectionHealth(
                connected=False,
                host=self.host,
                port=self.port,
                latency_ms=latency_ms,
                error_message=msg,
            )

        wifi_info = payload.get("wifi") if isinstance(payload.get("wifi"), dict) else {}
        ip_address = wifi_info.get("ip_address")
        device_name = str(payload.get("device_name") or "JoniBox").strip() or "JoniBox"
        self.last_error = None
        return ConnectionHealth(
            connected=True,
            host=self.host,
            port=self.port,
            ip_address=str(ip_address) if ip_address else None,
            device_name=device_name,
            latency_ms=latency_ms,
        )

    def get_status(self) -> dict[str, Any]:
        """Return the raw JSON payload from GET /api/status."""
        return self._request_json("GET", "/api/status")

    def get_device_status(self) -> DeviceStatus:
        """Fetch and deserialize GET /api/status into a DeviceStatus dataclass."""
        return DeviceStatus.from_dict(self.get_status())

    def get_settings(self) -> dict[str, Any]:
        """Return the raw JSON payload from GET /api/settings."""
        return self._request_json("GET", "/api/settings")

    def get_config_object(self) -> JoniBoxConfig:
        """Fetch and deserialize GET /api/settings into a validated JoniBoxConfig."""
        return JoniBoxConfig.from_dict(self.get_settings())

    def post_settings(self, settings: dict[str, Any]) -> dict[str, Any]:
        """Send partial or full settings to POST /api/settings and return server state."""
        updated = self._request_json("POST", "/api/settings", json_body=settings)
        self.last_updated_settings = updated
        return updated

    def update_settings(self, settings: dict[str, Any]) -> bool:
        """Send partial or full settings to POST /api/settings and return True on success."""
        try:
            self.post_settings(settings)
            return True
        except TransportError as exc:
            logger.warning("Failed to update settings on %s: %s", self.base_url, exc)
            return False

    def get_last_unknown_tag(self) -> Optional[str]:
        """Query GET /api/status/last-unknown-tag and return the unassigned UID or None."""
        payload = self._request_json("GET", "/api/status/last-unknown-tag")
        tag = payload.get("tag_id") or payload.get("last_unknown_tag")
        return str(tag).strip() if tag else None

    def get_library(self) -> list[dict[str, Any]]:
        """Return the list of indexed album dictionaries from GET /api/library."""
        payload = self._request_json("GET", "/api/library")
        albums = payload.get("albums", [])
        return [album for album in albums if isinstance(album, dict)]

    def get_statistics(self) -> dict[str, Any]:
        """Return the raw JSON payload from GET /api/library/statistics."""
        return self._request_json("GET", "/api/library/statistics")

    def get_library_statistics(self) -> LibraryStatisticsOverview:
        """Fetch and deserialize GET /api/library/statistics."""
        return LibraryStatisticsOverview.from_dict(self.get_statistics())

    def get_album_statistics(self, album_id: str) -> dict[str, Any]:
        """Return the raw JSON payload from GET /api/library/{album_id}/statistics."""
        clean_id = str(album_id or "").strip()
        if not clean_id:
            raise TransportError("Ungültige Album-ID.")
        return self._request_json("GET", f"/api/library/{clean_id}/statistics")

    def rescan_library(self) -> bool:
        """Trigger POST /api/library/rescan and return True on success."""
        return self._post_action("/api/library/rescan")

    def delete_album(self, album_id: str) -> bool:
        """Delete an indexed album via DELETE /api/library/{album_id}."""
        clean_id = str(album_id).strip()
        if not clean_id:
            self.last_error = "Ungültige Album-ID."
            return False
        try:
            self._request_json("DELETE", f"/api/library/{clean_id}")
            return True
        except TransportError as exc:
            logger.warning("Failed to delete album '%s': %s", clean_id, exc)
            return False

    def reboot_device(self) -> bool:
        """Trigger POST /api/system/reboot and return True on success."""
        return self._post_action("/api/system/reboot")

    def restart_player(self) -> bool:
        """Trigger POST /api/system/restart-player and return True on success."""
        return self._post_action("/api/system/restart-player")

    def shutdown_device(self) -> bool:
        """Trigger POST /api/system/shutdown and return True on success."""
        return self._post_action("/api/system/shutdown")

    def _upload_via_smb(self, folder_path: str, folder_name: str, clean_tag_id: str) -> bool:
        """Copy an album directory to the mounted SMB root and trigger a library rescan."""
        if not self.smb_share_root:
            return False
        target_dir = os.path.join(self.smb_share_root, folder_name)
        try:
            if os.path.exists(target_dir):
                shutil.rmtree(target_dir)
            shutil.copytree(folder_path, target_dir)
            self._ensure_manifest_tag(target_dir, folder_name, clean_tag_id)
        except OSError as exc:
            self.last_error = f"SMB-Kopierfehler nach {target_dir}: {exc}"
            logger.error("SMB album deployment failed: %s", exc)
            return False

        return self.rescan_library()

    @staticmethod
    def _load_and_normalize_manifest(
        manifest_path: str,
        folder_name: str,
        clean_tag_id: str,
    ) -> dict[str, Any]:
        """Read an optional album.json and inject normalized metadata defaults."""
        manifest: dict[str, Any] = {}
        if os.path.exists(manifest_path):
            try:
                with open(manifest_path, "r", encoding="utf-8") as handle:
                    parsed = json.load(handle)
                if isinstance(parsed, dict):
                    manifest = parsed
            except (OSError, json.JSONDecodeError):
                manifest = {}

        manifest["tag_id"] = clean_tag_id
        manifest.setdefault("titel", folder_name)
        manifest.setdefault("interpret", "Unbekannter Künstler")
        return manifest

    @classmethod
    def _ensure_manifest_tag(cls, album_dir: str, folder_name: str, clean_tag_id: str) -> None:
        """Create or update album.json inside album_dir with the assigned tag_id."""
        manifest_path = os.path.join(album_dir, "album.json")
        manifest = cls._load_and_normalize_manifest(manifest_path, folder_name, clean_tag_id)
        with open(manifest_path, "w", encoding="utf-8") as handle:
            json.dump(manifest, handle, indent=2, ensure_ascii=False)
            handle.write("\n")

    @classmethod
    def _build_album_zip(cls, folder_path: str, folder_name: str, clean_tag_id: str) -> bytes:
        """Package an album directory into an in-memory ZIP archive with normalized tag_id."""
        buffer = io.BytesIO()
        manifest_written = False
        with zipfile.ZipFile(buffer, "w", compression=zipfile.ZIP_DEFLATED) as zf:
            for entry in sorted(os.listdir(folder_path)):
                full_path = os.path.join(folder_path, entry)
                if not os.path.isfile(full_path):
                    continue
                if entry == "album.json":
                    manifest = cls._load_and_normalize_manifest(full_path, folder_name, clean_tag_id)
                    zf.writestr(
                        f"{folder_name}/album.json",
                        json.dumps(manifest, indent=2, ensure_ascii=False) + "\n",
                    )
                    manifest_written = True
                else:
                    zf.write(full_path, arcname=f"{folder_name}/{entry}")

            if not manifest_written:
                fallback_manifest = cls._load_and_normalize_manifest(
                    os.path.join(folder_path, "album.json"),
                    folder_name,
                    clean_tag_id,
                )
                zf.writestr(
                    f"{folder_name}/album.json",
                    json.dumps(fallback_manifest, indent=2, ensure_ascii=False) + "\n",
                )
        return buffer.getvalue()

    def upload_album(self, folder_path: str, tag_id: str) -> bool:
        """Deploy an album directory via SMB (when mounted) or REST multipart ZIP upload."""
        clean_tag = str(tag_id or "").strip()
        if not clean_tag:
            self.last_error = "Keine gültige NFC-Kachel-ID angegeben."
            return False
        if not folder_path or not os.path.isdir(folder_path):
            self.last_error = f"Album-Ordner nicht gefunden: {folder_path}"
            return False

        folder_name = os.path.basename(os.path.normpath(folder_path)) or f"album_{clean_tag}"

        if self.smb_share_root and os.path.isdir(self.smb_share_root):
            return self._upload_via_smb(folder_path, folder_name, clean_tag)

        zip_bytes = self._build_album_zip(folder_path, folder_name, clean_tag)
        try:
            self._request_json(
                "POST",
                "/api/library/upload",
                files={"file": (f"{folder_name}.zip", zip_bytes, "application/zip")},
                data={"tag_id": clean_tag, "folder_name": folder_name},
                timeout=max(self.timeout, 30.0),
            )
            return True
        except TransportError as exc:
            logger.warning("REST album upload failed for '%s': %s", folder_name, exc)
            return False


class CloudRelayTransport(IBoxTransport):
    """Placeholder interface for future encrypted Cloud Relay / MQTT administration."""

    def __init__(self, relay_url: str, device_id: str, auth_token: str = "") -> None:
        self.relay_url: str = relay_url
        self.device_id: str = device_id
        self.auth_token: str = auth_token
        self.last_error: Optional[str] = None

    def _not_implemented(self) -> NoReturn:
        raise NotImplementedError(
            "CloudRelayTransport is reserved for future remote relay deployment."
        )

    def check_connection(self) -> ConnectionHealth:
        self._not_implemented()

    def get_status(self) -> dict[str, Any]:
        self._not_implemented()

    def get_settings(self) -> dict[str, Any]:
        self._not_implemented()

    def update_settings(self, settings: dict[str, Any]) -> bool:
        self._not_implemented()

    def upload_album(self, folder_path: str, tag_id: str) -> bool:
        self._not_implemented()

    def get_last_unknown_tag(self) -> Optional[str]:
        self._not_implemented()

    def get_library(self) -> list[dict[str, Any]]:
        self._not_implemented()

    def get_statistics(self) -> dict[str, Any]:
        self._not_implemented()

    def get_album_statistics(self, album_id: str) -> dict[str, Any]:
        self._not_implemented()

    def rescan_library(self) -> bool:
        self._not_implemented()

    def reboot_device(self) -> bool:
        self._not_implemented()

    def restart_player(self) -> bool:
        self._not_implemented()

    def shutdown_device(self) -> bool:
        self._not_implemented()
