"""Comprehensive unit tests for Milestone 9: Parent Smartphone Announcements."""

from datetime import datetime
import gc
import json
import os
import sys
import tempfile
import types
import unittest
from unittest.mock import MagicMock, patch
import wave

import customtkinter as ctk
from fastapi.testclient import TestClient

from jonibox.announcement_manager import (
    DEFAULT_ANNOUNCEMENT_PRESETS,
    DEFAULT_VOICE_CAPTION,
    DEFAULT_VOICE_ICON,
    MAX_ANNOUNCEMENT_TEXT_LENGTH,
    MAX_AUDIO_UPLOAD_BYTES,
    AnnouncementManager,
)
from jonibox.api.server import create_app
from jonibox.audio_engine import AudioEngine, PlaybackStatus
from jonibox.config_manager import AnnouncementConfig, ConfigManager, JoniBoxConfig
from jonibox.display_manager import DisplayManager
from jonibox.library_scanner import LibraryScanner
from jonibox.state_machine import ScreenMode, StateMachine
from jonibox_manager.models import DeviceStatus, LibraryStatisticsOverview
from jonibox_manager.transport import LocalNetworkTransport, TransportError
from jonibox_manager.ui.app import JoniBoxManagerApp
from jonibox_manager.ui.views.settings_view import SettingsView
from jonibox_manager.ui.views.statistics_view import StatisticsDashboardView
from jonibox_manager.ui.views.status_dashboard import StatusDashboardView
from jonibox_manager.ui.widgets.smartphone_announce_dialog import (
    encode_qr_matrix,
    render_qr_pil_image,
)
from tests.test_milestone2 import _FakeRect, _build_fake_pygame


def _destroy_ctk_safely(window: ctk.CTk) -> None:
    """Cancel pending after-callbacks and tear down CustomTkinter cleanly."""
    try:
        for after_id in window.tk.call("after", "info"):
            try:
                window.after_cancel(after_id)
            except Exception:
                pass
    except Exception:
        pass
    try:
        window.destroy()
    finally:
        gc.collect()


def _create_album(
    root_dir: str,
    folder: str,
    tag_id: str,
    titel: str,
    audiobook: bool = False,
) -> None:
    album_dir = os.path.join(root_dir, folder)
    os.makedirs(album_dir, exist_ok=True)
    with open(os.path.join(album_dir, "album.json"), "w", encoding="utf-8") as handle:
        json.dump(
            {
                "tag_id": tag_id,
                "titel": titel,
                "interpret": "Interpret",
                "audiobook": audiobook,
            },
            handle,
        )
    for track in ("01 - Track.mp3", "02 - Track.mp3"):
        with open(os.path.join(album_dir, track), "wb") as handle:
            handle.write(b"ID3")


def _create_radio(root_dir: str, folder: str, tag_id: str, titel: str) -> None:
    radio_dir = os.path.join(root_dir, folder)
    os.makedirs(radio_dir, exist_ok=True)
    with open(os.path.join(radio_dir, "album.json"), "w", encoding="utf-8") as handle:
        json.dump(
            {
                "tag_id": tag_id,
                "type": "radio",
                "titel": titel,
                "interpret": "Kinderradio",
                "stream_url": "https://stream.example.org/kids.mp3",
            },
            handle,
        )


class TestAnnouncementConfigAndManager(unittest.TestCase):
    """Tests for AnnouncementConfig validation, WAV chime, TTS synthesis, and audio staging."""

    def test_config_validation_clamping_and_persistence(self) -> None:
        cfg = AnnouncementConfig.from_dict(
            {
                "enabled": "false",
                "min_volume": 140,
                "chime_enabled": False,
                "display_hold_seconds": 0,
            }
        )
        self.assertFalse(cfg.enabled)
        self.assertEqual(cfg.min_volume, 100)
        self.assertFalse(cfg.chime_enabled)
        self.assertEqual(cfg.display_hold_seconds, 1)

        with tempfile.TemporaryDirectory() as tmpdir:
            cfg_path = os.path.join(tmpdir, "config.json")
            cm = ConfigManager(config_path=cfg_path)
            updated = cm.update(
                {
                    "announcement": {
                        "enabled": True,
                        "min_volume": 75,
                        "chime_enabled": False,
                        "display_hold_seconds": 9,
                    }
                }
            )
            self.assertEqual(updated.announcement.min_volume, 75)
            self.assertFalse(updated.announcement.chime_enabled)
            self.assertEqual(updated.announcement.display_hold_seconds, 9)

            reloaded = ConfigManager(config_path=cfg_path).get_config()
            self.assertEqual(reloaded.announcement.min_volume, 75)
            self.assertFalse(reloaded.announcement.chime_enabled)
            self.assertEqual(reloaded.announcement.display_hold_seconds, 9)

    def test_chime_generation_and_tts_synthesis_with_fallback(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            manager = AnnouncementManager(temp_dir=tmpdir)
            chime_path = manager.ensure_chime_file()
            self.assertTrue(os.path.isfile(chime_path))
            with wave.open(chime_path, "rb") as wf:
                self.assertEqual(wf.getnchannels(), 1)
                self.assertEqual(wf.getsampwidth(), 2)
                self.assertEqual(wf.getframerate(), 22050)
                self.assertGreater(wf.getnframes(), 5000)

            # Fallback when no TTS binary is installed: chime-only + visual text.
            with patch("jonibox.announcement_manager.shutil.which", return_value=None):
                prepared = manager.prepare_tts_announcement(
                    preset_id="essen",
                    chime_enabled=True,
                )
            self.assertEqual(prepared.text, "Essen ist fertig!")
            self.assertEqual(prepared.icon, "🍽️")
            self.assertEqual(prepared.audio_files, [chime_path])
            self.assertIsNone(prepared.tts_backend)
            self.assertEqual(prepared.cleanup_paths, [])

            # Offline espeak-ng synthesis path.
            def fake_run(cmd: list[str], **_kwargs: object) -> types.SimpleNamespace:
                out_idx = cmd.index("-w") + 1
                with open(cmd[out_idx], "wb") as handle:
                    handle.write(b"RIFF" + b"\x00" * 64)
                return types.SimpleNamespace(returncode=0, stderr="")

            with patch(
                "jonibox.announcement_manager.shutil.which",
                side_effect=lambda name: "/usr/bin/espeak-ng" if name == "espeak-ng" else None,
            ), patch("jonibox.announcement_manager.subprocess.run", side_effect=fake_run):
                long_text = "A" * (MAX_ANNOUNCEMENT_TEXT_LENGTH + 25)
                tts_prepared = manager.prepare_tts_announcement(
                    text=long_text,
                    icon="👋",
                    chime_enabled=True,
                )
            self.assertEqual(len(tts_prepared.text), MAX_ANNOUNCEMENT_TEXT_LENGTH)
            self.assertEqual(tts_prepared.tts_backend, "espeak-ng")
            self.assertEqual(len(tts_prepared.audio_files), 2)
            self.assertEqual(len(tts_prepared.cleanup_paths), 1)
            self.assertTrue(os.path.isfile(tts_prepared.cleanup_paths[0]))

            # cleanup_files removes temporary TTS WAV while preserving cached chime.wav.
            manager.cleanup_files([chime_path] + tts_prepared.cleanup_paths)
            self.assertTrue(os.path.isfile(chime_path))
            self.assertFalse(os.path.exists(tts_prepared.cleanup_paths[0]))

    def test_voice_clip_validation_and_staging(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            manager = AnnouncementManager(temp_dir=tmpdir)
            prepared = manager.prepare_audio_announcement(
                filename="sprache.m4a",
                audio_bytes=b"\x00\x01\x02\x03audio",
                text="",
                icon="",
                chime_enabled=True,
            )
            self.assertEqual(prepared.text, DEFAULT_VOICE_CAPTION)
            self.assertEqual(prepared.icon, DEFAULT_VOICE_ICON)
            self.assertEqual(len(prepared.audio_files), 2)
            self.assertTrue(os.path.isfile(prepared.cleanup_paths[0]))

            with self.assertRaises(ValueError):
                manager.prepare_audio_announcement("bad.exe", b"123")
            with self.assertRaises(ValueError):
                manager.prepare_audio_announcement("empty.wav", b"")
            with self.assertRaises(ValueError):
                manager.prepare_audio_announcement(
                    "huge.wav",
                    b"x" * (MAX_AUDIO_UPLOAD_BYTES + 1),
                )


class TestStateMachineAnnouncements(unittest.TestCase):
    """Tests for playback interruption, volume boost, bedtime bypass, and auto-resume."""

    def _build_state_machine(
        self,
        tmpdir: str,
        config_overrides: dict | None = None,
    ) -> tuple[StateMachine, MagicMock, ConfigManager]:
        _create_album(tmpdir, "Album1", "TAG_ALBUM", "Kinderhits", audiobook=False)
        _create_album(tmpdir, "Book1", "TAG_BOOK", "Geheimnis", audiobook=True)
        _create_radio(tmpdir, "Radio1", "TAG_RADIO", "Kinderradio")

        cfg_path = os.path.join(tmpdir, "config.json")
        cm = ConfigManager(config_path=cfg_path)
        if config_overrides:
            cm.update(config_overrides)

        scanner = LibraryScanner(music_dir=tmpdir)
        scanner.scan()

        engine = MagicMock(spec=AudioEngine)
        engine.max_hardware_limit = cm.get_config().volume.max_hardware_limit
        engine.virtual_volume = float(cm.get_config().volume.startup_volume)
        engine.get_property.side_effect = lambda prop, default=None: {
            "time-pos": 42.5,
            "playlist-pos": 1,
            "path": os.path.join(tmpdir, "Album1", "02 - Track.mp3"),
        }.get(prop, default)
        engine.poll_status.return_value = PlaybackStatus(
            time_pos=42.5,
            duration=180.0,
            playlist_pos=1,
            media_title="Track 2",
        )
        engine.load_stream.return_value = True

        dm = DisplayManager(config_manager=cm)
        sm = StateMachine(
            config_manager=cm,
            library_scanner=scanner,
            audio_engine=engine,
            display_manager=dm,
        )
        return (sm, engine, cm)

    def test_album_interruption_volume_boost_hold_and_exact_resume(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            sm, engine, _ = self._build_state_machine(
                tmpdir,
                {
                    "volume": {"max_hardware_limit": 60, "startup_volume": 25},
                    "announcement": {"min_volume": 70, "display_hold_seconds": 5},
                },
            )
            sm.on_tag_placed("TAG_ALBUM", now=100.0)
            sm.display_manager.is_sleeping = True

            tts_file = os.path.join(tmpdir, "tts.wav")
            with open(tts_file, "wb") as handle:
                handle.write(b"RIFF")

            status = sm.trigger_announcement(
                text="Essen ist fertig!",
                icon="🍽️",
                audio_files=[tts_file],
                resume_playback=True,
                cleanup_paths=[tts_file],
                now=110.0,
            )
            self.assertTrue(status["active"])
            self.assertEqual(status["phase"], "playing")
            self.assertFalse(sm.display_manager.is_sleeping)
            self.assertFalse(sm.is_playing)
            engine.set_virtual_volume.assert_any_call(70.0, 60)
            engine.load_album_files.assert_called_with([tts_file], start_index=0, start_time_pos=0.0)

            # Still playing while eof_reached is False.
            engine.poll_status.return_value = PlaybackStatus(eof_reached=False, idle_active=False)
            sm.update(now=111.0)
            self.assertTrue(sm.is_announcement_active())
            self.assertEqual(sm.get_announcement_status()["phase"], "playing")

            # Audio ends -> transitions to holding phase.
            engine.poll_status.return_value = PlaybackStatus(eof_reached=True, idle_active=True)
            sm.update(now=112.0)
            self.assertTrue(sm.is_announcement_active())
            self.assertEqual(sm.get_announcement_status()["phase"], "holding")

            # Before 5s hold expires, banner remains visible.
            sm.update(now=116.5)
            self.assertTrue(sm.is_announcement_active())

            # Hold expires -> restores 25% volume, cleans temp file, resumes track 1 @ 42.5s.
            sm.update(now=117.1)
            self.assertFalse(sm.is_announcement_active())
            self.assertFalse(os.path.exists(tts_file))
            self.assertTrue(sm.is_playing)
            self.assertEqual(sm.volume_val, 25.0)
            engine.set_virtual_volume.assert_any_call(25.0, 60)
            last_load = engine.load_album_files.call_args_list[-1]
            self.assertEqual(last_load.kwargs["start_index"], 1)
            self.assertAlmostEqual(last_load.kwargs["start_time_pos"], 42.5)

    def test_radio_interruption_reconnects_station_on_dismiss(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            sm, engine, _ = self._build_state_machine(tmpdir)
            sm.on_tag_placed("TAG_RADIO", now=10.0)
            self.assertTrue(sm.is_playing)
            engine.load_stream.reset_mock()

            sm.trigger_announcement(
                text="Kurz kommen!",
                icon="👋",
                audio_files=[],
                resume_playback=True,
                now=20.0,
            )
            self.assertEqual(sm.get_announcement_status()["phase"], "holding")
            self.assertTrue(sm.dismiss_announcement(now=21.0))
            self.assertFalse(sm.is_announcement_active())
            self.assertTrue(sm.is_playing)
            engine.load_stream.assert_called_once()

    def test_bedtime_bypass_and_no_resume_during_bedtime(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            sm, engine, _ = self._build_state_machine(
                tmpdir,
                {
                    "usage_limits": {
                        "enabled": True,
                        "morning_start": "08:00",
                        "evening_end": "19:00",
                        "weekend_morning_start": "08:00",
                        "weekend_evening_end": "19:00",
                    },
                    "announcement": {"display_hold_seconds": 3},
                },
            )
            bedtime_ts = datetime(2026, 11, 25, 22, 0, 0).timestamp()
            sm.on_tag_placed("TAG_ALBUM", now=bedtime_ts)
            self.assertEqual(sm.get_screen_mode(bedtime_ts), ScreenMode.BEDTIME)
            self.assertFalse(sm.is_playing)

            sm.trigger_announcement(
                text="Gute Nacht!",
                icon="🛏️",
                audio_files=["/tmp/chime.wav"],
                resume_playback=True,
                now=bedtime_ts + 1.0,
            )
            self.assertTrue(sm.is_announcement_active())

            engine.poll_status.return_value = PlaybackStatus(eof_reached=True)
            sm.update(now=bedtime_ts + 2.0)
            sm.update(now=bedtime_ts + 6.0)
            self.assertFalse(sm.is_announcement_active())
            self.assertFalse(sm.is_playing)
            self.assertEqual(sm.get_screen_mode(bedtime_ts + 6.0), ScreenMode.BEDTIME)

    def test_back_to_back_disabled_and_tag_removal_edge_cases(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            sm, engine, cm = self._build_state_machine(tmpdir)
            sm.on_tag_placed("TAG_ALBUM", now=10.0)
            first_tmp = os.path.join(tmpdir, "first.wav")
            with open(first_tmp, "wb") as handle:
                handle.write(b"RIFF")

            sm.trigger_announcement(
                text="Erste Nachricht",
                audio_files=[first_tmp],
                cleanup_paths=[first_tmp],
                now=15.0,
            )
            # Tag removed during announcement must not pause announcement or resume afterward.
            sm.on_tag_removed("TAG_ALBUM", now=16.0)
            self.assertTrue(sm.is_announcement_active())

            sm.trigger_announcement(
                text="Zweite Nachricht",
                audio_files=[],
                now=17.0,
            )
            self.assertFalse(os.path.exists(first_tmp))
            self.assertEqual(sm.get_announcement_status()["text"], "Zweite Nachricht")

            engine.load_album_files.reset_mock()
            sm.dismiss_announcement(now=18.0)
            self.assertFalse(sm.is_playing)
            engine.load_album_files.assert_not_called()

            cm.update({"announcement": {"enabled": False}})
            with self.assertRaises(PermissionError):
                sm.trigger_announcement(text="Gesperrt", now=20.0)


class TestAnnouncementOverlayAndRenderer(unittest.TestCase):
    """Tests for AnnouncementOverlay and UIRenderer top-level modal dispatch."""

    def test_overlay_draws_over_any_screen_and_dismisses_on_tap(self) -> None:
        fake_pg = _build_fake_pygame()
        with patch.dict(sys.modules, {"pygame": fake_pg}):
            for mod_name in (
                "jonibox.ui.widgets.announcement_overlay",
                "jonibox.ui.renderer",
            ):
                if mod_name in sys.modules:
                    del sys.modules[mod_name]

            import importlib
            renderer_mod = importlib.import_module("jonibox.ui.renderer")
            overlay_mod = importlib.import_module("jonibox.ui.widgets.announcement_overlay")

            with tempfile.TemporaryDirectory() as tmpdir:
                _create_album(tmpdir, "Alb", "TAG1", "Album")
                cm = ConfigManager(config_path=os.path.join(tmpdir, "config.json"))
                scanner = LibraryScanner(tmpdir)
                scanner.scan()
                engine = MagicMock(spec=AudioEngine)
                engine.max_hardware_limit = 60
                engine.virtual_volume = 35.0
                sm = StateMachine(cm, scanner, engine)
                sm.trigger_announcement(
                    text="Essen ist fertig! Bitte Hände waschen.",
                    icon="🍽️",
                    audio_files=["/tmp/chime.wav"],
                    now=50.0,
                )

                renderer = renderer_mod.UIRenderer(sm, fullscreen=False)
                renderer._screen = MagicMock()
                mock_font = MagicMock()
                mock_font.size.return_value = (120, 24)
                mock_font.render.return_value = MagicMock()
                renderer._fonts = {
                    "huge": mock_font,
                    "title": mock_font,
                    "med": mock_font,
                    "small": mock_font,
                }

                renderer._render_frame(ScreenMode.IDLE, now=50.0)
                rendered_texts = [
                    call.args[0]
                    for call in mock_font.render.call_args_list
                    if call.args
                ]
                self.assertIn("📢 Durchsage von Mama & Papa", rendered_texts)
                self.assertIn("✓ Verstanden", rendered_texts)
                self.assertIn("🔊 Durchsage läuft …", rendered_texts)

                # Tap outside dismiss button keeps announcement active and consumes event.
                outside_event = types.SimpleNamespace(type=fake_pg.MOUSEBUTTONDOWN, pos=(50, 50))
                fake_pg.event.get.return_value = [outside_event]
                renderer._process_events(ScreenMode.IDLE)
                self.assertTrue(sm.is_announcement_active())

                # Tap on Verstanden dismisses announcement.
                dismiss_btn = overlay_mod.AnnouncementOverlay.DISMISS_BUTTON_RECT
                dismiss_event = types.SimpleNamespace(
                    type=fake_pg.MOUSEBUTTONDOWN,
                    pos=dismiss_btn.center,
                )
                fake_pg.event.get.return_value = [dismiss_event]
                renderer._process_events(ScreenMode.IDLE)
                self.assertFalse(sm.is_announcement_active())


class TestAnnouncementAPIAndWebApp(unittest.TestCase):
    """Tests for /announce HTML web-app and /api/announce/* FastAPI endpoints."""

    def _build_client(
        self,
        tmpdir: str,
        api_token: str = "",
    ) -> tuple[TestClient, StateMachine, ConfigManager]:
        _create_album(tmpdir, "Alb", "TAG1", "Album")
        cm = ConfigManager(config_path=os.path.join(tmpdir, "config.json"))
        if api_token:
            cm.update({"network": {"api_token": api_token}})
        scanner = LibraryScanner(tmpdir)
        scanner.scan()
        engine = MagicMock(spec=AudioEngine)
        engine.max_hardware_limit = 60
        engine.virtual_volume = 35.0
        sm = StateMachine(cm, scanner, engine)
        ann_mgr = AnnouncementManager(temp_dir=os.path.join(tmpdir, "ann_tmp"))
        app = create_app(cm, sm, scanner, announcement_manager=ann_mgr)
        return (TestClient(app), sm, cm)

    def test_public_webapp_and_authenticated_api_flow(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            client, sm, cm = self._build_client(tmpdir, api_token="geheim123")

            # Unified root PWA HTML and assets load without auth; /announce legacy route is removed.
            html_resp = client.get("/")
            self.assertEqual(html_resp.status_code, 200)
            self.assertIn("JoniBox Eltern-App", html_resp.text)
            self.assertEqual(client.get("/announce").status_code, 404)

            api_js_resp = client.get("/web/api.js")
            self.assertEqual(api_js_resp.status_code, 200)
            self.assertIn("X-API-Token", api_js_resp.text)

            announce_js_resp = client.get("/web/views/announce.js")
            self.assertEqual(announce_js_resp.status_code, 200)
            self.assertIn("MediaRecorder", announce_js_resp.text)
            self.assertIn("capture", announce_js_resp.text)

            # Protected API rejects missing token.
            self.assertEqual(client.get("/api/announce/presets").status_code, 401)

            headers = {"X-API-Token": "geheim123"}
            presets_resp = client.get("/api/announce/presets", headers=headers)
            self.assertEqual(presets_resp.status_code, 200)
            self.assertEqual(len(presets_resp.json()["presets"]), len(DEFAULT_ANNOUNCEMENT_PRESETS))

            with patch.object(AnnouncementManager, "detect_tts_backend", return_value=None):
                tts_resp = client.post(
                    "/api/announce/tts",
                    headers=headers,
                    json={"preset_id": "essen", "resume_playback": True},
                )
            self.assertEqual(tts_resp.status_code, 200)
            body = tts_resp.json()
            self.assertTrue(body["announcement"]["active"])
            self.assertEqual(body["announcement"]["text"], "Essen ist fertig!")

            status_resp = client.get("/api/status", headers=headers)
            self.assertEqual(status_resp.status_code, 200)
            self.assertTrue(status_resp.json()["announcement"]["active"])

            dismiss_resp = client.post("/api/announce/dismiss", headers=headers)
            self.assertEqual(dismiss_resp.status_code, 200)
            self.assertTrue(dismiss_resp.json()["dismissed"])
            self.assertFalse(sm.is_announcement_active())

            # Empty text -> HTTP 400
            bad_tts = client.post("/api/announce/tts", headers=headers, json={"text": "   "})
            self.assertEqual(bad_tts.status_code, 400)

            # Audio upload (.wav)
            audio_resp = client.post(
                "/api/announce/audio",
                headers=headers,
                files={"file": ("clip.wav", b"RIFF1234", "audio/wav")},
                data={"text": "Hallo Schatz!", "resume_playback": "true"},
            )
            self.assertEqual(audio_resp.status_code, 200)
            self.assertEqual(audio_resp.json()["announcement"]["text"], "Hallo Schatz!")
            sm.dismiss_announcement()

            # Unsupported extension -> HTTP 400
            bad_audio = client.post(
                "/api/announce/audio",
                headers=headers,
                files={"file": ("virus.exe", b"MZ", "application/octet-stream")},
            )
            self.assertEqual(bad_audio.status_code, 400)

            # Disabled announcements -> HTTP 403
            cm.update({"announcement": {"enabled": False}})
            disabled_resp = client.post(
                "/api/announce/tts",
                headers=headers,
                json={"text": "Test"},
            )
            self.assertEqual(disabled_resp.status_code, 403)


class TestManagerAnnouncementsAndQR(unittest.TestCase):
    """Tests for JoniBox Manager transport, models, QR encoder, and UI views."""

    def test_pure_python_qr_matrix_and_pil_image(self) -> None:
        for url in (
            "http://192.168.178.50:8080/",
            "http://192.168.178.50:8080/?token=super_secret_parent_token_2026_extended",
        ):
            matrix = encode_qr_matrix(url)
            size = len(matrix)
            self.assertGreaterEqual(size, 21)
            self.assertEqual(len(matrix[0]), size)
            # Top-left finder pattern outer 7x7 ring check.
            self.assertTrue(all(matrix[0][c] for c in range(7)))
            self.assertTrue(all(matrix[6][c] for c in range(7)))
            self.assertTrue(matrix[3][3])
            self.assertFalse(matrix[1][1])
            # Separator around top-left finder.
            self.assertFalse(matrix[7][0])
            self.assertFalse(matrix[0][7])

            img = render_qr_pil_image(url, scale=4, border=2)
            expected_px = (size + 4) * 4
            self.assertEqual(img.size, (expected_px, expected_px))

    def test_device_status_and_local_network_transport(self) -> None:
        status = DeviceStatus.from_dict(
            {
                "screen_mode": "playing",
                "announcement": {
                    "active": True,
                    "text": "Essen ist fertig!",
                    "icon": "🍽️",
                    "phase": "playing",
                },
            }
        )
        self.assertTrue(status.announcement.active)
        self.assertEqual(status.announcement.text, "Essen ist fertig!")
        self.assertEqual(status.announcement.phase, "playing")

        transport = LocalNetworkTransport(
            host="192.168.178.50",
            port=8080,
            api_token="tok 123",
        )
        self.assertEqual(
            transport.get_announce_webapp_url(),
            "http://192.168.178.50:8080/?token=tok%20123",
        )

        mock_session = MagicMock()
        mock_resp = MagicMock()
        mock_resp.status_code = 200
        mock_resp.ok = True
        mock_resp.json.return_value = {"status": "ok", "announcement": {"active": True}}
        mock_session.request.return_value = mock_resp
        transport._session = mock_session

        res = transport.send_tts_announcement(text="Abendbrot!", icon="🍽️")
        self.assertTrue(res["announcement"]["active"])
        self.assertEqual(mock_session.request.call_args.kwargs["method"], "POST")
        self.assertTrue(mock_session.request.call_args.kwargs["url"].endswith("/api/announce/tts"))

        self.assertTrue(transport.dismiss_announcement())
        self.assertTrue(mock_session.request.call_args.kwargs["url"].endswith("/api/announce/dismiss"))

        mock_404 = MagicMock()
        mock_404.status_code = 404
        mock_404.ok = False
        mock_404.reason = "Not Found"
        mock_404.text = '{"detail":"Not Found"}'
        mock_404.json.return_value = {"detail": "Not Found"}
        mock_session.request.return_value = mock_404
        with self.assertRaises(TransportError) as ctx:
            transport.send_tts_announcement(text="Test")
        self.assertIn("deploy.ps1", str(ctx.exception))
        self.assertFalse(transport.dismiss_announcement())
        self.assertIn("deploy.ps1", transport.last_error or "")
        transport.close()

    def test_statistics_view_reuses_widgets_on_polling_updates(self) -> None:
        root = ctk.CTk()
        root.withdraw()
        self.addCleanup(lambda: _destroy_ctk_safely(root))
        stats_view = StatisticsDashboardView(root)

        def _make_overview(listen_secs: float, play_count: int = 2) -> LibraryStatisticsOverview:
            return LibraryStatisticsOverview.from_dict(
                {
                    "summary": {
                        "total_albums": 2,
                        "albums_played": 2,
                        "total_album_plays": play_count + 1,
                        "total_album_completions": 1,
                        "total_listen_seconds": listen_secs + 30.0,
                        "total_track_plays": 3,
                        "total_track_completions": 1,
                        "total_track_skips": 0,
                        "total_track_aborts": 0,
                    },
                    "albums": [
                        {
                            "id": "Album_A",
                            "folder": "Album_A",
                            "tag_id": "TAG_A",
                            "titel": "Album A",
                            "interpret": "Interpret A",
                            "audiobook": False,
                            "track_count": 1,
                            "album_stats": {
                                "play_count": play_count,
                                "completed_count": 1,
                                "total_listen_seconds": listen_secs,
                            },
                            "tracks": [
                                {
                                    "track_index": 0,
                                    "filename": "01 - Track.mp3",
                                    "play_count": play_count,
                                    "completed_count": 1,
                                    "skipped_count": 0,
                                    "aborted_count": 0,
                                    "total_listen_seconds": listen_secs,
                                }
                            ],
                        },
                        {
                            "id": "Album_B",
                            "folder": "Album_B",
                            "tag_id": "TAG_B",
                            "titel": "Album B",
                            "interpret": "Interpret B",
                            "audiobook": False,
                            "track_count": 1,
                            "album_stats": {
                                "play_count": 1,
                                "completed_count": 0,
                                "total_listen_seconds": 30.0,
                            },
                            "tracks": [
                                {
                                    "track_index": 0,
                                    "filename": "01 - Lied.mp3",
                                    "play_count": 1,
                                    "completed_count": 0,
                                    "skipped_count": 0,
                                    "aborted_count": 0,
                                    "total_listen_seconds": 30.0,
                                }
                            ],
                        },
                    ],
                }
            )

        stats_view.update_statistics(_make_overview(60.0))
        album_cards_before = list(stats_view.top_albums_frame.winfo_children())
        track_cards_before = list(stats_view.top_tracks_frame.winfo_children())
        detail_cards_before = list(stats_view.album_tracks_frame.winfo_children())

        # Identical poll tick -> same widget instances
        stats_view.update_statistics(_make_overview(60.0))
        self.assertEqual(list(stats_view.top_albums_frame.winfo_children()), album_cards_before)
        self.assertEqual(list(stats_view.top_tracks_frame.winfo_children()), track_cards_before)
        self.assertEqual(list(stats_view.album_tracks_frame.winfo_children()), detail_cards_before)

        # Updated seconds with identical ranking -> updates in-place without destroying rows
        stats_view.update_statistics(_make_overview(125.0))
        self.assertEqual(list(stats_view.top_albums_frame.winfo_children()), album_cards_before)
        self.assertEqual(list(stats_view.top_tracks_frame.winfo_children()), track_cards_before)
        self.assertEqual(list(stats_view.album_tracks_frame.winfo_children()), detail_cards_before)
        self.assertIn("02:05", stats_view._top_album_rows[0][1].cget("text"))

    def test_settings_view_and_status_dashboard_announcement_ui(self) -> None:
        root = ctk.CTk()
        root.withdraw()
        self.addCleanup(lambda: _destroy_ctk_safely(root))
        settings_view = SettingsView(root)
        cfg = JoniBoxConfig.from_dict(
            {
                "announcement": {
                    "enabled": False,
                    "min_volume": 80,
                    "chime_enabled": False,
                    "display_hold_seconds": 12,
                }
            }
        )
        settings_view.load_from_config(cfg)
        payload = settings_view.build_settings_payload()
        self.assertEqual(
            payload["announcement"],
            {
                "enabled": False,
                "min_volume": 80,
                "chime_enabled": False,
                "display_hold_seconds": 12,
                "tts_engine": "auto",
                "piper_model": "/home/jonibox/assets/piper/de_DE-thorsten-medium.onnx",
                "piper_length_scale": 1.0,
            },
        )

        sent_calls: list[tuple[str, str, str | None]] = []
        dismissed: list[bool] = []
        dash = StatusDashboardView(
            root,
            on_send_announcement=lambda t, i, p: sent_calls.append((t, i, p)),
            on_dismiss_announcement=lambda: dismissed.append(True),
        )
        dash.announcement_text_entry.insert(0, "Oma ist da!")
        dash._handle_custom_announcement()
        self.assertEqual(sent_calls[-1], ("Oma ist da!", "📢", None))

        dash.update_status(
            DeviceStatus.from_dict(
                {
                    "screen_mode": "idle",
                    "announcement": {
                        "active": True,
                        "text": "Oma ist da!",
                        "icon": "📢",
                        "phase": "playing",
                    },
                }
            )
        )
        self.assertEqual(str(dash.announcement_dismiss_button.cget("state")), "normal")
        dash._handle_dismiss_announcement()
        self.assertEqual(dismissed, [True])

        dash.set_disconnected()
        self.assertEqual(str(dash.announcement_dismiss_button.cget("state")), "disabled")

    def test_manager_app_announcement_methods(self) -> None:
        mock_transport = MagicMock(spec=LocalNetworkTransport)
        mock_transport.host = "192.168.178.42"
        mock_transport.port = 8080
        mock_transport.api_token = "abc"
        mock_transport.last_error = None
        mock_transport.get_status.return_value = {"screen_mode": "idle"}
        mock_transport.send_tts_announcement.return_value = {"status": "ok"}
        mock_transport.dismiss_announcement.return_value = True
        mock_transport.get_announce_webapp_url.return_value = "http://192.168.178.42:8080/?token=abc"

        app = JoniBoxManagerApp(
            transport=mock_transport,
            auto_connect=False,
            confirm_actions=False,
        )
        app.withdraw()
        self.addCleanup(lambda: _destroy_ctk_safely(app))
        self.assertTrue(app.send_announcement_now("Essen ist fertig!", icon="🍽️", preset_id="essen"))
        mock_transport.send_tts_announcement.assert_called_once_with(
            text="Essen ist fertig!",
            icon="🍽️",
            preset_id="essen",
            resume_playback=True,
        )
        self.assertTrue(app.dismiss_announcement_now())
        mock_transport.dismiss_announcement.assert_called_once()
        self.assertEqual(
            app.build_smartphone_announce_url(),
            "http://192.168.178.42:8080/?token=abc",
        )


if __name__ == "__main__":
    unittest.main()
