"""Fullscreen touch-friendly track, chapter, and radio station list overlay."""

from dataclasses import dataclass
import logging
from typing import Optional

import pygame

from jonibox.library_scanner import Album
from jonibox.state_machine import ScreenMode, StateMachine
from jonibox.ui.ambient_theme import AmbientPalette, lerp_color
from jonibox.ui.widgets.progress_bar import format_time

logger = logging.getLogger(__name__)


@dataclass(frozen=True)
class OverlayListItem:
    """Display row model for a track, audiobook chapter, or radio station."""

    index: int
    number_text: str
    title: str
    right_text: str = ""


def _truncate_text(
    font: pygame.font.Font,
    text: str,
    max_width: int,
    fallback_chars: int = 38,
) -> str:
    """Truncate text with an ellipsis so it fits cleanly inside max_width pixels."""
    clean = str(text or "").strip()
    if not clean:
        return ""

    size_fn = getattr(font, "size", None)
    if callable(size_fn):
        try:
            measured = size_fn(clean)
            if (
                isinstance(measured, tuple)
                and len(measured) >= 1
                and isinstance(measured[0], (int, float))
                and not isinstance(measured[0], bool)
            ):
                if measured[0] <= max_width:
                    return clean
                ellipsis = "…"
                low, high = 0, len(clean)
                best = ellipsis
                while low <= high:
                    mid = (low + high) // 2
                    candidate = clean[:mid].rstrip() + ellipsis
                    cand_w = size_fn(candidate)[0]
                    if cand_w <= max_width:
                        best = candidate
                        low = mid + 1
                    else:
                        high = mid - 1
                return best
        except Exception:
            pass

    if len(clean) <= fallback_chars:
        return clean
    return clean[: max(1, fallback_chars - 1)].rstrip() + "…"


def _build_overlay_items(album: Optional[Album]) -> list[OverlayListItem]:
    """Extract normalized list items from an Album (tracks, chapters, or radio stations)."""
    if album is None:
        return []

    if album.is_radio:
        items: list[OverlayListItem] = []
        for idx, station in enumerate(album.stations):
            items.append(
                OverlayListItem(
                    index=idx,
                    number_text=f"{idx + 1:02d}",
                    title=station.name,
                    right_text=station.subtitle,
                )
            )
        return items

    items = []
    for idx, track in enumerate(album.tracks):
        right = format_time(track.duration) if track.duration > 0.0 else ""
        items.append(
            OverlayListItem(
                index=idx,
                number_text=f"{idx + 1:02d}",
                title=track.title,
                right_text=right,
            )
        )
    return items


def _active_item_index(state: StateMachine, total_items: int) -> int:
    """Return the clamped 0-based active track or radio station index."""
    if total_items <= 0:
        return 0
    if state.is_radio_active():
        return max(0, min(total_items - 1, int(state.radio_station_index)))
    return max(0, min(total_items - 1, int(state.saved_track_index)))


class TrackListOverlay:
    """Modal 800x480 fullscreen list allowing kids to pick a track, chapter, or station."""

    SCREEN_WIDTH: int = 800
    SCREEN_HEIGHT: int = 480

    HEADER_RECT: pygame.Rect = pygame.Rect(0, 0, 800, 76)
    THUMB_RECT: pygame.Rect = pygame.Rect(18, 14, 48, 48)
    CLOSE_BUTTON_RECT: pygame.Rect = pygame.Rect(654, 8, 132, 60)

    VIEWPORT_RECT: pygame.Rect = pygame.Rect(16, 84, 692, 384)
    ROW_HEIGHT: int = 60
    ROW_GAP: int = 4
    ROW_STRIDE: int = 64
    VISIBLE_ROWS: int = 6

    PAGE_UP_RECT: pygame.Rect = pygame.Rect(720, 84, 64, 64)
    PAGE_DOWN_RECT: pygame.Rect = pygame.Rect(720, 404, 64, 64)
    SCROLLBAR_TRACK_RECT: pygame.Rect = pygame.Rect(746, 158, 12, 236)

    DRAG_THRESHOLD_PX: int = 14

    def __init__(self) -> None:
        self.is_open: bool = False
        self.scroll_offset: float = 0.0
        self._active_tag_id: Optional[str] = None
        self._pointer_down: bool = False
        self._pointer_start_y: int = 0
        self._scroll_start_offset: float = 0.0
        self._is_dragging: bool = False
        self._pressed_row_index: Optional[int] = None

        self._cached_thumb_source: Optional[pygame.Surface] = None
        self._cached_thumb_surface: Optional[pygame.Surface] = None

    def _max_scroll(self, total_items: int) -> float:
        """Return maximum vertical scroll offset in pixels for total_items."""
        if total_items <= 0:
            return 0.0
        content_height = (total_items * self.ROW_STRIDE) - self.ROW_GAP
        return float(max(0, content_height - self.VIEWPORT_RECT.height))

    def _clamp_scroll(self, offset: float, total_items: int) -> float:
        """Clamp scroll offset within [0.0, max_scroll]."""
        return max(0.0, min(self._max_scroll(total_items), float(offset)))

    def _reset_pointer_state(self) -> None:
        """Clear active touch-drag tracking flags."""
        self._pointer_down = False
        self._pointer_start_y = 0
        self._scroll_start_offset = 0.0
        self._is_dragging = False
        self._pressed_row_index = None

    def open(self, state: StateMachine) -> bool:
        """Open the fullscreen overlay for multi-item tiles and scroll to active item."""
        album = state.current_album
        if not state.tag_present or album is None or not album.has_track_list:
            self.close()
            return False

        items = _build_overlay_items(album)
        if len(items) <= 1:
            self.close()
            return False

        self.is_open = True
        self._active_tag_id = state.current_tag
        self._reset_pointer_state()
        active_idx = _active_item_index(state, len(items))
        self.scroll_to_index(active_idx, len(items))
        return True

    def close(self) -> None:
        """Close the overlay and discard any active drag state."""
        self.is_open = False
        self._active_tag_id = None
        self._reset_pointer_state()

    def validate_state(self, state: StateMachine) -> bool:
        """Auto-close the overlay on tag removal, tag switch, bedtime, or error."""
        if not self.is_open:
            return False

        album = state.current_album
        if (
            not state.tag_present
            or album is None
            or not album.has_track_list
            or state.current_tag != self._active_tag_id
            or state.is_bedtime()
            or bool(state.error_message)
            or (album.is_radio and state.radio_state == "error")
            or state.get_screen_mode() != ScreenMode.PLAYING
        ):
            self.close()
            return False

        return True

    def scroll_to_index(self, index: int, total_items: int) -> None:
        """Scroll so the given 0-based row index is centered/visible in the viewport."""
        if total_items <= 0:
            self.scroll_offset = 0.0
            return
        clamped_idx = max(0, min(total_items - 1, int(index)))
        target_first_row = clamped_idx - (self.VISIBLE_ROWS // 2) + 1
        self.scroll_offset = self._clamp_scroll(target_first_row * self.ROW_STRIDE, total_items)

    def page_up(self, total_items: int) -> None:
        """Scroll upward by one page of rows."""
        step = max(1, self.VISIBLE_ROWS - 1) * self.ROW_STRIDE
        self.scroll_offset = self._clamp_scroll(self.scroll_offset - step, total_items)

    def page_down(self, total_items: int) -> None:
        """Scroll downward by one page of rows."""
        step = max(1, self.VISIBLE_ROWS - 1) * self.ROW_STRIDE
        self.scroll_offset = self._clamp_scroll(self.scroll_offset + step, total_items)

    def _row_index_at_pos(self, pos: tuple[int, int], total_items: int) -> Optional[int]:
        """Return the 0-based item index at screen position pos, or None if outside rows."""
        if not self.VIEWPORT_RECT.collidepoint(pos) or total_items <= 0:
            return None
        rel_y = (pos[1] - self.VIEWPORT_RECT.y) + self.scroll_offset
        if rel_y < 0:
            return None
        row_idx = int(rel_y // self.ROW_STRIDE)
        within_row_y = rel_y % self.ROW_STRIDE
        if within_row_y >= self.ROW_HEIGHT:
            return None
        if 0 <= row_idx < total_items:
            return row_idx
        return None

    def handle_event(self, event: pygame.event.Event, state: StateMachine) -> bool:
        """Process touch/mouse events while the overlay is open; returns True if consumed."""
        if not self.validate_state(state):
            return False

        album = state.current_album
        assert album is not None
        items = _build_overlay_items(album)
        total_items = len(items)
        self.scroll_offset = self._clamp_scroll(self.scroll_offset, total_items)

        if event.type == pygame.MOUSEBUTTONDOWN:
            state.notify_user_activity()
            if self.CLOSE_BUTTON_RECT.collidepoint(event.pos):
                self.close()
                return True
            if self.PAGE_UP_RECT.collidepoint(event.pos):
                self.page_up(total_items)
                return True
            if self.PAGE_DOWN_RECT.collidepoint(event.pos):
                self.page_down(total_items)
                return True
            if self.VIEWPORT_RECT.collidepoint(event.pos):
                self._pointer_down = True
                self._pointer_start_y = int(event.pos[1])
                self._scroll_start_offset = self.scroll_offset
                self._is_dragging = False
                self._pressed_row_index = self._row_index_at_pos(event.pos, total_items)
            return True

        if event.type == pygame.MOUSEMOTION:
            if self._pointer_down:
                dy = int(event.pos[1]) - self._pointer_start_y
                if not self._is_dragging and abs(dy) >= self.DRAG_THRESHOLD_PX:
                    self._is_dragging = True
                    self._pressed_row_index = None
                if self._is_dragging:
                    state.notify_user_activity()
                    self.scroll_offset = self._clamp_scroll(
                        self._scroll_start_offset - dy,
                        total_items,
                    )
            return True

        if event.type == pygame.MOUSEBUTTONUP:
            if self._pointer_down:
                state.notify_user_activity()
                was_dragging = self._is_dragging
                pressed_idx = self._pressed_row_index
                delta_y = abs(int(event.pos[1]) - self._pointer_start_y)
                self._reset_pointer_state()
                if not was_dragging and delta_y < self.DRAG_THRESHOLD_PX and pressed_idx is not None:
                    state.select_track(pressed_idx)
                    self.close()
            return True

        return False

    def _get_thumbnail(self, cover_surface: Optional[pygame.Surface]) -> Optional[pygame.Surface]:
        """Scale and cache the 48x48 header thumbnail from PlayerScreen's cover surface."""
        if cover_surface is None:
            self._cached_thumb_source = None
            self._cached_thumb_surface = None
            return None
        if cover_surface is self._cached_thumb_source and self._cached_thumb_surface is not None:
            return self._cached_thumb_surface
        try:
            scaled = pygame.transform.smoothscale(
                cover_surface,
                (self.THUMB_RECT.width, self.THUMB_RECT.height),
            )
            self._cached_thumb_source = cover_surface
            self._cached_thumb_surface = scaled
            return scaled
        except Exception as exc:
            logger.debug("Failed to scale overlay thumbnail: %s", exc)
            return None

    def draw(
        self,
        screen: pygame.Surface,
        fonts: dict[str, pygame.font.Font],
        state: StateMachine,
        cover_surface: Optional[pygame.Surface] = None,
        ambient_palette: Optional[AmbientPalette] = None,
    ) -> None:
        """Render the fullscreen header, scrollable track/station rows, and page rail."""
        if not self.validate_state(state):
            return

        album = state.current_album
        assert album is not None
        items = _build_overlay_items(album)
        total_items = len(items)
        self.scroll_offset = self._clamp_scroll(self.scroll_offset, total_items)
        active_idx = _active_item_index(state, total_items)

        bg_fill = ambient_palette.bg_bottom if ambient_palette is not None else (16, 20, 26)
        screen.fill(bg_fill)
        self._draw_header(
            screen,
            fonts,
            album,
            total_items,
            cover_surface,
            ambient_palette=ambient_palette,
        )
        self._draw_rows(
            screen,
            fonts,
            items,
            active_idx,
            ambient_palette=ambient_palette,
        )
        self._draw_navigation_rail(
            screen,
            fonts,
            total_items,
            ambient_palette=ambient_palette,
        )

    def _draw_header(
        self,
        screen: pygame.Surface,
        fonts: dict[str, pygame.font.Font],
        album: Album,
        total_items: int,
        cover_surface: Optional[pygame.Surface],
        ambient_palette: Optional[AmbientPalette] = None,
    ) -> None:
        """Render the top header bar with thumbnail, album title, and close button."""
        header_bg = ambient_palette.card_tint if ambient_palette is not None else (24, 30, 40)
        divider_col = (
            lerp_color(ambient_palette.card_tint, ambient_palette.accent_color, 0.45)
            if ambient_palette is not None
            else (46, 58, 76)
        )
        pygame.draw.rect(screen, header_bg, self.HEADER_RECT)
        pygame.draw.line(
            screen,
            divider_col,
            (0, self.HEADER_RECT.height - 1),
            (self.SCREEN_WIDTH, self.HEADER_RECT.height - 1),
            2,
        )

        thumb = self._get_thumbnail(cover_surface)
        if thumb is not None:
            screen.blit(thumb, self.THUMB_RECT.topleft)
            pygame.draw.rect(screen, (60, 75, 95), self.THUMB_RECT, width=1, border_radius=8)
        else:
            pygame.draw.rect(screen, (36, 46, 62), self.THUMB_RECT, border_radius=8)
            icon_text = "♫" if not album.is_radio else "◉"
            t_icon = fonts["med"].render(icon_text, True, (0, 195, 235))
            screen.blit(t_icon, t_icon.get_rect(center=self.THUMB_RECT.center))

        if album.is_radio:
            unit_label = "Sender"
        elif album.audiobook:
            unit_label = "Kapitel"
        else:
            unit_label = "Titel"

        header_title = _truncate_text(fonts["med"], album.titel, 550, fallback_chars=36)
        s_title = fonts["med"].render(header_title, True, (245, 248, 255))
        screen.blit(s_title, (80, 14))

        sub_text = _truncate_text(
            fonts["small"],
            f"{album.interpret} • {total_items} {unit_label}",
            550,
            fallback_chars=48,
        )
        s_sub = fonts["small"].render(sub_text, True, (145, 162, 185))
        screen.blit(s_sub, (80, 44))

        pygame.draw.rect(screen, (42, 52, 68), self.CLOSE_BUTTON_RECT, border_radius=12)
        pygame.draw.rect(screen, (82, 98, 122), self.CLOSE_BUTTON_RECT, width=2, border_radius=12)
        t_close = fonts["med"].render("✕ Zurück", True, (240, 246, 255))
        screen.blit(t_close, t_close.get_rect(center=self.CLOSE_BUTTON_RECT.center))

    def _draw_rows(
        self,
        screen: pygame.Surface,
        fonts: dict[str, pygame.font.Font],
        items: list[OverlayListItem],
        active_idx: int,
        ambient_palette: Optional[AmbientPalette] = None,
    ) -> None:
        """Render visible list rows clipped inside VIEWPORT_RECT."""
        prev_clip = None
        try:
            prev_clip = screen.get_clip()
            screen.set_clip(self.VIEWPORT_RECT)
        except Exception:
            prev_clip = None

        try:
            viewport_top = self.VIEWPORT_RECT.y
            viewport_bottom = self.VIEWPORT_RECT.y + self.VIEWPORT_RECT.height

            for item in items:
                row_y = int(round(viewport_top + (item.index * self.ROW_STRIDE) - self.scroll_offset))
                if row_y + self.ROW_HEIGHT < viewport_top or row_y > viewport_bottom:
                    continue

                is_active = item.index == active_idx
                is_pressed = item.index == self._pressed_row_index and not self._is_dragging
                row_rect = pygame.Rect(
                    self.VIEWPORT_RECT.x,
                    row_y,
                    self.VIEWPORT_RECT.width,
                    self.ROW_HEIGHT,
                )

                if is_active:
                    if ambient_palette is not None:
                        bg_color = lerp_color(ambient_palette.bg_top, ambient_palette.accent_color, 0.22)
                        border_color = ambient_palette.accent_color
                        num_color = lerp_color(ambient_palette.accent_color, (255, 255, 255), 0.45)
                    else:
                        bg_color = (22, 68, 118)
                        border_color = (0, 175, 255)
                        num_color = (120, 220, 255)
                    border_width = 2
                    title_color = (255, 255, 255)
                elif is_pressed:
                    bg_color = (38, 48, 64)
                    border_color = (85, 105, 130)
                    border_width = 1
                    num_color = (165, 185, 210)
                    title_color = (240, 245, 255)
                else:
                    if ambient_palette is not None:
                        bg_color = ambient_palette.card_tint
                        border_color = lerp_color(
                            ambient_palette.card_tint,
                            ambient_palette.accent_color,
                            0.25,
                        )
                    else:
                        bg_color = (25, 32, 43)
                        border_color = (42, 52, 68)
                    border_width = 1
                    num_color = (135, 152, 175)
                    title_color = (225, 234, 246)

                pygame.draw.rect(screen, bg_color, row_rect, border_radius=12)
                pygame.draw.rect(screen, border_color, row_rect, width=border_width, border_radius=12)

                prefix = "▶ " if is_active else ""
                num_label = f"{prefix}{item.number_text}"
                s_num = fonts["med"].render(num_label, True, num_color)
                num_x = row_rect.x + 16
                num_y = row_rect.centery - 12
                screen.blit(s_num, (num_x, num_y))

                right_reserved = 105 if item.right_text else 20
                title_x = row_rect.x + (86 if is_active else 66)
                max_title_w = (row_rect.x + row_rect.width) - title_x - right_reserved
                clean_title = _truncate_text(
                    fonts["med"],
                    item.title,
                    max(120, max_title_w),
                    fallback_chars=34,
                )
                s_title = fonts["med"].render(clean_title, True, title_color)
                screen.blit(s_title, (title_x, row_rect.centery - 12))

                if item.right_text:
                    right_label = _truncate_text(fonts["small"], item.right_text, 90, fallback_chars=12)
                    s_right = fonts["small"].render(right_label, True, (165, 182, 204))
                    right_x = (row_rect.x + row_rect.width) - 96
                    screen.blit(s_right, (right_x, row_rect.centery - 10))
        finally:
            try:
                screen.set_clip(prev_clip)
            except Exception:
                pass

    def _draw_navigation_rail(
        self,
        screen: pygame.Surface,
        fonts: dict[str, pygame.font.Font],
        total_items: int,
        ambient_palette: Optional[AmbientPalette] = None,
    ) -> None:
        """Render the right-edge Page Up / Page Down buttons and visual scrollbar."""
        max_scroll = self._max_scroll(total_items)
        can_scroll_up = self.scroll_offset > 1.0
        can_scroll_down = self.scroll_offset < (max_scroll - 1.0)

        up_bg = (36, 46, 62) if can_scroll_up else (24, 30, 40)
        up_fg = (230, 240, 255) if can_scroll_up else (85, 98, 118)
        pygame.draw.rect(screen, up_bg, self.PAGE_UP_RECT, border_radius=12)
        pygame.draw.rect(screen, (58, 72, 92), self.PAGE_UP_RECT, width=1, border_radius=12)
        t_up = fonts["med"].render("▲", True, up_fg)
        screen.blit(t_up, t_up.get_rect(center=self.PAGE_UP_RECT.center))

        pygame.draw.rect(screen, (28, 36, 48), self.SCROLLBAR_TRACK_RECT, border_radius=6)
        if max_scroll > 0.0 and total_items > 0:
            content_h = float((total_items * self.ROW_STRIDE) - self.ROW_GAP)
            visible_ratio = min(1.0, self.VIEWPORT_RECT.height / max(1.0, content_h))
            thumb_h = max(28, int(round(self.SCROLLBAR_TRACK_RECT.height * visible_ratio)))
            travel = max(0, self.SCROLLBAR_TRACK_RECT.height - thumb_h)
            thumb_y = self.SCROLLBAR_TRACK_RECT.y + int(round((self.scroll_offset / max_scroll) * travel))
            thumb_rect = pygame.Rect(
                self.SCROLLBAR_TRACK_RECT.x,
                thumb_y,
                self.SCROLLBAR_TRACK_RECT.width,
                thumb_h,
            )
            thumb_color = (
                ambient_palette.accent_color
                if ambient_palette is not None
                else (0, 165, 240)
            )
            pygame.draw.rect(screen, thumb_color, thumb_rect, border_radius=6)
        else:
            pygame.draw.rect(screen, (52, 66, 86), self.SCROLLBAR_TRACK_RECT, border_radius=6)

        down_bg = (36, 46, 62) if can_scroll_down else (24, 30, 40)
        down_fg = (230, 240, 255) if can_scroll_down else (85, 98, 118)
        pygame.draw.rect(screen, down_bg, self.PAGE_DOWN_RECT, border_radius=12)
        pygame.draw.rect(screen, (58, 72, 92), self.PAGE_DOWN_RECT, width=1, border_radius=12)
        t_down = fonts["med"].render("▼", True, down_fg)
        screen.blit(t_down, t_down.get_rect(center=self.PAGE_DOWN_RECT.center))
