"""Tests for Milestone 11: Unified Mobile Parent PWA, Root CA onboarding, and HTTPS transport."""

import gc
import os
import tempfile
import unittest
from unittest.mock import MagicMock

import customtkinter as ctk
from fastapi.testclient import TestClient

from jonibox.alarm_manager import AlarmManager
from jonibox.api.server import create_app
from jonibox.audio_engine import AudioEngine
from jonibox.config_manager import ConfigManager
from jonibox.library_scanner import LibraryScanner
from jonibox.state_machine import StateMachine
from jonibox_manager.transport import LocalNetworkTransport
from jonibox_manager.ui.widgets.smartphone_announce_dialog import SmartphoneAnnounceDialog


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


class TestMobilePWAAndSetupRoutes(unittest.TestCase):
    """Tests for root PWA assets, Service Worker headers, traversal guards, and /setup."""

    def _build_client(self, tmpdir: str, ca_cert_path: str | None = None) -> TestClient:
        cm = ConfigManager(config_path=os.path.join(tmpdir, "config.json"))
        cm.update({"network": {"api_token": "parent-token"}})
        scanner = LibraryScanner(tmpdir)
        engine = MagicMock(spec=AudioEngine)
        engine.max_hardware_limit = 60
        engine.virtual_volume = 35.0
        alarm_mgr = AlarmManager(
            alarms_file=os.path.join(tmpdir, "alarms.json"),
            alarms_dir=os.path.join(tmpdir, "Alarms"),
        )
        sm = StateMachine(cm, scanner, engine, alarm_manager=alarm_mgr)
        app = create_app(
            cm,
            sm,
            scanner,
            alarm_manager=alarm_mgr,
            ca_cert_path=ca_cert_path,
        )
        return TestClient(app)

    def test_pwa_shell_manifest_sw_and_legacy_announce_removed(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            client = self._build_client(tmpdir)

            # Root PWA entry point and removed legacy /announce route.
            idx = client.get("/")
            self.assertEqual(idx.status_code, 200)
            self.assertIn("manifest.webmanifest", idx.text)
            self.assertIn("JoniBox Eltern-App", idx.text)
            self.assertEqual(client.get("/announce").status_code, 404)

            manifest = client.get("/manifest.webmanifest")
            self.assertEqual(manifest.status_code, 200)
            self.assertIn("application/manifest+json", manifest.headers["content-type"])
            m_json = manifest.json()
            self.assertEqual(m_json["start_url"], "/")
            self.assertEqual(m_json["scope"], "/")
            self.assertEqual(m_json["display"], "standalone")

            sw = client.get("/sw.js")
            self.assertEqual(sw.status_code, 200)
            self.assertEqual(sw.headers.get("service-worker-allowed"), "/")
            self.assertIn("CACHE_NAME", sw.text)

            for asset in (
                "/web/styles.css",
                "/web/api.js",
                "/web/app.js",
                "/web/views/home.js",
                "/web/views/announce.js",
                "/web/views/alarms.js",
                "/web/views/library.js",
                "/web/views/settings.js",
            ):
                resp = client.get(asset)
                self.assertEqual(resp.status_code, 200, msg=f"Missing asset {asset}")

            for icon in (
                "/web/icons/icon-192.png",
                "/web/icons/icon-512.png",
                "/web/icons/icon-512-maskable.png",
            ):
                resp = client.get(icon)
                self.assertEqual(resp.status_code, 200)
                self.assertTrue(resp.content.startswith(b"\x89PNG"))

            # Traversal attempts must be rejected.
            self.assertIn(client.get("/web/../config_manager.py").status_code, (400, 404))

    def test_setup_ca_onboarding_and_cert_download(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            missing_ca = os.path.join(tmpdir, "rootCA.crt")
            client = self._build_client(tmpdir, ca_cert_path=missing_ca)

            setup_page = client.get("/setup")
            self.assertEqual(setup_page.status_code, 200)
            self.assertIn("JoniBox Zertifikat laden", setup_page.text)
            self.assertFalse(client.get("/setup/status").json()["ca_available"])
            self.assertEqual(client.get("/setup/ca.crt").status_code, 404)

            # Once Root CA certificate exists, /setup/ca.crt serves it safely.
            with open(missing_ca, "wb") as handle:
                handle.write(b"-----BEGIN CERTIFICATE-----\nTEST\n-----END CERTIFICATE-----\n")
            self.assertTrue(client.get("/setup/status").json()["ca_available"])
            ca_resp = client.get("/setup/ca.crt")
            self.assertEqual(ca_resp.status_code, 200)
            self.assertIn("jonibox-rootCA.crt", ca_resp.headers.get("content-disposition", ""))
            self.assertIn(b"BEGIN CERTIFICATE", ca_resp.content)

            # Reject accidental .key path even if misconfigured.
            key_path = os.path.join(tmpdir, "rootCA.key")
            with open(key_path, "wb") as handle:
                handle.write(b"PRIVATE")
            key_client = self._build_client(tmpdir, ca_cert_path=key_path)
            self.assertEqual(key_client.get("/setup/ca.crt").status_code, 404)

    def test_setup_https_script_hardening_and_https_transport(self) -> None:
        repo_root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
        script_path = os.path.join(repo_root, "scripts", "setup_https.sh")
        self.assertTrue(os.path.isfile(script_path))
        with open(script_path, "r", encoding="utf-8") as handle:
            script = handle.read()

        self.assertIn("prime256v1", script)
        self.assertIn("-days 397", script)
        self.assertIn("DNS:jonibox.local", script)
        self.assertIn("jonibox-cert-renew.timer", script)
        self.assertIn("path /setup", script)

        transport = LocalNetworkTransport(
            host="jonibox.local",
            port=443,
            api_token="tok",
            use_https=True,
            ca_bundle_path="/etc/jonibox/certs/rootCA.crt",
        )
        self.assertEqual(transport.base_url, "https://jonibox.local")
        self.assertEqual(transport.get_webapp_url(), "https://jonibox.local/?token=tok")
        self.assertEqual(transport.get_setup_url(), "http://jonibox.local:443/setup")

        mock_sess = MagicMock()
        ok_resp = MagicMock(status_code=200, ok=True)
        ok_resp.json.return_value = {"status": "ok"}
        mock_sess.request.return_value = ok_resp
        transport._session = mock_sess
        transport.get_status()
        self.assertEqual(
            mock_sess.request.call_args.kwargs["verify"],
            "/etc/jonibox/certs/rootCA.crt",
        )
        transport.close()

        root = ctk.CTk()
        root.withdraw()
        self.addCleanup(lambda: _destroy_ctk_safely(root))
        dlg = SmartphoneAnnounceDialog(
            root,
            url="http://192.168.178.50:8080/?token=tok",
            https_url="https://jonibox.local/?token=tok",
            setup_url="http://192.168.178.50:8080/setup",
        )
        self.assertEqual(dlg.url, "https://jonibox.local/?token=tok")
        dlg._on_mode_changed("📜 Zertifikat (/setup)")
        self.assertEqual(dlg.url, "http://192.168.178.50:8080/setup")
        dlg.destroy()


if __name__ == "__main__":
    unittest.main()
