"""Tactile transport control buttons (previous, play/pause, next)."""

from typing import Optional

import pygame


class TransportButtons:
    """Renders and hit-tests circular transport buttons for kid-friendly touch control."""

    def __init__(self) -> None:
        self.btn_prev: pygame.Rect = pygame.Rect(420, 280, 80, 80)
        self.btn_play: pygame.Rect = pygame.Rect(530, 270, 100, 100)
        self.btn_next: pygame.Rect = pygame.Rect(660, 280, 80, 80)

    def handle_click(
        self,
        pos: tuple[int, int],
        show_skip_buttons: bool = True,
    ) -> Optional[str]:
        """Return 'prev', 'play_pause', 'next', or None based on touch position."""
        if self.btn_play.collidepoint(pos):
            return "play_pause"
        if show_skip_buttons:
            if self.btn_prev.collidepoint(pos):
                return "prev"
            if self.btn_next.collidepoint(pos):
                return "next"
        return None

    def draw(
        self,
        screen: pygame.Surface,
        is_playing: bool,
        tag_present: bool,
        show_skip_buttons: bool = True,
    ) -> None:
        """Render the play/pause button and optional previous/next transport buttons."""
        btn_bg = (35, 42, 55) if tag_present else (25, 30, 38)
        play_bg = (0, 140, 255) if tag_present else (60, 75, 95)
        icon_col = (220, 230, 245) if tag_present else (120, 130, 140)

        if show_skip_buttons:
            pygame.draw.circle(screen, btn_bg, self.btn_prev.center, 38)
            pygame.draw.polygon(
                screen,
                icon_col,
                [
                    (self.btn_prev.centerx + 8, self.btn_prev.centery - 14),
                    (self.btn_prev.centerx - 10, self.btn_prev.centery),
                    (self.btn_prev.centerx + 8, self.btn_prev.centery + 14),
                ],
            )

        pygame.draw.circle(screen, play_bg, self.btn_play.center, 48)
        if is_playing:
            pygame.draw.rect(
                screen,
                icon_col,
                (self.btn_play.centerx - 12, self.btn_play.centery - 16, 8, 32),
                border_radius=2,
            )
            pygame.draw.rect(
                screen,
                icon_col,
                (self.btn_play.centerx + 4, self.btn_play.centery - 16, 8, 32),
                border_radius=2,
            )
        else:
            pygame.draw.polygon(
                screen,
                icon_col,
                [
                    (self.btn_play.centerx - 8, self.btn_play.centery - 18),
                    (self.btn_play.centerx + 16, self.btn_play.centery),
                    (self.btn_play.centerx - 8, self.btn_play.centery + 18),
                ],
            )

        if show_skip_buttons:
            pygame.draw.circle(screen, btn_bg, self.btn_next.center, 38)
            pygame.draw.polygon(
                screen,
                icon_col,
                [
                    (self.btn_next.centerx - 8, self.btn_next.centery - 14),
                    (self.btn_next.centerx + 10, self.btn_next.centery),
                    (self.btn_next.centerx - 8, self.btn_next.centery + 14),
                ],
            )
