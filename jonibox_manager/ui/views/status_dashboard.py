"""Live playback, volume, WiFi, and maintenance dashboard view."""

from typing import Any, Callable, Optional

import customtkinter as ctk

from jonibox.announcement_manager import DEFAULT_ANNOUNCEMENT_PRESETS
from jonibox_manager.models import DeviceStatus
from jonibox_manager.ui.theme import (
    ACCENT_PRIMARY,
    ACCENT_HOVER,
    ACCENT_SECONDARY,
    ACCENT_SECONDARY_HOVER,
    BG_CARD_INNER,
    STATUS_DANGER,
    STATUS_DANGER_HOVER,
    STATUS_INFO,
    STATUS_SUCCESS,
    STATUS_WARNING,
    TEXT_MUTED,
    TEXT_PRIMARY,
    create_section_card,
    format_duration_mmss,
    format_screen_mode_de,
    format_uptime_de,
    format_wifi_summary_de,
)
from jonibox_manager.ui.widgets.scrollable_panel import ScrollablePanel


class StatusDashboardView(ScrollablePanel):
    """Displays real-time JoniBox telemetry and one-click maintenance controls."""

    def __init__(
        self,
        master: Any,
        on_restart_player: Optional[Callable[[], None]] = None,
        on_reboot: Optional[Callable[[], None]] = None,
        on_rescan_library: Optional[Callable[[], None]] = None,
        on_check_connection: Optional[Callable[[], None]] = None,
        on_open_importer: Optional[Callable[[], None]] = None,
        on_send_announcement: Optional[Callable[[str, str, Optional[str]], None]] = None,
        on_dismiss_announcement: Optional[Callable[[], None]] = None,
        on_open_smartphone_app: Optional[Callable[[], None]] = None,
        on_open_alarms: Optional[Callable[[], None]] = None,
        on_snooze_alarm: Optional[Callable[[], None]] = None,
        on_dismiss_alarm: Optional[Callable[[], None]] = None,
        **kwargs: Any,
    ) -> None:
        kwargs.setdefault("fg_color", "transparent")
        super().__init__(master, **kwargs)

        self._on_restart_player = on_restart_player
        self._on_reboot = on_reboot
        self._on_rescan_library = on_rescan_library
        self._on_check_connection = on_check_connection
        self._on_open_importer = on_open_importer
        self._on_send_announcement = on_send_announcement
        self._on_dismiss_announcement = on_dismiss_announcement
        self._on_open_smartphone_app = on_open_smartphone_app
        self._on_open_alarms = on_open_alarms
        self._on_snooze_alarm = on_snooze_alarm
        self._on_dismiss_alarm = on_dismiss_alarm
        self._info_value_labels: list[ctk.CTkLabel] = []

        self.grid_columnconfigure(0, weight=1)

        self._build_playback_card()
        self._build_announcement_card()
        self._build_alarm_card()
        self._build_telemetry_card()
        self._build_maintenance_card()

    def _build_playback_card(self) -> None:
        card = create_section_card(self, "Aktuelle Wiedergabe")
        card.grid(row=0, column=0, sticky="ew", pady=(0, 12))

        badge_box = ctk.CTkFrame(card, fg_color=BG_CARD_INNER, corner_radius=8)
        badge_box.grid(row=1, column=0, sticky="ew", padx=16, pady=(0, 10))
        badge_box.grid_columnconfigure(0, weight=1)

        self.mode_badge_label = ctk.CTkLabel(
            badge_box,
            text="⚪ Warte auf Verbindung …",
            font=ctk.CTkFont(size=14, weight="bold"),
            text_color=TEXT_MUTED,
        )
        self.mode_badge_label.grid(row=0, column=0, sticky="w", padx=12, pady=8)

        self.track_title_label = ctk.CTkLabel(
            card,
            text="Kein Titel aktiv",
            font=ctk.CTkFont(size=16, weight="bold"),
            text_color=TEXT_PRIMARY,
            anchor="w",
        )
        self.track_title_label.grid(row=2, column=0, sticky="ew", padx=16, pady=(0, 2))

        self.track_meta_label = ctk.CTkLabel(
            card,
            text="Lege eine Hörspiel-Kachel auf die JoniBox",
            font=ctk.CTkFont(size=12),
            text_color=TEXT_MUTED,
            anchor="w",
        )
        self.track_meta_label.grid(row=3, column=0, sticky="ew", padx=16, pady=(0, 10))

        self.playback_progress = ctk.CTkProgressBar(card, progress_color=ACCENT_PRIMARY)
        self.playback_progress.set(0.0)
        self.playback_progress.grid(row=4, column=0, sticky="ew", padx=16, pady=(0, 6))

        time_row = ctk.CTkFrame(card, fg_color="transparent")
        time_row.grid(row=5, column=0, sticky="ew", padx=16, pady=(0, 14))
        time_row.grid_columnconfigure(0, weight=1)

        self.active_tag_label = ctk.CTkLabel(
            time_row,
            text="Aktive Kachel: Keine",
            font=ctk.CTkFont(size=12),
            text_color=TEXT_MUTED,
        )
        self.active_tag_label.grid(row=0, column=0, sticky="w")

        self.time_label = ctk.CTkLabel(
            time_row,
            text="00:00 / 00:00",
            font=ctk.CTkFont(size=12, weight="bold"),
            text_color=TEXT_PRIMARY,
        )
        self.time_label.grid(row=0, column=1, sticky="e")

    def _build_announcement_card(self) -> None:
        card = create_section_card(self, "📢 Durchsage senden")
        card.grid(row=1, column=0, sticky="ew", pady=(0, 12))

        status_row = ctk.CTkFrame(card, fg_color=BG_CARD_INNER, corner_radius=8)
        status_row.grid(row=1, column=0, sticky="ew", padx=16, pady=(0, 10))
        status_row.grid_columnconfigure(0, weight=1)

        self.announcement_status_label = ctk.CTkLabel(
            status_row,
            text="Keine Durchsage aktiv",
            font=ctk.CTkFont(size=12, weight="bold"),
            text_color=TEXT_MUTED,
            anchor="w",
        )
        self.announcement_status_label.grid(row=0, column=0, sticky="ew", padx=12, pady=8)

        self.announcement_dismiss_button = ctk.CTkButton(
            status_row,
            text="✕ Beenden",
            width=96,
            height=28,
            fg_color=STATUS_DANGER,
            hover_color=STATUS_DANGER_HOVER,
            state="disabled",
            command=self._handle_dismiss_announcement,
        )
        self.announcement_dismiss_button.grid(row=0, column=1, padx=(4, 10), pady=6)

        presets_grid = ctk.CTkFrame(card, fg_color="transparent")
        presets_grid.grid(row=2, column=0, sticky="ew", padx=16, pady=(0, 10))
        presets_grid.grid_columnconfigure((0, 1), weight=1)

        self.announcement_preset_buttons: list[ctk.CTkButton] = []
        for idx, preset in enumerate(DEFAULT_ANNOUNCEMENT_PRESETS):
            row_idx = idx // 2
            col_idx = idx % 2
            colspan = 2 if idx == len(DEFAULT_ANNOUNCEMENT_PRESETS) - 1 and idx % 2 == 0 else 1
            padx = (0, 0) if colspan == 2 else ((0, 5) if col_idx == 0 else (5, 0))
            btn = ctk.CTkButton(
                presets_grid,
                text=f"{preset.icon} {preset.label}",
                fg_color=ACCENT_SECONDARY,
                hover_color=ACCENT_SECONDARY_HOVER,
                height=32,
                command=lambda p=preset: self._handle_preset_announcement(p.text, p.icon, p.id),
            )
            btn.grid(
                row=row_idx,
                column=col_idx,
                columnspan=colspan,
                sticky="ew",
                padx=padx,
                pady=(0, 6),
            )
            self.announcement_preset_buttons.append(btn)

        custom_row = ctk.CTkFrame(card, fg_color="transparent")
        custom_row.grid(row=3, column=0, sticky="ew", padx=16, pady=(0, 8))
        custom_row.grid_columnconfigure(0, weight=1)

        self.announcement_text_entry = ctk.CTkEntry(
            custom_row,
            placeholder_text="Eigene Nachricht (z. B. Oma und Opa sind da!)",
        )
        self.announcement_text_entry.grid(row=0, column=0, sticky="ew", padx=(0, 8))
        self.announcement_text_entry.bind(
            "<Return>",
            lambda _event: self._handle_custom_announcement(),
        )

        self.announcement_send_button = ctk.CTkButton(
            custom_row,
            text="📢 Vorlesen",
            width=120,
            fg_color=ACCENT_PRIMARY,
            hover_color=ACCENT_HOVER,
            command=self._handle_custom_announcement,
        )
        self.announcement_send_button.grid(row=0, column=1)

        footer_row = ctk.CTkFrame(card, fg_color="transparent")
        footer_row.grid(row=4, column=0, sticky="ew", padx=16, pady=(0, 12))
        footer_row.grid_columnconfigure(0, weight=1)

        self.announcement_feedback_label = ctk.CTkLabel(
            footer_row,
            text="",
            font=ctk.CTkFont(size=12),
            text_color=TEXT_MUTED,
            anchor="w",
        )
        self.announcement_feedback_label.grid(row=0, column=0, sticky="ew", padx=(0, 8))

        self.smartphone_app_button = ctk.CTkButton(
            footer_row,
            text="📱 Smartphone-App",
            width=165,
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            command=self._handle_open_smartphone_app,
        )
        self.smartphone_app_button.grid(row=0, column=1, sticky="e")

    def _build_alarm_card(self) -> None:
        card = create_section_card(self, "⏰ Wecker")
        card.grid(row=2, column=0, sticky="ew", pady=(0, 12))

        status_row = ctk.CTkFrame(card, fg_color=BG_CARD_INNER, corner_radius=8)
        status_row.grid(row=1, column=0, sticky="ew", padx=16, pady=(0, 10))
        status_row.grid_columnconfigure(0, weight=1)

        self.alarm_status_label = ctk.CTkLabel(
            status_row,
            text="Kein aktiver Wecker geplant",
            font=ctk.CTkFont(size=12, weight="bold"),
            text_color=TEXT_MUTED,
            anchor="w",
        )
        self.alarm_status_label.grid(row=0, column=0, sticky="ew", padx=12, pady=8)

        btn_row = ctk.CTkFrame(card, fg_color="transparent")
        btn_row.grid(row=2, column=0, sticky="ew", padx=16, pady=(0, 12))
        btn_row.grid_columnconfigure((0, 1, 2), weight=1)

        self.alarm_snooze_button = ctk.CTkButton(
            btn_row,
            text="💤 Schlummern",
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            state="disabled",
            command=self._handle_snooze_alarm,
        )
        self.alarm_snooze_button.grid(row=0, column=0, sticky="ew", padx=(0, 4))

        self.alarm_dismiss_button = ctk.CTkButton(
            btn_row,
            text="☀️ Wecker aus",
            fg_color=STATUS_DANGER,
            hover_color=STATUS_DANGER_HOVER,
            state="disabled",
            command=self._handle_dismiss_alarm,
        )
        self.alarm_dismiss_button.grid(row=0, column=1, sticky="ew", padx=4)

        self.open_alarms_button = ctk.CTkButton(
            btn_row,
            text="⏰ Wecker verwalten",
            fg_color=ACCENT_PRIMARY,
            hover_color=ACCENT_HOVER,
            command=self._handle_open_alarms,
        )
        self.open_alarms_button.grid(row=0, column=2, sticky="ew", padx=(4, 0))

    def _build_telemetry_card(self) -> None:
        card = create_section_card(self, "Lautstärke & Netzwerk-Status")
        card.grid(row=3, column=0, sticky="ew", pady=(0, 12))

        vol_header = ctk.CTkFrame(card, fg_color="transparent")
        vol_header.grid(row=1, column=0, sticky="ew", padx=16, pady=(0, 4))
        vol_header.grid_columnconfigure(0, weight=1)

        self.virtual_vol_label = ctk.CTkLabel(
            vol_header,
            text="Kind-Ansicht: – %",
            font=ctk.CTkFont(size=13, weight="bold"),
            text_color=TEXT_PRIMARY,
        )
        self.virtual_vol_label.grid(row=0, column=0, sticky="w")

        self.real_vol_label = ctk.CTkLabel(
            vol_header,
            text="Hardware: – % (Limit: – %)",
            font=ctk.CTkFont(size=12),
            text_color=TEXT_MUTED,
        )
        self.real_vol_label.grid(row=0, column=1, sticky="e")

        self.volume_meter = ctk.CTkProgressBar(card, progress_color=STATUS_SUCCESS)
        self.volume_meter.set(0.0)
        self.volume_meter.grid(row=2, column=0, sticky="ew", padx=16, pady=(0, 12))

        info_grid = ctk.CTkFrame(card, fg_color=BG_CARD_INNER, corner_radius=8)
        info_grid.grid(row=3, column=0, sticky="ew", padx=16, pady=(0, 14))
        info_grid.grid_columnconfigure(1, weight=1)
        info_grid.bind("<Configure>", self._on_info_grid_configure, add="+")

        self.wifi_value_label = self._add_info_row(info_grid, 0, "Netzwerk / WLAN:")
        self.host_value_label = self._add_info_row(info_grid, 1, "Geräte-Hostname:")
        self.albums_value_label = self._add_info_row(info_grid, 2, "Alben in Bibliothek:")
        self.uptime_value_label = self._add_info_row(info_grid, 3, "System-Laufzeit:")
        self.unknown_tag_label = self._add_info_row(
            info_grid,
            4,
            "Letzte unbekannte Kachel:",
            pady=(4, 8),
        )

    def _on_info_grid_configure(self, event: Any) -> None:
        """Adjust value label wraplength dynamically to prevent left-side text clipping."""
        available = max(140, int(event.width) - 185)
        for label in self._info_value_labels:
            label.configure(wraplength=available)

    def _add_info_row(
        self,
        parent: ctk.CTkFrame,
        row: int,
        title: str,
        pady: tuple[int, int] = (6, 2),
    ) -> ctk.CTkLabel:
        title_lbl = ctk.CTkLabel(
            parent,
            text=title,
            font=ctk.CTkFont(size=12),
            text_color=TEXT_MUTED,
        )
        title_lbl.grid(row=row, column=0, sticky="nw", padx=(12, 8), pady=pady)

        value_lbl = ctk.CTkLabel(
            parent,
            text="–",
            font=ctk.CTkFont(size=12, weight="bold"),
            text_color=TEXT_PRIMARY,
            anchor="e",
            justify="right",
            wraplength=260,
        )
        value_lbl.grid(row=row, column=1, sticky="e", padx=(8, 12), pady=pady)
        self._info_value_labels.append(value_lbl)
        return value_lbl

    def _build_maintenance_card(self) -> None:
        card = create_section_card(self, "Wartung & Schnellaktionen")
        card.grid(row=4, column=0, sticky="ew")

        btn_grid = ctk.CTkFrame(card, fg_color="transparent")
        btn_grid.grid(row=1, column=0, sticky="ew", padx=16, pady=(0, 14))
        btn_grid.grid_columnconfigure((0, 1), weight=1)

        self.rescan_button = ctk.CTkButton(
            btn_grid,
            text="📂 Musikbibliothek neu einlesen",
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            command=self._handle_rescan,
        )
        self.rescan_button.grid(row=0, column=0, sticky="ew", padx=(0, 6), pady=(0, 8))

        self.ping_button = ctk.CTkButton(
            btn_grid,
            text="📡 Verbindung prüfen",
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            command=self._handle_check_connection,
        )
        self.ping_button.grid(row=0, column=1, sticky="ew", padx=(6, 0), pady=(0, 8))

        self.restart_player_button = ctk.CTkButton(
            btn_grid,
            text="🔄 Player-Dienst neu starten",
            fg_color=ACCENT_PRIMARY,
            hover_color=ACCENT_HOVER,
            command=self._handle_restart_player,
        )
        self.restart_player_button.grid(row=1, column=0, sticky="ew", padx=(0, 6))

        self.reboot_button = ctk.CTkButton(
            btn_grid,
            text="⚡ JoniBox neu starten (Reboot)",
            fg_color=STATUS_DANGER,
            hover_color=STATUS_DANGER_HOVER,
            command=self._handle_reboot,
        )
        self.reboot_button.grid(row=1, column=1, sticky="ew", padx=(6, 0))

        self.open_importer_button = ctk.CTkButton(
            btn_grid,
            text="🎵 Spotify-Album importieren",
            fg_color=ACCENT_PRIMARY,
            hover_color=ACCENT_HOVER,
            command=self._handle_open_importer,
        )
        self.open_importer_button.grid(row=2, column=0, columnspan=2, sticky="ew", pady=(8, 0))

    def _handle_restart_player(self) -> None:
        if self._on_restart_player is not None:
            self._on_restart_player()

    def _handle_reboot(self) -> None:
        if self._on_reboot is not None:
            self._on_reboot()

    def _handle_rescan(self) -> None:
        if self._on_rescan_library is not None:
            self._on_rescan_library()

    def _handle_check_connection(self) -> None:
        if self._on_check_connection is not None:
            self._on_check_connection()

    def _handle_open_importer(self) -> None:
        if self._on_open_importer is not None:
            self._on_open_importer()

    def _handle_preset_announcement(self, text: str, icon: str, preset_id: str) -> None:
        if self._on_send_announcement is not None:
            self._on_send_announcement(text, icon, preset_id)

    def _handle_custom_announcement(self) -> None:
        text = self.announcement_text_entry.get().strip()
        if not text:
            self.set_announcement_feedback("Bitte zuerst einen Text eingeben.", is_error=True)
            return
        if self._on_send_announcement is not None:
            self._on_send_announcement(text, "📢", None)

    def _handle_dismiss_announcement(self) -> None:
        if self._on_dismiss_announcement is not None:
            self._on_dismiss_announcement()

    def _handle_open_smartphone_app(self) -> None:
        if self._on_open_smartphone_app is not None:
            self._on_open_smartphone_app()

    def _handle_open_alarms(self) -> None:
        if self._on_open_alarms is not None:
            self._on_open_alarms()

    def _handle_snooze_alarm(self) -> None:
        if self._on_snooze_alarm is not None:
            self._on_snooze_alarm()

    def _handle_dismiss_alarm(self) -> None:
        if self._on_dismiss_alarm is not None:
            self._on_dismiss_alarm()

    def set_announcement_feedback(self, message: str, is_error: bool = False) -> None:
        """Show a status message under the announcement composer."""
        color = STATUS_DANGER if is_error else STATUS_SUCCESS
        self.announcement_feedback_label.configure(text=message, text_color=color)

    def set_disconnected(self) -> None:
        """Reset telemetry widgets when no JoniBox connection is active."""
        self.mode_badge_label.configure(
            text="⚪ Nicht verbunden",
            text_color=TEXT_MUTED,
        )
        self.track_title_label.configure(text="Keine Verbindung zur JoniBox")
        self.track_meta_label.configure(
            text="Klicke auf „Auto-Suche (mDNS)“ oder „Verbinden“"
        )
        self.playback_progress.set(0.0)
        self.active_tag_label.configure(text="Aktive Kachel: –")
        self.time_label.configure(text="00:00 / 00:00")
        self.announcement_status_label.configure(
            text="Keine Durchsage aktiv",
            text_color=TEXT_MUTED,
        )
        self.announcement_dismiss_button.configure(state="disabled")
        self.alarm_status_label.configure(
            text="Kein aktiver Wecker geplant",
            text_color=TEXT_MUTED,
        )
        self.alarm_snooze_button.configure(state="disabled")
        self.alarm_dismiss_button.configure(state="disabled")
        self.virtual_vol_label.configure(text="Kind-Ansicht: – %")
        self.real_vol_label.configure(text="Hardware: – % (Limit: – %)")
        self.volume_meter.set(0.0)
        self.wifi_value_label.configure(text="–")
        self.host_value_label.configure(text="–")
        self.albums_value_label.configure(text="–")
        self.uptime_value_label.configure(text="–")
        self.unknown_tag_label.configure(text="–")
        self._refresh_scroll_region()

    def update_status(self, status: DeviceStatus) -> None:
        """Update all dashboard widgets from a fresh DeviceStatus snapshot."""
        mode_text = format_screen_mode_de(
            status.screen_mode,
            is_playing=status.is_playing,
            is_sleeping=status.is_sleeping,
            is_live=status.is_radio,
            radio_state=status.radio_state,
        )
        mode_color = TEXT_PRIMARY
        if status.screen_mode == "playing" and status.is_radio:
            if status.radio_state == "error":
                mode_color = STATUS_DANGER
            elif status.radio_state in ("connecting", "buffering"):
                mode_color = STATUS_WARNING
            elif status.is_playing:
                mode_color = STATUS_DANGER
            else:
                mode_color = STATUS_WARNING
        elif status.screen_mode == "playing" and status.is_playing:
            mode_color = STATUS_SUCCESS
        elif status.screen_mode in ("tag_removed_grace", "unknown_tag"):
            mode_color = STATUS_WARNING
        elif status.screen_mode in ("bedtime", "error"):
            mode_color = STATUS_DANGER if status.screen_mode == "error" else STATUS_INFO

        self.mode_badge_label.configure(text=mode_text, text_color=mode_color)

        title = status.playback.track_title.strip()
        artist = status.playback.track_artist.strip()
        album = status.playback.track_album.strip()

        if status.screen_mode == "error" and status.error_message:
            self.track_title_label.configure(text="Fehlermeldung aktiv")
            self.track_meta_label.configure(text=status.error_message)
        elif status.screen_mode == "bedtime":
            self.track_title_label.configure(text="Schlafenszeit aktiv")
            self.track_meta_label.configure(
                text="Wiedergabe ist außerhalb der erlaubten Zeiten gesperrt"
            )
        elif status.is_radio:
            station_label = status.station_name or artist or album or "Webradio"
            self.track_title_label.configure(text=station_label)
            meta_parts: list[str] = []
            if title and title != station_label:
                meta_parts.append(title)
            if status.station_count > 1:
                meta_parts.append(f"Sender {status.station_index + 1} von {status.station_count}")
            if status.radio_state == "error" and status.radio_error_message:
                meta_parts.append(status.radio_error_message)
            self.track_meta_label.configure(
                text=" • ".join(meta_parts) if meta_parts else "Live-Webradio"
            )
        elif title or album:
            self.track_title_label.configure(text=title or album)
            meta_parts = [part for part in (artist, album) if part and part != title]
            self.track_meta_label.configure(
                text=" • ".join(meta_parts) if meta_parts else "Aktive Wiedergabe"
            )
        else:
            self.track_title_label.configure(text="Bereit für die nächste Kachel")
            self.track_meta_label.configure(
                text="Derzeit läuft kein Hörspiel oder Album"
            )

        duration = max(0.0, status.playback.duration)
        time_pos = max(0.0, status.playback.time_pos)
        if status.is_radio:
            self.playback_progress.set(1.0 if status.is_playing else 0.0)
            live_prefix = (
                "🔴 LIVE"
                if status.is_playing and status.radio_state not in ("connecting", "buffering", "error")
                else ("◌ VERBINDE" if status.radio_state in ("connecting", "buffering") else "❚❚ PAUSE")
            )
            self.time_label.configure(
                text=f"{live_prefix} • {format_duration_mmss(time_pos)}"
            )
        else:
            ratio = min(1.0, time_pos / duration) if duration > 0.0 else 0.0
            self.playback_progress.set(ratio)
            self.time_label.configure(
                text=f"{format_duration_mmss(time_pos)} / {format_duration_mmss(duration)}"
            )

        tag_text = status.current_tag if status.current_tag else "Keine"
        if status.current_tag and not status.tag_present:
            tag_text = f"{status.current_tag} (entfernt)"
        self.active_tag_label.configure(text=f"Aktive Kachel: {tag_text}")

        self.virtual_vol_label.configure(
            text=f"Kind-Ansicht: {status.volume.virtual_volume}%"
        )
        self.real_vol_label.configure(
            text=(
                f"Echte Lautstärke: {status.volume.real_volume:.1f}% "
                f"(Limit: {status.volume.max_hardware_limit}%)"
            )
        )
        self.volume_meter.set(max(0.0, min(1.0, status.volume.virtual_volume / 100.0)))

        self.wifi_value_label.configure(text=format_wifi_summary_de(status.wifi))
        host_text = status.wifi.hostname or status.device_name
        self.host_value_label.configure(text=host_text)
        self.albums_value_label.configure(
            text=f"{status.system.library_album_count} Alben"
        )
        self.uptime_value_label.configure(
            text=format_uptime_de(status.system.uptime_seconds)
        )
        self.unknown_tag_label.configure(
            text=status.last_unknown_tag if status.last_unknown_tag else "Keine"
        )
        if status.announcement.active:
            icon = status.announcement.icon or "📢"
            ann_text = status.announcement.text or "Durchsage aktiv"
            phase_suffix = " (läuft …)" if status.announcement.phase == "playing" else " (Anzeige)"
            self.announcement_status_label.configure(
                text=f"{icon} Aktiv: {ann_text}{phase_suffix}",
                text_color=STATUS_WARNING,
            )
            self.announcement_dismiss_button.configure(state="normal")
        else:
            self.announcement_status_label.configure(
                text="Keine Durchsage aktiv",
                text_color=TEXT_MUTED,
            )
            self.announcement_dismiss_button.configure(state="disabled")

        alarm = status.alarm
        if alarm.state == "ringing":
            self.alarm_status_label.configure(
                text=f"⏰ Wecker „{alarm.label or 'Wecker'}“ klingelt gerade!",
                text_color=STATUS_DANGER,
            )
            self.alarm_snooze_button.configure(
                state="normal" if alarm.snooze_count < alarm.max_snooze_count else "disabled"
            )
            self.alarm_dismiss_button.configure(state="normal")
        elif alarm.state == "snoozed":
            self.alarm_status_label.configure(
                text=f"💤 Schlummert ({alarm.snooze_count}/{alarm.max_snooze_count}) bis {alarm.snooze_until or '--:--'}",
                text_color=STATUS_WARNING,
            )
            self.alarm_snooze_button.configure(state="disabled")
            self.alarm_dismiss_button.configure(state="normal")
        elif alarm.next_alarm is not None:
            na = alarm.next_alarm
            self.alarm_status_label.configure(
                text=f"⏰ Nächster Wecker: {na.time} Uhr ({na.label})",
                text_color=TEXT_PRIMARY,
            )
            self.alarm_snooze_button.configure(state="disabled")
            self.alarm_dismiss_button.configure(state="disabled")
        else:
            self.alarm_status_label.configure(
                text="Kein aktiver Wecker geplant",
                text_color=TEXT_MUTED,
            )
            self.alarm_snooze_button.configure(state="disabled")
            self.alarm_dismiss_button.configure(state="disabled")
        self._refresh_scroll_region()
