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
    ) -> None:
        """Render the progress bar, active fill, handle dot, and time labels."""
        pygame.draw.rect(screen, (35, 45, 60), self.bar_rect, border_radius=8)

        pct = (time_pos / duration) if duration > 0 else 0.0
        pct = max(0.0, min(1.0, pct))
        fill_width = int(self.bar_rect.width * pct)

        if fill_width > 0:
            fill_color = (0, 180, 255) if tag_present else (100, 120, 140)
            fill_rect = pygame.Rect(self.bar_rect.x, self.bar_rect.y, fill_width, self.bar_rect.height)
            pygame.draw.rect(screen, fill_color, fill_rect, border_radius=8)

        scrub_x = self.bar_rect.x + fill_width
        dot_color = (255, 255, 255) if tag_present else (160, 170, 180)
        pygame.draw.circle(screen, dot_color, (scrub_x, self.bar_rect.centery), 9)

        t_cur = font_small.render(format_time(time_pos), True, (200, 210, 225))
        t_dur = font_small.render(format_time(duration), True, (130, 145, 165))
        screen.blit(t_cur, (400, 232))
        screen.blit(t_dur, (715, 232))
