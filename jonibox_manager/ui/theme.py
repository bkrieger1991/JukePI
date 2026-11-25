"""Dark-mode visual theme palette and German UI formatting helpers."""

import customtkinter as ctk

from jonibox.audio_engine import AudioEngine
from jonibox_manager.models import WifiTelemetry

BG_PRIMARY = "#12151C"
BG_CARD = "#1B202B"
BG_CARD_INNER = "#232A38"
BORDER_SUBTLE = "#2E374A"

TEXT_PRIMARY = "#F1F5F9"
TEXT_MUTED = "#94A3B8"

ACCENT_PRIMARY = "#2B7DE9"
ACCENT_HOVER = "#1F66C2"
ACCENT_SECONDARY = "#334155"
ACCENT_SECONDARY_HOVER = "#475569"

STATUS_SUCCESS = "#2ECC71"
STATUS_WARNING = "#F39C12"
STATUS_DANGER = "#E74C3C"
STATUS_DANGER_HOVER = "#C0392B"
STATUS_INFO = "#38BDF8"


def format_screen_mode_de(
    screen_mode: str,
    is_playing: bool = False,
    is_sleeping: bool = False,
    is_live: bool = False,
    radio_state: str | None = None,
) -> str:
    """Translate JoniBox screen_mode and playback state into German UI text."""
    mode = str(screen_mode or "idle").strip().lower()
    if mode == "playing":
        if is_live:
            if radio_state == "error":
                return "⚠️ Webradio-Verbindung fehlgeschlagen"
            if radio_state in ("connecting", "buffering"):
                return "◌ Webradio verbindet …"
            return "🔴 LIVE – Webradio aktiv" if is_playing else "❚❚ Webradio pausiert"
        return "▶ Wiedergabe aktiv" if is_playing else "❚❚ Wiedergabe pausiert"
    if mode == "tag_removed_grace":
        return "⏳ Pausiert (Kachel entfernt – Wartezeit)"
    if mode == "idle":
        return "🌙 Ruhebildschirm (Display aus)" if is_sleeping else "🟢 Bereit (Ruhebildschirm)"
    if mode == "bedtime":
        return "🛌 Schlafenszeit (Gesperrt)"
    if mode == "unknown_tag":
        return "❓ Unbekannte Kachel erkannt"
    if mode == "error":
        return "⚠️ Fehler auf der JoniBox"
    return f"ℹ️ Status: {screen_mode}"


def format_duration_mmss(seconds: float) -> str:
    """Format a non-negative second count as MM:SS (or HH:MM:SS above 1 hour)."""
    total = max(0, int(round(float(seconds or 0.0))))
    hours, rem = divmod(total, 3600)
    minutes, secs = divmod(rem, 60)
    if hours > 0:
        return f"{hours:02d}:{minutes:02d}:{secs:02d}"
    return f"{minutes:02d}:{secs:02d}"


def format_uptime_de(uptime_seconds: int) -> str:
    """Format an integer uptime in seconds into a concise German duration string."""
    total = max(0, int(uptime_seconds or 0))
    days, rem = divmod(total, 86400)
    hours, rem = divmod(rem, 3600)
    minutes, secs = divmod(rem, 60)
    if days > 0:
        return f"{days} T. {hours} Std."
    if hours > 0:
        return f"{hours} Std. {minutes} Min."
    if minutes > 0:
        return f"{minutes} Min. {secs} Sek."
    return f"{secs} Sek."


def format_idle_timeout_de(seconds: int) -> str:
    """Format display sleep timeout seconds in German minutes/seconds."""
    total = max(10, int(seconds))
    if total % 60 == 0:
        return f"{total // 60} Min. ({total} Sek.)"
    if total > 60:
        mins, secs = divmod(total, 60)
        return f"{mins} Min. {secs} Sek."
    return f"{total} Sek."


def format_wifi_summary_de(wifi: WifiTelemetry) -> str:
    """Format WiFi SSID, signal strength, and IP address into German summary text."""
    if not wifi.connected:
        return f"Nicht verbunden ({wifi.ip_address or 'keine IP'})"

    parts: list[str] = []
    if wifi.ssid:
        parts.append(f"WLAN „{wifi.ssid}“")
    else:
        parts.append("Netzwerk verbunden")

    if wifi.signal_percent is not None and wifi.signal_dbm is not None:
        parts.append(f"Signal {wifi.signal_percent}% ({wifi.signal_dbm} dBm)")
    elif wifi.signal_percent is not None:
        parts.append(f"Signal {wifi.signal_percent}%")

    if wifi.ip_address:
        parts.append(f"IP: {wifi.ip_address}")

    return " • ".join(parts)


def calculate_real_volume_preview(virtual_volume: int, max_hardware_limit: int) -> float:
    """Return the effective hardware mpv volume percentage for UI previews."""
    return AudioEngine.virtual_to_real_volume(virtual_volume, max_hardware_limit)


def create_section_card(
    master: ctk.CTkBaseClass,
    title: str,
) -> ctk.CTkFrame:
    """Create a dark-mode section card frame with a consistent header label."""
    card = ctk.CTkFrame(
        master,
        fg_color=BG_CARD,
        corner_radius=12,
        border_width=1,
        border_color=BORDER_SUBTLE,
    )
    card.grid_columnconfigure(0, weight=1)
    header = ctk.CTkLabel(
        card,
        text=title,
        font=ctk.CTkFont(size=15, weight="bold"),
        text_color=TEXT_PRIMARY,
    )
    header.grid(row=0, column=0, sticky="w", padx=16, pady=(14, 8))
    return card
