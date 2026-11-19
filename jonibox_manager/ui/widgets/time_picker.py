"""24-hour HH:MM time-picker widget using CustomTkinter option menus."""

import re
from typing import Any, Callable, Optional

import customtkinter as ctk

from jonibox_manager.ui.theme import ACCENT_SECONDARY, ACCENT_SECONDARY_HOVER, TEXT_PRIMARY

_TIME_RE = re.compile(r"^([01]\d|2[0-3]):([0-5]\d)$")
_HOUR_VALUES: list[str] = [f"{hour:02d}" for hour in range(24)]
_BASE_MINUTE_VALUES: list[str] = [f"{minute:02d}" for minute in range(0, 60, 5)]


class TimePicker(ctk.CTkFrame):
    """Compact HH:MM time selector with hour and minute dropdown menus."""

    def __init__(
        self,
        master: Any,
        initial_time: str = "07:00",
        on_change: Optional[Callable[[str], None]] = None,
        **kwargs: Any,
    ) -> None:
        kwargs.setdefault("fg_color", "transparent")
        super().__init__(master, **kwargs)

        self._on_change: Optional[Callable[[str], None]] = on_change
        self._minute_values: list[str] = list(_BASE_MINUTE_VALUES)

        self.hour_var = ctk.StringVar(value="07")
        self.minute_var = ctk.StringVar(value="00")

        self.hour_menu = ctk.CTkOptionMenu(
            self,
            values=_HOUR_VALUES,
            variable=self.hour_var,
            width=56,
            fg_color=ACCENT_SECONDARY,
            button_color=ACCENT_SECONDARY_HOVER,
            button_hover_color=ACCENT_SECONDARY_HOVER,
            text_color=TEXT_PRIMARY,
            command=self._handle_selection,
        )
        self.hour_menu.grid(row=0, column=0, padx=(0, 4))

        self.colon_label = ctk.CTkLabel(
            self,
            text=":",
            font=ctk.CTkFont(size=14, weight="bold"),
            text_color=TEXT_PRIMARY,
        )
        self.colon_label.grid(row=0, column=1, padx=2)

        self.minute_menu = ctk.CTkOptionMenu(
            self,
            values=self._minute_values,
            variable=self.minute_var,
            width=56,
            fg_color=ACCENT_SECONDARY,
            button_color=ACCENT_SECONDARY_HOVER,
            button_hover_color=ACCENT_SECONDARY_HOVER,
            text_color=TEXT_PRIMARY,
            command=self._handle_selection,
        )
        self.minute_menu.grid(row=0, column=2, padx=(4, 0))

        self.set_time(initial_time)

    def _handle_selection(self, _value: str) -> None:
        if self._on_change is not None:
            self._on_change(self.get_time())

    def get_time(self) -> str:
        """Return the currently selected time formatted as HH:MM."""
        hour = self.hour_var.get().strip().zfill(2)
        minute = self.minute_var.get().strip().zfill(2)
        candidate = f"{hour}:{minute}"
        if _TIME_RE.match(candidate):
            return candidate
        return "00:00"

    def set_time(self, time_str: str) -> None:
        """Parse an HH:MM string and update both dropdown menus."""
        match = _TIME_RE.match(str(time_str or "").strip())
        if not match:
            return
        hour_str, minute_str = match.group(1), match.group(2)

        if minute_str not in self._minute_values:
            merged = sorted(set(_BASE_MINUTE_VALUES) | {minute_str})
            self._minute_values = merged
            self.minute_menu.configure(values=self._minute_values)

        self.hour_var.set(hour_str)
        self.minute_var.set(minute_str)

    def set_enabled(self, enabled: bool) -> None:
        """Enable or disable interaction with both dropdown menus."""
        state = "normal" if enabled else "disabled"
        self.hour_menu.configure(state=state)
        self.minute_menu.configure(state=state)
