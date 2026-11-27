"""Automated tests for Milestone 14: Automatic Volume Normalization (ReplayGain / Loudnorm)."""

import json
import os
import re
import sys
import tempfile
import unittest
from unittest.mock import MagicMock, patch

from fastapi.testclient import TestClient

_PROJECT_ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
if _PROJECT_ROOT not in sys.path:
    sys.path.insert(0, _PROJECT_ROOT)

from jonibox.api.server import create_app
from jonibox.audio_engine import AudioEngine
from jonibox.config_manager import AudioNormalizationConfig, ConfigManager, JoniBoxConfig
from jonibox.library_scanner import LibraryScanner
from jonibox.state_machine import StateMachine


_SAMPLE_EBUR128_STDERR = """\
[Parsed_ebur128_0 @ 000001] Summary:

  Integrated loudness:
    I:         -14.2 LUFS
    Threshold: -24.5 LUFS

  Loudness range:
    LRA:         6.4 LU
    Threshold: -34.2 LUFS
    LRA low:   -18.1 LUFS
    LRA high:  -11.7 LUFS

  True peak:
    Peak:       -0.3 dBFS
"""


def _write_minimal_mp3(path: str) -> None:
    """Write a minimal valid MPEG1 Layer III frame so mutagen ID3 tags can be saved."""
    # MPEG-1 Layer III, 128 kbps (0x90), 44100 Hz (0x00), no padding -> 417-byte frame
    header = bytes([0xFF, 0xFB, 0x90, 0x00])
    frame = header + (b"\x00" * 413)
    with open(path, "wb") as handle:
        handle.write(frame * 2)


class TestAudioNormalizationConfig(unittest.TestCase):
    """Tests for AudioNormalizationConfig validation, defaults, and persistence."""

    def test_defaults_and_clamping(self) -> None:
        cfg = AudioNormalizationConfig.from_dict({})
        self.assertTrue(cfg.enabled)
        self.assertEqual(cfg.mode, "album")
        self.assertEqual(cfg.target_lufs, -18.0)
        self.assertEqual(cfg.preamp_db, 0.0)
        self.assertEqual(cfg.untagged_fallback_db, -3.0)
        self.assertTrue(cfg.radio_leveling_enabled)
        self.assertEqual(cfg.radio_gain_db, -4.0)
        self.assertTrue(cfg.prevent_clipping)

        clamped = AudioNormalizationConfig.from_dict(
            {
                "enabled": "false",
                "mode": "INVALID_MODE",
                "target_lufs": -99.0,
                "preamp_db": 40.0,
                "untagged_fallback_db": -50.0,
                "radio_leveling_enabled": "no",
                "radio_gain_db": 25.0,
                "prevent_clipping": False,
            }
        )
        self.assertFalse(clamped.enabled)
        self.assertEqual(clamped.mode, "album")
        self.assertEqual(clamped.target_lufs, -30.0)
        self.assertEqual(clamped.preamp_db, 15.0)
        self.assertEqual(clamped.untagged_fallback_db, -15.0)
        self.assertFalse(clamped.radio_leveling_enabled)
        self.assertEqual(clamped.radio_gain_db, 6.0)
        self.assertFalse(clamped.prevent_clipping)

    def test_repo_config_json_and_partial_update(self) -> None:
        repo_cfg_path = os.path.join(_PROJECT_ROOT, "config.json")
        mgr = ConfigManager(config_path=repo_cfg_path)
        loaded = mgr.get_config()
        self.assertTrue(loaded.audio_normalization.enabled)
        self.assertEqual(loaded.audio_normalization.mode, "album")
        self.assertEqual(loaded.audio_normalization.target_lufs, -18.0)

        with tempfile.TemporaryDirectory() as tmpdir:
            tmp_cfg_path = os.path.join(tmpdir, "config.json")
            tmp_mgr = ConfigManager(config_path=tmp_cfg_path)
            updated = tmp_mgr.update(
                {
                    "audio_normalization": {
                        "mode": "track",
                        "radio_leveling_enabled": False,
                    }
                }
            )
            self.assertEqual(updated.audio_normalization.mode, "track")
            self.assertFalse(updated.audio_normalization.radio_leveling_enabled)
            self.assertTrue(updated.audio_normalization.enabled)


class TestAudioEngineNormalization(unittest.TestCase):
    """Tests for mpv ReplayGain startup flags, IPC updates, and radio filter isolation."""

    def test_start_command_includes_replaygain_flags(self) -> None:
        norm = AudioNormalizationConfig(
            enabled=True,
            mode="album",
            preamp_db=-1.5,
            untagged_fallback_db=-3.0,
            prevent_clipping=True,
        )
        engine = AudioEngine(
            socket_path="/tmp/mock_mpv_rg",
            startup_volume=35,
            max_hardware_limit=60,
            normalization_config=norm,
        )

        mock_proc = MagicMock()
        mock_proc.pid = 4242
        mock_proc.poll.return_value = None

        with patch("jonibox.audio_engine.subprocess.Popen", return_value=mock_proc) as popen_mock:
            with patch("jonibox.audio_engine.os.path.exists", return_value=True):
                with patch("jonibox.audio_engine.os.remove"):
                    self.assertTrue(engine.start())

        cmd = popen_mock.call_args.args[0]
        self.assertIn("--replaygain=album", cmd)
        self.assertIn("--replaygain-preamp=-1.5", cmd)
        self.assertIn("--replaygain-fallback=-3.0", cmd)
        self.assertIn("--replaygain-clip=no", cmd)

    def test_stream_applies_dynaudnorm_and_local_playback_clears_it(self) -> None:
        engine = AudioEngine(socket_path="/tmp/mock_mpv_stream")
        commands: list[list] = []
        engine.send_command = lambda cmd, timeout=0.2: (commands.append(cmd) or {"error": "success"})  # type: ignore[method-assign]

        self.assertTrue(engine.load_stream("https://stream.example.de/kids.mp3", 8))
        af_cmds = [cmd for cmd in commands if cmd[:2] == ["set_property", "af"]]
        self.assertEqual(len(af_cmds), 1)
        self.assertIn("volume=-4.0dB", af_cmds[0][2])
        self.assertIn("dynaudnorm=", af_cmds[0][2])

        commands.clear()
        engine.load_album_files(["/music/01 - Lied.mp3"])
        self.assertEqual(commands[0], ["set_property", "af", ""])

        # Subsequent load_album_files without active radio filter emits no redundant af clear.
        commands.clear()
        engine.load_album_files(["/music/02 - Lied.mp3"])
        self.assertNotIn(["set_property", "af", ""], commands)

        # Alarm playback also clears an active radio filter.
        engine.load_stream("https://stream.example.de/kids.mp3", 8)
        commands.clear()
        engine.load_alarm_file("/home/jonibox/Alarms/gong.mp3", loop=True)
        self.assertEqual(commands[0], ["set_property", "af", ""])

    def test_apply_normalization_config_and_hardware_limit_enforced(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            album_dir = os.path.join(tmpdir, "music", "RadioTile")
            os.makedirs(album_dir, exist_ok=True)
            with open(os.path.join(album_dir, "album.json"), "w", encoding="utf-8") as handle:
                json.dump(
                    {
                        "tag_id": "RADIO_1",
                        "type": "radio",
                        "titel": "Kinderradio",
                        "stream_url": "https://stream.example.de/radio.mp3",
                    },
                    handle,
                )

            cfg_mgr = ConfigManager(config_path=os.path.join(tmpdir, "config.json"))
            scanner = LibraryScanner(music_dir=os.path.join(tmpdir, "music"))
            scanner.scan()

            engine = AudioEngine(socket_path=os.path.join(tmpdir, "mpv.sock"), max_hardware_limit=50)
            commands: list[list] = []
            engine.send_command = lambda cmd, timeout=0.2: (commands.append(cmd) or {"error": "success"})  # type: ignore[method-assign]

            sm = StateMachine(
                config_manager=cfg_mgr,
                library_scanner=scanner,
                audio_engine=engine,
            )
            sm.on_tag_placed("RADIO_1", now=100.0)
            commands.clear()

            cfg_mgr.update(
                {
                    "volume": {"max_hardware_limit": 50},
                    "audio_normalization": {
                        "enabled": True,
                        "mode": "track",
                        "radio_leveling_enabled": False,
                    },
                }
            )
            sm.apply_config_changes(explicit_virtual_volume=100.0)

            self.assertIn(["set_property", "volume", 50.0], commands)
            self.assertIn(["set_property", "replaygain", "track"], commands)
            self.assertIn(["set_property", "replaygain-clip", "no"], commands)
            self.assertIn(["set_property", "af", ""], commands)
            self.assertLessEqual(sm.get_real_volume(), 50.0)


class TestSettingsRESTAndWebApp(unittest.TestCase):
    """Tests for /api/settings audio_normalization round-trip and PWA settings view."""

    def test_settings_api_and_pwa_controls(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            cfg_mgr = ConfigManager(config_path=os.path.join(tmpdir, "config.json"))
            scanner = LibraryScanner(music_dir=os.path.join(tmpdir, "music"))
            scanner.scan()
            engine = AudioEngine(socket_path=os.path.join(tmpdir, "mpv.sock"))
            engine.send_command = lambda cmd, timeout=0.2: {"error": "success"}  # type: ignore[method-assign]
            sm = StateMachine(config_manager=cfg_mgr, library_scanner=scanner, audio_engine=engine)
            app = create_app(config_manager=cfg_mgr, state_machine=sm, library_scanner=scanner)
            client = TestClient(app)

            res = client.post(
                "/api/settings",
                json={
                    "audio_normalization": {
                        "enabled": True,
                        "mode": "track",
                        "radio_leveling_enabled": False,
                    }
                },
            )
            self.assertEqual(res.status_code, 200)
            body = res.json()
            self.assertEqual(body["audio_normalization"]["mode"], "track")
            self.assertFalse(body["audio_normalization"]["radio_leveling_enabled"])

            idx_resp = client.get("/")
            self.assertEqual(idx_resp.status_code, 200)
            js_assets = [a for a in re.findall(r'src="(/web/assets/[^"]+\.js)"', idx_resp.text)]
            self.assertTrue(js_assets)
            bundle_resp = client.get(js_assets[0])
            self.assertEqual(bundle_resp.status_code, 200)
            self.assertIn("ReplayGain", bundle_resp.text)


if __name__ == "__main__":
    unittest.main()
