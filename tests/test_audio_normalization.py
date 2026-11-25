"""Automated tests for Milestone 14: Automatic Volume Normalization (ReplayGain / Loudnorm)."""

import json
import os
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import MagicMock, patch

import customtkinter as ctk
from fastapi.testclient import TestClient

_PROJECT_ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
if _PROJECT_ROOT not in sys.path:
    sys.path.insert(0, _PROJECT_ROOT)

from jonibox.api.server import create_app
from jonibox.audio_engine import AudioEngine
from jonibox.config_manager import AudioNormalizationConfig, ConfigManager, JoniBoxConfig
from jonibox.library_scanner import LibraryScanner
from jonibox.state_machine import StateMachine
from jonibox_manager.audio_normalizer import (
    analyze_track_loudness,
    compute_album_loudness,
    compute_replaygain_db,
    dbtp_to_linear_peak,
    has_replaygain_tags,
    normalize_album_directory,
    normalize_smb_library,
    parse_ffmpeg_ebur128_output,
    write_replaygain_tags,
)
from jonibox_manager.ui.views.settings_view import SettingsView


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

            js_resp = client.get("/web/views/settings.js")
            self.assertEqual(js_resp.status_code, 200)
            self.assertIn("setNormEnabled", js_resp.text)
            self.assertIn("setNormMode", js_resp.text)
            self.assertIn("setNormRadioLeveling", js_resp.text)


class TestAudioNormalizerAndReplayGainTags(unittest.TestCase):
    """Tests for EBU R128 parsing, lossless mutagen tagging, and SMB library scan."""

    def test_parse_ebur128_and_gain_math(self) -> None:
        parsed = parse_ffmpeg_ebur128_output(_SAMPLE_EBUR128_STDERR)
        self.assertIsNotNone(parsed)
        assert parsed is not None
        lufs, peak_db = parsed
        self.assertAlmostEqual(lufs, -14.2)
        self.assertAlmostEqual(peak_db, -0.3)
        self.assertAlmostEqual(compute_replaygain_db(lufs, -18.0), -3.8)
        self.assertAlmostEqual(dbtp_to_linear_peak(0.0), 1.0)
        self.assertIsNone(parse_ffmpeg_ebur128_output("Integrated loudness:\n  I: -inf LUFS"))

    def test_write_and_detect_mp3_replaygain_tags(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            mp3_path = os.path.join(tmpdir, "01 - Lied.mp3")
            _write_minimal_mp3(mp3_path)
            self.assertFalse(has_replaygain_tags(mp3_path))

            ok = write_replaygain_tags(
                file_path=mp3_path,
                track_gain_db=-3.8,
                track_peak=0.966051,
                album_gain_db=-3.5,
                album_peak=0.966051,
            )
            self.assertTrue(ok)
            self.assertTrue(has_replaygain_tags(mp3_path))

            from mutagen.id3 import ID3

            tags = ID3(mp3_path)
            txxx_map = {frame.desc: frame.text[0] for frame in tags.getall("TXXX")}
            self.assertEqual(txxx_map["REPLAYGAIN_TRACK_GAIN"], "-3.80 dB")
            self.assertEqual(txxx_map["REPLAYGAIN_ALBUM_GAIN"], "-3.50 dB")
            self.assertEqual(txxx_map["REPLAYGAIN_TRACK_PEAK"], "0.966051")

    def test_normalize_album_directory_and_smb_library(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            album_untagged = os.path.join(tmpdir, "Album_Untagged")
            album_tagged = os.path.join(tmpdir, "Album_Tagged")
            album_radio = os.path.join(tmpdir, "Radio_Teddy")
            os.makedirs(album_untagged)
            os.makedirs(album_tagged)
            os.makedirs(album_radio)

            t1 = os.path.join(album_untagged, "01 - Track One.mp3")
            t2 = os.path.join(album_untagged, "02 - Track Two.mp3")
            _write_minimal_mp3(t1)
            _write_minimal_mp3(t2)

            t_already = os.path.join(album_tagged, "01 - Done.mp3")
            _write_minimal_mp3(t_already)
            write_replaygain_tags(t_already, -2.0, 0.8, -2.0, 0.8)

            with open(os.path.join(album_radio, "album.json"), "w", encoding="utf-8") as handle:
                json.dump({"tag_id": "R1", "type": "radio", "titel": "Radio"}, handle)

            def fake_runner(cmd: list[str], **_kwargs: object) -> subprocess.CompletedProcess[str]:
                return subprocess.CompletedProcess(
                    args=cmd,
                    returncode=0,
                    stdout="",
                    stderr=_SAMPLE_EBUR128_STDERR,
                )

            single = normalize_album_directory(
                album_dir=album_untagged,
                ffmpeg_executable="ffmpeg",
                skip_if_tagged=False,
                runner=fake_runner,
            )
            self.assertEqual(single.tagged_files, 2)
            self.assertEqual(single.failed_files, 0)
            self.assertAlmostEqual(single.album_gain_db or 0.0, -3.8)
            self.assertTrue(has_replaygain_tags(t1))
            self.assertTrue(has_replaygain_tags(t2))

            summary = normalize_smb_library(
                library_root=tmpdir,
                ffmpeg_executable="ffmpeg",
                skip_if_tagged=True,
                runner=fake_runner,
            )
            self.assertEqual(summary.total_albums, 2)
            self.assertEqual(summary.processed_albums, 2)
            self.assertEqual(summary.skipped_files, 3)
            self.assertEqual(summary.tagged_files, 0)

    def test_analyze_track_loudness_handles_failure(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            mp3_path = os.path.join(tmpdir, "01.mp3")
            _write_minimal_mp3(mp3_path)

            def failing_runner(cmd: list[str], **_kwargs: object) -> subprocess.CompletedProcess[str]:
                return subprocess.CompletedProcess(args=cmd, returncode=1, stdout="", stderr="err")

            self.assertIsNone(analyze_track_loudness(mp3_path, "ffmpeg", runner=failing_runner))

        m1 = analyze_track_loudness
        self.assertIsNotNone(m1)
        lufs, peak = compute_album_loudness(
            [
                analyze_track_loudness_sample(-14.0, 0.9),
                analyze_track_loudness_sample(-18.0, 0.7),
            ]
        )
        self.assertLess(lufs, -14.0)
        self.assertGreater(lufs, -18.0)
        self.assertAlmostEqual(peak, 0.9)


def analyze_track_loudness_sample(lufs: float, peak_linear: float):
    from jonibox_manager.audio_normalizer import TrackLoudnessMeasurement

    return TrackLoudnessMeasurement(
        file_path="dummy.mp3",
        integrated_lufs=lufs,
        true_peak_dbtp=-1.0,
        peak_linear=peak_linear,
        track_gain_db=compute_replaygain_db(lufs, -18.0),
    )


class TestSettingsViewNormalizationControls(unittest.TestCase):
    """Tests for JoniBox Manager SettingsView audio_normalization round-trip."""

    def test_settings_view_load_and_build_payload(self) -> None:
        root = ctk.CTk()
        root.withdraw()
        try:
            view = SettingsView(root)
            cfg = JoniBoxConfig.from_dict(
                {
                    "audio_normalization": {
                        "enabled": True,
                        "mode": "track",
                        "target_lufs": -18.0,
                        "preamp_db": 1.0,
                        "untagged_fallback_db": -3.0,
                        "radio_leveling_enabled": False,
                        "radio_gain_db": -4.0,
                        "prevent_clipping": True,
                    }
                }
            )
            view.load_from_config(cfg)
            payload = view.build_settings_payload()
            self.assertTrue(payload["audio_normalization"]["enabled"])
            self.assertEqual(payload["audio_normalization"]["mode"], "track")
            self.assertFalse(payload["audio_normalization"]["radio_leveling_enabled"])
            self.assertEqual(payload["audio_normalization"]["preamp_db"], 1.0)
        finally:
            root.destroy()


if __name__ == "__main__":
    unittest.main()
