"""Unit and integration tests for Milestone 12: Library Editor & Smartphone PWA NFC Tagging."""

import io
import json
import os
import re
import tempfile
import time
import unittest
from unittest.mock import MagicMock

from PIL import Image

from jonibox.audio_engine import AudioEngine, PlaybackStatus
from jonibox.config_manager import ConfigManager
from jonibox.library_scanner import LibraryScanner
from jonibox.nfc_utils import is_nfc_tools_serial, normalize_tag_id
from jonibox.state_machine import ScreenMode, StateMachine


def _make_png_bytes(width: int = 300, height: int = 200, color: tuple[int, int, int, int] = (20, 110, 220, 255)) -> bytes:
    """Create in-memory RGBA PNG bytes."""
    img = Image.new("RGBA", (width, height), color)
    buf = io.BytesIO()
    img.save(buf, format="PNG")
    return buf.getvalue()


def _make_minimal_mp3_bytes() -> bytes:
    """Return minimal valid MPEG-1 Layer III frames."""
    return (b"\xff\xfb\x90\x00" + b"\x00" * 413) * 3


def _create_album(
    root_dir: str,
    folder_name: str,
    manifest: dict,
    tracks: tuple[str, ...] = ("01 - Intro.mp3", "02 - Finale.mp3"),
    cover_bytes: bytes | None = None,
    cover_filename: str = "cover.jpg",
) -> str:
    """Create a temporary album directory with album.json, dummy tracks, and optional cover."""
    album_dir = os.path.join(root_dir, folder_name)
    os.makedirs(album_dir, exist_ok=True)
    with open(os.path.join(album_dir, "album.json"), "w", encoding="utf-8") as handle:
        json.dump(manifest, handle, indent=2)
    for trk in tracks:
        with open(os.path.join(album_dir, trk), "wb") as handle:
            handle.write(_make_minimal_mp3_bytes())
    if cover_bytes is not None:
        with open(os.path.join(album_dir, cover_filename), "wb") as handle:
            handle.write(cover_bytes)
    return album_dir


class TestNFCUtilsAndDualIndexScanner(unittest.TestCase):
    """Tests for shared NFC normalization and dual-index LibraryScanner behavior."""

    def test_nfc_utils_web_nfc_and_nfc_tools_formats(self) -> None:
        expected_7byte = "584191142244"
        for sample in (
            "04:a2:3b:5c:12:34:56",
            "04:81:69:72:A1:B2:C3",
            "04-81-69-72-a1-b2-c3",
            "04 81 69 72 A1 B2 C3",
            "04816972A1B2C3",
        ):
            self.assertTrue(is_nfc_tools_serial(sample))
        self.assertEqual(normalize_tag_id("04:81:69:72:A1:B2:C3"), expected_7byte)
        self.assertEqual(normalize_tag_id("04:a2:3b:5c:12:34:56"), normalize_tag_id("04-A2-3B-5C-12-34-56"))
        self.assertEqual(normalize_tag_id("04:81:69:72:A1:B2:C3:D4:E5:F6"), expected_7byte)
        self.assertEqual(normalize_tag_id("a1:b2:c3:d4"), "694488912900")
        self.assertEqual(normalize_tag_id(""), "")
        self.assertEqual(normalize_tag_id("TAG_CUSTOM_1"), "TAG_CUSTOM_1")

    def test_dual_index_scanner_keeps_unassigned_separate_from_rfid_lookup(self) -> None:
        with tempfile.TemporaryDirectory() as tmpdir:
            _create_album(
                tmpdir,
                "AssignedAlbum",
                {"tag_id": "TAG_100", "titel": "Zugewiesen", "interpret": "Band"},
            )
            _create_album(
                tmpdir,
                "UnassignedAlbum",
                {"tag_id": "", "titel": "Ohne Kachel", "interpret": "Erzähler", "audiobook": True},
            )
            _create_album(
                tmpdir,
                "UnassignedRadio",
                {
                    "tag_id": "",
                    "type": "radio",
                    "titel": "Radio Ohne Tag",
                    "stream_url": "https://example.org/stream.mp3",
                },
                tracks=(),
            )

            scanner = LibraryScanner(tmpdir)
            rfid_map = scanner.scan()

            self.assertEqual(set(rfid_map.keys()), {"TAG_100"})
            self.assertEqual(set(scanner.get_all_albums().keys()), {"TAG_100"})
            self.assertIsNone(scanner.get_album(""))
            self.assertEqual(len(scanner.get_library_entries()), 3)

            found_unassigned = scanner.find_album("UnassignedAlbum")
            self.assertIsNotNone(found_unassigned)
            assert found_unassigned is not None
            self.assertFalse(found_unassigned.assigned)
            self.assertTrue(found_unassigned.audiobook)

            found_radio = scanner.find_album("UnassignedRadio")
            self.assertIsNotNone(found_radio)
            assert found_radio is not None
            self.assertTrue(found_radio.is_radio)
            self.assertFalse(found_radio.assigned)

            # Empty tag read must never match an unassigned album
            cfg = ConfigManager(config_path=os.path.join(tmpdir, "cfg.json"))
            audio = MagicMock(spec=AudioEngine)
            sm = StateMachine(cfg, scanner, audio)
            sm.on_tag_placed("")
            self.assertIsNone(sm.current_album)
            self.assertEqual(sm.get_screen_mode(), ScreenMode.IDLE)


if __name__ == "__main__":
    unittest.main()
