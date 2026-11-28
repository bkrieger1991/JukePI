"""Unit and integration tests for Phase S3: Pi bootstrap script, bundle script, and JONIBOX_HOME path resolution."""

import hashlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
import shutil
import subprocess
import sys
import tarfile
import tempfile
import threading
import unittest
from unittest.mock import patch

import jonibox.config_manager as config_manager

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


class TestShellScriptsFormattingAndSyntax(unittest.TestCase):
    """Verify LF line endings and bash syntax for setup/bootstrap shell scripts."""

    def test_bootstrap_and_bundle_scripts_use_lf_and_pass_bash_n(self) -> None:
        scripts = [
            os.path.join(REPO_ROOT, "scripts", "bootstrap-pi.sh"),
            os.path.join(REPO_ROOT, "scripts", "build_pi_bundle.sh"),
        ]
        bash_exe = _find_posix_bash()

        for script_path in scripts:
            self.assertTrue(os.path.isfile(script_path), f"Missing script: {script_path}")
            with open(script_path, "rb") as handle:
                raw = handle.read()
            self.assertNotIn(b"\r\n", raw, f"{script_path} must use strict LF line endings.")
            self.assertNotIn(b"\r", raw, f"{script_path} must not contain stray CR bytes.")
            text = raw.decode("utf-8")
            self.assertTrue(text.startswith("#!/usr/bin/env bash\n"))
            self.assertIn("set -euo pipefail", text)

            if bash_exe:
                rel = os.path.relpath(script_path, REPO_ROOT).replace("\\", "/")
                proc = subprocess.run(
                    [bash_exe, "-n", rel],
                    cwd=REPO_ROOT,
                    capture_output=True,
                    text=True,
                    check=False,
                )
                self.assertEqual(proc.returncode, 0, f"bash -n failed for {rel}: {proc.stderr}")


class TestBootstrapCliParsing(unittest.TestCase):
    """Verify CLI argument parsing and validation in scripts/bootstrap-pi.sh."""

    def test_parse_args_accepts_valid_flags_and_rejects_invalid_inputs(self) -> None:
        bash_exe = _find_posix_bash()
        if not bash_exe:
            self.skipTest("POSIX bash executable not available on this host.")

        script = r"""
set -euo pipefail
export JONIBOX_BOOTSTRAP_SOURCE_ONLY=1
source "./scripts/bootstrap-pi.sh"

parse_args --token jb_prov_abc123 --server https://box.example.com/ --skip-piper --piper-voice kerstin --no-reboot --user pi --dir /home/pi/
echo "TOKEN=$TOKEN"
echo "SERVER_URL=$SERVER_URL"
echo "SKIP_PIPER=$SKIP_PIPER"
echo "PIPER_VOICE=$PIPER_VOICE"
echo "NO_REBOOT=$NO_REBOOT"
echo "CLI_USER=$CLI_USER"
echo "CLI_DIR=$CLI_DIR"

# Verify defaults when optional flags omitted
parse_args --token jb_prov_xyz --server http://192.168.1.50:8080
echo "DEF_SKIP_PIPER=$SKIP_PIPER"
echo "DEF_VOICE=$PIPER_VOICE"
echo "DEF_NO_REBOOT=$NO_REBOOT"

# Verify invalid cases fail
if parse_args --server https://box.example.com 2>/dev/null; then exit 10; fi
if parse_args --token wrong_prefix --server https://box.example.com 2>/dev/null; then exit 11; fi
if parse_args --token jb_prov_abc --server ftp://box.example.com 2>/dev/null; then exit 12; fi
if parse_args --token jb_prov_abc --server https://box.example.com --piper-voice invalid 2>/dev/null; then exit 13; fi
if parse_args --token jb_prov_abc --server https://box.example.com --unknown-flag 2>/dev/null; then exit 14; fi
echo "INVALID_CHECKS=OK"
"""
        proc = subprocess.run(
            [bash_exe, "-c", script],
            cwd=REPO_ROOT,
            capture_output=True,
            text=True,
            check=False,
        )
        self.assertEqual(proc.returncode, 0, f"CLI parsing test failed:\n{proc.stderr}\n{proc.stdout}")

        parsed = dict(line.split("=", 1) for line in proc.stdout.strip().splitlines() if "=" in line)
        self.assertEqual(parsed.get("TOKEN"), "jb_prov_abc123")
        self.assertEqual(parsed.get("SERVER_URL"), "https://box.example.com")
        self.assertEqual(parsed.get("SKIP_PIPER"), "1")
        self.assertEqual(parsed.get("PIPER_VOICE"), "kerstin")
        self.assertEqual(parsed.get("NO_REBOOT"), "1")
        self.assertEqual(parsed.get("CLI_USER"), "pi")
        self.assertEqual(parsed.get("CLI_DIR"), "/home/pi/")
        self.assertEqual(parsed.get("DEF_SKIP_PIPER"), "0")
        self.assertEqual(parsed.get("DEF_VOICE"), "thorsten")
        self.assertEqual(parsed.get("DEF_NO_REBOOT"), "0")
        self.assertEqual(parsed.get("INVALID_CHECKS"), "OK")


class TestBootstrapHttpFlowWithMockServer(unittest.TestCase):
    """End-to-end test of validate -> bundle download + SHA-256 -> claim against a local mock server."""

    def test_validate_bundle_sha256_and_claim_flow(self) -> None:
        bash_exe = _find_posix_bash()
        if not bash_exe:
            self.skipTest("POSIX bash executable not available on this host.")

        with tempfile.TemporaryDirectory() as tmpdir:
            # Build a small valid tar.gz containing a marker file
            bundle_src_dir = os.path.join(tmpdir, "bundle_src")
            os.makedirs(bundle_src_dir, exist_ok=True)
            with open(os.path.join(bundle_src_dir, "hello.txt"), "w", encoding="utf-8", newline="\n") as f:
                f.write("jonibox-bundle-ok\n")

            bundle_path = os.path.join(tmpdir, "bundle.tar.gz")
            with tarfile.open(bundle_path, "w:gz") as tar:
                tar.add(os.path.join(bundle_src_dir, "hello.txt"), arcname="hello.txt")

            with open(bundle_path, "rb") as f:
                bundle_bytes = f.read()
            bundle_sha256 = hashlib.sha256(bundle_bytes).hexdigest()

            valid_token = "jb_prov_mock_secret_token_123"
            state = {
                "serve_corrupt_bundle": False,
                "validate_auth_headers": [],
                "bundle_auth_headers": [],
                "claim_auth_headers": [],
                "claim_payloads": [],
                "paths_seen": [],
            }

            class MockSetupHandler(BaseHTTPRequestHandler):
                def log_message(self, format: str, *args: object) -> None:  # noqa: A002
                    pass

                def do_POST(self) -> None:  # noqa: N802
                    state["paths_seen"].append(self.path)
                    auth = self.headers.get("Authorization", "")
                    if self.path == "/api/setup/validate":
                        state["validate_auth_headers"].append(auth)
                        if auth != f"Bearer {valid_token}":
                            self._send_json(401, {"error": "invalid_or_expired_token", "message": "Invalid"})
                            return
                        self._send_json(
                            200,
                            {
                                "valid": True,
                                "device_name": "Kinderzimmer",
                                "household_name": "Familie Test",
                                "server_url": f"http://127.0.0.1:{self.server.server_port}",
                                "expires_at": "2026-11-27T16:00:00Z",
                                "bundle_available": True,
                                "bundle_version": "3.1.0",
                                "bundle_sha256": bundle_sha256,
                                "bundle_size_bytes": len(bundle_bytes),
                            },
                        )
                        return

                    if self.path == "/api/setup/claim":
                        state["claim_auth_headers"].append(auth)
                        length = int(self.headers.get("Content-Length", "0"))
                        raw_body = self.rfile.read(length) if length > 0 else b"{}"
                        state["claim_payloads"].append(json.loads(raw_body.decode("utf-8")))
                        if auth != f"Bearer {valid_token}":
                            self._send_json(401, {"error": "invalid_or_expired_token", "message": "Invalid"})
                            return
                        self._send_json(
                            200,
                            {
                                "device_id": "0195a901-0000-7000-8000-000000000001",
                                "device_name": "Kinderzimmer",
                                "device_token": "jb_dev_issued_mock_token_999",
                                "server_url": f"http://127.0.0.1:{self.server.server_port}",
                            },
                        )
                        return

                    self._send_json(404, {"error": "not_found"})

                def do_GET(self) -> None:  # noqa: N802
                    state["paths_seen"].append(self.path)
                    auth = self.headers.get("Authorization", "")
                    if self.path == "/api/setup/bundle.tar.gz":
                        state["bundle_auth_headers"].append(auth)
                        if auth != f"Bearer {valid_token}":
                            self._send_json(401, {"error": "unauthorized"})
                            return
                        payload = b"corrupted-data" if state["serve_corrupt_bundle"] else bundle_bytes
                        self.send_response(200)
                        self.send_header("Content-Type", "application/gzip")
                        self.send_header("Content-Length", str(len(payload)))
                        self.end_headers()
                        self.wfile.write(payload)
                        return
                    self._send_json(404, {"error": "not_found"})

                def _send_json(self, code: int, data: dict) -> None:
                    encoded = json.dumps(data).encode("utf-8")
                    self.send_response(code)
                    self.send_header("Content-Type", "application/json")
                    self.send_header("Content-Length", str(len(encoded)))
                    self.end_headers()
                    self.wfile.write(encoded)

            server = ThreadingHTTPServer(("127.0.0.1", 0), MockSetupHandler)
            server_thread = threading.Thread(target=server.serve_forever, daemon=True)
            server_thread.start()

            try:
                server_url = f"http://127.0.0.1:{server.server_port}"
                target_dir = os.path.join(tmpdir, "install_target")
                os.makedirs(target_dir, exist_ok=True)
                # Copy jonibox package into target_dir so claim_device_token imports credentials & cloud_client from TARGET_DIR
                shutil.copytree(
                    os.path.join(REPO_ROOT, "jonibox"),
                    os.path.join(target_dir, "jonibox"),
                    ignore=shutil.ignore_patterns("__pycache__", "*.pyc", "*.pyo"),
                )

                work_dir = os.path.join(tmpdir, "work")
                os.makedirs(work_dir, exist_ok=True)

                bash_script = r"""
set -euo pipefail
MOCK_SERVER_URL="$1"
VALID_TOKEN="$2"
WORK_DIR="$3"
MOCK_TARGET_DIR="$4"
PY_BIN="$5"

if command -v cygpath >/dev/null 2>&1; then
  WORK_DIR="$(cygpath -u "$WORK_DIR")"
  MOCK_TARGET_DIR="$(cygpath -u "$MOCK_TARGET_DIR")"
  PY_BIN="$(cygpath -u "$PY_BIN")"
fi
mkdir -p "$WORK_DIR/bin"
cat > "$WORK_DIR/bin/python3" <<SHIM
#!/usr/bin/env bash
exec "$PY_BIN" "\$@"
SHIM
chmod +x "$WORK_DIR/bin/python3"
export PATH="$WORK_DIR/bin:$PATH"

export JONIBOX_BOOTSTRAP_SOURCE_ONLY=1
export JONIBOX_NO_SUDO=1
export JONIBOX_HARDWARE_ID="rpi-mock-serial-42"
source "./scripts/bootstrap-pi.sh"

# 1. Invalid token fails fast during validate
TOKEN="jb_prov_wrong"
SERVER_URL="$MOCK_SERVER_URL"
if validate_provisioning_token "$WORK_DIR" 2>/dev/null; then
  echo "Expected 401 failure for invalid token" >&2
  exit 20
fi

# 2. Valid token validates successfully
TOKEN="$VALID_TOKEN"
validate_provisioning_token "$WORK_DIR"
echo "VALIDATED_DEVICE=$VALIDATED_DEVICE_NAME"
echo "VALIDATED_HOUSEHOLD=$VALIDATED_HOUSEHOLD_NAME"

# 3. Bundle download + SHA-256 verification + extraction succeeds
download_and_verify_bundle "$WORK_DIR"
echo "EXTRACTED_MARKER=$(cat "$WORK_DIR/stage/hello.txt")"

# 4. Claim device token and write device_credentials.json
TARGET_USER="$(id -un)"
TARGET_GROUP="$(id -gn 2>/dev/null || echo users)"
TARGET_DIR="$MOCK_TARGET_DIR"
claim_device_token "$WORK_DIR"
echo "CLAIMED_ID=$CLAIMED_DEVICE_ID"
"""
                proc = subprocess.run(
                    [bash_exe, "-c", bash_script, "runner", server_url, valid_token, work_dir, target_dir, sys.executable],
                    cwd=REPO_ROOT,
                    capture_output=True,
                    text=True,
                    check=False,
                )
                self.assertEqual(proc.returncode, 0, f"Mock HTTP flow failed:\n{proc.stderr}\n{proc.stdout}")

                out = dict(line.split("=", 1) for line in proc.stdout.strip().splitlines() if "=" in line)
                self.assertEqual(out.get("VALIDATED_DEVICE"), "Kinderzimmer")
                self.assertEqual(out.get("VALIDATED_HOUSEHOLD"), "Familie Test")
                self.assertEqual(out.get("EXTRACTED_MARKER"), "jonibox-bundle-ok")
                self.assertEqual(out.get("CLAIMED_ID"), "0195a901-0000-7000-8000-000000000001")

                # Verify tokens were sent ONLY via Authorization header, never in URL query strings
                for path in state["paths_seen"]:
                    self.assertNotIn("?", path, f"Token must never be passed in query params: {path}")
                    self.assertNotIn(valid_token, path)

                self.assertEqual(len(state["claim_payloads"]), 1)
                self.assertEqual(state["claim_payloads"][0]["hardware_id"], "rpi-mock-serial-42")
                self.assertTrue(bool(state["claim_payloads"][0]["software_version"]))

                # Verify device_credentials.json written with expected schema
                creds_file = os.path.join(target_dir, "device_credentials.json")
                self.assertTrue(os.path.isfile(creds_file))
                with open(creds_file, "r", encoding="utf-8") as handle:
                    creds = json.load(handle)
                self.assertEqual(creds["device_id"], "0195a901-0000-7000-8000-000000000001")
                self.assertEqual(creds["device_token"], "jb_dev_issued_mock_token_999")
                self.assertEqual(creds["server_url"], server_url)
                self.assertTrue(bool(creds.get("paired_at")))

                # 5. Corrupted bundle triggers SHA-256 mismatch failure
                state["serve_corrupt_bundle"] = True
                work_dir_corrupt = os.path.join(tmpdir, "work_corrupt")
                os.makedirs(work_dir_corrupt, exist_ok=True)
                corrupt_script = r"""
set -euo pipefail
MOCK_SERVER_URL="$1"
VALID_TOKEN="$2"
WORK_DIR="$3"
PY_BIN="$4"
if command -v cygpath >/dev/null 2>&1; then
  WORK_DIR="$(cygpath -u "$WORK_DIR")"
  PY_BIN="$(cygpath -u "$PY_BIN")"
fi
python3() { "$PY_BIN" "$@"; }
export -f python3

export JONIBOX_BOOTSTRAP_SOURCE_ONLY=1
source "./scripts/bootstrap-pi.sh"
SERVER_URL="$MOCK_SERVER_URL"
TOKEN="$VALID_TOKEN"
validate_provisioning_token "$WORK_DIR"
download_and_verify_bundle "$WORK_DIR"
"""
                corrupt_proc = subprocess.run(
                    [bash_exe, "-c", corrupt_script, "runner", server_url, valid_token, work_dir_corrupt, sys.executable],
                    cwd=REPO_ROOT,
                    capture_output=True,
                    text=True,
                    check=False,
                )
                self.assertNotEqual(corrupt_proc.returncode, 0)
                self.assertIn("SHA-256 checksum mismatch", corrupt_proc.stderr)
            finally:
                server.shutdown()
                server.server_close()


class TestJoniboxHomePathResolution(unittest.TestCase):
    """Verify JONIBOX_HOME and non-'jonibox' user installation path resolution in config_manager.py."""

    def test_jonibox_home_env_takes_precedence_for_all_resolvers(self) -> None:
        with tempfile.TemporaryDirectory() as fake_home:
            os.makedirs(os.path.join(fake_home, "music"), exist_ok=True)
            env_patch = {
                "JONIBOX_HOME": fake_home,
                "JONIBOX_CONFIG_PATH": "",
                "JONIBOX_MUSIC_DIR": "",
                "JONIBOX_ALARMS_DIR": "",
                "JONIBOX_ALARMS_FILE": "",
                "JONIBOX_CREDENTIALS_PATH": "",
                "JONIBOX_PIPER_DIR": "",
            }
            with patch.dict(os.environ, env_patch, clear=False):
                self.assertEqual(config_manager.resolve_jonibox_home(), fake_home)
                self.assertEqual(config_manager.resolve_config_path(), os.path.join(fake_home, "config.json"))
                self.assertEqual(config_manager.resolve_music_dir(), os.path.join(fake_home, "music"))
                self.assertEqual(config_manager.resolve_alarms_dir(), os.path.join(fake_home, "Alarms"))
                self.assertEqual(config_manager.resolve_alarms_file(), os.path.join(fake_home, "alarms.json"))
                self.assertEqual(
                    config_manager.resolve_credentials_path(),
                    os.path.join(fake_home, "device_credentials.json"),
                )
                self.assertEqual(
                    config_manager.resolve_piper_dir(),
                    os.path.join(fake_home, "assets", "piper"),
                )
                day_paths = config_manager.resolve_day_mascot_paths()
                self.assertEqual(day_paths[0], os.path.join(fake_home, "music", "idle_mascot_day.jpg"))

    def test_repo_root_with_config_takes_precedence_over_legacy_home_jonibox(self) -> None:
        with tempfile.TemporaryDirectory() as fake_pi_dir:
            with open(os.path.join(fake_pi_dir, "config.json"), "w", encoding="utf-8") as handle:
                handle.write("{}\n")

            env_patch = {
                "JONIBOX_HOME": "",
                "JONIBOX_CONFIG_PATH": "",
                "JONIBOX_CREDENTIALS_PATH": "",
                "JONIBOX_PIPER_DIR": "",
            }
            with patch.dict(os.environ, env_patch, clear=False), patch.object(
                config_manager, "_REPO_ROOT", fake_pi_dir
            ), patch.object(
                config_manager.os.path,
                "isdir",
                side_effect=lambda p: True if p == "/home/jonibox" else os.path.isdir.__wrapped__(p) if hasattr(os.path.isdir, "__wrapped__") else True,
            ):
                self.assertEqual(config_manager.resolve_jonibox_home(), fake_pi_dir)
                self.assertEqual(config_manager.resolve_config_path(), os.path.join(fake_pi_dir, "config.json"))
                self.assertEqual(
                    config_manager.resolve_credentials_path(),
                    os.path.join(fake_pi_dir, "device_credentials.json"),
                )
                self.assertEqual(
                    config_manager.resolve_piper_dir(),
                    os.path.join(fake_pi_dir, "assets", "piper"),
                )

    def test_specific_env_override_still_wins_over_jonibox_home(self) -> None:
        with tempfile.TemporaryDirectory() as fake_home:
            custom_cfg = os.path.join(fake_home, "custom.json")
            with patch.dict(
                os.environ,
                {"JONIBOX_HOME": fake_home, "JONIBOX_CONFIG_PATH": custom_cfg},
                clear=False,
            ):
                self.assertEqual(config_manager.resolve_config_path(), custom_cfg)


if __name__ == "__main__":
    unittest.main()
