"""800x480 touchscreen pairing view displaying a QR code and 6-digit pairing code."""

import io
import logging
import time
from typing import Any, Callable, Optional

from PIL import Image
import pygame
import segno

from jonibox.cloud.pairing_client import PairingState

logger = logging.getLogger(__name__)


def build_qr_pil_image(verify_url: str, target_size: int = 260) -> Image.Image:
    """Generate a crisp RGB Pillow QR code image for the given verification URL."""
    qr = segno.make(verify_url, error="m")
    buffer = io.BytesIO()
    qr.save(buffer, kind="png", scale=8, border=2, dark="#10141A", light="#FFFFFF")
    buffer.seek(0)
    with Image.open(buffer) as img:
        rgb = img.convert("RGB")
        return rgb.resize((target_size, target_size), Image.Resampling.NEAREST)


class PairingScreen:
    """Renders the JoniBox Cloud pairing screen (800x480) with >= 60x60 px touch button."""

    QR_BOX_RECT: pygame.Rect = pygame.Rect(52, 96, 288, 288)
    QR_IMAGE_SIZE: int = 260
    REFRESH_BUTTON_RECT: pygame.Rect = pygame.Rect(400, 344, 344, 68)

    def __init__(self, on_request_new_code: Optional[Callable[[], None]] = None) -> None:
        self._on_request_new_code = on_request_new_code
        self._cached_url: str = ""
        self._cached_qr_surface: Optional[pygame.Surface] = None

    def set_refresh_callback(self, callback: Optional[Callable[[], None]]) -> None:
        """Bind callback invoked when the user taps the 'Neuen Code' button."""
        self._on_request_new_code = callback

    def handle_event(self, event: pygame.event.Event) -> bool:
        """Handle touch/mouse clicks on the refresh button (>= 60x60 px)."""
        if event.type == pygame.MOUSEBUTTONDOWN and getattr(event, "button", 1) == 1:
            if self.REFRESH_BUTTON_RECT.collidepoint(event.pos):
                if self._on_request_new_code is not None:
                    self._on_request_new_code()
                return True
        return False

    def _get_qr_surface(self, verify_url: str) -> Optional[pygame.Surface]:
        if not verify_url:
            return None
        if verify_url == self._cached_url and self._cached_qr_surface is not None:
            return self._cached_qr_surface

        try:
            pil_img = build_qr_pil_image(verify_url, target_size=self.QR_IMAGE_SIZE)
            raw_bytes = pil_img.tobytes()
            surface = pygame.image.frombuffer(raw_bytes, pil_img.size, "RGB").convert()
            self._cached_url = verify_url
            self._cached_qr_surface = surface
            return surface
        except Exception as exc:
            logger.warning("Failed to render pairing QR surface: %s", exc)
            return None

    def draw(
        self,
        screen: pygame.Surface,
        fonts: dict[str, Any],
        pairing_state: Optional[PairingState],
        now_monotonic: Optional[float] = None,
    ) -> None:
        """Draw the 800x480 pairing layout with QR code, 6-digit code, status, and touch button."""
        state = pairing_state or PairingState(status="initializing")
        current_mono = time.monotonic() if now_monotonic is None else float(now_monotonic)

        # Outer card background
        outer = pygame.Rect(24, 24, 752, 432)
        pygame.draw.rect(screen, (22, 26, 35), outer, border_radius=24)
        pygame.draw.rect(screen, (46, 55, 74), outer, width=2, border_radius=24)

        # Left column: QR code card
        pygame.draw.rect(screen, (255, 255, 255), self.QR_BOX_RECT, border_radius=18)
        qr_surface = self._get_qr_surface(state.verify_url)
        if qr_surface is not None:
            qr_rect = qr_surface.get_rect(center=self.QR_BOX_RECT.center)
            screen.blit(qr_surface, qr_rect)
        else:
            placeholder = fonts["med"].render("QR-Code lädt …", True, (71, 85, 105))
            screen.blit(placeholder, placeholder.get_rect(center=self.QR_BOX_RECT.center))

        # Right column: Header, instructions, 6-digit code pill, status, refresh button
        title_surf = fonts["huge"].render("JoniBox koppeln", True, (241, 245, 249))
        screen.blit(title_surf, (400, 56))

        subtitle_surf = fonts["small"].render(
            "QR-Code scannen oder Code in der App eingeben:",
            True,
            (148, 163, 184),
        )
        screen.blit(subtitle_surf, (400, 108))

        # Code box
        code_box = pygame.Rect(400, 146, 344, 96)
        pygame.draw.rect(screen, (18, 21, 28), code_box, border_radius=16)
        pygame.draw.rect(screen, (43, 125, 233), code_box, width=2, border_radius=16)

        display_code = state.code if state.code else "--- ---"
        code_surf = fonts["hero"].render(display_code, True, (112, 174, 255))
        screen.blit(code_surf, code_surf.get_rect(center=code_box.center))

        # Status / error line
        status_text, status_color = self._format_status(state, current_mono)
        status_surf = fonts["small"].render(status_text[:48], True, status_color)
        screen.blit(status_surf, (400, 266))

        if state.status == "error":
            hint_surf = fonts["small"].render(
                "Bitte WLAN-Verbindung der JoniBox prüfen.",
                True,
                (248, 113, 113),
            )
            screen.blit(hint_surf, (400, 294))
        elif state.verify_url:
            short_url = state.verify_url.replace("https://", "").replace("http://", "")[:42]
            url_surf = fonts["small"].render(short_url, True, (100, 116, 139))
            screen.blit(url_surf, (400, 294))

        # Touch button: >= 60x60 px (344x68 px)
        pygame.draw.rect(screen, (43, 125, 233), self.REFRESH_BUTTON_RECT, border_radius=14)
        btn_surf = fonts["med"].render("↻ Neuen Code", True, (255, 255, 255))
        screen.blit(btn_surf, btn_surf.get_rect(center=self.REFRESH_BUTTON_RECT.center))

    @staticmethod
    def _format_status(state: PairingState, current_mono: float) -> tuple[str, tuple[int, int, int]]:
        if state.status == "error":
            return (
                state.error_message or "Keine Verbindung zum Server.",
                (248, 113, 113),
            )
        if state.status == "expired":
            return (
                state.error_message or "Code abgelaufen – bitte neu laden.",
                (251, 191, 36),
            )
        if state.status == "pending":
            remaining = max(0, int(state.expires_at_monotonic - current_mono))
            mins, secs = divmod(remaining, 60)
            return (
                f"Warte auf Bestätigung ({mins}:{secs:02d} Min.) …",
                (148, 163, 184),
            )
        return ("Verbinde mit JoniBox Cloud …", (148, 163, 184))
