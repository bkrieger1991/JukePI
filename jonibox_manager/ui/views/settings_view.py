"""Parental settings editor view synchronized with JoniBox config.json."""

import os
from tkinter import filedialog
from typing import Any, Callable, Optional

import customtkinter as ctk

from jonibox.config_manager import JoniBoxConfig
from jonibox_manager.ui.theme import (
    ACCENT_PRIMARY,
    ACCENT_HOVER,
    ACCENT_SECONDARY,
    ACCENT_SECONDARY_HOVER,
    BG_CARD_INNER,
    STATUS_DANGER,
    STATUS_SUCCESS,
    TEXT_MUTED,
    TEXT_PRIMARY,
    calculate_real_volume_preview,
    create_section_card,
    format_idle_timeout_de,
)
from jonibox_manager.ui.widgets.scrollable_panel import ScrollablePanel
from jonibox_manager.ui.widgets.time_picker import TimePicker


_NORM_MODE_LABELS: dict[str, str] = {
    "Album-Lautstärke erhalten": "album",
    "Jeder Titel gleich laut": "track",
}
_NORM_MODE_REVERSE: dict[str, str] = {v: k for k, v in _NORM_MODE_LABELS.items()}

_TTS_ENGINE_LABELS: dict[str, str] = {
    "Automatisch (Piper)": "auto",
    "Piper TTS": "piper",
    "pico2wave": "pico2wave",
    "espeak-ng": "espeak-ng",
    "Nur Gong": "chime_only",
}
_TTS_ENGINE_REVERSE: dict[str, str] = {v: k for k, v in _TTS_ENGINE_LABELS.items()}


class SettingsView(ScrollablePanel):
    """Scrollable parent control panel for volume limits, bedtime, display, and playback."""

    def __init__(
        self,
        master: Any,
        on_save_settings: Optional[Callable[[], None]] = None,
        on_reload_settings: Optional[Callable[[], None]] = None,
        on_save_backup_snapshot: Optional[Callable[[str, int], None]] = None,
        on_restore_backup_snapshot: Optional[Callable[[], None]] = None,
        on_normalize_library: Optional[Callable[[], None]] = None,
        **kwargs: Any,
    ) -> None:
        kwargs.setdefault("fg_color", "transparent")
        super().__init__(master, **kwargs)

        self._on_save_settings = on_save_settings
        self._on_reload_settings = on_reload_settings
        self._on_save_backup_snapshot = on_save_backup_snapshot
        self._on_restore_backup_snapshot = on_restore_backup_snapshot
        self._on_normalize_library = on_normalize_library
        self._loaded_config = JoniBoxConfig()

        self.grid_columnconfigure(0, weight=1)

        self._build_volume_card()
        self._build_audio_normalization_card()
        self._build_usage_limits_card()
        self._build_display_and_playback_card()
        self._build_announcement_card()
        self._build_backup_card()
        self._build_action_bar()

        self.load_from_config(self._loaded_config)

    def _create_slider_row(
        self,
        parent: ctk.CTkFrame,
        row_index: int,
        title: str,
        from_: int,
        to: int,
        steps: Optional[int],
        on_slide: Callable[[float], None],
    ) -> tuple[ctk.CTkSlider, ctk.CTkLabel]:
        """Create a labeled slider row returning (slider, value_label)."""
        container = ctk.CTkFrame(parent, fg_color="transparent")
        container.grid(row=row_index, column=0, sticky="ew", padx=16, pady=(0, 10))
        container.grid_columnconfigure(0, weight=1)

        header = ctk.CTkFrame(container, fg_color="transparent")
        header.grid(row=0, column=0, sticky="ew", pady=(0, 4))
        header.grid_columnconfigure(0, weight=1)

        title_lbl = ctk.CTkLabel(
            header,
            text=title,
            font=ctk.CTkFont(size=12),
            text_color=TEXT_PRIMARY,
        )
        title_lbl.grid(row=0, column=0, sticky="w")

        value_lbl = ctk.CTkLabel(
            header,
            text="",
            font=ctk.CTkFont(size=12, weight="bold"),
            text_color=ACCENT_PRIMARY,
        )
        value_lbl.grid(row=0, column=1, sticky="e")

        slider_kwargs: dict[str, Any] = {
            "from_": from_,
            "to": to,
            "command": on_slide,
            "button_color": ACCENT_PRIMARY,
            "button_hover_color": ACCENT_HOVER,
            "progress_color": ACCENT_PRIMARY,
        }
        if steps is not None:
            slider_kwargs["number_of_steps"] = steps

        slider = ctk.CTkSlider(container, **slider_kwargs)
        slider.grid(row=1, column=0, sticky="ew")
        return (slider, value_lbl)

    def _build_volume_card(self) -> None:
        card = create_section_card(self, "Lautstärke-Begrenzung (Gehörschutz)")
        card.grid(row=0, column=0, sticky="ew", pady=(0, 12))

        self.max_limit_slider, self.max_limit_value_label = self._create_slider_row(
            card,
            1,
            "Maximales Hardware-Limit:",
            1,
            100,
            99,
            self._on_volume_slider_changed,
        )
        self.startup_vol_slider, self.startup_vol_value_label = self._create_slider_row(
            card,
            2,
            "Start-Lautstärke beim Einschalten:",
            0,
            100,
            100,
            self._on_volume_slider_changed,
        )
        self.virtual_vol_slider, self.virtual_vol_value_label = self._create_slider_row(
            card,
            3,
            "Aktuelle Lautstärke (Kind-Ansicht):",
            0,
            100,
            100,
            self._on_volume_slider_changed,
        )

        preview_box = ctk.CTkFrame(card, fg_color=BG_CARD_INNER, corner_radius=8)
        preview_box.grid(row=4, column=0, sticky="ew", padx=16, pady=(0, 14))
        preview_box.grid_columnconfigure(0, weight=1)

        self.volume_preview_label = ctk.CTkLabel(
            preview_box,
            text="",
            font=ctk.CTkFont(size=12),
            text_color=TEXT_MUTED,
            justify="left",
        )
        self.volume_preview_label.grid(row=0, column=0, sticky="w", padx=12, pady=8)

    def _build_audio_normalization_card(self) -> None:
        card = create_section_card(self, "🔊 Automatische Lautstärke-Anpassung (ReplayGain)")
        card.grid(row=1, column=0, sticky="ew", pady=(0, 12))

        self.norm_enabled_var = ctk.BooleanVar(value=True)
        self.norm_enabled_switch = ctk.CTkSwitch(
            card,
            text="Automatische Lautstärke-Anpassung (ReplayGain)",
            variable=self.norm_enabled_var,
            progress_color=ACCENT_PRIMARY,
            command=self._sync_normalization_control_states,
        )
        self.norm_enabled_switch.grid(row=1, column=0, sticky="w", padx=16, pady=(0, 10))

        mode_box = ctk.CTkFrame(card, fg_color=BG_CARD_INNER, corner_radius=8)
        mode_box.grid(row=2, column=0, sticky="ew", padx=16, pady=(0, 10))
        mode_box.grid_columnconfigure(0, weight=1)

        ctk.CTkLabel(
            mode_box,
            text="ReplayGain-Modus für Alben & Hörbücher:",
            font=ctk.CTkFont(size=12, weight="bold"),
            text_color=TEXT_PRIMARY,
        ).grid(row=0, column=0, sticky="w", padx=12, pady=(8, 4))

        self.norm_mode_var = ctk.StringVar(value="Album-Lautstärke erhalten")
        self.norm_mode_selector = ctk.CTkSegmentedButton(
            mode_box,
            values=list(_NORM_MODE_LABELS.keys()),
            variable=self.norm_mode_var,
            selected_color=ACCENT_PRIMARY,
            selected_hover_color=ACCENT_HOVER,
        )
        self.norm_mode_selector.grid(row=1, column=0, sticky="ew", padx=12, pady=(0, 10))

        self.norm_radio_leveling_var = ctk.BooleanVar(value=True)
        self.norm_radio_leveling_switch = ctk.CTkSwitch(
            card,
            text="Webradio-Lautstärke angleichen",
            variable=self.norm_radio_leveling_var,
            progress_color=ACCENT_PRIMARY,
        )
        self.norm_radio_leveling_switch.grid(row=3, column=0, sticky="w", padx=16, pady=(0, 10))

        self.normalize_library_button = ctk.CTkButton(
            card,
            text="🔊 Bestehende Bibliothek normalisieren (ReplayGain)",
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            command=self._handle_normalize_library,
        )
        self.normalize_library_button.grid(row=4, column=0, sticky="ew", padx=16, pady=(0, 6))

        self.norm_feedback_label = ctk.CTkLabel(
            card,
            text="",
            font=ctk.CTkFont(size=12),
            text_color=TEXT_MUTED,
        )
        self.norm_feedback_label.grid(row=5, column=0, sticky="w", padx=16, pady=(0, 12))

    def _build_usage_limits_card(self) -> None:
        card = create_section_card(self, "Nutzungszeiten & Schlafenszeit")
        card.grid(row=2, column=0, sticky="ew", pady=(0, 12))

        self.usage_enabled_var = ctk.BooleanVar(value=False)
        self.usage_enabled_switch = ctk.CTkSwitch(
            card,
            text="Schlafenszeit-Sperre aktivieren",
            variable=self.usage_enabled_var,
            progress_color=ACCENT_PRIMARY,
            command=self._sync_usage_picker_states,
        )
        self.usage_enabled_switch.grid(row=1, column=0, sticky="w", padx=16, pady=(0, 12))

        times_box = ctk.CTkFrame(card, fg_color=BG_CARD_INNER, corner_radius=8)
        times_box.grid(row=2, column=0, sticky="ew", padx=16, pady=(0, 14))
        times_box.grid_columnconfigure(0, weight=1)

        ctk.CTkLabel(
            times_box,
            text="Werktags (Montag – Freitag):",
            font=ctk.CTkFont(size=12, weight="bold"),
            text_color=TEXT_PRIMARY,
        ).grid(row=0, column=0, sticky="w", padx=12, pady=(10, 4))

        weekday_row = ctk.CTkFrame(times_box, fg_color="transparent")
        weekday_row.grid(row=1, column=0, sticky="w", padx=12, pady=(0, 10))

        ctk.CTkLabel(weekday_row, text="Erlaubt von", text_color=TEXT_MUTED).grid(
            row=0, column=0, padx=(0, 8)
        )
        self.weekday_start_picker = TimePicker(weekday_row, initial_time="07:00")
        self.weekday_start_picker.grid(row=0, column=1, padx=(0, 12))

        ctk.CTkLabel(weekday_row, text="bis", text_color=TEXT_MUTED).grid(
            row=0, column=2, padx=(0, 8)
        )
        self.weekday_end_picker = TimePicker(weekday_row, initial_time="20:00")
        self.weekday_end_picker.grid(row=0, column=3)

        ctk.CTkLabel(
            times_box,
            text="Wochenende (Samstag – Sonntag):",
            font=ctk.CTkFont(size=12, weight="bold"),
            text_color=TEXT_PRIMARY,
        ).grid(row=2, column=0, sticky="w", padx=12, pady=(2, 4))

        weekend_row = ctk.CTkFrame(times_box, fg_color="transparent")
        weekend_row.grid(row=3, column=0, sticky="w", padx=12, pady=(0, 12))

        ctk.CTkLabel(weekend_row, text="Erlaubt von", text_color=TEXT_MUTED).grid(
            row=0, column=0, padx=(0, 8)
        )
        self.weekend_start_picker = TimePicker(weekend_row, initial_time="08:00")
        self.weekend_start_picker.grid(row=0, column=1, padx=(0, 12))

        ctk.CTkLabel(weekend_row, text="bis", text_color=TEXT_MUTED).grid(
            row=0, column=2, padx=(0, 8)
        )
        self.weekend_end_picker = TimePicker(weekend_row, initial_time="21:00")
        self.weekend_end_picker.grid(row=0, column=3)

    def _build_display_and_playback_card(self) -> None:
        card = create_section_card(self, "Bildschirm & Wiedergabe-Verhalten")
        card.grid(row=3, column=0, sticky="ew", pady=(0, 12))

        self.sleep_enabled_var = ctk.BooleanVar(value=True)
        self.sleep_enabled_switch = ctk.CTkSwitch(
            card,
            text="Bildschirm-Ruhemodus bei Inaktivität aktivieren",
            variable=self.sleep_enabled_var,
            progress_color=ACCENT_PRIMARY,
            command=self._sync_sleep_slider_state,
        )
        self.sleep_enabled_switch.grid(row=1, column=0, sticky="w", padx=16, pady=(0, 10))

        self.ambient_ui_enabled_var = ctk.BooleanVar(value=True)
        self.ambient_ui_enabled_switch = ctk.CTkSwitch(
            card,
            text="Dynamische Cover-Farben (Ambient UI)",
            variable=self.ambient_ui_enabled_var,
            progress_color=ACCENT_PRIMARY,
        )
        self.ambient_ui_enabled_switch.grid(row=2, column=0, sticky="w", padx=16, pady=(0, 10))

        self.idle_timeout_slider, self.idle_timeout_value_label = self._create_slider_row(
            card,
            3,
            "Bildschirm-Timeout bei Inaktivität:",
            10,
            1800,
            179,
            self._on_display_playback_slider_changed,
        )

        mascot_box = ctk.CTkFrame(card, fg_color=BG_CARD_INNER, corner_radius=8)
        mascot_box.grid(row=4, column=0, sticky="ew", padx=16, pady=(0, 12))

        ctk.CTkLabel(
            mascot_box,
            text="Tages-Maskottchen Zeitraum:",
            font=ctk.CTkFont(size=12, weight="bold"),
            text_color=TEXT_PRIMARY,
        ).grid(row=0, column=0, sticky="w", padx=12, pady=(10, 4))

        mascot_row = ctk.CTkFrame(mascot_box, fg_color="transparent")
        mascot_row.grid(row=1, column=0, sticky="w", padx=12, pady=(0, 10))

        ctk.CTkLabel(mascot_row, text="Tag-Bild von", text_color=TEXT_MUTED).grid(
            row=0, column=0, padx=(0, 8)
        )
        self.day_mascot_start_picker = TimePicker(mascot_row, initial_time="08:00")
        self.day_mascot_start_picker.grid(row=0, column=1, padx=(0, 12))

        ctk.CTkLabel(mascot_row, text="bis", text_color=TEXT_MUTED).grid(
            row=0, column=2, padx=(0, 8)
        )
        self.day_mascot_end_picker = TimePicker(mascot_row, initial_time="17:00")
        self.day_mascot_end_picker.grid(row=0, column=3)

        self.grace_slider, self.grace_value_label = self._create_slider_row(
            card,
            5,
            "Kachel-Entfernungs-Pause (Sekunden):",
            1,
            60,
            59,
            self._on_display_playback_slider_changed,
        )
        self.seek_step_slider, self.seek_step_value_label = self._create_slider_row(
            card,
            6,
            "Spul-Schrittweite (Sekunden):",
            5,
            60,
            55,
            self._on_display_playback_slider_changed,
        )

        self.radio_enabled_var = ctk.BooleanVar(value=True)
        self.radio_enabled_switch = ctk.CTkSwitch(
            card,
            text="Webradio erlauben (Radio-Kacheln aktivieren)",
            variable=self.radio_enabled_var,
            progress_color=ACCENT_PRIMARY,
        )
        self.radio_enabled_switch.grid(row=7, column=0, sticky="w", padx=16, pady=(2, 14))

    def _build_announcement_card(self) -> None:
        card = create_section_card(self, "📢 Eltern-Durchsagen")
        card.grid(row=4, column=0, sticky="ew", pady=(0, 12))

        self.announcement_enabled_var = ctk.BooleanVar(value=True)
        self.announcement_enabled_switch = ctk.CTkSwitch(
            card,
            text="Durchsagen erlauben (Smartphone & JoniBox Manager)",
            variable=self.announcement_enabled_var,
            progress_color=ACCENT_PRIMARY,
            command=self._sync_announcement_control_states,
        )
        self.announcement_enabled_switch.grid(row=1, column=0, sticky="w", padx=16, pady=(0, 10))

        self.announcement_min_vol_slider, self.announcement_min_vol_value_label = (
            self._create_slider_row(
                card,
                2,
                "Mindest-Lautstärke für Durchsagen (%):",
                0,
                100,
                100,
                self._on_announcement_slider_changed,
            )
        )

        self.announcement_chime_var = ctk.BooleanVar(value=True)
        self.announcement_chime_switch = ctk.CTkSwitch(
            card,
            text="Gong vor Durchsage abspielen",
            variable=self.announcement_chime_var,
            progress_color=ACCENT_PRIMARY,
        )
        self.announcement_chime_switch.grid(row=3, column=0, sticky="w", padx=16, pady=(0, 10))

        self.announcement_hold_slider, self.announcement_hold_value_label = (
            self._create_slider_row(
                card,
                4,
                "Anzeigedauer nach Durchsage (s):",
                1,
                60,
                59,
                self._on_announcement_slider_changed,
            )
        )

        tts_box = ctk.CTkFrame(card, fg_color=BG_CARD_INNER, corner_radius=8)
        tts_box.grid(row=5, column=0, sticky="ew", padx=16, pady=(0, 12))
        tts_box.grid_columnconfigure(0, weight=1)

        ctk.CTkLabel(
            tts_box,
            text="Vorlesestimme (Text-to-Speech):",
            font=ctk.CTkFont(size=12, weight="bold"),
            text_color=TEXT_PRIMARY,
        ).grid(row=0, column=0, sticky="w", padx=12, pady=(8, 4))

        self.announcement_tts_engine_var = ctk.StringVar(value="Automatisch (Piper)")
        self.announcement_tts_engine_menu = ctk.CTkOptionMenu(
            tts_box,
            values=list(_TTS_ENGINE_LABELS.keys()),
            variable=self.announcement_tts_engine_var,
            fg_color=ACCENT_SECONDARY,
            button_color=ACCENT_PRIMARY,
            button_hover_color=ACCENT_HOVER,
        )
        self.announcement_tts_engine_menu.grid(row=1, column=0, sticky="ew", padx=12, pady=(0, 10))

        scale_header = ctk.CTkFrame(tts_box, fg_color="transparent")
        scale_header.grid(row=2, column=0, sticky="ew", padx=12, pady=(0, 4))
        scale_header.grid_columnconfigure(0, weight=1)

        ctk.CTkLabel(
            scale_header,
            text="Sprechtempo (Piper, kleiner = schneller):",
            font=ctk.CTkFont(size=12),
            text_color=TEXT_PRIMARY,
        ).grid(row=0, column=0, sticky="w")

        self.announcement_length_scale_value_label = ctk.CTkLabel(
            scale_header,
            text="1.00×",
            font=ctk.CTkFont(size=12, weight="bold"),
            text_color=ACCENT_PRIMARY,
        )
        self.announcement_length_scale_value_label.grid(row=0, column=1, sticky="e")

        self.announcement_length_scale_slider = ctk.CTkSlider(
            tts_box,
            from_=0.5,
            to=2.0,
            number_of_steps=30,
            command=self._on_announcement_slider_changed,
            button_color=ACCENT_PRIMARY,
            button_hover_color=ACCENT_HOVER,
            progress_color=ACCENT_PRIMARY,
        )
        self.announcement_length_scale_slider.set(1.0)
        self.announcement_length_scale_slider.grid(row=3, column=0, sticky="ew", padx=12, pady=(0, 10))

    def _build_backup_card(self) -> None:
        card = create_section_card(self, "💾 Backup & Wiederherstellung (Snapshot)")
        card.grid(row=5, column=0, sticky="ew", pady=(0, 12))

        default_dir = os.path.join(os.path.expanduser("~"), "Documents", "JoniBox_Backups")
        ctk.CTkLabel(
            card,
            text="Sichert Einstellungen, Wecker, Kachel-Zuordnungen, Cover und Hör-Statistiken kompakt ohne MP3-Dateien.",
            font=ctk.CTkFont(size=12),
            text_color=TEXT_MUTED,
        ).grid(row=1, column=0, sticky="w", padx=16, pady=(0, 8))

        dir_row = ctk.CTkFrame(card, fg_color="transparent")
        dir_row.grid(row=2, column=0, sticky="ew", padx=16, pady=(0, 8))
        dir_row.grid_columnconfigure(0, weight=1)

        self.backup_dir_var = ctk.StringVar(value=default_dir)
        self.backup_dir_entry = ctk.CTkEntry(
            dir_row,
            textvariable=self.backup_dir_var,
            placeholder_text="Lokaler Backup-Ordner …",
        )
        self.backup_dir_entry.grid(row=0, column=0, sticky="ew", padx=(0, 8))

        self.choose_backup_dir_button = ctk.CTkButton(
            dir_row,
            text="📁 Ordner wählen …",
            width=140,
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            command=self._choose_backup_dir,
        )
        self.choose_backup_dir_button.grid(row=0, column=1)

        self.backup_retention_var = ctk.BooleanVar(value=True)
        self.backup_retention_switch = ctk.CTkSwitch(
            card,
            text="Rolling Retention: maximal die letzten 10 Snapshots behalten",
            variable=self.backup_retention_var,
            progress_color=ACCENT_PRIMARY,
        )
        self.backup_retention_switch.grid(row=3, column=0, sticky="w", padx=16, pady=(0, 10))

        btn_row = ctk.CTkFrame(card, fg_color="transparent")
        btn_row.grid(row=4, column=0, sticky="ew", padx=16, pady=(0, 8))
        btn_row.grid_columnconfigure((0, 1), weight=1)

        self.save_snapshot_button = ctk.CTkButton(
            btn_row,
            text="💾 Backup-Snapshot speichern",
            fg_color=ACCENT_PRIMARY,
            hover_color=ACCENT_HOVER,
            command=self._handle_save_backup_snapshot,
        )
        self.save_snapshot_button.grid(row=0, column=0, sticky="ew", padx=(0, 6))

        self.restore_snapshot_button = ctk.CTkButton(
            btn_row,
            text="♻️ Snapshot wiederherstellen …",
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            command=self._handle_restore_backup_snapshot,
        )
        self.restore_snapshot_button.grid(row=0, column=1, sticky="ew", padx=(6, 0))

        self.backup_feedback_label = ctk.CTkLabel(
            card,
            text="",
            font=ctk.CTkFont(size=12),
            text_color=TEXT_MUTED,
        )
        self.backup_feedback_label.grid(row=5, column=0, sticky="w", padx=16, pady=(0, 12))

    def _choose_backup_dir(self) -> None:
        chosen = filedialog.askdirectory(
            title="Backup-Ordner wählen",
            initialdir=self.backup_dir_var.get() or os.path.expanduser("~"),
            parent=self,
        )
        if chosen:
            self.backup_dir_var.set(chosen)

    def _handle_save_backup_snapshot(self) -> None:
        if self._on_save_backup_snapshot is not None:
            keep_last = 10 if self.backup_retention_var.get() else 0
            self._on_save_backup_snapshot(self.backup_dir_var.get().strip(), keep_last)

    def _handle_restore_backup_snapshot(self) -> None:
        if self._on_restore_backup_snapshot is not None:
            self._on_restore_backup_snapshot()

    def set_backup_status_message(self, message: str, is_error: bool = False) -> None:
        """Display a German feedback message in the backup & restore card."""
        color = STATUS_DANGER if is_error else STATUS_SUCCESS
        self.backup_feedback_label.configure(text=message, text_color=color)

    def _build_action_bar(self) -> None:
        action_card = ctk.CTkFrame(self, fg_color="transparent")
        action_card.grid(row=6, column=0, sticky="ew", pady=(0, 6))
        action_card.grid_columnconfigure(0, weight=1)

        button_row = ctk.CTkFrame(action_card, fg_color="transparent")
        button_row.grid(row=0, column=0, sticky="ew")
        button_row.grid_columnconfigure((0, 1), weight=1)

        self.reload_button = ctk.CTkButton(
            button_row,
            text="🔄 Vom Gerät laden",
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            command=self._handle_reload,
        )
        self.reload_button.grid(row=0, column=0, sticky="ew", padx=(0, 6))

        self.save_button = ctk.CTkButton(
            button_row,
            text="💾 Einstellungen speichern",
            fg_color=ACCENT_PRIMARY,
            hover_color=ACCENT_HOVER,
            command=self._handle_save,
        )
        self.save_button.grid(row=0, column=1, sticky="ew", padx=(6, 0))

        self.feedback_label = ctk.CTkLabel(
            action_card,
            text="",
            font=ctk.CTkFont(size=12),
            text_color=TEXT_MUTED,
        )
        self.feedback_label.grid(row=1, column=0, sticky="w", pady=(8, 0))

    def _handle_reload(self) -> None:
        if self._on_reload_settings is not None:
            self._on_reload_settings()

    def _handle_save(self) -> None:
        if self._on_save_settings is not None:
            self._on_save_settings()

    def _sync_usage_picker_states(self) -> None:
        enabled = bool(self.usage_enabled_var.get())
        self.weekday_start_picker.set_enabled(enabled)
        self.weekday_end_picker.set_enabled(enabled)
        self.weekend_start_picker.set_enabled(enabled)
        self.weekend_end_picker.set_enabled(enabled)

    def _sync_sleep_slider_state(self) -> None:
        enabled = bool(self.sleep_enabled_var.get())
        self.idle_timeout_slider.configure(state="normal" if enabled else "disabled")

    def _sync_announcement_control_states(self) -> None:
        enabled = bool(self.announcement_enabled_var.get())
        state = "normal" if enabled else "disabled"
        self.announcement_min_vol_slider.configure(state=state)
        self.announcement_chime_switch.configure(state=state)
        self.announcement_hold_slider.configure(state=state)
        self.announcement_tts_engine_menu.configure(state=state)
        self.announcement_length_scale_slider.configure(state=state)

    def _sync_normalization_control_states(self) -> None:
        enabled = bool(self.norm_enabled_var.get())
        state = "normal" if enabled else "disabled"
        self.norm_mode_selector.configure(state=state)
        self.norm_radio_leveling_switch.configure(state=state)

    def _handle_normalize_library(self) -> None:
        if self._on_normalize_library is not None:
            self._on_normalize_library()

    def set_normalization_status_message(self, message: str, is_error: bool = False) -> None:
        """Display a German feedback message in the audio normalization card."""
        color = STATUS_DANGER if is_error else STATUS_SUCCESS
        self.norm_feedback_label.configure(text=message, text_color=color)

    def set_normalization_busy(self, busy: bool) -> None:
        """Toggle the retroactive normalization button state during scanning."""
        self.normalize_library_button.configure(state="disabled" if busy else "normal")

    def _on_announcement_slider_changed(self, _value: float = 0.0) -> None:
        min_vol = max(0, min(100, int(round(self.announcement_min_vol_slider.get()))))
        hold_secs = max(1, min(60, int(round(self.announcement_hold_slider.get()))))
        length_scale = max(0.5, min(2.0, round(float(self.announcement_length_scale_slider.get()), 2)))
        self.announcement_min_vol_value_label.configure(text=f"{min_vol}%")
        self.announcement_hold_value_label.configure(text=f"{hold_secs} Sek.")
        self.announcement_length_scale_value_label.configure(text=f"{length_scale:.2f}×")

    def _on_volume_slider_changed(self, _value: float = 0.0) -> None:
        max_limit = max(1, min(100, int(round(self.max_limit_slider.get()))))
        startup_vol = max(0, min(100, int(round(self.startup_vol_slider.get()))))
        virtual_vol = max(0, min(100, int(round(self.virtual_vol_slider.get()))))

        self.max_limit_value_label.configure(text=f"{max_limit}%")
        self.startup_vol_value_label.configure(text=f"{startup_vol}%")
        self.virtual_vol_value_label.configure(text=f"{virtual_vol}%")

        real_at_100 = calculate_real_volume_preview(100, max_limit)
        real_now = calculate_real_volume_preview(virtual_vol, max_limit)
        self.volume_preview_label.configure(
            text=(
                f"Effektive Hardware-Lautstärke: aktuell {real_now:.1f}% "
                f"(Maximal {real_at_100:.0f}% bei 100% Kind-Ansicht)"
            )
        )

    def _on_display_playback_slider_changed(self, _value: float = 0.0) -> None:
        idle_secs = max(10, int(round(self.idle_timeout_slider.get())))
        grace_secs = max(1, int(round(self.grace_slider.get())))
        seek_secs = max(5, int(round(self.seek_step_slider.get())))

        self.idle_timeout_value_label.configure(text=format_idle_timeout_de(idle_secs))
        self.grace_value_label.configure(text=f"{grace_secs} Sek.")
        self.seek_step_value_label.configure(text=f"{seek_secs} Sek.")

    def load_from_dict(self, data: dict[str, Any]) -> None:
        """Validate and populate all settings controls from a config JSON dictionary."""
        self.load_from_config(JoniBoxConfig.from_dict(data))

    def load_from_config(self, config: JoniBoxConfig) -> None:
        """Populate all settings sliders, switches, and time pickers from JoniBoxConfig."""
        self._loaded_config = config

        self.max_limit_slider.set(config.volume.max_hardware_limit)
        self.startup_vol_slider.set(config.volume.startup_volume)
        self.virtual_vol_slider.set(config.volume.current_virtual_volume)
        self._on_volume_slider_changed()

        self.usage_enabled_var.set(bool(config.usage_limits.enabled))
        self.weekday_start_picker.set_time(config.usage_limits.morning_start)
        self.weekday_end_picker.set_time(config.usage_limits.evening_end)
        self.weekend_start_picker.set_time(config.usage_limits.weekend_morning_start)
        self.weekend_end_picker.set_time(config.usage_limits.weekend_evening_end)
        self._sync_usage_picker_states()

        self.sleep_enabled_var.set(bool(config.display.sleep_mode_enabled))
        self.ambient_ui_enabled_var.set(bool(config.display.ambient_ui_enabled))
        self.idle_timeout_slider.set(
            max(10, min(1800, int(config.display.idle_timeout_seconds)))
        )
        self.day_mascot_start_picker.set_time(config.display.day_mascot_start)
        self.day_mascot_end_picker.set_time(config.display.day_mascot_end)
        self._sync_sleep_slider_state()

        self.grace_slider.set(
            max(1, min(60, int(config.playback.grace_period_seconds)))
        )
        self.seek_step_slider.set(
            max(5, min(60, int(config.playback.seek_step_seconds)))
        )
        self.radio_enabled_var.set(bool(config.radio.enabled))
        self._on_display_playback_slider_changed()

        self.announcement_enabled_var.set(bool(config.announcement.enabled))
        self.announcement_min_vol_slider.set(
            max(0, min(100, int(config.announcement.min_volume)))
        )
        self.announcement_chime_var.set(bool(config.announcement.chime_enabled))
        self.announcement_hold_slider.set(
            max(1, min(60, int(config.announcement.display_hold_seconds)))
        )
        tts_engine_label = _TTS_ENGINE_REVERSE.get(
            config.announcement.tts_engine,
            "Automatisch (Piper)",
        )
        self.announcement_tts_engine_var.set(tts_engine_label)
        self.announcement_length_scale_slider.set(
            max(0.5, min(2.0, float(config.announcement.piper_length_scale)))
        )
        self._on_announcement_slider_changed()
        self._sync_announcement_control_states()

        self.norm_enabled_var.set(bool(config.audio_normalization.enabled))
        norm_mode_label = _NORM_MODE_REVERSE.get(
            config.audio_normalization.mode,
            "Album-Lautstärke erhalten",
        )
        self.norm_mode_var.set(norm_mode_label)
        self.norm_radio_leveling_var.set(bool(config.audio_normalization.radio_leveling_enabled))
        self._sync_normalization_control_states()
        self._refresh_scroll_region()

    def build_settings_payload(self) -> dict[str, Any]:
        """Collect all UI inputs into a JSON payload compatible with POST /api/settings."""
        return {
            "volume": {
                "max_hardware_limit": max(
                    1, min(100, int(round(self.max_limit_slider.get())))
                ),
                "startup_volume": max(
                    0, min(100, int(round(self.startup_vol_slider.get())))
                ),
                "current_virtual_volume": max(
                    0, min(100, int(round(self.virtual_vol_slider.get())))
                ),
            },
            "playback": {
                "grace_period_seconds": max(
                    1, min(60, int(round(self.grace_slider.get())))
                ),
                "seek_step_seconds": max(
                    5, min(60, int(round(self.seek_step_slider.get())))
                ),
            },
            "display": {
                "sleep_mode_enabled": bool(self.sleep_enabled_var.get()),
                "ambient_ui_enabled": bool(self.ambient_ui_enabled_var.get()),
                "idle_timeout_seconds": max(
                    10, min(1800, int(round(self.idle_timeout_slider.get())))
                ),
                "day_mascot_start": self.day_mascot_start_picker.get_time(),
                "day_mascot_end": self.day_mascot_end_picker.get_time(),
            },
            "usage_limits": {
                "enabled": bool(self.usage_enabled_var.get()),
                "morning_start": self.weekday_start_picker.get_time(),
                "evening_end": self.weekday_end_picker.get_time(),
                "weekend_morning_start": self.weekend_start_picker.get_time(),
                "weekend_evening_end": self.weekend_end_picker.get_time(),
            },
            "radio": {
                "enabled": bool(self.radio_enabled_var.get()),
                "reconnect_attempts": self._loaded_config.radio.reconnect_attempts,
                "reconnect_delay_seconds": self._loaded_config.radio.reconnect_delay_seconds,
                "connect_timeout_seconds": self._loaded_config.radio.connect_timeout_seconds,
            },
            "announcement": {
                "enabled": bool(self.announcement_enabled_var.get()),
                "min_volume": max(
                    0, min(100, int(round(self.announcement_min_vol_slider.get())))
                ),
                "chime_enabled": bool(self.announcement_chime_var.get()),
                "display_hold_seconds": max(
                    1, min(60, int(round(self.announcement_hold_slider.get())))
                ),
                "tts_engine": _TTS_ENGINE_LABELS.get(
                    self.announcement_tts_engine_var.get(),
                    "auto",
                ),
                "piper_model": self._loaded_config.announcement.piper_model,
                "piper_length_scale": max(
                    0.5,
                    min(2.0, round(float(self.announcement_length_scale_slider.get()), 2)),
                ),
            },
            "audio_normalization": {
                "enabled": bool(self.norm_enabled_var.get()),
                "mode": _NORM_MODE_LABELS.get(self.norm_mode_var.get(), "album"),
                "target_lufs": self._loaded_config.audio_normalization.target_lufs,
                "preamp_db": self._loaded_config.audio_normalization.preamp_db,
                "untagged_fallback_db": self._loaded_config.audio_normalization.untagged_fallback_db,
                "radio_leveling_enabled": bool(self.norm_radio_leveling_var.get()),
                "radio_gain_db": self._loaded_config.audio_normalization.radio_gain_db,
                "prevent_clipping": self._loaded_config.audio_normalization.prevent_clipping,
            },
        }

    def set_status_message(self, message: str, is_error: bool = False) -> None:
        """Display a German feedback message below the settings action buttons."""
        color = STATUS_DANGER if is_error else STATUS_SUCCESS
        self.feedback_label.configure(text=message, text_color=color)
