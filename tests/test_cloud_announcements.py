"""Unit tests for Phase C4 Pi announcement commands (ANNOUNCE_TTS, ANNOUNCE_AUDIO, ANNOUNCE_DISMISS)."""

import json
import os
import tempfile
import unittest
from unittest.mock import MagicMock

import httpx

from jonibox.alarm_manager import AlarmManager
from jonibox.announcement_manager import AnnouncementManager, DEFAULT_VOICE_CAPTION
from jonibox.audio_engine import AudioEngine, PlaybackStatus
from jonibox.cloud.command_handler import CommandHandler
from jonibox.cloud.credentials import CredentialsStore, DeviceCredentials
from jonibox.cloud.protocol import (
    ACTION_ANNOUNCE_AUDIO,
    ACTION_ANNOUNCE_DISMISS,
    ACTION_ANNOUNCE_TTS,
    ACTION_STATUS_SNAPSHOT,
    TYPE_ACK,
    TYPE_COMMAND,
    CloudEnvelope,
)
from jonibox.config_manager import ConfigManager
from jonibox.library_scanner import LibraryScanner
from jonibox.state_machine import StateMachine


def _create_album(music_dir: str, folder: str, tag_id: str) -> None:
    album_dir = os.path.join(music_dir, folder)
    os.makedirs(album_dir, exist_ok=True)
    with open(os.path.join(album_dir, "01 - Lied.mp3"), "wb") as handle:
        handle.write(b"ID3music")
    with open(os.path.join(album_dir, "album.json"), "w", encoding="utf-8") as handle:
        json.dump(
            {
                "tag_id": tag_id,
                "titel": "Kinderlieder",
                "interpret": "Band",
                "audiobook": False,
            },
            handle,
        )


class TestCloudAnnouncementCommands(unittest.TestCase):
    """Verify ANNOUNCE_TTS, ANNOUNCE_AUDIO, ANNOUNCE_DISMISS, playback resume, and temp cleanup."""

    def _build_stack(self, tmpdir: str, transport: httpx.BaseTransport | None = None):
        music_dir = os.path.join(tmpdir, "music")
        os.makedirs(music_dir, exist_ok=True)
        announce_dir = os.path.join(tmpdir, "jonibox_announce")

        cm = ConfigManager(config_path=os.path.join(tmpdir, "config.json"))
        cm.update(
            {
                "cloud": {"server_url": "https://jonibox.test"},
                "announcement": {
                    "enabled": True,
                    "chime_enabled": True,
                    "tts_engine": "chime_only",
                    "display_hold_seconds": 3,
                },
            }
        )
        scanner = LibraryScanner(music_dir)
        engine = MagicMock(spec=AudioEngine)
        engine.max_hardware_limit = 60
        engine.virtual_volume = 30.0
        engine.set_virtual_volume.side_effect = lambda v, limit: round((v / 100.0) * limit, 1)
        engine.get_property.side_effect = lambda prop, default=None: (
            12.5 if prop == "time-pos" else (0 if prop == "playlist-pos" else default)
        )
        engine.poll_status.return_value = PlaybackStatus(
            time_pos=12.5,
            duration=120.0,
            playlist_pos=0,
            paused=False,
        )

        alarm_manager = AlarmManager(
            alarms_file=os.path.join(tmpdir, "alarms.json"),
            alarms_dir=os.path.join(tmpdir, "Alarms"),
        )
        announcement_manager = AnnouncementManager(temp_dir=announce_dir)
        sm = StateMachine(
            cm,
            scanner,
            engine,
            alarm_manager=alarm_manager,
            announcement_manager=announcement_manager,
        )

        events: list[tuple[str, dict]] = []

        def record_event(action: str, payload: dict) -> bool:
            events.append((action, payload))
            return True

        sm.set_cloud_event_sink(record_event)

        cred_store = CredentialsStore(path=os.path.join(tmpdir, "device_credentials.json"))
        cred_store.save(
            DeviceCredentials(
                device_id="dev-announce-1",
                device_token="jb_dev_token_123",
                server_url="https://jonibox.test",
            )
        )

        handler = CommandHandler(
            config_manager=cm,
            library_scanner=scanner,
            state_machine=sm,
            alarm_manager=alarm_manager,
            announcement_manager=announcement_manager,
            credentials_store=cred_store,
            event_sender=record_event,
            http_client_factory=(
                (lambda: httpx.Client(transport=transport))
                if transport is not None
                else None
            ),
        )
        return music_dir, announce_dir, cm, scanner, engine, sm, handler, events

    def test_announce_tts_preset_and_dismiss_interrupt_and_resume_playback(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            music_dir, _, _, scanner, engine, sm, handler, events = self._build_stack(tmpdir)
            _create_album(music_dir, "kinderlieder", "TAG123")
            scanner.scan()

            sm.on_tag_placed("TAG123", now=100.0)
            self.assertTrue(sm.is_playing)

            cmd = CloudEnvelope(
                id="cmd-tts-1",
                type=TYPE_COMMAND,
                action=ACTION_ANNOUNCE_TTS,
                payload={
                    "preset_id": "essen",
                    "text": "Essen ist fertig!",
                    "icon": "🍽️",
                    "resume_playback": True,
                },
            )
            ack = handler(cmd)
            self.assertEqual(ack.type, TYPE_ACK)
            self.assertTrue(ack.ok, ack.error)
            self.assertEqual(ack.reply_to, "cmd-tts-1")
            self.assertTrue(sm.is_announcement_active())
            self.assertEqual(sm.get_announcement_status()["text"], "Essen ist fertig!")
            self.assertEqual(sm.get_announcement_status()["icon"], "🍽️")
            self.assertTrue(any(act == ACTION_STATUS_SNAPSHOT for act, _ in events))

            # Dismiss immediately restores volume and resumes interrupted album playback.
            dismiss_ack = handler(
                CloudEnvelope(id="cmd-dis-1", type=TYPE_COMMAND, action=ACTION_ANNOUNCE_DISMISS)
            )
            self.assertTrue(dismiss_ack.ok)
            self.assertTrue(dismiss_ack.payload["dismissed"])
            self.assertFalse(sm.is_announcement_active())
            self.assertTrue(sm.is_playing)
            self.assertGreaterEqual(engine.load_album_files.call_count, 3)

    def test_announce_audio_downloads_with_bearer_auth_plays_and_cleans_temp_file(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            seen_requests: list[httpx.Request] = []

            def mock_http(request: httpx.Request) -> httpx.Response:
                seen_requests.append(request)
                return httpx.Response(
                    200,
                    content=b"OggSfake-voice-clip-bytes",
                    headers={
                        "Content-Type": "audio/ogg",
                        "Content-Disposition": 'attachment; filename="voice_clip.ogg"',
                    },
                )

            _, announce_dir, _, _, engine, sm, handler, events = self._build_stack(
                tmpdir,
                transport=httpx.MockTransport(mock_http),
            )

            cmd = CloudEnvelope(
                id="cmd-aud-1",
                type=TYPE_COMMAND,
                action=ACTION_ANNOUNCE_AUDIO,
                payload={
                    "blob_id": "0195a8f2-aaaa-7000-8000-000000000001",
                    "download_url": "/api/device/ephemeral/0195a8f2-aaaa-7000-8000-000000000001",
                    "text": "",
                    "icon": "🎙️",
                    "resume_playback": True,
                },
            )
            ack = handler(cmd)
            self.assertTrue(ack.ok, ack.error)
            self.assertEqual(len(seen_requests), 1)
            self.assertEqual(
                str(seen_requests[0].url),
                "https://jonibox.test/api/device/ephemeral/0195a8f2-aaaa-7000-8000-000000000001",
            )
            self.assertEqual(seen_requests[0].headers.get("Authorization"), "Bearer jb_dev_token_123")

            self.assertTrue(sm.is_announcement_active())
            self.assertEqual(sm.get_announcement_status()["text"], DEFAULT_VOICE_CAPTION)

            # Verify temporary voice file was staged in announce_dir.
            staged_files = [
                f for f in os.listdir(announce_dir) if f.startswith("voice_") and f.endswith(".ogg")
            ]
            self.assertEqual(len(staged_files), 1)

            # Simulate playback finishing and hold period expiring -> temp file cleaned up + snapshot emitted!
            engine.poll_status.return_value = PlaybackStatus(eof_reached=True, idle_active=True)
            events.clear()
            sm.update(now=1000.0)
            self.assertTrue(sm.is_announcement_active())
            self.assertEqual(sm.get_announcement_status()["phase"], "holding")
            self.assertTrue(any(act == ACTION_STATUS_SNAPSHOT for act, _ in events))

            events.clear()
            sm.update(now=1004.0)
            self.assertFalse(sm.is_announcement_active())
            self.assertTrue(any(act == ACTION_STATUS_SNAPSHOT for act, _ in events))
            remaining_voice = [f for f in os.listdir(announce_dir) if f.startswith("voice_")]
            self.assertEqual(remaining_voice, [])

    def test_announce_audio_rejects_foreign_host_and_disabled_setting(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            _, _, cm, _, _, _, handler, _ = self._build_stack(tmpdir)

            # Reject cross-origin URL so Bearer token is never leaked.
            foreign_ack = handler(
                CloudEnvelope(
                    id="cmd-foreign",
                    type=TYPE_COMMAND,
                    action=ACTION_ANNOUNCE_AUDIO,
                    payload={
                        "blob_id": "b1",
                        "download_url": "https://evil.example/api/device/ephemeral/b1",
                    },
                )
            )
            self.assertFalse(foreign_ack.ok)
            self.assertIn("different host", foreign_ack.error or "")

            # Reject when announcements are disabled in config.
            cm.update({"announcement": {"enabled": False}})
            disabled_ack = handler(
                CloudEnvelope(
                    id="cmd-disabled",
                    type=TYPE_COMMAND,
                    action=ACTION_ANNOUNCE_TTS,
                    payload={"text": "Hallo!"},
                )
            )
            self.assertFalse(disabled_ack.ok)
            self.assertIn("deaktiviert", disabled_ack.error or "")


if __name__ == "__main__":
    unittest.main()
