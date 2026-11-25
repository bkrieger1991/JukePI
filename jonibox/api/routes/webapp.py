"""Public routes serving the unified Mobile Parent PWA and HTTPS Root CA setup wizard."""

import mimetypes
import os
import socket
from typing import Any, Optional

from fastapi import APIRouter, HTTPException, Request
from fastapi.responses import FileResponse, Response

from jonibox.api.routes.status import get_wifi_status
from jonibox.config_manager import ConfigManager, resolve_ca_cert_path

_WEB_DIR = os.path.realpath(
    os.path.join(os.path.dirname(os.path.dirname(os.path.dirname(__file__))), "web")
)

_EXTRA_MIME_TYPES: dict[str, str] = {
    ".js": "application/javascript; charset=utf-8",
    ".mjs": "application/javascript; charset=utf-8",
    ".css": "text/css; charset=utf-8",
    ".html": "text/html; charset=utf-8",
    ".webmanifest": "application/manifest+json; charset=utf-8",
    ".png": "image/png",
    ".svg": "image/svg+xml",
    ".json": "application/json; charset=utf-8",
}


def _resolve_web_asset(relative_path: str) -> str:
    """Resolve a static web asset path safely inside jonibox/web/."""
    clean = str(relative_path or "").replace("\\", "/").lstrip("/")
    if not clean or ".." in clean.split("/"):
        raise HTTPException(status_code=400, detail="Ungültiger Dateipfad.")
    target = os.path.realpath(os.path.join(_WEB_DIR, clean))
    try:
        common = os.path.commonpath([_WEB_DIR, target])
    except ValueError as exc:
        raise HTTPException(status_code=400, detail="Ungültiger Dateipfad.") from exc
    if common != _WEB_DIR or target == _WEB_DIR or not os.path.isfile(target):
        raise HTTPException(status_code=404, detail="Ressource nicht gefunden.")
    return target


def _guess_media_type(path: str) -> str:
    ext = os.path.splitext(path)[1].lower()
    if ext in _EXTRA_MIME_TYPES:
        return _EXTRA_MIME_TYPES[ext]
    guessed, _ = mimetypes.guess_type(path)
    return guessed or "application/octet-stream"


def create_webapp_router(
    config_manager: ConfigManager,
    ca_cert_path: Optional[str] = None,
) -> APIRouter:
    """Create the public router serving the root PWA shell, Service Worker, and CA setup."""
    router = APIRouter(tags=["webapp"])

    @router.get("/")
    def get_pwa_index() -> FileResponse:
        return FileResponse(
            _resolve_web_asset("index.html"),
            media_type="text/html; charset=utf-8",
            headers={"Cache-Control": "no-cache"},
        )

    @router.get("/manifest.webmanifest")
    def get_manifest() -> FileResponse:
        return FileResponse(
            _resolve_web_asset("manifest.webmanifest"),
            media_type="application/manifest+json; charset=utf-8",
            headers={"Cache-Control": "no-cache"},
        )

    @router.get("/sw.js")
    def get_service_worker() -> FileResponse:
        return FileResponse(
            _resolve_web_asset("sw.js"),
            media_type="application/javascript; charset=utf-8",
            headers={
                "Service-Worker-Allowed": "/",
                "Cache-Control": "no-cache",
            },
        )

    @router.get("/web/{asset_path:path}")
    def get_web_asset(asset_path: str) -> FileResponse:
        resolved = _resolve_web_asset(asset_path)
        return FileResponse(
            resolved,
            media_type=_guess_media_type(resolved),
        )

    @router.get("/setup")
    def get_https_setup_page() -> FileResponse:
        return FileResponse(
            _resolve_web_asset("setup.html"),
            media_type="text/html; charset=utf-8",
            headers={"Cache-Control": "no-cache"},
        )

    @router.get("/setup/ca.crt")
    def download_root_ca() -> Response:
        cert_path = ca_cert_path or resolve_ca_cert_path()
        if not cert_path or not os.path.isfile(cert_path) or not cert_path.lower().endswith(".crt"):
            raise HTTPException(
                status_code=404,
                detail="Lokales Root-CA-Zertifikat wurde auf dieser JoniBox noch nicht erstellt.",
            )
        with open(cert_path, "rb") as handle:
            cert_bytes = handle.read()
        return Response(
            content=cert_bytes,
            media_type="application/x-x509-ca-cert",
            headers={
                "Content-Disposition": 'attachment; filename="jonibox-rootCA.crt"',
                "Cache-Control": "no-store",
            },
        )

    @router.get("/setup/status")
    def get_https_setup_status(request: Request) -> dict[str, Any]:
        cfg = config_manager.get_config()
        cert_path = ca_cert_path or resolve_ca_cert_path()
        ca_available = bool(
            cert_path and os.path.isfile(cert_path) and cert_path.lower().endswith(".crt")
        )
        wifi = get_wifi_status()
        forwarded_proto = (request.headers.get("x-forwarded-proto") or "").strip().lower()
        is_https = request.url.scheme == "https" or forwarded_proto == "https"
        return {
            "status": "ok",
            "device_name": cfg.device_name,
            "hostname": wifi.get("hostname") or socket.gethostname(),
            "ip_address": wifi.get("ip_address") or "127.0.0.1",
            "ca_available": ca_available,
            "https_active": is_https,
            "https_configured": ca_available,
        }

    return router
