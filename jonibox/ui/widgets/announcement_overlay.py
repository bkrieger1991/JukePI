"""Fullscreen high-contrast touch banner for parent announcements on JoniBox."""

from typing import Any

import pygame

from jonibox.state_machine import StateMachine


def _measure_text_width(font: pygame.font.Font, text: str) -> int:
    """Measure pixel width of text safely, supporting mocked Pygame fonts in tests."""
    size_fn = getattr(font, "size", None)
    if callable(size_fn):
        try:
            measured = size_fn(text)
            if (
                isinstance(measured, tuple)
                and len(measured) >= 1
                and isinstance(measured[0], (int, float))
                and not isinstance(measured[0], bool)
            ):
                return int(measured[0])
        except Exception:
            pass
    return len(text) * 16


def _wrap_text(
    font: pygame.font.Font,
    text: str,
    max_width: int,
    max_lines: int = 4,
) -> list[str]:
    """Word-wrap German announcement text to fit inside max_width pixels."""
    clean = " ".join(str(text or "").split())
    if not clean:
        return []

    words = clean.split(" ")
    lines: list[str] = []
    current = ""

    for word in words:
        candidate = word if not current else f"{current} {word}"
        if _measure_text_width(font, candidate) <= max_width:
            current = candidate
            continue

        if current:
            lines.append(current)
            if len(lines) >= max_lines:
                break
            current = word
        else:
            # Break an unusually long unbroken token cleanly.
            lines.append(word[: max(1, len(word) - 1)] + "…")
            if len(lines) >= max_lines:
                current = ""
                break
            current = ""

    if current and len(lines) < max_lines:
        lines.append(current)

    if len(lines) == max_lines and words:
        joined = " ".join(lines)
        if len(joined) < len(clean):
            last = lines[-1]
            while last and _measure_text_width(font, last + "…") > max_width:
                last = last[:-1].rstrip()
            lines[-1] = (last + "…") if last else "…"

    return lines


class AnnouncementOverlay:
    """Modal 800x480 fullscreen banner rendered above any active screen mode."""

    SCREEN_WIDTH: int = 800
    SCREEN_HEIGHT: int = 480

    CARD_RECT: pygame.Rect = pygame.Rect(24, 20, 752, 440)
    HEADER_BADGE_RECT: pygame.Rect = pygame.Rect(190, 38, 420, 44)
    DISMISS_BUTTON_RECT: pygame.Rect = pygame.Rect(250, 378, 300, 64)

    TEXT_MAX_WIDTH: int = 660

    def handle_event(self, event: pygame.event.Event, state: StateMachine) -> bool:
        """Consume touch events while an announcement is active and handle dismiss taps."""
        if not state.is_announcement_active():
            return False

        if event.type == pygame.MOUSEBUTTONDOWN:
            state.notify_user_activity()
            if self.DISMISS_BUTTON_RECT.collidepoint(event.pos):
                state.dismiss_announcement()
            return True

        if event.type in (pygame.MOUSEMOTION, pygame.MOUSEBUTTONUP):
            return True

        return False

    def draw(
        self,
        screen: pygame.Surface,
        fonts: dict[str, pygame.font.Font],
        state: StateMachine,
    ) -> None:
        """Render the warm, high-contrast parent announcement banner."""
        status: dict[str, Any] = state.get_announcement_status()
        if not status.get("active"):
            return

        icon = str(status.get("icon") or "📢")
        text = str(status.get("text") or "Durchsage von Mama & Papa")
        phase = status.get("phase")

        screen.fill((14, 19, 28))

        # Warm glowing border and high-contrast inner card.
        pygame.draw.rect(screen, (255, 168, 52), self.CARD_RECT, width=4, border_radius=24)
        inner_rect = pygame.Rect(
            self.CARD_RECT.x + 4,
            self.CARD_RECT.y + 4,
            self.CARD_RECT.width - 8,
            self.CARD_RECT.height - 8,
        )
        pygame.draw.rect(screen, (26, 35, 50), inner_rect, border_radius=20)

        # Header badge.
        pygame.draw.rect(screen, (52, 68, 92), self.HEADER_BADGE_RECT, border_radius=22)
        pygame.draw.rect(screen, (255, 178, 72), self.HEADER_BADGE_RECT, width=2, border_radius=22)
        s_badge = fonts["med"].render("📢 Durchsage von Mama & Papa", True, (255, 224, 150))
        screen.blit(s_badge, s_badge.get_rect(center=self.HEADER_BADGE_RECT.center))

        # Hero icon.
        hero_font = fonts.get("hero", fonts["huge"])
        s_icon = hero_font.render(icon, True, (255, 240, 210))
        screen.blit(s_icon, s_icon.get_rect(center=(400, 134)))

        # Wrapped German announcement message.
        use_huge = len(text) <= 55
        text_font = fonts["huge"] if use_huge else fonts["title"]
        lines = _wrap_text(text_font, text, self.TEXT_MAX_WIDTH, max_lines=4)
        if len(lines) > 2 and use_huge:
            text_font = fonts["title"]
            lines = _wrap_text(text_font, text, self.TEXT_MAX_WIDTH, max_lines=4)

        line_height = 44 if text_font is fonts["huge"] else 36
        total_text_h = len(lines) * line_height
        start_y = max(172, 245 - (total_text_h // 2))
        for idx, line in enumerate(lines):
            s_line = text_font.render(line, True, (250, 252, 255))
            screen.blit(
                s_line,
                s_line.get_rect(center=(400, start_y + idx * line_height + (line_height // 2))),
            )

        # Footer phase indicator.
        if phase == "playing":
            s_phase = fonts["small"].render("🔊 Durchsage läuft …", True, (255, 200, 110))
            screen.blit(s_phase, s_phase.get_rect(center=(400, 354)))

        # Large >= 60x60 touch dismiss button.
        pygame.draw.rect(screen, (38, 165, 96), self.DISMISS_BUTTON_RECT, border_radius=16)
        pygame.draw.rect(screen, (110, 235, 165), self.DISMISS_BUTTON_RECT, width=2, border_radius=16)
        s_btn = fonts["title"].render("✓ Verstanden", True, (255, 255, 255))
        screen.blit(s_btn, s_btn.get_rect(center=self.DISMISS_BUTTON_RECT.center))
