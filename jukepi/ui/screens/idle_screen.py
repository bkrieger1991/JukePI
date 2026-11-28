"""Idle mascot screen displayed when no album tile is active."""

import logging
import os
import threading
from typing import Optional

import pygame

logger = logging.getLogger(__name__)


class IdleScreen:
    """Renders the JukePI idle welcome and bedtime screens with mascot art."""

    SCREEN_WIDTH: int = 800
    SCREEN_HEIGHT: int = 480
    BEDTIME_CAPTION: str = "Gute Nacht! Zeit zum Schlafen."

    def __init__(
        self,
        mascot_paths: Optional[list[str]] = None,
        bedtime_mascot_paths: Optional[list[str]] = None,
        day_mascot_paths: Optional[list[str]] = None,
        evening_mascot_paths: Optional[list[str]] = None,
    ) -> None:
        self.evening_mascot_paths: list[str] = (
            evening_mascot_paths if evening_mascot_paths is not None else (mascot_paths or [])
        )
        self.day_mascot_paths: list[str] = (
            day_mascot_paths if day_mascot_paths is not None else list(self.evening_mascot_paths)
        )
        self.mascot_paths: list[str] = self.evening_mascot_paths
        self.bedtime_mascot_paths: list[str] = bedtime_mascot_paths or []

        self._reload_lock = threading.Lock()
        self._reload_requested: bool = False

        self._mascot_surface: Optional[pygame.Surface] = None
        self._evening_is_widescreen: bool = False
        self._is_widescreen: bool = False
        self._loaded: bool = False

        self._day_surface: Optional[pygame.Surface] = None
        self._day_is_widescreen: bool = False
        self._day_loaded: bool = False

        self._bedtime_surface: Optional[pygame.Surface] = None
        self._bedtime_is_widescreen: bool = False
        self._bedtime_loaded: bool = False

    def request_reload(self) -> None:
        """Schedule a thread-safe mascot surface reload on the next UI render pass."""
        with self._reload_lock:
            self._reload_requested = True

    def _apply_pending_reload(self) -> None:
        """Clear cached mascot surfaces on the main render thread if reload was requested."""
        with self._reload_lock:
            if not self._reload_requested:
                return
            self._reload_requested = False

        self._mascot_surface = None
        self._evening_is_widescreen = False
        self._is_widescreen = False
        self._loaded = False

        self._day_surface = None
        self._day_is_widescreen = False
        self._day_loaded = False

        self._bedtime_surface = None
        self._bedtime_is_widescreen = False
        self._bedtime_loaded = False
        logger.info("Reloading mascot images from disk after sync update.")

    def _load_mascot_asset(self, paths: list[str]) -> tuple[Optional[pygame.Surface], bool]:
        """Load and scale the first valid mascot image from candidate paths."""
        for path in paths:
            if not os.path.isfile(path):
                continue
            try:
                raw_image = pygame.image.load(path)
                width, height = raw_image.get_size()
                if width > height:
                    if (width, height) == (self.SCREEN_WIDTH, self.SCREEN_HEIGHT):
                        return raw_image, True
                    return (
                        pygame.transform.smoothscale(
                            raw_image,
                            (self.SCREEN_WIDTH, self.SCREEN_HEIGHT),
                        ),
                        True,
                    )
                return pygame.transform.smoothscale(raw_image, (250, 250)), False
            except Exception as exc:
                logger.warning("Failed to load mascot image %s: %s", path, exc)
        return None, False

    def _ensure_mascot_loaded(self) -> Optional[pygame.Surface]:
        """Load and scale the evening/default idle mascot image once if available on disk."""
        if self._loaded:
            return self._mascot_surface

        self._loaded = True
        self._mascot_surface, self._evening_is_widescreen = self._load_mascot_asset(
            self.evening_mascot_paths
        )
        self._is_widescreen = self._evening_is_widescreen
        return self._mascot_surface

    def _ensure_day_loaded(self) -> Optional[pygame.Surface]:
        """Load and scale the daytime idle mascot image once if available on disk."""
        if self._day_loaded:
            return self._day_surface

        self._day_loaded = True
        self._day_surface, self._day_is_widescreen = self._load_mascot_asset(
            self.day_mascot_paths
        )
        return self._day_surface

    def _select_idle_mascot(self, is_daytime: bool) -> tuple[Optional[pygame.Surface], bool]:
        """Select the day or evening mascot surface with graceful cross-fallback."""
        if is_daytime:
            day_surf = self._ensure_day_loaded()
            if day_surf is not None:
                self._is_widescreen = self._day_is_widescreen
                return day_surf, self._day_is_widescreen
            evening_surf = self._ensure_mascot_loaded()
            self._is_widescreen = self._evening_is_widescreen
            return evening_surf, self._evening_is_widescreen

        evening_surf = self._ensure_mascot_loaded()
        if evening_surf is not None:
            self._is_widescreen = self._evening_is_widescreen
            return evening_surf, self._evening_is_widescreen
        day_surf = self._ensure_day_loaded()
        self._is_widescreen = self._day_is_widescreen
        return day_surf, self._day_is_widescreen

    def _ensure_bedtime_loaded(self) -> Optional[pygame.Surface]:
        """Load and scale the bedtime mascot image once if available on disk."""
        if self._bedtime_loaded:
            return self._bedtime_surface

        self._bedtime_loaded = True
        self._bedtime_surface, self._bedtime_is_widescreen = self._load_mascot_asset(
            self.bedtime_mascot_paths
        )
        return self._bedtime_surface

    def _render_centered_caption(
        self,
        screen: pygame.Surface,
        font: pygame.font.Font,
        text: str,
        color: tuple[int, int, int],
        center_y: int,
        shadow_color: Optional[tuple[int, int, int]] = None,
    ) -> None:
        """Render centered text with an optional drop shadow."""
        if shadow_color is not None:
            shadow = font.render(text, True, shadow_color)
            shadow_rect = shadow.get_rect(center=(self.SCREEN_WIDTH // 2 + 2, center_y + 2))
            screen.blit(shadow, shadow_rect)
        surface = font.render(text, True, color)
        surface_rect = surface.get_rect(center=(self.SCREEN_WIDTH // 2, center_y))
        screen.blit(surface, surface_rect)

    def draw_bedtime(self, screen: pygame.Surface, fonts: dict[str, pygame.font.Font]) -> None:
        """Render the bedtime screen with mascot illustration or night fallback card."""
        self._apply_pending_reload()
        bedtime_surf = self._ensure_bedtime_loaded()
        if bedtime_surf is not None:
            if self._bedtime_is_widescreen:
                screen.blit(bedtime_surf, (0, 0))
                self._render_centered_caption(
                    screen,
                    fonts["med"],
                    self.BEDTIME_CAPTION,
                    (255, 215, 110),
                    444,
                    shadow_color=(10, 14, 20),
                )
            else:
                screen.blit(bedtime_surf, (275, 70))
                self._render_centered_caption(
                    screen, fonts["huge"], "Schlafenszeit", (255, 255, 255), 355
                )
                self._render_centered_caption(
                    screen, fonts["med"], self.BEDTIME_CAPTION, (255, 215, 110), 410
                )
            return

        card_rect = pygame.Rect(80, 60, 640, 360)
        pygame.draw.rect(screen, (22, 26, 44), card_rect, border_radius=24)
        pygame.draw.rect(screen, (90, 110, 165), card_rect, width=2, border_radius=24)

        pygame.draw.circle(screen, (255, 220, 120), (390, 175), 42)
        pygame.draw.circle(screen, (22, 26, 44), (408, 165), 36)
        for star_pos, radius in (
            ((310, 130), 4),
            ((465, 125), 5),
            ((490, 185), 3),
            ((290, 195), 3),
        ):
            pygame.draw.circle(screen, (255, 240, 180), star_pos, radius)

        self._render_centered_caption(
            screen, fonts["huge"], "Schlafenszeit", (255, 255, 255), 275
        )
        self._render_centered_caption(
            screen, fonts["med"], self.BEDTIME_CAPTION, (255, 215, 110), 330
        )

    def draw(
        self,
        screen: pygame.Surface,
        fonts: dict[str, pygame.font.Font],
        bedtime: bool = False,
        is_daytime: bool = False,
    ) -> None:
        """Render the idle welcome illustration or delegate to the bedtime screen."""
        self._apply_pending_reload()
        if bedtime:
            self.draw_bedtime(screen, fonts)
            return

        mascot_surf, is_widescreen = self._select_idle_mascot(is_daytime=is_daytime)
        if mascot_surf is not None:
            if is_widescreen:
                screen.blit(mascot_surf, (0, 0))
                self._render_centered_caption(
                    screen,
                    fonts["med"],
                    "Lege ein Album auf die Box...",
                    (0, 210, 210),
                    444,
                    shadow_color=(10, 14, 20),
                )
            else:
                screen.blit(mascot_surf, (275, 70))
                t1 = fonts["huge"].render("JukePI", True, (255, 255, 255))
                t2 = fonts["med"].render("Lege ein Album auf die Box...", True, (0, 210, 210))
                screen.blit(t1, (330, 340))
                screen.blit(t2, (250, 395))
        else:
            t1 = fonts["huge"].render("JukePI bereit!", True, (255, 255, 255))
            t2 = fonts["med"].render("Lege ein Album auf die Box...", True, (140, 160, 190))
            screen.blit(t1, (270, 180))
            screen.blit(t2, (240, 245))
