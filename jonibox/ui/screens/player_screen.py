"""Active album playback screen with cached cover art and touch controls."""

import logging
from typing import Optional

import pygame

from jonibox.state_machine import StateMachine
from jonibox.ui.widgets.progress_bar import ProgressBar
from jonibox.ui.widgets.touch_button import TransportButtons
from jonibox.ui.widgets.volume_control import VolumeControl

logger = logging.getLogger(__name__)


class PlayerScreen:
    """Renders the active album player and routes touch input to playback controls."""

    COVER_BOX: pygame.Rect = pygame.Rect(30, 40, 340, 340)

    def __init__(self) -> None:
        self.progress_bar: ProgressBar = ProgressBar()
        self.transport_buttons: TransportButtons = TransportButtons()
        self.volume_control: VolumeControl = VolumeControl()

        self._cached_cover_path: Optional[str] = None
        self._cached_cover_surface: Optional[pygame.Surface] = None
        self._cover_load_failed: bool = False

    @property
    def is_scrubbing(self) -> bool:
        """Return True while the user is actively dragging the progress scrubber."""
        return self.progress_bar.scrubbing

    def handle_event(self, event: pygame.event.Event, state: StateMachine) -> None:
        """Handle mouse/touch events for playback controls when unlocked."""
        if not state.tag_present:
            self.progress_bar.reset_scrubbing()
            return

        if event.type == pygame.MOUSEBUTTONDOWN:
            target_sec = self.progress_bar.handle_mouse_down(event.pos, state.duration)
            if target_sec is not None:
                state.seek(target_sec)
                return

            action = self.transport_buttons.handle_click(event.pos)
            if action == "play_pause":
                state.toggle_play_pause()
                return
            if action == "prev":
                state.prev_track()
                return
            if action == "next":
                state.next_track()
                return

            vol_delta = self.volume_control.handle_click(event.pos)
            if vol_delta is not None:
                if vol_delta > 0:
                    state.volume_up()
                else:
                    state.volume_down()

        elif event.type == pygame.MOUSEMOTION:
            preview_sec = self.progress_bar.handle_mouse_motion(event.pos, state.duration)
            if preview_sec is not None:
                state.set_scrub_preview(preview_sec)

        elif event.type == pygame.MOUSEBUTTONUP:
            if self.progress_bar.handle_mouse_up(state.duration):
                state.seek(state.time_pos)

    def _get_cover_surface(self, cover_path: Optional[str]) -> Optional[pygame.Surface]:
        """Load and cache the scaled album cover surface by file path."""
        if cover_path == self._cached_cover_path:
            return None if self._cover_load_failed else self._cached_cover_surface

        self._cached_cover_path = cover_path
        self._cached_cover_surface = None
        self._cover_load_failed = False

        if not cover_path:
            return None

        try:
            raw_image = pygame.image.load(cover_path)
            self._cached_cover_surface = pygame.transform.smoothscale(
                raw_image,
                (self.COVER_BOX.width, self.COVER_BOX.height),
            )
            return self._cached_cover_surface
        except Exception as exc:
            logger.warning("Failed to load album cover %s: %s", cover_path, exc)
            self._cover_load_failed = True
            return None

    def draw(
        self,
        screen: pygame.Surface,
        fonts: dict[str, pygame.font.Font],
        state: StateMachine,
        now: float,
    ) -> None:
        """Render album cover, track metadata, status pill, and playback controls."""
        album = state.current_album
        cover_path = album.cover if album is not None else None
        cover_surface = self._get_cover_surface(cover_path)

        if cover_surface is not None:
            screen.blit(cover_surface, self.COVER_BOX.topleft)
            pygame.draw.rect(screen, (60, 75, 95), self.COVER_BOX, width=2, border_radius=14)
        else:
            pygame.draw.rect(screen, (30, 38, 50), self.COVER_BOX, border_radius=14)
            t_no = fonts["med"].render("Kein Cover", True, (120, 135, 155))
            screen.blit(t_no, (140, 195))

        s_art = fonts["small"].render(state.track_artist[:30].upper(), True, (0, 210, 210))
        screen.blit(s_art, (400, 45))

        s_tit = fonts["title"].render(state.track_title[:22], True, (255, 255, 255))
        screen.blit(s_tit, (400, 75))

        s_alb = fonts["small"].render(f"Album: {state.track_album[:26]}", True, (150, 165, 185))
        screen.blit(s_alb, (400, 120))

        if state.tag_present:
            st_color = (0, 230, 140) if state.is_playing else (255, 170, 0)
            st_text = "● WIEDERGABE" if state.is_playing else "❚❚ PAUSIERT"
        else:
            st_color = (255, 120, 80)
            grace_seconds = state.config_manager.get_config().playback.grace_period_seconds
            countdown = max(1, int(grace_seconds - state.get_time_since_removal(now)))
            st_text = f"❚❚ PAUSIERT (Kachel fehlt - {countdown}s)"

        s_stat = fonts["small"].render(st_text, True, st_color)
        screen.blit(s_stat, (400, 155))

        self.progress_bar.draw(
            screen=screen,
            font_small=fonts["small"],
            time_pos=state.time_pos,
            duration=state.duration,
            tag_present=state.tag_present,
        )
        self.transport_buttons.draw(
            screen=screen,
            is_playing=state.is_playing,
            tag_present=state.tag_present,
        )
        self.volume_control.draw(
            screen=screen,
            font_med=fonts["med"],
            font_small=fonts["small"],
            volume_val=state.volume_val,
            tag_present=state.tag_present,
        )
