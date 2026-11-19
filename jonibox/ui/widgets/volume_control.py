"""Touch volume adjustment control widget."""

from typing import Optional

import pygame


class VolumeControl:
    """Renders volume step buttons (- / +) and current volume readout."""

    VOLUME_STEP: int = 5

    def __init__(self) -> None:
        self.btn_vol_down: pygame.Rect = pygame.Rect(450, 400, 60, 50)
        self.btn_vol_up: pygame.Rect = pygame.Rect(650, 400, 60, 50)
        self._hitbox_down: pygame.Rect = pygame.Rect(450, 395, 60, 60)
        self._hitbox_up: pygame.Rect = pygame.Rect(650, 395, 60, 60)

    def handle_click(self, pos: tuple[int, int]) -> Optional[int]:
        """Return -5, +5, or None if neither volume touch target was pressed."""
        if self._hitbox_down.collidepoint(pos):
            return -self.VOLUME_STEP
        if self._hitbox_up.collidepoint(pos):
            return self.VOLUME_STEP
        return None

    def draw(
        self,
        screen: pygame.Surface,
        font_med: pygame.font.Font,
        font_small: pygame.font.Font,
        volume_val: float,
        tag_present: bool,
    ) -> None:
        """Render the minus button, current percentage text, and plus button."""
        btn_bg = (35, 42, 55) if tag_present else (25, 30, 38)
        icon_col = (220, 230, 245) if tag_present else (120, 130, 140)

        pygame.draw.rect(screen, btn_bg, self.btn_vol_down, border_radius=10)
        t_vmin = font_med.render("－", True, icon_col)
        screen.blit(t_vmin, (self.btn_vol_down.centerx - 8, self.btn_vol_down.centery - 12))

        t_vtxt = font_small.render(f"Vol: {int(volume_val)}%", True, (150, 165, 185))
        screen.blit(t_vtxt, (540, 415))

        pygame.draw.rect(screen, btn_bg, self.btn_vol_up, border_radius=10)
        t_vpls = font_med.render("＋", True, icon_col)
        screen.blit(t_vpls, (self.btn_vol_up.centerx - 8, self.btn_vol_up.centery - 12))
