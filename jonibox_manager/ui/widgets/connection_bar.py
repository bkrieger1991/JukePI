"""Top connection bar widget with mDNS auto-discovery and health status indicator."""

from typing import Any, Callable, Optional

import customtkinter as ctk

from jonibox_manager.models import ConnectionHealth
from jonibox_manager.ui.theme import (
    ACCENT_PRIMARY,
    ACCENT_HOVER,
    ACCENT_SECONDARY,
    ACCENT_SECONDARY_HOVER,
    BG_CARD,
    BG_CARD_INNER,
    BORDER_SUBTLE,
    STATUS_DANGER,
    STATUS_SUCCESS,
    STATUS_WARNING,
    TEXT_MUTED,
    TEXT_PRIMARY,
)


class ConnectionBar(ctk.CTkFrame):
    """Header bar managing JoniBox host/port/token inputs and connection health display."""

    def __init__(
        self,
        master: Any,
        initial_host: str = "musikbox.local",
        initial_port: int = 8080,
        initial_token: str = "",
        on_connect: Optional[Callable[[], None]] = None,
        on_discover: Optional[Callable[[], None]] = None,
        **kwargs: Any,
    ) -> None:
        kwargs.setdefault("fg_color", BG_CARD)
        kwargs.setdefault("corner_radius", 12)
        kwargs.setdefault("border_width", 1)
        kwargs.setdefault("border_color", BORDER_SUBTLE)
        super().__init__(master, **kwargs)

        self._on_connect = on_connect
        self._on_discover = on_discover

        self.grid_columnconfigure(0, weight=1)

        header_row = ctk.CTkFrame(self, fg_color="transparent")
        header_row.grid(row=0, column=0, sticky="ew", padx=16, pady=(12, 6))
        header_row.grid_columnconfigure(0, weight=1)

        title_block = ctk.CTkFrame(header_row, fg_color="transparent")
        title_block.grid(row=0, column=0, sticky="w")

        self.title_label = ctk.CTkLabel(
            title_block,
            text="JoniBox Manager",
            font=ctk.CTkFont(size=20, weight="bold"),
            text_color=TEXT_PRIMARY,
        )
        self.title_label.grid(row=0, column=0, sticky="w")

        self.subtitle_label = ctk.CTkLabel(
            title_block,
            text="Eltern-Dashboard & Systemverwaltung",
            font=ctk.CTkFont(size=12),
            text_color=TEXT_MUTED,
        )
        self.subtitle_label.grid(row=1, column=0, sticky="w")

        status_pill = ctk.CTkFrame(
            header_row,
            fg_color=BG_CARD_INNER,
            corner_radius=8,
            border_width=1,
            border_color=BORDER_SUBTLE,
        )
        status_pill.grid(row=0, column=1, sticky="e")

        self.health_dot_label = ctk.CTkLabel(
            status_pill,
            text="●",
            font=ctk.CTkFont(size=14, weight="bold"),
            text_color=STATUS_WARNING,
        )
        self.health_dot_label.grid(row=0, column=0, padx=(10, 6), pady=6)

        self.health_text_label = ctk.CTkLabel(
            status_pill,
            text="Nicht verbunden",
            font=ctk.CTkFont(size=12, weight="bold"),
            text_color=TEXT_PRIMARY,
        )
        self.health_text_label.grid(row=0, column=1, padx=(0, 12), pady=6)

        controls_row = ctk.CTkFrame(self, fg_color="transparent")
        controls_row.grid(row=1, column=0, sticky="ew", padx=16, pady=(2, 12))
        controls_row.grid_columnconfigure(1, weight=2)
        controls_row.grid_columnconfigure(5, weight=1)

        ctk.CTkLabel(
            controls_row,
            text="Adresse:",
            font=ctk.CTkFont(size=12),
            text_color=TEXT_MUTED,
        ).grid(row=0, column=0, padx=(0, 6), sticky="w")

        self.host_entry = ctk.CTkEntry(
            controls_row,
            placeholder_text="musikbox.local oder IP",
            width=200,
        )
        self.host_entry.insert(0, str(initial_host))
        self.host_entry.grid(row=0, column=1, padx=(0, 12), sticky="ew")

        ctk.CTkLabel(
            controls_row,
            text="Port:",
            font=ctk.CTkFont(size=12),
            text_color=TEXT_MUTED,
        ).grid(row=0, column=2, padx=(0, 6), sticky="w")

        self.port_entry = ctk.CTkEntry(
            controls_row,
            placeholder_text="8080",
            width=72,
        )
        self.port_entry.insert(0, str(initial_port))
        self.port_entry.grid(row=0, column=3, padx=(0, 12), sticky="w")

        ctk.CTkLabel(
            controls_row,
            text="API-Token:",
            font=ctk.CTkFont(size=12),
            text_color=TEXT_MUTED,
        ).grid(row=0, column=4, padx=(0, 6), sticky="w")

        self.token_entry = ctk.CTkEntry(
            controls_row,
            placeholder_text="Optional",
            show="*",
            width=140,
        )
        if initial_token:
            self.token_entry.insert(0, initial_token)
        self.token_entry.grid(row=0, column=5, padx=(0, 12), sticky="ew")

        self.discover_button = ctk.CTkButton(
            controls_row,
            text="🔍 Auto-Suche (mDNS)",
            width=155,
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            command=self._handle_discover,
        )
        self.discover_button.grid(row=0, column=6, padx=(0, 8))

        self.connect_button = ctk.CTkButton(
            controls_row,
            text="🔗 Verbinden",
            width=120,
            fg_color=ACCENT_PRIMARY,
            hover_color=ACCENT_HOVER,
            command=self._handle_connect,
        )
        self.connect_button.grid(row=0, column=7)

    def _handle_discover(self) -> None:
        if self._on_discover is not None:
            self._on_discover()

    def _handle_connect(self) -> None:
        if self._on_connect is not None:
            self._on_connect()

    def get_connection_params(self) -> tuple[str, int, str]:
        """Read normalized (host, port, api_token) values from the input entries."""
        host = self.host_entry.get().strip() or "musikbox.local"
        raw_port = self.port_entry.get().strip()
        try:
            port = max(1, min(65535, int(raw_port)))
        except ValueError:
            port = 8080
        token = self.token_entry.get().strip()
        return (host, port, token)

    def set_connection_params(self, host: str, port: int, api_token: str = "") -> None:
        """Populate host, port, and optional token fields programmatically."""
        self.host_entry.delete(0, "end")
        self.host_entry.insert(0, str(host))

        self.port_entry.delete(0, "end")
        self.port_entry.insert(0, str(port))

        self.token_entry.delete(0, "end")
        if api_token:
            self.token_entry.insert(0, api_token)

    def set_searching(self, searching: bool) -> None:
        """Update status badge and disable connection buttons during mDNS search."""
        state = "disabled" if searching else "normal"
        self.discover_button.configure(state=state)
        self.connect_button.configure(state=state)
        if searching:
            self.health_dot_label.configure(text_color=STATUS_WARNING)
            self.health_text_label.configure(text="Suche JoniBox im Netzwerk …")

    def update_health(self, health: ConnectionHealth) -> None:
        """Reflect a ConnectionHealth snapshot on the status indicator pill."""
        if health.connected:
            endpoint = health.ip_address or health.host
            latency_part = (
                f" • {health.latency_ms:.0f} ms"
                if health.latency_ms is not None
                else ""
            )
            self.health_dot_label.configure(text_color=STATUS_SUCCESS)
            self.health_text_label.configure(
                text=f"Verbunden mit {health.device_name} ({endpoint}:{health.port}){latency_part}"
            )
        elif health.auth_required:
            self.health_dot_label.configure(text_color=STATUS_WARNING)
            self.health_text_label.configure(
                text=f"API-Token erforderlich ({health.host}:{health.port})"
            )
        else:
            self.health_dot_label.configure(text_color=STATUS_DANGER)
            summary = f"Nicht verbunden ({health.host}:{health.port})"
            if health.error_message and len(health.error_message) <= 48:
                summary = health.error_message
            self.health_text_label.configure(text=summary)
