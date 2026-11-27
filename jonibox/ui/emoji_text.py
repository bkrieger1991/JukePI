"""Full-color emoji text rendering for Pygame via Pillow and NotoColorEmoji."""

from collections import OrderedDict
import logging
import os
import re
import shutil
import subprocess
from typing import Any, Optional

import pygame

logger = logging.getLogger(__name__)

_BMP_EMOJI_CLASS = (
    "["
    "\u231a\u231b\u23e9-\u23f3\u23f8-\u23fa"
    "\u2600-\u2604\u260e\u2611\u2614-\u2615\u2618\u261d\u2620\u2622-\u2623"
    "\u2626\u262a\u262e-\u262f\u2638-\u263a\u2640\u2642\u2648-\u2653"
    "\u2660\u2663\u2665-\u2666\u2668\u267b\u267f\u2692-\u2697\u2699"
    "\u269b-\u269c\u26a0-\u26a1\u26aa-\u26ab\u26b0-\u26b1\u26bd-\u26be"
    "\u26c4-\u26c5\u26c8\u26ce-\u26cf\u26d1\u26d3-\u26d4\u26e9-\u26ea"
    "\u26f0-\u26f5\u26f7-\u26fa\u26fd"
    "\u2702\u2705\u2708-\u270d\u270f\u2712\u2714\u2716\u271d\u2721\u2728"
    "\u2733-\u2734\u2744\u2747\u274c\u274e\u2753-\u2755\u2757"
    "\u2763-\u2764\u2795-\u2797\u27a1\u27b0\u27bf"
    "\u2b05-\u2b07\u2b1b-\u2b1c\u2b50\u2b55"
    "\u3030\u303d\u3297\u3299"
    "]"
)

_EMOJI_PART = (
    rf"(?:(?:[\U0001F000-\U0001FAFF\U0001FC00-\U0001FFFD]|{_BMP_EMOJI_CLASS})"
    rf"(?:\ufe0f|[\U0001F3FB-\U0001F3FF])*|[\u203c-\u3299]\ufe0f(?:[\U0001F3FB-\U0001F3FF])?)"
)

_EMOJI_CLUSTER_RE = re.compile(
    rf"(?:[#*0-9]\ufe0f?\u20e3|[\U0001F1E6-\U0001F1FF]{{2}}|{_EMOJI_PART}(?:\u200d{_EMOJI_PART})*)"
)

_SKIN_TONE_RE = re.compile(r"[\U0001F3FB-\U0001F3FF]")


def has_emoji(text: str) -> bool:
    """Return True when text contains at least one emoji grapheme cluster."""
    if not text or text.isascii():
        return False
    return _EMOJI_CLUSTER_RE.search(text) is not None


def split_emoji_runs(text: str) -> list[tuple[bool, str]]:
    """Split text into alternating (is_emoji, segment) runs without empty segments."""
    if not text:
        return []
    if text.isascii():
        return [(False, text)]

    runs: list[tuple[bool, str]] = []
    pos = 0
    for match in _EMOJI_CLUSTER_RE.finditer(text):
        start, end = match.span()
        if start > pos:
            runs.append((False, text[pos:start]))
        runs.append((True, text[start:end]))
        pos = end
    if pos < len(text):
        runs.append((False, text[pos:]))
    return runs


def find_emoji_font_path(explicit_path: Optional[str] = None) -> Optional[str]:
    """Locate an available system color emoji font file on Raspberry Pi, Windows, or macOS."""
    candidates: list[str] = []
    if explicit_path:
        candidates.append(explicit_path)

    env_path = os.environ.get("JONIBOX_EMOJI_FONT")
    if env_path:
        candidates.append(env_path)

    candidates.extend(
        [
            "/usr/share/fonts/truetype/noto/NotoColorEmoji.ttf",
            "/usr/share/fonts/noto/NotoColorEmoji.ttf",
            "/usr/share/fonts/truetype/noto-color-emoji/NotoColorEmoji.ttf",
            "/usr/local/share/fonts/NotoColorEmoji.ttf",
            "C:/Windows/Fonts/seguiemj.ttf",
            "/System/Library/Fonts/Apple Color Emoji.ttc",
        ]
    )

    for candidate in candidates:
        if candidate and os.path.isfile(candidate):
            return candidate

    if os.name == "posix":
        fc_match = shutil.which("fc-match")
        if fc_match:
            try:
                proc = subprocess.run(
                    [fc_match, "--format=%{file}", "Noto Color Emoji"],
                    capture_output=True,
                    text=True,
                    timeout=2.0,
                    check=False,
                )
                resolved = proc.stdout.strip()
                if (
                    proc.returncode == 0
                    and resolved
                    and os.path.isfile(resolved)
                    and "emoji" in os.path.basename(resolved).lower()
                ):
                    return resolved
            except (OSError, subprocess.SubprocessError):
                pass

    return None


class ColorEmojiRenderer:
    """Renders full-color emoji glyphs via Pillow and caches Pygame surfaces."""

    STRIKE_SIZES: tuple[int, ...] = (109, 128, 136, 72, 64)

    def __init__(self, font_path: Optional[str] = None, cache_limit: int = 256) -> None:
        self._cache_limit: int = max(1, int(cache_limit))
        self._surface_cache: OrderedDict[tuple[str, int], pygame.Surface] = OrderedDict()
        self._pil_image_mod: Any = None
        self._pil_draw_mod: Any = None
        self._pil_font: Any = None
        self._strike_size: int = 109
        self._has_raqm: bool = False
        self.font_path: Optional[str] = None

        try:
            from PIL import Image, ImageDraw, ImageFont, features  # type: ignore

            self._pil_image_mod = Image
            self._pil_draw_mod = ImageDraw
            self._has_raqm = bool(features.check("raqm"))
        except Exception as exc:
            logger.warning(
                "Pillow is unavailable (%s); color emojis on the Pi screen will be omitted.",
                exc,
            )
            return

        resolved = find_emoji_font_path(font_path)
        self.font_path = resolved
        if not resolved:
            logger.warning(
                "No color emoji font found (missing fonts-noto-color-emoji). "
                "Run 'sudo apt install -y fonts-noto-color-emoji' or '.\\deploy.ps1 -Provision'."
            )
            return

        for strike_size in self.STRIKE_SIZES:
            try:
                self._pil_font = ImageFont.truetype(resolved, strike_size)
                self._strike_size = strike_size
                break
            except Exception:
                continue

        if self._pil_font is None:
            logger.warning(
                "Failed to load color emoji font '%s'; install fonts-noto-color-emoji or run '.\\deploy.ps1 -Provision'.",
                resolved,
            )

    @property
    def available(self) -> bool:
        """Return True when Pillow and a usable color emoji font are loaded."""
        return self._pil_font is not None

    def _normalize_for_pillow(self, emoji: str, strip_variation: bool) -> str:
        """Strip variation selectors (and ZWJ/skin modifiers without raqm) to avoid tofu glyphs."""
        candidate = emoji
        if strip_variation:
            candidate = candidate.replace("\ufe0f", "").replace("\ufe0e", "")
        if not self._has_raqm:
            if "\u200d" in candidate:
                parts = [part for part in candidate.split("\u200d") if part]
                candidate = parts[0] if parts else candidate
            candidate = _SKIN_TONE_RE.sub("", candidate)
        return candidate

    def _draw_candidate(self, candidate: str) -> Optional[tuple[Any, tuple[int, int, int, int]]]:
        """Draw candidate emoji onto a temporary transparent canvas and measure tight bbox."""
        if not candidate or self._pil_image_mod is None or self._pil_draw_mod is None:
            return None

        pad = max(16, self._strike_size // 4)
        canvas_dim = max(self._strike_size * 2, 256) + 2 * pad
        img = self._pil_image_mod.new("RGBA", (canvas_dim, canvas_dim), (0, 0, 0, 0))
        draw = self._pil_draw_mod.Draw(img)
        try:
            draw.text(
                (pad, pad),
                candidate,
                font=self._pil_font,
                fill=(255, 255, 255, 255),
                embedded_color=True,
            )
        except TypeError:
            draw.text((pad, pad), candidate, font=self._pil_font, fill=(255, 255, 255, 255))
        except Exception:
            return None

        bbox = img.getbbox()
        if bbox is None:
            return None
        return (img, bbox)

    def render_pil_image(self, emoji: str, target_px: int) -> Any:
        """Render a single emoji cluster into a centered square RGBA Pillow image."""
        if not self.available or target_px <= 0 or not emoji:
            return None

        rendered = None
        if self._has_raqm:
            candidate = self._normalize_for_pillow(emoji, strip_variation=False)
            rendered = self._draw_candidate(candidate)
            if rendered is not None and "\ufe0f" in emoji:
                _, bbox = rendered
                w = bbox[2] - bbox[0]
                h = max(1, bbox[3] - bbox[1])
                if w > h * 1.65:
                    rendered = None

        if rendered is None:
            fallback_candidate = self._normalize_for_pillow(emoji, strip_variation=True)
            rendered = self._draw_candidate(fallback_candidate)

        if rendered is None:
            return None

        img, bbox = rendered
        cropped = img.crop(bbox)
        crop_w, crop_h = cropped.size
        if crop_w <= 0 or crop_h <= 0:
            return None

        inner = max(1, int(round(target_px * 0.94)))
        scale = min(inner / float(crop_w), inner / float(crop_h))
        new_w = max(1, int(round(crop_w * scale)))
        new_h = max(1, int(round(crop_h * scale)))

        resampling = getattr(self._pil_image_mod, "Resampling", self._pil_image_mod)
        resample_filter = getattr(resampling, "LANCZOS", 1)
        resized = cropped.resize((new_w, new_h), resample_filter)

        square = self._pil_image_mod.new("RGBA", (target_px, target_px), (0, 0, 0, 0))
        paste_x = (target_px - new_w) // 2
        paste_y = (target_px - new_h) // 2
        square.paste(resized, (paste_x, paste_y), resized)
        return square

    def render_surface(self, emoji: str, target_px: int) -> Optional[pygame.Surface]:
        """Render and LRU-cache an RGBA Pygame surface for the given emoji and size."""
        if not self.available or target_px <= 0 or not emoji:
            return None

        key = (emoji, int(target_px))
        cached = self._surface_cache.get(key)
        if cached is not None:
            self._surface_cache.move_to_end(key)
            return cached

        pil_img = self.render_pil_image(emoji, int(target_px))
        if pil_img is None:
            return None

        frombytes_fn = getattr(pygame.image, "frombytes", None) or getattr(
            pygame.image, "fromstring", None
        )
        if not callable(frombytes_fn):
            return None

        surf = frombytes_fn(pil_img.tobytes(), pil_img.size, "RGBA")
        try:
            if pygame.display.get_surface() is not None and hasattr(surf, "convert_alpha"):
                surf = surf.convert_alpha()
        except Exception:
            pass

        self._surface_cache[key] = surf
        while len(self._surface_cache) > self._cache_limit:
            self._surface_cache.popitem(last=False)
        return surf


class EmojiFont:
    """Drop-in Pygame font wrapper that composites color emojis alongside regular text."""

    def __init__(
        self,
        base_font: pygame.font.Font,
        emoji_renderer: Optional[ColorEmojiRenderer] = None,
        cache_limit: int = 128,
    ) -> None:
        self._base_font: pygame.font.Font = base_font
        self._emoji_renderer: Optional[ColorEmojiRenderer] = emoji_renderer
        self._cache_limit: int = max(1, int(cache_limit))
        self._render_cache: OrderedDict[tuple[Any, ...], pygame.Surface] = OrderedDict()

    def _get_base_height(self) -> int:
        """Query line height from the wrapped Pygame font safely."""
        get_height = getattr(self._base_font, "get_height", None)
        if callable(get_height):
            try:
                h = get_height()
                if isinstance(h, (int, float)) and not isinstance(h, bool) and h > 0:
                    return int(h)
            except Exception:
                pass
        size_fn = getattr(self._base_font, "size", None)
        if callable(size_fn):
            try:
                measured = size_fn("Ag")
                if (
                    isinstance(measured, tuple)
                    and len(measured) >= 2
                    and isinstance(measured[1], (int, float))
                    and not isinstance(measured[1], bool)
                    and measured[1] > 0
                ):
                    return int(measured[1])
            except Exception:
                pass
        return 24

    def _emoji_px(self) -> int:
        """Return target square pixel size for emojis matching this font's line height."""
        return max(12, int(round(self._get_base_height() * 0.94)))

    @staticmethod
    def _strip_unrenderable_emojis(text: str) -> str:
        """Remove emoji clusters cleanly when no color emoji font is installed."""
        if not text:
            return ""
        parts = [seg for is_emoji, seg in split_emoji_runs(text) if not is_emoji]
        return re.sub(r"\s{2,}", " ", "".join(parts)).strip()

    def _render_base(
        self,
        text: str,
        antialias: bool,
        color: Any,
        background: Any = None,
    ) -> pygame.Surface:
        """Call the underlying Pygame Font.render respecting its optional background argument."""
        if background is not None:
            return self._base_font.render(text, antialias, color, background)
        return self._base_font.render(text, antialias, color)

    def get_height(self) -> int:
        return self._base_font.get_height()

    def get_linesize(self) -> int:
        return self._base_font.get_linesize()

    def get_ascent(self) -> int:
        return self._base_font.get_ascent()

    def get_descent(self) -> int:
        return self._base_font.get_descent()

    def __getattr__(self, name: str) -> Any:
        return getattr(self._base_font, name)

    def size(self, text: str) -> tuple[int, int]:
        """Measure pixel dimensions including any color emoji clusters."""
        if not text or not has_emoji(text):
            return self._base_font.size(text)

        if self._emoji_renderer is None or not self._emoji_renderer.available:
            return self._base_font.size(self._strip_unrenderable_emojis(text))

        emoji_px = self._emoji_px()
        base_height = self._get_base_height()
        total_w = 0
        max_h = base_height

        for is_emoji, seg in split_emoji_runs(text):
            if is_emoji:
                if self._emoji_renderer.render_surface(seg, emoji_px) is not None:
                    total_w += emoji_px
                    max_h = max(max_h, emoji_px)
            else:
                seg_w, seg_h = self._base_font.size(seg)
                total_w += int(seg_w)
                max_h = max(max_h, int(seg_h))

        return (total_w, max_h)

    def render(
        self,
        text: str,
        antialias: bool,
        color: Any,
        background: Any = None,
    ) -> pygame.Surface:
        """Render text with inline full-color emojis onto a Pygame surface."""
        if not text or not has_emoji(text):
            return self._render_base(text, antialias, color, background=background)

        norm_color = tuple(color) if isinstance(color, (tuple, list)) else color
        norm_bg = tuple(background) if isinstance(background, (tuple, list)) else background
        cache_key = (text, bool(antialias), norm_color, norm_bg)
        cached = self._render_cache.get(cache_key)
        if cached is not None:
            self._render_cache.move_to_end(cache_key)
            return cached

        if self._emoji_renderer is None or not self._emoji_renderer.available:
            fallback_text = self._strip_unrenderable_emojis(text)
            return self._render_base(fallback_text, antialias, color, background=background)

        emoji_px = self._emoji_px()
        base_height = self._get_base_height()
        parts: list[pygame.Surface] = []

        for is_emoji, seg in split_emoji_runs(text):
            if is_emoji:
                emoji_surf = self._emoji_renderer.render_surface(seg, emoji_px)
                if emoji_surf is not None:
                    parts.append(emoji_surf)
            else:
                parts.append(self._base_font.render(seg, antialias, color))

        if not parts:
            canvas = pygame.Surface((1, max(1, base_height)), pygame.SRCALPHA)
            if background is not None:
                canvas.fill(background)
            return canvas

        total_w = max(1, sum(part.get_width() for part in parts))
        total_h = max(base_height, max(part.get_height() for part in parts))
        canvas = pygame.Surface((total_w, total_h), pygame.SRCALPHA)
        if background is not None:
            canvas.fill(background)

        x = 0
        for part in parts:
            y = (total_h - part.get_height()) // 2
            canvas.blit(part, (x, y))
            x += part.get_width()

        self._render_cache[cache_key] = canvas
        while len(self._render_cache) > self._cache_limit:
            self._render_cache.popitem(last=False)
        return canvas
