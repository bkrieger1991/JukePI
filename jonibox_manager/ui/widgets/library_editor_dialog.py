"""Full library editor modal dialog for JoniBox Manager (metadata, NFC, tracks, radio, cover)."""

import io
import threading
import tkinter as tk
from tkinter import filedialog, messagebox
from typing import Any, Callable, Optional

import customtkinter as ctk
from PIL import Image
import requests

from jonibox.nfc_utils import is_nfc_tools_serial, normalize_tag_id
from jonibox_manager.radio_browser import (
    StreamCheckResult,
    generate_radio_fallback_cover,
    test_radio_stream,
)
from jonibox_manager.spotify_importer import (
    SpotifyImportError,
    generate_fallback_cover_image,
    normalize_cover_image,
)
from jonibox_manager.transport import TransportError
from jonibox_manager.ui.theme import (
    ACCENT_HOVER,
    ACCENT_PRIMARY,
    ACCENT_SECONDARY,
    ACCENT_SECONDARY_HOVER,
    BG_CARD,
    BG_CARD_INNER,
    BG_PRIMARY,
    BORDER_SUBTLE,
    STATUS_DANGER,
    STATUS_DANGER_HOVER,
    STATUS_INFO,
    STATUS_SUCCESS,
    STATUS_WARNING,
    TEXT_MUTED,
    TEXT_PRIMARY,
    format_duration_mmss,
)
from jonibox_manager.ui.widgets.scrollable_panel import ScrollablePanel


class LibraryEditorDialog(ctk.CTkToplevel):
    """Modal editor for updating deployed albums, audiobooks, radio stations, covers, and NFC tags."""

    def __init__(
        self,
        master: Any,
        album: dict[str, Any],
        on_save: Optional[
            Callable[[str, dict[str, Any], Optional[bytes]], tuple[bool, str]]
        ] = None,
        on_delete: Optional[Callable[[str], bool]] = None,
        on_adopt_tag: Optional[Callable[[], Optional[str]]] = None,
        on_reset_progress: Optional[Callable[[str], bool]] = None,
        on_reset_statistics: Optional[Callable[[str], bool]] = None,
        on_test_stream: Optional[Callable[[str], StreamCheckResult]] = None,
        fetch_cover_bytes: Optional[Callable[[str], Optional[bytes]]] = None,
        fetch_statistics: Optional[Callable[[str], Optional[dict[str, Any]]]] = None,
    ) -> None:
        super().__init__(master)
        self.album: dict[str, Any] = dict(album)
        self.album_id: str = str(
            album.get("id") or album.get("folder") or album.get("tag_id") or ""
        ).strip()
        self.media_type: str = str(
            album.get("media_type") or album.get("type") or "album"
        ).strip().lower()
        self.is_radio: bool = self.media_type == "radio"

        self._on_save = on_save
        self._on_delete = on_delete
        self._on_adopt_tag = on_adopt_tag
        self._on_reset_progress = on_reset_progress
        self._on_reset_statistics = on_reset_statistics
        self._on_test_stream = on_test_stream or test_radio_stream
        self._fetch_cover_bytes = fetch_cover_bytes
        self._fetch_statistics = fetch_statistics

        self._closing: bool = False
        self._cover_ctk_image: Optional[ctk.CTkImage] = None
        self._pending_cover_bytes: Optional[bytes] = None
        self._track_entries: list[tuple[str, int, ctk.CTkEntry]] = []
        self._station_rows_data: list[dict[str, str]] = []
        self._station_row_widgets: list[tuple[ctk.CTkEntry, ctk.CTkEntry, ctk.CTkEntry]] = []

        self._font_11 = ctk.CTkFont(size=11)
        self._font_12 = ctk.CTkFont(size=12)
        self._font_12_bold = ctk.CTkFont(size=12, weight="bold")
        self._font_14_bold = ctk.CTkFont(size=14, weight="bold")

        title_text = str(album.get("titel") or album.get("folder") or "Kachel").strip()
        self.title(f"✏️ Kachel bearbeiten – {title_text}")
        self.geometry("760x720")
        self.minsize(640, 560)
        self.configure(fg_color=BG_PRIMARY)
        self.transient(master)
        try:
            self.grab_set()
        except tk.TclError:
            pass

        self.grid_columnconfigure(0, weight=1)
        self.grid_rowconfigure(0, weight=1)

        self.body_scroll = ScrollablePanel(self, fg_color="transparent")
        self.body_scroll.grid(row=0, column=0, sticky="nsew", padx=14, pady=(14, 6))
        self.body_scroll.grid_columnconfigure(0, weight=1)

        self._build_header_and_cover_section()
        self._build_nfc_section()
        if self.is_radio:
            self._build_radio_stations_section()
        else:
            self._build_tracks_section()
        self._build_statistics_section()
        self._build_footer()

        self.protocol("WM_DELETE_WINDOW", self.close)
        self._load_initial_cover_and_stats_async()

    def _build_header_and_cover_section(self) -> None:
        card = ctk.CTkFrame(
            self.body_scroll,
            fg_color=BG_CARD,
            corner_radius=12,
            border_width=1,
            border_color=BORDER_SUBTLE,
        )
        card.grid(row=0, column=0, sticky="ew", pady=(0, 10))
        card.grid_columnconfigure(1, weight=1)

        left_col = ctk.CTkFrame(card, fg_color="transparent")
        left_col.grid(row=0, column=0, padx=14, pady=14, sticky="n")

        self.cover_label = ctk.CTkLabel(
            left_col,
            text="",
            width=140,
            height=140,
            fg_color=BG_CARD_INNER,
            corner_radius=10,
        )
        self.cover_label.grid(row=0, column=0, pady=(0, 8))
        fallback = (
            generate_radio_fallback_cover(
                str(self.album.get("titel") or "Webradio"),
                str(self.album.get("interpret") or ""),
            )
            if self.is_radio
            else generate_fallback_cover_image(
                str(self.album.get("titel") or "JoniBox"),
                str(self.album.get("interpret") or ""),
            )
        )
        self._render_cover_bytes(fallback)

        ctk.CTkButton(
            left_col,
            text="🖼 Bild wählen …",
            width=140,
            height=30,
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            command=self._choose_cover_file,
        ).grid(row=1, column=0, pady=(0, 6))

        right_col = ctk.CTkFrame(card, fg_color="transparent")
        right_col.grid(row=0, column=1, sticky="nsew", padx=(0, 14), pady=14)
        right_col.grid_columnconfigure(1, weight=1)

        ctk.CTkLabel(
            right_col,
            text="Titel:",
            font=self._font_12,
            text_color=TEXT_MUTED,
        ).grid(row=0, column=0, sticky="w", padx=(0, 10), pady=(0, 8))

        self.titel_entry = ctk.CTkEntry(right_col, height=34)
        self.titel_entry.insert(0, str(self.album.get("titel") or ""))
        self.titel_entry.grid(row=0, column=1, sticky="ew", pady=(0, 8))

        ctk.CTkLabel(
            right_col,
            text="Untertitel:" if self.is_radio else "Interpret:",
            font=self._font_12,
            text_color=TEXT_MUTED,
        ).grid(row=1, column=0, sticky="w", padx=(0, 10), pady=(0, 8))

        self.interpret_entry = ctk.CTkEntry(right_col, height=34)
        self.interpret_entry.insert(0, str(self.album.get("interpret") or ""))
        self.interpret_entry.grid(row=1, column=1, sticky="ew", pady=(0, 8))

        ctk.CTkLabel(
            right_col,
            text="Cover-URL:",
            font=self._font_12,
            text_color=TEXT_MUTED,
        ).grid(row=2, column=0, sticky="w", padx=(0, 10), pady=(0, 8))

        cover_url_row = ctk.CTkFrame(right_col, fg_color="transparent")
        cover_url_row.grid(row=2, column=1, sticky="ew", pady=(0, 8))
        cover_url_row.grid_columnconfigure(0, weight=1)

        self.cover_url_entry = ctk.CTkEntry(
            cover_url_row,
            placeholder_text="https://.../cover.jpg (optional)",
            height=32,
        )
        self.cover_url_entry.grid(row=0, column=0, sticky="ew", padx=(0, 6))

        ctk.CTkButton(
            cover_url_row,
            text="🌐 Laden",
            width=82,
            height=32,
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            command=self._load_cover_from_url,
        ).grid(row=0, column=1)

        self.audiobook_var = ctk.BooleanVar(value=bool(self.album.get("audiobook", False)))
        if not self.is_radio:
            self.audiobook_switch = ctk.CTkSwitch(
                right_col,
                text="📖 Als Hörbuch markieren (Hörfortschritt speichern)",
                variable=self.audiobook_var,
                progress_color=ACCENT_PRIMARY,
                font=self._font_12,
                text_color=TEXT_PRIMARY,
            )
            self.audiobook_switch.grid(row=3, column=0, columnspan=2, sticky="w", pady=(2, 6))

            saved_idx = int(self.album.get("saved_track_index") or 0)
            saved_pos = float(self.album.get("saved_time_pos") or 0.0)
            prog_row = ctk.CTkFrame(right_col, fg_color="transparent")
            prog_row.grid(row=4, column=0, columnspan=2, sticky="ew", pady=(2, 0))
            prog_row.grid_columnconfigure(0, weight=1)

            self.progress_label = ctk.CTkLabel(
                prog_row,
                text=(
                    f"Gespeicherter Stand: Titel {saved_idx + 1} • {format_duration_mmss(saved_pos)}"
                    if (saved_idx > 0 or saved_pos > 0)
                    else "Gespeicherter Stand: Anfang (00:00)"
                ),
                font=self._font_11,
                text_color=TEXT_MUTED,
                anchor="w",
            )
            self.progress_label.grid(row=0, column=0, sticky="w")

            self.reset_progress_button = ctk.CTkButton(
                prog_row,
                text="↺ Fortschritt zurücksetzen",
                width=175,
                height=28,
                fg_color=ACCENT_SECONDARY,
                hover_color=ACCENT_SECONDARY_HOVER,
                command=self._handle_reset_progress,
            )
            self.reset_progress_button.grid(row=0, column=1, sticky="e")

    def _build_nfc_section(self) -> None:
        card = ctk.CTkFrame(
            self.body_scroll,
            fg_color=BG_CARD,
            corner_radius=12,
            border_width=1,
            border_color=BORDER_SUBTLE,
        )
        card.grid(row=1, column=0, sticky="ew", pady=(0, 10))
        card.grid_columnconfigure(1, weight=1)

        ctk.CTkLabel(
            card,
            text="📡 NFC-Kachel-Zuweisung",
            font=self._font_14_bold,
            text_color=TEXT_PRIMARY,
            anchor="w",
        ).grid(row=0, column=0, columnspan=4, sticky="w", padx=14, pady=(12, 8))

        ctk.CTkLabel(
            card,
            text="Kachel-UID:",
            font=self._font_12,
            text_color=TEXT_MUTED,
        ).grid(row=1, column=0, padx=(14, 8), pady=(0, 12), sticky="w")

        self.tag_id_entry = ctk.CTkEntry(
            card,
            placeholder_text="Leer lassen für „Ohne Kachel“ oder UID / 7-Byte Hex eingeben",
            height=34,
        )
        self.tag_id_entry.insert(0, str(self.album.get("tag_id") or ""))
        self.tag_id_entry.grid(row=1, column=1, sticky="ew", padx=(0, 8), pady=(0, 12))
        self.tag_id_entry.bind("<FocusOut>", lambda _e: self.normalize_tag_entry())
        self.tag_id_entry.bind("<Return>", lambda _e: self.normalize_tag_entry())

        self.clear_tag_button = ctk.CTkButton(
            card,
            text="✕ Lösen",
            width=80,
            height=34,
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            command=lambda: self.set_tag_id(""),
        )
        self.clear_tag_button.grid(row=1, column=2, padx=(0, 6), pady=(0, 12))

        self.adopt_tag_button = ctk.CTkButton(
            card,
            text="⚡ Von Box übernehmen",
            width=165,
            height=34,
            fg_color=ACCENT_PRIMARY,
            hover_color=ACCENT_HOVER,
            command=self._handle_adopt_tag,
        )
        self.adopt_tag_button.grid(row=1, column=3, padx=(0, 14), pady=(0, 12))

    def _build_tracks_section(self) -> None:
        card = ctk.CTkFrame(
            self.body_scroll,
            fg_color=BG_CARD,
            corner_radius=12,
            border_width=1,
            border_color=BORDER_SUBTLE,
        )
        card.grid(row=2, column=0, sticky="ew", pady=(0, 10))
        card.grid_columnconfigure(0, weight=1)

        ctk.CTkLabel(
            card,
            text="🎵 Anzeigenamen der Titel (album.json)",
            font=self._font_14_bold,
            text_color=TEXT_PRIMARY,
            anchor="w",
        ).grid(row=0, column=0, sticky="w", padx=14, pady=(12, 8))

        tracks_list = self.album.get("tracks") or []
        if not tracks_list:
            files = self.album.get("files") or []
            tracks_list = [{"file": f, "title": f, "duration": 0} for f in files]

        rows_container = ctk.CTkFrame(card, fg_color="transparent")
        rows_container.grid(row=1, column=0, sticky="ew", padx=14, pady=(0, 12))
        rows_container.grid_columnconfigure(1, weight=1)

        if not tracks_list:
            ctk.CTkLabel(
                rows_container,
                text="Keine Titel vorhanden.",
                font=self._font_12,
                text_color=TEXT_MUTED,
            ).grid(row=0, column=0, sticky="w")
            return

        for idx, track in enumerate(tracks_list):
            if not isinstance(track, dict):
                continue
            fname = str(track.get("file") or "")
            title = str(track.get("title") or fname)
            duration = int(round(float(track.get("duration") or 0)))
            dur_str = format_duration_mmss(duration) if duration > 0 else ""

            lbl_text = f"{idx + 1:02d}."
            ctk.CTkLabel(
                rows_container,
                text=lbl_text,
                width=32,
                font=self._font_12_bold,
                text_color=TEXT_MUTED,
                anchor="w",
            ).grid(row=idx, column=0, padx=(0, 8), pady=3, sticky="w")

            entry = ctk.CTkEntry(rows_container, height=30)
            entry.insert(0, title)
            entry.grid(row=idx, column=1, sticky="ew", padx=(0, 8), pady=3)

            meta_text = f"{fname}" + (f" ({dur_str})" if dur_str else "")
            ctk.CTkLabel(
                rows_container,
                text=meta_text,
                font=self._font_11,
                text_color=TEXT_MUTED,
                anchor="e",
            ).grid(row=idx, column=2, pady=3, sticky="e")

            self._track_entries.append((fname, duration, entry))

    def _build_radio_stations_section(self) -> None:
        card = ctk.CTkFrame(
            self.body_scroll,
            fg_color=BG_CARD,
            corner_radius=12,
            border_width=1,
            border_color=BORDER_SUBTLE,
        )
        card.grid(row=2, column=0, sticky="ew", pady=(0, 10))
        card.grid_columnconfigure(0, weight=1)

        header = ctk.CTkFrame(card, fg_color="transparent")
        header.grid(row=0, column=0, sticky="ew", padx=14, pady=(12, 8))
        header.grid_columnconfigure(0, weight=1)

        ctk.CTkLabel(
            header,
            text="📻 Webradio-Senderliste",
            font=self._font_14_bold,
            text_color=TEXT_PRIMARY,
            anchor="w",
        ).grid(row=0, column=0, sticky="w")

        ctk.CTkButton(
            header,
            text="+ Sender hinzufügen",
            width=155,
            height=28,
            fg_color=ACCENT_PRIMARY,
            hover_color=ACCENT_HOVER,
            command=self.add_radio_station_row,
        ).grid(row=0, column=1, sticky="e")

        self.stations_container = ctk.CTkFrame(card, fg_color="transparent")
        self.stations_container.grid(row=1, column=0, sticky="ew", padx=14, pady=(0, 8))
        self.stations_container.grid_columnconfigure(0, weight=1)

        self.radio_test_label = ctk.CTkLabel(
            card,
            text="",
            font=self._font_11,
            text_color=TEXT_MUTED,
            anchor="w",
        )
        self.radio_test_label.grid(row=2, column=0, sticky="ew", padx=14, pady=(0, 10))

        raw_stations = self.album.get("stations") or []
        if raw_stations and isinstance(raw_stations, list):
            for st in raw_stations:
                if isinstance(st, dict):
                    self._station_rows_data.append(
                        {
                            "name": str(st.get("name") or ""),
                            "stream_url": str(st.get("stream_url") or ""),
                            "subtitle": str(st.get("subtitle") or ""),
                        }
                    )
        if not self._station_rows_data and self.album.get("stream_url"):
            self._station_rows_data.append(
                {
                    "name": str(self.album.get("titel") or "Webradio"),
                    "stream_url": str(self.album.get("stream_url") or ""),
                    "subtitle": str(self.album.get("interpret") or ""),
                }
            )
        self._render_station_rows()

    def _sync_station_rows_from_widgets(self) -> None:
        updated: list[dict[str, str]] = []
        for name_entry, url_entry, sub_entry in self._station_row_widgets:
            updated.append(
                {
                    "name": name_entry.get().strip(),
                    "stream_url": url_entry.get().strip(),
                    "subtitle": sub_entry.get().strip(),
                }
            )
        if updated:
            self._station_rows_data = updated

    def _render_station_rows(self) -> None:
        for child in self.stations_container.winfo_children():
            child.destroy()
        self._station_row_widgets.clear()

        for idx, st in enumerate(self._station_rows_data):
            row = ctk.CTkFrame(self.stations_container, fg_color=BG_CARD_INNER, corner_radius=8)
            row.grid(row=idx, column=0, sticky="ew", pady=(0, 6))
            row.grid_columnconfigure(1, weight=1)

            name_entry = ctk.CTkEntry(row, placeholder_text="Sendername", width=150, height=30)
            name_entry.insert(0, st.get("name", ""))
            name_entry.grid(row=0, column=0, padx=(8, 6), pady=6, sticky="w")

            url_entry = ctk.CTkEntry(row, placeholder_text="https://.../stream.mp3", height=30)
            url_entry.insert(0, st.get("stream_url", ""))
            url_entry.grid(row=0, column=1, padx=(0, 6), pady=6, sticky="ew")

            sub_entry = ctk.CTkEntry(row, placeholder_text="Untertitel", width=120, height=30)
            sub_entry.insert(0, st.get("subtitle", ""))
            sub_entry.grid(row=0, column=2, padx=(0, 6), pady=6, sticky="e")

            btns = ctk.CTkFrame(row, fg_color="transparent")
            btns.grid(row=0, column=3, padx=(0, 8), pady=6, sticky="e")

            ctk.CTkButton(
                btns,
                text="▶",
                width=30,
                height=28,
                fg_color=ACCENT_PRIMARY,
                hover_color=ACCENT_HOVER,
                command=lambda u=url_entry: self._test_station_url(u.get().strip()),
            ).grid(row=0, column=0, padx=2)

            ctk.CTkButton(
                btns,
                text="▲",
                width=28,
                height=28,
                fg_color=ACCENT_SECONDARY,
                hover_color=ACCENT_SECONDARY_HOVER,
                command=lambda i=idx: self._move_station_row(i, -1),
            ).grid(row=0, column=1, padx=2)

            ctk.CTkButton(
                btns,
                text="▼",
                width=28,
                height=28,
                fg_color=ACCENT_SECONDARY,
                hover_color=ACCENT_SECONDARY_HOVER,
                command=lambda i=idx: self._move_station_row(i, 1),
            ).grid(row=0, column=2, padx=2)

            ctk.CTkButton(
                btns,
                text="✖",
                width=28,
                height=28,
                fg_color=STATUS_DANGER,
                hover_color=STATUS_DANGER_HOVER,
                command=lambda i=idx: self._remove_station_row(i),
            ).grid(row=0, column=3, padx=2)

            self._station_row_widgets.append((name_entry, url_entry, sub_entry))

    def add_radio_station_row(
        self,
        name: str = "",
        stream_url: str = "",
        subtitle: str = "",
    ) -> None:
        """Append a new editable station row in radio editor mode."""
        if not self.is_radio:
            return
        self._sync_station_rows_from_widgets()
        self._station_rows_data.append(
            {"name": name, "stream_url": stream_url, "subtitle": subtitle}
        )
        self._render_station_rows()

    def _move_station_row(self, index: int, delta: int) -> None:
        self._sync_station_rows_from_widgets()
        target = index + delta
        if not (0 <= index < len(self._station_rows_data) and 0 <= target < len(self._station_rows_data)):
            return
        self._station_rows_data[index], self._station_rows_data[target] = (
            self._station_rows_data[target],
            self._station_rows_data[index],
        )
        self._render_station_rows()

    def _remove_station_row(self, index: int) -> None:
        self._sync_station_rows_from_widgets()
        if len(self._station_rows_data) <= 1:
            self.set_feedback("Mindestens ein Radiosender muss erhalten bleiben.", is_error=True)
            return
        if 0 <= index < len(self._station_rows_data):
            self._station_rows_data.pop(index)
            self._render_station_rows()

    def _test_station_url(self, stream_url: str) -> None:
        if not stream_url:
            self.radio_test_label.configure(text="Bitte zuerst eine Stream-URL eingeben.", text_color=STATUS_WARNING)
            return
        self.radio_test_label.configure(text="Prüfe Stream …", text_color=STATUS_INFO)

        def _work() -> None:
            result = self._on_test_stream(stream_url)
            if self._closing:
                return
            self.after(0, lambda: self._apply_stream_test_result(result))

        threading.Thread(target=_work, daemon=True).start()

    def _apply_stream_test_result(self, result: StreamCheckResult) -> None:
        if result.reachable:
            info = ", ".join(p for p in (result.icy_name, result.content_type) if p)
            msg = f"✓ Stream erreichbar ({info})" if info else "✓ Stream erreichbar"
            self.radio_test_label.configure(text=msg, text_color=STATUS_SUCCESS)
        else:
            self.radio_test_label.configure(
                text=f"✖ {result.error_message or 'Stream nicht erreichbar.'}",
                text_color=STATUS_DANGER,
            )

    def _build_statistics_section(self) -> None:
        card = ctk.CTkFrame(
            self.body_scroll,
            fg_color=BG_CARD,
            corner_radius=12,
            border_width=1,
            border_color=BORDER_SUBTLE,
        )
        card.grid(row=3, column=0, sticky="ew", pady=(0, 6))
        card.grid_columnconfigure(0, weight=1)

        ctk.CTkLabel(
            card,
            text="📊 Hörstatistiken für dieses Album",
            font=self._font_14_bold,
            text_color=TEXT_PRIMARY,
            anchor="w",
        ).grid(row=0, column=0, sticky="w", padx=14, pady=(12, 4))

        row = ctk.CTkFrame(card, fg_color="transparent")
        row.grid(row=1, column=0, sticky="ew", padx=14, pady=(0, 12))
        row.grid_columnconfigure(0, weight=1)

        self.stats_summary_label = ctk.CTkLabel(
            row,
            text="Lade Statistik …",
            font=self._font_12,
            text_color=TEXT_MUTED,
            anchor="w",
        )
        self.stats_summary_label.grid(row=0, column=0, sticky="w")

        self.reset_stats_button = ctk.CTkButton(
            row,
            text="↺ Statistik zurücksetzen",
            width=175,
            height=28,
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            command=self._handle_reset_statistics,
        )
        self.reset_stats_button.grid(row=0, column=1, sticky="e")

    def _build_footer(self) -> None:
        footer = ctk.CTkFrame(self, fg_color="transparent")
        footer.grid(row=1, column=0, sticky="ew", padx=14, pady=(0, 14))
        footer.grid_columnconfigure(1, weight=1)

        self.feedback_label = ctk.CTkLabel(
            footer,
            text="",
            font=self._font_12,
            text_color=TEXT_MUTED,
            anchor="w",
        )
        self.feedback_label.grid(row=0, column=0, columnspan=4, sticky="ew", pady=(0, 8))

        self.delete_button = ctk.CTkButton(
            footer,
            text="🗑 Löschen",
            width=110,
            height=36,
            fg_color=STATUS_DANGER,
            hover_color=STATUS_DANGER_HOVER,
            command=self._handle_delete,
        )
        self.delete_button.grid(row=1, column=0, sticky="w")

        ctk.CTkFrame(footer, fg_color="transparent").grid(row=1, column=1, sticky="ew")

        ctk.CTkButton(
            footer,
            text="Abbrechen",
            width=110,
            height=36,
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            command=self.close,
        ).grid(row=1, column=2, padx=(0, 8))

        self.save_button = ctk.CTkButton(
            footer,
            text="💾 Speichern",
            width=145,
            height=36,
            fg_color=ACCENT_PRIMARY,
            hover_color=ACCENT_HOVER,
            command=self.save_changes,
        )
        self.save_button.grid(row=1, column=3)

    def _render_cover_bytes(self, image_bytes: Optional[bytes]) -> None:
        if not image_bytes:
            return
        try:
            with Image.open(io.BytesIO(image_bytes)) as opened:
                pil_img = opened.convert("RGB")
            ctk_img = ctk.CTkImage(light_image=pil_img, dark_image=pil_img, size=(140, 140))
            self._cover_ctk_image = ctk_img
            self.cover_label.configure(image=ctk_img, text="")
        except Exception:
            pass

    def _load_initial_cover_and_stats_async(self) -> None:
        def _work() -> None:
            if self._fetch_cover_bytes is not None:
                raw_cover = self._fetch_cover_bytes(self.album_id)
                if raw_cover and not self._closing:
                    self.after(0, lambda: self._render_cover_bytes(raw_cover))
            if self._fetch_statistics is not None:
                stats_res = self._fetch_statistics(self.album_id)
                if not self._closing:
                    self.after(0, lambda: self._apply_statistics_payload(stats_res))
            elif not self._closing:
                self.after(0, lambda: self.stats_summary_label.configure(text="Keine Statistik verfügbar."))

        threading.Thread(target=_work, daemon=True).start()

    def _apply_statistics_payload(self, stats_res: Optional[dict[str, Any]]) -> None:
        if not isinstance(stats_res, dict):
            self.stats_summary_label.configure(text="Keine Statistik verfügbar.")
            return
        a_stats = stats_res.get("album_stats") or {}
        plays = int(a_stats.get("play_count") or 0)
        completed = int(a_stats.get("completed_count") or 0)
        secs = float(a_stats.get("total_listen_seconds") or 0.0)
        if self.is_radio:
            self.stats_summary_label.configure(
                text=f"▶ {plays}x gestartet  •  ⏱ {format_duration_mmss(secs)} gehört"
            )
        else:
            self.stats_summary_label.configure(
                text=f"▶ {plays}x gestartet  •  ✓ {completed}x komplett  •  ⏱ {format_duration_mmss(secs)} gehört"
            )

    def _choose_cover_file(self) -> Optional[str]:
        selected = filedialog.askopenfilename(
            parent=self,
            title="Neues Cover-Bild auswählen",
            filetypes=[("Bilder", "*.jpg *.jpeg *.png *.webp *.bmp")],
        )
        if not selected:
            return None
        try:
            with open(selected, "rb") as handle:
                raw = handle.read()
            normalized = normalize_cover_image(raw)
            self._pending_cover_bytes = normalized
            self._render_cover_bytes(normalized)
            self.set_feedback("✓ Neues Cover für Speicherung vorgemerkt.", is_error=False)
        except Exception as exc:
            self.set_feedback(f"✗ Cover konnte nicht geladen werden: {exc}", is_error=True)
        return selected

    def _load_cover_from_url(self) -> None:
        url = self.cover_url_entry.get().strip()
        if not url:
            return
        self.set_feedback("Lade Cover-URL …", is_error=False)

        def _work() -> None:
            try:
                resp = requests.get(url, timeout=8.0)
                if not resp.ok or not resp.content:
                    raise SpotifyImportError(f"HTTP {resp.status_code}")
                normalized = normalize_cover_image(bytes(resp.content))
                if not self._closing:
                    self.after(0, lambda: self._apply_loaded_url_cover(normalized))
            except Exception as exc:
                if not self._closing:
                    self.after(0, lambda m=str(exc): self.set_feedback(f"✗ Cover-URL Fehler: {m}", is_error=True))

        threading.Thread(target=_work, daemon=True).start()

    def _apply_loaded_url_cover(self, normalized: bytes) -> None:
        self._pending_cover_bytes = normalized
        self._render_cover_bytes(normalized)
        self.set_feedback("✓ Cover von URL geladen (Speichern zum Übernehmen).", is_error=False)

    def normalize_tag_entry(self) -> str:
        """Normalize NFC Tools hex serials inside tag_id_entry."""
        raw = self.tag_id_entry.get().strip()
        if not raw:
            return ""
        normalized = normalize_tag_id(raw)
        if is_nfc_tools_serial(raw) and normalized != raw:
            self.set_tag_id(normalized)
        return normalized

    def set_tag_id(self, tag_id: str) -> None:
        """Populate the dialog's NFC tag input field."""
        self.tag_id_entry.delete(0, "end")
        if tag_id:
            self.tag_id_entry.insert(0, str(tag_id).strip())

    def _handle_adopt_tag(self) -> None:
        if self._on_adopt_tag is None:
            return
        try:
            tag = self._on_adopt_tag()
        except TransportError as exc:
            self.set_feedback(f"✗ {exc}", is_error=True)
            return
        if tag:
            self.set_tag_id(tag)
            self.set_feedback(f"✓ Kachel „{tag}“ von der Box übernommen.", is_error=False)
        else:
            self.set_feedback("Keine neue unbekannte Kachel auf der JoniBox gefunden.", is_error=True)

    def _handle_reset_progress(self) -> None:
        if self._on_reset_progress is None:
            return
        if self._on_reset_progress(self.album_id):
            if hasattr(self, "progress_label"):
                self.progress_label.configure(text="Gespeicherter Stand: Anfang (00:00)")
            self.set_feedback("✓ Hörbuch-Fortschritt zurückgesetzt.", is_error=False)

    def _handle_reset_statistics(self) -> None:
        if self._on_reset_statistics is None:
            return
        if self._on_reset_statistics(self.album_id):
            self.stats_summary_label.configure(text="▶ 0x gestartet  •  ⏱ 00:00 gehört")
            self.set_feedback("✓ Album-Statistik zurückgesetzt.", is_error=False)

    def _handle_delete(self) -> None:
        if self._on_delete is None:
            return
        if self._on_delete(self.album_id):
            self.close()

    def build_changes_payload(self) -> dict[str, Any]:
        """Collect all edited metadata, tag, track titles, or radio stations into a PATCH payload."""
        titel = self.titel_entry.get().strip()
        interpret = self.interpret_entry.get().strip()
        tag_id = self.normalize_tag_entry()
        payload: dict[str, Any] = {
            "titel": titel,
            "interpret": interpret,
            "tag_id": tag_id,
        }
        if self.is_radio:
            self._sync_station_rows_from_widgets()
            clean_stations = [
                {
                    "name": st["name"] or titel or "Webradio",
                    "stream_url": st["stream_url"],
                    "subtitle": st["subtitle"],
                }
                for st in self._station_rows_data
                if st.get("stream_url")
            ]
            payload["stations"] = clean_stations
            if clean_stations:
                payload["stream_url"] = clean_stations[0]["stream_url"]
        else:
            payload["audiobook"] = bool(self.audiobook_var.get())
            if self._track_entries:
                payload["tracks"] = [
                    {
                        "file": fname,
                        "title": entry.get().strip() or fname,
                        "duration": duration,
                    }
                    for fname, duration, entry in self._track_entries
                ]
        return payload

    def save_changes(self, force_reassign: bool = False) -> bool:
        """Validate and persist edits via the on_save callback."""
        payload = self.build_changes_payload()
        if not payload["titel"]:
            self.set_feedback("✗ Bitte einen Titel eingeben.", is_error=True)
            return False
        if self.is_radio and not payload.get("stations"):
            self.set_feedback("✗ Mindestens eine gültige Stream-URL angeben.", is_error=True)
            return False
        if force_reassign:
            payload["force_reassign"] = True

        if self._on_save is None:
            return False

        ok, msg = self._on_save(self.album_id, payload, self._pending_cover_bytes)
        if ok:
            self.close()
            return True

        if msg == "__CONFLICT_REASSIGN__":
            return False

        self.set_feedback(f"✗ {msg}", is_error=True)
        return False

    def set_feedback(self, message: str, is_error: bool = False) -> None:
        """Display inline status or validation feedback in the dialog footer."""
        self.feedback_label.configure(
            text=message,
            text_color=STATUS_DANGER if is_error else STATUS_SUCCESS,
        )

    def close(self) -> None:
        """Release image references and close the modal dialog."""
        self._closing = True
        self._cover_ctk_image = None
        try:
            self.grab_release()
        except Exception:
            pass
        self.destroy()
