"""Interactive touch scrubbing progress bar widget."""

from typing import Optional

import pygame


def format_time(seconds: Optional[float]) -> str:
    """Format a duration in seconds as MM:SS."""
    if not seconds or seconds < 0:
        return "00:00"
    minutes = int(seconds // 60)
    secs = int(seconds % 60)
    return f"{minutes:02d}:{secs:02d}"


class ProgressBar:
    """Horizontal playback progress bar supporting tap and drag scrubbing."""

    def __init__(self) -> None:
        self.bar_rect: pygame.Rect = pygame.Rect(400, 210, 360, 16)
        self.bar_hitbox: pygame.Rect = pygame.Rect(400, 195, 360, 46)
        self.scrubbing: bool = False

    def position_to_seconds(self, x: int, duration: float) -> float:
        """Convert an X screen coordinate into a clamped track timestamp."""
        if duration <= 0:
            return 0.0
        ratio = max(0.0, min(1.0, (x - self.bar_rect.x) / self.bar_rect.width))
        return ratio * duration

    def handle_mouse_down(self, pos: tuple[int, int], duration: float) -> Optional[float]:
        """Start scrubbing if the touch hits the bar hitbox and return target seconds."""
        if duration > 0 and self.bar_hitbox.collidepoint(pos):
            self.scrubbing = True
            return self.position_to_seconds(pos[0], duration)
        return None

    def handle_mouse_motion(self, pos: tuple[int, int], duration: float) -> Optional[float]:
        """Return updated preview timestamp while dragging the scrubber."""
        if self.scrubbing and duration > 0:
            return self.position_to_seconds(pos[0], duration)
        return None

    def handle_mouse_up(self, duration: float) -> bool:
        """End scrubbing and indicate whether a final seek should be dispatched."""
        if self.scrubbing and duration > 0:
            self.scrubbing = False
            return True
        self.scrubbing = False
        return False

    def reset_scrubbing(self) -> None:
        """Cancel any active scrub gesture."""
        self.scrubbing = False

    def draw(
        self,
        screen: pygame.Surface,
        font_small: pygame.font.Font,
        time_pos: float,
        duration: float,
        tag_present: bool,
        accent_color: Optional[tuple[int, int, int]] = None,
    ) -> None:
        """Render the progress bar, active fill, handle dot, and time labels."""
        pygame.draw.rect(screen, (35, 45, 60), self.bar_rect, border_radius=8)

        pct = (time_pos / duration) if duration > 0 else 0.0
        pct = max(0.0, min(1.0, pct))
        fill_width = int(self.bar_rect.width * pct)

        if fill_width > 0:
            active_fill = accent_color if accent_color is not None else (0, 180, 255)
            fill_color = active_fill if tag_present else (100, 120, 140)
            fill_rect = pygame.Rect(self.bar_rect.x, self.bar_rect.y, fill_width, self.bar_rect.height)
            pygame.draw.rect(screen, fill_color, fill_rect, border_radius=8)

        scrub_x = self.bar_rect.x + fill_width
        dot_color = (255, 255, 255) if tag_present else (160, 170, 180)
        pygame.draw.circle(screen, dot_color, (scrub_x, self.bar_rect.centery), 9)

        t_cur = font_small.render(format_time(time_pos), True, (200, 210, 225))
        t_dur = font_small.render(format_time(duration), True, (130, 145, 165))
        screen.blit(t_cur, (400, 232))
        screen.blit(t_dur, (715, 232))

    def draw_live(
        self,
        screen: pygame.Surface,
        font_small: pygame.font.Font,
        elapsed_seconds: float,
        tag_present: bool,
        radio_state: Optional[str] = None,
    ) -> None:
        """Render a non-scrubbable live web radio indicator bar and elapsed listen time."""
        pygame.draw.rect(screen, (35, 45, 60), self.bar_rect, border_radius=8)

        if not tag_present or radio_state == "paused":
            bar_color = (100, 120, 140)
            label_text = "PAUSIERT"
            label_color = (180, 190, 205)
        elif radio_state in ("connecting", "buffering"):
            bar_color = (245, 165, 40)
            label_text = "VERBINDE …"
            label_color = (255, 195, 90)
        else:
            bar_color = (230, 65, 80)
            label_text = "● LIVE"
            label_color = (255, 110, 120)

        pygame.draw.rect(screen, bar_color, self.bar_rect, border_radius=8)

        t_live = font_small.render(label_text, True, label_color)
        t_elapsed = font_small.render(format_time(elapsed_seconds), True, (200, 210, 225))
        screen.blit(t_live, (400, 232))
        screen.blit(t_elapsed, (715, 232))
