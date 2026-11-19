"""Idle mascot screen displayed when no album tile is active."""

import logging
import os
from typing import Optional

import pygame

logger = logging.getLogger(__name__)


class IdleScreen:
    """Renders the JoniBox idle welcome screen with optional mascot illustration."""

    SCREEN_WIDTH: int = 800
    SCREEN_HEIGHT: int = 480

    def __init__(self, mascot_paths: Optional[list[str]] = None) -> None:
        self.mascot_paths: list[str] = mascot_paths or []
        self._mascot_surface: Optional[pygame.Surface] = None
        self._is_widescreen: bool = False
        self._loaded: bool = False

    def _ensure_mascot_loaded(self) -> Optional[pygame.Surface]:
        """Load and scale the mascot image once if available on disk."""
        if self._loaded:
            return self._mascot_surface

        self._loaded = True
        for path in self.mascot_paths:
            if not os.path.isfile(path):
                continue
            try:
                raw_image = pygame.image.load(path)
                width, height = raw_image.get_size()
                if width > height:
                    self._is_widescreen = True
                    if (width, height) == (self.SCREEN_WIDTH, self.SCREEN_HEIGHT):
                        self._mascot_surface = raw_image
                    else:
                        self._mascot_surface = pygame.transform.smoothscale(
                            raw_image,
                            (self.SCREEN_WIDTH, self.SCREEN_HEIGHT),
                        )
                else:
                    self._is_widescreen = False
                    self._mascot_surface = pygame.transform.smoothscale(raw_image, (250, 250))
                return self._mascot_surface
            except Exception as exc:
                logger.warning("Failed to load mascot image %s: %s", path, exc)
        return None

    def draw(self, screen: pygame.Surface, fonts: dict[str, pygame.font.Font]) -> None:
        """Render the idle welcome illustration and German prompt."""
        mascot_surf = self._ensure_mascot_loaded()
        if mascot_surf is not None:
            if self._is_widescreen:
                screen.blit(mascot_surf, (0, 0))
                prompt_text = "Lege ein Album auf die Box..."
                shadow = fonts["med"].render(prompt_text, True, (10, 14, 20))
                prompt = fonts["med"].render(prompt_text, True, (0, 210, 210))
                shadow_rect = shadow.get_rect(center=(self.SCREEN_WIDTH // 2 + 2, 446))
                prompt_rect = prompt.get_rect(center=(self.SCREEN_WIDTH // 2, 444))
                screen.blit(shadow, shadow_rect)
                screen.blit(prompt, prompt_rect)
            else:
                screen.blit(mascot_surf, (275, 70))
                t1 = fonts["huge"].render("JoniBox", True, (255, 255, 255))
                t2 = fonts["med"].render("Lege ein Album auf die Box...", True, (0, 210, 210))
                screen.blit(t1, (330, 340))
                screen.blit(t2, (250, 395))
        else:
            t1 = fonts["huge"].render("JoniBox bereit!", True, (255, 255, 255))
            t2 = fonts["med"].render("Lege ein Album auf die Box...", True, (140, 160, 190))
            screen.blit(t1, (270, 180))
            screen.blit(t2, (240, 245))
