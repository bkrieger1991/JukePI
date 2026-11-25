"""Alarm clock overview and editor view inside JoniBox Manager."""

from typing import Any, Callable, Optional

import customtkinter as ctk

from jonibox.alarm_manager import WEEKDAY_NAMES_DE
from jonibox_manager.ui.theme import (
    ACCENT_HOVER,
    ACCENT_PRIMARY,
    ACCENT_SECONDARY,
    ACCENT_SECONDARY_HOVER,
    BG_CARD_INNER,
    STATUS_DANGER,
    STATUS_DANGER_HOVER,
    STATUS_SUCCESS,
    TEXT_MUTED,
    TEXT_PRIMARY,
    create_section_card,
)
from jonibox_manager.ui.widgets.scrollable_panel import ScrollablePanel


class AlarmsView(ScrollablePanel):
    """Manage unlimited smartphone-style JoniBox alarms and local MP3 ringtones."""

    def __init__(
        self,
        master: Any,
        on_refresh_alarms: Optional[Callable[[], None]] = None,
        on_save_alarm: Optional[Callable[[Optional[str], dict[str, Any]], None]] = None,
        on_delete_alarm: Optional[Callable[[str], None]] = None,
        on_toggle_alarm: Optional[Callable[[str, bool], None]] = None,
        on_test_alarm: Optional[Callable[[str], None]] = None,
        **kwargs: Any,
    ) -> None:
        kwargs.setdefault("fg_color", "transparent")
        super().__init__(master, **kwargs)

        self._on_refresh_alarms = on_refresh_alarms
        self._on_save_alarm = on_save_alarm
        self._on_delete_alarm = on_delete_alarm
        self._on_toggle_alarm = on_toggle_alarm
        self._on_test_alarm = on_test_alarm

        self._editing_alarm_id: Optional[str] = None
        self._available_sounds: list[dict[str, str]] = []

        self.grid_columnconfigure(0, weight=5, uniform="alarm_cols")
        self.grid_columnconfigure(1, weight=6, uniform="alarm_cols")

        self._build_list_card()
        self._build_editor_card()

    def _build_list_card(self) -> None:
        card = create_section_card(self, "⏰ Geplante Wecker")
        card.grid(row=0, column=0, sticky="nsew", padx=(0, 8))
        card.grid_rowconfigure(2, weight=1)

        top_bar = ctk.CTkFrame(card, fg_color="transparent")
        top_bar.grid(row=1, column=0, sticky="ew", padx=16, pady=(0, 8))
        top_bar.grid_columnconfigure(0, weight=1)

        self.new_alarm_button = ctk.CTkButton(
            top_bar,
            text="+ Neuer Wecker",
            fg_color=ACCENT_PRIMARY,
            hover_color=ACCENT_HOVER,
            command=self.reset_editor,
        )
        self.new_alarm_button.grid(row=0, column=0, sticky="w")

        self.refresh_button = ctk.CTkButton(
            top_bar,
            text="↻ Aktualisieren",
            width=120,
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            command=lambda: self._on_refresh_alarms() if self._on_refresh_alarms else None,
        )
        self.refresh_button.grid(row=0, column=1, sticky="e")

        self.list_container = ctk.CTkFrame(card, fg_color="transparent")
        self.list_container.grid(row=2, column=0, sticky="nsew", padx=16, pady=(0, 12))
        self.list_container.grid_columnconfigure(0, weight=1)

        self.empty_label = ctk.CTkLabel(
            self.list_container,
            text="Noch keine Wecker vorhanden.",
            font=ctk.CTkFont(size=12),
            text_color=TEXT_MUTED,
        )
        self.empty_label.grid(row=0, column=0, pady=12)

    def _build_editor_card(self) -> None:
        card = create_section_card(self, "✏️ Wecker bearbeiten / erstellen")
        card.grid(row=0, column=1, sticky="nsew", padx=(8, 0))

        form = ctk.CTkFrame(card, fg_color="transparent")
        form.grid(row=1, column=0, sticky="ew", padx=16, pady=(0, 12))
        form.grid_columnconfigure(1, weight=1)

        ctk.CTkLabel(form, text="Uhrzeit (HH:MM):", text_color=TEXT_MUTED).grid(
            row=0, column=0, sticky="w", pady=(0, 8), padx=(0, 10)
        )
        self.time_entry = ctk.CTkEntry(form, width=100, placeholder_text="07:00")
        self.time_entry.insert(0, "07:00")
        self.time_entry.grid(row=0, column=1, sticky="w", pady=(0, 8))

        ctk.CTkLabel(form, text="Bezeichnung:", text_color=TEXT_MUTED).grid(
            row=1, column=0, sticky="w", pady=(0, 8), padx=(0, 10)
        )
        self.label_entry = ctk.CTkEntry(form, placeholder_text="z. B. Schultag")
        self.label_entry.insert(0, "Schultag")
        self.label_entry.grid(row=1, column=1, sticky="ew", pady=(0, 8))

        ctk.CTkLabel(form, text="Wiederholung:", text_color=TEXT_MUTED).grid(
            row=2, column=0, sticky="nw", pady=(4, 8), padx=(0, 10)
        )
        days_box = ctk.CTkFrame(form, fg_color="transparent")
        days_box.grid(row=2, column=1, sticky="ew", pady=(0, 8))

        preset_row = ctk.CTkFrame(days_box, fg_color="transparent")
        preset_row.grid(row=0, column=0, sticky="ew", pady=(0, 6))
        for idx, (label, days) in enumerate(
            (
                ("Einmalig", []),
                ("Täglich", [0, 1, 2, 3, 4, 5, 6]),
                ("Mo–Fr", [0, 1, 2, 3, 4]),
                ("Wochenende", [5, 6]),
            )
        ):
            ctk.CTkButton(
                preset_row,
                text=label,
                width=78,
                height=26,
                fg_color=ACCENT_SECONDARY,
                hover_color=ACCENT_SECONDARY_HOVER,
                command=lambda d=days: self._set_weekdays(d),
            ).grid(row=0, column=idx, padx=(0, 6))

        checks_row = ctk.CTkFrame(days_box, fg_color="transparent")
        checks_row.grid(row=1, column=0, sticky="ew")
        self.weekday_vars: list[ctk.BooleanVar] = []
        for idx, day_name in enumerate(WEEKDAY_NAMES_DE):
            var = ctk.BooleanVar(value=idx < 5)
            self.weekday_vars.append(var)
            ctk.CTkCheckBox(
                checks_row,
                text=day_name,
                variable=var,
                width=48,
            ).grid(row=0, column=idx, padx=(0, 4))

        ctk.CTkLabel(form, text="Weckton (Alarms/):", text_color=TEXT_MUTED).grid(
            row=3, column=0, sticky="w", pady=(0, 8), padx=(0, 10)
        )
        self.sound_menu = ctk.CTkOptionMenu(
            form,
            values=["Standard-Gong (Alarms/ leer)"],
        )
        self.sound_menu.grid(row=3, column=1, sticky="ew", pady=(0, 8))

        self.vol_label = ctk.CTkLabel(form, text="Lautstärke (55%):", text_color=TEXT_MUTED)
        self.vol_label.grid(row=4, column=0, sticky="w", pady=(0, 8), padx=(0, 10))
        self.volume_slider = ctk.CTkSlider(
            form,
            from_=5,
            to=100,
            number_of_steps=19,
            command=lambda val: self.vol_label.configure(text=f"Lautstärke ({int(round(val))}%):"),
        )
        self.volume_slider.set(55)
        self.volume_slider.grid(row=4, column=1, sticky="ew", pady=(0, 8))

        self.fade_label = ctk.CTkLabel(form, text="Einblenden (30 s):", text_color=TEXT_MUTED)
        self.fade_label.grid(row=5, column=0, sticky="w", pady=(0, 8), padx=(0, 10))
        self.fade_slider = ctk.CTkSlider(
            form,
            from_=0,
            to=120,
            number_of_steps=24,
            command=lambda val: self.fade_label.configure(text=f"Einblenden ({int(round(val))} s):"),
        )
        self.fade_slider.set(30)
        self.fade_slider.grid(row=5, column=1, sticky="ew", pady=(0, 8))

        snooze_row = ctk.CTkFrame(form, fg_color="transparent")
        snooze_row.grid(row=6, column=1, sticky="ew", pady=(0, 8))
        ctk.CTkLabel(form, text="Schlummern / Max:", text_color=TEXT_MUTED).grid(
            row=6, column=0, sticky="w", pady=(0, 8), padx=(0, 10)
        )
        self.snooze_entry = ctk.CTkEntry(snooze_row, width=64)
        self.snooze_entry.insert(0, "5")
        self.snooze_entry.grid(row=0, column=0, padx=(0, 6))
        ctk.CTkLabel(snooze_row, text="Min  |  Max:", text_color=TEXT_MUTED).grid(
            row=0, column=1, padx=(0, 6)
        )
        self.max_snooze_entry = ctk.CTkEntry(snooze_row, width=56)
        self.max_snooze_entry.insert(0, "3")
        self.max_snooze_entry.grid(row=0, column=2, padx=(0, 6))
        ctk.CTkLabel(snooze_row, text="Auto-Stopp (Min):", text_color=TEXT_MUTED).grid(
            row=0, column=3, padx=(6, 6)
        )
        self.auto_stop_entry = ctk.CTkEntry(snooze_row, width=56)
        self.auto_stop_entry.insert(0, "15")
        self.auto_stop_entry.grid(row=0, column=4)

        self.bypass_bedtime_var = ctk.BooleanVar(value=True)
        ctk.CTkCheckBox(
            form,
            text="Schlafenszeit-Sperre für diesen Wecker umgehen",
            variable=self.bypass_bedtime_var,
        ).grid(row=7, column=0, columnspan=2, sticky="w", pady=(4, 10))

        self.save_button = ctk.CTkButton(
            form,
            text="✓ Wecker speichern",
            fg_color=STATUS_SUCCESS,
            command=self._handle_save,
        )
        self.save_button.grid(row=8, column=0, columnspan=2, sticky="ew")

        self.feedback_label = ctk.CTkLabel(
            form,
            text="",
            font=ctk.CTkFont(size=12),
            text_color=TEXT_MUTED,
            anchor="w",
        )
        self.feedback_label.grid(row=9, column=0, columnspan=2, sticky="ew", pady=(8, 0))

    def _set_weekdays(self, days: list[int]) -> None:
        selected = set(days)
        for idx, var in enumerate(self.weekday_vars):
            var.set(idx in selected)

    def reset_editor(self) -> None:
        """Reset editor fields for creating a brand-new alarm."""
        self._editing_alarm_id = None
        self.time_entry.delete(0, "end")
        self.time_entry.insert(0, "07:00")
        self.label_entry.delete(0, "end")
        self.label_entry.insert(0, "Schultag")
        self._set_weekdays([0, 1, 2, 3, 4])
        self.volume_slider.set(55)
        self.vol_label.configure(text="Lautstärke (55%):")
        self.fade_slider.set(30)
        self.fade_label.configure(text="Einblenden (30 s):")
        self.snooze_entry.delete(0, "end")
        self.snooze_entry.insert(0, "5")
        self.max_snooze_entry.delete(0, "end")
        self.max_snooze_entry.insert(0, "3")
        self.auto_stop_entry.delete(0, "end")
        self.auto_stop_entry.insert(0, "15")
        self.bypass_bedtime_var.set(True)
        self.set_feedback("Neuen Wecker konfigurieren.", is_error=False)

    def load_alarm_into_editor(self, alarm: dict[str, Any]) -> None:
        """Populate editor widgets from an existing alarm dictionary."""
        self._editing_alarm_id = str(alarm.get("id") or "") or None
        self.time_entry.delete(0, "end")
        self.time_entry.insert(0, str(alarm.get("time") or "07:00"))
        self.label_entry.delete(0, "end")
        self.label_entry.insert(0, str(alarm.get("label") or "Wecker"))
        self._set_weekdays(list(alarm.get("weekdays") or []))
        sound_name = str(alarm.get("sound") or "")
        if sound_name:
            self.sound_menu.set(sound_name)
        vol = int(alarm.get("target_volume") or 55)
        self.volume_slider.set(vol)
        self.vol_label.configure(text=f"Lautstärke ({vol}%):")
        fade = int(alarm.get("fade_in_seconds") if alarm.get("fade_in_seconds") is not None else 30)
        self.fade_slider.set(fade)
        self.fade_label.configure(text=f"Einblenden ({fade} s):")
        self.snooze_entry.delete(0, "end")
        self.snooze_entry.insert(0, str(alarm.get("snooze_minutes") or 5))
        self.max_snooze_entry.delete(0, "end")
        self.max_snooze_entry.insert(0, str(alarm.get("max_snooze_count") if alarm.get("max_snooze_count") is not None else 3))
        self.auto_stop_entry.delete(0, "end")
        self.auto_stop_entry.insert(0, str(alarm.get("auto_stop_minutes") or 15))
        self.bypass_bedtime_var.set(bool(alarm.get("bypass_bedtime", True)))
        self.set_feedback(f"Bearbeite Wecker „{alarm.get('label', 'Wecker')}“.", is_error=False)

    def build_alarm_payload(self) -> dict[str, Any]:
        """Collect validated form values into an API payload dictionary."""
        selected_sound = self.sound_menu.get()
        if selected_sound.startswith("Standard-Gong"):
            selected_sound = ""
        return {
            "time": self.time_entry.get().strip() or "07:00",
            "label": self.label_entry.get().strip() or "Wecker",
            "enabled": True,
            "weekdays": [idx for idx, var in enumerate(self.weekday_vars) if var.get()],
            "sound": selected_sound,
            "target_volume": int(round(self.volume_slider.get())),
            "fade_in_seconds": int(round(self.fade_slider.get())),
            "snooze_minutes": int(self.snooze_entry.get().strip() or 5),
            "max_snooze_count": int(self.max_snooze_entry.get().strip() or 3),
            "auto_stop_minutes": int(self.auto_stop_entry.get().strip() or 15),
            "bypass_bedtime": bool(self.bypass_bedtime_var.get()),
        }

    def _handle_save(self) -> None:
        if self._on_save_alarm is None:
            return
        try:
            payload = self.build_alarm_payload()
        except ValueError:
            self.set_feedback("Bitte gültige Zahlenwerte eingeben.", is_error=True)
            return
        self._on_save_alarm(self._editing_alarm_id, payload)

    def set_feedback(self, message: str, is_error: bool = False) -> None:
        """Display status or error feedback beneath the editor."""
        self.feedback_label.configure(
            text=message,
            text_color=STATUS_DANGER if is_error else STATUS_SUCCESS,
        )

    def update_sounds(self, sounds: list[dict[str, str]]) -> None:
        """Populate the local MP3 ringtone dropdown from /api/alarms/sounds."""
        self._available_sounds = list(sounds)
        options = [s["filename"] for s in sounds if s.get("filename")]
        if not options:
            options = ["Standard-Gong (Alarms/ leer)"]
        current = self.sound_menu.get()
        self.sound_menu.configure(values=options)
        if current in options:
            self.sound_menu.set(current)
        else:
            self.sound_menu.set(options[0])

    def update_alarms(self, alarms: list[dict[str, Any]]) -> None:
        """Render the list of configured alarms with toggle, test, edit, and delete actions."""
        for child in list(self.list_container.winfo_children()):
            child.destroy()

        if not alarms:
            self.empty_label = ctk.CTkLabel(
                self.list_container,
                text="Noch keine Wecker vorhanden. Rechts neuen Wecker anlegen.",
                font=ctk.CTkFont(size=12),
                text_color=TEXT_MUTED,
            )
            self.empty_label.grid(row=0, column=0, pady=12)
            self._refresh_scroll_region()
            return

        for idx, alarm in enumerate(alarms):
            card = ctk.CTkFrame(self.list_container, fg_color=BG_CARD_INNER, corner_radius=10)
            card.grid(row=idx, column=0, sticky="ew", pady=(0, 8))
            card.grid_columnconfigure(0, weight=1)

            alarm_id = str(alarm.get("id") or "")
            time_str = str(alarm.get("time") or "07:00")
            label_str = str(alarm.get("label") or "Wecker")
            repeat_str = str(alarm.get("repeat_summary") or "Einmalig")
            sound_str = str(alarm.get("sound_label") or alarm.get("sound") or "Standard-Gong")
            enabled = bool(alarm.get("enabled", True))

            ctk.CTkLabel(
                card,
                text=f"{time_str}  •  {label_str}",
                font=ctk.CTkFont(size=15, weight="bold"),
                text_color=TEXT_PRIMARY,
                anchor="w",
            ).grid(row=0, column=0, sticky="ew", padx=12, pady=(8, 2))

            ctk.CTkLabel(
                card,
                text=f"{repeat_str} • 🎵 {sound_str} • 🔊 {alarm.get('target_volume', 55)}%",
                font=ctk.CTkFont(size=11),
                text_color=TEXT_MUTED,
                anchor="w",
            ).grid(row=1, column=0, sticky="ew", padx=12, pady=(0, 8))

            toggle_var = ctk.BooleanVar(value=enabled)
            ctk.CTkSwitch(
                card,
                text="Aktiv",
                variable=toggle_var,
                command=lambda aid=alarm_id, v=toggle_var: (
                    self._on_toggle_alarm(aid, bool(v.get())) if self._on_toggle_alarm else None
                ),
            ).grid(row=0, column=1, rowspan=2, padx=10)

            actions = ctk.CTkFrame(card, fg_color="transparent")
            actions.grid(row=2, column=0, columnspan=2, sticky="ew", padx=12, pady=(0, 8))

            ctk.CTkButton(
                actions,
                text="▶ Test",
                width=72,
                height=28,
                fg_color=ACCENT_SECONDARY,
                hover_color=ACCENT_SECONDARY_HOVER,
                command=lambda aid=alarm_id: self._on_test_alarm(aid) if self._on_test_alarm else None,
            ).grid(row=0, column=0, padx=(0, 6))

            ctk.CTkButton(
                actions,
                text="✏️ Bearbeiten",
                width=96,
                height=28,
                fg_color=ACCENT_PRIMARY,
                hover_color=ACCENT_HOVER,
                command=lambda a=alarm: self.load_alarm_into_editor(a),
            ).grid(row=0, column=1, padx=(0, 6))

            ctk.CTkButton(
                actions,
                text="🗑️ Löschen",
                width=86,
                height=28,
                fg_color=STATUS_DANGER,
                hover_color=STATUS_DANGER_HOVER,
                command=lambda aid=alarm_id: self._on_delete_alarm(aid) if self._on_delete_alarm else None,
            ).grid(row=0, column=2)

        self._refresh_scroll_region()

    def set_disconnected(self) -> None:
        """Reset alarms list when disconnected."""
        self.update_alarms([])
