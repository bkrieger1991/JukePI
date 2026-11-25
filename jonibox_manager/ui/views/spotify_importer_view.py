"""All-in-One Spotify album importer and library management view."""

from dataclasses import dataclass
import io
from tkinter import filedialog
from typing import Any, Callable, Optional, Sequence, Union

import customtkinter as ctk
from PIL import Image

from jonibox_manager.models import (
    ImportProgressUpdate,
    PreparedAlbumEntry,
    SpotifyAlbumMetadata,
    SpotifyTrackPreview,
)
from jonibox_manager.radio_browser import (
    CURATED_KIDS_PRESETS,
    RadioStationPreset,
    StreamCheckResult,
    generate_radio_fallback_cover,
)
from jonibox_manager.spotify_importer import (
    DEFAULT_SMB_SHARE_ROOT,
    generate_fallback_cover_image,
    is_nfc_tools_serial,
    normalize_cover_image,
    normalize_tag_id,
)
from jonibox_manager.ui.theme import (
    ACCENT_HOVER,
    ACCENT_PRIMARY,
    ACCENT_SECONDARY,
    ACCENT_SECONDARY_HOVER,
    BG_CARD,
    BG_CARD_INNER,
    BORDER_SUBTLE,
    STATUS_DANGER,
    STATUS_DANGER_HOVER,
    STATUS_INFO,
    STATUS_SUCCESS,
    STATUS_WARNING,
    TEXT_MUTED,
    TEXT_PRIMARY,
    create_section_card,
    format_duration_mmss,
)
from jonibox_manager.ui.widgets.scrollable_panel import ScrollablePanel

_TRANSFER_MODE_LABELS: dict[str, str] = {
    "Automatisch (SMB / REST-API)": "auto",
    "REST-API Upload (HTTP ZIP)": "rest",
    "Direkter SMB-Transfer (Netzlaufwerk)": "smb",
}
_TRANSFER_MODE_REVERSE: dict[str, str] = {v: k for k, v in _TRANSFER_MODE_LABELS.items()}

_SOURCE_MODE_LABELS: dict[str, str] = {
    "🎵 Spotify-Link": "spotify",
    "📁 Lokales Verzeichnis": "local",
    "📻 Webradio": "radio",
}
_SOURCE_MODE_REVERSE: dict[str, str] = {v: k for k, v in _SOURCE_MODE_LABELS.items()}

_DEFAULT_TAG_HINT = (
    "Hinweis: Optional – ohne Kachel hochladen und später per Handy-PWA zuweisen, "
    "oder „Übernehmen“ / 7-Byte NFC-Tools Seriennummer nutzen."
)

_TRACK_ROW_STYLES: dict[str, tuple[str, str, str]] = {
    "pending": (BG_CARD, BORDER_SUBTLE, TEXT_MUTED),
    "excluded": ("#161A22", BORDER_SUBTLE, TEXT_MUTED),
    "active": ("#1E3A5F", ACCENT_PRIMARY, STATUS_INFO),
    "success": ("#193829", STATUS_SUCCESS, STATUS_SUCCESS),
    "error": ("#3D1E24", STATUS_DANGER, STATUS_DANGER),
}


@dataclass
class _TrackRowWidgets:
    """UI widget references and state for a single track row in the preview list."""

    track_number: int
    frame: ctk.CTkFrame
    checkbox_var: ctk.BooleanVar
    checkbox: ctk.CTkCheckBox
    title_label: ctk.CTkLabel
    meta_label: ctk.CTkLabel
    status_label: ctk.CTkLabel
    status: str = "pending"


class SpotifyImporterView(ScrollablePanel):
    """Wizard view for Spotify metadata preview, tag adoption, download, and deployment."""

    def __init__(
        self,
        master: Any,
        on_load_metadata: Optional[Callable[[], None]] = None,
        on_adopt_tag: Optional[Callable[[], None]] = None,
        on_deploy_album: Optional[Callable[[], None]] = None,
        on_prepare_album: Optional[Callable[[], None]] = None,
        on_cancel_import: Optional[Callable[[], None]] = None,
        on_refresh_prepared: Optional[Callable[[], None]] = None,
        on_deploy_prepared_album: Optional[Callable[[str], None]] = None,
        on_load_prepared_album: Optional[Callable[[str], None]] = None,
        on_delete_prepared_album: Optional[Callable[[str], None]] = None,
        on_refresh_library: Optional[Callable[[], None]] = None,
        on_delete_album: Optional[Callable[[str], None]] = None,
        on_edit_album: Optional[Callable[[dict[str, Any]], None]] = None,
        on_search_radio: Optional[Callable[[], None]] = None,
        on_test_radio_stream: Optional[Callable[[], None]] = None,
        default_smb_path: str = DEFAULT_SMB_SHARE_ROOT,
        **kwargs: Any,
    ) -> None:
        kwargs.setdefault("fg_color", "transparent")
        super().__init__(master, **kwargs)

        self._on_load_metadata = on_load_metadata
        self._on_adopt_tag = on_adopt_tag
        self._on_deploy_album = on_deploy_album
        self._on_prepare_album = on_prepare_album
        self._on_cancel_import = on_cancel_import
        self._on_refresh_prepared = on_refresh_prepared
        self._on_deploy_prepared_album = on_deploy_prepared_album
        self._on_load_prepared_album = on_load_prepared_album
        self._on_delete_prepared_album = on_delete_prepared_album
        self._on_refresh_library = on_refresh_library
        self._on_delete_album = on_delete_album
        self._on_edit_album = on_edit_album
        self._on_search_radio = on_search_radio
        self._on_test_radio_stream = on_test_radio_stream

        self._current_metadata: Optional[SpotifyAlbumMetadata] = None
        self._cover_ctk_image: Optional[ctk.CTkImage] = None
        self._track_rows: dict[int, _TrackRowWidgets] = {}
        self._track_row_frames: list[ctk.CTkFrame] = []
        self._prepared_rows: list[ctk.CTkFrame] = []
        self._prepared_action_buttons: list[ctk.CTkButton] = []
        self._library_rows: list[ctk.CTkFrame] = []
        self._library_albums: list[dict[str, Any]] = []
        self._radio_preset_map: dict[str, RadioStationPreset] = {
            preset.display_label: preset for preset in CURATED_KIDS_PRESETS
        }
        self._radio_search_map: dict[str, RadioStationPreset] = {}
        self._radio_stations_list: list[dict[str, str]] = []
        self._radio_station_rows: list[ctk.CTkFrame] = []
        self._radio_cover_bytes: Optional[bytes] = None
        self._radio_cover_url: Optional[str] = None
        self._source_mode: str = "spotify"
        self._importing: bool = False

        self._font_11 = ctk.CTkFont(size=11)
        self._font_11_bold = ctk.CTkFont(size=11, weight="bold")
        self._font_12 = ctk.CTkFont(size=12)
        self._font_12_bold = ctk.CTkFont(size=12, weight="bold")
        self._font_13_bold = ctk.CTkFont(size=13, weight="bold")
        self._font_14_bold = ctk.CTkFont(size=14, weight="bold")

        self.grid_columnconfigure(0, weight=1)

        self._build_source_card()
        self._build_tag_card()
        self._build_deploy_card(default_smb_path)
        self._build_prepared_albums_card()
        self._build_library_card()

        self._render_cover_bytes(generate_fallback_cover_image("JoniBox", ""))

    def _build_source_card(self) -> None:
        card = create_section_card(self, "1. Quelle & Metadaten-Vorschau")
        card.grid(row=0, column=0, sticky="ew", pady=(0, 12))

        self.source_mode_switch = ctk.CTkSegmentedButton(
            card,
            values=list(_SOURCE_MODE_LABELS.keys()),
            selected_color=ACCENT_PRIMARY,
            selected_hover_color=ACCENT_HOVER,
            unselected_color=ACCENT_SECONDARY,
            unselected_hover_color=ACCENT_SECONDARY_HOVER,
            command=self._on_source_mode_selected,
        )
        self.source_mode_switch.set(_SOURCE_MODE_REVERSE["spotify"])
        self.source_mode_switch.grid(row=1, column=0, sticky="w", padx=16, pady=(0, 10))

        self.spotify_source_row = ctk.CTkFrame(card, fg_color="transparent")
        self.spotify_source_row.grid(row=2, column=0, sticky="ew", padx=16, pady=(0, 12))
        self.spotify_source_row.grid_columnconfigure(0, weight=1)

        self.url_entry = ctk.CTkEntry(
            self.spotify_source_row,
            placeholder_text="https://open.spotify.com/album/... oder Playlist-URL einfügen",
            height=36,
        )
        self.url_entry.grid(row=0, column=0, sticky="ew", padx=(0, 10))
        self.url_entry.bind("<Return>", lambda _e: self._handle_load_metadata())

        self.load_metadata_button = ctk.CTkButton(
            self.spotify_source_row,
            text="🔍 Metadaten laden",
            width=165,
            height=36,
            fg_color=ACCENT_PRIMARY,
            hover_color=ACCENT_HOVER,
            command=self._handle_load_metadata,
        )
        self.load_metadata_button.grid(row=0, column=1)

        self.local_source_row = ctk.CTkFrame(card, fg_color="transparent")
        self.local_source_row.grid(row=2, column=0, sticky="ew", padx=16, pady=(0, 12))
        self.local_source_row.grid_columnconfigure(0, weight=1)

        self.local_dir_entry = ctk.CTkEntry(
            self.local_source_row,
            placeholder_text="Lokalen Album- oder Hörbuch-Ordner wählen …",
            height=36,
        )
        self.local_dir_entry.grid(row=0, column=0, sticky="ew", padx=(0, 10))
        self.local_dir_entry.bind("<Return>", lambda _e: self._handle_load_metadata())

        self.browse_dir_button = ctk.CTkButton(
            self.local_source_row,
            text="📂 Ordner wählen …",
            width=155,
            height=36,
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            command=self.browse_local_directory,
        )
        self.browse_dir_button.grid(row=0, column=1, padx=(0, 8))

        self.load_local_metadata_button = ctk.CTkButton(
            self.local_source_row,
            text="🔍 Metadaten einlesen",
            width=165,
            height=36,
            fg_color=ACCENT_PRIMARY,
            hover_color=ACCENT_HOVER,
            command=self._handle_load_metadata,
        )
        self.load_local_metadata_button.grid(row=0, column=2)
        self.local_source_row.grid_remove()

        self.radio_source_frame = ctk.CTkFrame(
            card,
            fg_color=BG_CARD_INNER,
            corner_radius=10,
            border_width=1,
            border_color=BORDER_SUBTLE,
        )
        self.radio_source_frame.grid(row=2, column=0, sticky="ew", padx=16, pady=(0, 12))
        self.radio_source_frame.grid_columnconfigure(1, weight=1)

        ctk.CTkLabel(
            self.radio_source_frame,
            text="Kinder-Presets:",
            font=self._font_12,
            text_color=TEXT_MUTED,
        ).grid(row=0, column=0, sticky="w", padx=(12, 8), pady=(10, 6))

        preset_labels = list(self._radio_preset_map.keys()) or ["Keine Presets"]
        self.radio_preset_menu = ctk.CTkOptionMenu(
            self.radio_source_frame,
            values=preset_labels,
            fg_color=ACCENT_SECONDARY,
            button_color=ACCENT_PRIMARY,
            button_hover_color=ACCENT_HOVER,
        )
        self.radio_preset_menu.set(preset_labels[0])
        self.radio_preset_menu.grid(row=0, column=1, sticky="ew", padx=(0, 8), pady=(10, 6))

        self.apply_radio_preset_button = ctk.CTkButton(
            self.radio_source_frame,
            text="✓ Preset übernehmen",
            width=165,
            height=32,
            fg_color=ACCENT_PRIMARY,
            hover_color=ACCENT_HOVER,
            command=self.apply_selected_radio_preset,
        )
        self.apply_radio_preset_button.grid(row=0, column=2, padx=(0, 12), pady=(10, 6))

        ctk.CTkLabel(
            self.radio_source_frame,
            text="Sendersuche:",
            font=self._font_12,
            text_color=TEXT_MUTED,
        ).grid(row=1, column=0, sticky="w", padx=(12, 8), pady=(0, 6))

        self.radio_search_entry = ctk.CTkEntry(
            self.radio_source_frame,
            placeholder_text="Online-Suche via radio-browser.info (z. B. Maus, Teddy, Kiraka) …",
            height=34,
        )
        self.radio_search_entry.grid(row=1, column=1, sticky="ew", padx=(0, 8), pady=(0, 6))
        self.radio_search_entry.bind("<Return>", lambda _e: self._handle_search_radio())

        self.radio_search_button = ctk.CTkButton(
            self.radio_source_frame,
            text="🔍 Sender suchen",
            width=165,
            height=34,
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            command=self._handle_search_radio,
        )
        self.radio_search_button.grid(row=1, column=2, padx=(0, 12), pady=(0, 6))

        ctk.CTkLabel(
            self.radio_source_frame,
            text="Suchergebnisse:",
            font=self._font_12,
            text_color=TEXT_MUTED,
        ).grid(row=2, column=0, sticky="w", padx=(12, 8), pady=(0, 6))

        self.radio_results_menu = ctk.CTkOptionMenu(
            self.radio_source_frame,
            values=["Noch keine Suchergebnisse"],
            fg_color=ACCENT_SECONDARY,
            button_color=ACCENT_PRIMARY,
            button_hover_color=ACCENT_HOVER,
        )
        self.radio_results_menu.set("Noch keine Suchergebnisse")
        self.radio_results_menu.grid(row=2, column=1, sticky="ew", padx=(0, 8), pady=(0, 6))

        self.apply_radio_result_button = ctk.CTkButton(
            self.radio_source_frame,
            text="✓ Sender übernehmen",
            width=165,
            height=32,
            state="disabled",
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            command=self.apply_selected_radio_result,
        )
        self.apply_radio_result_button.grid(row=2, column=2, padx=(0, 12), pady=(0, 6))

        ctk.CTkLabel(
            self.radio_source_frame,
            text="Stream-URL:",
            font=self._font_12,
            text_color=TEXT_MUTED,
        ).grid(row=3, column=0, sticky="w", padx=(12, 8), pady=(0, 6))

        self.radio_url_entry = ctk.CTkEntry(
            self.radio_source_frame,
            placeholder_text="https://.../stream.mp3 (oder .m3u / .pls)",
            height=34,
        )
        self.radio_url_entry.grid(row=3, column=1, sticky="ew", padx=(0, 8), pady=(0, 6))

        radio_url_btns = ctk.CTkFrame(self.radio_source_frame, fg_color="transparent")
        radio_url_btns.grid(row=3, column=2, padx=(0, 12), pady=(0, 6), sticky="e")

        self.test_radio_button = ctk.CTkButton(
            radio_url_btns,
            text="▶ Testen",
            width=84,
            height=34,
            fg_color=ACCENT_PRIMARY,
            hover_color=ACCENT_HOVER,
            command=self._handle_test_radio_stream,
        )
        self.test_radio_button.grid(row=0, column=0, padx=(0, 6))

        self.browse_radio_cover_button = ctk.CTkButton(
            radio_url_btns,
            text="🖼 Cover",
            width=75,
            height=34,
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            command=self.browse_radio_cover,
        )
        self.browse_radio_cover_button.grid(row=0, column=1)

        self.radio_test_status_label = ctk.CTkLabel(
            self.radio_source_frame,
            text="Hinweis: Preset wählen, Sender suchen oder Stream-URL direkt eingeben.",
            font=self._font_11,
            text_color=TEXT_MUTED,
            anchor="w",
        )
        self.radio_test_status_label.grid(row=4, column=0, columnspan=3, sticky="ew", padx=12, pady=(0, 6))

        multi_bar = ctk.CTkFrame(self.radio_source_frame, fg_color="transparent")
        multi_bar.grid(row=5, column=0, columnspan=3, sticky="ew", padx=12, pady=(2, 6))
        multi_bar.grid_columnconfigure(0, weight=1)

        self.radio_stations_hint_label = ctk.CTkLabel(
            multi_bar,
            text="Modus: Einzelsender-Kachel (Vor/Zurück auf Box ausgeblendet)",
            font=self._font_11_bold,
            text_color=TEXT_MUTED,
            anchor="w",
        )
        self.radio_stations_hint_label.grid(row=0, column=0, sticky="w")

        self.add_radio_station_button = ctk.CTkButton(
            multi_bar,
            text="+ Weiteren Sender hinzufügen",
            width=195,
            height=28,
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            command=self.add_current_station_to_list,
        )
        self.add_radio_station_button.grid(row=0, column=1, padx=(8, 6), sticky="e")

        self.clear_radio_stations_button = ctk.CTkButton(
            multi_bar,
            text="Leeren",
            width=70,
            height=28,
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            command=self.clear_radio_stations,
        )
        self.clear_radio_stations_button.grid(row=0, column=2, sticky="e")

        self.radio_stations_list_frame = ctk.CTkFrame(self.radio_source_frame, fg_color="transparent")
        self.radio_stations_list_frame.grid(row=6, column=0, columnspan=3, sticky="ew", padx=12, pady=(0, 10))
        self.radio_stations_list_frame.grid_columnconfigure(0, weight=1)
        self.radio_source_frame.grid_remove()

        preview_box = ctk.CTkFrame(
            card,
            fg_color=BG_CARD_INNER,
            corner_radius=10,
            border_width=1,
            border_color=BORDER_SUBTLE,
        )
        preview_box.grid(row=3, column=0, sticky="ew", padx=16, pady=(0, 14))
        preview_box.grid_columnconfigure(1, weight=1)

        self.cover_preview_label = ctk.CTkLabel(
            preview_box,
            text="",
            width=160,
            height=160,
            fg_color="transparent",
        )
        self.cover_preview_label.grid(row=0, column=0, padx=14, pady=(14, 8), sticky="nw")

        fields_box = ctk.CTkFrame(preview_box, fg_color="transparent")
        fields_box.grid(row=0, column=1, sticky="nsew", padx=(0, 14), pady=(14, 6))
        fields_box.grid_columnconfigure(1, weight=1)

        self.fields_title_label = ctk.CTkLabel(
            fields_box,
            text="Album-Titel:",
            font=self._font_12,
            text_color=TEXT_MUTED,
        )
        self.fields_title_label.grid(row=0, column=0, sticky="w", padx=(0, 10), pady=(0, 8))

        self.title_entry = ctk.CTkEntry(
            fields_box,
            placeholder_text="Wird aus Spotify geladen oder manuell eingegeben",
        )
        self.title_entry.grid(row=0, column=1, sticky="ew", pady=(0, 8))

        self.fields_artist_label = ctk.CTkLabel(
            fields_box,
            text="Interpret:",
            font=self._font_12,
            text_color=TEXT_MUTED,
        )
        self.fields_artist_label.grid(row=1, column=0, sticky="w", padx=(0, 10), pady=(0, 8))

        self.artist_entry = ctk.CTkEntry(
            fields_box,
            placeholder_text="Künstler / Sprecher",
        )
        self.artist_entry.grid(row=1, column=1, sticky="ew", pady=(0, 8))

        self.audiobook_var = ctk.BooleanVar(value=False)
        self.audiobook_switch = ctk.CTkSwitch(
            fields_box,
            text="📖 Als Hörbuch markieren (Hörfortschritt speichern)",
            variable=self.audiobook_var,
            progress_color=ACCENT_PRIMARY,
            font=self._font_12,
            text_color=TEXT_PRIMARY,
        )
        self.audiobook_switch.grid(row=2, column=0, columnspan=2, sticky="w", pady=(2, 6))

        self.track_summary_label = ctk.CTkLabel(
            fields_box,
            text="Noch keine Metadaten geladen.",
            font=self._font_12_bold,
            text_color=TEXT_MUTED,
            anchor="w",
        )
        self.track_summary_label.grid(row=3, column=0, columnspan=2, sticky="ew", pady=(2, 4))

        self.track_section = ctk.CTkFrame(preview_box, fg_color="transparent")
        self.track_section.grid(
            row=1, column=0, columnspan=2, sticky="nsew", padx=14, pady=(4, 14)
        )
        self.track_section.grid_columnconfigure(0, weight=1)

        track_toolbar = ctk.CTkFrame(self.track_section, fg_color="transparent")
        track_toolbar.grid(row=0, column=0, sticky="ew", pady=(0, 6))
        track_toolbar.grid_columnconfigure(0, weight=1)

        self.track_selection_label = ctk.CTkLabel(
            track_toolbar,
            text="Noch keine Titel geladen.",
            font=self._font_12_bold,
            text_color=TEXT_MUTED,
            anchor="w",
        )
        self.track_selection_label.grid(row=0, column=0, sticky="w")

        self.select_all_tracks_button = ctk.CTkButton(
            track_toolbar,
            text="☑ Alle auswählen",
            width=130,
            height=28,
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            command=self.select_all_tracks,
        )
        self.select_all_tracks_button.grid(row=0, column=1, padx=(8, 6), sticky="e")

        self.deselect_all_tracks_button = ctk.CTkButton(
            track_toolbar,
            text="☐ Auswahl aufheben",
            width=145,
            height=28,
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            command=self.deselect_all_tracks,
        )
        self.deselect_all_tracks_button.grid(row=0, column=2, sticky="e")

        self.track_list_frame = ScrollablePanel(
            self.track_section,
            height=230,
            fg_color="#181D27",
            corner_radius=8,
            border_width=1,
            border_color=BORDER_SUBTLE,
        )
        self.track_list_frame.grid(row=1, column=0, sticky="nsew")
        self.track_list_frame.grid_columnconfigure(0, weight=1)
        self._render_track_rows([])

    def _build_tag_card(self) -> None:
        card = create_section_card(self, "2. NFC-Kachel-Zuweisung")
        card.grid(row=1, column=0, sticky="ew", pady=(0, 12))

        row = ctk.CTkFrame(card, fg_color="transparent")
        row.grid(row=1, column=0, sticky="ew", padx=16, pady=(0, 8))
        row.grid_columnconfigure(1, weight=1)

        ctk.CTkLabel(
            row,
            text="Kachel-UID:",
            font=self._font_12,
            text_color=TEXT_MUTED,
        ).grid(row=0, column=0, padx=(0, 10), sticky="w")

        self.tag_id_entry = ctk.CTkEntry(
            row,
            placeholder_text="JoniBox-ID oder 7-Byte NFC-Tools Seriennummer (z. B. 04:A2:3B:5C:12:34:56)",
            height=36,
        )
        self.tag_id_entry.grid(row=0, column=1, sticky="ew", padx=(0, 10))
        self.tag_id_entry.bind("<FocusOut>", lambda _e: self.normalize_tag_entry())
        self.tag_id_entry.bind("<Return>", lambda _e: self.normalize_tag_entry())

        self.adopt_tag_button = ctk.CTkButton(
            row,
            text="⚡ Letzte gescannte Kachel von Box übernehmen",
            width=310,
            height=36,
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            command=self._handle_adopt_tag,
        )
        self.adopt_tag_button.grid(row=0, column=2)

        self.last_unknown_tag_hint_label = ctk.CTkLabel(
            card,
            text=_DEFAULT_TAG_HINT,
            font=self._font_12,
            text_color=TEXT_MUTED,
            anchor="w",
        )
        self.last_unknown_tag_hint_label.grid(row=2, column=0, sticky="ew", padx=16, pady=(0, 12))

    def _build_deploy_card(self, default_smb_path: str) -> None:
        card = create_section_card(self, "3. Automatischer Download & Bereitstellung")
        card.grid(row=2, column=0, sticky="ew", pady=(0, 12))

        options_box = ctk.CTkFrame(card, fg_color=BG_CARD_INNER, corner_radius=8)
        options_box.grid(row=1, column=0, sticky="ew", padx=16, pady=(0, 12))
        options_box.grid_columnconfigure(1, weight=1)
        options_box.grid_columnconfigure(3, weight=1)

        ctk.CTkLabel(
            options_box,
            text="Übertragungsweg:",
            font=self._font_12,
            text_color=TEXT_MUTED,
        ).grid(row=0, column=0, padx=(12, 8), pady=10, sticky="w")

        self.transfer_mode_menu = ctk.CTkOptionMenu(
            options_box,
            values=list(_TRANSFER_MODE_LABELS.keys()),
            fg_color=ACCENT_SECONDARY,
            button_color=ACCENT_PRIMARY,
            button_hover_color=ACCENT_HOVER,
        )
        self.transfer_mode_menu.set(_TRANSFER_MODE_REVERSE["auto"])
        self.transfer_mode_menu.grid(row=0, column=1, padx=(0, 14), pady=10, sticky="ew")

        ctk.CTkLabel(
            options_box,
            text="SMB-Freigabe:",
            font=self._font_12,
            text_color=TEXT_MUTED,
        ).grid(row=0, column=2, padx=(0, 8), pady=10, sticky="w")

        self.smb_path_entry = ctk.CTkEntry(
            options_box,
            placeholder_text=DEFAULT_SMB_SHARE_ROOT,
        )
        self.smb_path_entry.insert(0, default_smb_path)
        self.smb_path_entry.grid(row=0, column=3, padx=(0, 12), pady=10, sticky="ew")

        action_row = ctk.CTkFrame(card, fg_color="transparent")
        action_row.grid(row=2, column=0, sticky="ew", padx=16, pady=(0, 10))
        action_row.grid_columnconfigure(0, weight=1)
        action_row.grid_columnconfigure(1, weight=1)

        self.deploy_button = ctk.CTkButton(
            action_row,
            text="🚀 Album herunterladen & auf JoniBox übertragen",
            height=40,
            font=self._font_14_bold,
            fg_color=ACCENT_PRIMARY,
            hover_color=ACCENT_HOVER,
            command=self._handle_deploy_album,
        )
        self.deploy_button.grid(row=0, column=0, sticky="ew", padx=(0, 8))

        self.prepare_local_button = ctk.CTkButton(
            action_row,
            text="💾 Lokal vorbereiten (ohne Box)",
            height=40,
            font=self._font_14_bold,
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            command=self._handle_prepare_album,
        )
        self.prepare_local_button.grid(row=0, column=1, sticky="ew", padx=(0, 8))

        self.cancel_button = ctk.CTkButton(
            action_row,
            text="✖ Abbrechen",
            width=120,
            height=40,
            fg_color=STATUS_DANGER,
            hover_color=STATUS_DANGER_HOVER,
            state="disabled",
            command=self._handle_cancel_import,
        )
        self.cancel_button.grid(row=0, column=2)

        progress_row = ctk.CTkFrame(card, fg_color="transparent")
        progress_row.grid(row=3, column=0, sticky="ew", padx=16, pady=(0, 4))
        progress_row.grid_columnconfigure(0, weight=1)

        self.import_progress_bar = ctk.CTkProgressBar(
            progress_row,
            progress_color=ACCENT_PRIMARY,
            height=14,
        )
        self.import_progress_bar.set(0.0)
        self.import_progress_bar.grid(row=0, column=0, sticky="ew", padx=(0, 10))

        self.progress_percent_label = ctk.CTkLabel(
            progress_row,
            text="0%",
            width=44,
            font=self._font_12_bold,
            text_color=TEXT_PRIMARY,
            anchor="e",
        )
        self.progress_percent_label.grid(row=0, column=1, sticky="e")

        self.progress_status_label = ctk.CTkLabel(
            card,
            text="Bereit für den Import.",
            font=self._font_12,
            text_color=TEXT_MUTED,
            anchor="w",
        )
        self.progress_status_label.grid(row=4, column=0, sticky="ew", padx=16, pady=(2, 14))

    def _build_prepared_albums_card(self) -> None:
        card = create_section_card(
            self, "Lokal vorbereitete Alben (Offline-Vorrat auf diesem PC)"
        )
        card.grid(row=3, column=0, sticky="ew", pady=(0, 12))

        header_bar = ctk.CTkFrame(card, fg_color="transparent")
        header_bar.grid(row=1, column=0, sticky="ew", padx=16, pady=(0, 8))
        header_bar.grid_columnconfigure(0, weight=1)

        self.prepared_count_label = ctk.CTkLabel(
            header_bar,
            text="0 vorbereitete Alben lokal verfügbar",
            font=self._font_12,
            text_color=TEXT_MUTED,
            anchor="w",
        )
        self.prepared_count_label.grid(row=0, column=0, sticky="w")

        self.refresh_prepared_button = ctk.CTkButton(
            header_bar,
            text="🔄 Vorrat aktualisieren",
            width=190,
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            command=self._handle_refresh_prepared,
        )
        self.refresh_prepared_button.grid(row=0, column=1, sticky="e")

        self.prepared_list_frame = ctk.CTkFrame(card, fg_color="transparent")
        self.prepared_list_frame.grid(row=2, column=0, sticky="ew", padx=16, pady=(0, 14))
        self.prepared_list_frame.grid_columnconfigure(0, weight=1)

        self.update_prepared_albums_list([])

    def _build_library_card(self) -> None:
        card = create_section_card(self, "Installierte Alben auf der JoniBox")
        card.grid(row=4, column=0, sticky="ew", pady=(0, 8))

        header_bar = ctk.CTkFrame(card, fg_color="transparent")
        header_bar.grid(row=1, column=0, sticky="ew", padx=16, pady=(0, 8))
        header_bar.grid_columnconfigure(0, weight=1)

        self.library_count_label = ctk.CTkLabel(
            header_bar,
            text="0 Alben auf der JoniBox",
            font=self._font_12,
            text_color=TEXT_MUTED,
            anchor="w",
        )
        self.library_count_label.grid(row=0, column=0, sticky="w")

        self.refresh_library_button = ctk.CTkButton(
            header_bar,
            text="🔄 Bibliothek aktualisieren",
            width=190,
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            command=self._handle_refresh_library,
        )
        self.refresh_library_button.grid(row=0, column=1, sticky="e")

        filter_bar = ctk.CTkFrame(card, fg_color="transparent")
        filter_bar.grid(row=2, column=0, sticky="ew", padx=16, pady=(0, 8))
        filter_bar.grid_columnconfigure(0, weight=1)

        self.library_search_entry = ctk.CTkEntry(
            filter_bar,
            placeholder_text="Bibliothek durchsuchen (Titel, Interpret, Kachel-ID) …",
            height=32,
        )
        self.library_search_entry.grid(row=0, column=0, sticky="ew", padx=(0, 8))
        self.library_search_entry.bind("<KeyRelease>", lambda _e: self._render_library_rows())

        self.library_filter_menu = ctk.CTkOptionMenu(
            filter_bar,
            values=["Alle", "⚠️ Ohne Kachel", "🎵 Alben", "📖 Hörbücher", "📻 Radio"],
            width=165,
            fg_color=ACCENT_SECONDARY,
            button_color=ACCENT_PRIMARY,
            button_hover_color=ACCENT_HOVER,
            command=lambda _val: self._render_library_rows(),
        )
        self.library_filter_menu.set("Alle")
        self.library_filter_menu.grid(row=0, column=1, sticky="e")

        self.library_list_frame = ctk.CTkFrame(card, fg_color="transparent")
        self.library_list_frame.grid(row=3, column=0, sticky="ew", padx=16, pady=(0, 14))
        self.library_list_frame.grid_columnconfigure(0, weight=1)

        self.update_library_list([])

    def _handle_load_metadata(self) -> None:
        if self._on_load_metadata is not None:
            self._on_load_metadata()

    def _handle_adopt_tag(self) -> None:
        if self._on_adopt_tag is not None:
            self._on_adopt_tag()

    def _handle_deploy_album(self) -> None:
        if self._on_deploy_album is not None:
            self._on_deploy_album()

    def _handle_prepare_album(self) -> None:
        if self._on_prepare_album is not None:
            self._on_prepare_album()

    def _handle_cancel_import(self) -> None:
        if self._on_cancel_import is not None:
            self._on_cancel_import()

    def _handle_refresh_prepared(self) -> None:
        if self._on_refresh_prepared is not None:
            self._on_refresh_prepared()

    def _handle_refresh_library(self) -> None:
        if self._on_refresh_library is not None:
            self._on_refresh_library()

    def _handle_search_radio(self) -> None:
        if self._on_search_radio is not None:
            self._on_search_radio()

    def _handle_test_radio_stream(self) -> None:
        if self._on_test_radio_stream is not None:
            self._on_test_radio_stream()

    def _render_track_rows(self, tracks: list[SpotifyTrackPreview]) -> None:
        """Render interactive larger track rows with checkboxes and live status badges."""
        self._clear_rows(self._track_row_frames)
        self._track_rows.clear()

        if not tracks:
            empty_row = ctk.CTkFrame(
                self.track_list_frame,
                fg_color=BG_CARD,
                corner_radius=8,
                border_width=1,
                border_color=BORDER_SUBTLE,
            )
            empty_row.grid(row=0, column=0, sticky="ew", padx=4, pady=4)
            ctk.CTkLabel(
                empty_row,
                text="Hier erscheint die Titelliste nach dem Laden der Metadaten.",
                font=self._font_12,
                text_color=TEXT_MUTED,
                anchor="w",
            ).grid(row=0, column=0, padx=12, pady=12, sticky="w")
            self._track_row_frames.append(empty_row)
            self.track_selection_label.configure(
                text="Keine einzelnen Titel in der Vorschau verfügbar.",
                text_color=TEXT_MUTED,
            )
            self.select_all_tracks_button.configure(state="disabled")
            self.deselect_all_tracks_button.configure(state="disabled")
            return

        cb_state = "disabled" if self._importing else "normal"
        for idx, track in enumerate(tracks, start=1):
            track_num = track.track_number or idx
            if track_num in self._track_rows:
                track_num = idx

            row_frame = ctk.CTkFrame(
                self.track_list_frame,
                fg_color=BG_CARD,
                corner_radius=8,
                border_width=1,
                border_color=BORDER_SUBTLE,
            )
            row_frame.grid(row=idx - 1, column=0, sticky="ew", padx=4, pady=(0, 6))
            row_frame.grid_columnconfigure(1, weight=1)

            var = ctk.BooleanVar(value=True)
            checkbox = ctk.CTkCheckBox(
                row_frame,
                text=f"{track_num:02d}.",
                variable=var,
                width=64,
                checkbox_width=20,
                checkbox_height=20,
                font=self._font_13_bold,
                fg_color=ACCENT_PRIMARY,
                hover_color=ACCENT_HOVER,
                text_color=TEXT_PRIMARY,
                state=cb_state,
                command=lambda tn=track_num: self._on_track_checkbox_toggled(tn),
            )
            checkbox.grid(row=0, column=0, padx=(12, 10), pady=10, sticky="w")

            info_box = ctk.CTkFrame(row_frame, fg_color="transparent")
            info_box.grid(row=0, column=1, sticky="ew", padx=(0, 10), pady=8)
            info_box.grid_columnconfigure(0, weight=1)

            title_label = ctk.CTkLabel(
                info_box,
                text=track.title or f"Titel {track_num}",
                font=self._font_13_bold,
                text_color=TEXT_PRIMARY,
                anchor="w",
            )
            title_label.grid(row=0, column=0, sticky="w")

            meta_parts: list[str] = []
            if track.artist:
                meta_parts.append(track.artist)
            if track.duration_seconds > 0:
                meta_parts.append(format_duration_mmss(track.duration_seconds))
            meta_label = ctk.CTkLabel(
                info_box,
                text=" • ".join(meta_parts) if meta_parts else "",
                font=self._font_11,
                text_color=TEXT_MUTED,
                anchor="w",
            )
            meta_label.grid(row=1, column=0, sticky="w")

            status_label = ctk.CTkLabel(
                row_frame,
                text="Bereit",
                font=self._font_12_bold,
                text_color=TEXT_MUTED,
                anchor="e",
                justify="right",
                wraplength=260,
            )
            status_label.grid(row=0, column=2, padx=(6, 12), pady=8, sticky="e")

            self._track_rows[track_num] = _TrackRowWidgets(
                track_number=track_num,
                frame=row_frame,
                checkbox_var=var,
                checkbox=checkbox,
                title_label=title_label,
                meta_label=meta_label,
                status_label=status_label,
                status="pending",
            )
            self._track_row_frames.append(row_frame)

        self.select_all_tracks_button.configure(state=cb_state)
        self.deselect_all_tracks_button.configure(state=cb_state)
        self.update_track_selection_summary()

    def _on_track_checkbox_toggled(self, track_number: int) -> None:
        row = self._track_rows.get(track_number)
        if row is None:
            return
        self.set_track_row_status(
            track_number,
            "pending" if row.checkbox_var.get() else "excluded",
        )
        self.update_track_selection_summary()

    def update_track_selection_summary(self) -> None:
        """Refresh the label showing how many tracks are selected for download."""
        total = len(self._track_rows)
        if total == 0:
            self.track_selection_label.configure(
                text="Keine einzelnen Titel in der Vorschau verfügbar.",
                text_color=TEXT_MUTED,
            )
            return
        selected = sum(1 for row in self._track_rows.values() if row.checkbox_var.get())
        self.track_selection_label.configure(
            text=f"{selected} von {total} Titeln ausgewählt",
            text_color=STATUS_SUCCESS if selected > 0 else STATUS_DANGER,
        )

    def select_all_tracks(self) -> None:
        """Check all tracks in the preview list."""
        for track_num, row in self._track_rows.items():
            row.checkbox_var.set(True)
            self.set_track_row_status(track_num, "pending")
        self.update_track_selection_summary()

    def deselect_all_tracks(self) -> None:
        """Uncheck all tracks in the preview list."""
        for track_num, row in self._track_rows.items():
            row.checkbox_var.set(False)
            self.set_track_row_status(track_num, "excluded")
        self.update_track_selection_summary()

    def set_track_checked(self, track_number: int, checked: bool) -> None:
        """Programmatically check or uncheck a specific track row by track number."""
        row = self._track_rows.get(int(track_number))
        if row is None:
            return
        row.checkbox_var.set(bool(checked))
        self._on_track_checkbox_toggled(int(track_number))

    def get_selected_track_numbers(self) -> set[int]:
        """Return the set of checked track numbers."""
        return {
            track_num
            for track_num, row in self._track_rows.items()
            if row.checkbox_var.get()
        }

    def get_excluded_track_numbers(self) -> set[int]:
        """Return the set of unchecked track numbers to exclude from import."""
        return {
            track_num
            for track_num, row in self._track_rows.items()
            if not row.checkbox_var.get()
        }

    def set_track_row_status(
        self,
        track_number: int,
        status: str,
        error_text: Optional[str] = None,
        stage_text: Optional[str] = None,
    ) -> None:
        """Update the background color, border, and status text for one track row."""
        row = self._track_rows.get(int(track_number))
        if row is None:
            return

        normalized_status = str(status or "pending").strip().lower()
        if normalized_status not in _TRACK_ROW_STYLES:
            normalized_status = "pending"

        fg_color, border_color, status_color = _TRACK_ROW_STYLES[normalized_status]
        if normalized_status == "active":
            status_msg = stage_text or "⏳ Lädt …"
            title_color = TEXT_PRIMARY
        elif normalized_status == "success":
            status_msg = "✓ Heruntergeladen"
            title_color = TEXT_PRIMARY
        elif normalized_status == "error":
            detail = str(error_text or "").strip()
            status_msg = f"✖ {detail}" if detail else "✖ Fehler beim Download"
            title_color = TEXT_PRIMARY
        elif normalized_status == "excluded":
            status_msg = "⏭ Abgewählt"
            title_color = TEXT_MUTED
        else:
            status_msg = "Bereit"
            title_color = TEXT_PRIMARY

        row.status = normalized_status
        row.frame.configure(fg_color=fg_color, border_color=border_color)
        row.title_label.configure(text_color=title_color)
        row.status_label.configure(text=status_msg, text_color=status_color)

    def reset_track_statuses_for_import(self) -> None:
        """Reset checked rows to pending and unchecked rows to excluded before an import."""
        for track_num, row in self._track_rows.items():
            self.set_track_row_status(
                track_num,
                "pending" if row.checkbox_var.get() else "excluded",
            )

    def _render_cover_bytes(self, image_bytes: Optional[bytes]) -> None:
        if not image_bytes:
            return
        try:
            with Image.open(io.BytesIO(image_bytes)) as opened:
                pil_img = opened.convert("RGB")
            ctk_img = ctk.CTkImage(light_image=pil_img, dark_image=pil_img, size=(160, 160))
            self._cover_ctk_image = ctk_img
            self.cover_preview_label.configure(image=ctk_img, text="")
        except Exception:
            self.cover_preview_label.configure(image=None, text="Kein Cover")

    def get_spotify_url(self) -> str:
        """Return the raw Spotify URL or URI entered by the user."""
        return self.url_entry.get().strip()

    def set_spotify_url(self, url: str) -> None:
        """Populate the Spotify URL input box."""
        self.url_entry.delete(0, "end")
        if url:
            self.url_entry.insert(0, str(url).strip())

    def get_source_mode(self) -> str:
        """Return the active import source mode ('spotify', 'local', or 'radio')."""
        return self._source_mode

    def _on_source_mode_selected(self, selected_label: str) -> None:
        self.set_source_mode(_SOURCE_MODE_LABELS.get(selected_label, "spotify"))

    def set_source_mode(self, mode: str) -> None:
        """Switch the source input card between 'spotify', 'local', and 'radio' mode."""
        raw_mode = str(mode or "spotify").strip().lower()
        target = raw_mode if raw_mode in ("spotify", "local", "radio") else "spotify"
        self._source_mode = target
        self.source_mode_switch.set(_SOURCE_MODE_REVERSE[target])

        self.spotify_source_row.grid_remove()
        self.local_source_row.grid_remove()
        self.radio_source_frame.grid_remove()

        if target == "local":
            self.local_source_row.grid()
            self.fields_title_label.configure(text="Album-Titel:")
            self.fields_artist_label.configure(text="Interpret:")
            self.audiobook_switch.grid()
            self.track_section.grid()
            self.deploy_button.configure(text="📦 Lokales Album auf JoniBox übertragen")
            self.prepare_local_button.configure(text="💾 Lokal vorbereiten (ohne Box)")
        elif target == "radio":
            self.radio_source_frame.grid()
            self.fields_title_label.configure(text="Sender-Name:")
            self.fields_artist_label.configure(text="Untertitel:")
            self.audiobook_switch.grid_remove()
            self.track_section.grid_remove()
            self.deploy_button.configure(text="📻 Radio-Kachel auf JoniBox übertragen")
            self.prepare_local_button.configure(text="💾 Radio-Kachel lokal vorbereiten")
            self._update_radio_summary_and_cover()
        else:
            self.spotify_source_row.grid()
            self.fields_title_label.configure(text="Album-Titel:")
            self.fields_artist_label.configure(text="Interpret:")
            self.audiobook_switch.grid()
            self.track_section.grid()
            self.deploy_button.configure(text="🚀 Album herunterladen & auf JoniBox übertragen")
            self.prepare_local_button.configure(text="💾 Lokal vorbereiten (ohne Box)")
        self._refresh_scroll_region()

    def _update_radio_summary_and_cover(self) -> None:
        stations = self.get_radio_stations()
        if len(stations) > 1:
            self.track_summary_label.configure(
                text=f"Webradio • Multi-Sender-Kachel ({len(stations)} Sender zum Zappen)",
                text_color=STATUS_INFO,
            )
        elif len(stations) == 1:
            self.track_summary_label.configure(
                text="Webradio • Einzelsender-Kachel (Live-Stream)",
                text_color=STATUS_INFO,
            )
        else:
            self.track_summary_label.configure(
                text="Webradio • Stream-URL oder Preset auswählen",
                text_color=TEXT_MUTED,
            )
        cover_bytes = self._radio_cover_bytes or generate_radio_fallback_cover(
            self.title_entry.get().strip() or "Webradio",
            self.artist_entry.get().strip(),
        )
        self._render_cover_bytes(cover_bytes)

    def get_radio_search_query(self) -> str:
        """Return the station search text entered by the user."""
        return self.radio_search_entry.get().strip()

    def get_radio_stream_url(self) -> str:
        """Return the stream URL entered in the radio source panel."""
        return self.radio_url_entry.get().strip()

    def set_radio_stream_url(self, stream_url: str) -> None:
        """Populate the stream URL input box."""
        self.radio_url_entry.delete(0, "end")
        if stream_url:
            self.radio_url_entry.insert(0, str(stream_url).strip())
        if self._source_mode == "radio":
            self._update_radio_summary_and_cover()

    def get_radio_cover_bytes(self) -> Optional[bytes]:
        """Return manually selected cover image bytes for a radio tile, if any."""
        return self._radio_cover_bytes

    def set_radio_cover_bytes(self, image_bytes: Optional[bytes]) -> None:
        """Store normalized cover image bytes for the radio tile and update preview."""
        self._radio_cover_bytes = image_bytes
        if image_bytes:
            self._render_cover_bytes(image_bytes)
        elif self._source_mode == "radio":
            self._update_radio_summary_and_cover()

    def get_radio_cover_url(self) -> Optional[str]:
        """Return the remote favicon/logo URL from a selected radio preset/search result."""
        return self._radio_cover_url

    def set_radio_cover_url(self, cover_url: Optional[str]) -> None:
        """Store a remote logo URL to fetch during radio packaging."""
        clean = str(cover_url or "").strip()
        self._radio_cover_url = clean if clean else None

    def apply_radio_preset(self, preset: RadioStationPreset) -> None:
        """Populate the radio form fields from a RadioStationPreset."""
        self.set_source_mode("radio")
        self.title_entry.delete(0, "end")
        self.title_entry.insert(0, preset.name)
        self.artist_entry.delete(0, "end")
        if preset.subtitle:
            self.artist_entry.insert(0, preset.subtitle)
        self.set_radio_stream_url(preset.stream_url)
        self.set_radio_cover_url(preset.logo_url)
        self.set_radio_test_status(
            f"✓ Sender „{preset.name}“ übernommen.",
            tone="info",
        )
        self._update_radio_summary_and_cover()

    def apply_selected_radio_preset(self) -> None:
        """Apply the currently selected preset from CURATED_KIDS_PRESETS."""
        selected = self.radio_preset_menu.get()
        preset = self._radio_preset_map.get(selected)
        if preset is not None:
            self.apply_radio_preset(preset)

    def display_radio_search_results(self, presets: list[RadioStationPreset]) -> None:
        """Populate the search results menu with radio-browser.info matches."""
        self._radio_search_map.clear()
        if not presets:
            self.radio_results_menu.configure(values=["Keine Treffer gefunden"])
            self.radio_results_menu.set("Keine Treffer gefunden")
            self.apply_radio_result_button.configure(state="disabled")
            return

        labels: list[str] = []
        for idx, preset in enumerate(presets, start=1):
            label = preset.display_label
            if label in self._radio_search_map:
                label = f"{label} #{idx}"
            self._radio_search_map[label] = preset
            labels.append(label)

        self.radio_results_menu.configure(values=labels)
        self.radio_results_menu.set(labels[0])
        self.apply_radio_result_button.configure(state="normal")
        self._refresh_scroll_region()

    def apply_selected_radio_result(self) -> None:
        """Apply the currently chosen station from the online search dropdown."""
        selected = self.radio_results_menu.get()
        preset = self._radio_search_map.get(selected)
        if preset is not None:
            self.apply_radio_preset(preset)

    def browse_radio_cover(self) -> Optional[str]:
        """Open a file picker for a custom station logo image."""
        selected = filedialog.askopenfilename(
            parent=self,
            title="Sender-Logo / Cover-Bild auswählen",
            filetypes=[("Bilder", "*.jpg *.jpeg *.png *.webp *.bmp")],
        )
        if not selected:
            return None
        try:
            with open(selected, "rb") as handle:
                raw_bytes = handle.read()
            normalized = normalize_cover_image(raw_bytes)
            self.set_radio_cover_url(None)
            self.set_radio_cover_bytes(normalized)
            self.set_radio_test_status("✓ Eigenes Sender-Logo geladen.", tone="success")
        except Exception as exc:
            self.set_radio_test_status(f"✖ Cover konnte nicht geladen werden: {exc}", tone="danger")
        return selected

    def add_current_station_to_list(self) -> None:
        """Add the currently entered station to the optional multi-station tile list."""
        url = self.get_radio_stream_url()
        if not url:
            self.set_radio_test_status(
                "Bitte zuerst eine Stream-URL eingeben oder ein Preset wählen.",
                tone="warning",
            )
            return
        name = self.title_entry.get().strip() or f"Sender {len(self._radio_stations_list) + 1}"
        subtitle = self.artist_entry.get().strip()
        self._radio_stations_list.append(
            {
                "name": name,
                "stream_url": url,
                "subtitle": subtitle,
            }
        )
        self._render_radio_stations_list()
        if self._source_mode == "radio":
            self._update_radio_summary_and_cover()

    def remove_radio_station_at(self, index: int) -> None:
        """Remove one station from the multi-station list by index."""
        if 0 <= index < len(self._radio_stations_list):
            self._radio_stations_list.pop(index)
            self._render_radio_stations_list()
            if self._source_mode == "radio":
                self._update_radio_summary_and_cover()

    def clear_radio_stations(self) -> None:
        """Clear the optional multi-station list back to single-station mode."""
        self._radio_stations_list.clear()
        self._render_radio_stations_list()
        if self._source_mode == "radio":
            self._update_radio_summary_and_cover()

    def set_radio_stations(self, stations: list[dict[str, Any]]) -> None:
        """Set the station list programmatically (used when loading staged radio tiles)."""
        self._radio_stations_list = []
        for entry in stations or []:
            if isinstance(entry, dict) and str(entry.get("stream_url") or "").strip():
                self._radio_stations_list.append(
                    {
                        "name": str(entry.get("name") or "Webradio").strip(),
                        "stream_url": str(entry.get("stream_url") or "").strip(),
                        "subtitle": str(entry.get("subtitle") or "").strip(),
                    }
                )
        self._render_radio_stations_list()
        if self._source_mode == "radio":
            self._update_radio_summary_and_cover()

    def get_radio_stations(self) -> list[dict[str, str]]:
        """Return configured stations (explicit multi-station list or single primary station)."""
        if self._radio_stations_list:
            return [dict(item) for item in self._radio_stations_list]
        url = self.get_radio_stream_url()
        if not url:
            return []
        return [
            {
                "name": self.title_entry.get().strip() or "Webradio",
                "stream_url": url,
                "subtitle": self.artist_entry.get().strip(),
            }
        ]

    def _render_radio_stations_list(self) -> None:
        self._clear_rows(self._radio_station_rows)
        count = len(self._radio_stations_list)
        if count > 1:
            self.radio_stations_hint_label.configure(
                text=f"Modus: Multi-Sender-Kachel ({count} Sender – Zappen mit Vor/Zurück)",
                text_color=STATUS_INFO,
            )
        else:
            self.radio_stations_hint_label.configure(
                text="Modus: Einzelsender-Kachel (Vor/Zurück auf Box ausgeblendet)",
                text_color=TEXT_MUTED,
            )

        for idx, station in enumerate(self._radio_stations_list):
            row = ctk.CTkFrame(
                self.radio_stations_list_frame,
                fg_color=BG_CARD,
                corner_radius=6,
                border_width=1,
                border_color=BORDER_SUBTLE,
            )
            row.grid(row=idx, column=0, sticky="ew", pady=(0, 4))
            row.grid_columnconfigure(0, weight=1)

            label_text = f"{idx + 1}. {station['name']}  •  {station['stream_url']}"
            ctk.CTkLabel(
                row,
                text=label_text,
                font=self._font_11,
                text_color=TEXT_PRIMARY,
                anchor="w",
            ).grid(row=0, column=0, sticky="w", padx=10, pady=5)

            ctk.CTkButton(
                row,
                text="✖",
                width=28,
                height=24,
                fg_color=STATUS_DANGER,
                hover_color=STATUS_DANGER_HOVER,
                command=lambda i=idx: self.remove_radio_station_at(i),
            ).grid(row=0, column=1, padx=(6, 8), pady=4, sticky="e")
            self._radio_station_rows.append(row)
        self._refresh_scroll_region()

    def set_radio_test_status(self, message: str, tone: str = "muted") -> None:
        """Display stream test or station search status below the stream URL input."""
        color_map = {
            "success": STATUS_SUCCESS,
            "warning": STATUS_WARNING,
            "danger": STATUS_DANGER,
            "info": STATUS_INFO,
            "muted": TEXT_MUTED,
        }
        self.radio_test_status_label.configure(
            text=message,
            text_color=color_map.get(tone, TEXT_MUTED),
        )

    def set_radio_searching(self, searching: bool) -> None:
        """Toggle search button state while querying radio-browser.info."""
        self.radio_search_button.configure(
            state="disabled" if searching else "normal",
            text="⏳ Suche …" if searching else "🔍 Sender suchen",
        )

    def set_radio_testing(self, testing: bool) -> None:
        """Toggle test button state while verifying a stream URL."""
        self.test_radio_button.configure(
            state="disabled" if testing else "normal",
            text="⏳ …" if testing else "▶ Testen",
        )

    def get_local_directory(self) -> str:
        """Return the selected local album or audiobook directory path."""
        return self.local_dir_entry.get().strip()

    def set_local_directory(self, folder_path: str) -> None:
        """Populate the local directory path entry programmatically."""
        self.local_dir_entry.delete(0, "end")
        if folder_path:
            self.local_dir_entry.insert(0, str(folder_path).strip())

    def browse_local_directory(self) -> Optional[str]:
        """Open a native folder picker dialog and automatically load metadata if chosen."""
        initial_dir = self.get_local_directory() or None
        selected = filedialog.askdirectory(
            parent=self,
            title="Album- oder Hörbuch-Verzeichnis auswählen",
            initialdir=initial_dir,
        )
        if not selected:
            return None
        self.set_source_mode("local")
        self.set_local_directory(selected)
        self._handle_load_metadata()
        return selected

    def normalize_tag_entry(self) -> str:
        """Convert an NFC Tools hex serial inside tag_id_entry to JoniBox decimal ID."""
        raw = self.tag_id_entry.get().strip()
        if not raw:
            return ""
        normalized = normalize_tag_id(raw)
        if is_nfc_tools_serial(raw) and normalized != raw:
            if self.tag_id_entry.cget("state") == "normal":
                self.set_tag_id(normalized)
            self.last_unknown_tag_hint_label.configure(
                text=f"✓ NFC-Tools Seriennummer ({raw}) umgerechnet in JoniBox-ID: {normalized}",
                text_color=STATUS_INFO,
            )
        return normalized

    def get_tag_id(self) -> str:
        """Return the normalized NFC tag UID from the assignment input."""
        return self.normalize_tag_entry()

    def set_tag_id(self, tag_id: str) -> None:
        """Set the NFC tag UID field programmatically."""
        self.tag_id_entry.delete(0, "end")
        if tag_id:
            self.tag_id_entry.insert(0, str(tag_id).strip())

    def get_album_overrides(self) -> tuple[str, str]:
        """Return (album_title, artist) values currently displayed in the preview inputs."""
        return (self.title_entry.get().strip(), self.artist_entry.get().strip())

    def is_audiobook(self) -> bool:
        """Return True when the album/directory is marked as an audiobook."""
        return bool(self.audiobook_var.get())

    def get_audiobook(self) -> bool:
        """Return the current audiobook toggle state."""
        return self.is_audiobook()

    def set_audiobook(self, audiobook: bool) -> None:
        """Set the audiobook toggle switch programmatically."""
        self.audiobook_var.set(bool(audiobook))

    def toggle_audiobook(self) -> bool:
        """Toggle the audiobook flag and return the updated boolean state."""
        new_state = not self.is_audiobook()
        self.set_audiobook(new_state)
        return new_state

    def get_transfer_mode(self) -> str:
        """Return the normalized deployment mode ('auto', 'rest', or 'smb')."""
        selected = self.transfer_mode_menu.get()
        return _TRANSFER_MODE_LABELS.get(selected, "auto")

    def set_transfer_mode(self, mode: str) -> None:
        """Select a deployment mode ('auto', 'rest', or 'smb')."""
        label = _TRANSFER_MODE_REVERSE.get(str(mode).strip().lower(), _TRANSFER_MODE_REVERSE["auto"])
        self.transfer_mode_menu.set(label)

    def get_smb_share_path(self) -> str:
        """Return the configured SMB share path."""
        return self.smb_path_entry.get().strip()

    def get_current_metadata(self) -> Optional[SpotifyAlbumMetadata]:
        """Return the last loaded SpotifyAlbumMetadata preview object, if any."""
        return self._current_metadata

    def display_metadata(self, metadata: SpotifyAlbumMetadata) -> None:
        """Render fetched Spotify metadata, cover preview, and track listing."""
        self._current_metadata = metadata

        self.title_entry.delete(0, "end")
        if metadata.title:
            self.title_entry.insert(0, metadata.title)

        self.artist_entry.delete(0, "end")
        if metadata.artist:
            self.artist_entry.insert(0, metadata.artist)

        if metadata.audiobook:
            self.set_audiobook(True)

        if metadata.tag_id and not self.get_tag_id():
            self.set_tag_id(metadata.tag_id)

        total_dur = metadata.total_duration_seconds
        type_label = {
            "album": "Album",
            "playlist": "Playlist",
            "track": "Einzeltitel",
            "local": "Lokaler Ordner",
        }.get(metadata.source_type, "Album")
        track_count = metadata.track_count or len(metadata.tracks)
        if track_count > 0:
            dur_part = f" • Gesamtdauer: {format_duration_mmss(total_dur)}" if total_dur > 0 else ""
            self.track_summary_label.configure(
                text=f"{type_label} • {track_count} Titel{dur_part}",
                text_color=STATUS_SUCCESS,
            )
        else:
            self.track_summary_label.configure(
                text=f"{type_label} geladen (Titelliste beim Download)",
                text_color=STATUS_INFO,
            )

        self._render_track_rows(metadata.tracks)

        cover_data = metadata.cover_image_bytes or generate_fallback_cover_image(
            metadata.title or "JoniBox",
            metadata.artist,
        )
        self._render_cover_bytes(cover_data)
        self._refresh_scroll_region()

    def update_last_unknown_tag(self, tag_id: Optional[str]) -> None:
        """Show the latest unassigned NFC tag UID reported by the JoniBox."""
        clean = str(tag_id or "").strip()
        if clean:
            self.last_unknown_tag_hint_label.configure(
                text=f"Auf der JoniBox erkannte neue Kachel: {clean}",
                text_color=STATUS_INFO,
            )
        else:
            self.last_unknown_tag_hint_label.configure(
                text=_DEFAULT_TAG_HINT,
                text_color=TEXT_MUTED,
            )

    def set_loading_metadata(self, loading: bool) -> None:
        """Toggle metadata button state while querying Spotify or scanning local files."""
        state = "disabled" if loading else "normal"
        self.load_metadata_button.configure(
            state=state,
            text="⏳ Lade …" if loading else "🔍 Metadaten laden",
        )
        self.load_local_metadata_button.configure(
            state=state,
            text="⏳ Lese ein …" if loading else "🔍 Metadaten einlesen",
        )
        self.browse_dir_button.configure(state=state)

    def set_importing_state(self, importing: bool) -> None:
        """Disable conflicting inputs and enable Cancel during background import."""
        self._importing = bool(importing)
        normal_or_disabled = "disabled" if self._importing else "normal"
        self.deploy_button.configure(state=normal_or_disabled)
        self.prepare_local_button.configure(state=normal_or_disabled)
        self.load_metadata_button.configure(state=normal_or_disabled)
        self.load_local_metadata_button.configure(state=normal_or_disabled)
        self.browse_dir_button.configure(state=normal_or_disabled)
        self.source_mode_switch.configure(state=normal_or_disabled)
        self.adopt_tag_button.configure(state=normal_or_disabled)
        self.url_entry.configure(state=normal_or_disabled)
        self.local_dir_entry.configure(state=normal_or_disabled)
        self.radio_url_entry.configure(state=normal_or_disabled)
        self.radio_search_entry.configure(state=normal_or_disabled)
        self.radio_search_button.configure(state=normal_or_disabled)
        self.test_radio_button.configure(state=normal_or_disabled)
        self.apply_radio_preset_button.configure(state=normal_or_disabled)
        self.browse_radio_cover_button.configure(state=normal_or_disabled)
        self.add_radio_station_button.configure(state=normal_or_disabled)
        self.clear_radio_stations_button.configure(state=normal_or_disabled)
        self.tag_id_entry.configure(state=normal_or_disabled)
        self.audiobook_switch.configure(state=normal_or_disabled)
        self.refresh_prepared_button.configure(state=normal_or_disabled)
        track_btn_state = (
            "disabled"
            if (self._importing or not self._track_rows)
            else "normal"
        )
        self.select_all_tracks_button.configure(state=track_btn_state)
        self.deselect_all_tracks_button.configure(state=track_btn_state)
        for row_widgets in self._track_rows.values():
            try:
                row_widgets.checkbox.configure(state=normal_or_disabled)
            except Exception:
                pass
        for btn in self._prepared_action_buttons:
            try:
                btn.configure(state=normal_or_disabled)
            except Exception:
                pass
        self.cancel_button.configure(state="normal" if self._importing else "disabled")

    def update_progress(self, update: ImportProgressUpdate) -> None:
        """Reflect an ImportProgressUpdate on the progress bar, status line, and track rows."""
        self.import_progress_bar.set(update.progress)
        self.progress_percent_label.configure(text=f"{int(round(update.progress * 100))}%")
        tone = "muted"
        if update.stage == "completed":
            tone = "success"
        elif update.stage == "error":
            tone = "danger"
        elif update.stage == "cancelled":
            tone = "warning"
        elif update.stage in ("downloading", "packaging", "deploying", "rescanning"):
            tone = "info"
        self.set_status_message(update.message, tone=tone)

        if update.track_number is not None and update.track_status:
            stage_text: Optional[str] = None
            if update.track_status == "active":
                if " – Titel " in update.message and "(" in update.message:
                    stage_part = update.message.split("(", 1)[1].split(" – Titel ", 1)[0].strip()
                    if stage_part:
                        stage_text = f"⏳ {stage_part} …"
            self.set_track_row_status(
                update.track_number,
                update.track_status,
                error_text=update.track_error,
                stage_text=stage_text,
            )

    def set_status_message(self, message: str, tone: str = "muted") -> None:
        """Update the status text under the progress bar with semantic coloring."""
        color_map = {
            "success": STATUS_SUCCESS,
            "warning": STATUS_WARNING,
            "danger": STATUS_DANGER,
            "info": STATUS_INFO,
            "muted": TEXT_MUTED,
        }
        self.progress_status_label.configure(
            text=message,
            text_color=color_map.get(tone, TEXT_MUTED),
        )

    @staticmethod
    def _clear_rows(rows: list[ctk.CTkFrame]) -> None:
        """Destroy and clear a list of dynamically created row frames."""
        for row_widget in rows:
            try:
                row_widget.destroy()
            except Exception:
                pass
        rows.clear()

    def update_prepared_albums_list(
        self,
        albums: Sequence[Union[PreparedAlbumEntry, dict[str, Any]]],
    ) -> None:
        """Rebuild the list of locally prepared albums available for offline staging."""
        self._clear_rows(self._prepared_rows)
        self._prepared_action_buttons.clear()

        entries = [
            item if isinstance(item, PreparedAlbumEntry) else PreparedAlbumEntry.from_dict(item)
            for item in albums
        ]
        count = len(entries)
        noun_phrase = (
            "1 vorbereitetes Album lokal verfügbar"
            if count == 1
            else f"{count} vorbereitete Alben lokal verfügbar"
        )
        self.prepared_count_label.configure(text=noun_phrase)

        if not entries:
            empty_row = ctk.CTkFrame(
                self.prepared_list_frame, fg_color=BG_CARD_INNER, corner_radius=8
            )
            empty_row.grid(row=0, column=0, sticky="ew")
            ctk.CTkLabel(
                empty_row,
                text=(
                    "Noch keine lokal vorbereiteten Alben vorhanden. "
                    "Nutze „💾 Lokal vorbereiten (ohne Box)“, um Alben vorab herunterzuladen."
                ),
                font=self._font_12,
                text_color=TEXT_MUTED,
            ).grid(row=0, column=0, padx=12, pady=10, sticky="w")
            self._prepared_rows.append(empty_row)
            self._refresh_scroll_region()
            return

        action_state = "disabled" if self._importing else "normal"
        for idx, entry in enumerate(entries):
            row = ctk.CTkFrame(
                self.prepared_list_frame, fg_color=BG_CARD_INNER, corner_radius=8
            )
            row.grid(row=idx, column=0, sticky="ew", pady=(0, 6))
            row.grid_columnconfigure(0, weight=1)

            tag_text = (
                f"Kachel: {entry.tag_id}"
                if entry.has_tag
                else "Kachel: noch nicht zugewiesen"
            )
            if entry.is_radio:
                station_label = (
                    f"{entry.station_count} Sender"
                    if entry.station_count > 1
                    else "LIVE"
                )
                badge_part = f"📻 Radio ({station_label})"
            else:
                audiobook_suffix = "  •  📖 Hörbuch" if entry.audiobook else ""
                badge_part = f"{entry.track_count} Titel{audiobook_suffix}"
            info_text = (
                f"{entry.titel or entry.folder_name}  •  {entry.interpret}\n"
                f"{tag_text}  •  {badge_part}"
            )
            ctk.CTkLabel(
                row,
                text=info_text,
                font=self._font_12,
                text_color=TEXT_PRIMARY,
                justify="left",
                anchor="w",
            ).grid(row=0, column=0, sticky="w", padx=12, pady=8)

            load_btn = ctk.CTkButton(
                row,
                text="✏️ In Vorschau",
                width=115,
                height=30,
                fg_color=ACCENT_SECONDARY,
                hover_color=ACCENT_SECONDARY_HOVER,
                state=action_state,
                command=lambda path=entry.folder_path: self._load_prepared_album_clicked(path),
            )
            load_btn.grid(row=0, column=1, padx=(4, 4), pady=8, sticky="e")

            deploy_btn = ctk.CTkButton(
                row,
                text="🚀 Auf Box übertragen",
                width=155,
                height=30,
                fg_color=ACCENT_PRIMARY,
                hover_color=ACCENT_HOVER,
                state=action_state,
                command=lambda name=entry.folder_name: self._deploy_prepared_album_clicked(name),
            )
            deploy_btn.grid(row=0, column=2, padx=(4, 4), pady=8, sticky="e")

            del_btn = ctk.CTkButton(
                row,
                text="🗑 Löschen",
                width=95,
                height=30,
                fg_color=STATUS_DANGER,
                hover_color=STATUS_DANGER_HOVER,
                state=action_state,
                command=lambda name=entry.folder_name: self._delete_prepared_album_clicked(name),
            )
            del_btn.grid(row=0, column=3, padx=(4, 12), pady=8, sticky="e")

            self._prepared_action_buttons.extend([load_btn, deploy_btn, del_btn])
            self._prepared_rows.append(row)

        self._refresh_scroll_region()

    def _load_prepared_album_clicked(self, folder_path: str) -> None:
        if self._on_load_prepared_album is not None and folder_path:
            self._on_load_prepared_album(folder_path)

    def _deploy_prepared_album_clicked(self, folder_name: str) -> None:
        if self._on_deploy_prepared_album is not None and folder_name:
            self._on_deploy_prepared_album(folder_name)

    def _delete_prepared_album_clicked(self, folder_name: str) -> None:
        if self._on_delete_prepared_album is not None and folder_name:
            self._on_delete_prepared_album(folder_name)

    def update_library_list(self, albums: list[dict[str, Any]]) -> None:
        """Store and render the list of albums currently indexed on the JoniBox."""
        self._library_albums = [dict(a) for a in (albums or [])]
        self._render_library_rows()

    def _render_library_rows(self) -> None:
        """Filter and render library album rows in library_list_frame."""
        self._clear_rows(self._library_rows)
        albums = self._library_albums

        count = len(albums)
        unassigned_count = sum(1 for a in albums if not str(a.get("tag_id") or "").strip())
        noun = "Album" if count == 1 else "Alben"
        suffix = f" ({unassigned_count} ohne Kachel)" if unassigned_count > 0 else ""
        self.library_count_label.configure(text=f"{count} {noun} auf der JoniBox{suffix}")

        if not albums:
            empty_row = ctk.CTkFrame(self.library_list_frame, fg_color=BG_CARD_INNER, corner_radius=8)
            empty_row.grid(row=0, column=0, sticky="ew")
            ctk.CTkLabel(
                empty_row,
                text="Noch keine Alben geladen oder keine Verbindung zur JoniBox.",
                font=self._font_12,
                text_color=TEXT_MUTED,
            ).grid(row=0, column=0, padx=12, pady=10, sticky="w")
            self._library_rows.append(empty_row)
            self._refresh_scroll_region()
            return

        query = self.library_search_entry.get().strip().lower()
        selected_filter = self.library_filter_menu.get()
        filtered: list[dict[str, Any]] = []
        for album in albums:
            tag_val = str(album.get("tag_id") or "").strip()
            media_type = str(album.get("media_type") or album.get("type") or "album").strip().lower()
            is_audiobook = bool(album.get("audiobook"))
            if selected_filter == "⚠️ Ohne Kachel" and tag_val:
                continue
            if selected_filter == "📻 Radio" and media_type != "radio":
                continue
            if selected_filter == "📖 Hörbücher" and (media_type == "radio" or not is_audiobook):
                continue
            if selected_filter == "🎵 Alben" and (media_type == "radio" or is_audiobook):
                continue
            if query:
                haystack = " ".join(
                    [
                        str(album.get("titel") or ""),
                        str(album.get("interpret") or ""),
                        tag_val,
                        str(album.get("folder") or ""),
                    ]
                ).lower()
                if query not in haystack:
                    continue
            filtered.append(album)

        if not filtered:
            empty_row = ctk.CTkFrame(self.library_list_frame, fg_color=BG_CARD_INNER, corner_radius=8)
            empty_row.grid(row=0, column=0, sticky="ew")
            ctk.CTkLabel(
                empty_row,
                text="Keine passenden Kacheln für diesen Filter gefunden.",
                font=self._font_12,
                text_color=TEXT_MUTED,
            ).grid(row=0, column=0, padx=12, pady=10, sticky="w")
            self._library_rows.append(empty_row)
            self._refresh_scroll_region()
            return

        for idx, album in enumerate(filtered):
            titel = str(album.get("titel") or album.get("folder") or "Unbekanntes Album")
            interpret = str(album.get("interpret") or "Unbekannter Künstler")
            raw_tag = str(album.get("tag_id") or "").strip()
            tag_text = f"Kachel: {raw_tag}" if raw_tag else "⚠️ Noch ohne Kachel"
            track_count = int(album.get("track_count") or 0)
            media_type = str(album.get("media_type") or album.get("type") or "album").strip().lower()
            station_count = int(album.get("station_count") or 0)
            album_id = str(album.get("id") or album.get("folder") or raw_tag or "")

            row = ctk.CTkFrame(self.library_list_frame, fg_color=BG_CARD_INNER, corner_radius=8)
            row.grid(row=idx, column=0, sticky="ew", pady=(0, 6))
            row.grid_columnconfigure(0, weight=1)

            if media_type == "radio":
                radio_detail = f"{station_count} Sender" if station_count > 1 else "LIVE"
                info_text = f"📻 {titel}  •  {interpret}\n{tag_text}  •  📻 Radio ({radio_detail})"
            else:
                type_icon = "📖" if album.get("audiobook") else "🎵"
                audiobook_suffix = "  •  📖 Hörbuch" if album.get("audiobook") else ""
                info_text = (
                    f"{type_icon} {titel}  •  {interpret}\n"
                    f"{tag_text}  •  {track_count} Titel{audiobook_suffix}"
                )
            ctk.CTkLabel(
                row,
                text=info_text,
                font=self._font_12,
                text_color=STATUS_WARNING if not raw_tag else TEXT_PRIMARY,
                justify="left",
                anchor="w",
            ).grid(row=0, column=0, sticky="w", padx=12, pady=8)

            edit_btn = ctk.CTkButton(
                row,
                text="✏️ Bearbeiten",
                width=110,
                height=30,
                fg_color=ACCENT_PRIMARY,
                hover_color=ACCENT_HOVER,
                command=lambda alb=dict(album): self._edit_album_clicked(alb),
            )
            edit_btn.grid(row=0, column=1, padx=(4, 4), pady=8, sticky="e")

            del_btn = ctk.CTkButton(
                row,
                text="🗑 Löschen",
                width=95,
                height=30,
                fg_color=STATUS_DANGER,
                hover_color=STATUS_DANGER_HOVER,
                command=lambda aid=album_id: self._delete_album_clicked(aid),
            )
            del_btn.grid(row=0, column=2, padx=(4, 12), pady=8, sticky="e")
            self._library_rows.append(row)

        self._refresh_scroll_region()

    def _edit_album_clicked(self, album: dict[str, Any]) -> None:
        if self._on_edit_album is not None and album:
            self._on_edit_album(album)

    def _delete_album_clicked(self, album_id: str) -> None:
        if self._on_delete_album is not None and album_id:
            self._on_delete_album(album_id)

    def set_disconnected(self) -> None:
        """Reset live device-bound hints when disconnected from the JoniBox."""
        self.update_last_unknown_tag(None)
        self.update_library_list([])

    def destroy(self) -> None:
        """Release image references cleanly before widget teardown."""
        self._cover_ctk_image = None
        super().destroy()
