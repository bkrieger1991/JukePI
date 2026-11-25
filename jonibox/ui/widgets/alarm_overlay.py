"""Fullscreen sunrise-themed touch overlay for ringing and snoozed JoniBox alarms."""

from datetime import datetime
import time
from typing import Any, Optional

import pygame

from jonibox.state_machine import StateMachine


class AlarmOverlay:
    """Modal 800x480 fullscreen overlay rendered while an alarm is ringing or snoozed."""

    SCREEN_WIDTH: int = 800
    SCREEN_HEIGHT: int = 480

    CARD_RECT: pygame.Rect = pygame.Rect(24, 20, 752, 440)
    BADGE_RECT: pygame.Rect = pygame.Rect(180, 38, 440, 44)
    DISMISS_BUTTON_RECT: pygame.Rect = pygame.Rect(44, 348, 344, 92)
    SNOOZE_BUTTON_RECT: pygame.Rect = pygame.Rect(412, 348, 344, 92)
    DISMISS_FULL_BUTTON_RECT: pygame.Rect = pygame.Rect(160, 348, 480, 92)

    @staticmethod
    def _can_snooze(status: dict[str, Any]) -> bool:
        """Return True when the alarm is ringing and still has snoozes remaining."""
        if status.get("state") != "ringing":
            return False
        snooze_count = int(status.get("snooze_count") or 0)
        max_snooze = int(status.get("max_snooze_count") or 0)
        return snooze_count < max_snooze

    def handle_event(self, event: pygame.event.Event, state: StateMachine) -> bool:
        """Consume touch events while an alarm is active and handle dismiss/snooze taps."""
        if not state.is_alarm_active():
            return False

        if event.type == pygame.MOUSEBUTTONDOWN:
            state.notify_user_activity()
            status = state.get_alarm_status()
            if self._can_snooze(status):
                if self.DISMISS_BUTTON_RECT.collidepoint(event.pos):
                    state.dismiss_alarm()
                elif self.SNOOZE_BUTTON_RECT.collidepoint(event.pos):
                    state.snooze_alarm()
            else:
                if self.DISMISS_FULL_BUTTON_RECT.collidepoint(event.pos):
                    state.dismiss_alarm()
            return True

        if event.type in (pygame.MOUSEMOTION, pygame.MOUSEBUTTONUP):
            return True

        return False

    def draw(
        self,
        screen: pygame.Surface,
        fonts: dict[str, pygame.font.Font],
        state: StateMachine,
        now: Optional[float] = None,
    ) -> None:
        """Render the warm sunrise alarm clock screen with oversized touch buttons."""
        current_time = time.time() if now is None else float(now)
        status = state.get_alarm_status(now=current_time)
        alarm_state = status.get("state")
        if alarm_state not in ("ringing", "snoozed"):
            return

        label = str(status.get("label") or "Wecker").strip() or "Wecker"
        clock_str = datetime.fromtimestamp(current_time).strftime("%H:%M")
        can_snooze = self._can_snooze(status)

        # Warm sunrise backdrop.
        screen.fill((26, 18, 12))
        pygame.draw.rect(screen, (255, 184, 64), self.CARD_RECT, width=4, border_radius=24)
        inner_rect = pygame.Rect(
            self.CARD_RECT.x + 4,
            self.CARD_RECT.y + 4,
            self.CARD_RECT.width - 8,
            self.CARD_RECT.height - 8,
        )
        pygame.draw.rect(screen, (42, 29, 18), inner_rect, border_radius=20)

        # Header badge with alarm icon and label.
        pygame.draw.rect(screen, (72, 48, 24), self.BADGE_RECT, border_radius=22)
        pygame.draw.rect(screen, (255, 196, 86), self.BADGE_RECT, width=2, border_radius=22)
        s_badge = fonts["med"].render(f"⏰ {label}", True, (255, 234, 176))
        screen.blit(s_badge, s_badge.get_rect(center=self.BADGE_RECT.center))

        # Large digital clock.
        clock_font = fonts.get("clock", fonts["huge"])
        s_clock = clock_font.render(clock_str, True, (255, 248, 232))
        screen.blit(s_clock, s_clock.get_rect(center=(400, 174)))

        # Status / snooze / fallback subtitle.
        if alarm_state == "snoozed":
            snooze_count = int(status.get("snooze_count") or 0)
            max_snooze = int(status.get("max_snooze_count") or 0)
            snooze_until = str(status.get("snooze_until") or "--:--")
            subtitle = f"💤 Schlummern ({snooze_count}/{max_snooze}) – klingelt um {snooze_until}"
            sub_color = (255, 212, 130)
        else:
            subtitle = "☀️ Guten Morgen! Zeit zum Aufstehen."
            sub_color = (255, 226, 165)

        s_sub = fonts["med"].render(subtitle, True, sub_color)
        screen.blit(s_sub, s_sub.get_rect(center=(400, 268)))

        if alarm_state == "ringing" and status.get("using_chime_fallback"):
            s_fb = fonts["small"].render("🔔 Sanfter Weck-Gong aktiv", True, (220, 196, 150))
            screen.blit(s_fb, s_fb.get_rect(center=(400, 308)))

        # Oversized >= 80 px touch targets.
        if can_snooze:
            pygame.draw.rect(screen, (42, 158, 92), self.DISMISS_BUTTON_RECT, border_radius=18)
            pygame.draw.rect(screen, (130, 238, 175), self.DISMISS_BUTTON_RECT, width=2, border_radius=18)
            s_dismiss = fonts["title"].render("☀️ Aufstehen / Aus", True, (255, 255, 255))
            screen.blit(s_dismiss, s_dismiss.get_rect(center=self.DISMISS_BUTTON_RECT.center))

            snooze_mins = int(status.get("snooze_minutes") or 5)
            pygame.draw.rect(screen, (62, 86, 126), self.SNOOZE_BUTTON_RECT, border_radius=18)
            pygame.draw.rect(screen, (135, 172, 230), self.SNOOZE_BUTTON_RECT, width=2, border_radius=18)
            s_snooze = fonts["title"].render(f"💤 Noch {snooze_mins} Min", True, (255, 255, 255))
            screen.blit(s_snooze, s_snooze.get_rect(center=self.SNOOZE_BUTTON_RECT.center))
        else:
            pygame.draw.rect(screen, (42, 158, 92), self.DISMISS_FULL_BUTTON_RECT, border_radius=18)
            pygame.draw.rect(screen, (130, 238, 175), self.DISMISS_FULL_BUTTON_RECT, width=2, border_radius=18)
            s_dismiss = fonts["title"].render("☀️ Aufstehen / Aus", True, (255, 255, 255))
            screen.blit(s_dismiss, s_dismiss.get_rect(center=self.DISMISS_FULL_BUTTON_RECT.center))
