"""Pygame display initialization and main 800x480 touchscreen loop."""

import logging
import os
import time
from typing import Callable, Optional

# Must be set before importing pygame to prevent PipeWire / ALSA audio stream conflicts.
os.environ["SDL_AUDIODRIVER"] = "dummy"

import pygame

from jonibox.config_manager import resolve_jonibox_home
from jonibox.state_machine import ScreenMode, StateMachine
from jonibox.ui.emoji_text import ColorEmojiRenderer, EmojiFont
from jonibox.ui.screens.error_screen import ErrorScreen
from jonibox.ui.screens.idle_screen import IdleScreen
from jonibox.ui.screens.pairing_screen import PairingScreen
from jonibox.ui.screens.player_screen import PlayerScreen
from jonibox.ui.screens.unknown_tag_screen import UnknownTagScreen
from jonibox.ui.widgets.alarm_overlay import AlarmOverlay
from jonibox.ui.widgets.announcement_overlay import AnnouncementOverlay

logger = logging.getLogger(__name__)
_REPO_ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))


def resolve_splash_path() -> Optional[str]:
    """Return the first existing splash image path for seamless kiosk startup."""
    home_dir = resolve_jonibox_home()
    candidates = [
        os.path.join(home_dir, "assets", "jonibox_splash_800x480.png"),
        os.path.join(home_dir, "assets", "jonibox_splash.png"),
        "/home/jonibox/assets/jonibox_splash_800x480.png",
        "/home/jonibox/assets/jonibox_splash.png",
        os.path.join(_REPO_ROOT, "assets", "jonibox_splash_800x480.png"),
        os.path.join(_REPO_ROOT, "assets", "jonibox_splash.png"),
    ]
    for path in candidates:
        if os.path.isfile(path):
            return path
    return None


class UIRenderer:
    """Owns the Pygame window, font resources, and 30 FPS screen dispatch loop."""

    SCREEN_WIDTH: int = 800
    SCREEN_HEIGHT: int = 480
    BACKGROUND_COLOR: tuple[int, int, int] = (16, 20, 26)

    def __init__(
        self,
        state_machine: StateMachine,
        mascot_paths: Optional[list[str]] = None,
        bedtime_mascot_paths: Optional[list[str]] = None,
        day_mascot_paths: Optional[list[str]] = None,
        evening_mascot_paths: Optional[list[str]] = None,
        fullscreen: bool = True,
        fps: int = 30,
        splash_path: Optional[str] = None,
        on_request_new_pairing_code: Optional[Callable[[], None]] = None,
    ) -> None:
        self.state_machine: StateMachine = state_machine
        self.fullscreen: bool = fullscreen
        self.fps: int = max(1, int(fps))
        self.splash_path: Optional[str] = splash_path

        self.player_screen: PlayerScreen = PlayerScreen()
        self.idle_screen: IdleScreen = IdleScreen(
            mascot_paths=mascot_paths,
            bedtime_mascot_paths=bedtime_mascot_paths,
            day_mascot_paths=day_mascot_paths,
            evening_mascot_paths=evening_mascot_paths,
        )
        self.pairing_screen: PairingScreen = PairingScreen(
            on_request_new_code=on_request_new_pairing_code,
        )
        self.unknown_tag_screen: UnknownTagScreen = UnknownTagScreen()
        self.error_screen: ErrorScreen = ErrorScreen()
        self.announcement_overlay: AnnouncementOverlay = AnnouncementOverlay()
        self.alarm_overlay: AlarmOverlay = AlarmOverlay()

        self._screen: Optional[pygame.Surface] = None
        self._emoji_renderer: Optional[ColorEmojiRenderer] = None
        self._fonts: dict[str, pygame.font.Font | EmojiFont] = {}
        self._clock: Optional[pygame.time.Clock] = None
        self._running: bool = False

    def _draw_initial_splash(self) -> None:
        """Render the boot splash image immediately after display creation to avoid flicker."""
        if self._screen is None:
            return

        self._screen.fill(self.BACKGROUND_COLOR)
        splash_path = self.splash_path or resolve_splash_path()
        if splash_path and os.path.isfile(splash_path):
            try:
                raw_splash = pygame.image.load(splash_path)
                if raw_splash.get_size() != (self.SCREEN_WIDTH, self.SCREEN_HEIGHT):
                    raw_splash = pygame.transform.smoothscale(
                        raw_splash,
                        (self.SCREEN_WIDTH, self.SCREEN_HEIGHT),
                    )
                self._screen.blit(raw_splash, (0, 0))
            except Exception as exc:
                logger.debug("Could not render initial splash image %s: %s", splash_path, exc)

        pygame.display.flip()

    def initialize(self) -> None:
        """Initialize Pygame display surface, mouse visibility, and fonts."""
        if self._screen is not None:
            return

        if os.name == "posix" and "DISPLAY" not in os.environ:
            os.environ["DISPLAY"] = ":0"

        pygame.init()
        flags = (pygame.FULLSCREEN | pygame.NOFRAME) if self.fullscreen else 0
        self._screen = pygame.display.set_mode((self.SCREEN_WIDTH, self.SCREEN_HEIGHT), flags)
        pygame.display.set_caption("JukePI")
        pygame.mouse.set_visible(False)
        self._draw_initial_splash()

        self._emoji_renderer = ColorEmojiRenderer()
        self._fonts = {
            "clock": EmojiFont(pygame.font.SysFont("dejavusans", 72, bold=True), self._emoji_renderer),
            "hero": EmojiFont(pygame.font.SysFont("dejavusans", 56, bold=True), self._emoji_renderer),
            "huge": EmojiFont(pygame.font.SysFont("dejavusans", 34, bold=True), self._emoji_renderer),
            "title": EmojiFont(pygame.font.SysFont("dejavusans", 28, bold=True), self._emoji_renderer),
            "med": EmojiFont(pygame.font.SysFont("dejavusans", 20, bold=True), self._emoji_renderer),
            "small": EmojiFont(pygame.font.SysFont("dejavusans", 16), self._emoji_renderer),
        }
        self._clock = pygame.time.Clock()

    def request_mascot_reload(self) -> None:
        """Request thread-safe reload of standby/sleep mascot images on the next rendered frame."""
        self.idle_screen.request_reload()

    def stop(self) -> None:
        """Request the main rendering loop to exit cleanly."""
        self._running = False

    def run(self) -> None:
        """Run the blocking Pygame event and rendering loop until stopped."""
        self.initialize()
        if self._screen is None or self._clock is None:
            return

        self._running = True
        try:
            while self._running:
                now = time.time()
                self.state_machine.update(
                    now=now,
                    is_scrubbing=self.player_screen.is_scrubbing,
                )

                mode = self.state_machine.get_screen_mode(now=now)
                self._process_events(mode)
                self._render_frame(mode, now)

                pygame.display.flip()
                self._clock.tick(self.fps)
        finally:
            self._running = False
            pygame.quit()

    def _process_events(self, mode: ScreenMode) -> None:
        """Poll Pygame input events and route them to the active screen."""
        for event in pygame.event.get():
            if event.type == pygame.QUIT or (
                event.type == pygame.KEYDOWN and event.key == pygame.K_ESCAPE
            ):
                self._running = False
                return

            if event.type == pygame.MOUSEBUTTONDOWN:
                # Consume the wake-up tap so tapping a dark screen never hits hidden controls.
                if self.state_machine.notify_user_activity():
                    continue
            elif event.type in (pygame.MOUSEMOTION, pygame.MOUSEBUTTONUP):
                if self.state_machine.display_manager.is_sleeping:
                    continue
                if (
                    event.type == pygame.MOUSEBUTTONUP
                    or self.player_screen.is_scrubbing
                    or self.player_screen.is_track_list_open
                ):
                    self.state_machine.notify_user_activity()

            if self.state_machine.is_announcement_active():
                self.announcement_overlay.handle_event(event, self.state_machine)
                continue

            if self.state_machine.is_alarm_active():
                self.alarm_overlay.handle_event(event, self.state_machine)
                continue

            if mode == ScreenMode.PAIRING:
                self.pairing_screen.handle_event(event)
            elif mode in (ScreenMode.PLAYING, ScreenMode.TAG_REMOVED_GRACE):
                self.player_screen.handle_event(event, self.state_machine)

    def _render_frame(self, mode: ScreenMode, now: float) -> None:
        """Draw the active screen onto the display surface."""
        if self._screen is None:
            return

        if mode != ScreenMode.PLAYING:
            self.player_screen.track_list_overlay.close()
        if mode not in (ScreenMode.PLAYING, ScreenMode.TAG_REMOVED_GRACE):
            self.player_screen.reset_ambient_transition()

        if self.state_machine.display_manager.is_sleeping:
            self._screen.fill((0, 0, 0))
            return

        self._screen.fill(self.BACKGROUND_COLOR)

        if mode == ScreenMode.PAIRING:
            self.pairing_screen.draw(
                self._screen,
                self._fonts,
                self.state_machine.get_pairing_state(),
            )
        elif mode in (ScreenMode.PLAYING, ScreenMode.TAG_REMOVED_GRACE):
            self.player_screen.draw(self._screen, self._fonts, self.state_machine, now)
        elif mode == ScreenMode.ERROR:
            self.error_screen.draw(
                self._screen,
                self._fonts,
                self.state_machine.error_message or "",
            )
        elif mode == ScreenMode.BEDTIME:
            self.idle_screen.draw_bedtime(self._screen, self._fonts)
        elif mode == ScreenMode.UNKNOWN_TAG:
            self.unknown_tag_screen.draw(
                self._screen,
                self._fonts,
                self.state_machine.unknown_tag_display or "",
            )
        else:
            self.idle_screen.draw(
                self._screen,
                self._fonts,
                is_daytime=self.state_machine.is_day_mascot_active(now=now),
            )

        if self.state_machine.is_announcement_active():
            self.player_screen.track_list_overlay.close()
            self.announcement_overlay.draw(self._screen, self._fonts, self.state_machine)
        elif self.state_machine.is_alarm_active():
            self.player_screen.track_list_overlay.close()
            self.alarm_overlay.draw(self._screen, self._fonts, self.state_machine, now)
