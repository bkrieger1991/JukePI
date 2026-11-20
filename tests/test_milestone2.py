"""Unit tests for JoniBox Milestone 2 advanced playback logic & settings engine."""

from datetime import datetime
import json
import os
import sys
import tempfile
import types
import unittest
from unittest.mock import MagicMock, patch

from jonibox.audio_engine import AudioEngine, PlaybackStatus
from jonibox.config_manager import (
    ConfigManager,
    DisplayConfig,
    UsageLimitsConfig,
    resolve_bedtime_mascot_paths,
    resolve_day_mascot_paths,
    resolve_evening_mascot_paths,
)
from jonibox.display_manager import DisplayManager
from jonibox.library_scanner import LibraryScanner
from jonibox.state_machine import (
    ScreenMode,
    StateMachine,
    is_daytime_mascot_hours,
    is_within_usage_hours,
)


def _make_album(root_dir: str, folder: str, tag_id: str, titel: str, interpret: str) -> None:
    """Create a temporary album folder with album.json and two audio files."""
    album_dir = os.path.join(root_dir, folder)
    os.makedirs(album_dir, exist_ok=True)
    with open(os.path.join(album_dir, "album.json"), "w", encoding="utf-8") as handle:
        json.dump({"tag_id": tag_id, "titel": titel, "interpret": interpret}, handle)
    for track in ("01 - Intro.mp3", "02 - Kapitel.mp3"):
        with open(os.path.join(album_dir, track), "wb") as handle:
            handle.write(b"ID3")


class _FakeRect:
    """Minimal geometric substitute for pygame.Rect in headless unit tests."""

    def __init__(self, x: int, y: int, width: int, height: int) -> None:
        self.x = x
        self.y = y
        self.width = width
        self.height = height

    @property
    def centerx(self) -> int:
        return self.x + self.width // 2

    @property
    def centery(self) -> int:
        return self.y + self.height // 2

    @property
    def center(self) -> tuple[int, int]:
        return (self.centerx, self.centery)

    @property
    def topleft(self) -> tuple[int, int]:
        return (self.x, self.y)

    def collidepoint(self, pos: tuple[int, int], y: int | None = None) -> bool:
        px, py = (pos, y) if y is not None else pos
        return (self.x <= px < self.x + self.width) and (self.y <= py < self.y + self.height)


def _build_fake_pygame() -> MagicMock:
    """Create a lightweight fake pygame module for UI screen and renderer tests."""
    fake_pg = MagicMock()
    fake_pg.Rect = _FakeRect
    fake_pg.MOUSEBUTTONDOWN = 1025
    fake_pg.MOUSEMOTION = 1024
    fake_pg.MOUSEBUTTONUP = 1026
    fake_pg.QUIT = 256
    fake_pg.KEYDOWN = 768
    fake_pg.K_ESCAPE = 27
    fake_pg.FULLSCREEN = 1
    fake_pg.NOFRAME = 2
    fake_pg.Surface = object
    fake_pg.font.Font = object
    fake_pg.event.Event = object
    fake_pg.display.set_mode.return_value = MagicMock()
    fake_pg.image.load.return_value = MagicMock()
    fake_pg.transform.smoothscale.return_value = MagicMock()
    return fake_pg


class TestVirtualVolumeMapping(unittest.TestCase):
    """Tests for virtual 0-100% volume scaling against max_hardware_limit."""

    def test_linear_volume_conversion_helpers(self) -> None:
        self.assertEqual(AudioEngine.virtual_to_real_volume(100, 60), 60.0)
        self.assertEqual(AudioEngine.virtual_to_real_volume(50, 60), 30.0)
        self.assertEqual(AudioEngine.virtual_to_real_volume(35, 60), 21.0)
        self.assertEqual(AudioEngine.virtual_to_real_volume(0, 60), 0.0)
        self.assertEqual(AudioEngine.virtual_to_real_volume(150, 50), 50.0)

        self.assertEqual(AudioEngine.real_to_virtual_volume(60, 60), 100.0)
        self.assertEqual(AudioEngine.real_to_virtual_volume(30, 60), 50.0)
        self.assertEqual(AudioEngine.real_to_virtual_volume(80, 60), 100.0)

    def test_audio_engine_startup_and_volume_commands_apply_hardware_limit(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            sock_path = os.path.join(tmpdir, "mpvsocket")
            mock_proc = MagicMock()
            mock_proc.pid = 777
            mock_proc.poll.return_value = None

            with patch("jonibox.audio_engine.subprocess.Popen", return_value=mock_proc) as popen_mock:
                engine = AudioEngine(
                    socket_path=sock_path,
                    startup_volume=35,
                    max_hardware_limit=60,
                )
                self.assertTrue(engine.start())

            popen_cmd = popen_mock.call_args[0][0]
            self.assertIn("--volume=21", popen_cmd)

            sent: list[list] = []

            def fake_send(cmd: list, timeout: float = 0.2) -> dict:
                sent.append(cmd)
                return {"error": "success"}

            engine.send_command = fake_send  # type: ignore[method-assign]

            real_vol = engine.set_virtual_volume(100)
            self.assertEqual(real_vol, 60.0)
            self.assertEqual(sent[-1], ["set_property", "volume", 60.0])

            # Stepping past 100% stays clamped at 100% virtual and 60% hardware
            real_clamped = engine.add_volume(10)
            self.assertEqual(engine.virtual_volume, 100.0)
            self.assertEqual(real_clamped, 60.0)
            self.assertEqual(sent[-1], ["set_property", "volume", 60.0])

            # Lowering virtual volume scales linearly
            real_down = engine.add_volume(-50)
            self.assertEqual(engine.virtual_volume, 50.0)
            self.assertEqual(real_down, 30.0)
            self.assertEqual(sent[-1], ["set_property", "volume", 30.0])

            # Updating hardware ceiling rescales active volume immediately
            rescaled = engine.set_max_hardware_limit(50)
            self.assertEqual(rescaled, 25.0)
            self.assertEqual(sent[-1], ["set_property", "volume", 25.0])

    def test_state_machine_preserves_virtual_volume_and_syncs_limit_updates(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            _make_album(tmpdir, "Alb1", "TAG1", "Hoerspiel", "Autor")
            cfg = ConfigManager(config_path=os.path.join(tmpdir, "config.json"))
            scanner = LibraryScanner(music_dir=tmpdir)
            engine = AudioEngine(socket_path=os.path.join(tmpdir, "mpv.sock"), startup_volume=35)

            commands: list[list] = []
            engine.send_command = lambda cmd, timeout=0.2: (commands.append(cmd), {"error": "success"})[1]  # type: ignore[method-assign]
            engine.poll_status = lambda fallback_time_pos=0.0: PlaybackStatus(  # type: ignore[method-assign]
                time_pos=10.0,
                duration=120.0,
                volume=21.0,
                media_title="Kapitel 1",
            )

            sm = StateMachine(cfg, scanner, engine)
            sm.on_tag_placed("TAG1", now=1000.0)
            sm.update(now=1001.0)

            # UI must still display virtual 35% even though mpv runs at 21% real volume
            self.assertEqual(sm.volume_val, 35.0)
            self.assertEqual(sm.get_real_volume(), 21.0)

            sm.volume_up(now=1002.0)
            self.assertEqual(sm.volume_val, 40.0)
            self.assertEqual(sm.get_real_volume(), 24.0)
            self.assertEqual(commands[-1], ["set_property", "volume", 24.0])

            # Parent updates hardware ceiling to 50% -> state machine reapplies scaled volume
            cfg.update({"volume": {"max_hardware_limit": 50}})
            sm.update(now=1003.0)
            self.assertEqual(sm.volume_val, 40.0)
            self.assertEqual(sm.get_real_volume(), 20.0)
            self.assertEqual(commands[-1], ["set_property", "volume", 20.0])

            # Direct virtual volume setting with persistence
            applied = sm.set_virtual_volume(100, persist=True)
            self.assertEqual(applied, 50.0)
            self.assertEqual(cfg.get_config().volume.current_virtual_volume, 100)


class TestGracePeriodSeekAndResume(unittest.TestCase):
    """Tests for grace period countdown, seek steps, idle transition, and exact resume."""

    def test_grace_period_expiry_commits_position_and_resumes_exact_second(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            _make_album(tmpdir, "AlbA", "TAG_A", "Album A", "Artist A")
            _make_album(tmpdir, "AlbB", "TAG_B", "Album B", "Artist B")
            cfg = ConfigManager(config_path=os.path.join(tmpdir, "config.json"))
            scanner = LibraryScanner(music_dir=tmpdir)
            audio = MagicMock(spec=AudioEngine)
            audio.get_property.side_effect = lambda prop, default=None: {
                "time-pos": 123.4,
                "playlist-pos": 1,
            }.get(prop, default)

            sm = StateMachine(cfg, scanner, audio)
            sm.on_tag_placed("TAG_A", now=100.0)
            sm.duration = 200.0
            sm.time_pos = 50.0

            # Seek step forward / backward uses configured seek_step_seconds (15s)
            sm.seek_forward(now=101.0)
            self.assertEqual(sm.time_pos, 65.0)
            audio.seek_absolute.assert_called_with(65.0)

            sm.seek_backward(now=102.0)
            self.assertEqual(sm.time_pos, 50.0)
            audio.seek_absolute.assert_called_with(50.0)

            # Remove tag -> enters grace window, locks controls
            audio.reset_mock()
            sm.on_tag_removed("TAG_A", now=200.0)
            self.assertEqual(sm.get_screen_mode(now=205.0), ScreenMode.TAG_REMOVED_GRACE)
            self.assertIsNone(sm.committed_resume_state)

            sm.seek_forward(now=205.0)
            sm.seek_backward(now=205.0)
            audio.seek_absolute.assert_not_called()

            # At 10s elapsed, update commits exact resume state and transitions to IDLE
            sm.update(now=210.0)
            self.assertEqual(sm.get_screen_mode(now=210.0), ScreenMode.IDLE)
            self.assertEqual(sm.committed_resume_state, ("TAG_A", 1, 123.4))

            # Placing same tag resumes without reloading album files
            audio.reset_mock()
            sm.on_tag_placed("TAG_A", now=220.0)
            self.assertEqual(sm.get_screen_mode(now=220.0), ScreenMode.PLAYING)
            self.assertTrue(sm.is_playing)
            audio.load_album_files.assert_not_called()
            audio.play.assert_called_once()

            # Placing different tag resets committed resume state and loads new album
            audio.reset_mock()
            sm.on_tag_placed("TAG_B", now=230.0)
            self.assertIsNone(sm.committed_resume_state)
            self.assertEqual(sm.current_tag, "TAG_B")
            audio.load_album_files.assert_called_once()


class TestUsageLimitsAndBedtime(unittest.TestCase):
    """Tests for weekday/weekend usage hours enforcement and bedtime screen rendering."""

    def test_weekday_weekend_and_overnight_usage_hours(self) -> None:
        limits = UsageLimitsConfig(
            enabled=True,
            morning_start="07:00",
            evening_end="20:00",
            weekend_morning_start="08:00",
            weekend_evening_end="21:00",
        )
        # Wednesday 06:59 -> bedtime; 07:00 -> allowed; 20:00 -> bedtime
        self.assertFalse(is_within_usage_hours(limits, datetime(2026, 11, 18, 6, 59)))
        self.assertTrue(is_within_usage_hours(limits, datetime(2026, 11, 18, 7, 0)))
        self.assertTrue(is_within_usage_hours(limits, datetime(2026, 11, 18, 19, 59)))
        self.assertFalse(is_within_usage_hours(limits, datetime(2026, 11, 18, 20, 0)))

        # Saturday 07:30 -> bedtime (weekend starts 08:00); 20:30 -> allowed (ends 21:00)
        self.assertFalse(is_within_usage_hours(limits, datetime(2026, 11, 21, 7, 30)))
        self.assertTrue(is_within_usage_hours(limits, datetime(2026, 11, 21, 8, 0)))
        self.assertTrue(is_within_usage_hours(limits, datetime(2026, 11, 21, 20, 30)))
        self.assertFalse(is_within_usage_hours(limits, datetime(2026, 11, 21, 21, 0)))

        # Overnight window (22:00 to 06:00)
        overnight = UsageLimitsConfig(enabled=True, morning_start="22:00", evening_end="06:00")
        self.assertTrue(is_within_usage_hours(overnight, datetime(2026, 11, 18, 23, 0)))
        self.assertTrue(is_within_usage_hours(overnight, datetime(2026, 11, 19, 5, 30)))
        self.assertFalse(is_within_usage_hours(overnight, datetime(2026, 11, 19, 12, 0)))

    def test_bedtime_blocks_tag_and_pauses_active_playback(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            _make_album(tmpdir, "AlbA", "TAG_A", "Schlafgut", "Autor")
            cfg = ConfigManager(config_path=os.path.join(tmpdir, "config.json"))
            cfg.update(
                {
                    "usage_limits": {
                        "enabled": True,
                        "morning_start": "07:00",
                        "evening_end": "20:00",
                    }
                }
            )
            scanner = LibraryScanner(music_dir=tmpdir)
            audio = MagicMock(spec=AudioEngine)
            audio.get_property.side_effect = lambda prop, default=None: {
                "time-pos": 88.0,
                "playlist-pos": 1,
            }.get(prop, default)

            sm = StateMachine(cfg, scanner, audio)

            # 20:30 on Wednesday -> bedtime blocks tag start
            bedtime_ts = datetime(2026, 11, 18, 20, 30).timestamp()
            sm.on_tag_placed("TAG_A", now=bedtime_ts)
            self.assertFalse(sm.is_playing)
            self.assertEqual(sm.get_screen_mode(now=bedtime_ts), ScreenMode.BEDTIME)
            audio.load_album_files.assert_not_called()

            # Controls remain locked during bedtime
            sm.toggle_play_pause(now=bedtime_ts)
            audio.play.assert_not_called()

            # 19:59 on Wednesday -> allowed hours, playback starts normally
            daytime_ts = datetime(2026, 11, 18, 19, 59).timestamp()
            sm.on_tag_placed("TAG_A", now=daytime_ts)
            self.assertTrue(sm.is_playing)
            self.assertEqual(sm.get_screen_mode(now=daytime_ts), ScreenMode.PLAYING)
            audio.load_album_files.assert_called_once()

            # Clock crosses 20:00 -> update pauses playback, saves position, shows BEDTIME
            cutoff_ts = datetime(2026, 11, 18, 20, 0).timestamp()
            sm.update(now=cutoff_ts)
            self.assertFalse(sm.is_playing)
            self.assertAlmostEqual(sm.saved_time_pos, 88.0)
            self.assertEqual(sm.saved_track_index, 1)
            audio.pause.assert_called_once()
            self.assertEqual(sm.get_screen_mode(now=cutoff_ts), ScreenMode.BEDTIME)

            # Controls locked while bedtime is active even though tag stays present
            audio.reset_mock()
            sm.toggle_play_pause(now=cutoff_ts)
            sm.volume_up(now=cutoff_ts)
            audio.play.assert_not_called()
            audio.add_volume.assert_not_called()

    def test_bedtime_screen_rendering_and_asset_paths(self) -> None:
        paths = resolve_bedtime_mascot_paths()
        self.assertTrue(any(p.endswith("bedtime_mascot.jpg") for p in paths))

        fake_pg = _build_fake_pygame()
        with patch.dict(sys.modules, {"pygame": fake_pg}):
            from jonibox.ui.screens.idle_screen import IdleScreen

            fonts = {
                "huge": MagicMock(),
                "title": MagicMock(),
                "med": MagicMock(),
                "small": MagicMock(),
            }
            screen_mock = MagicMock()

            # Fallback moon & stars illustration when no file exists
            idle_fallback = IdleScreen(bedtime_mascot_paths=["/nonexistent/bedtime.jpg"])
            idle_fallback.draw_bedtime(screen_mock, fonts)
            self.assertGreaterEqual(fake_pg.draw.circle.call_count, 4)

            with tempfile.TemporaryDirectory() as tmpdir:
                wide_img = os.path.join(tmpdir, "bedtime_wide.jpg")
                with open(wide_img, "wb") as handle:
                    handle.write(b"JPG")

                wide_surf = MagicMock()
                wide_surf.get_size.return_value = (800, 480)
                fake_pg.image.load.return_value = wide_surf

                idle_wide = IdleScreen(bedtime_mascot_paths=[wide_img])
                screen_mock.reset_mock()
                idle_wide.draw(screen_mock, fonts, bedtime=True)
                self.assertTrue(idle_wide._bedtime_is_widescreen)
                self.assertEqual(screen_mock.blit.call_args_list[0][0][1], (0, 0))


class TestDisplayPowerManagement(unittest.TestCase):
    """Tests for inactivity sleep, playback protection, and wake-on-touch/RFID."""

    def test_display_manager_sleep_and_wake_transitions(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            cfg = ConfigManager(config_path=os.path.join(tmpdir, "config.json"))
            cfg.update({"display": {"idle_timeout_seconds": 300, "sleep_mode_enabled": True}})
            power_events: list[bool] = []
            dm = DisplayManager(
                cfg,
                now=1000.0,
                power_controller=lambda state: (power_events.append(state), True)[1],
            )

            # Before timeout: stays awake
            self.assertFalse(dm.update(is_active_playback=False, now=1299.0))
            self.assertEqual(power_events, [])

            # Active playback prevents sleep even past timeout
            self.assertFalse(dm.update(is_active_playback=True, now=1500.0))
            self.assertEqual(dm.last_activity_time, 1500.0)
            self.assertEqual(power_events, [])

            # Idle for 300s enters sleep
            self.assertTrue(dm.update(is_active_playback=False, now=1800.0))
            self.assertTrue(dm.is_sleeping)
            self.assertEqual(power_events, [False])

            # Activity wakes screen and returns True only on the waking transition
            self.assertTrue(dm.notify_activity(now=1810.0))
            self.assertFalse(dm.is_sleeping)
            self.assertEqual(power_events, [False, True])
            self.assertFalse(dm.notify_activity(now=1811.0))

            # Disabling sleep mode prevents sleeping and wakes a sleeping display
            dm.sleep(now=1820.0)
            self.assertTrue(dm.is_sleeping)
            cfg.update({"display": {"sleep_mode_enabled": False}})
            self.assertFalse(dm.update(is_active_playback=False, now=2500.0))
            self.assertFalse(dm.is_sleeping)

    def test_posix_backlight_command_selection_and_wayland_env(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            wayland_sock = os.path.join(tmpdir, "wayland-0")
            with open(wayland_sock, "w", encoding="utf-8") as handle:
                handle.write("")

            cfg = ConfigManager(config_path=os.path.join(tmpdir, "config.json"))
            dm = DisplayManager(cfg, now=100.0)

            with patch.dict(
                os.environ,
                {"XDG_RUNTIME_DIR": tmpdir, "WAYLAND_DISPLAY": ""},
                clear=False,
            ):
                env = dm._build_display_env()
                self.assertEqual(env.get("WAYLAND_DISPLAY"), "wayland-0")
                self.assertEqual(env.get("DISPLAY"), ":0")

                with (
                    patch("jonibox.display_manager.os.name", "posix"),
                    patch(
                        "jonibox.display_manager.shutil.which",
                        side_effect=lambda cmd: "/usr/bin/wlopm" if cmd == "wlopm" else None,
                    ),
                    patch("jonibox.display_manager.subprocess.run") as run_mock,
                    patch.object(dm, "_open_touch_wake_fd"),
                    patch.object(dm, "_close_touch_wake_fd"),
                ):
                    run_mock.return_value = MagicMock(returncode=0, stdout="")
                    self.assertTrue(dm.sleep(now=200.0))
                    self.assertEqual(run_mock.call_args[0][0], ["wlopm", "--off", "*"])
                    self.assertEqual(
                        run_mock.call_args[1]["env"]["WAYLAND_DISPLAY"],
                        "wayland-0",
                    )

                    self.assertTrue(dm.wake(now=205.0))
                    self.assertEqual(run_mock.call_args[0][0], ["wlopm", "--on", "*"])

                # vcgencmd returning display_power=1 on Bookworm KMS must not count as off
                with (
                    patch("jonibox.display_manager.os.name", "posix"),
                    patch(
                        "jonibox.display_manager.shutil.which",
                        side_effect=lambda cmd: "/usr/bin/vcgencmd" if cmd == "vcgencmd" else None,
                    ),
                    patch("jonibox.display_manager.subprocess.run") as run_mock,
                ):
                    run_mock.return_value = MagicMock(returncode=0, stdout="display_power=1\n")
                    self.assertFalse(dm._apply_backlight_power(False))

                    run_mock.return_value = MagicMock(returncode=0, stdout="display_power=0\n")
                    self.assertTrue(dm._apply_backlight_power(False))

    def test_touch_wake_fd_wakes_sleeping_display(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            cfg = ConfigManager(config_path=os.path.join(tmpdir, "config.json"))
            dm = DisplayManager(cfg, now=100.0)
            dm.is_sleeping = True
            dm._touch_wake_fd = 99

            with (
                patch("jonibox.display_manager.os.read", side_effect=[b"\x08\x00\x00", BlockingIOError()]),
                patch("jonibox.display_manager.os.close") as close_mock,
                patch.object(dm, "_apply_backlight_power", return_value=True) as power_mock,
            ):
                self.assertFalse(dm.update(is_active_playback=False, now=150.0))

            self.assertFalse(dm.is_sleeping)
            self.assertIsNone(dm._touch_wake_fd)
            close_mock.assert_called_once_with(99)
            power_mock.assert_called_once_with(True)

    def test_rfid_and_touch_wake_with_first_tap_consumption(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            _make_album(tmpdir, "Alb1", "TAG_1", "Album Eins", "Artist")
            cfg = ConfigManager(config_path=os.path.join(tmpdir, "config.json"))
            cfg.update({"display": {"idle_timeout_seconds": 60, "sleep_mode_enabled": True}})
            scanner = LibraryScanner(music_dir=tmpdir)
            audio = MagicMock(spec=AudioEngine)
            power_events: list[bool] = []
            dm = DisplayManager(
                cfg,
                now=100.0,
                power_controller=lambda state: (power_events.append(state), True)[1],
            )
            sm = StateMachine(cfg, scanner, audio, display_manager=dm)

            # Idle for 60s -> screen sleeps
            sm.update(now=160.0)
            self.assertTrue(dm.is_sleeping)

            # Placing an NFC tag wakes the display immediately
            sm.on_tag_placed("TAG_1", now=170.0)
            self.assertFalse(dm.is_sleeping)
            self.assertTrue(sm.is_playing)

            # Now test UIRenderer consuming the first wake-up tap when asleep
            fake_pg = _build_fake_pygame()
            with patch.dict(sys.modules, {"pygame": fake_pg}):
                from jonibox.ui.renderer import UIRenderer

                renderer = UIRenderer(sm, fullscreen=False)
                renderer.initialize()

                # Put display to sleep while paused on player screen
                sm.toggle_play_pause()
                audio.reset_mock()
                dm.sleep()
                self.assertTrue(dm.is_sleeping)

                # While sleeping, frame render fills black and does not draw widgets
                renderer._render_frame(ScreenMode.PLAYING, 200.0)
                renderer._screen.fill.assert_called_with((0, 0, 0))

                # First tap on play button wakes screen ONLY (does NOT resume playback)
                play_center = renderer.player_screen.transport_buttons.btn_play.center
                fake_pg.event.get.return_value = [
                    types.SimpleNamespace(type=fake_pg.MOUSEBUTTONDOWN, pos=play_center)
                ]
                renderer._process_events(ScreenMode.PLAYING)
                self.assertFalse(dm.is_sleeping)
                audio.play.assert_not_called()

                # Second tap while awake triggers play normally
                fake_pg.event.get.return_value = [
                    types.SimpleNamespace(type=fake_pg.MOUSEBUTTONDOWN, pos=play_center)
                ]
                renderer._process_events(ScreenMode.PLAYING)
                audio.play.assert_called_once()

                # Bedtime mode dispatches to bedtime renderer
                renderer._render_frame(ScreenMode.BEDTIME, 205.0)


class TestDayAndEveningIdleMascot(unittest.TestCase):
    """Tests for configurable day/evening idle mascot switching and assets."""

    def test_config_loads_and_validates_day_mascot_schedule(self) -> None:
        repo_root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
        cfg = ConfigManager(config_path=os.path.join(repo_root, "config.json")).get_config()
        self.assertEqual(cfg.display.day_mascot_start, "08:00")
        self.assertEqual(cfg.display.day_mascot_end, "17:00")

        parsed = DisplayConfig.from_dict(
            {"day_mascot_start": "09:30", "day_mascot_end": "invalid"}
        )
        self.assertEqual(parsed.day_mascot_start, "09:30")
        self.assertEqual(parsed.day_mascot_end, "17:00")

        day_paths = resolve_day_mascot_paths()
        evening_paths = resolve_evening_mascot_paths()
        self.assertTrue(any(p.endswith("idle_mascot_day.jpg") for p in day_paths))
        self.assertTrue(any(p.endswith("idle_mascot_evening.jpg") for p in evening_paths))

    def test_daytime_mascot_window_and_state_machine_check(self) -> None:
        display_cfg = DisplayConfig(day_mascot_start="08:00", day_mascot_end="17:00")
        self.assertFalse(is_daytime_mascot_hours(display_cfg, datetime(2026, 11, 19, 7, 59)))
        self.assertTrue(is_daytime_mascot_hours(display_cfg, datetime(2026, 11, 19, 8, 0)))
        self.assertTrue(is_daytime_mascot_hours(display_cfg, datetime(2026, 11, 19, 16, 59)))
        self.assertFalse(is_daytime_mascot_hours(display_cfg, datetime(2026, 11, 19, 17, 0)))

        with tempfile.TemporaryDirectory() as tmpdir:
            cfg = ConfigManager(config_path=os.path.join(tmpdir, "config.json"))
            cfg.update({"display": {"day_mascot_start": "09:00", "day_mascot_end": "18:30"}})
            scanner = LibraryScanner(music_dir=tmpdir)
            audio = MagicMock(spec=AudioEngine)
            sm = StateMachine(cfg, scanner, audio)

            self.assertFalse(
                sm.is_day_mascot_active(now=datetime(2026, 11, 19, 8, 45).timestamp())
            )
            self.assertTrue(
                sm.is_day_mascot_active(now=datetime(2026, 11, 19, 14, 15).timestamp())
            )
            self.assertFalse(
                sm.is_day_mascot_active(now=datetime(2026, 11, 19, 18, 30).timestamp())
            )

    def test_idle_screen_and_renderer_select_day_and_evening_mascots(self) -> None:
        fake_pg = _build_fake_pygame()
        with patch.dict(sys.modules, {"pygame": fake_pg}):
            from jonibox.ui.renderer import UIRenderer

            with tempfile.TemporaryDirectory() as tmpdir:
                day_img = os.path.join(tmpdir, "idle_mascot_day.jpg")
                evening_img = os.path.join(tmpdir, "idle_mascot_evening.jpg")
                for path in (day_img, evening_img):
                    with open(path, "wb") as handle:
                        handle.write(b"JPG")

                day_surf = MagicMock(name="day_surf")
                day_surf.get_size.return_value = (800, 480)
                evening_surf = MagicMock(name="evening_surf")
                evening_surf.get_size.return_value = (800, 480)

                def load_by_name(path: str) -> MagicMock:
                    return day_surf if path == day_img else evening_surf

                fake_pg.image.load.side_effect = load_by_name

                cfg = ConfigManager(config_path=os.path.join(tmpdir, "config.json"))
                scanner = LibraryScanner(music_dir=tmpdir)
                audio = MagicMock(spec=AudioEngine)
                sm = StateMachine(cfg, scanner, audio)

                renderer = UIRenderer(
                    sm,
                    day_mascot_paths=[day_img],
                    evening_mascot_paths=[evening_img],
                    fullscreen=False,
                )
                renderer.initialize()
                renderer._screen.reset_mock()

                day_ts = datetime(2026, 11, 19, 12, 0).timestamp()
                renderer._render_frame(ScreenMode.IDLE, day_ts)
                self.assertIs(renderer._screen.blit.call_args_list[0][0][0], day_surf)

                renderer._screen.reset_mock()
                evening_ts = datetime(2026, 11, 19, 19, 30).timestamp()
                renderer._render_frame(ScreenMode.IDLE, evening_ts)
                self.assertIs(renderer._screen.blit.call_args_list[0][0][0], evening_surf)


if __name__ == "__main__":
    unittest.main()
