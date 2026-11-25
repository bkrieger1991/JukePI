"""Network transport abstraction and LAN/Cloud implementations for JoniBox Manager."""

from abc import ABC, abstractmethod
import io
import json
import logging
import os
import shutil
import time
from typing import Any, NoReturn, Optional
from urllib.parse import quote, urlparse
import zipfile

import requests

from jonibox.config_manager import JoniBoxConfig
from jonibox.nfc_utils import normalize_tag_id
from jonibox_manager.models import (
    ConnectionHealth,
    DeviceStatus,
    LibraryStatisticsOverview,
)

logger = logging.getLogger(__name__)


class TransportError(Exception):
    """Raised when communication with the JoniBox backend fails."""

    def __init__(
        self,
        message: str,
        status_code: Optional[int] = None,
        payload: Optional[dict[str, Any]] = None,
    ) -> None:
        super().__init__(message)
        self.status_code: Optional[int] = status_code
        self.payload: Optional[dict[str, Any]] = payload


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

    def get_announcement_presets(self) -> list[dict[str, str]]:
        """Return curated German household announcement presets from the JoniBox."""
        raise NotImplementedError

    def send_tts_announcement(
        self,
        text: str = "",
        icon: str = "📢",
        preset_id: Optional[str] = None,
        resume_playback: bool = True,
    ) -> dict[str, Any]:
        """Trigger a preset or custom TTS announcement on the JoniBox."""
        raise NotImplementedError

    def dismiss_announcement(self) -> bool:
        """Dismiss any active announcement on the JoniBox."""
        raise NotImplementedError

    def get_alarms(self) -> dict[str, Any]:
        """Return configured alarms and active alarm runtime telemetry."""
        raise NotImplementedError

    def get_alarm_sounds(self) -> list[dict[str, str]]:
        """Return available local MP3 alarm ringtones from Alarms/."""
        raise NotImplementedError

    def create_alarm(self, alarm_data: dict[str, Any]) -> dict[str, Any]:
        """Create a new scheduled alarm on the JoniBox."""
        raise NotImplementedError

    def update_alarm(self, alarm_id: str, alarm_data: dict[str, Any]) -> dict[str, Any]:
        """Update an existing scheduled alarm on the JoniBox."""
        raise NotImplementedError

    def delete_alarm(self, alarm_id: str) -> bool:
        """Delete a configured alarm from the JoniBox."""
        raise NotImplementedError

    def toggle_alarm(self, alarm_id: str, enabled: Optional[bool] = None) -> dict[str, Any]:
        """Enable, disable, or flip an existing alarm."""
        raise NotImplementedError

    def test_alarm(self, alarm_id: str) -> dict[str, Any]:
        """Trigger a short live test ring for the given alarm."""
        raise NotImplementedError

    def snooze_alarm(self) -> bool:
        """Snooze an actively ringing alarm."""
        raise NotImplementedError

    def dismiss_alarm(self) -> bool:
        """Dismiss an actively ringing or snoozed alarm."""
        raise NotImplementedError

    def get_album_cover_bytes(self, album_id: str) -> Optional[bytes]:
        """Fetch raw cover image bytes for a library album, or None if missing."""
        raise NotImplementedError

    def update_album(self, album_id: str, changes: dict[str, Any]) -> dict[str, Any]:
        """Update metadata or NFC tag assignment for an existing album."""
        raise NotImplementedError

    def upload_album_cover(
        self,
        album_id: str,
        image_bytes: bytes,
        filename: str = "cover.jpg",
    ) -> dict[str, Any]:
        """Upload and replace cover artwork for an existing album."""
        raise NotImplementedError

    def reset_album_progress(self, album_id: str) -> dict[str, Any]:
        """Reset saved audiobook track and position progress to zero."""
        raise NotImplementedError

    def reset_album_statistics(self, album_id: str) -> dict[str, Any]:
        """Reset playback statistics for a single library album."""
        raise NotImplementedError

    def download_backup_snapshot(self, include_secrets: bool = False) -> tuple[bytes, str]:
        """Download a compact metadata & state snapshot ZIP from the JoniBox."""
        raise NotImplementedError

    def restore_backup_snapshot(
        self,
        zip_bytes: bytes,
        *,
        restore_config: bool = True,
        restore_alarms: bool = True,
        restore_library_metadata: bool = True,
        restore_statistics: bool = True,
        dry_run: bool = False,
    ) -> dict[str, Any]:
        """Preview or apply a snapshot ZIP restore on the JoniBox."""
        raise NotImplementedError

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
        use_https: bool = False,
        ca_bundle_path: Optional[str] = None,
    ) -> None:
        self.host: str
        self.port: int
        self.host, self.port = normalize_host_port(host, port)
        self.api_token: str = str(api_token or "").strip()
        self.timeout: float = max(0.2, float(timeout))
        self.smb_share_root: Optional[str] = smb_share_root
        self._session: requests.Session = session or requests.Session()
        self.use_https: bool = bool(use_https)
        self.ca_bundle_path: Optional[str] = (
            str(ca_bundle_path).strip() if ca_bundle_path else None
        )
        self.last_error: Optional[str] = None
        self.last_updated_settings: Optional[dict[str, Any]] = None

    @property
    def base_url(self) -> str:
        """Return the active HTTP or HTTPS base URL for API requests."""
        scheme = "https" if self.use_https else "http"
        if (self.use_https and self.port == 443) or (not self.use_https and self.port == 80):
            return f"{scheme}://{self.host}"
        return f"{scheme}://{self.host}:{self.port}"

    def _verify_param(self) -> Any:
        """Return the requests TLS verification parameter for HTTPS connections."""
        if not self.use_https:
            return True
        if self.ca_bundle_path:
            return self.ca_bundle_path
        return True

    def configure(
        self,
        host: Optional[str] = None,
        port: Optional[int] = None,
        api_token: Optional[str] = None,
        smb_share_root: Optional[str] = None,
        use_https: Optional[bool] = None,
        ca_bundle_path: Optional[str] = None,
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
        if use_https is not None:
            self.use_https = bool(use_https)
        if ca_bundle_path is not None:
            self.ca_bundle_path = str(ca_bundle_path).strip() or None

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
                verify=self._verify_param(),
            )
        except requests.RequestException as exc:
            self.last_error = f"Verbindung zu {self.base_url} fehlgeschlagen: {exc}"
            raise TransportError(self.last_error) from exc

        if response.status_code == 401:
            self.last_error = "API-Token erforderlich oder ungültig (HTTP 401)."
            raise TransportError(self.last_error, status_code=401)

        if not response.ok:
            detail = self._extract_error_detail(response)
            parsed_err: Optional[dict[str, Any]] = None
            try:
                raw_err = response.json()
                if isinstance(raw_err, dict):
                    parsed_err = raw_err
            except ValueError:
                parsed_err = None
            self.last_error = f"HTTP {response.status_code}: {detail}"
            raise TransportError(
                self.last_error,
                status_code=response.status_code,
                payload=parsed_err,
            )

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
                verify=self._verify_param(),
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
            use_https=self.use_https,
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

    def get_announcement_presets(self) -> list[dict[str, str]]:
        """Fetch curated German household announcement presets from GET /api/announce/presets."""
        payload = self._request_json("GET", "/api/announce/presets")
        presets = payload.get("presets", [])
        return [item for item in presets if isinstance(item, dict)]

    def send_tts_announcement(
        self,
        text: str = "",
        icon: str = "📢",
        preset_id: Optional[str] = None,
        resume_playback: bool = True,
    ) -> dict[str, Any]:
        """Trigger a preset or free-text TTS announcement via POST /api/announce/tts."""
        body: dict[str, Any] = {
            "text": str(text or ""),
            "icon": str(icon or "📢"),
            "resume_playback": bool(resume_playback),
        }
        if preset_id:
            body["preset_id"] = str(preset_id)
        try:
            return self._request_json(
                "POST",
                "/api/announce/tts",
                json_body=body,
                timeout=max(self.timeout, 8.0),
            )
        except TransportError as exc:
            if "HTTP 404" in str(exc):
                msg = (
                    "Durchsage-Endpunkt auf der JoniBox nicht gefunden (HTTP 404). "
                    "Bitte aktuelle Software per deploy.ps1 auf dem Raspberry Pi installieren."
                )
                self.last_error = msg
                raise TransportError(msg) from exc
            raise

    def dismiss_announcement(self) -> bool:
        """Dismiss any active announcement via POST /api/announce/dismiss."""
        try:
            self._request_json("POST", "/api/announce/dismiss")
            return True
        except TransportError as exc:
            if "HTTP 404" in str(exc):
                self.last_error = (
                    "Durchsage-Endpunkt auf der JoniBox nicht gefunden (HTTP 404). "
                    "Bitte aktuelle Software per deploy.ps1 auf dem Raspberry Pi installieren."
                )
            logger.warning("Action /api/announce/dismiss failed on %s: %s", self.base_url, self.last_error or exc)
            return False

    def get_webapp_url(
        self,
        include_token: bool = True,
        host_override: Optional[str] = None,
        use_https: Optional[bool] = None,
    ) -> str:
        """Build the smartphone-accessible root URL for the unified JoniBox Parent PWA."""
        https_enabled = self.use_https if use_https is None else bool(use_https)
        target_host = str(host_override or "").strip() or self.host
        if https_enabled:
            base = f"https://{target_host}/"
        else:
            port_part = "" if self.port == 80 else f":{self.port}"
            base = f"http://{target_host}{port_part}/"
        if include_token and self.api_token:
            return f"{base}?token={quote(self.api_token, safe='')}"
        return base

    def get_setup_url(self, host_override: Optional[str] = None) -> str:
        """Build the HTTP URL for one-time Root CA certificate onboarding (/setup)."""
        target_host = str(host_override or "").strip() or self.host
        port_part = "" if self.port == 80 else f":{self.port}"
        return f"http://{target_host}{port_part}/setup"

    def get_announce_webapp_url(
        self,
        include_token: bool = True,
        host_override: Optional[str] = None,
    ) -> str:
        """Build the smartphone-accessible root URL for the JoniBox Parent PWA."""
        return self.get_webapp_url(
            include_token=include_token,
            host_override=host_override,
        )

    def get_alarms(self) -> dict[str, Any]:
        """Fetch configured alarms and runtime state from GET /api/alarms."""
        return self._request_json("GET", "/api/alarms")

    def get_alarm_sounds(self) -> list[dict[str, str]]:
        """Fetch available local MP3 alarm sounds from GET /api/alarms/sounds."""
        payload = self._request_json("GET", "/api/alarms/sounds")
        sounds = payload.get("sounds", [])
        return [item for item in sounds if isinstance(item, dict)]

    def create_alarm(self, alarm_data: dict[str, Any]) -> dict[str, Any]:
        """Create a new alarm via POST /api/alarms."""
        return self._request_json("POST", "/api/alarms", json_body=alarm_data)

    def update_alarm(self, alarm_id: str, alarm_data: dict[str, Any]) -> dict[str, Any]:
        """Update an existing alarm via PUT /api/alarms/{alarm_id}."""
        clean_id = quote(str(alarm_id or "").strip(), safe="")
        return self._request_json("PUT", f"/api/alarms/{clean_id}", json_body=alarm_data)

    def delete_alarm(self, alarm_id: str) -> bool:
        """Delete an alarm via DELETE /api/alarms/{alarm_id}."""
        clean_id = quote(str(alarm_id or "").strip(), safe="")
        try:
            self._request_json("DELETE", f"/api/alarms/{clean_id}")
            return True
        except TransportError as exc:
            logger.warning("Failed to delete alarm '%s': %s", alarm_id, exc)
            return False

    def toggle_alarm(self, alarm_id: str, enabled: Optional[bool] = None) -> dict[str, Any]:
        """Enable, disable, or flip an alarm via POST /api/alarms/{alarm_id}/toggle."""
        clean_id = quote(str(alarm_id or "").strip(), safe="")
        body = {"enabled": bool(enabled)} if enabled is not None else {}
        return self._request_json("POST", f"/api/alarms/{clean_id}/toggle", json_body=body)

    def test_alarm(self, alarm_id: str) -> dict[str, Any]:
        """Trigger a short live test ring via POST /api/alarms/{alarm_id}/test."""
        clean_id = quote(str(alarm_id or "").strip(), safe="")
        return self._request_json("POST", f"/api/alarms/{clean_id}/test")

    def snooze_alarm(self) -> bool:
        """Snooze the currently ringing alarm via POST /api/alarms/snooze."""
        return self._post_action("/api/alarms/snooze")

    def dismiss_alarm(self) -> bool:
        """Dismiss an active or snoozed alarm via POST /api/alarms/dismiss."""
        return self._post_action("/api/alarms/dismiss")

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

    def get_album_cover_bytes(self, album_id: str) -> Optional[bytes]:
        """Fetch raw cover bytes via GET /api/library/{album_id}/cover."""
        clean_id = quote(str(album_id or "").strip(), safe="")
        if not clean_id:
            return None
        url = f"{self.base_url}/api/library/{clean_id}/cover"
        try:
            resp = self._session.get(
                url,
                headers=self._build_headers(),
                timeout=self.timeout,
                verify=self._verify_param(),
            )
        except requests.RequestException:
            return None
        if resp.status_code == 404 or not resp.ok or not resp.content:
            return None
        return bytes(resp.content)

    def update_album(self, album_id: str, changes: dict[str, Any]) -> dict[str, Any]:
        """Partially update album metadata or NFC tag via PATCH /api/library/{album_id}."""
        clean_id = quote(str(album_id or "").strip(), safe="")
        if not clean_id:
            raise TransportError("Ungültige Album-ID.")
        return self._request_json(
            "PATCH",
            f"/api/library/{clean_id}",
            json_body=changes,
            timeout=max(self.timeout, 8.0),
        )

    def upload_album_cover(
        self,
        album_id: str,
        image_bytes: bytes,
        filename: str = "cover.jpg",
    ) -> dict[str, Any]:
        """Upload replacement cover artwork via PUT /api/library/{album_id}/cover."""
        clean_id = quote(str(album_id or "").strip(), safe="")
        if not clean_id:
            raise TransportError("Ungültige Album-ID.")
        return self._request_json(
            "PUT",
            f"/api/library/{clean_id}/cover",
            files={"file": (filename or "cover.jpg", image_bytes, "image/jpeg")},
            timeout=max(self.timeout, 12.0),
        )

    def reset_album_progress(self, album_id: str) -> dict[str, Any]:
        """Reset saved audiobook progress via POST /api/library/{album_id}/reset-progress."""
        clean_id = quote(str(album_id or "").strip(), safe="")
        if not clean_id:
            raise TransportError("Ungültige Album-ID.")
        return self._request_json("POST", f"/api/library/{clean_id}/reset-progress")

    def reset_album_statistics(self, album_id: str) -> dict[str, Any]:
        """Reset album playback statistics via POST /api/library/{album_id}/reset-statistics."""
        clean_id = quote(str(album_id or "").strip(), safe="")
        if not clean_id:
            raise TransportError("Ungültige Album-ID.")
        return self._request_json("POST", f"/api/library/{clean_id}/reset-statistics")

    def download_backup_snapshot(self, include_secrets: bool = False) -> tuple[bytes, str]:
        """Download a compact snapshot ZIP via GET /api/backup/snapshot."""
        url = f"{self.base_url}/api/backup/snapshot"
        try:
            resp = self._session.get(
                url,
                params={"include_secrets": "true" if include_secrets else "false"},
                headers=self._build_headers(),
                timeout=max(self.timeout, 20.0),
                verify=self._verify_param(),
            )
        except requests.RequestException as exc:
            self.last_error = f"JoniBox nicht erreichbar: {exc}"
            raise TransportError(self.last_error) from exc

        if not resp.ok:
            detail = f"HTTP {resp.status_code}"
            try:
                payload = resp.json()
                if isinstance(payload, dict) and payload.get("detail"):
                    detail = str(payload["detail"])
            except ValueError:
                pass
            self.last_error = detail
            raise TransportError(detail, status_code=resp.status_code)

        cd = resp.headers.get("Content-Disposition", "")
        filename = "jonibox-snapshot.zip"
        if "filename=" in cd:
            part = cd.split("filename=", 1)[1].strip().strip('"').strip("'")
            if part:
                filename = part
        self.last_error = None
        return (bytes(resp.content), filename)

    def restore_backup_snapshot(
        self,
        zip_bytes: bytes,
        *,
        restore_config: bool = True,
        restore_alarms: bool = True,
        restore_library_metadata: bool = True,
        restore_statistics: bool = True,
        dry_run: bool = False,
    ) -> dict[str, Any]:
        """Upload and preview/restore a snapshot ZIP via POST /api/backup/restore."""
        return self._request_json(
            "POST",
            "/api/backup/restore",
            files={"file": ("jonibox-snapshot.zip", zip_bytes, "application/zip")},
            data={
                "restore_config": "true" if restore_config else "false",
                "restore_alarms": "true" if restore_alarms else "false",
                "restore_library_metadata": "true" if restore_library_metadata else "false",
                "restore_statistics": "true" if restore_statistics else "false",
                "dry_run": "true" if dry_run else "false",
            },
            timeout=max(self.timeout, 30.0),
        )

    def upload_album(self, folder_path: str, tag_id: str = "") -> bool:
        """Deploy an album directory via SMB (when mounted) or REST multipart ZIP upload."""
        clean_tag = normalize_tag_id(tag_id)
        if not folder_path or not os.path.isdir(folder_path):
            self.last_error = f"Album-Ordner nicht gefunden: {folder_path}"
            return False

        fallback_name = f"album_{clean_tag}" if clean_tag else "unassigned_album"
        folder_name = os.path.basename(os.path.normpath(folder_path)) or fallback_name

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

    def get_announcement_presets(self) -> list[dict[str, str]]:
        self._not_implemented()

    def send_tts_announcement(
        self,
        text: str = "",
        icon: str = "📢",
        preset_id: Optional[str] = None,
        resume_playback: bool = True,
    ) -> dict[str, Any]:
        self._not_implemented()

    def dismiss_announcement(self) -> bool:
        self._not_implemented()

    def get_alarms(self) -> dict[str, Any]:
        self._not_implemented()

    def get_alarm_sounds(self) -> list[dict[str, str]]:
        self._not_implemented()

    def create_alarm(self, alarm_data: dict[str, Any]) -> dict[str, Any]:
        self._not_implemented()

    def update_alarm(self, alarm_id: str, alarm_data: dict[str, Any]) -> dict[str, Any]:
        self._not_implemented()

    def delete_alarm(self, alarm_id: str) -> bool:
        self._not_implemented()

    def toggle_alarm(self, alarm_id: str, enabled: Optional[bool] = None) -> dict[str, Any]:
        self._not_implemented()

    def test_alarm(self, alarm_id: str) -> dict[str, Any]:
        self._not_implemented()

    def snooze_alarm(self) -> bool:
        self._not_implemented()

    def dismiss_alarm(self) -> bool:
        self._not_implemented()

    def get_album_cover_bytes(self, album_id: str) -> Optional[bytes]:
        self._not_implemented()

    def update_album(self, album_id: str, changes: dict[str, Any]) -> dict[str, Any]:
        self._not_implemented()

    def upload_album_cover(
        self,
        album_id: str,
        image_bytes: bytes,
        filename: str = "cover.jpg",
    ) -> dict[str, Any]:
        self._not_implemented()

    def reset_album_progress(self, album_id: str) -> dict[str, Any]:
        self._not_implemented()

    def reset_album_statistics(self, album_id: str) -> dict[str, Any]:
        self._not_implemented()

    def download_backup_snapshot(self, include_secrets: bool = False) -> tuple[bytes, str]:
        self._not_implemented()

    def restore_backup_snapshot(
        self,
        zip_bytes: bytes,
        *,
        restore_config: bool = True,
        restore_alarms: bool = True,
        restore_library_metadata: bool = True,
        restore_statistics: bool = True,
        dry_run: bool = False,
    ) -> dict[str, Any]:
        self._not_implemented()
