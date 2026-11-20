"""Unit and integration tests for per-album and per-track playback statistics."""

import gc
import json
import os
import tempfile
import unittest
from unittest.mock import MagicMock

import customtkinter as ctk
from fastapi.testclient import TestClient

from jonibox.api.server import APIServer, create_app
from jonibox.audio_engine import AudioEngine, PlaybackStatus
from jonibox.config_manager import ConfigManager
from jonibox.library_scanner import LibraryScanner
from jonibox.state_machine import ScreenMode, StateMachine
from jonibox.statistics_manager import STATISTICS_FILENAME, StatisticsManager
from jonibox_manager.transport import LocalNetworkTransport
from jonibox_manager.ui.app import JoniBoxManagerApp
from jonibox_manager.ui.theme import ACCENT_PRIMARY, ACCENT_SECONDARY


def _create_album_dir(
    root_dir: str,
    folder_name: str,
    tag_id: str,
    titel: str,
    interpret: str,
    tracks: tuple[str, ...] = ("01 - Intro.mp3", "02 - Hauptteil.mp3", "03 - Finale.mp3"),
    audiobook: bool = False,
) -> str:
    """Create a temporary album directory with album.json and dummy audio files."""
    album_dir = os.path.join(root_dir, folder_name)
    os.makedirs(album_dir, exist_ok=True)
    with open(os.path.join(album_dir, "album.json"), "w", encoding="utf-8") as handle:
        json.dump(
            {
                "tag_id": tag_id,
                "titel": titel,
                "interpret": interpret,
                "audiobook": audiobook,
            },
            handle,
            indent=2,
        )
    for track in tracks:
        with open(os.path.join(album_dir, track), "wb") as handle:
            handle.write(b"ID3")
    return album_dir


class _MockAudioDriver:
    """Mutable PlaybackStatus driver attached to a MagicMock AudioEngine."""

    def __init__(self, track_count: int = 3, duration: float = 100.0) -> None:
        self.track_count = track_count
        self.time_pos = 0.0
        self.duration = duration
        self.playlist_pos = 0
        self.paused = False

        self.engine = MagicMock(spec=AudioEngine)
        self.engine.get_property.side_effect = self._get_property
        self.engine.poll_status.side_effect = self._poll_status
        self.engine.load_album_files.side_effect = self._load_album_files
        self.engine.next_track.side_effect = self._next_track
        self.engine.prev_track.side_effect = self._prev_track
        self.engine.seek_absolute.side_effect = self._seek_absolute
        self.engine.pause.side_effect = self._pause
        self.engine.play.side_effect = self._play

    def _get_property(self, prop: str, default=None):
        return {
            "time-pos": self.time_pos,
            "playlist-pos": self.playlist_pos,
            "duration": self.duration,
            "pause": self.paused,
        }.get(prop, default)

    def _poll_status(self, fallback_time_pos: float = 0.0) -> PlaybackStatus:
        return PlaybackStatus(
            time_pos=self.time_pos,
            duration=self.duration,
            playlist_pos=self.playlist_pos,
            media_title=f"Track {self.playlist_pos + 1}",
            volume=25.0,
            paused=self.paused,
        )

    def _load_album_files(self, _files, start_index: int = 0, start_time_pos: float = 0.0) -> None:
        self.playlist_pos = start_index
        self.time_pos = start_time_pos
        self.paused = False

    def _next_track(self) -> None:
        self.playlist_pos = min(max(0, self.track_count - 1), self.playlist_pos + 1)
        self.time_pos = 0.0

    def _prev_track(self) -> None:
        self.playlist_pos = max(0, self.playlist_pos - 1)
        self.time_pos = 0.0

    def _seek_absolute(self, pos: float) -> None:
        self.time_pos = float(pos)

    def _pause(self) -> None:
        self.paused = True

    def _play(self) -> None:
        self.paused = False


class TestPlaybackStatistics(unittest.TestCase):
    """Comprehensive tests for album/track statistics rules and persistence."""

    def setUp(self) -> None:
        self.tmpdir = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmpdir.cleanup)
        self.music_dir = os.path.join(self.tmpdir.name, "music")
        os.makedirs(self.music_dir, exist_ok=True)

        self.album_a_dir = _create_album_dir(
            self.music_dir,
            "Album_A",
            "TAG_A",
            "Die drei ??? - Gespensterschloss",
            "Die drei ???",
        )
        self.album_b_dir = _create_album_dir(
            self.music_dir,
            "Album_B",
            "TAG_B",
            "Kinderlieder",
            "Chor",
            tracks=("01 - Lied 1.mp3", "02 - Lied 2.mp3"),
        )

        self.config_manager = ConfigManager(
            config_path=os.path.join(self.tmpdir.name, "config.json")
        )
        self.config_manager.save()
        self.scanner = LibraryScanner(music_dir=self.music_dir)
        self.scanner.scan()

        self.driver = _MockAudioDriver(track_count=3, duration=100.0)
        self.stats_manager = StatisticsManager()
        self.sm = StateMachine(
            config_manager=self.config_manager,
            library_scanner=self.scanner,
            audio_engine=self.driver.engine,
            statistics_manager=self.stats_manager,
        )

    def _read_stats(self, album_dir: str) -> dict:
        with open(os.path.join(album_dir, STATISTICS_FILENAME), "r", encoding="utf-8") as handle:
            return json.load(handle)

    def test_anti_zapping_under_10_seconds_ignored(self) -> None:
        stats_path = os.path.join(self.album_a_dir, STATISTICS_FILENAME)
        self.sm.on_tag_placed("TAG_A", now=1000.0)

        # Skip through tracks after 4s and 5s (< 10s threshold)
        self.driver.time_pos = 4.0
        self.sm.update(now=1004.0)
        self.sm.next_track(now=1004.5)

        self.driver.time_pos = 5.0
        self.sm.update(now=1009.5)
        self.sm.next_track(now=1010.0)

        # Remove tag after 3s on track 3 and let grace expire
        self.driver.time_pos = 3.0
        self.sm.update(now=1013.0)
        self.sm.on_tag_removed("TAG_A", now=1013.0)
        self.sm.update(now=1024.0)

        self.assertFalse(os.path.exists(stats_path))
        album_a = self.scanner.get_album("TAG_A")
        assert album_a is not None
        snapshot = self.stats_manager.get_album_statistics(album_a).to_dict()
        self.assertEqual(snapshot["album_stats"]["play_count"], 0)
        self.assertEqual(snapshot["album_stats"]["completed_count"], 0)
        self.assertEqual(snapshot["album_stats"]["total_listen_seconds"], 0.0)
        for track in snapshot["tracks"].values():
            self.assertEqual(track["play_count"], 0)
            self.assertEqual(track["skipped_count"], 0)
            self.assertEqual(track["aborted_count"], 0)

    def test_qualification_completion_skip_and_album_completion(self) -> None:
        # 1. Start Album A at t=1000.0
        self.sm.on_tag_placed("TAG_A", now=1000.0)

        # Listen to track 0 for 12s (< 90% of 100s) then press next -> skipped
        self.driver.time_pos = 12.0
        self.sm.update(now=1012.0)
        self.sm.next_track(now=1012.0)

        data = self._read_stats(self.album_a_dir)
        self.assertEqual(data["album_stats"]["play_count"], 1)
        self.assertEqual(data["album_stats"]["completed_count"], 0)
        self.assertIsNotNone(data["album_stats"]["first_played_at"])
        self.assertIsNotNone(data["album_stats"]["last_played_at"])
        t0 = data["tracks"]["01 - Intro.mp3"]
        self.assertEqual(t0["play_count"], 1)
        self.assertEqual(t0["skipped_count"], 1)
        self.assertEqual(t0["completed_count"], 0)
        self.assertEqual(t0["aborted_count"], 0)
        self.assertAlmostEqual(t0["total_listen_seconds"], 12.0)

        # 2. On track 1, reach >= 90% (92s / 100s) then skip during outro -> completed ONLY
        self.driver.time_pos = 92.0
        self.sm.update(now=1104.0)
        self.sm.next_track(now=1105.0)

        data = self._read_stats(self.album_a_dir)
        self.assertEqual(data["album_stats"]["play_count"], 1)
        t1 = data["tracks"]["02 - Hauptteil.mp3"]
        self.assertEqual(t1["play_count"], 1)
        self.assertEqual(t1["completed_count"], 1)
        self.assertEqual(t1["skipped_count"], 0)
        self.assertEqual(t1["aborted_count"], 0)
        self.assertAlmostEqual(t1["total_listen_seconds"], 93.0)

        # 3. On track 2 (last track), play to EOF where mpv auto-pauses (--keep-open=yes)
        self.driver.time_pos = 100.0
        self.driver.paused = True
        self.sm.update(now=1205.0)

        # Additional updates while paused at EOF must NOT accumulate phantom listening time
        self.sm.update(now=1265.0)

        data = self._read_stats(self.album_a_dir)
        self.assertEqual(data["album_stats"]["play_count"], 1)
        self.assertEqual(data["album_stats"]["completed_count"], 1)
        self.assertAlmostEqual(data["album_stats"]["total_listen_seconds"], 205.0)
        t2 = data["tracks"]["03 - Finale.mp3"]
        self.assertEqual(t2["play_count"], 1)
        self.assertEqual(t2["completed_count"], 1)
        self.assertEqual(t2["aborted_count"], 0)
        self.assertAlmostEqual(t2["total_listen_seconds"], 100.0)

    def test_natural_playlist_transition_marks_previous_track_completed(self) -> None:
        self.sm.on_tag_placed("TAG_A", now=100.0)
        self.driver.time_pos = 50.0
        self.sm.update(now=150.0)

        # Simulate MPV naturally advancing from track 0 to track 1
        self.driver.playlist_pos = 1
        self.driver.time_pos = 0.5
        self.sm.update(now=200.0)

        data = self._read_stats(self.album_a_dir)
        t0 = data["tracks"]["01 - Intro.mp3"]
        self.assertEqual(t0["play_count"], 1)
        self.assertEqual(t0["completed_count"], 1)
        self.assertEqual(t0["skipped_count"], 0)
        self.assertEqual(t0["aborted_count"], 0)

    def test_grace_period_resume_vs_abort_and_pause_exclusion(self) -> None:
        # Listen 15s on track 0, then pause manually for 30s
        self.sm.on_tag_placed("TAG_A", now=100.0)
        self.driver.time_pos = 15.0
        self.sm.update(now=115.0)
        self.sm.toggle_play_pause(now=115.0)

        # Resume after 30s pause, listen 5s, remove tag for 5s (within 10s grace), place back
        self.sm.toggle_play_pause(now=145.0)
        self.driver.time_pos = 20.0
        self.sm.update(now=150.0)

        self.sm.on_tag_removed("TAG_A", now=150.0)
        self.sm.on_tag_placed("TAG_A", now=155.0)

        # Listen another 10s then let grace period expire -> 1 play, 1 abort, 30s listen total
        self.driver.time_pos = 30.0
        self.sm.update(now=165.0)
        self.sm.on_tag_removed("TAG_A", now=165.0)
        self.sm.update(now=176.0)
        self.assertEqual(self.sm.get_screen_mode(now=176.0), ScreenMode.IDLE)

        data = self._read_stats(self.album_a_dir)
        self.assertEqual(data["album_stats"]["play_count"], 1)
        self.assertAlmostEqual(data["album_stats"]["total_listen_seconds"], 30.0)
        t0 = data["tracks"]["01 - Intro.mp3"]
        self.assertEqual(t0["play_count"], 1)
        self.assertEqual(t0["aborted_count"], 1)
        self.assertEqual(t0["completed_count"], 0)

        # Placing same tag AFTER grace expired starts a second album session
        self.sm.on_tag_placed("TAG_A", now=200.0)
        self.driver.time_pos = 15.0
        self.sm.update(now=215.0)
        # Switching to TAG_B aborts session 2 on TAG_A
        self.sm.on_tag_placed("TAG_B", now=215.0)

        data = self._read_stats(self.album_a_dir)
        self.assertEqual(data["album_stats"]["play_count"], 2)
        self.assertEqual(data["tracks"]["01 - Intro.mp3"]["play_count"], 2)
        self.assertEqual(data["tracks"]["01 - Intro.mp3"]["aborted_count"], 2)
        self.assertAlmostEqual(data["album_stats"]["total_listen_seconds"], 45.0)

    def test_shutdown_and_corrupt_file_recovery(self) -> None:
        # Write corrupt statistics.json to ensure graceful fallback
        stats_path = os.path.join(self.album_b_dir, STATISTICS_FILENAME)
        with open(stats_path, "w", encoding="utf-8") as handle:
            handle.write("{corrupt-json")

        self.sm.on_tag_placed("TAG_B", now=500.0)
        self.driver.time_pos = 25.0
        self.sm.update(now=525.0)
        self.sm.shutdown(now=525.0)

        data = self._read_stats(self.album_b_dir)
        self.assertEqual(data["album_stats"]["play_count"], 1)
        self.assertEqual(data["tracks"]["01 - Lied 1.mp3"]["aborted_count"], 1)
        self.assertAlmostEqual(data["tracks"]["01 - Lied 1.mp3"]["total_listen_seconds"], 25.0)

    def test_api_statistics_endpoint_and_upload_preservation(self) -> None:
        # Accumulate stats for Album A
        self.sm.on_tag_placed("TAG_A", now=1000.0)
        self.driver.time_pos = 95.0
        self.sm.update(now=1095.0)
        self.sm.on_tag_removed("TAG_A", now=1095.0)
        self.sm.update(now=1110.0)

        app = create_app(
            config_manager=self.config_manager,
            state_machine=self.sm,
            library_scanner=self.scanner,
        )
        client = TestClient(app)

        # Fetch by tag_id and by folder name
        resp_by_tag = client.get("/api/library/TAG_A/statistics")
        self.assertEqual(resp_by_tag.status_code, 200)
        payload = resp_by_tag.json()
        self.assertEqual(payload["tag_id"], "TAG_A")
        self.assertEqual(payload["album_stats"]["play_count"], 1)
        self.assertEqual(payload["tracks"]["01 - Intro.mp3"]["completed_count"], 1)

        resp_by_folder = client.get("/api/library/Album_A/statistics")
        self.assertEqual(resp_by_folder.status_code, 200)
        self.assertEqual(resp_by_folder.json(), payload)

        # Unknown album returns 404
        missing_resp = client.get("/api/library/DOES_NOT_EXIST/statistics")
        self.assertEqual(missing_resp.status_code, 404)

        # Re-upload Album A without statistics.json -> existing statistics.json must be preserved
        upload_resp = client.post(
            "/api/library/upload",
            data={
                "tag_id": "TAG_A",
                "titel": "Die drei ??? - Gespensterschloss (Neu)",
                "interpret": "Die drei ???",
                "folder_name": "Album_A",
            },
            files=[
                ("audio", ("01 - Intro.mp3", b"ID3NEW", "audio/mpeg")),
                ("audio", ("02 - Hauptteil.mp3", b"ID3NEW", "audio/mpeg")),
            ],
        )
        self.assertEqual(upload_resp.status_code, 200)

        after_resp = client.get("/api/library/TAG_A/statistics")
        self.assertEqual(after_resp.status_code, 200)
        after_data = after_resp.json()
        self.assertEqual(after_data["titel"], "Die drei ??? - Gespensterschloss (Neu)")
        self.assertEqual(after_data["album_stats"]["play_count"], 1)
        self.assertEqual(after_data["tracks"]["01 - Intro.mp3"]["completed_count"], 1)

    def test_prev_track_skip_seek_completion_and_bedtime_abort(self) -> None:
        self.sm.on_tag_placed("TAG_A", now=1000.0)
        # Skip quickly (< 10s) to track 1
        self.sm.next_track(now=1002.0)

        # Listen 15s on track 1 (< 90%) then press prev_track -> track 1 skipped
        self.driver.time_pos = 15.0
        self.sm.update(now=1017.0)
        self.sm.prev_track(now=1017.0)

        # Listen 12s on track 0, then seek to 95s (>= 90% of 100s) -> track 0 completed
        self.driver.time_pos = 12.0
        self.sm.update(now=1029.0)
        self.sm.duration = 100.0
        self.sm.seek(95.0, now=1030.0)

        # Move to track 1, listen 14s, then trigger bedtime -> track 1 aborted
        self.sm.next_track(now=1031.0)
        self.driver.time_pos = 14.0
        self.sm.update(now=1045.0)
        self.config_manager.update(
            {
                "usage_limits": {
                    "enabled": True,
                    "morning_start": "00:00",
                    "evening_end": "00:00",
                    "weekend_morning_start": "00:00",
                    "weekend_evening_end": "00:00",
                }
            }
        )
        self.sm.update(now=1046.0)
        self.assertEqual(self.sm.get_screen_mode(now=1046.0), ScreenMode.BEDTIME)

        data = self._read_stats(self.album_a_dir)
        self.assertEqual(data["album_stats"]["play_count"], 1)
        self.assertEqual(data["tracks"]["01 - Intro.mp3"]["completed_count"], 1)
        self.assertEqual(data["tracks"]["02 - Hauptteil.mp3"]["play_count"], 2)
        self.assertEqual(data["tracks"]["02 - Hauptteil.mp3"]["skipped_count"], 1)
        self.assertEqual(data["tracks"]["02 - Hauptteil.mp3"]["aborted_count"], 1)


def _destroy_ctk_safely(window: ctk.CTk) -> None:
    """Cancel pending CustomTkinter callbacks and destroy the window cleanly."""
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


class TestManagerStatisticsIntegration(unittest.TestCase):
    """Tests for /api/library/statistics, 3-area navigation, and StatisticsDashboardView."""

    def setUp(self) -> None:
        self.tmpdir = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmpdir.cleanup)
        self.music_dir = os.path.join(self.tmpdir.name, "music")
        os.makedirs(self.music_dir, exist_ok=True)

        _create_album_dir(
            self.music_dir,
            "Album_A",
            "TAG_A",
            "Die drei ??? - Gespensterschloss",
            "Die drei ???",
        )
        _create_album_dir(
            self.music_dir,
            "Album_B",
            "TAG_B",
            "Kinderlieder",
            "Chor",
            tracks=("01 - Lied 1.mp3", "02 - Lied 2.mp3"),
            audiobook=True,
        )

        self.config_manager = ConfigManager(
            config_path=os.path.join(self.tmpdir.name, "config.json")
        )
        self.config_manager.save()
        self.scanner = LibraryScanner(music_dir=self.music_dir)
        self.scanner.scan()

        self.driver = _MockAudioDriver(track_count=3, duration=100.0)
        self.stats_manager = StatisticsManager()
        self.sm = StateMachine(
            config_manager=self.config_manager,
            library_scanner=self.scanner,
            audio_engine=self.driver.engine,
            statistics_manager=self.stats_manager,
        )

        # Record realistic statistics across Album A (1 completed + 1 skipped) and Album B (1 aborted)
        self.sm.on_tag_placed("TAG_A", now=1000.0)
        self.driver.time_pos = 95.0
        self.sm.update(now=1095.0)
        self.sm.next_track(now=1095.0)
        self.driver.time_pos = 15.0
        self.sm.update(now=1110.0)
        self.sm.next_track(now=1110.0)
        self.sm.on_tag_removed("TAG_A", now=1110.0)
        self.sm.update(now=1122.0)

        self.sm.on_tag_placed("TAG_B", now=1200.0)
        self.driver.time_pos = 20.0
        self.sm.update(now=1220.0)
        self.sm.on_tag_removed("TAG_B", now=1220.0)
        self.sm.update(now=1232.0)

        self.server = APIServer(
            config_manager=self.config_manager,
            state_machine=self.sm,
            library_scanner=self.scanner,
            host="127.0.0.1",
            port=0,
        )
        self.assertTrue(self.server.start(startup_timeout=3.0))
        self.addCleanup(lambda: self.server.stop(timeout=3.0))

        self.transport = LocalNetworkTransport(
            host="127.0.0.1",
            port=self.server.bound_port,
            timeout=3.0,
        )
        self.addCleanup(self.transport.close)

    def test_aggregated_endpoint_and_transport_methods(self) -> None:
        raw = self.transport.get_statistics()
        self.assertEqual(raw["status"], "ok")
        self.assertEqual(raw["summary"]["total_albums"], 2)
        self.assertEqual(raw["summary"]["albums_played"], 2)
        self.assertEqual(raw["summary"]["total_album_plays"], 2)
        self.assertEqual(raw["summary"]["total_track_plays"], 3)
        self.assertEqual(raw["summary"]["total_track_completions"], 1)
        self.assertEqual(raw["summary"]["total_track_skips"], 1)
        self.assertEqual(raw["summary"]["total_track_aborts"], 1)
        self.assertAlmostEqual(raw["summary"]["total_listen_seconds"], 130.0)

        overview = self.transport.get_library_statistics()
        self.assertEqual(len(overview.albums), 2)
        self.assertEqual(overview.total_track_completions, 1)

        single = self.transport.get_album_statistics("TAG_A")
        self.assertEqual(single["tag_id"], "TAG_A")
        self.assertEqual(single["track_count"], 3)
        self.assertEqual(single["tracks"]["01 - Intro.mp3"]["completed_count"], 1)
        self.assertEqual(single["tracks"]["02 - Hauptteil.mp3"]["skipped_count"], 1)

    def test_manager_three_area_navigation_and_statistics_dashboard(self) -> None:
        app = JoniBoxManagerApp(
            transport=self.transport,
            auto_connect=False,
            confirm_actions=False,
        )
        app.withdraw()
        self.addCleanup(lambda: _destroy_ctk_safely(app))

        # Verify 3-tab navigation switching & button highlights
        app.update()
        self.assertEqual(app._active_view, "dashboard")
        self.assertEqual(app.dashboard_tab_button.cget("fg_color"), ACCENT_PRIMARY)
        self.assertEqual(app.settings_tab_button.cget("fg_color"), ACCENT_SECONDARY)
        self.assertEqual(app.importer_tab_button.cget("fg_color"), ACCENT_SECONDARY)
        self.assertTrue(bool(app.dashboard_container.grid_info()))
        self.assertFalse(bool(app.settings_view._parent_frame.grid_info()))
        self.assertFalse(bool(app.spotify_importer_view._parent_frame.grid_info()))

        app.settings_tab_button.invoke()
        app.update()
        self.assertEqual(app._active_view, "settings")
        self.assertEqual(app.settings_tab_button.cget("fg_color"), ACCENT_PRIMARY)
        self.assertEqual(app.dashboard_tab_button.cget("fg_color"), ACCENT_SECONDARY)
        self.assertFalse(bool(app.dashboard_container.grid_info()))
        self.assertTrue(bool(app.settings_view._parent_frame.grid_info()))
        self.assertFalse(bool(app.spotify_importer_view._parent_frame.grid_info()))

        app.importer_tab_button.invoke()
        app.update()
        self.assertEqual(app._active_view, "importer")
        self.assertEqual(app.importer_tab_button.cget("fg_color"), ACCENT_PRIMARY)
        self.assertFalse(bool(app.dashboard_container.grid_info()))
        self.assertFalse(bool(app.settings_view._parent_frame.grid_info()))
        self.assertTrue(bool(app.spotify_importer_view._parent_frame.grid_info()))

        app.dashboard_tab_button.invoke()
        app.update()
        self.assertEqual(app._active_view, "dashboard")

        # Connect to live server -> statistics dashboard renders KPIs, albums, and tracks
        health = app.connect_manual_now()
        self.assertTrue(health.connected)
        app.update()

        self.assertIsNotNone(app.last_statistics)
        self.assertIn("2 Min. 10 Sek.", app.statistics_view.total_listen_time_label.cget("text"))
        self.assertIn("2 Starts", app.statistics_view.album_plays_label.cget("text"))
        self.assertIn("3 Lieder gehört", app.statistics_view.track_plays_label.cget("text"))
        breakdown = app.statistics_view.completion_breakdown_label.cget("text")
        self.assertIn("1 durchgehört", breakdown)
        self.assertIn("1 geskippt", breakdown)
        self.assertIn("1 abgebrochen", breakdown)

        # Select Album B and verify per-album track breakdown updates
        app.statistics_view.select_album("TAG_B")
        app.update()
        self.assertIn("1 Starts", app.statistics_view.selected_album_summary_label.cget("text"))
        detail_labels = [
            w.cget("text")
            for row in app.statistics_view.album_tracks_frame.winfo_children()
            for w in row.winfo_children()
            if isinstance(w, ctk.CTkLabel)
        ]
        self.assertTrue(any("01 - Lied 1.mp3" in text for text in detail_labels))
        self.assertTrue(any("1 abgebrochen" in text for text in detail_labels))


if __name__ == "__main__":
    unittest.main()
