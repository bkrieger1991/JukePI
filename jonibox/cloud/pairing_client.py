"""HTTP pairing client for /api/device/pairing/init and /api/device/pairing/poll."""

from dataclasses import dataclass
import logging
import time
from typing import Optional

import httpx

logger = logging.getLogger(__name__)


@dataclass
class PairingSessionInfo:
    """Active pairing session details returned by /api/device/pairing/init."""

    pairing_id: str
    code: str
    poll_secret: str
    expires_in_seconds: int
    verify_url: str
    created_at_monotonic: float


@dataclass
class PairingPollResponse:
    """Single poll response from /api/device/pairing/poll."""

    status: str  # "pending" | "approved" | "expired"
    device_id: Optional[str] = None
    device_token: Optional[str] = None


@dataclass
class PairingState:
    """UI-facing pairing state displayed by PairingScreen on the 800x480 display."""

    status: str = "initializing"  # "initializing" | "pending" | "expired" | "error"
    code: str = ""
    verify_url: str = ""
    expires_at_monotonic: float = 0.0
    error_message: str = ""


class PairingError(RuntimeError):
    """Raised when pairing HTTP communication fails."""


class PairingClient:
    """Handles unauthenticated pairing initiation and polling against JoniBox Cloud."""

    def __init__(
        self,
        server_url: str,
        timeout_seconds: float = 10.0,
        http_client: Optional[httpx.Client] = None,
    ) -> None:
        self.server_url: str = server_url.strip().rstrip("/")
        self.timeout_seconds: float = timeout_seconds
        self._external_client: Optional[httpx.Client] = http_client

    def _get_client(self) -> tuple[httpx.Client, bool]:
        if self._external_client is not None:
            return self._external_client, False
        return httpx.Client(timeout=self.timeout_seconds), True

    def init_pairing(self, hardware_id: str, software_version: str = "3.0.0") -> PairingSessionInfo:
        """Request a new 6-digit pairing code and QR verification URL from the cloud."""
        url = f"{self.server_url}/api/device/pairing/init"
        client, should_close = self._get_client()
        try:
            response = client.post(
                url,
                json={
                    "hardware_id": hardware_id,
                    "software_version": software_version,
                },
            )
            response.raise_for_status()
            data = response.json()
            return PairingSessionInfo(
                pairing_id=str(data["pairing_id"]),
                code=str(data["code"]),
                poll_secret=str(data["poll_secret"]),
                expires_in_seconds=int(data.get("expires_in_seconds", 600)),
                verify_url=str(data["verify_url"]),
                created_at_monotonic=time.monotonic(),
            )
        except httpx.TimeoutException as exc:
            raise PairingError("Zeitüberschreitung – Server antwortet nicht. Bitte WLAN prüfen.") from exc
        except httpx.ConnectError as exc:
            raise PairingError("Keine Verbindung zum Server – bitte WLAN prüfen.") from exc
        except (httpx.HTTPError, KeyError, ValueError) as exc:
            raise PairingError(f"Kopplung fehlgeschlagen: {exc}") from exc
        finally:
            if should_close:
                client.close()

    def poll_once(self, pairing_id: str, poll_secret: str) -> PairingPollResponse:
        """Poll pairing session status once and return pending, expired, or approved."""
        url = f"{self.server_url}/api/device/pairing/poll"
        client, should_close = self._get_client()
        try:
            response = client.post(
                url,
                json={
                    "pairing_id": pairing_id,
                    "poll_secret": poll_secret,
                },
            )
            if response.status_code == 401:
                return PairingPollResponse(status="expired")
            response.raise_for_status()
            data = response.json()
            status = str(data.get("status") or "expired").lower()
            if status == "approved":
                return PairingPollResponse(
                    status="approved",
                    device_id=str(data["device_id"]),
                    device_token=str(data["device_token"]),
                )
            if status == "pending":
                return PairingPollResponse(status="pending")
            return PairingPollResponse(status="expired")
        except httpx.TimeoutException as exc:
            raise PairingError("Zeitüberschreitung beim Prüfen der Kopplung.") from exc
        except httpx.ConnectError as exc:
            raise PairingError("Keine Verbindung zum Server – bitte WLAN prüfen.") from exc
        except (httpx.HTTPError, KeyError, ValueError) as exc:
            raise PairingError(f"Fehler beim Abfragen der Kopplung: {exc}") from exc
        finally:
            if should_close:
                client.close()
