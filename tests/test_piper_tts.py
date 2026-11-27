"""Automated unit tests for Milestone 15: Natural Announcement Voice (Piper TTS)."""

import gc
import json
import os
import shutil
import subprocess
import sys
import tempfile
import types
import unittest
from unittest.mock import MagicMock, patch

import customtkinter as ctk
from fastapi.testclient import TestClient

_PROJECT_ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
if _PROJECT_ROOT not in sys.path:
    sys.path.insert(0, _PROJECT_ROOT)

from jonibox.announcement_manager import AnnouncementManager
from jonibox.api.server import create_app
from jonibox.audio_engine import AudioEngine
from jonibox.config_manager import (
    DEFAULT_PIPER_MODEL_PATH,
    AnnouncementConfig,
    ConfigManager,
    JoniBoxConfig,
)
from jonibox.library_scanner import LibraryScanner
from jonibox.state_machine import StateMachine
from jonibox_manager.ui.views.settings_view import SettingsView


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


def _find_posix_bash() -> str | None:
    """Locate a fast POSIX bash binary (preferring Git Bash over WSL stub on Windows)."""
    candidates = [
        r"C:\Program Files\Git\bin\bash.exe",
        r"C:\Program Files\Git\usr\bin\bash.exe",
    ]
    for candidate in candidates:
        if os.path.isfile(candidate):
            return candidate
    bash_on_path = shutil.which("bash")
    if bash_on_path and not bash_on_path.lower().endswith(r"\windows\system32\bash.exe"):
        return bash_on_path
    return None


def _create_dummy_onnx(directory: str, filename: str = "de_DE-thorsten-medium.onnx") -> str:
    """Create a non-empty dummy ONNX file in directory for model resolution tests."""
    os.makedirs(directory, exist_ok=True)
    path = os.path.join(directory, filename)
    with open(path, "wb") as handle:
        handle.write(b"ONNX_TEST_MODEL")
    return path


class TestPiperConfigSchema(unittest.TestCase):
    """Tests for AnnouncementConfig Piper fields, clamping, and config persistence."""

    def test_defaults_validation_and_persistence(self) -> None:
        default_cfg = AnnouncementConfig.from_dict({})
        self.assertEqual(default_cfg.tts_engine, "auto")
        self.assertEqual(default_cfg.piper_model, DEFAULT_PIPER_MODEL_PATH)
        self.assertEqual(default_cfg.piper_length_scale, 1.0)

        clamped = AnnouncementConfig.from_dict(
            {
                "tts_engine": "INVALID_ENGINE",
                "piper_model": "   ",
                "piper_length_scale": 5.0,
            }
        )
        self.assertEqual(clamped.tts_engine, "auto")
        self.assertEqual(clamped.piper_model, DEFAULT_PIPER_MODEL_PATH)
        self.assertEqual(clamped.piper_length_scale, 2.0)

        low_scale = AnnouncementConfig.from_dict(
            {
                "tts_engine": "PIPER",
                "piper_model": "de_DE-kerstin-low.onnx",
                "piper_length_scale": 0.1,
            }
        )
        self.assertEqual(low_scale.tts_engine, "piper")
        self.assertEqual(low_scale.piper_model, "de_DE-kerstin-low.onnx")
        self.assertEqual(low_scale.piper_length_scale, 0.5)

        repo_cfg = ConfigManager(config_path=os.path.join(_PROJECT_ROOT, "config.json")).get_config()
        self.assertEqual(repo_cfg.announcement.tts_engine, "auto")
        self.assertEqual(repo_cfg.announcement.piper_model, DEFAULT_PIPER_MODEL_PATH)
        self.assertEqual(repo_cfg.announcement.piper_length_scale, 1.0)

        with tempfile.TemporaryDirectory() as tmpdir:
            cfg_path = os.path.join(tmpdir, "config.json")
            cm = ConfigManager(config_path=cfg_path)
            updated = cm.update(
                {
                    "announcement": {
                        "tts_engine": "piper",
                        "piper_model": "/tmp/custom.onnx",
                        "piper_length_scale": 0.85,
                    }
                }
            )
            self.assertEqual(updated.announcement.tts_engine, "piper")
            self.assertEqual(updated.announcement.piper_model, "/tmp/custom.onnx")
            self.assertEqual(updated.announcement.piper_length_scale, 0.85)

            reloaded = ConfigManager(config_path=cfg_path).get_config()
            self.assertEqual(reloaded.announcement.tts_engine, "piper")
            self.assertEqual(reloaded.announcement.piper_model, "/tmp/custom.onnx")
            self.assertEqual(reloaded.announcement.piper_length_scale, 0.85)


class TestPiperDetectionAndFallbackChain(unittest.TestCase):
    """Tests for priority detection chain, model auto-discovery, and runtime fallbacks."""

    def test_priority_chain_and_model_autodiscovery(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            piper_dir = os.path.join(tmpdir, "piper")
            temp_dir = os.path.join(tmpdir, "ann_tmp")
            os.makedirs(piper_dir, exist_ok=True)
            mgr = AnnouncementManager(temp_dir=temp_dir, piper_dir=piper_dir)

            # Binary present, model missing -> falls back to pico2wave, then espeak-ng, then None.
            with patch(
                "jonibox.announcement_manager.shutil.which",
                side_effect=lambda name: f"/usr/bin/{name}" if name in ("piper", "pico2wave", "espeak-ng") else None,
            ):
                self.assertEqual(
                    AnnouncementManager.detect_tts_backend(tts_engine="auto", piper_dir=piper_dir),
                    "pico2wave",
                )

            with patch(
                "jonibox.announcement_manager.shutil.which",
                side_effect=lambda name: f"/usr/bin/{name}" if name in ("piper", "espeak-ng") else None,
            ):
                self.assertEqual(
                    AnnouncementManager.detect_tts_backend(tts_engine="auto", piper_dir=piper_dir),
                    "espeak-ng",
                )

            with patch("jonibox.announcement_manager.shutil.which", return_value=None):
                self.assertIsNone(
                    AnnouncementManager.detect_tts_backend(tts_engine="auto", piper_dir=piper_dir)
                )

            # Auto-discover kerstin-low when default thorsten-medium is absent.
            kerstin_path = _create_dummy_onnx(piper_dir, "de_DE-kerstin-low.onnx")
            self.assertEqual(mgr.resolve_piper_model_path(DEFAULT_PIPER_MODEL_PATH), kerstin_path)

            with patch(
                "jonibox.announcement_manager.shutil.which",
                side_effect=lambda name: f"/usr/bin/{name}" if name in ("piper", "pico2wave", "espeak-ng") else None,
            ):
                self.assertEqual(
                    AnnouncementManager.detect_tts_backend(tts_engine="auto", piper_dir=piper_dir),
                    "piper",
                )
                self.assertIsNone(
                    AnnouncementManager.detect_tts_backend(tts_engine="chime_only", piper_dir=piper_dir)
                )
                self.assertEqual(
                    AnnouncementManager.detect_tts_backend(tts_engine="espeak-ng", piper_dir=piper_dir),
                    "espeak-ng",
                )
                diag = mgr.get_tts_diagnostics(tts_engine="auto")
                self.assertEqual(diag["active_backend"], "piper")
                self.assertTrue(diag["piper_binary_found"])
                self.assertTrue(diag["piper_model_found"])
                self.assertEqual(diag["piper_model_path"], kerstin_path)
                self.assertEqual(diag["available_backends"], ["piper", "pico2wave", "espeak-ng"])

    def test_piper_cli_invocation_and_runtime_fallback_on_failure_or_timeout(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            piper_dir = os.path.join(tmpdir, "piper")
            temp_dir = os.path.join(tmpdir, "ann_tmp")
            model_path = _create_dummy_onnx(piper_dir, "de_DE-thorsten-medium.onnx")
            mgr = AnnouncementManager(temp_dir=temp_dir, piper_dir=piper_dir)

            captured_calls: list[dict[str, object]] = []

            def fake_piper_ok(cmd: list[str], **kwargs: object) -> types.SimpleNamespace:
                captured_calls.append({"cmd": list(cmd), "input": kwargs.get("input")})
                out_idx = cmd.index("--output_file") + 1
                with open(cmd[out_idx], "wb") as handle:
                    handle.write(b"RIFF" + b"\x00" * 64)
                return types.SimpleNamespace(returncode=0, stderr="")

            with patch(
                "jonibox.announcement_manager.shutil.which",
                side_effect=lambda name: "/opt/piper/piper" if name == "piper" else None,
            ), patch("jonibox.announcement_manager.subprocess.run", side_effect=fake_piper_ok):
                prepared = mgr.prepare_tts_announcement(
                    text="Wir müssen los – bitte Schuhe anziehen!",
                    icon="🧥",
                    chime_enabled=True,
                    tts_engine="auto",
                    piper_model=model_path,
                    piper_length_scale=0.85,
                )

            self.assertEqual(prepared.tts_backend, "piper")
            self.assertEqual(len(prepared.audio_files), 2)
            self.assertEqual(len(prepared.cleanup_paths), 1)
            self.assertTrue(os.path.isfile(prepared.cleanup_paths[0]))
            self.assertEqual(len(captured_calls), 1)
            self.assertEqual(
                captured_calls[0]["cmd"],
                [
                    "/opt/piper/piper",
                    "--model",
                    model_path,
                    "--length_scale",
                    "0.85",
                    "--output_file",
                    prepared.cleanup_paths[0],
                ],
            )
            self.assertEqual(captured_calls[0]["input"], "Wir müssen los – bitte Schuhe anziehen!")
            mgr.cleanup_files(prepared.cleanup_paths)

            # Piper times out -> transparent runtime fallback to espeak-ng, no leftover files.
            def fake_timeout_then_espeak(cmd: list[str], **_kwargs: object) -> types.SimpleNamespace:
                if cmd[0].endswith("piper"):
                    # Write partial file to verify cleanup on timeout.
                    out_idx = cmd.index("--output_file") + 1
                    with open(cmd[out_idx], "wb") as handle:
                        handle.write(b"RIFF")
                    raise subprocess.TimeoutExpired(cmd=cmd, timeout=12.0)
                out_idx = cmd.index("-w") + 1
                with open(cmd[out_idx], "wb") as handle:
                    handle.write(b"RIFF" + b"\x00" * 64)
                return types.SimpleNamespace(returncode=0, stderr="")

            with patch(
                "jonibox.announcement_manager.shutil.which",
                side_effect=lambda name: f"/usr/bin/{name}" if name in ("piper", "espeak-ng") else None,
            ), patch(
                "jonibox.announcement_manager.subprocess.run",
                side_effect=fake_timeout_then_espeak,
            ):
                fallback_prepared = mgr.prepare_tts_announcement(
                    text="Oma ist da!",
                    chime_enabled=True,
                    tts_engine="auto",
                    piper_model=model_path,
                )

            self.assertEqual(fallback_prepared.tts_backend, "espeak-ng")
            self.assertEqual(len(fallback_prepared.audio_files), 2)
            self.assertEqual(len(fallback_prepared.cleanup_paths), 1)
            # Only the espeak WAV + chime.wav + cache dir should exist in temp_dir.
            wavs_in_temp = [f for f in os.listdir(temp_dir) if f.endswith(".wav")]
            self.assertEqual(sorted(wavs_in_temp), sorted(["chime.wav", os.path.basename(fallback_prepared.cleanup_paths[0])]))

            # Non-zero return code in forced "piper" mode -> falls back to chime-only without calling espeak-ng.
            def fake_piper_fail(cmd: list[str], **_kwargs: object) -> types.SimpleNamespace:
                return types.SimpleNamespace(returncode=2, stderr="model error")

            with patch(
                "jonibox.announcement_manager.shutil.which",
                side_effect=lambda name: f"/usr/bin/{name}" if name in ("piper", "espeak-ng") else None,
            ), patch(
                "jonibox.announcement_manager.subprocess.run",
                side_effect=fake_piper_fail,
            ) as run_mock:
                forced_fail = mgr.prepare_tts_announcement(
                    text="Test",
                    chime_enabled=True,
                    tts_engine="piper",
                    piper_model=model_path,
                )
            self.assertEqual(run_mock.call_count, 1)
            self.assertIsNone(forced_fail.tts_backend)
            self.assertEqual(len(forced_fail.audio_files), 1)

    def test_piper_sanitizes_multi_codepoint_phoneme_id_map_sidecar(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            piper_dir = os.path.join(tmpdir, "piper")
            temp_dir = os.path.join(tmpdir, "ann_tmp")
            model_path = _create_dummy_onnx(piper_dir, "de_DE-thorsten-medium.onnx")
            sidecar_path = f"{model_path}.json"

            with open(sidecar_path, "w", encoding="utf-8") as handle:
                json.dump(
                    {
                        "audio": {"sample_rate": 22050},
                        "phoneme_id_map": {
                            "_": [0],
                            "a": [14],
                            "ɪ": [74],
                            "aɪ": [161],
                            "aʊ": [162],
                        },
                    },
                    handle,
                )

            mgr = AnnouncementManager(temp_dir=temp_dir, piper_dir=piper_dir)
            captured_cmds: list[list[str]] = []

            def fake_piper_ok(cmd: list[str], **_kwargs: object) -> types.SimpleNamespace:
                captured_cmds.append(list(cmd))
                out_idx = cmd.index("--output_file") + 1
                with open(cmd[out_idx], "wb") as handle:
                    handle.write(b"RIFF" + b"\x00" * 64)
                return types.SimpleNamespace(returncode=0, stderr="")

            with patch(
                "jonibox.announcement_manager.shutil.which",
                side_effect=lambda name: "/opt/piper/piper" if name == "piper" else None,
            ), patch("jonibox.announcement_manager.subprocess.run", side_effect=fake_piper_ok):
                prepared = mgr.prepare_tts_announcement(
                    text="Eiszeit!",
                    chime_enabled=False,
                    tts_engine="piper",
                    piper_model=model_path,
                )
            mgr.cleanup_files(prepared.cleanup_paths)

            self.assertEqual(len(captured_cmds), 1)
            cmd = captured_cmds[0]
            self.assertIn("--config", cmd)
            cfg_path = cmd[cmd.index("--config") + 1]
            self.assertTrue(cfg_path.startswith(mgr.cache_dir))
            with open(cfg_path, "r", encoding="utf-8") as handle:
                sanitized = json.load(handle)
            self.assertEqual(
                sanitized["phoneme_id_map"],
                {"_": [0], "a": [14], "ɪ": [74]},
            )

            # Single-codepoint-only sidecar (v1.0.0) does not pass --config.
            with open(sidecar_path, "w", encoding="utf-8") as handle:
                json.dump(
                    {
                        "audio": {"sample_rate": 22050},
                        "phoneme_id_map": {"_": [0], "a": [14], "ɪ": [74]},
                    },
                    handle,
                )
            captured_cmds.clear()
            with patch(
                "jonibox.announcement_manager.shutil.which",
                side_effect=lambda name: "/opt/piper/piper" if name == "piper" else None,
            ), patch("jonibox.announcement_manager.subprocess.run", side_effect=fake_piper_ok):
                prepared_clean = mgr.prepare_tts_announcement(
                    text="Hallo!",
                    chime_enabled=False,
                    tts_engine="piper",
                    piper_model=model_path,
                )
            mgr.cleanup_files(prepared_clean.cleanup_paths)
            self.assertEqual(len(captured_cmds), 1)
            self.assertNotIn("--config", captured_cmds[0])


class TestPresetWavCachingAndCleanup(unittest.TestCase):
    """Tests for preset WAV caching, key invalidation, and cleanup preservation."""

    def test_preset_cache_hit_invalidation_and_state_machine_preservation(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            piper_dir = os.path.join(tmpdir, "piper")
            temp_dir = os.path.join(tmpdir, "ann_tmp")
            model_a = _create_dummy_onnx(piper_dir, "de_DE-thorsten-medium.onnx")
            model_b = _create_dummy_onnx(piper_dir, "de_DE-kerstin-low.onnx")
            mgr = AnnouncementManager(temp_dir=temp_dir, piper_dir=piper_dir)

            synth_calls = 0

            def fake_piper_run(cmd: list[str], **_kwargs: object) -> types.SimpleNamespace:
                nonlocal synth_calls
                synth_calls += 1
                out_idx = cmd.index("--output_file") + 1
                with open(cmd[out_idx], "wb") as handle:
                    handle.write(b"RIFF" + b"\x00" * 128)
                return types.SimpleNamespace(returncode=0, stderr="")

            with patch(
                "jonibox.announcement_manager.shutil.which",
                side_effect=lambda name: "/opt/piper/piper" if name == "piper" else None,
            ), patch("jonibox.announcement_manager.subprocess.run", side_effect=fake_piper_run):
                first = mgr.prepare_tts_announcement(
                    preset_id="essen",
                    tts_engine="auto",
                    piper_model=model_a,
                    piper_length_scale=1.0,
                )
                second = mgr.prepare_tts_announcement(
                    preset_id="essen",
                    tts_engine="auto",
                    piper_model=model_a,
                    piper_length_scale=1.0,
                )
                self.assertEqual(synth_calls, 1)
                self.assertEqual(first.audio_files, second.audio_files)
                self.assertEqual(first.cleanup_paths, [])
                self.assertEqual(second.cleanup_paths, [])
                cached_wav = first.audio_files[1]
                self.assertTrue(cached_wav.startswith(mgr.cache_dir))
                self.assertTrue(os.path.isfile(cached_wav))

                # Changing length_scale or model creates a separate cache entry.
                third = mgr.prepare_tts_announcement(
                    preset_id="essen",
                    tts_engine="auto",
                    piper_model=model_a,
                    piper_length_scale=0.8,
                )
                fourth = mgr.prepare_tts_announcement(
                    preset_id="essen",
                    tts_engine="auto",
                    piper_model=model_b,
                    piper_length_scale=1.0,
                )
                self.assertEqual(synth_calls, 3)
                self.assertNotEqual(third.audio_files[1], cached_wav)
                self.assertNotEqual(fourth.audio_files[1], cached_wav)

            # Neither AnnouncementManager.cleanup_files nor StateMachine._cleanup_announcement_files deletes cached presets.
            mgr.cleanup_files([cached_wav])
            StateMachine._cleanup_announcement_files([cached_wav])
            self.assertTrue(os.path.isfile(cached_wav))

            removed = mgr.clear_preset_cache()
            self.assertEqual(removed, 3)
            self.assertFalse(os.path.exists(cached_wav))


class TestPiperAPIAndUI(unittest.TestCase):
    """Tests for FastAPI /api/announce/* Piper integration, SettingsView, and setup_piper.sh."""

    def test_api_tts_and_presets_diagnostics(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            piper_dir = os.path.join(tmpdir, "piper")
            model_path = _create_dummy_onnx(piper_dir, "de_DE-thorsten-medium.onnx")
            cm = ConfigManager(config_path=os.path.join(tmpdir, "config.json"))
            cm.update(
                {
                    "announcement": {
                        "tts_engine": "auto",
                        "piper_model": model_path,
                        "piper_length_scale": 0.9,
                    }
                }
            )
            scanner = LibraryScanner(tmpdir)
            engine = MagicMock(spec=AudioEngine)
            engine.max_hardware_limit = 60
            engine.virtual_volume = 35.0
            ann_mgr = AnnouncementManager(
                temp_dir=os.path.join(tmpdir, "ann_tmp"),
                piper_dir=piper_dir,
            )
            sm = StateMachine(cm, scanner, engine, announcement_manager=ann_mgr)
            client = TestClient(create_app(cm, sm, scanner, announcement_manager=ann_mgr))

            def fake_piper_run(cmd: list[str], **_kwargs: object) -> types.SimpleNamespace:
                out_idx = cmd.index("--output_file") + 1
                with open(cmd[out_idx], "wb") as handle:
                    handle.write(b"RIFF" + b"\x00" * 64)
                return types.SimpleNamespace(returncode=0, stderr="")

            with patch(
                "jonibox.announcement_manager.shutil.which",
                side_effect=lambda name: "/opt/piper/piper" if name == "piper" else None,
            ), patch("jonibox.announcement_manager.subprocess.run", side_effect=fake_piper_run):
                presets_resp = client.get("/api/announce/presets")
                self.assertEqual(presets_resp.status_code, 200)
                tts_diag = presets_resp.json()["tts"]
                self.assertEqual(tts_diag["active_backend"], "piper")
                self.assertTrue(tts_diag["piper_model_found"])

                tts_resp = client.post(
                    "/api/announce/tts",
                    json={"text": "Abendessen!", "icon": "🍽️"},
                )
                self.assertEqual(tts_resp.status_code, 200)
                self.assertEqual(tts_resp.json()["tts_backend"], "piper")
                sm.dismiss_announcement()

            # Chime-only config returns "chime_only" in tts_backend.
            cm.update({"announcement": {"tts_engine": "chime_only"}})
            chime_resp = client.post("/api/announce/tts", json={"text": "Nur Gong"})
            self.assertEqual(chime_resp.status_code, 200)
            self.assertEqual(chime_resp.json()["tts_backend"], "chime_only")
            sm.dismiss_announcement()

    def test_settings_view_piper_controls_roundtrip(self) -> None:
        root = ctk.CTk()
        root.withdraw()
        self.addCleanup(lambda: _destroy_ctk_safely(root))
        view = SettingsView(root)
        cfg = JoniBoxConfig.from_dict(
            {
                "announcement": {
                    "tts_engine": "piper",
                    "piper_model": "/home/jonibox/assets/piper/de_DE-kerstin-low.onnx",
                    "piper_length_scale": 1.15,
                }
            }
        )
        view.load_from_config(cfg)
        payload = view.build_settings_payload()["announcement"]
        self.assertEqual(payload["tts_engine"], "piper")
        self.assertEqual(payload["piper_model"], "/home/jonibox/assets/piper/de_DE-kerstin-low.onnx")
        self.assertAlmostEqual(payload["piper_length_scale"], 1.15, places=2)

    def test_setup_piper_script_uses_lf_and_valid_bash_syntax(self) -> None:
        script_path = os.path.join(_PROJECT_ROOT, "scripts", "setup_piper.sh")
        self.assertTrue(os.path.isfile(script_path))
        with open(script_path, "rb") as handle:
            raw = handle.read()
        self.assertNotIn(b"\r\n", raw, "scripts/setup_piper.sh must use LF line endings.")
        text = raw.decode("utf-8")
        self.assertIn("piper_linux_aarch64.tar.gz", text)
        self.assertIn("piper_linux_armv7l.tar.gz", text)
        self.assertIn("de_DE-thorsten-medium", text)
        self.assertIn("de_DE-kerstin-low", text)
        self.assertIn("v1.0.0", text)
        self.assertIn("has_incompatible_phoneme_map", text)

        bash_exe = _find_posix_bash()
        if bash_exe:
            proc = subprocess.run(
                [bash_exe, "-n", "scripts/setup_piper.sh"],
                cwd=_PROJECT_ROOT,
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(proc.returncode, 0, f"bash -n failed: {proc.stderr}")


if __name__ == "__main__":
    unittest.main()
