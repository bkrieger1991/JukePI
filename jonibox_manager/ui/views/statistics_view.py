"""Playback statistics dashboard view for JoniBox Manager."""

from dataclasses import dataclass, field
from datetime import datetime
from typing import Any, Callable, Optional

import customtkinter as ctk

from jonibox_manager.models import (
    AlbumStatisticsEntry,
    LibraryStatisticsOverview,
    TrackStatisticsItem,
)
from jonibox_manager.ui.theme import (
    ACCENT_HOVER,
    ACCENT_PRIMARY,
    ACCENT_SECONDARY,
    ACCENT_SECONDARY_HOVER,
    BG_CARD_INNER,
    STATUS_DANGER,
    STATUS_INFO,
    STATUS_SUCCESS,
    STATUS_WARNING,
    TEXT_MUTED,
    TEXT_PRIMARY,
    create_section_card,
    format_duration_mmss,
    format_uptime_de,
)
from jonibox_manager.ui.widgets.scrollable_panel import ScrollablePanel


def _format_last_played_de(iso_str: Optional[str]) -> str:
    """Format an ISO-8601 timestamp string for concise German UI display."""
    if not iso_str:
        return "Noch nie"
    try:
        parsed = datetime.fromisoformat(iso_str)
        return parsed.strftime("%d.%m.%Y %H:%M")
    except ValueError:
        return iso_str


def _format_listen_time_de(seconds: float) -> str:
    """Format listening seconds using human-readable units."""
    total = max(0, int(round(float(seconds or 0.0))))
    if total == 0:
        return "0 Sek."
    return format_uptime_de(total)


@dataclass
class _TrackListCache:
    """Tracks rendered track row widgets and signatures to prevent polling flicker."""

    sig: Any = None
    row_keys: Optional[tuple[str, ...]] = None
    rows: list[tuple[ctk.CTkLabel, ctk.CTkLabel]] = field(default_factory=list)

    def reset(self) -> None:
        self.sig = None
        self.row_keys = None
        self.rows.clear()


class StatisticsDashboardView(ScrollablePanel):
    """Displays aggregated and per-album/per-track listening statistics."""

    def __init__(
        self,
        master: Any,
        on_refresh_statistics: Optional[Callable[[], None]] = None,
        on_reset_album_statistics: Optional[Callable[[str], None]] = None,
        **kwargs: Any,
    ) -> None:
        kwargs.setdefault("fg_color", "transparent")
        super().__init__(master, **kwargs)

        self._on_refresh_statistics = on_refresh_statistics
        self._on_reset_album_statistics = on_reset_album_statistics
        self._current_overview: Optional[LibraryStatisticsOverview] = None
        self._album_option_map: dict[str, AlbumStatisticsEntry] = {}
        self._selected_album_key: Optional[str] = None

        self._last_top_albums_sig: Any = None
        self._top_album_row_keys: Optional[tuple[Any, ...]] = None
        self._top_album_rows: list[tuple[ctk.CTkLabel, ctk.CTkLabel]] = []
        self._top_tracks_cache = _TrackListCache()
        self._detail_tracks_cache = _TrackListCache()
        self._last_selector_values: list[str] = ["Keine Alben"]

        self._font_11 = ctk.CTkFont(size=11)
        self._font_12 = ctk.CTkFont(size=12)
        self._font_12_bold = ctk.CTkFont(size=12, weight="bold")
        self._font_13_bold = ctk.CTkFont(size=13, weight="bold")

        self.grid_columnconfigure(0, weight=1)

        self._build_overview_card()
        self._build_top_albums_card()
        self._build_top_tracks_card()
        self._build_album_detail_card()

    def _build_overview_card(self) -> None:
        card = create_section_card(self, "Hörstatistiken")
        card.grid(row=0, column=0, sticky="ew", pady=(0, 12))

        header_actions = ctk.CTkFrame(card, fg_color="transparent")
        header_actions.grid(row=0, column=0, sticky="e", padx=16, pady=(10, 4))

        self.refresh_stats_button = ctk.CTkButton(
            header_actions,
            text="🔄 Aktualisieren",
            width=125,
            height=28,
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            font=self._font_12,
            command=self._handle_refresh,
        )
        self.refresh_stats_button.grid(row=0, column=0, sticky="e")

        kpi_grid = ctk.CTkFrame(card, fg_color=BG_CARD_INNER, corner_radius=8)
        kpi_grid.grid(row=1, column=0, sticky="ew", padx=16, pady=(0, 10))
        kpi_grid.grid_columnconfigure((0, 1, 2), weight=1)

        self.total_listen_time_label = self._create_kpi_tile(
            kpi_grid, 0, "Gesamte Hörzeit", "–"
        )
        self.album_plays_label = self._create_kpi_tile(
            kpi_grid, 1, "Alben-Starts", "–"
        )
        self.track_plays_label = self._create_kpi_tile(
            kpi_grid, 2, "Gehörte Lieder", "–"
        )

        self.completion_breakdown_label = ctk.CTkLabel(
            card,
            text="Durchhör-Quote: Noch keine Daten",
            font=self._font_12,
            text_color=TEXT_MUTED,
            anchor="w",
        )
        self.completion_breakdown_label.grid(
            row=2, column=0, sticky="ew", padx=16, pady=(0, 6)
        )

        self.completion_rate_bar = ctk.CTkProgressBar(card, progress_color=STATUS_SUCCESS)
        self.completion_rate_bar.set(0.0)
        self.completion_rate_bar.grid(row=3, column=0, sticky="ew", padx=16, pady=(0, 14))

    def _create_kpi_tile(
        self,
        parent: ctk.CTkFrame,
        col: int,
        caption: str,
        initial_value: str,
    ) -> ctk.CTkLabel:
        tile = ctk.CTkFrame(parent, fg_color="transparent")
        tile.grid(row=0, column=col, sticky="nsew", padx=8, pady=10)
        tile.grid_columnconfigure(0, weight=1)

        cap_lbl = ctk.CTkLabel(
            tile,
            text=caption,
            font=self._font_11,
            text_color=TEXT_MUTED,
            anchor="w",
        )
        cap_lbl.grid(row=0, column=0, sticky="w")

        val_lbl = ctk.CTkLabel(
            tile,
            text=initial_value,
            font=self._font_13_bold,
            text_color=TEXT_PRIMARY,
            anchor="w",
        )
        val_lbl.grid(row=1, column=0, sticky="w", pady=(2, 0))
        return val_lbl

    def _build_top_albums_card(self) -> None:
        card = create_section_card(self, "Beliebteste Alben")
        card.grid(row=1, column=0, sticky="ew", pady=(0, 12))

        self.top_albums_frame = ctk.CTkFrame(card, fg_color="transparent")
        self.top_albums_frame.grid(row=1, column=0, sticky="ew", padx=16, pady=(0, 14))
        self.top_albums_frame.grid_columnconfigure(0, weight=1)

        self._render_empty_placeholder(
            self.top_albums_frame,
            "Warte auf Verbindungsdaten von der JoniBox …",
        )

    def _build_top_tracks_card(self) -> None:
        card = create_section_card(self, "Meistgehörte Lieder (Top-Tracks)")
        card.grid(row=2, column=0, sticky="ew", pady=(0, 12))

        self.top_tracks_frame = ctk.CTkFrame(card, fg_color="transparent")
        self.top_tracks_frame.grid(row=1, column=0, sticky="ew", padx=16, pady=(0, 14))
        self.top_tracks_frame.grid_columnconfigure(0, weight=1)

        self._render_empty_placeholder(
            self.top_tracks_frame,
            "Noch keine Lieder mindestens 10 Sekunden gehört.",
        )

    def _build_album_detail_card(self) -> None:
        card = create_section_card(self, "Lieder-Auswertung pro Album")
        card.grid(row=3, column=0, sticky="ew")

        selector_row = ctk.CTkFrame(card, fg_color="transparent")
        selector_row.grid(row=1, column=0, sticky="ew", padx=16, pady=(0, 8))
        selector_row.grid_columnconfigure(1, weight=1)

        selector_lbl = ctk.CTkLabel(
            selector_row,
            text="Album auswählen:",
            font=self._font_12,
            text_color=TEXT_MUTED,
        )
        selector_lbl.grid(row=0, column=0, sticky="w", padx=(0, 8))

        self.album_selector_var = ctk.StringVar(value="Keine Alben")
        self.album_selector_menu = ctk.CTkOptionMenu(
            selector_row,
            variable=self.album_selector_var,
            values=["Keine Alben"],
            fg_color=ACCENT_SECONDARY,
            button_color=ACCENT_PRIMARY,
            button_hover_color=ACCENT_HOVER,
            command=self._on_album_menu_selected,
        )
        self.album_selector_menu.grid(row=0, column=1, sticky="ew")

        self.reset_album_stats_button = ctk.CTkButton(
            selector_row,
            text="↺ Zurücksetzen",
            width=120,
            height=28,
            state="disabled",
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            font=self._font_11,
            command=self._handle_reset_album_statistics,
        )
        self.reset_album_stats_button.grid(row=0, column=2, padx=(8, 0), sticky="e")

        self.selected_album_summary_label = ctk.CTkLabel(
            card,
            text="Keine Album-Details geladen.",
            font=self._font_12,
            text_color=TEXT_MUTED,
            anchor="w",
        )
        self.selected_album_summary_label.grid(
            row=2, column=0, sticky="ew", padx=16, pady=(0, 8)
        )

        self.album_tracks_frame = ctk.CTkFrame(card, fg_color="transparent")
        self.album_tracks_frame.grid(row=3, column=0, sticky="ew", padx=16, pady=(0, 14))
        self.album_tracks_frame.grid_columnconfigure(0, weight=1)

        self._render_empty_placeholder(
            self.album_tracks_frame,
            "Keine Tracks für dieses Album vorhanden.",
        )

    def _handle_refresh(self) -> None:
        if self._on_refresh_statistics is not None:
            self._on_refresh_statistics()

    def _handle_reset_album_statistics(self) -> None:
        if self._on_reset_album_statistics is None:
            return
        selected = self.album_selector_var.get()
        album = self._album_option_map.get(selected)
        if album is None:
            return
        target_id = album.id or album.folder or album.tag_id
        if target_id:
            self._on_reset_album_statistics(target_id)

    @staticmethod
    def _clear_frame(frame: ctk.CTkFrame) -> None:
        for child in frame.winfo_children():
            child.destroy()

    @staticmethod
    def _render_empty_placeholder(
        frame: ctk.CTkFrame,
        text: str,
        font: Optional[ctk.CTkFont] = None,
    ) -> None:
        StatisticsDashboardView._clear_frame(frame)
        lbl_kwargs: dict[str, Any] = {
            "text": text,
            "text_color": TEXT_MUTED,
            "anchor": "w",
        }
        if font is not None:
            lbl_kwargs["font"] = font
        lbl = ctk.CTkLabel(frame, **lbl_kwargs)
        lbl.grid(row=0, column=0, sticky="ew", pady=4)

    @staticmethod
    def _album_option_label(album: AlbumStatisticsEntry) -> str:
        if album.tag_id:
            return f"{album.titel} ({album.tag_id})"
        return album.titel or album.id or "Unbekanntes Album"

    @staticmethod
    def _album_identity_key(album: AlbumStatisticsEntry) -> str:
        return album.tag_id or album.id or album.titel

    @staticmethod
    def _format_track_metrics_line(
        track: TrackStatisticsItem,
        is_radio: bool = False,
    ) -> str:
        if is_radio:
            return (
                f"▶ {track.play_count}x  •  "
                f"✓ –  •  ⏭ –  •  "
                f"⏱ {format_duration_mmss(track.total_listen_seconds)}"
            )
        return (
            f"▶ {track.play_count}x  •  "
            f"✓ {track.completed_count} durchgehört  •  "
            f"⏭ {track.skipped_count} geskippt  •  "
            f"⏹ {track.aborted_count} abgebrochen  •  "
            f"⏱ {format_duration_mmss(track.total_listen_seconds)}"
        )

    def _update_or_rebuild_track_rows(
        self,
        parent: ctk.CTkFrame,
        cache: _TrackListCache,
        row_specs: list[tuple[str, str, str, str]],
        empty_text: str,
    ) -> bool:
        """Reuse existing track row widgets when order is unchanged; rebuild only on structural changes."""
        if not row_specs:
            sig: Any = ("empty", empty_text)
            if cache.sig == sig:
                return False
            cache.sig = sig
            cache.row_keys = None
            cache.rows.clear()
            self._render_empty_placeholder(parent, empty_text)
            return True

        sig = ("rows", tuple(row_specs))
        if cache.sig == sig:
            return False

        ordered_keys = tuple(spec[0] for spec in row_specs)
        if cache.row_keys == ordered_keys and len(cache.rows) == len(row_specs):
            for (header_lbl, metrics_lbl), (_key, title_text, metrics_text, metrics_color) in zip(
                cache.rows, row_specs
            ):
                header_lbl.configure(text=title_text)
                metrics_lbl.configure(text=metrics_text, text_color=metrics_color)
            cache.sig = sig
            return False

        self._clear_frame(parent)
        cache.rows.clear()
        for row_idx, (_key, title_text, metrics_text, metrics_color) in enumerate(row_specs):
            row_card = ctk.CTkFrame(parent, fg_color=BG_CARD_INNER, corner_radius=8)
            row_card.grid(row=row_idx, column=0, sticky="ew", pady=3)
            row_card.grid_columnconfigure(0, weight=1)

            header_lbl = ctk.CTkLabel(
                row_card,
                text=title_text,
                font=self._font_12_bold,
                text_color=TEXT_PRIMARY,
                anchor="w",
            )
            header_lbl.grid(row=0, column=0, sticky="ew", padx=10, pady=(6, 1))

            metrics_lbl = ctk.CTkLabel(
                row_card,
                text=metrics_text,
                font=self._font_11,
                text_color=metrics_color,
                anchor="w",
            )
            metrics_lbl.grid(row=1, column=0, sticky="ew", padx=10, pady=(0, 6))
            cache.rows.append((header_lbl, metrics_lbl))

        cache.row_keys = ordered_keys
        cache.sig = sig
        return True

    def set_disconnected(self) -> None:
        """Reset statistics widgets when no JoniBox connection is active."""
        self._current_overview = None
        self._album_option_map.clear()
        self._last_top_albums_sig = None
        self._top_album_row_keys = None
        self._top_album_rows.clear()
        self._top_tracks_cache.reset()
        self._detail_tracks_cache.reset()
        self._last_selector_values = ["Keine Alben"]

        self.total_listen_time_label.configure(text="–")
        self.album_plays_label.configure(text="–")
        self.track_plays_label.configure(text="–")
        self.completion_breakdown_label.configure(
            text="Durchhör-Quote: Nicht verbunden",
            text_color=TEXT_MUTED,
        )
        self.completion_rate_bar.set(0.0)
        self._render_empty_placeholder(
            self.top_albums_frame,
            "Nicht mit der JoniBox verbunden.",
        )
        self._render_empty_placeholder(
            self.top_tracks_frame,
            "Nicht mit der JoniBox verbunden.",
        )
        self.album_selector_menu.configure(values=["Keine Alben"])
        self.album_selector_var.set("Keine Alben")
        self.reset_album_stats_button.configure(state="disabled")
        self.selected_album_summary_label.configure(text="Nicht verbunden.")
        self._render_empty_placeholder(
            self.album_tracks_frame,
            "Keine Daten verfügbar.",
        )
        self._refresh_scroll_region()

    def update_statistics(self, overview: LibraryStatisticsOverview) -> None:
        """Render fresh aggregated, top-album, top-track, and per-album statistics."""
        self._current_overview = overview

        self.total_listen_time_label.configure(
            text=_format_listen_time_de(overview.total_listen_seconds)
        )
        self.album_plays_label.configure(
            text=f"{overview.total_album_plays} Starts ({overview.total_album_completions}x komplett)"
        )
        self.track_plays_label.configure(
            text=f"{overview.total_track_plays} Lieder gehört"
        )

        outcomes_total = (
            overview.total_track_completions
            + overview.total_track_skips
            + overview.total_track_aborts
        )
        if outcomes_total > 0:
            pct = int(round((overview.total_track_completions / outcomes_total) * 100.0))
            rate = overview.total_track_completions / float(outcomes_total)
            self.completion_breakdown_label.configure(
                text=(
                    f"✓ {overview.total_track_completions} durchgehört ({pct}%)  •  "
                    f"⏭ {overview.total_track_skips} geskippt  •  "
                    f"⏹ {overview.total_track_aborts} abgebrochen"
                ),
                text_color=TEXT_PRIMARY,
            )
            self.completion_rate_bar.set(max(0.0, min(1.0, rate)))
        else:
            self.completion_breakdown_label.configure(
                text="Noch keine abgeschlossenen oder geskippten Lieder (>= 10 Sek.)",
                text_color=TEXT_MUTED,
            )
            self.completion_rate_bar.set(0.0)

        layout_changed = False
        layout_changed |= self._render_top_albums(overview.albums)
        layout_changed |= self._render_top_tracks(overview.albums)
        layout_changed |= self._refresh_album_selector(overview.albums)
        if layout_changed:
            self._refresh_scroll_region()

    def _render_top_albums(self, albums: list[AlbumStatisticsEntry]) -> bool:
        if not albums:
            sig: Any = ("empty",)
            if self._last_top_albums_sig == sig:
                return False
            self._last_top_albums_sig = sig
            self._top_album_row_keys = None
            self._top_album_rows.clear()
            self._render_empty_placeholder(
                self.top_albums_frame,
                "Noch keine Alben in der Bibliothek vorhanden.",
            )
            return True

        ranked = sorted(
            albums,
            key=lambda a: (
                -a.album_stats.play_count,
                -a.album_stats.total_listen_seconds,
                a.titel.lower(),
            ),
        )
        any_played = any(album.album_stats.play_count > 0 for album in ranked)

        row_specs: list[tuple[str, str, str, str]] = []
        for rank, album in enumerate(ranked, start=1):
            if album.is_radio:
                badge = "📻 Radio"
                stats_text = (
                    f"▶ {album.album_stats.play_count}x gestartet  •  "
                    f"⏱ {format_duration_mmss(album.album_stats.total_listen_seconds)}"
                )
            else:
                badge = "📖 Hörbuch" if album.audiobook else "🎵 Album"
                stats_text = (
                    f"▶ {album.album_stats.play_count}x gestartet  •  "
                    f"✓ {album.album_stats.completed_count}x komplett  •  "
                    f"⏱ {format_duration_mmss(album.album_stats.total_listen_seconds)}"
                )
            title_text = f"#{rank}  {album.titel}  •  {album.interpret}  [{badge}]"
            stats_color = STATUS_INFO if album.album_stats.play_count > 0 else TEXT_MUTED
            row_specs.append((self._album_identity_key(album), title_text, stats_text, stats_color))

        sig = ("list", any_played, tuple(row_specs))
        if self._last_top_albums_sig == sig:
            return False

        ordered_keys = (any_played, tuple(spec[0] for spec in row_specs))
        if (
            self._top_album_row_keys == ordered_keys
            and len(self._top_album_rows) == len(row_specs)
        ):
            for (title_lbl, stats_lbl), (_key, title_text, stats_text, stats_color) in zip(
                self._top_album_rows, row_specs
            ):
                title_lbl.configure(text=title_text)
                stats_lbl.configure(text=stats_text, text_color=stats_color)
            self._last_top_albums_sig = sig
            return False

        self._clear_frame(self.top_albums_frame)
        self._top_album_rows.clear()
        row_idx = 0
        if not any_played:
            hint_lbl = ctk.CTkLabel(
                self.top_albums_frame,
                text="Noch keine Hörstatistiken vorhanden – alle Alben stehen auf 0 Starts.",
                font=self._font_12,
                text_color=TEXT_MUTED,
                anchor="w",
            )
            hint_lbl.grid(row=row_idx, column=0, sticky="ew", pady=(0, 6))
            row_idx += 1

        for album_key, title_text, stats_text, stats_color in row_specs:
            row_card = ctk.CTkFrame(
                self.top_albums_frame,
                fg_color=BG_CARD_INNER,
                corner_radius=8,
            )
            row_card.grid(row=row_idx, column=0, sticky="ew", pady=3)
            row_card.grid_columnconfigure(0, weight=1)
            row_idx += 1

            title_lbl = ctk.CTkLabel(
                row_card,
                text=title_text,
                font=self._font_12_bold,
                text_color=TEXT_PRIMARY,
                anchor="w",
            )
            title_lbl.grid(row=0, column=0, sticky="ew", padx=10, pady=(6, 1))

            stats_lbl = ctk.CTkLabel(
                row_card,
                text=stats_text,
                font=self._font_11,
                text_color=stats_color,
                anchor="w",
            )
            stats_lbl.grid(row=1, column=0, sticky="ew", padx=10, pady=(0, 6))

            details_btn = ctk.CTkButton(
                row_card,
                text="Details",
                width=74,
                height=26,
                fg_color=ACCENT_SECONDARY,
                hover_color=ACCENT_SECONDARY_HOVER,
                font=self._font_11,
                command=lambda target=album_key: self.select_album(target),
            )
            details_btn.grid(row=0, column=1, rowspan=2, padx=(6, 10), pady=6)
            self._top_album_rows.append((title_lbl, stats_lbl))

        self._top_album_row_keys = ordered_keys
        self._last_top_albums_sig = sig
        return True

    def _render_top_tracks(self, albums: list[AlbumStatisticsEntry]) -> bool:
        candidates: list[tuple[AlbumStatisticsEntry, TrackStatisticsItem]] = []
        for album in albums:
            if album.is_radio:
                continue
            for track in album.tracks:
                if track.play_count > 0:
                    candidates.append((album, track))

        candidates.sort(
            key=lambda pair: (
                -pair[1].play_count,
                -pair[1].completed_count,
                -pair[1].total_listen_seconds,
                pair[1].filename.lower(),
            )
        )

        row_specs = [
            (
                f"{self._album_identity_key(album)}::{track.filename}",
                f"#{idx + 1}  {track.filename}  ({album.titel})",
                self._format_track_metrics_line(track, is_radio=False),
                self._outcome_color(track),
            )
            for idx, (album, track) in enumerate(candidates[:8])
        ]
        return self._update_or_rebuild_track_rows(
            self.top_tracks_frame,
            self._top_tracks_cache,
            row_specs,
            "Noch keine Lieder mindestens 10 Sekunden gehört.",
        )

    @staticmethod
    def _outcome_color(track: TrackStatisticsItem) -> str:
        if track.play_count == 0:
            return TEXT_MUTED
        if track.completed_count >= (track.skipped_count + track.aborted_count):
            return STATUS_SUCCESS
        if track.aborted_count > track.skipped_count:
            return STATUS_DANGER
        return STATUS_WARNING

    def _refresh_album_selector(self, albums: list[AlbumStatisticsEntry]) -> bool:
        self._album_option_map.clear()
        if not albums:
            self._selected_album_key = None
            if self._last_selector_values != ["Keine Alben"]:
                self.album_selector_menu.configure(values=["Keine Alben"])
                self._last_selector_values = ["Keine Alben"]
            if self.album_selector_var.get() != "Keine Alben":
                self.album_selector_var.set("Keine Alben")
            self.reset_album_stats_button.configure(state="disabled")
            self.selected_album_summary_label.configure(text="Keine Alben vorhanden.")
            return self._update_or_rebuild_track_rows(
                self.album_tracks_frame,
                self._detail_tracks_cache,
                [],
                "Keine Tracks für dieses Album vorhanden.",
            )

        option_labels: list[str] = []
        selected_label: Optional[str] = None
        for album in albums:
            label = self._album_option_label(album)
            if label in self._album_option_map:
                label = f"{label} [{album.folder}]"
            self._album_option_map[label] = album
            option_labels.append(label)
            if self._selected_album_key and self._album_identity_key(album) == self._selected_album_key:
                selected_label = label

        if selected_label is None:
            selected_label = option_labels[0]
            self._selected_album_key = self._album_identity_key(self._album_option_map[selected_label])

        if option_labels != self._last_selector_values:
            self.album_selector_menu.configure(values=option_labels)
            self._last_selector_values = list(option_labels)
        if self.album_selector_var.get() != selected_label:
            self.album_selector_var.set(selected_label)
        self.reset_album_stats_button.configure(state="normal")
        return self._render_selected_album_details(self._album_option_map[selected_label])

    def _on_album_menu_selected(self, chosen_label: str) -> None:
        album = self._album_option_map.get(chosen_label)
        if album is None:
            return
        self._selected_album_key = self._album_identity_key(album)
        if self._render_selected_album_details(album):
            self._refresh_scroll_region()

    def select_album(self, tag_or_title: str) -> None:
        """Select an album in the per-album track breakdown by tag_id, id, folder, or title."""
        needle = str(tag_or_title or "").strip()
        if not needle:
            return
        for label, album in self._album_option_map.items():
            if needle in (
                label,
                album.tag_id,
                album.id,
                album.folder,
                album.titel,
            ):
                self._selected_album_key = self._album_identity_key(album)
                if self.album_selector_var.get() != label:
                    self.album_selector_var.set(label)
                if self._render_selected_album_details(album):
                    self._refresh_scroll_region()
                return

    def _render_selected_album_details(self, album: AlbumStatisticsEntry) -> bool:
        last_played = _format_last_played_de(album.album_stats.last_played_at)
        if album.is_radio:
            summary_text = (
                f"📻 Webradio  •  {album.album_stats.play_count} Starts  •  "
                f"Hörzeit: {_format_listen_time_de(album.album_stats.total_listen_seconds)}  •  "
                f"Zuletzt: {last_played}"
            )
        else:
            summary_text = (
                f"{album.album_stats.play_count} Starts  •  "
                f"{album.album_stats.completed_count}x komplett  •  "
                f"Hörzeit: {_format_listen_time_de(album.album_stats.total_listen_seconds)}  •  "
                f"Zuletzt: {last_played}"
            )
        self.selected_album_summary_label.configure(text=summary_text)
        empty_msg = (
            "Keine Sender für diese Radio-Kachel vorhanden."
            if album.is_radio
            else "Keine Tracks für dieses Album vorhanden."
        )
        row_specs = [
            (
                f"{self._album_identity_key(album)}::{track.filename}",
                track.filename,
                self._format_track_metrics_line(track, is_radio=album.is_radio),
                STATUS_INFO if album.is_radio else self._outcome_color(track),
            )
            for track in album.tracks
        ]
        return self._update_or_rebuild_track_rows(
            self.album_tracks_frame,
            self._detail_tracks_cache,
            row_specs,
            empty_msg,
        )
