"""Curated kids' web radio presets, radio-browser.info search, and stream validation."""

from dataclasses import dataclass
import io
import logging
import re
from typing import Any, Optional
from urllib.parse import urljoin

from PIL import Image, ImageDraw
import requests

from jonibox.library_scanner import is_valid_stream_url

logger = logging.getLogger(__name__)

RADIO_BROWSER_ENDPOINTS: tuple[str, ...] = (
    "https://de1.api.radio-browser.info/json/stations/search",
    "https://all.api.radio-browser.info/json/stations/search",
)

_PLAYLIST_CONTENT_TYPES: tuple[str, ...] = (
    "audio/x-mpegurl",
    "audio/mpegurl",
    "audio/x-scpls",
    "application/x-mpegurl",
)

_HLS_CONTENT_TYPES: tuple[str, ...] = (
    "application/vnd.apple.mpegurl",
    "application/x-mpegurl",
)

_PLS_FILE_RE = re.compile(r"^File\d+\s*=\s*(.+)$", re.IGNORECASE)


@dataclass
class RadioStationPreset:
    """Represents a curated or searched web radio station preset."""

    name: str
    stream_url: str
    subtitle: str = ""
    logo_url: Optional[str] = None
    country: str = "DE"
    codec: str = ""
    bitrate: int = 0

    @property
    def display_label(self) -> str:
        """Return a concise German label for preset/search selection menus."""
        meta_parts: list[str] = []
        if self.subtitle:
            meta_parts.append(self.subtitle)
        if self.codec:
            codec_part = f"{self.codec} {self.bitrate}k" if self.bitrate > 0 else self.codec
            meta_parts.append(codec_part)
        if meta_parts:
            return f"{self.name} ({', '.join(meta_parts)})"
        return self.name


@dataclass
class StreamCheckResult:
    """Outcome of testing a web radio stream URL before saving or deploying."""

    reachable: bool
    resolved_url: str
    content_type: str = ""
    icy_name: str = ""
    icy_genre: str = ""
    bitrate: Optional[int] = None
    error_message: Optional[str] = None
    resolved_from_playlist: bool = False


CURATED_KIDS_PRESETS: list[RadioStationPreset] = [
    RadioStationPreset(
        name="Die Maus zum Hören (WDR MausLive)",
        stream_url="https://wdr-diemaus-live.icecastssl.wdr.de/wdr/diemaus/live/mp3/128/stream.mp3",
        subtitle="WDR Kinderradio",
        codec="MP3",
        bitrate=128,
    ),
    RadioStationPreset(
        name="Radio TEDDY",
        stream_url="https://streamtdy.ir-media-tec.com/live/mp3-192/web/play.mp3",
        subtitle="Kinderradio & Hits",
        codec="MP3",
        bitrate=192,
    ),
    RadioStationPreset(
        name="TOGGO Radio",
        stream_url="https://radio.toggo.de/live/mp3-192",
        subtitle="Musik & Wissen für Kinder",
        codec="MP3",
        bitrate=192,
    ),
    RadioStationPreset(
        name="Radio TEDDY Kinderlieder",
        stream_url="https://streamtdy.ir-media-tec.com/kinderlieder/mp3-192/web/play.mp3",
        subtitle="Lieder zum Mitsingen",
        codec="MP3",
        bitrate=192,
    ),
    RadioStationPreset(
        name="NDR Info Spezial (Mikado)",
        stream_url="https://icecast.ndr.de/ndr/ndrinfospezial/live/mp3/128/stream.mp3",
        subtitle="NDR Kinderprogramm",
        codec="MP3",
        bitrate=128,
    ),
]


def _safe_int(value: Any, default: int = 0) -> int:
    try:
        return int(value)
    except (TypeError, ValueError):
        return default


def search_radio_browser(
    query: str,
    country_code: str = "DE",
    limit: int = 15,
    timeout: float = 6.0,
    session: Optional[requests.Session] = None,
) -> list[RadioStationPreset]:
    """Query radio-browser.info for matching web radio stations."""
    clean_query = str(query or "").strip()
    if not clean_query:
        return []

    params: dict[str, Any] = {
        "name": clean_query,
        "limit": max(1, min(50, int(limit))),
        "hidebroken": "true",
        "order": "clickcount",
        "reverse": "true",
    }
    clean_country = str(country_code or "").strip().upper()
    if clean_country:
        params["countrycode"] = clean_country

    client = session or requests
    headers = {"User-Agent": "JoniBoxManager/1.0"}
    last_exc: Optional[Exception] = None

    for endpoint in RADIO_BROWSER_ENDPOINTS:
        try:
            response = client.get(
                endpoint,
                params=params,
                headers=headers,
                timeout=timeout,
            )
            response.raise_for_status()
            payload = response.json()
            if not isinstance(payload, list):
                continue

            results: list[RadioStationPreset] = []
            seen_urls: set[str] = set()
            for item in payload:
                if not isinstance(item, dict):
                    continue
                raw_url = str(item.get("url_resolved") or item.get("url") or "").strip()
                if not is_valid_stream_url(raw_url) or raw_url in seen_urls:
                    continue
                seen_urls.add(raw_url)
                name = str(item.get("name") or "").strip() or "Webradio"
                tags = str(item.get("tags") or "").strip()
                subtitle = ", ".join(part.strip() for part in tags.split(",")[:2] if part.strip())
                logo = str(item.get("favicon") or "").strip()
                logo_url = logo if is_valid_stream_url(logo) else None
                results.append(
                    RadioStationPreset(
                        name=name,
                        stream_url=raw_url,
                        subtitle=subtitle,
                        logo_url=logo_url,
                        country=str(item.get("countrycode") or clean_country or "").strip(),
                        codec=str(item.get("codec") or "").strip().upper(),
                        bitrate=max(0, _safe_int(item.get("bitrate"), 0)),
                    )
                )
            return results
        except Exception as exc:
            last_exc = exc
            logger.debug("radio-browser query failed on %s: %s", endpoint, exc)

    if last_exc is not None:
        raise RuntimeError(f"Sendersuche fehlgeschlagen: {last_exc}") from last_exc
    return []


def resolve_playlist_url(base_url: str, body: str) -> Optional[str]:
    """Extract the first valid HTTP(S) stream URL from an M3U or PLS playlist body."""
    if not body:
        return None
    lines = [line.strip() for line in str(body).splitlines() if line.strip()]
    if not lines:
        return None

    # PLS format: File1=https://...
    for line in lines:
        pls_match = _PLS_FILE_RE.match(line)
        if pls_match:
            candidate = urljoin(base_url, pls_match.group(1).strip())
            if is_valid_stream_url(candidate):
                return candidate

    # M3U / HLS: skip metadata comments; return first HTTP(S) stream entry if not HLS segments
    is_hls_media_playlist = any(
        line.startswith("#EXTINF:") or line.startswith("#EXT-X-TARGETDURATION")
        for line in lines
    )
    if is_hls_media_playlist:
        return None

    for line in lines:
        if line.startswith("#"):
            continue
        candidate = urljoin(base_url, line)
        if is_valid_stream_url(candidate):
            return candidate
    return None


def _format_stream_request_error(exc: requests.RequestException) -> str:
    """Translate low-level requests/urllib3 exceptions into concise German user messages."""
    if isinstance(exc, requests.exceptions.Timeout):
        return "Zeitüberschreitung beim Verbinden zum Stream-Server."
    if isinstance(exc, requests.exceptions.SSLError):
        return "SSL/TLS-Fehler beim Verbinden (Stream-URL evtl. veraltet oder kein gültiges HTTPS)."
    if isinstance(exc, requests.exceptions.ConnectionError):
        detail = str(exc).lower()
        if (
            "nameresolutionerror" in detail
            or "getaddrinfo" in detail
            or "failed to resolve" in detail
        ):
            return "Stream-Server nicht gefunden (DNS-Fehler – URL evtl. veraltet)."
        return "Verbindung zum Stream-Server fehlgeschlagen."
    return f"Stream nicht erreichbar: {exc}"


def test_radio_stream(
    url: str,
    timeout: float = 6.0,
    session: Optional[requests.Session] = None,
) -> StreamCheckResult:
    """Validate reachability, playlist resolution, and audio headers for a stream URL."""
    clean_url = str(url or "").strip()
    if not is_valid_stream_url(clean_url):
        return StreamCheckResult(
            reachable=False,
            resolved_url="",
            error_message="Ungültige Stream-URL (nur http:// oder https:// erlaubt).",
        )

    client = session or requests
    headers = {
        "Icy-MetaData": "1",
        "User-Agent": "JoniBoxManager/1.0",
    }

    try:
        response = client.get(
            clean_url,
            headers=headers,
            stream=True,
            timeout=timeout,
            allow_redirects=True,
        )
    except requests.RequestException as exc:
        return StreamCheckResult(
            reachable=False,
            resolved_url=clean_url,
            error_message=_format_stream_request_error(exc),
        )

    try:
        final_url = str(getattr(response, "url", None) or clean_url).strip() or clean_url
        if not is_valid_stream_url(final_url):
            final_url = clean_url

        if response.status_code >= 400:
            return StreamCheckResult(
                reachable=False,
                resolved_url=final_url,
                error_message=f"Server antwortet mit HTTP {response.status_code}.",
            )

        raw_ct = str(response.headers.get("content-type") or "").split(";", 1)[0].strip().lower()
        icy_name = str(response.headers.get("icy-name") or "").strip()
        icy_genre = str(response.headers.get("icy-genre") or "").strip()
        raw_br = response.headers.get("icy-br")
        bitrate = _safe_int(raw_br, 0) or None

        if raw_ct.startswith("text/html"):
            return StreamCheckResult(
                reachable=False,
                resolved_url=final_url,
                content_type=raw_ct,
                error_message="Die URL liefert eine Webseite (HTML) statt eines Audiostreams.",
            )

        lowered_path = final_url.lower().split("?", 1)[0]
        is_pls_or_m3u = raw_ct in _PLAYLIST_CONTENT_TYPES or lowered_path.endswith((".m3u", ".pls"))
        is_hls = raw_ct in _HLS_CONTENT_TYPES or lowered_path.endswith(".m3u8")

        if is_pls_or_m3u and not is_hls:
            snippet = ""
            try:
                raw_chunk = next(response.iter_content(chunk_size=16384), b"")
                snippet = raw_chunk.decode("utf-8", errors="replace") if raw_chunk else ""
            except Exception:
                snippet = ""
            resolved = resolve_playlist_url(final_url, snippet)
            if resolved:
                return StreamCheckResult(
                    reachable=True,
                    resolved_url=resolved,
                    content_type=raw_ct or "playlist",
                    icy_name=icy_name,
                    icy_genre=icy_genre,
                    bitrate=bitrate,
                    resolved_from_playlist=True,
                )

        has_audio_hint = (
            raw_ct.startswith("audio/")
            or raw_ct in ("application/ogg", "application/octet-stream", *_HLS_CONTENT_TYPES)
            or bool(icy_name)
            or bool(response.headers.get("icy-metaint"))
            or is_hls
            or not raw_ct
        )
        if not has_audio_hint:
            return StreamCheckResult(
                reachable=False,
                resolved_url=final_url,
                content_type=raw_ct,
                error_message=f"Unerwarteter Inhaltstyp: {raw_ct}",
            )

        return StreamCheckResult(
            reachable=True,
            resolved_url=final_url,
            content_type=raw_ct or ("hls" if is_hls else "audio/mpeg"),
            icy_name=icy_name,
            icy_genre=icy_genre,
            bitrate=bitrate,
        )
    finally:
        try:
            response.close()
        except Exception:
            pass


def generate_radio_fallback_cover(
    title: str = "Webradio",
    subtitle: str = "",
    target_size: int = 600,
) -> bytes:
    """Render a clean square radio-wave JPEG cover when no station logo is provided."""
    size = max(500, int(target_size))
    img = Image.new("RGB", (size, size), (22, 30, 44))
    draw = ImageDraw.Draw(img)

    margin = int(size * 0.08)
    draw.rounded_rectangle(
        (margin, margin, size - margin, size - margin),
        radius=int(size * 0.09),
        fill=(30, 40, 58),
        outline=(56, 189, 248),
        width=max(5, size // 95),
    )

    cx = size // 2
    cy = size // 2
    for idx, factor in enumerate((0.30, 0.21, 0.12)):
        rad = int(size * factor)
        color = (56, 189, 248) if idx != 1 else (43, 125, 233)
        draw.ellipse(
            (cx - rad, cy - rad, cx + rad, cy + rad),
            outline=color,
            width=max(6, size // 60),
        )

    dot_r = int(size * 0.055)
    draw.ellipse(
        (cx - dot_r, cy - dot_r, cx + dot_r, cy + dot_r),
        fill=(231, 76, 60),
    )

    buffer = io.BytesIO()
    img.save(buffer, format="JPEG", quality=90)
    return buffer.getvalue()
