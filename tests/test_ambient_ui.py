"""Comprehensive unit tests for Milestone 10: Dynamic Cover Colors (Ambient UI)."""

import colorsys
import gc
import importlib
import os
import tempfile
import types
import unittest
from unittest.mock import MagicMock, patch

import customtkinter as ctk
from fastapi.testclient import TestClient

from jonibox.api.server import create_app
from jonibox.audio_engine import AudioEngine
from jonibox.config_manager import ConfigManager, DisplayConfig, JoniBoxConfig
from jonibox.library_scanner import Album, LibraryScanner
from jonibox.state_machine import ScreenMode, StateMachine
from jonibox_manager.ui.views.settings_view import SettingsView
from tests.test_milestone2 import _FakeRect, _build_fake_pygame


class _FakeSurface:
    """Trackable Pygame Surface stub supporting pixel sampling, alpha, and blits."""

    def __init__(
        self,
        size: tuple[int, int],
        fill_color: tuple[int, int, int] = (0, 0, 0),
        pixels: dict[tuple[int, int], tuple[int, ...]] | None = None,
    ) -> None:
        self._size = size
        self._fill_color = fill_color
        self._pixels = dict(pixels or {})
        self.alpha_history: list[int | None] = []
        self.current_alpha: int | None = None
        self.blits: list[tuple[object, tuple[int, int], int | None]] = []
        self.fills: list[tuple[int, int, int]] = []
        self.rect_calls: list[tuple[tuple[int, int, int], object, int]] = []
        self.lines_drawn: int = 0

    def get_size(self) -> tuple[int, int]:
        return self._size

    def get_at(self, pos: tuple[int, int]) -> tuple[int, ...]:
        return self._pixels.get(pos, self._fill_color)

    def convert(self) -> "_FakeSurface":
        return self

    def set_alpha(self, alpha: int | None) -> None:
        self.current_alpha = alpha
        self.alpha_history.append(alpha)

    def blit(self, source: object, dest: tuple[int, int]) -> None:
        src_alpha = getattr(source, "current_alpha", None)
        self.blits.append((source, dest, src_alpha))

    def fill(self, color: tuple[int, int, int]) -> None:
        self.fills.append(color)

    def get_clip(self) -> None:
        return None

    def set_clip(self, _rect: object) -> None:
        return None


def _build_ambient_fake_pygame() -> MagicMock:
    """Create a fake pygame module whose Surface and draw primitives are trackable."""
    fake_pg = _build_fake_pygame()

    def make_surface(size: tuple[int, int]) -> _FakeSurface:
        return _FakeSurface(size)

    def smoothscale(surface: object, size: tuple[int, int]) -> _FakeSurface:
        if isinstance(surface, _FakeSurface):
            w, h = size
            src_w, src_h = surface.get_size()
            scaled_pixels: dict[tuple[int, int], tuple[int, ...]] = {}
            for y in range(h):
                for x in range(w):
                    sx = min(src_w - 1, int(x * src_w / max(1, w)))
                    sy = min(src_h - 1, int(y * src_h / max(1, h)))
                    scaled_pixels[(x, y)] = surface.get_at((sx, sy))
            return _FakeSurface(size, fill_color=surface._fill_color, pixels=scaled_pixels)
        return _FakeSurface(size)

    def draw_line(
        surface: object,
        _color: tuple[int, int, int],
        _start: object,
        _end: object,
        _width: int = 1,
    ) -> None:
        if isinstance(surface, _FakeSurface):
            surface.lines_drawn += 1

    def draw_rect(
        surface: object,
        color: tuple[int, int, int],
        rect: object,
        width: int = 0,
        border_radius: int = 0,
    ) -> None:
        if isinstance(surface, _FakeSurface):
            surface.rect_calls.append((color, rect, width))

    fake_pg.Surface = make_surface
    fake_pg.transform.smoothscale.side_effect = smoothscale
    fake_pg.draw.line.side_effect = draw_line
    fake_pg.draw.rect.side_effect = draw_rect
    return fake_pg


def _load_ambient_modules(fake_pg: MagicMock):
    """Reload ambient UI modules under the supplied fake pygame module."""
    with patch.dict("sys.modules", {"pygame": fake_pg}):
        import jonibox.ui.ambient_theme as ambient_mod
        import jonibox.ui.widgets.progress_bar as progress_mod
        import jonibox.ui.widgets.track_list_overlay as overlay_mod
        import jonibox.ui.screens.player_screen as player_mod
        import jonibox.ui.renderer as renderer_mod

        importlib.reload(ambient_mod)
        importlib.reload(progress_mod)
        importlib.reload(overlay_mod)
        importlib.reload(player_mod)
        importlib.reload(renderer_mod)
        return ambient_mod, progress_mod, overlay_mod, player_mod, renderer_mod


class TestAmbientColorExtraction(unittest.TestCase):
    """Tests for dominant color extraction, neutral filtering, and WCAG contrast clamping."""

    def test_extracts_distinct_dominant_hues_and_enforces_wcag_contrast(self) -> None:
        fake_pg = _build_ambient_fake_pygame()
        ambient_mod, *_ = _load_ambient_modules(fake_pg)

        for hue_step in range(12):
            hue = (hue_step + 0.25) / 12.0
            r, g, b = colorsys.hsv_to_rgb(hue, 0.95, 1.0)
            rgb = (int(round(r * 255)), int(round(g * 255)), int(round(b * 255)))
            palette = ambient_mod.extract_ambient_palette_from_pixels([rgb] * 64)

            _, top_s, top_v = colorsys.rgb_to_hsv(
                palette.bg_top[0] / 255.0,
                palette.bg_top[1] / 255.0,
                palette.bg_top[2] / 255.0,
            )
            _, bot_s, bot_v = colorsys.rgb_to_hsv(
                palette.bg_bottom[0] / 255.0,
                palette.bg_bottom[1] / 255.0,
                palette.bg_bottom[2] / 255.0,
            )
            _, acc_s, acc_v = colorsys.rgb_to_hsv(
                palette.accent_color[0] / 255.0,
                palette.accent_color[1] / 255.0,
                palette.accent_color[2] / 255.0,
            )

            self.assertLessEqual(top_s, 0.56)
            self.assertGreaterEqual(top_v, 0.09)
            self.assertLessEqual(top_v, 0.19)

            self.assertLessEqual(bot_s, 0.56)
            self.assertGreaterEqual(bot_v, 0.05)
            self.assertLessEqual(bot_v, 0.12)

            self.assertGreaterEqual(acc_s, 0.44)
            self.assertLessEqual(acc_s, 0.86)
            self.assertGreaterEqual(acc_v, 0.54)
            self.assertLessEqual(acc_v, 0.86)

            white = (255, 255, 255)
            self.assertGreaterEqual(ambient_mod.contrast_ratio(white, palette.bg_top), 7.0)
            self.assertGreaterEqual(ambient_mod.contrast_ratio(white, palette.bg_bottom), 7.0)
            self.assertGreaterEqual(ambient_mod.contrast_ratio(white, palette.card_tint), 7.0)

        red_pal = ambient_mod.extract_ambient_palette_from_pixels([(235, 35, 35)] * 40)
        green_pal = ambient_mod.extract_ambient_palette_from_pixels([(35, 220, 60)] * 40)
        blue_pal = ambient_mod.extract_ambient_palette_from_pixels([(35, 90, 240)] * 40)

        self.assertGreater(red_pal.accent_color[0], red_pal.accent_color[2])
        self.assertGreater(green_pal.accent_color[1], green_pal.accent_color[0])
        self.assertGreater(blue_pal.accent_color[2], blue_pal.accent_color[0])

    def test_mixed_cover_motif_wins_over_neutral_border_and_monochrome_falls_back(self) -> None:
        fake_pg = _build_ambient_fake_pygame()
        ambient_mod, *_ = _load_ambient_modules(fake_pg)

        # 85% white/black borders + 15% vivid cyan motif -> cyan wins
        mixed_pixels = [(250, 250, 250)] * 250 + [(12, 12, 12)] * 250 + [(0, 210, 245)] * 76
        mixed_pal = ambient_mod.extract_ambient_palette_from_pixels(mixed_pixels)
        self.assertNotEqual(mixed_pal, ambient_mod.DEFAULT_AMBIENT_PALETTE)
        self.assertGreater(mixed_pal.accent_color[2], mixed_pal.accent_color[0])

        # Pure grayscale, black, white, transparent, or None fall back cleanly
        for neutral in (
            [(0, 0, 0)] * 64,
            [(255, 255, 255)] * 64,
            [(128, 128, 128)] * 64,
            [(240, 20, 20, 0)] * 64,
            [],
        ):
            self.assertEqual(
                ambient_mod.extract_ambient_palette_from_pixels(neutral),
                ambient_mod.DEFAULT_AMBIENT_PALETTE,
            )

        self.assertEqual(
            ambient_mod.extract_ambient_palette(None),
            ambient_mod.DEFAULT_AMBIENT_PALETTE,
        )

        # Surface-based downscaling path
        surf = _FakeSurface((340, 340), fill_color=(245, 140, 20))
        with patch.dict("sys.modules", {"pygame": fake_pg}):
            surf_pal = ambient_mod.extract_ambient_palette(surf)
        self.assertGreater(surf_pal.accent_color[0], surf_pal.accent_color[2])


class TestAmbientThemeCache(unittest.TestCase):
    """Tests for (cover_path, mtime) caching, invalidation, and LRU eviction."""

    def test_cache_hits_on_same_mtime_invalidates_on_change_and_evicts_lru(self) -> None:
        fake_pg = _build_ambient_fake_pygame()
        ambient_mod, *_ = _load_ambient_modules(fake_pg)

        with tempfile.TemporaryDirectory() as tmpdir:
            cover_a = os.path.join(tmpdir, "cover_a.jpg")
            cover_b = os.path.join(tmpdir, "cover_b.jpg")
            cover_c = os.path.join(tmpdir, "cover_c.jpg")
            for p in (cover_a, cover_b, cover_c):
                with open(p, "wb") as handle:
                    handle.write(b"jpg")

            os.utime(cover_a, (1000.0, 1000.0))
            os.utime(cover_b, (1000.0, 1000.0))
            os.utime(cover_c, (1000.0, 1000.0))

            cache = ambient_mod.AmbientThemeCache(max_entries=2)
            surf_a = _FakeSurface((340, 340), fill_color=(230, 40, 40))
            surf_b = _FakeSurface((340, 340), fill_color=(40, 210, 70))
            surf_c = _FakeSurface((340, 340), fill_color=(40, 90, 235))

            with patch.dict("sys.modules", {"pygame": fake_pg}):
                entry1 = cache.get_or_create(cover_a, surf_a, 800, 480)
                self.assertIsNotNone(entry1.gradient_surface)
                self.assertEqual(entry1.gradient_surface.lines_drawn, 480)

                # Second lookup with unchanged mtime reuses exact same entry without re-extracting
                with patch.object(
                    ambient_mod,
                    "extract_ambient_palette",
                    side_effect=AssertionError("Should hit cache!"),
                ):
                    entry2 = cache.get_or_create(cover_a, surf_a, 800, 480)
                self.assertIs(entry1, entry2)

                # Updating mtime invalidates cache and regenerates palette
                os.utime(cover_a, (2000.0, 2000.0))
                surf_a_updated = _FakeSurface((340, 340), fill_color=(30, 180, 240))
                entry3 = cache.get_or_create(cover_a, surf_a_updated, 800, 480)
                self.assertIsNot(entry1, entry3)
                self.assertNotEqual(entry1.palette, entry3.palette)

                # LRU eviction with max_entries=2
                cache.get_or_create(cover_b, surf_b, 800, 480)
                self.assertEqual(len(cache), 2)
                cache.get_or_create(cover_c, surf_c, 800, 480)
                self.assertEqual(len(cache), 2)
                keys = [k[0] for k in cache._entries.keys()]
                self.assertEqual(keys, [cover_b, cover_c])


class TestAmbientPlayerAndOverlayIntegration(unittest.TestCase):
    """Tests for PlayerScreen crossfade, config toggle, TrackListOverlay, and UIRenderer."""

    def _make_state(self, album: Album, ambient_enabled: bool = True) -> MagicMock:
        cfg = JoniBoxConfig.from_dict({"display": {"ambient_ui_enabled": ambient_enabled}})
        cfg_mgr = MagicMock()
        cfg_mgr.get_config.return_value = cfg

        state = MagicMock(spec=StateMachine)
        state.config_manager = cfg_mgr
        state.current_album = album
        state.current_tag = album.tag_id
        state.tag_present = True
        state.is_playing = True
        state.track_artist = album.interpret
        state.track_title = "Track 1"
        state.track_album = album.titel
        state.time_pos = 30.0
        state.duration = 120.0
        state.volume_val = 40.0
        state.saved_track_index = 0
        state.radio_station_index = 0
        state.radio_state = None
        state.error_message = None
        state.is_radio_active.return_value = album.is_radio
        state.is_bedtime.return_value = False
        state.is_announcement_active.return_value = False
        state.is_day_mascot_active.return_value = True
        state.display_manager = types.SimpleNamespace(is_sleeping=False)
        state.get_screen_mode.return_value = ScreenMode.PLAYING
        return state

    def test_player_screen_crossfade_and_toggle_off_restores_static_theme(self) -> None:
        fake_pg = _build_ambient_fake_pygame()
        ambient_mod, _prog, _overlay, player_mod, _renderer = _load_ambient_modules(fake_pg)

        with tempfile.TemporaryDirectory() as tmpdir:
            cover_red = os.path.join(tmpdir, "red.jpg")
            cover_blue = os.path.join(tmpdir, "blue.jpg")
            for p in (cover_red, cover_blue):
                with open(p, "wb") as handle:
                    handle.write(b"jpg")

            surf_map = {
                cover_red: _FakeSurface((340, 340), fill_color=(240, 35, 35)),
                cover_blue: _FakeSurface((340, 340), fill_color=(35, 95, 245)),
            }
            fake_pg.image.load.side_effect = lambda p: surf_map[p]

            album_red = Album(
                tag_id="T_RED",
                titel="Rot Album",
                interpret="Band A",
                files=["/m/01.mp3", "/m/02.mp3"],
                cover=cover_red,
                path=tmpdir,
            )
            album_blue = Album(
                tag_id="T_BLUE",
                titel="Blau Album",
                interpret="Band B",
                files=["/m/01.mp3", "/m/02.mp3"],
                cover=cover_blue,
                path=tmpdir,
            )

            fonts = {
                "huge": MagicMock(),
                "title": MagicMock(),
                "med": MagicMock(),
                "small": MagicMock(),
            }

            with patch.dict("sys.modules", {"pygame": fake_pg}):
                ps = player_mod.PlayerScreen()
                screen = _FakeSurface((800, 480))
                state_red = self._make_state(album_red, ambient_enabled=True)

                # Initial frame: blits red gradient once
                ps.draw(screen, fonts, state_red, now=100.0)
                red_entry = ps.ambient_cache.get_or_create(cover_red, surf_map[cover_red], 800, 480)
                self.assertEqual(screen.blits[0][0], red_entry.gradient_surface)
                self.assertIsNone(red_entry.gradient_surface.current_alpha)

                # Switch to blue album at now=110.0, then render mid-crossfade at now=110.175
                state_blue = self._make_state(album_blue, ambient_enabled=True)
                ps.draw(screen, fonts, state_blue, now=110.0)
                screen.blits.clear()
                blue_entry = ps.ambient_cache.get_or_create(
                    cover_blue, surf_map[cover_blue], 800, 480
                )
                blue_entry.gradient_surface.alpha_history.clear()

                ps.draw(screen, fonts, state_blue, now=110.175)
                bg_blits = [b for b in screen.blits if b[1] == (0, 0)]
                self.assertEqual(len(bg_blits), 2)
                self.assertIs(bg_blits[0][0], red_entry.gradient_surface)
                self.assertIs(bg_blits[1][0], blue_entry.gradient_surface)
                self.assertAlmostEqual(bg_blits[1][2], 128, delta=2)
                self.assertIsNone(blue_entry.gradient_surface.current_alpha)

                # After 350 ms completes (now=110.40), only blue gradient is blitted
                screen.blits.clear()
                ps.draw(screen, fonts, state_blue, now=110.40)
                bg_blits_done = [b for b in screen.blits if b[1] == (0, 0)]
                self.assertEqual(len(bg_blits_done), 1)
                self.assertIs(bg_blits_done[0][0], blue_entry.gradient_surface)

                # Toggling ambient_ui_enabled=False restores static dark theme (no gradient blits)
                screen.blits.clear()
                state_off = self._make_state(album_blue, ambient_enabled=False)
                ps.draw(screen, fonts, state_off, now=111.0)
                bg_blits_off = [b for b in screen.blits if b[1] == (0, 0)]
                self.assertEqual(bg_blits_off, [])
                self.assertIn(((60, 75, 95), ps.COVER_BOX, 2), screen.rect_calls)

    def test_track_list_overlay_uses_ambient_palette_and_renderer_resets_on_idle(self) -> None:
        fake_pg = _build_ambient_fake_pygame()
        ambient_mod, _prog, overlay_mod, _player, renderer_mod = _load_ambient_modules(fake_pg)

        album = Album(
            tag_id="T_OV",
            titel="Test Album",
            interpret="Artist",
            files=["/m/01 - A.mp3", "/m/02 - B.mp3", "/m/03 - C.mp3"],
            cover=None,
            path="/m",
        )
        state = self._make_state(album, ambient_enabled=True)
        palette = ambient_mod.AmbientPalette(
            bg_top=(32, 18, 22),
            bg_bottom=(18, 10, 12),
            card_tint=(42, 24, 28),
            accent_color=(215, 75, 95),
            cover_glow=(80, 32, 42),
        )
        fonts = {
            "huge": MagicMock(),
            "title": MagicMock(),
            "med": MagicMock(),
            "small": MagicMock(),
        }

        with patch.dict("sys.modules", {"pygame": fake_pg}):
            overlay = overlay_mod.TrackListOverlay()
            overlay.open(state)
            screen = _FakeSurface((800, 480))
            overlay.draw(screen, fonts, state, cover_surface=None, ambient_palette=palette)

            self.assertIn(palette.bg_bottom, screen.fills)
            self.assertTrue(any(col == palette.card_tint for col, _, _ in screen.rect_calls))
            self.assertTrue(any(col == palette.accent_color for col, _, _ in screen.rect_calls))

            # UIRenderer resets ambient transition when leaving PLAYING/GRACE
            renderer = renderer_mod.UIRenderer(state_machine=state, fullscreen=False)
            renderer._screen = screen
            renderer._fonts = fonts
            renderer.player_screen._active_ambient_entry = ambient_mod.AmbientThemeEntry(
                cache_key=("x", 1.0, 800, 480),
                palette=palette,
                gradient_surface=None,
            )
            renderer._render_frame(ScreenMode.IDLE, now=200.0)
            self.assertIsNone(renderer.player_screen._active_ambient_entry)
            self.assertIn(renderer.BACKGROUND_COLOR, screen.fills)


class TestAmbientSettingsIntegration(unittest.TestCase):
    """Tests for DisplayConfig, /api/settings, SettingsView, and Mobile Web-App."""

    def test_config_and_api_settings_roundtrip_plus_webapp_toggle(self) -> None:
        self.assertTrue(DisplayConfig().ambient_ui_enabled)
        self.assertFalse(DisplayConfig.from_dict({"ambient_ui_enabled": "false"}).ambient_ui_enabled)

        with tempfile.TemporaryDirectory() as tmpdir:
            cfg_path = os.path.join(tmpdir, "config.json")
            music_dir = os.path.join(tmpdir, "music")
            os.makedirs(music_dir, exist_ok=True)
            cfg_mgr = ConfigManager(config_path=cfg_path)
            scanner = LibraryScanner(music_dir=music_dir)
            audio = MagicMock(spec=AudioEngine)
            sm = StateMachine(cfg_mgr, scanner, audio)
            app = create_app(cfg_mgr, sm, scanner)

            client = TestClient(app)
            initial = client.get("/api/settings").json()
            self.assertTrue(initial["display"]["ambient_ui_enabled"])

            updated = client.post(
                "/api/settings",
                json={"display": {"ambient_ui_enabled": False}},
            ).json()
            self.assertFalse(updated["display"]["ambient_ui_enabled"])

            reloaded = ConfigManager(config_path=cfg_path).get_config()
            self.assertFalse(reloaded.display.ambient_ui_enabled)

            settings_js_resp = client.get("/web/views/settings.js")
            self.assertEqual(settings_js_resp.status_code, 200)
            self.assertIn("ambientUiCheckbox", settings_js_resp.text)
            self.assertIn("Dynamische Cover-Farben (Ambient UI)", settings_js_resp.text)

    def test_manager_settings_view_loads_and_builds_ambient_ui_flag(self) -> None:
        root = ctk.CTk()
        root.withdraw()

        def _cleanup() -> None:
            try:
                for after_id in root.tk.call("after", "info"):
                    try:
                        root.after_cancel(after_id)
                    except Exception:
                        pass
            except Exception:
                pass
            try:
                root.destroy()
            finally:
                gc.collect()

        self.addCleanup(_cleanup)

        view = SettingsView(root)
        cfg = JoniBoxConfig.from_dict({"display": {"ambient_ui_enabled": False}})
        view.load_from_config(cfg)
        self.assertFalse(view.ambient_ui_enabled_var.get())
        payload = view.build_settings_payload()
        self.assertFalse(payload["display"]["ambient_ui_enabled"])

        view.ambient_ui_enabled_var.set(True)
        payload2 = view.build_settings_payload()
        self.assertTrue(payload2["display"]["ambient_ui_enabled"])


if __name__ == "__main__":
    unittest.main()
