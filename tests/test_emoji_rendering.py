"""Unit tests for full-color emoji rendering (ColorEmojiRenderer and EmojiFont)."""

import importlib
import os
import sys
import tempfile
import unittest
from unittest.mock import MagicMock, patch

from tests.test_milestone2 import _build_fake_pygame


class _FakeSurface:
    """Minimal Pygame Surface test double supporting size queries and blitting."""

    def __init__(self, size: tuple[int, int], flags: int = 0) -> None:
        self._size = (int(size[0]), int(size[1]))
        self.flags = flags
        self.blits: list[tuple[object, tuple[int, int]]] = []
        self.filled_color: object = None
        self.convert_alpha_called = False

    def get_width(self) -> int:
        return self._size[0]

    def get_height(self) -> int:
        return self._size[1]

    def get_size(self) -> tuple[int, int]:
        return self._size

    def fill(self, color: object) -> None:
        self.filled_color = color

    def blit(self, source: object, dest: tuple[int, int]) -> None:
        self.blits.append((source, dest))

    def convert_alpha(self) -> "_FakeSurface":
        self.convert_alpha_called = True
        return self


def _make_emoji_fake_pygame(*, include_frombytes: bool = True) -> MagicMock:
    """Extend _build_fake_pygame() with Surface, SRCALPHA, and image byte loaders."""
    fake_pg = _build_fake_pygame()
    fake_pg.SRCALPHA = 65536
    fake_pg.Surface = _FakeSurface
    fake_pg.display.get_surface.return_value = MagicMock()

    def _from_raw(data: bytes, size: tuple[int, int], fmt: str) -> _FakeSurface:
        surf = _FakeSurface(size)
        surf.raw_data = data  # type: ignore[attr-defined]
        surf.raw_fmt = fmt  # type: ignore[attr-defined]
        return surf

    if include_frombytes:
        fake_pg.image.frombytes = MagicMock(side_effect=_from_raw)
    else:
        if hasattr(fake_pg.image, "frombytes"):
            delattr(fake_pg.image, "frombytes")
    fake_pg.image.fromstring = MagicMock(side_effect=_from_raw)
    return fake_pg


def _load_emoji_module(fake_pg: MagicMock):
    """Import jonibox.ui.emoji_text cleanly under a mocked pygame module."""
    if "jonibox.ui.emoji_text" in sys.modules:
        del sys.modules["jonibox.ui.emoji_text"]
    with patch.dict(sys.modules, {"pygame": fake_pg}):
        return importlib.import_module("jonibox.ui.emoji_text")


class TestEmojiTokenization(unittest.TestCase):
    """Tests for has_emoji() and split_emoji_runs()."""

    def setUp(self) -> None:
        self.fake_pg = _make_emoji_fake_pygame()
        self.mod = _load_emoji_module(self.fake_pg)

    def test_all_jonibox_emojis_and_mixed_strings(self) -> None:
        all_emojis = ["📢", "🍽️", "🦷", "🛏️", "👋", "🧥", "❤️", "🎙️", "🔊", "⏰", "💤", "☀️", "🔔"]
        for emoji in all_emojis:
            self.assertTrue(self.mod.has_emoji(emoji), f"Expected emoji detection for {emoji!r}")
            self.assertEqual(self.mod.split_emoji_runs(emoji), [(True, emoji)])

        self.assertEqual(
            self.mod.split_emoji_runs("📢 Durchsage von Mama & Papa"),
            [(True, "📢"), (False, " Durchsage von Mama & Papa")],
        )
        self.assertEqual(
            self.mod.split_emoji_runs("⏰ Schultag"),
            [(True, "⏰"), (False, " Schultag")],
        )
        self.assertEqual(
            self.mod.split_emoji_runs("💤 Noch 5 Min"),
            [(True, "💤"), (False, " Noch 5 Min")],
        )
        self.assertEqual(
            self.mod.split_emoji_runs("Essen ist fertig! 🍕🎉"),
            [(False, "Essen ist fertig! "), (True, "🍕"), (True, "🎉")],
        )

    def test_monochrome_ui_symbols_remain_regular_text(self) -> None:
        monochrome_strings = [
            "✓ Verstanden",
            "✕ Zurück",
            "● LIVE",
            "❚❚ PAUSIERT",
            "≡ Titel (1 / 5)",
            "▶ 01",
            "▲",
            "▼",
            "♫",
            "◉",
            "↻ Nochmal versuchen",
            "－",
            "＋",
            "◌ VERBINDE…",
            "Schultag • 07:00",
        ]
        for text in monochrome_strings:
            self.assertFalse(self.mod.has_emoji(text), f"UI symbol unexpectedly matched as emoji: {text!r}")
            self.assertEqual(self.mod.split_emoji_runs(text), [(False, text)])

    def test_zwj_keycaps_skin_tones_and_flags_grouped_as_single_runs(self) -> None:
        clusters = [
            "👩‍👧‍👦",
            "👍🏽",
            "🇩🇪",
            "1️⃣",
            "#️⃣",
        ]
        for cluster in clusters:
            self.assertTrue(self.mod.has_emoji(cluster), f"Cluster not detected: {cluster!r}")
            self.assertEqual(self.mod.split_emoji_runs(cluster), [(True, cluster)])


class TestColorEmojiRenderer(unittest.TestCase):
    """Tests for PIL color emoji rendering, strike-size probing, and Pygame caching."""

    def test_pil_renders_visible_square_images_without_double_width_tofu(self) -> None:
        fake_pg = _make_emoji_fake_pygame()
        mod = _load_emoji_module(fake_pg)
        if not mod.find_emoji_font_path():
            self.skipTest("No system color emoji font available on this host.")

        renderer = mod.ColorEmojiRenderer()
        self.assertTrue(renderer.available)

        for emoji in ("🍽️", "📢", "☀️", "⏰", "❤️", "🦷", "🛏️", "🎙️", "💤"):
            img = renderer.render_pil_image(emoji, 32)
            self.assertIsNotNone(img, f"Failed to render {emoji!r}")
            assert img is not None
            self.assertEqual(img.size, (32, 32))
            self.assertEqual(img.mode, "RGBA")
            self.assertIsNotNone(img.getbbox(), f"Rendered image for {emoji!r} is blank")

            # Verify no double-width tofu glyph: when raqm is False, U+FE0F variant matches base.
            base_img = renderer.render_pil_image(emoji.replace("\ufe0f", ""), 32)
            self.assertIsNotNone(base_img)
            assert base_img is not None
            bbox_full = img.getbbox()
            bbox_base = base_img.getbbox()
            assert bbox_full is not None and bbox_base is not None
            full_w = bbox_full[2] - bbox_full[0]
            base_w = bbox_base[2] - bbox_base[0]
            self.assertLessEqual(full_w, max(base_w + 4, int(base_w * 1.25)))

    def test_surface_fromstring_fallback_and_lru_caching(self) -> None:
        fake_pg = _make_emoji_fake_pygame(include_frombytes=False)
        mod = _load_emoji_module(fake_pg)
        from PIL import Image

        renderer = mod.ColorEmojiRenderer.__new__(mod.ColorEmojiRenderer)
        renderer._cache_limit = 256
        renderer._surface_cache = mod.OrderedDict()
        renderer._pil_font = MagicMock()
        renderer._pil_image_mod = Image
        renderer._pil_draw_mod = MagicMock()
        renderer._strike_size = 109
        renderer._has_raqm = False
        renderer.font_path = "/usr/share/fonts/truetype/noto/NotoColorEmoji.ttf"

        sample_rgba = Image.new("RGBA", (24, 24), (255, 120, 40, 255))
        with patch.object(renderer, "render_pil_image", return_value=sample_rgba) as pil_mock:
            surf1 = renderer.render_surface("📢", 24)
            surf2 = renderer.render_surface("📢", 24)

        self.assertIsNotNone(surf1)
        self.assertIs(surf1, surf2)
        pil_mock.assert_called_once_with("📢", 24)
        fake_pg.image.fromstring.assert_called_once()
        self.assertTrue(surf1.convert_alpha_called)

    def test_strike_size_probing_falls_back_from_109_to_128(self) -> None:
        fake_pg = _make_emoji_fake_pygame()
        mod = _load_emoji_module(fake_pg)
        tried_sizes: list[int] = []
        sentinel_font = MagicMock()

        def _fake_truetype(_path: str, size: int):
            tried_sizes.append(size)
            if size == 109:
                raise OSError("invalid pixel size")
            return sentinel_font

        with patch.object(mod, "find_emoji_font_path", return_value="/fake/NotoColorEmoji.ttf"), patch(
            "PIL.ImageFont.truetype", side_effect=_fake_truetype
        ):
            renderer = mod.ColorEmojiRenderer()

        self.assertTrue(renderer.available)
        self.assertEqual(tried_sizes, [109, 128])
        self.assertEqual(renderer._strike_size, 128)
        self.assertIs(renderer._pil_font, sentinel_font)


class TestEmojiFont(unittest.TestCase):
    """Tests for EmojiFont fast path, compositing, caching, and missing-font fallback."""

    def _make_base_font(self, height: int = 24) -> MagicMock:
        base = MagicMock()
        base.get_height.return_value = height
        base.size.side_effect = lambda s: (len(s) * 10, height)
        base.render.side_effect = lambda text, aa, color, *args: _FakeSurface(
            (max(1, len(text) * 10), height)
        )
        return base

    def test_fast_path_for_non_emoji_text(self) -> None:
        fake_pg = _make_emoji_fake_pygame()
        mod = _load_emoji_module(fake_pg)
        base = self._make_base_font(24)
        renderer = MagicMock()
        renderer.available = True

        font = mod.EmojiFont(base, renderer)
        surf = font.render("✓ Verstanden", True, (255, 255, 255))
        base.render.assert_called_once_with("✓ Verstanden", True, (255, 255, 255))
        renderer.render_surface.assert_not_called()
        self.assertEqual(surf.get_size(), (len("✓ Verstanden") * 10, 24))
        self.assertEqual(font.size("✓ Verstanden"), (len("✓ Verstanden") * 10, 24))

    def test_composite_rendering_sizing_and_cache(self) -> None:
        fake_pg = _make_emoji_fake_pygame()
        mod = _load_emoji_module(fake_pg)
        base = self._make_base_font(24)
        emoji_px = max(12, int(round(24 * 0.94)))
        emoji_surf = _FakeSurface((emoji_px, emoji_px))

        renderer = MagicMock()
        renderer.available = True
        renderer.render_surface.return_value = emoji_surf

        font = mod.EmojiFont(base, renderer)
        text = "📢 Durchsage"
        expected_w = emoji_px + len(" Durchsage") * 10

        self.assertEqual(font.size(text), (expected_w, 24))

        surf1 = font.render(text, True, (255, 224, 150))
        surf2 = font.render(text, True, (255, 224, 150))
        self.assertIs(surf1, surf2)
        self.assertEqual(surf1.get_size(), (expected_w, 24))
        self.assertEqual(len(surf1.blits), 2)
        self.assertIs(surf1.blits[0][0], emoji_surf)
        self.assertEqual(surf1.blits[1][1][0], emoji_px)

    def test_missing_emoji_font_strips_emojis_cleanly(self) -> None:
        fake_pg = _make_emoji_fake_pygame()
        mod = _load_emoji_module(fake_pg)
        base = self._make_base_font(24)
        renderer = MagicMock()
        renderer.available = False

        font = mod.EmojiFont(base, renderer)
        text = "📢 Durchsage von Mama & Papa"
        self.assertEqual(font.size(text), (len("Durchsage von Mama & Papa") * 10, 24))
        font.render(text, True, (255, 255, 255))
        base.render.assert_called_once_with("Durchsage von Mama & Papa", True, (255, 255, 255))


class TestRendererAndInstallIntegration(unittest.TestCase):
    """Tests for UIRenderer font wrapping and jonibox-install.sh package inclusion."""

    def test_ui_renderer_wraps_all_fonts_in_emoji_font(self) -> None:
        fake_pg = _make_emoji_fake_pygame()
        with patch.dict(sys.modules, {"pygame": fake_pg}):
            for mod_name in ("jonibox.ui.emoji_text", "jonibox.ui.renderer"):
                if mod_name in sys.modules:
                    del sys.modules[mod_name]

            emoji_mod = importlib.import_module("jonibox.ui.emoji_text")
            renderer_mod = importlib.import_module("jonibox.ui.renderer")

            sm = MagicMock()
            renderer = renderer_mod.UIRenderer(sm, fullscreen=False)
            with patch.object(emoji_mod, "find_emoji_font_path", return_value=None):
                renderer.initialize()

            self.assertEqual(
                set(renderer._fonts.keys()),
                {"clock", "hero", "huge", "title", "med", "small"},
            )
            for key, font_obj in renderer._fonts.items():
                self.assertIsInstance(
                    font_obj,
                    emoji_mod.EmojiFont,
                    f"Font {key!r} is not wrapped in EmojiFont",
                )

    def test_install_script_includes_fonts_noto_color_emoji(self) -> None:
        repo_root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
        install_path = os.path.join(repo_root, "jonibox-install.sh")
        with open(install_path, "r", encoding="utf-8") as handle:
            content = handle.read()
        self.assertIn("fonts-noto-color-emoji", content)


if __name__ == "__main__":
    unittest.main()
