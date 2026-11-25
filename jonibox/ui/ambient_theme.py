"""Dynamic cover color extraction, contrast clamping, and gradient surface caching."""

from collections import OrderedDict
import colorsys
from dataclasses import dataclass
import logging
import math
import os
from typing import Iterable, Optional

import pygame

logger = logging.getLogger(__name__)


@dataclass(frozen=True)
class AmbientPalette:
    """Dark-mode-clamped color palette derived from album or station artwork."""

    bg_top: tuple[int, int, int]
    bg_bottom: tuple[int, int, int]
    card_tint: tuple[int, int, int]
    accent_color: tuple[int, int, int]
    cover_glow: tuple[int, int, int]


DEFAULT_AMBIENT_PALETTE: AmbientPalette = AmbientPalette(
    bg_top=(18, 24, 34),
    bg_bottom=(12, 15, 20),
    card_tint=(24, 30, 40),
    accent_color=(74, 144, 226),
    cover_glow=(48, 66, 92),
)


@dataclass(frozen=True)
class AmbientThemeEntry:
    """Cached palette and pre-rendered vertical background gradient for a cover."""

    cache_key: tuple[Optional[str], float, int, int]
    palette: AmbientPalette
    gradient_surface: Optional[pygame.Surface]


def _srgb_channel_to_linear(channel: int) -> float:
    """Convert an 8-bit sRGB channel value to linear luminance space."""
    normalized = max(0.0, min(1.0, float(channel) / 255.0))
    if normalized <= 0.04045:
        return normalized / 12.92
    return ((normalized + 0.055) / 1.055) ** 2.4


def relative_luminance(rgb: tuple[int, int, int]) -> float:
    """Compute WCAG 2.1 relative luminance in [0.0, 1.0] for an RGB tuple."""
    r_lin = _srgb_channel_to_linear(rgb[0])
    g_lin = _srgb_channel_to_linear(rgb[1])
    b_lin = _srgb_channel_to_linear(rgb[2])
    return 0.2126 * r_lin + 0.7152 * g_lin + 0.0722 * b_lin


def contrast_ratio(rgb1: tuple[int, int, int], rgb2: tuple[int, int, int]) -> float:
    """Compute the WCAG 2.1 contrast ratio between two RGB colors."""
    lum1 = relative_luminance(rgb1)
    lum2 = relative_luminance(rgb2)
    brighter = max(lum1, lum2)
    darker = min(lum1, lum2)
    return (brighter + 0.05) / (darker + 0.05)


def lerp_color(
    c1: tuple[int, int, int],
    c2: tuple[int, int, int],
    t: float,
) -> tuple[int, int, int]:
    """Linearly interpolate between two RGB colors with t clamped to [0.0, 1.0]."""
    factor = max(0.0, min(1.0, float(t)))
    return (
        max(0, min(255, int(round(c1[0] + (c2[0] - c1[0]) * factor)))),
        max(0, min(255, int(round(c1[1] + (c2[1] - c1[1]) * factor)))),
        max(0, min(255, int(round(c1[2] + (c2[2] - c1[2]) * factor)))),
    )


def blend_palettes(
    start: AmbientPalette,
    end: AmbientPalette,
    t: float,
) -> AmbientPalette:
    """Interpolate all semantic colors between two AmbientPalette instances."""
    factor = max(0.0, min(1.0, float(t)))
    return AmbientPalette(
        bg_top=lerp_color(start.bg_top, end.bg_top, factor),
        bg_bottom=lerp_color(start.bg_bottom, end.bg_bottom, factor),
        card_tint=lerp_color(start.card_tint, end.card_tint, factor),
        accent_color=lerp_color(start.accent_color, end.accent_color, factor),
        cover_glow=lerp_color(start.cover_glow, end.cover_glow, factor),
    )


def _hsv_to_rgb_int(h: float, s: float, v: float) -> tuple[int, int, int]:
    """Convert normalized HSV floats in [0.0, 1.0] to clamped 8-bit RGB."""
    r, g, b = colorsys.hsv_to_rgb(h % 1.0, max(0.0, min(1.0, s)), max(0.0, min(1.0, v)))
    return (
        max(0, min(255, int(round(r * 255.0)))),
        max(0, min(255, int(round(g * 255.0)))),
        max(0, min(255, int(round(b * 255.0)))),
    )


def extract_ambient_palette_from_pixels(
    pixels: Iterable[tuple[int, ...]],
) -> AmbientPalette:
    """Extract a dark-mode-safe AmbientPalette from an iterable of RGB/RGBA pixels."""
    bin_weights = [0.0] * 12
    bin_sin = [0.0] * 12
    bin_cos = [0.0] * 12
    bin_sat = [0.0] * 12
    bin_val = [0.0] * 12

    for pixel in pixels:
        if len(pixel) < 3:
            continue
        if len(pixel) >= 4 and int(pixel[3]) < 128:
            continue

        r = max(0, min(255, int(pixel[0])))
        g = max(0, min(255, int(pixel[1])))
        b = max(0, min(255, int(pixel[2])))

        h, s, v = colorsys.rgb_to_hsv(r / 255.0, g / 255.0, b / 255.0)

        # Ignore near-black, near-white, and washed-out gray pixels.
        if v < 0.12 or (v > 0.94 and s < 0.15) or s < 0.12:
            continue

        weight = s * (0.4 + 0.6 * v)
        bin_idx = int(h * 12.0) % 12
        angle = 2.0 * math.pi * h

        bin_weights[bin_idx] += weight
        bin_sin[bin_idx] += weight * math.sin(angle)
        bin_cos[bin_idx] += weight * math.cos(angle)
        bin_sat[bin_idx] += weight * s
        bin_val[bin_idx] += weight * v

    best_idx = max(range(12), key=lambda idx: bin_weights[idx])
    best_weight = bin_weights[best_idx]
    if best_weight <= 0.0:
        return DEFAULT_AMBIENT_PALETTE

    h_dom = (math.atan2(bin_sin[best_idx], bin_cos[best_idx]) / (2.0 * math.pi)) % 1.0
    s_dom = bin_sat[best_idx] / best_weight
    v_dom = bin_val[best_idx] / best_weight

    bg_sat = min(0.55, max(0.22, s_dom * 0.65))
    bg_top_val = max(0.10, min(0.18, 0.10 + v_dom * 0.08))
    bg_bottom_val = max(0.06, min(0.11, 0.06 + v_dom * 0.05))
    if bg_bottom_val > bg_top_val - 0.02:
        bg_bottom_val = max(0.06, bg_top_val - 0.02)

    card_sat = min(0.45, max(0.18, bg_sat * 0.85))
    card_val = max(0.14, min(0.22, bg_top_val + 0.04))

    accent_sat = max(0.45, min(0.85, s_dom))
    accent_val = max(0.55, min(0.85, max(v_dom, 0.65)))

    glow_sat = min(0.65, max(0.30, s_dom * 0.75))
    glow_val = max(0.28, min(0.42, 0.28 + v_dom * 0.14))

    return AmbientPalette(
        bg_top=_hsv_to_rgb_int(h_dom, bg_sat, bg_top_val),
        bg_bottom=_hsv_to_rgb_int(h_dom, bg_sat, bg_bottom_val),
        card_tint=_hsv_to_rgb_int(h_dom, card_sat, card_val),
        accent_color=_hsv_to_rgb_int(h_dom, accent_sat, accent_val),
        cover_glow=_hsv_to_rgb_int(h_dom, glow_sat, glow_val),
    )


def extract_ambient_palette(
    surface: Optional[pygame.Surface],
    sample_size: int = 24,
) -> AmbientPalette:
    """Downscale a Pygame cover surface to 24x24 and extract its dark-mode palette."""
    if surface is None:
        return DEFAULT_AMBIENT_PALETTE

    size = max(1, int(sample_size))
    try:
        scaled = pygame.transform.smoothscale(surface, (size, size))
        get_at = getattr(scaled, "get_at", None)
        if not callable(get_at):
            return DEFAULT_AMBIENT_PALETTE

        pixels: list[tuple[int, ...]] = []
        for y in range(size):
            for x in range(size):
                raw_pixel = get_at((x, y))
                if len(raw_pixel) < 3 or not isinstance(raw_pixel[0], int):
                    return DEFAULT_AMBIENT_PALETTE
                pixels.append(tuple(int(channel) for channel in raw_pixel[:4]))
        return extract_ambient_palette_from_pixels(pixels)
    except Exception as exc:
        logger.debug("Falling back to default ambient palette: %s", exc)
        return DEFAULT_AMBIENT_PALETTE


def render_vertical_gradient(
    width: int,
    height: int,
    bg_top: tuple[int, int, int],
    bg_bottom: tuple[int, int, int],
) -> Optional[pygame.Surface]:
    """Pre-render a vertical RGB gradient surface for single-blit frame rendering."""
    target_w = max(1, int(width))
    target_h = max(1, int(height))
    try:
        surface = pygame.Surface((target_w, target_h))
    except Exception:
        return None

    convert_fn = getattr(surface, "convert", None)
    if callable(convert_fn):
        try:
            converted = convert_fn()
            if converted is not None:
                surface = converted
        except Exception:
            pass

    denom = max(1, target_h - 1)
    try:
        for y in range(target_h):
            row_color = lerp_color(bg_top, bg_bottom, y / denom)
            pygame.draw.line(surface, row_color, (0, y), (target_w - 1, y))
    except Exception as exc:
        logger.debug("Could not render ambient gradient lines: %s", exc)
        return None

    return surface


def _read_cover_mtime(cover_path: Optional[str]) -> float:
    """Return file mtime for cache invalidation, or 0.0 when unavailable."""
    if not cover_path:
        return 0.0
    try:
        return float(os.path.getmtime(cover_path))
    except OSError:
        return 0.0


class AmbientThemeCache:
    """LRU cache storing extracted palettes and pre-rendered gradient surfaces."""

    def __init__(self, max_entries: int = 12) -> None:
        self.max_entries: int = max(1, int(max_entries))
        self._entries: OrderedDict[tuple[Optional[str], float, int, int], AmbientThemeEntry] = (
            OrderedDict()
        )

    def __len__(self) -> int:
        return len(self._entries)

    def clear(self) -> None:
        """Remove all cached palettes and pre-rendered gradient surfaces."""
        self._entries.clear()

    def resolve_cache_key(
        self,
        cover_path: Optional[str],
        width: int,
        height: int,
    ) -> tuple[Optional[str], float, int, int]:
        """Build the cache key from cover path, file modification time, and dimensions."""
        return (cover_path, _read_cover_mtime(cover_path), int(width), int(height))

    def get_or_create(
        self,
        cover_path: Optional[str],
        cover_surface: Optional[pygame.Surface],
        width: int = 800,
        height: int = 480,
    ) -> AmbientThemeEntry:
        """Return a cached AmbientThemeEntry or build and store a new one."""
        key = self.resolve_cache_key(cover_path, width, height)
        cached = self._entries.get(key)
        if cached is not None:
            self._entries.move_to_end(key)
            return cached

        palette = extract_ambient_palette(cover_surface)
        gradient_surface = render_vertical_gradient(
            width=width,
            height=height,
            bg_top=palette.bg_top,
            bg_bottom=palette.bg_bottom,
        )
        entry = AmbientThemeEntry(
            cache_key=key,
            palette=palette,
            gradient_surface=gradient_surface,
        )
        self._entries[key] = entry
        while len(self._entries) > self.max_entries:
            self._entries.popitem(last=False)
        return entry
