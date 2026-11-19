"""All-in-One Spotify album importer and library management view."""

import io
import tkinter
from tkinter import filedialog
from typing import Any, Callable, Optional

import customtkinter as ctk
from PIL import Image

from jonibox_manager.models import ImportProgressUpdate, SpotifyAlbumMetadata
from jonibox_manager.spotify_importer import (
    DEFAULT_SMB_SHARE_ROOT,
    generate_fallback_cover_image,
)
from jonibox_manager.ui.theme import (
    ACCENT_HOVER,
    ACCENT_PRIMARY,
    ACCENT_SECONDARY,
    ACCENT_SECONDARY_HOVER,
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
}
_SOURCE_MODE_REVERSE: dict[str, str] = {v: k for k, v in _SOURCE_MODE_LABELS.items()}


class _SafeCTkTextbox(ctk.CTkTextbox):
    """CTkTextbox subclass resilient to externally cancelled Tcl after-callbacks."""

    def _check_if_scrollbars_needed(self, event=None, continue_loop: bool = False) -> None:
        if not self.winfo_exists():
            return
        try:
            super()._check_if_scrollbars_needed(event=event, continue_loop=continue_loop)
        except tkinter.TclError:
            return

    def destroy(self) -> None:
        if getattr(self, "_tclCommands", None):
            for name in list(self._tclCommands):
                try:
                    self.tk.deletecommand(name)
                except tkinter.TclError:
                    pass
            self._tclCommands = []
        super().destroy()


class SpotifyImporterView(ScrollablePanel):
    """Wizard view for Spotify metadata preview, tag adoption, download, and deployment."""

    def __init__(
        self,
        master: Any,
        on_load_metadata: Optional[Callable[[], None]] = None,
        on_adopt_tag: Optional[Callable[[], None]] = None,
        on_deploy_album: Optional[Callable[[], None]] = None,
        on_cancel_import: Optional[Callable[[], None]] = None,
        on_refresh_library: Optional[Callable[[], None]] = None,
        on_delete_album: Optional[Callable[[str], None]] = None,
        default_smb_path: str = DEFAULT_SMB_SHARE_ROOT,
        **kwargs: Any,
    ) -> None:
        kwargs.setdefault("fg_color", "transparent")
        super().__init__(master, **kwargs)

        self._on_load_metadata = on_load_metadata
        self._on_adopt_tag = on_adopt_tag
        self._on_deploy_album = on_deploy_album
        self._on_cancel_import = on_cancel_import
        self._on_refresh_library = on_refresh_library
        self._on_delete_album = on_delete_album

        self._current_metadata: Optional[SpotifyAlbumMetadata] = None
        self._cover_ctk_image: Optional[ctk.CTkImage] = None
        self._library_rows: list[ctk.CTkFrame] = []
        self._source_mode: str = "spotify"

        self.grid_columnconfigure(0, weight=1)

        self._build_source_card()
        self._build_tag_card()
        self._build_deploy_card(default_smb_path)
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
        self.cover_preview_label.grid(row=0, column=0, rowspan=4, padx=14, pady=14, sticky="nw")

        fields_box = ctk.CTkFrame(preview_box, fg_color="transparent")
        fields_box.grid(row=0, column=1, sticky="nsew", padx=(0, 14), pady=(14, 6))
        fields_box.grid_columnconfigure(1, weight=1)

        ctk.CTkLabel(
            fields_box,
            text="Album-Titel:",
            font=ctk.CTkFont(size=12),
            text_color=TEXT_MUTED,
        ).grid(row=0, column=0, sticky="w", padx=(0, 10), pady=(0, 8))

        self.title_entry = ctk.CTkEntry(
            fields_box,
            placeholder_text="Wird aus Spotify geladen oder manuell eingegeben",
        )
        self.title_entry.grid(row=0, column=1, sticky="ew", pady=(0, 8))

        ctk.CTkLabel(
            fields_box,
            text="Interpret:",
            font=ctk.CTkFont(size=12),
            text_color=TEXT_MUTED,
        ).grid(row=1, column=0, sticky="w", padx=(0, 10), pady=(0, 8))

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
            font=ctk.CTkFont(size=12),
            text_color=TEXT_PRIMARY,
        )
        self.audiobook_switch.grid(row=2, column=0, columnspan=2, sticky="w", pady=(2, 6))

        self.track_summary_label = ctk.CTkLabel(
            fields_box,
            text="Noch keine Metadaten geladen.",
            font=ctk.CTkFont(size=12, weight="bold"),
            text_color=TEXT_MUTED,
            anchor="w",
        )
        self.track_summary_label.grid(row=3, column=0, columnspan=2, sticky="ew", pady=(2, 4))

        self.track_list_textbox = _SafeCTkTextbox(
            preview_box,
            height=130,
            fg_color="#181D27",
            text_color=TEXT_PRIMARY,
            border_width=1,
            border_color=BORDER_SUBTLE,
            font=ctk.CTkFont(size=12),
        )
        self.track_list_textbox.grid(row=1, column=1, sticky="nsew", padx=(0, 14), pady=(0, 14))
        self._set_textbox_content("Hier erscheint die Titelliste nach dem Laden der Metadaten.")

    def _build_tag_card(self) -> None:
        card = create_section_card(self, "2. NFC-Kachel-Zuweisung")
        card.grid(row=1, column=0, sticky="ew", pady=(0, 12))

        row = ctk.CTkFrame(card, fg_color="transparent")
        row.grid(row=1, column=0, sticky="ew", padx=16, pady=(0, 8))
        row.grid_columnconfigure(1, weight=1)

        ctk.CTkLabel(
            row,
            text="Kachel-UID:",
            font=ctk.CTkFont(size=12),
            text_color=TEXT_MUTED,
        ).grid(row=0, column=0, padx=(0, 10), sticky="w")

        self.tag_id_entry = ctk.CTkEntry(
            row,
            placeholder_text="z. B. 04A23B5C (manuell oder per Knopf übernehmen)",
            height=36,
        )
        self.tag_id_entry.grid(row=0, column=1, sticky="ew", padx=(0, 10))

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
            text="Hinweis: Neue Kachel kurz auf die JoniBox legen und dann auf „Übernehmen“ klicken.",
            font=ctk.CTkFont(size=12),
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
            font=ctk.CTkFont(size=12),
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
            font=ctk.CTkFont(size=12),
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

        self.deploy_button = ctk.CTkButton(
            action_row,
            text="🚀 Album herunterladen & auf JoniBox übertragen",
            height=40,
            font=ctk.CTkFont(size=14, weight="bold"),
            fg_color=ACCENT_PRIMARY,
            hover_color=ACCENT_HOVER,
            command=self._handle_deploy_album,
        )
        self.deploy_button.grid(row=0, column=0, sticky="ew", padx=(0, 10))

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
        self.cancel_button.grid(row=0, column=1)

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
            font=ctk.CTkFont(size=12, weight="bold"),
            text_color=TEXT_PRIMARY,
            anchor="e",
        )
        self.progress_percent_label.grid(row=0, column=1, sticky="e")

        self.progress_status_label = ctk.CTkLabel(
            card,
            text="Bereit für den Import.",
            font=ctk.CTkFont(size=12),
            text_color=TEXT_MUTED,
            anchor="w",
        )
        self.progress_status_label.grid(row=4, column=0, sticky="ew", padx=16, pady=(2, 14))

    def _build_library_card(self) -> None:
        card = create_section_card(self, "Installierte Alben auf der JoniBox")
        card.grid(row=3, column=0, sticky="ew", pady=(0, 8))

        header_bar = ctk.CTkFrame(card, fg_color="transparent")
        header_bar.grid(row=1, column=0, sticky="ew", padx=16, pady=(0, 8))
        header_bar.grid_columnconfigure(0, weight=1)

        self.library_count_label = ctk.CTkLabel(
            header_bar,
            text="0 Alben auf der JoniBox",
            font=ctk.CTkFont(size=12),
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

        self.library_list_frame = ctk.CTkFrame(card, fg_color="transparent")
        self.library_list_frame.grid(row=2, column=0, sticky="ew", padx=16, pady=(0, 14))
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

    def _handle_cancel_import(self) -> None:
        if self._on_cancel_import is not None:
            self._on_cancel_import()

    def _handle_refresh_library(self) -> None:
        if self._on_refresh_library is not None:
            self._on_refresh_library()

    def _set_textbox_content(self, content: str) -> None:
        self.track_list_textbox.configure(state="normal")
        self.track_list_textbox.delete("1.0", "end")
        self.track_list_textbox.insert("1.0", content)
        self.track_list_textbox.configure(state="disabled")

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
        """Return the active import source mode ('spotify' or 'local')."""
        return self._source_mode

    def _on_source_mode_selected(self, selected_label: str) -> None:
        self.set_source_mode(_SOURCE_MODE_LABELS.get(selected_label, "spotify"))

    def set_source_mode(self, mode: str) -> None:
        """Switch the source input card between 'spotify' and 'local' directory mode."""
        target = "local" if str(mode).strip().lower() == "local" else "spotify"
        self._source_mode = target
        self.source_mode_switch.set(_SOURCE_MODE_REVERSE[target])
        if target == "local":
            self.spotify_source_row.grid_remove()
            self.local_source_row.grid()
            self.deploy_button.configure(text="📦 Lokales Album auf JoniBox übertragen")
        else:
            self.local_source_row.grid_remove()
            self.spotify_source_row.grid()
            self.deploy_button.configure(text="🚀 Album herunterladen & auf JoniBox übertragen")
        self._refresh_scroll_region()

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

    def get_tag_id(self) -> str:
        """Return the trimmed NFC tag UID from the assignment input."""
        return self.tag_id_entry.get().strip()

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

        if metadata.tracks:
            lines: list[str] = []
            for idx, track in enumerate(metadata.tracks, start=1):
                num = track.track_number or idx
                dur = f" ({format_duration_mmss(track.duration_seconds)})" if track.duration_seconds > 0 else ""
                lines.append(f"{num:02d}. {track.title}{dur}")
            self._set_textbox_content("\n".join(lines))
        else:
            self._set_textbox_content("Keine einzelnen Titel in der Vorschau verfügbar.")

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
                text="Hinweis: Neue Kachel kurz auf die JoniBox legen und dann auf „Übernehmen“ klicken.",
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
        normal_or_disabled = "disabled" if importing else "normal"
        self.deploy_button.configure(state=normal_or_disabled)
        self.load_metadata_button.configure(state=normal_or_disabled)
        self.load_local_metadata_button.configure(state=normal_or_disabled)
        self.browse_dir_button.configure(state=normal_or_disabled)
        self.source_mode_switch.configure(state=normal_or_disabled)
        self.adopt_tag_button.configure(state=normal_or_disabled)
        self.url_entry.configure(state=normal_or_disabled)
        self.local_dir_entry.configure(state=normal_or_disabled)
        self.tag_id_entry.configure(state=normal_or_disabled)
        self.audiobook_switch.configure(state=normal_or_disabled)
        self.cancel_button.configure(state="normal" if importing else "disabled")

    def update_progress(self, update: ImportProgressUpdate) -> None:
        """Reflect an ImportProgressUpdate on the progress bar and German status line."""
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

    def update_library_list(self, albums: list[dict[str, Any]]) -> None:
        """Rebuild the list of albums currently indexed on the JoniBox."""
        for row_widget in self._library_rows:
            try:
                row_widget.destroy()
            except Exception:
                pass
        self._library_rows.clear()

        count = len(albums)
        noun = "Album" if count == 1 else "Alben"
        self.library_count_label.configure(text=f"{count} {noun} auf der JoniBox")

        if not albums:
            empty_row = ctk.CTkFrame(self.library_list_frame, fg_color=BG_CARD_INNER, corner_radius=8)
            empty_row.grid(row=0, column=0, sticky="ew")
            ctk.CTkLabel(
                empty_row,
                text="Noch keine Alben geladen oder keine Verbindung zur JoniBox.",
                font=ctk.CTkFont(size=12),
                text_color=TEXT_MUTED,
            ).grid(row=0, column=0, padx=12, pady=10, sticky="w")
            self._library_rows.append(empty_row)
            self._refresh_scroll_region()
            return

        for idx, album in enumerate(albums):
            titel = str(album.get("titel") or album.get("folder") or "Unbekanntes Album")
            interpret = str(album.get("interpret") or "Unbekannter Künstler")
            tag_id = str(album.get("tag_id") or "–")
            track_count = int(album.get("track_count") or 0)
            album_id = str(album.get("id") or album.get("tag_id") or album.get("folder") or "")

            row = ctk.CTkFrame(self.library_list_frame, fg_color=BG_CARD_INNER, corner_radius=8)
            row.grid(row=idx, column=0, sticky="ew", pady=(0, 6))
            row.grid_columnconfigure(0, weight=1)

            audiobook_suffix = "  •  📖 Hörbuch" if album.get("audiobook") else ""
            info_text = f"{titel}  •  {interpret}\nKachel: {tag_id}  •  {track_count} Titel{audiobook_suffix}"
            ctk.CTkLabel(
                row,
                text=info_text,
                font=ctk.CTkFont(size=12),
                text_color=TEXT_PRIMARY,
                justify="left",
                anchor="w",
            ).grid(row=0, column=0, sticky="w", padx=12, pady=8)

            del_btn = ctk.CTkButton(
                row,
                text="🗑 Löschen",
                width=95,
                height=30,
                fg_color=STATUS_DANGER,
                hover_color=STATUS_DANGER_HOVER,
                command=lambda aid=album_id: self._delete_album_clicked(aid),
            )
            del_btn.grid(row=0, column=1, padx=12, pady=8, sticky="e")
            self._library_rows.append(row)

        self._refresh_scroll_region()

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
