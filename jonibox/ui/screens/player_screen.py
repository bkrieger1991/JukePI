"""Active album playback screen with cached cover art and touch controls."""

import logging
from typing import Optional

import pygame

from jonibox.state_machine import StateMachine
from jonibox.ui.widgets.progress_bar import ProgressBar
from jonibox.ui.widgets.touch_button import TransportButtons
from jonibox.ui.widgets.track_list_overlay import TrackListOverlay
from jonibox.ui.widgets.volume_control import VolumeControl

logger = logging.getLogger(__name__)


class PlayerScreen:
    """Renders the active album player and routes touch input to playback controls."""

    COVER_BOX: pygame.Rect = pygame.Rect(30, 40, 340, 340)
    TRACK_LIST_BUTTON_RECT: pygame.Rect = pygame.Rect(30, 396, 340, 56)
    TRACK_LIST_HITBOX_RECT: pygame.Rect = pygame.Rect(30, 392, 340, 64)
    RETRY_BUTTON_RECT: pygame.Rect = pygame.Rect(435, 290, 290, 66)

    def __init__(self) -> None:
        self.progress_bar: ProgressBar = ProgressBar()
        self.transport_buttons: TransportButtons = TransportButtons()
        self.volume_control: VolumeControl = VolumeControl()
        self.track_list_overlay: TrackListOverlay = TrackListOverlay()

        self._cached_cover_path: Optional[str] = None
        self._cached_cover_surface: Optional[pygame.Surface] = None
        self._cover_load_failed: bool = False

    @property
    def is_scrubbing(self) -> bool:
        """Return True while the user is actively dragging the progress scrubber."""
        return self.progress_bar.scrubbing

    @property
    def is_track_list_open(self) -> bool:
        """Return True while the fullscreen track/station list overlay is active."""
        return self.track_list_overlay.is_open

    def _should_show_track_list_button(self, state: StateMachine) -> bool:
        """Return True when the tile has multiple tracks/chapters/stations and no error."""
        album = state.current_album
        if album is None or not album.has_track_list:
            return False
        if state.error_message:
            return False
        if album.is_radio and state.radio_state == "error":
            return False
        return True

    def get_track_list_button_label(self, state: StateMachine) -> str:
        """Return the context-aware German label for the track/chapter/station list button."""
        album = state.current_album
        if album is None:
            return "≡ Titel (1 / 1)"
        total = max(1, album.item_count)
        if album.is_radio:
            current = max(1, min(total, int(state.radio_station_index) + 1))
            return f"≡ Sender ({current} / {total})"
        current = max(1, min(total, int(state.saved_track_index) + 1))
        noun = "Kapitel" if album.audiobook else "Titel"
        return f"≡ {noun} ({current} / {total})"

    def handle_event(self, event: pygame.event.Event, state: StateMachine) -> None:
        """Handle mouse/touch events for playback controls when unlocked."""
        self.track_list_overlay.validate_state(state)
        if not state.tag_present:
            self.progress_bar.reset_scrubbing()
            self.track_list_overlay.close()
            return

        if self.track_list_overlay.is_open:
            self.track_list_overlay.handle_event(event, state)
            return

        is_radio = state.is_radio_active()
        show_skip = (not is_radio) or bool(
            state.current_album is not None and state.current_album.is_multi_station
        )

        if is_radio:
            self.progress_bar.reset_scrubbing()

        if event.type == pygame.MOUSEBUTTONDOWN:
            if is_radio and state.radio_state == "error":
                if self.RETRY_BUTTON_RECT.collidepoint(event.pos):
                    state.retry_radio_stream()
                    return
                vol_delta = self.volume_control.handle_click(event.pos)
                if vol_delta is not None:
                    if vol_delta > 0:
                        state.volume_up()
                    else:
                        state.volume_down()
                return

            if (
                self._should_show_track_list_button(state)
                and self.TRACK_LIST_HITBOX_RECT.collidepoint(event.pos)
            ):
                self.progress_bar.reset_scrubbing()
                self.track_list_overlay.open(state)
                return

            if not is_radio:
                target_sec = self.progress_bar.handle_mouse_down(event.pos, state.duration)
                if target_sec is not None:
                    state.seek(target_sec)
                    return

            action = self.transport_buttons.handle_click(
                event.pos,
                show_skip_buttons=show_skip,
            )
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

        elif event.type == pygame.MOUSEMOTION and not is_radio:
            preview_sec = self.progress_bar.handle_mouse_motion(event.pos, state.duration)
            if preview_sec is not None:
                state.set_scrub_preview(preview_sec)

        elif event.type == pygame.MOUSEBUTTONUP and not is_radio:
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
        self.track_list_overlay.validate_state(state)
        album = state.current_album
        is_radio = album is not None and album.is_radio
        show_skip = (not is_radio) or bool(album is not None and album.is_multi_station)
        cover_path = album.cover if album is not None else None
        cover_surface = self._get_cover_surface(cover_path)

        if self.track_list_overlay.is_open:
            self.track_list_overlay.draw(
                screen=screen,
                fonts=fonts,
                state=state,
                cover_surface=cover_surface,
            )
            return

        if cover_surface is not None:
            screen.blit(cover_surface, self.COVER_BOX.topleft)
            pygame.draw.rect(screen, (60, 75, 95), self.COVER_BOX, width=2, border_radius=14)
        else:
            pygame.draw.rect(screen, (30, 38, 50), self.COVER_BOX, border_radius=14)
            if is_radio:
                center = self.COVER_BOX.center
                for radius in (46, 80, 114):
                    pygame.draw.circle(screen, (0, 185, 225), center, radius, width=4)
                pygame.draw.circle(screen, (255, 95, 105), center, 16)
                t_no = fonts["med"].render("Webradio", True, (220, 232, 248))
                screen.blit(t_no, t_no.get_rect(center=(center[0], self.COVER_BOX.bottom - 38)))
            else:
                t_no = fonts["med"].render("Kein Cover", True, (120, 135, 155))
                screen.blit(t_no, (140, 195))

        s_art = fonts["small"].render(state.track_artist[:30].upper(), True, (0, 210, 210))
        screen.blit(s_art, (400, 45))

        s_tit = fonts["title"].render(state.track_title[:22], True, (255, 255, 255))
        screen.blit(s_tit, (400, 75))

        if is_radio and album is not None:
            if album.is_multi_station:
                station_num = state.radio_station_index + 1
                sub_line = f"Sender {station_num} von {len(album.stations)} • {state.track_album[:16]}"
            else:
                sub_line = f"Webradio: {state.track_album[:24]}"
        else:
            sub_line = f"Album: {state.track_album[:26]}"
        s_alb = fonts["small"].render(sub_line, True, (150, 165, 185))
        screen.blit(s_alb, (400, 120))

        if state.tag_present:
            if is_radio:
                if state.radio_state == "error":
                    st_color = (255, 110, 95)
                    st_text = "⚠ KEINE VERBINDUNG"
                elif state.radio_state in ("connecting", "buffering"):
                    st_color = (255, 185, 60)
                    st_text = "◌ VERBINDE…"
                elif state.is_playing:
                    st_color = (255, 95, 110)
                    st_text = "● LIVE"
                else:
                    st_color = (255, 170, 0)
                    st_text = "❚❚ PAUSIERT"
            else:
                st_color = (0, 230, 140) if state.is_playing else (255, 170, 0)
                st_text = "● WIEDERGABE" if state.is_playing else "❚❚ PAUSIERT"
        else:
            st_color = (255, 120, 80)
            grace_seconds = state.config_manager.get_config().playback.grace_period_seconds
            countdown = max(1, int(grace_seconds - state.get_time_since_removal(now)))
            st_text = f"❚❚ PAUSIERT (Kachel fehlt - {countdown}s)"

        s_stat = fonts["small"].render(st_text, True, st_color)
        screen.blit(s_stat, (400, 155))

        if is_radio and state.tag_present and state.radio_state == "error":
            err_msg = (state.radio_error_message or "Sender schläft gerade oder kein WLAN.")[:38]
            s_err = fonts["small"].render(err_msg, True, (240, 200, 200))
            screen.blit(s_err, (400, 210))

            pygame.draw.rect(screen, (0, 140, 255), self.RETRY_BUTTON_RECT, border_radius=14)
            t_retry = fonts["med"].render("↻ Nochmal versuchen", True, (255, 255, 255))
            screen.blit(t_retry, t_retry.get_rect(center=self.RETRY_BUTTON_RECT.center))
        elif is_radio:
            self.progress_bar.draw_live(
                screen=screen,
                font_small=fonts["small"],
                elapsed_seconds=state.time_pos,
                tag_present=state.tag_present,
                radio_state=state.radio_state,
            )
            self.transport_buttons.draw(
                screen=screen,
                is_playing=state.is_playing,
                tag_present=state.tag_present,
                show_skip_buttons=show_skip,
            )
        else:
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
                show_skip_buttons=True,
            )

        self.volume_control.draw(
            screen=screen,
            font_med=fonts["med"],
            font_small=fonts["small"],
            volume_val=state.volume_val,
            tag_present=state.tag_present,
        )

        if self._should_show_track_list_button(state):
            btn_bg = (35, 42, 55) if state.tag_present else (25, 30, 38)
            border_col = (60, 75, 95) if state.tag_present else (38, 45, 56)
            text_col = (225, 235, 248) if state.tag_present else (120, 130, 140)
            pygame.draw.rect(screen, btn_bg, self.TRACK_LIST_BUTTON_RECT, border_radius=12)
            pygame.draw.rect(
                screen,
                border_col,
                self.TRACK_LIST_BUTTON_RECT,
                width=1,
                border_radius=12,
            )
            label_surf = fonts["med"].render(
                self.get_track_list_button_label(state),
                True,
                text_col,
            )
            screen.blit(
                label_surf,
                label_surf.get_rect(center=self.TRACK_LIST_BUTTON_RECT.center),
            )
