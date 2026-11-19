"""Enhanced CustomTkinter scrollable panel with reliable Windows mouse-wheel support."""

import sys
import tkinter
from typing import Any, Optional

import customtkinter as ctk

from jonibox_manager.ui.theme import (
    ACCENT_PRIMARY,
    ACCENT_SECONDARY_HOVER,
    BG_CARD_INNER,
)


class ScrollablePanel(ctk.CTkScrollableFrame):
    """CTkScrollableFrame subclass that scrolls based on pointer position on Windows."""

    def __init__(self, master: Any, **kwargs: Any) -> None:
        kwargs.setdefault("fg_color", "transparent")
        kwargs.setdefault("scrollbar_fg_color", BG_CARD_INNER)
        kwargs.setdefault("scrollbar_button_color", ACCENT_SECONDARY_HOVER)
        kwargs.setdefault("scrollbar_button_hover_color", ACCENT_PRIMARY)
        super().__init__(master, **kwargs)

        self.bind("<Configure>", self._on_content_configure, add="+")

    def _on_content_configure(self, _event: Any = None) -> None:
        self._refresh_scroll_region()

    def _fit_frame_dimensions_to_canvas(self, event: Any) -> None:
        super()._fit_frame_dimensions_to_canvas(event)
        self._refresh_scroll_region()

    def _refresh_scroll_region(self) -> None:
        """Update canvas scrollregion and clamp vertical view when content fits viewport."""
        if not self.winfo_exists():
            return
        try:
            bbox = self._parent_canvas.bbox("all")
            if bbox is not None:
                self._parent_canvas.configure(scrollregion=bbox)
            viewport_h = self._parent_canvas.winfo_height()
            content_h = self.winfo_reqheight()
            if viewport_h > 1 and content_h <= viewport_h:
                self._parent_canvas.yview_moveto(0.0)
        except tkinter.TclError:
            pass

    def scroll_to_top(self) -> None:
        """Reset vertical scroll position to the top of the panel."""
        if not self.winfo_exists():
            return
        try:
            self._parent_canvas.yview_moveto(0.0)
        except tkinter.TclError:
            pass

    def _resolve_widget(self, widget: Any) -> Optional[Any]:
        """Resolve widget references or Tcl path strings into widget objects."""
        if widget is None:
            return None
        if isinstance(widget, str):
            try:
                return self.nametowidget(widget)
            except (KeyError, tkinter.TclError):
                return None
        return widget

    def _check_if_valid_scroll(self, widget: Any) -> bool:
        """Return True if widget belongs to this panel, including sliders inside it."""
        current = self._resolve_widget(widget)
        while current is not None:
            if current in (self, self._parent_canvas, self._parent_frame):
                return True
            if isinstance(current, ctk.CTkTextbox):
                return False
            if isinstance(current, ctk.CTkScrollableFrame) and current is not self:
                return False
            current = getattr(current, "master", None)
        return False

    def _resolve_wheel_target(self, event: Any) -> Optional[Any]:
        """Locate the widget under the mouse cursor for mouse-wheel routing."""
        x_root = getattr(event, "x_root", None)
        y_root = getattr(event, "y_root", None)
        if isinstance(x_root, int) and isinstance(y_root, int) and (x_root != 0 or y_root != 0):
            try:
                hovered = self.winfo_containing(x_root, y_root)
                if hovered is not None:
                    return hovered
            except tkinter.TclError:
                pass
        return getattr(event, "widget", None)

    def _mouse_wheel_all(self, event: Any) -> None:
        """Scroll vertically when the mouse pointer is over this panel regardless of focus."""
        if not self.winfo_exists():
            return

        target_widget = self._resolve_wheel_target(event)
        if not self._check_if_valid_scroll(target_widget):
            return

        # Avoid double-scrolling if the scrollbar canvas itself already handled a focused wheel event.
        scrollbar_canvas = getattr(self._scrollbar, "_canvas", None)
        if getattr(event, "widget", None) in (self._scrollbar, scrollbar_canvas):
            return

        if self._orientation == "horizontal" or self._shift_pressed:
            if self._parent_canvas.xview() == (0.0, 1.0):
                return
            self._scroll_axis(self._parent_canvas.xview, event)
            return

        viewport_h = self._parent_canvas.winfo_height()
        if self.winfo_reqheight() <= viewport_h or self._parent_canvas.yview() == (0.0, 1.0):
            return
        self._scroll_axis(self._parent_canvas.yview, event)

    @staticmethod
    def _scroll_axis(axis_fn: Any, event: Any) -> None:
        """Scroll a Tkinter canvas axis consistently across Windows, macOS, and Linux."""
        if sys.platform.startswith("win"):
            delta = getattr(event, "delta", 0)
            if delta == 0:
                return
            units = -int(delta / 3)
            if units == 0:
                units = -1 if delta > 0 else 1
            axis_fn("scroll", units, "units")
        elif sys.platform == "darwin":
            delta = getattr(event, "delta", 0)
            if delta != 0:
                axis_fn("scroll", -int(delta), "units")
        else:
            event_num = getattr(event, "num", 0)
            if event_num in (4, 5):
                axis_fn("scroll", -1 if event_num == 4 else 1, "units")
