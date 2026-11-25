"""Restore Wizard dialog showing dry-run preview and selective restore options."""

from typing import Any, Callable, Optional

import customtkinter as ctk

from jonibox_manager.ui.theme import (
    ACCENT_HOVER,
    ACCENT_PRIMARY,
    ACCENT_SECONDARY,
    ACCENT_SECONDARY_HOVER,
    BG_CARD,
    BG_PRIMARY,
    BORDER_SUBTLE,
    STATUS_WARNING,
    TEXT_MUTED,
    TEXT_PRIMARY,
)


class BackupRestoreDialog(ctk.CTkToplevel):
    """Modal wizard displaying dry-run snapshot preview and selective restore checkboxes."""

    def __init__(
        self,
        master: Any,
        preview: dict[str, Any],
        filename: str,
        on_confirm: Callable[[dict[str, bool]], None],
    ) -> None:
        super().__init__(master)
        self.title("Snapshot wiederherstellen – Vorschau")
        self.geometry("540x520")
        self.minsize(480, 440)
        self.configure(fg_color=BG_PRIMARY)
        self.transient(master)
        self.grab_set()

        self._on_confirm = on_confirm
        self.grid_columnconfigure(0, weight=1)
        self.grid_rowconfigure(1, weight=1)

        header = ctk.CTkLabel(
            self,
            text=f"♻️ Snapshot-Vorschau: {filename}",
            font=ctk.CTkFont(size=15, weight="bold"),
            text_color=TEXT_PRIMARY,
        )
        header.grid(row=0, column=0, sticky="w", padx=18, pady=(16, 8))

        card = ctk.CTkFrame(
            self,
            fg_color=BG_CARD,
            corner_radius=10,
            border_width=1,
            border_color=BORDER_SUBTLE,
        )
        card.grid(row=1, column=0, sticky="nsew", padx=18, pady=(0, 12))
        card.grid_columnconfigure(0, weight=1)

        meta = preview.get("snapshot_meta") or {}
        matched = preview.get("matched_albums") or []
        radios = preview.get("radio_tiles") or []
        missing = preview.get("missing_audio_albums") or []
        alarms_info = preview.get("alarms") or {}
        cfg_info = preview.get("config") or {}
        cfg_changes = ", ".join(cfg_info.get("changes") or []) or "keine"

        summary_lines = [
            f"Erstellt am: {meta.get('created_at') or 'unbekannt'} ({meta.get('device_name') or 'JoniBox'})",
            f"• Passende Alben auf JoniBox: {len(matched)}",
            f"• Radio-Kacheln (sofort wiederherstellbar): {len(radios)}",
            f"• Wecker im Snapshot: {alarms_info.get('snapshot_count', 0)}",
            f"• Geänderte Einstellungs-Bereiche: {cfg_changes}",
        ]

        summary_label = ctk.CTkLabel(
            card,
            text="\n".join(summary_lines),
            justify="left",
            font=ctk.CTkFont(size=12),
            text_color=TEXT_PRIMARY,
        )
        summary_label.grid(row=0, column=0, sticky="w", padx=16, pady=(14, 8))

        if missing:
            missing_names = ", ".join(str(item.get("folder", "")) for item in missing[:5])
            suffix = f" (+{len(missing) - 5} weitere)" if len(missing) > 5 else ""
            warn_label = ctk.CTkLabel(
                card,
                text=(
                    f"⚠️ {len(missing)} Album/Alben fehlen auf der JoniBox (keine Audiodateien vorhanden) "
                    f"und werden übersprungen:\n{missing_names}{suffix}"
                ),
                justify="left",
                wraplength=460,
                font=ctk.CTkFont(size=12),
                text_color=STATUS_WARNING,
            )
            warn_label.grid(row=1, column=0, sticky="w", padx=16, pady=(0, 10))

        ctk.CTkLabel(
            card,
            text="Welche Bereiche sollen wiederhergestellt werden?",
            font=ctk.CTkFont(size=12, weight="bold"),
            text_color=TEXT_MUTED,
        ).grid(row=2, column=0, sticky="w", padx=16, pady=(6, 6))

        self.restore_config_var = ctk.BooleanVar(value=bool(cfg_info.get("included", True)))
        self.restore_alarms_var = ctk.BooleanVar(value=bool(alarms_info.get("included", True)))
        self.restore_library_var = ctk.BooleanVar(value=True)
        self.restore_stats_var = ctk.BooleanVar(value=True)

        ctk.CTkCheckBox(
            card,
            text="Einstellungen (config.json, API-Token bleibt erhalten)",
            variable=self.restore_config_var,
        ).grid(row=3, column=0, sticky="w", padx=16, pady=4)
        ctk.CTkCheckBox(
            card,
            text="Wecker (alarms.json)",
            variable=self.restore_alarms_var,
        ).grid(row=4, column=0, sticky="w", padx=16, pady=4)
        ctk.CTkCheckBox(
            card,
            text="Alben-Metadaten, Kachel-Zuordnungen, Cover & Maskottchen",
            variable=self.restore_library_var,
        ).grid(row=5, column=0, sticky="w", padx=16, pady=4)
        ctk.CTkCheckBox(
            card,
            text="Hör-Statistiken (statistics.json)",
            variable=self.restore_stats_var,
        ).grid(row=6, column=0, sticky="w", padx=16, pady=(4, 14))

        btn_row = ctk.CTkFrame(self, fg_color="transparent")
        btn_row.grid(row=2, column=0, sticky="ew", padx=18, pady=(0, 16))
        btn_row.grid_columnconfigure((0, 1), weight=1)

        ctk.CTkButton(
            btn_row,
            text="Abbrechen",
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            command=self.destroy,
        ).grid(row=0, column=0, sticky="ew", padx=(0, 6))

        ctk.CTkButton(
            btn_row,
            text="♻️ Jetzt wiederherstellen",
            fg_color=ACCENT_PRIMARY,
            hover_color=ACCENT_HOVER,
            command=self._confirm_clicked,
        ).grid(row=0, column=1, sticky="ew", padx=(6, 0))

    def _confirm_clicked(self) -> None:
        options = {
            "restore_config": bool(self.restore_config_var.get()),
            "restore_alarms": bool(self.restore_alarms_var.get()),
            "restore_library_metadata": bool(self.restore_library_var.get()),
            "restore_statistics": bool(self.restore_stats_var.get()),
        }
        self.destroy()
        self._on_confirm(options)
