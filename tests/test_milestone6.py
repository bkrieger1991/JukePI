"""Unit and integration tests for JukePI Milestone 6 (Appliance Polish & Kiosk Deployment)."""

import os
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import MagicMock, patch

from PIL import Image

from jukepi.audio_engine import AudioEngine
from jukepi.config_manager import ConfigManager
from jukepi.library_scanner import LibraryScanner
from jukepi.state_machine import StateMachine

REPO_ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))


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


def _build_fake_pygame() -> MagicMock:
    """Create a lightweight fake pygame module for headless UIRenderer testing."""
    fake_pg = MagicMock()
    fake_pg.FULLSCREEN = 1
    fake_pg.NOFRAME = 2
    fake_pg.Surface = object
    fake_pg.font.Font = object
    fake_pg.event.Event = object
    fake_pg.display.set_mode.return_value = MagicMock()
    splash_surf = MagicMock()
    splash_surf.get_size.return_value = (800, 480)
    fake_pg.image.load.return_value = splash_surf
    fake_pg.transform.smoothscale.return_value = MagicMock()
    return fake_pg


class TestInstallScriptAndKioskConfig(unittest.TestCase):
    """Tests for jukepi-install.sh formatting, Milestone 6 directives, and bash idempotency."""

    def setUp(self) -> None:
        self.install_path = os.path.join(REPO_ROOT, "jukepi-install.sh")
        with open(self.install_path, "rb") as handle:
            self.raw_bytes = handle.read()
        self.text = self.raw_bytes.decode("utf-8")

    def test_install_script_exists_and_uses_unix_lf(self) -> None:
        self.assertTrue(os.path.isfile(self.install_path))
        self.assertNotIn(b"\r\n", self.raw_bytes, "jukepi-install.sh must use LF line endings.")
        self.assertTrue(self.text.startswith("#!/usr/bin/env bash\n"))

        bash_exe = _find_posix_bash()
        if bash_exe:
            proc = subprocess.run(
                [bash_exe, "-n", "jukepi-install.sh"],
                cwd=REPO_ROOT,
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(proc.returncode, 0, f"bash -n failed: {proc.stderr}")

    def test_install_script_contains_milestone6_and_idempotency_directives(self) -> None:
        required_tokens = [
            "--kiosk-only",
            "--skip-packages",
            "--force-packages",
            "--no-restart",
            "write_file_if_changed",
            "ensure_boot_dtparam",
            "ensure_boot_kv",
            "ensure_silent_cmdline",
            "ensure_wayfire_kiosk_config",
            "disable_splash",
            "avoid_warnings",
            "console=tty3",
            "quiet",
            "splash",
            "loglevel=3",
            "logo.nologo",
            "vt.global_cursor_default=0",
            "plymouth.ignore-serial-consoles",
            "getty@tty1.service",
            "/usr/share/plymouth/themes/jukepi",
            "jukepi.plymouth",
            "jukepi.script",
            "plymouth-set-default-theme -R jukepi",
            "jukepi_splash",
            "show_trash=0",
            "show_mounts=0",
            "autostart_wf_shell = false",
            "autostart0 = true",
            "/etc/sudoers.d/jukepi",
            "visudo -cf",
            "ExecStartPre=-/usr/bin/pkill -f wf-panel-pi",
            "ExecStartPre=-/usr/bin/pkill -f lxpanel",
            "websockets",
            "segno",
            "httpx",
            "\"cloud\"",
            "\"server_url\"",
            "JUKEPI_CLOUD_URL",
            "JUKEPI_DEVICE_NAME",
            "JUKEPI_REBOOT_MARKER",
            "Environment=JUKEPI_HOME=${JUKEPI_DIR}",
            "apply_jukepi_config_overrides",
            "write_reboot_marker",
            "raspi-config nonint do_boot_behaviour B4",
        ]
        for token in required_tokens:
            self.assertIn(token, self.text, f"Missing expected directive: {token}")

        forbidden_legacy_tokens = [
            "fastapi",
            "uvicorn",
            "python-multipart",
            "setup_https.sh",
            "setup_smb.sh",
            "ensure_samba_musik_config",
            "smbpasswd",
            "/etc/samba/smb.conf",
            "\"api_port\"",
        ]
        for forbidden in forbidden_legacy_tokens:
            self.assertNotIn(forbidden, self.text, f"Legacy directive must be removed: {forbidden}")

    def test_bash_helpers_are_idempotent_on_repeated_runs(self) -> None:
        bash_exe = _find_posix_bash()
        if not bash_exe:
            self.skipTest("POSIX bash executable not available on this host.")

        with tempfile.TemporaryDirectory() as tmpdir:
            boot_cfg = os.path.join(tmpdir, "config.txt")
            with open(boot_cfg, "w", encoding="utf-8", newline="\n") as handle:
                handle.write("# Initial config\n#dtparam=spi=off\ndisable_splash=0\n")

            cmdline_cfg = os.path.join(tmpdir, "cmdline.txt")
            with open(cmdline_cfg, "w", encoding="utf-8", newline="\n") as handle:
                handle.write("console=serial0,115200 console=tty1 root=PARTUUID=abcd loglevel=4 rootwait\n")

            wayfire_ini = os.path.join(tmpdir, "wayfire.ini")
            with open(wayfire_ini, "w", encoding="utf-8", newline="\n") as handle:
                handle.write(
                    "[input]\n"
                    "xkb_layout = de\n\n"
                    "[autostart]\n"
                    "autostart0 = wfrespawn wf-panel-pi\n"
                    "autostart1 = wfrespawn pcmanfm --desktop --profile LXDE-pi\n"
                )

            managed_file = os.path.join(tmpdir, "managed.conf")

            bash_script = r"""
set -euo pipefail
WORK_DIR="$1"
if command -v cygpath >/dev/null 2>&1; then
  WORK_DIR="$(cygpath -u "$WORK_DIR")"
fi
export JUKEPI_SOURCE_HELPERS_ONLY=1
export JUKEPI_NO_SUDO=1
export MSYS2_ENV_CONV_EXCL=JB_DIR
source "./jukepi-install.sh"

NEEDS_REBOOT=0
ensure_boot_dtparam "$WORK_DIR/config.txt" "spi" "on"
ensure_boot_dtparam "$WORK_DIR/config.txt" "audio" "on"
ensure_boot_kv "$WORK_DIR/config.txt" "disable_splash" "1"
ensure_boot_kv "$WORK_DIR/config.txt" "avoid_warnings" "1"
echo "BOOT_RUN1_REBOOT=$NEEDS_REBOOT"

NEEDS_REBOOT=0
ensure_boot_dtparam "$WORK_DIR/config.txt" "spi" "on"
ensure_boot_dtparam "$WORK_DIR/config.txt" "audio" "on"
ensure_boot_kv "$WORK_DIR/config.txt" "disable_splash" "1"
ensure_boot_kv "$WORK_DIR/config.txt" "avoid_warnings" "1"
echo "BOOT_RUN2_REBOOT=$NEEDS_REBOOT"

NEEDS_REBOOT=0
ensure_silent_cmdline "$WORK_DIR/cmdline.txt"
echo "CMD_RUN1_REBOOT=$NEEDS_REBOOT"

NEEDS_REBOOT=0
ensure_silent_cmdline "$WORK_DIR/cmdline.txt"
echo "CMD_RUN2_REBOOT=$NEEDS_REBOOT"

write_file_if_changed "$WORK_DIR/managed.conf" "0644" "" <<'EOF'
key=value
EOF
echo "WRITE_RUN1=$FILE_WAS_UPDATED"

write_file_if_changed "$WORK_DIR/managed.conf" "0644" "" <<'EOF'
key=value
EOF
echo "WRITE_RUN2=$FILE_WAS_UPDATED"

write_file_if_changed "$WORK_DIR/managed.conf" "0644" "" <<'EOF'
key=changed
EOF
echo "WRITE_RUN3=$FILE_WAS_UPDATED"

ensure_wayfire_kiosk_config "$WORK_DIR/wayfire.ini" ""
echo "WAYFIRE_RUN1=$FILE_WAS_UPDATED"
ensure_wayfire_kiosk_config "$WORK_DIR/wayfire.ini" ""
echo "WAYFIRE_RUN2=$FILE_WAS_UPDATED"
"""
            proc = subprocess.run(
                [bash_exe, "-c", bash_script, "test_runner", tmpdir],
                cwd=REPO_ROOT,
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(proc.returncode, 0, f"Bash helper test failed:\n{proc.stderr}\n{proc.stdout}")

            output_lines = dict(
                line.split("=", 1) for line in proc.stdout.strip().splitlines() if "=" in line
            )
            self.assertEqual(output_lines.get("BOOT_RUN1_REBOOT"), "1")
            self.assertEqual(output_lines.get("BOOT_RUN2_REBOOT"), "0")
            self.assertEqual(output_lines.get("CMD_RUN1_REBOOT"), "1")
            self.assertEqual(output_lines.get("CMD_RUN2_REBOOT"), "0")
            self.assertEqual(output_lines.get("WRITE_RUN1"), "1")
            self.assertEqual(output_lines.get("WRITE_RUN2"), "0")
            self.assertEqual(output_lines.get("WRITE_RUN3"), "1")
            self.assertEqual(output_lines.get("WAYFIRE_RUN1"), "1")
            self.assertEqual(output_lines.get("WAYFIRE_RUN2"), "0")

            # Verify backup preservation and modified config.txt content
            with open(boot_cfg + ".bak.jukepi", "r", encoding="utf-8") as handle:
                self.assertIn("#dtparam=spi=off", handle.read())
            with open(boot_cfg, "r", encoding="utf-8") as handle:
                boot_text = handle.read()
            self.assertIn("dtparam=spi=on", boot_text)
            self.assertIn("dtparam=audio=on", boot_text)
            self.assertIn("disable_splash=1", boot_text)
            self.assertIn("avoid_warnings=1", boot_text)
            self.assertNotIn("disable_splash=0", boot_text)

            # Verify single-line preservation and token normalization in cmdline.txt
            with open(cmdline_cfg + ".bak.jukepi", "r", encoding="utf-8") as handle:
                self.assertIn("console=tty1", handle.read())
            with open(cmdline_cfg, "r", encoding="utf-8") as handle:
                cmdline_lines = handle.read().splitlines()
            self.assertEqual(len(cmdline_lines), 1)
            tokens = cmdline_lines[0].split()
            self.assertIn("console=serial0,115200", tokens)
            self.assertIn("console=tty3", tokens)
            self.assertNotIn("console=tty1", tokens)
            self.assertIn("loglevel=3", tokens)
            self.assertNotIn("loglevel=4", tokens)
            for expected in ("quiet", "splash", "logo.nologo", "vt.global_cursor_default=0", "plymouth.ignore-serial-consoles"):
                self.assertEqual(tokens.count(expected), 1)

            # Verify Wayfire existing section preservation and panel override
            with open(wayfire_ini, "r", encoding="utf-8") as handle:
                wf_text = handle.read()
            self.assertIn("[input]", wf_text)
            self.assertIn("xkb_layout = de", wf_text)
            self.assertIn("autostart_wf_shell = false", wf_text)
            self.assertIn("autostart0 = true", wf_text)
            self.assertIn("autostart1 = wfrespawn pcmanfm --desktop --profile LXDE-pi", wf_text)
            self.assertNotIn("wf-panel-pi", wf_text)

            # Verify managed file final content
            with open(managed_file, "r", encoding="utf-8") as handle:
                self.assertEqual(handle.read().strip(), "key=changed")

    def test_config_overrides_and_reboot_marker_helpers(self) -> None:
        bash_exe = _find_posix_bash()
        if not bash_exe:
            self.skipTest("POSIX bash executable not available on this host.")

        import json

        with tempfile.TemporaryDirectory() as tmpdir:
            new_cfg = os.path.join(tmpdir, "new_config.json")
            existing_cfg = os.path.join(tmpdir, "existing_config.json")
            marker_yes = os.path.join(tmpdir, "marker_yes")
            marker_no = os.path.join(tmpdir, "marker_no")

            base_payload = {
                "version": 1,
                "device_name": "JukePI",
                "volume": {"max_hardware_limit": 55, "current_virtual_volume": 30, "startup_volume": 25},
                "cloud": {"server_url": "https://jukepi.example.com", "heartbeat_interval_seconds": 45},
                "announcement": {
                    "enabled": True,
                    "piper_model": "/home/jukepi/assets/piper/de_DE-thorsten-medium.onnx",
                },
            }
            for cfg_path in (new_cfg, existing_cfg):
                with open(cfg_path, "w", encoding="utf-8", newline="\n") as handle:
                    json.dump(base_payload, handle, indent=2)

            python_exe = sys.executable
            bash_script = r"""
set -euo pipefail
WORK_DIR="$1"
PY_BIN="$2"
if command -v cygpath >/dev/null 2>&1; then
  WORK_DIR="$(cygpath -u "$WORK_DIR")"
  PY_BIN="$(cygpath -u "$PY_BIN")"
fi
python3() { "$PY_BIN" "$@"; }
export -f python3

export JUKEPI_SOURCE_HELPERS_ONLY=1
export JUKEPI_NO_SUDO=1
export MSYS2_ENV_CONV_EXCL=JB_DIR
source "./jukepi-install.sh"

apply_jukepi_config_overrides "$WORK_DIR/new_config.json" "https://box.home.tld/" "Kinderzimmer" "/home/pi" "1"
apply_jukepi_config_overrides "$WORK_DIR/existing_config.json" "https://box.home.tld/" "Wohnzimmer" "/home/pi" "0"

write_reboot_marker "$WORK_DIR/marker_yes" "1"
write_reboot_marker "$WORK_DIR/marker_no" "0"
"""
            proc = subprocess.run(
                [bash_exe, "-c", bash_script, "test_runner", tmpdir, python_exe],
                cwd=REPO_ROOT,
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(proc.returncode, 0, f"Helper test failed:\n{proc.stderr}\n{proc.stdout}")

            with open(new_cfg, "r", encoding="utf-8") as handle:
                new_data = json.load(handle)
            self.assertEqual(new_data["device_name"], "Kinderzimmer")
            self.assertEqual(new_data["cloud"]["server_url"], "https://box.home.tld")
            self.assertEqual(new_data["cloud"]["heartbeat_interval_seconds"], 45)
            self.assertEqual(new_data["volume"]["max_hardware_limit"], 55)
            self.assertEqual(
                new_data["announcement"]["piper_model"],
                "/home/pi/assets/piper/de_DE-thorsten-medium.onnx",
            )

            with open(existing_cfg, "r", encoding="utf-8") as handle:
                existing_data = json.load(handle)
            self.assertEqual(existing_data["device_name"], "Wohnzimmer")
            self.assertEqual(existing_data["cloud"]["server_url"], "https://box.home.tld")
            self.assertEqual(existing_data["volume"]["max_hardware_limit"], 55)
            # Existing config preserves its original piper_model when is_new=0
            self.assertEqual(
                existing_data["announcement"]["piper_model"],
                "/home/jukepi/assets/piper/de_DE-thorsten-medium.onnx",
            )

            self.assertTrue(os.path.isfile(marker_yes))
            self.assertFalse(os.path.exists(marker_no))


class TestDeployScriptIntegration(unittest.TestCase):
    """Tests for deploy.ps1 Milestone 6 provisioning parameters."""

    def test_deploy_ps1_exposes_provision_and_kiosk_only_flags(self) -> None:
        deploy_path = os.path.join(REPO_ROOT, "deploy.ps1")
        with open(deploy_path, "r", encoding="utf-8") as handle:
            content = handle.read()

        self.assertIn('[Alias("RunInstall")]', content)
        self.assertIn("[switch]$Provision", content)
        self.assertIn("[switch]$KioskOnly", content)
        self.assertIn("[string]$TargetHost", content)
        self.assertIn("[string]$CloudServerUrl", content)
        self.assertIn("[switch]$Unpair", content)
        self.assertIn("jukepi-install.sh", content)
        self.assertIn("--kiosk-only", content)
        self.assertIn("--no-restart", content)


class TestSplashAssetAndRenderer(unittest.TestCase):
    """Tests for splash graphic integrity and UIRenderer startup splash rendering."""

    def test_splash_image_exists_and_is_valid_png(self) -> None:
        splash_path = os.path.join(REPO_ROOT, "assets", "jukepi_splash.png")
        self.assertTrue(os.path.isfile(splash_path))
        with Image.open(splash_path) as img:
            self.assertEqual(img.format, "PNG")
            self.assertEqual(img.size, (800, 480))

    def test_renderer_initializes_and_renders_initial_splash(self) -> None:
        fake_pg = _build_fake_pygame()
        with patch.dict(sys.modules, {"pygame": fake_pg}):
            from jukepi.ui.renderer import UIRenderer, resolve_splash_path

            resolved = resolve_splash_path()
            self.assertIsNotNone(resolved)
            self.assertTrue(os.path.isfile(resolved or ""))

            with tempfile.TemporaryDirectory() as tmpdir:
                cfg = ConfigManager(config_path=os.path.join(tmpdir, "cfg.json"))
                scanner = LibraryScanner(music_dir=tmpdir)
                audio = MagicMock(spec=AudioEngine)
                sm = StateMachine(cfg, scanner, audio)

                # Test exact-size splash blit and immediate flip
                renderer = UIRenderer(sm, fullscreen=False, splash_path=resolved)
                renderer.initialize()
                fake_pg.image.load.assert_called_once_with(resolved)
                renderer._screen.blit.assert_called_once()
                self.assertEqual(renderer._screen.blit.call_args[0][1], (0, 0))
                fake_pg.display.flip.assert_called_once()

                # Test scaling branch when splash surface differs from 800x480
                fake_pg.reset_mock()
                large_surf = MagicMock()
                large_surf.get_size.return_value = (1280, 720)
                fake_pg.image.load.return_value = large_surf
                renderer_scaled = UIRenderer(sm, fullscreen=False, splash_path=resolved)
                renderer_scaled.initialize()
                fake_pg.transform.smoothscale.assert_called_once_with(large_surf, (800, 480))
                fake_pg.display.flip.assert_called_once()

                # Test graceful fallback when splash file does not exist
                fake_pg.reset_mock()
                renderer_missing = UIRenderer(
                    sm,
                    fullscreen=False,
                    splash_path=os.path.join(tmpdir, "does_not_exist.png"),
                )
                renderer_missing.initialize()
                fake_pg.image.load.assert_not_called()
                fake_pg.display.flip.assert_called_once()


class TestDocumentationCompleteness(unittest.TestCase):
    """Tests ensuring INSTALL.md and PROJECT.md reflect Milestone 6 completion."""

    def test_install_md_and_project_md_updated_for_milestone6(self) -> None:
        with open(os.path.join(REPO_ROOT, "INSTALL.md"), "r", encoding="utf-8") as handle:
            install_md = handle.read()
        for snippet in (
            "--kiosk-only",
            "-Provision",
            "disable_splash=1",
            "plymouth-set-default-theme",
            "jukepi_splash",
            "Appliance Verification Checklist",
        ):
            self.assertIn(snippet, install_md)

        with open(os.path.join(REPO_ROOT, "PROJECT.md"), "r", encoding="utf-8") as handle:
            project_md = handle.read()
        for snippet in (
            "jukepi-install.sh",
            "Plymouth",
            "jukepi.service",
            "SDL_AUDIODRIVER=dummy",
        ):
            self.assertIn(snippet, project_md)


if __name__ == "__main__":
    unittest.main()
