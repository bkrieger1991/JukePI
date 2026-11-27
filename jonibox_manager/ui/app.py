"""Main CustomTkinter desktop application window for JoniBox Manager."""

from datetime import datetime
import gc
import logging
import os
import threading
from tkinter import filedialog, messagebox
from typing import Any, Callable, Optional

import customtkinter as ctk

from jonibox.config_manager import JoniBoxConfig
from jonibox_manager.discovery import JoniBoxDiscovery
from jonibox_manager.models import (
    AlbumImportResult,
    ConnectionHealth,
    DeviceStatus,
    ImportProgressUpdate,
    LibraryStatisticsOverview,
    PreparedAlbumEntry,
    SpotifyAlbumMetadata,
)
from jonibox_manager.radio_browser import (
    RadioStationPreset,
    StreamCheckResult,
    search_radio_browser,
    test_radio_stream,
)
from jonibox_manager.spotify_importer import (
    DEFAULT_SMB_SHARE_ROOT,
    SpotifyImportError,
    SpotifyImporter,
)
from jonibox_manager.transport import (
    IBoxTransport,
    LocalNetworkTransport,
    TransportError,
)
from jonibox_manager.ui.theme import (
    ACCENT_HOVER,
    ACCENT_PRIMARY,
    ACCENT_SECONDARY,
    ACCENT_SECONDARY_HOVER,
    BG_CARD,
    BG_PRIMARY,
    BORDER_SUBTLE,
    STATUS_DANGER,
    STATUS_SUCCESS,
    STATUS_WARNING,
    TEXT_MUTED,
)
from jonibox_manager.ui.views.alarms_view import AlarmsView
from jonibox_manager.ui.views.settings_view import SettingsView
from jonibox_manager.ui.views.spotify_importer_view import SpotifyImporterView
from jonibox_manager.ui.views.statistics_view import StatisticsDashboardView
from jonibox_manager.ui.views.status_dashboard import StatusDashboardView
from jonibox_manager.ui.widgets.backup_restore_dialog import BackupRestoreDialog
from jonibox_manager.ui.widgets.connection_bar import ConnectionBar
from jonibox_manager.ui.widgets.library_editor_dialog import LibraryEditorDialog
from jonibox_manager.ui.widgets.smartphone_announce_dialog import SmartphoneAnnounceDialog

logger = logging.getLogger(__name__)


class JoniBoxManagerApp(ctk.CTk):
    """Windows Companion App providing live telemetry and parental administration."""

    def __init__(
        self,
        transport: Optional[IBoxTransport] = None,
        discovery: Optional[JoniBoxDiscovery] = None,
        importer: Optional[SpotifyImporter] = None,
        host: str = "jonibox.local",
        port: int = 8080,
        api_token: str = "",
        auto_connect: bool = True,
        poll_interval_ms: int = 2000,
        confirm_actions: bool = True,
    ) -> None:
        ctk.set_appearance_mode("dark")
        ctk.set_default_color_theme("blue")
        super().__init__()

        self.title("JoniBox Manager – Eltern-Administration")
        self.geometry("1120x800")
        self.minsize(780, 480)
        self.configure(fg_color=BG_PRIMARY)

        if isinstance(transport, LocalNetworkTransport):
            initial_host = transport.host
            initial_port = transport.port
            initial_token = transport.api_token
        else:
            initial_host = host
            initial_port = port
            initial_token = api_token

        self.transport: IBoxTransport = transport or LocalNetworkTransport(
            host=initial_host,
            port=initial_port,
            api_token=initial_token,
        )
        self.discovery: JoniBoxDiscovery = discovery or JoniBoxDiscovery(
            default_port=initial_port
        )
        self.importer: SpotifyImporter = importer or SpotifyImporter(
            transport=self.transport
        )
        self.poll_interval_ms: int = max(500, int(poll_interval_ms))
        self.confirm_actions: bool = bool(confirm_actions)

        self._closing: bool = False
        self._busy_lock = threading.Lock()
        self._poll_in_flight: bool = False
        self._poll_after_id: Optional[str] = None
        self._startup_after_id: Optional[str] = None
        self._is_connected: bool = False
        self._settings_loaded_once: bool = False
        self._active_view: str = "dashboard"
        self._import_in_flight: bool = False
        self._import_cancel_event = threading.Event()
        self.last_status: Optional[DeviceStatus] = None
        self.last_health: Optional[ConnectionHealth] = None
        self.last_statistics: Optional[LibraryStatisticsOverview] = None

        self._build_layout(initial_host, initial_port, initial_token)
        self.protocol("WM_DELETE_WINDOW", self._on_close)
        self.refresh_prepared_albums_now()

        if auto_connect:
            self._startup_after_id = self.after(120, self._startup_connect_async)
            self._schedule_next_poll()

    def _build_layout(self, host: str, port: int, api_token: str) -> None:
        self.grid_columnconfigure(0, weight=1)
        self.grid_rowconfigure(2, weight=1)

        self.connection_bar = ConnectionBar(
            self,
            initial_host=host,
            initial_port=port,
            initial_token=api_token,
            on_connect=self._on_connect_clicked,
            on_discover=self._on_discover_clicked,
        )
        self.connection_bar.grid(row=0, column=0, sticky="ew", padx=16, pady=(16, 8))

        nav_bar = ctk.CTkFrame(
            self,
            fg_color=BG_CARD,
            corner_radius=10,
            border_width=1,
            border_color=BORDER_SUBTLE,
        )
        nav_bar.grid(row=1, column=0, sticky="ew", padx=16, pady=(0, 8))

        self.dashboard_tab_button = ctk.CTkButton(
            nav_bar,
            text="📊 Dashboard",
            fg_color=ACCENT_PRIMARY,
            hover_color=ACCENT_HOVER,
            height=34,
            command=lambda: self.switch_view("dashboard"),
        )
        self.dashboard_tab_button.grid(row=0, column=0, padx=(10, 6), pady=8)

        self.settings_tab_button = ctk.CTkButton(
            nav_bar,
            text="⚙️ Einstellungen",
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            height=34,
            command=lambda: self.switch_view("settings"),
        )
        self.settings_tab_button.grid(row=0, column=1, padx=(0, 6), pady=8)

        self.importer_tab_button = ctk.CTkButton(
            nav_bar,
            text="🎵 Alben-Upload",
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            height=34,
            command=lambda: self.switch_view("importer"),
        )
        self.importer_tab_button.grid(row=0, column=2, padx=(0, 6), pady=8)

        self.alarms_tab_button = ctk.CTkButton(
            nav_bar,
            text="⏰ Wecker",
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            height=34,
            command=lambda: self.switch_view("alarms"),
        )
        self.alarms_tab_button.grid(row=0, column=3, padx=(0, 10), pady=8)

        self.content_stack = ctk.CTkFrame(self, fg_color="transparent")
        self.content_stack.grid(row=2, column=0, sticky="nsew", padx=16, pady=(0, 8))
        self.content_stack.grid_columnconfigure(0, weight=1)
        self.content_stack.grid_rowconfigure(0, weight=1)

        self.dashboard_container = ctk.CTkFrame(self.content_stack, fg_color="transparent")
        self.dashboard_container.grid(row=0, column=0, sticky="nsew")
        self.dashboard_container.grid_columnconfigure(0, weight=5, uniform="cols")
        self.dashboard_container.grid_columnconfigure(1, weight=6, uniform="cols")
        self.dashboard_container.grid_rowconfigure(0, weight=1)

        self.status_dashboard = StatusDashboardView(
            self.dashboard_container,
            on_restart_player=self._on_restart_player_clicked,
            on_reboot=self._on_reboot_clicked,
            on_rescan_library=self._on_rescan_clicked,
            on_check_connection=self._on_connect_clicked,
            on_open_importer=lambda: self.switch_view("importer"),
            on_send_announcement=self._on_send_announcement_clicked,
            on_dismiss_announcement=self._on_dismiss_announcement_clicked,
            on_open_smartphone_app=self._on_open_smartphone_app_clicked,
            on_open_alarms=lambda: self.switch_view("alarms"),
            on_snooze_alarm=self._on_snooze_alarm_clicked,
            on_dismiss_alarm=self._on_dismiss_alarm_clicked,
        )
        self.status_dashboard.grid(row=0, column=0, sticky="nsew", padx=(0, 8))

        self.statistics_view = StatisticsDashboardView(
            self.dashboard_container,
            on_refresh_statistics=self._on_refresh_statistics_clicked,
            on_reset_album_statistics=self._on_reset_album_statistics_clicked,
        )
        self.statistics_view.grid(row=0, column=1, sticky="nsew", padx=(8, 0))

        self.settings_view = SettingsView(
            self.content_stack,
            on_save_settings=self._on_save_settings_clicked,
            on_reload_settings=self._on_reload_settings_clicked,
            on_save_backup_snapshot=self._on_save_backup_snapshot_clicked,
            on_restore_backup_snapshot=self._on_restore_backup_snapshot_clicked,
            on_normalize_library=self._on_normalize_library_clicked,
        )
        self.settings_view.grid(row=0, column=0, sticky="nsew")
        self.settings_view.grid_remove()

        self.spotify_importer_view = SpotifyImporterView(
            self.content_stack,
            on_load_metadata=self._on_load_metadata_clicked,
            on_adopt_tag=self._on_adopt_tag_clicked,
            on_deploy_album=self._on_deploy_album_clicked,
            on_prepare_album=self._on_prepare_album_clicked,
            on_cancel_import=self._on_cancel_import_clicked,
            on_refresh_prepared=self._on_refresh_prepared_clicked,
            on_deploy_prepared_album=self._on_deploy_prepared_album_clicked,
            on_load_prepared_album=self._on_load_prepared_album_clicked,
            on_delete_prepared_album=self._on_delete_prepared_album_clicked,
            on_refresh_library=self._on_refresh_library_clicked,
            on_delete_album=self._on_delete_album_clicked,
            on_edit_album=self._on_edit_album_clicked,
            on_search_radio=self._on_search_radio_clicked,
            on_test_radio_stream=self._on_test_radio_stream_clicked,
        )
        self.spotify_importer_view.grid(row=0, column=0, sticky="nsew")
        self.spotify_importer_view.grid_remove()

        self.alarms_view = AlarmsView(
            self.content_stack,
            on_refresh_alarms=self._on_refresh_alarms_clicked,
            on_save_alarm=self._on_save_alarm_clicked,
            on_delete_alarm=self._on_delete_alarm_clicked,
            on_toggle_alarm=self._on_toggle_alarm_clicked,
            on_test_alarm=self._on_test_alarm_clicked,
        )
        self.alarms_view.grid(row=0, column=0, sticky="nsew")
        self.alarms_view.grid_remove()

        footer = ctk.CTkFrame(
            self,
            fg_color=BG_CARD,
            corner_radius=8,
            border_width=1,
            border_color=BORDER_SUBTLE,
        )
        footer.grid(row=3, column=0, sticky="ew", padx=16, pady=(0, 12))
        footer.grid_columnconfigure(0, weight=1)

        self.footer_message_label = ctk.CTkLabel(
            footer,
            text="Bereit. Klicke auf „Auto-Suche (mDNS)“ oder „Verbinden“.",
            font=ctk.CTkFont(size=12),
            text_color=TEXT_MUTED,
            anchor="w",
        )
        self.footer_message_label.grid(row=0, column=0, sticky="w", padx=12, pady=6)

        self.last_sync_label = ctk.CTkLabel(
            footer,
            text="Letzte Aktualisierung: –",
            font=ctk.CTkFont(size=11),
            text_color=TEXT_MUTED,
            anchor="e",
        )
        self.last_sync_label.grid(row=0, column=1, sticky="e", padx=12, pady=6)

    def switch_view(self, view_name: str) -> None:
        """Switch between the 'dashboard', 'settings', 'importer', and 'alarms' views."""
        raw = str(view_name).strip().lower()
        if raw in ("importer", "upload", "alben-upload"):
            target = "importer"
        elif raw in ("settings", "einstellungen"):
            target = "settings"
        elif raw in ("alarms", "wecker"):
            target = "alarms"
        else:
            target = "dashboard"
        self._active_view = target

        views: dict[str, Any] = {
            "dashboard": self.dashboard_container,
            "settings": self.settings_view,
            "importer": self.spotify_importer_view,
            "alarms": self.alarms_view,
        }
        buttons: dict[str, ctk.CTkButton] = {
            "dashboard": self.dashboard_tab_button,
            "settings": self.settings_tab_button,
            "importer": self.importer_tab_button,
            "alarms": self.alarms_tab_button,
        }

        for name, panel in views.items():
            if name != target:
                panel.grid_remove()
        views[target].grid()

        for name, button in buttons.items():
            if name == target:
                button.configure(fg_color=ACCENT_PRIMARY, hover_color=ACCENT_HOVER)
            else:
                button.configure(fg_color=ACCENT_SECONDARY, hover_color=ACCENT_SECONDARY_HOVER)

        if target == "importer":
            self._run_async(self.refresh_prepared_albums_now)
            if self._is_connected:
                self._run_async(self.refresh_library_now)
        elif target == "alarms" and self._is_connected:
            self._run_async(self.refresh_alarms_now)
        elif self._is_connected:
            if target == "dashboard":
                self._run_async(self.refresh_statistics_now)
            elif target == "settings" and not self._settings_loaded_once:
                self._run_async(self.reload_settings_now)

    def _run_on_ui_thread(self, callback: Callable[[], None]) -> None:
        """Execute callback immediately on the main thread or marshal via after()."""
        if self._closing:
            return
        if threading.current_thread() is threading.main_thread():
            callback()
            return
        try:
            self.after(0, callback)
        except Exception:
            pass

    def _run_async(self, worker: Callable[[], None]) -> None:
        """Launch a background daemon thread so network I/O never stalls Tkinter."""
        threading.Thread(target=worker, daemon=True).start()

    def _set_footer_status(self, message: str, tone: str = "muted") -> None:
        color_map = {
            "success": STATUS_SUCCESS,
            "warning": STATUS_WARNING,
            "danger": STATUS_DANGER,
            "muted": TEXT_MUTED,
        }
        color = color_map.get(tone, TEXT_MUTED)

        def _apply() -> None:
            self.footer_message_label.configure(text=message, text_color=color)

        self._run_on_ui_thread(_apply)

    def _update_sync_timestamp(self) -> None:
        stamp = datetime.now().strftime("%H:%M:%S")
        self._run_on_ui_thread(
            lambda: self.last_sync_label.configure(text=f"Letzte Aktualisierung: {stamp}")
        )

    def _sync_transport_params_from_ui(self) -> tuple[str, int, str]:
        host, port, token = self.connection_bar.get_connection_params()
        if isinstance(self.transport, LocalNetworkTransport):
            self.transport.configure(host=host, port=port, api_token=token)
        return (host, port, token)

    def _apply_health_to_ui(self, health: ConnectionHealth) -> None:
        self.last_health = health
        self._is_connected = health.connected
        self.connection_bar.set_searching(False)
        self.connection_bar.update_health(health)
        if health.connected:
            if isinstance(self.transport, LocalNetworkTransport):
                self.connection_bar.set_connection_params(
                    health.host,
                    health.port,
                    self.transport.api_token,
                )
            self._set_footer_status(
                f"Verbunden mit {health.device_name} ({health.ip_address or health.host}:{health.port}).",
                tone="success",
            )
        else:
            self.status_dashboard.set_disconnected()
            self.statistics_view.set_disconnected()
            self.spotify_importer_view.set_disconnected()
            self.alarms_view.set_disconnected()
            self._set_footer_status(
                health.error_message or "Verbindung zur JoniBox fehlgeschlagen.",
                tone="warning" if health.auth_required else "danger",
            )

    def connect_manual_now(self) -> ConnectionHealth:
        """Apply connection bar inputs, probe JoniBox health, and load state if online."""
        if threading.current_thread() is threading.main_thread():
            self._sync_transport_params_from_ui()
        health = self.transport.check_connection()
        self._run_on_ui_thread(lambda: self._apply_health_to_ui(health))
        if health.connected:
            self.refresh_status_now()
            self.reload_settings_now()
            self.refresh_library_now()
            self.refresh_statistics_now()
        return health

    def run_auto_discovery_now(self) -> ConnectionHealth:
        """Run mDNS/Zeroconf discovery across the LAN and connect to the located box."""
        host, port, token = (
            self.connection_bar.get_connection_params()
            if threading.current_thread() is threading.main_thread()
            else (
                (self.transport.host, self.transport.port, self.transport.api_token)
                if isinstance(self.transport, LocalNetworkTransport)
                else ("jonibox.local", 8080, "")
            )
        )
        self._run_on_ui_thread(lambda: self.connection_bar.set_searching(True))
        health = self.discovery.discover_jonibox(
            port=port,
            api_token=token,
            extra_hosts=[host] if host else None,
        )
        if (health.connected or health.auth_required) and isinstance(
            self.transport, LocalNetworkTransport
        ):
            self.transport.configure(
                host=health.host,
                port=health.port,
                api_token=token,
            )

        self._run_on_ui_thread(lambda: self._apply_health_to_ui(health))
        if health.connected:
            self.refresh_status_now()
            self.reload_settings_now()
            self.refresh_library_now()
            self.refresh_statistics_now()
        return health

    def refresh_status_now(self) -> Optional[DeviceStatus]:
        """Fetch /api/status and update the live dashboard and health indicator."""
        try:
            raw_status = self.transport.get_status()
            status = DeviceStatus.from_dict(raw_status)
        except TransportError as exc:
            self._is_connected = False
            health = ConnectionHealth(
                connected=False,
                host=(
                    self.transport.host
                    if isinstance(self.transport, LocalNetworkTransport)
                    else "jonibox.local"
                ),
                port=(
                    self.transport.port
                    if isinstance(self.transport, LocalNetworkTransport)
                    else 8080
                ),
                error_message=str(exc),
            )
            self._run_on_ui_thread(lambda: self._apply_health_to_ui(health))
            return None

        self.last_status = status
        self._is_connected = True

        def _apply() -> None:
            self.status_dashboard.update_status(status)
            self.spotify_importer_view.update_last_unknown_tag(status.last_unknown_tag)
            host = (
                self.transport.host
                if isinstance(self.transport, LocalNetworkTransport)
                else "jonibox.local"
            )
            port = (
                self.transport.port
                if isinstance(self.transport, LocalNetworkTransport)
                else 8080
            )
            self.connection_bar.update_health(
                ConnectionHealth(
                    connected=True,
                    host=host,
                    port=port,
                    ip_address=status.wifi.ip_address or None,
                    device_name=status.device_name,
                    latency_ms=(
                        self.last_health.latency_ms if self.last_health else None
                    ),
                )
            )
            self._update_sync_timestamp()

        self._run_on_ui_thread(_apply)
        return status

    def reload_settings_now(self) -> Optional[JoniBoxConfig]:
        """Fetch /api/settings and populate the settings editor controls."""
        try:
            raw_settings = self.transport.get_settings()
            config = JoniBoxConfig.from_dict(raw_settings)
        except TransportError as exc:
            self._run_on_ui_thread(
                lambda: self.settings_view.set_status_message(
                    f"Fehler beim Laden: {exc}",
                    is_error=True,
                )
            )
            self._set_footer_status(f"Einstellungen konnten nicht geladen werden: {exc}", "danger")
            return None

        self._settings_loaded_once = True

        def _apply() -> None:
            self.settings_view.load_from_config(config)
            self.settings_view.set_status_message(
                "✓ Einstellungen aktuell von der JoniBox geladen.",
                is_error=False,
            )
            self._update_sync_timestamp()

        self._run_on_ui_thread(_apply)
        return config

    def save_settings_now(self) -> bool:
        """Collect settings from the UI and persist them on the JoniBox via POST /api/settings."""
        payload = self.settings_view.build_settings_payload()
        success = self.transport.update_settings(payload)
        if not success:
            err = self.transport.last_error or "Speichern fehlgeschlagen."
            self._run_on_ui_thread(
                lambda: self.settings_view.set_status_message(
                    f"✗ Speichern fehlgeschlagen: {err}",
                    is_error=True,
                )
            )
            self._set_footer_status(f"Einstellungen nicht gespeichert: {err}", "danger")
            return False

        updated_dict = (
            self.transport.last_updated_settings
            if isinstance(self.transport, LocalNetworkTransport)
            and self.transport.last_updated_settings is not None
            else payload
        )
        updated_cfg = JoniBoxConfig.from_dict(updated_dict)

        def _apply() -> None:
            self.settings_view.load_from_config(updated_cfg)
            self.settings_view.set_status_message(
                "✓ Einstellungen erfolgreich auf der JoniBox gespeichert.",
                is_error=False,
            )
            self._update_sync_timestamp()

        self._run_on_ui_thread(_apply)
        self._set_footer_status("Einstellungen gespeichert.", "success")
        self.refresh_status_now()
        return True

    def normalize_library_now(self, smb_share_root: Optional[str] = None) -> bool:
        """Run retroactive ReplayGain 2.0 tagging across existing albums over SMB."""
        target_root = str(smb_share_root or "").strip()
        if not target_root:
            transport_smb = (
                self.transport.smb_share_root
                if isinstance(self.transport, LocalNetworkTransport)
                else None
            )
            target_root = transport_smb or DEFAULT_SMB_SHARE_ROOT

        def _on_progress(current: int, total: int, folder_name: str) -> None:
            self._run_on_ui_thread(
                lambda: self.settings_view.set_normalization_status_message(
                    f"Analysiere Album {current}/{total}: {folder_name} …",
                    is_error=False,
                )
            )

        try:
            summary = self.importer.normalize_library_over_smb(
                smb_share_root=target_root,
                skip_if_tagged=True,
                on_progress=_on_progress,
            )
        except (SpotifyImportError, OSError) as exc:
            self._run_on_ui_thread(
                lambda: self.settings_view.set_normalization_status_message(
                    f"✗ Normalisierung fehlgeschlagen: {exc}",
                    is_error=True,
                )
            )
            self._set_footer_status(f"Bibliotheks-Normalisierung fehlgeschlagen: {exc}", "danger")
            return False
        finally:
            self._run_on_ui_thread(lambda: self.settings_view.set_normalization_busy(False))

        msg = (
            f"✓ ReplayGain fertig: {summary.tagged_files} Titel getaggt, "
            f"{summary.skipped_files} bereits normalisiert ({summary.processed_albums} Alben)."
        )
        is_err = summary.failed_files > 0 and summary.tagged_files == 0
        self._run_on_ui_thread(
            lambda: self.settings_view.set_normalization_status_message(msg, is_error=is_err)
        )
        self._set_footer_status(msg, "warning" if summary.failed_files > 0 else "success")
        return not is_err

    def save_backup_snapshot_now(self, backup_dir: str, keep_last: int = 10) -> Optional[str]:
        """Download a metadata/state snapshot ZIP into backup_dir with optional rolling retention."""
        target_dir = str(backup_dir or "").strip() or os.path.join(
            os.path.expanduser("~"), "Documents", "JoniBox_Backups"
        )
        try:
            zip_bytes, filename = self.transport.download_backup_snapshot(include_secrets=False)
            os.makedirs(target_dir, exist_ok=True)
            target_path = os.path.join(target_dir, filename)
            with open(target_path, "wb") as handle:
                handle.write(zip_bytes)

            if keep_last > 0:
                snapshots = sorted(
                    [
                        os.path.join(target_dir, name)
                        for name in os.listdir(target_dir)
                        if name.startswith("jonibox-snapshot-") and name.endswith(".zip")
                    ],
                    key=lambda p: os.path.getmtime(p),
                    reverse=True,
                )
                for old_path in snapshots[keep_last:]:
                    try:
                        os.unlink(old_path)
                    except OSError:
                        pass
        except (TransportError, OSError) as exc:
            self._run_on_ui_thread(
                lambda: self.settings_view.set_backup_status_message(
                    f"✗ Snapshot-Export fehlgeschlagen: {exc}",
                    is_error=True,
                )
            )
            self._set_footer_status(f"Backup fehlgeschlagen: {exc}", "danger")
            return None

        self._run_on_ui_thread(
            lambda: self.settings_view.set_backup_status_message(
                f"✓ Snapshot gespeichert: {target_path}",
                is_error=False,
            )
        )
        self._set_footer_status(f"Backup-Snapshot gespeichert ({filename}).", "success")
        return target_path

    def preview_and_restore_snapshot_now(self, zip_path: str) -> Optional[dict[str, Any]]:
        """Run a dry-run preview on zip_path and open the Restore Wizard dialog."""
        try:
            with open(zip_path, "rb") as handle:
                zip_bytes = handle.read()
            preview = self.transport.restore_backup_snapshot(zip_bytes, dry_run=True)
        except (OSError, TransportError) as exc:
            self._run_on_ui_thread(
                lambda: self.settings_view.set_backup_status_message(
                    f"✗ Snapshot-Prüfung fehlgeschlagen: {exc}",
                    is_error=True,
                )
            )
            self._set_footer_status(f"Snapshot-Prüfung fehlgeschlagen: {exc}", "danger")
            return None

        filename = os.path.basename(zip_path)

        def _open_wizard() -> None:
            BackupRestoreDialog(
                self,
                preview=preview,
                filename=filename,
                on_confirm=lambda opts: self._run_async(
                    lambda: self.apply_backup_restore_now(zip_bytes, opts)
                ),
            )

        self._run_on_ui_thread(_open_wizard)
        return preview

    def apply_backup_restore_now(
        self,
        zip_bytes: bytes,
        options: dict[str, bool],
    ) -> Optional[dict[str, Any]]:
        """Apply a confirmed selective snapshot restore and refresh settings/library."""
        try:
            result = self.transport.restore_backup_snapshot(
                zip_bytes,
                restore_config=bool(options.get("restore_config", True)),
                restore_alarms=bool(options.get("restore_alarms", True)),
                restore_library_metadata=bool(options.get("restore_library_metadata", True)),
                restore_statistics=bool(options.get("restore_statistics", True)),
                dry_run=False,
            )
        except TransportError as exc:
            self._run_on_ui_thread(
                lambda: self.settings_view.set_backup_status_message(
                    f"✗ Wiederherstellung fehlgeschlagen: {exc}",
                    is_error=True,
                )
            )
            self._set_footer_status(f"Wiederherstellung fehlgeschlagen: {exc}", "danger")
            return None

        r = result.get("restored") or {}
        msg = (
            f"✓ Wiederhergestellt: {r.get('albums', 0)} Alben, "
            f"{r.get('radio_tiles', 0)} Radio-Kacheln, "
            f"{r.get('statistics', 0)} Statistiken."
        )
        self._run_on_ui_thread(
            lambda: self.settings_view.set_backup_status_message(msg, is_error=False)
        )
        self._set_footer_status("Snapshot erfolgreich wiederhergestellt.", "success")
        self.reload_settings_now()
        self.refresh_library_now()
        self.refresh_alarms_now()
        return result
        return True

    def trigger_rescan_now(self) -> bool:
        """Trigger POST /api/library/rescan and refresh dashboard telemetry."""
        success = self.transport.rescan_library()
        if success:
            self._set_footer_status("Musikbibliothek neu eingelesen.", "success")
            self.refresh_status_now()
            self.refresh_library_now()
            self.refresh_statistics_now()
        else:
            err = self.transport.last_error or "Rescan fehlgeschlagen."
            self._set_footer_status(f"Bibliotheks-Scan fehlgeschlagen: {err}", "danger")
        return success

    def refresh_statistics_now(self) -> Optional[LibraryStatisticsOverview]:
        """Fetch /api/library/statistics and update the dashboard statistics panel."""
        if not hasattr(self.transport, "get_statistics"):
            return None
        try:
            raw_stats = self.transport.get_statistics()
        except TransportError as exc:
            logger.debug("Failed to load playback statistics: %s", exc)
            return None

        overview = LibraryStatisticsOverview.from_dict(raw_stats)
        self.last_statistics = overview
        self._run_on_ui_thread(
            lambda: self.statistics_view.update_statistics(overview)
        )
        return overview

    def refresh_library_now(self) -> list[dict[str, Any]]:
        """Fetch /api/library and update the album list in the Spotify Importer view."""
        try:
            albums = self.transport.get_library()
        except TransportError as exc:
            logger.debug("Failed to load library list: %s", exc)
            return []

        self._run_on_ui_thread(
            lambda: self.spotify_importer_view.update_library_list(albums)
        )
        return albums

    def delete_library_album_now(self, album_id: str) -> bool:
        """Delete an album on the JoniBox and refresh library and status views."""
        clean_id = str(album_id or "").strip()
        if not clean_id:
            return False

        deleted = False
        if hasattr(self.transport, "delete_album"):
            deleted = bool(self.transport.delete_album(clean_id))
        if deleted:
            self._set_footer_status(f"Album „{clean_id}“ gelöscht.", "success")
            self.refresh_library_now()
            self.refresh_status_now()
            self.refresh_statistics_now()
        else:
            err = self.transport.last_error or "Löschen fehlgeschlagen."
            self._set_footer_status(f"Album konnte nicht gelöscht werden: {err}", "danger")
        return deleted

    def save_library_album_edits_now(
        self,
        album_id: str,
        changes: dict[str, Any],
        cover_bytes: Optional[bytes] = None,
        dialog: Optional[LibraryEditorDialog] = None,
    ) -> tuple[bool, str]:
        """Persist metadata, NFC tag, tracks/stations, and optional cover on the JoniBox."""
        clean_id = str(album_id or "").strip()
        if not clean_id:
            return (False, "Ungültige Album-ID.")

        try:
            self.transport.update_album(clean_id, changes)
        except TransportError as exc:
            if exc.status_code == 409 and self.confirm_actions:
                conflict_title = (
                    str((exc.payload or {}).get("conflict_titel") or "einem anderen Album")
                )
                parent_win: Any = dialog if dialog is not None else self
                confirmed = messagebox.askyesno(
                    "NFC-Kachel bereits vergeben",
                    f"Diese NFC-Kachel ist bereits „{conflict_title}“ zugewiesen.\n"
                    "Möchtest du die alte Zuordnung lösen und sie hierhin verschieben?",
                    parent=parent_win,
                )
                if not confirmed:
                    return (False, "__CONFLICT_REASSIGN__")
                try:
                    self.transport.update_album(
                        clean_id,
                        {**changes, "force_reassign": True},
                    )
                except TransportError as retry_exc:
                    return (False, str(retry_exc))
            else:
                return (False, str(exc))

        if cover_bytes is not None:
            try:
                self.transport.upload_album_cover(clean_id, cover_bytes)
            except TransportError as exc:
                return (False, f"Metadaten gespeichert, aber Cover-Upload fehlgeschlagen: {exc}")

        self._set_footer_status(f"Änderungen für „{changes.get('titel') or clean_id}“ gespeichert.", "success")
        self.refresh_library_now()
        self.refresh_status_now()
        self.refresh_statistics_now()
        return (True, "")

    def reset_album_progress_now(self, album_id: str) -> bool:
        """Reset saved audiobook progress on the JoniBox and refresh library/status."""
        clean_id = str(album_id or "").strip()
        if not clean_id:
            return False
        try:
            self.transport.reset_album_progress(clean_id)
        except (TransportError, NotImplementedError) as exc:
            self._set_footer_status(f"Fortschritt konnte nicht zurückgesetzt werden: {exc}", "danger")
            return False
        self._set_footer_status(f"Hörbuch-Fortschritt für „{clean_id}“ zurückgesetzt.", "success")
        self.refresh_library_now()
        self.refresh_status_now()
        return True

    def reset_album_statistics_now(self, album_id: str) -> bool:
        """Reset per-album playback statistics on the JoniBox and refresh dashboard."""
        clean_id = str(album_id or "").strip()
        if not clean_id:
            return False
        try:
            self.transport.reset_album_statistics(clean_id)
        except (TransportError, NotImplementedError) as exc:
            self._set_footer_status(f"Statistik konnte nicht zurückgesetzt werden: {exc}", "danger")
            return False
        self._set_footer_status(f"Hörstatistik für „{clean_id}“ zurückgesetzt.", "success")
        self.refresh_statistics_now()
        return True

    def open_library_editor_dialog(self, album: dict[str, Any]) -> LibraryEditorDialog:
        """Open the modal full library editor dialog for a deployed album or radio tile."""
        self._sync_transport_params_from_ui()

        def _on_delete_from_dialog(aid: str) -> bool:
            if self.confirm_actions:
                confirmed = messagebox.askyesno(
                    "Album löschen",
                    f"Möchtest du „{album.get('titel') or aid}“ wirklich dauerhaft von der JoniBox löschen?",
                    parent=dlg,
                )
                if not confirmed:
                    return False
            return self.delete_library_album_now(aid)

        def _on_reset_progress_from_dialog(aid: str) -> bool:
            if self.confirm_actions:
                confirmed = messagebox.askyesno(
                    "Fortschritt zurücksetzen",
                    "Gespeicherten Hörbuch-Stand auf Anfang (00:00) zurücksetzen?",
                    parent=dlg,
                )
                if not confirmed:
                    return False
            return self.reset_album_progress_now(aid)

        def _on_reset_stats_from_dialog(aid: str) -> bool:
            if self.confirm_actions:
                confirmed = messagebox.askyesno(
                    "Statistik zurücksetzen",
                    "Alle Hörstatistiken für dieses Album dauerhaft auf 0 zurücksetzen?",
                    parent=dlg,
                )
                if not confirmed:
                    return False
            return self.reset_album_statistics_now(aid)

        dlg = LibraryEditorDialog(
            self,
            album=album,
            on_save=lambda aid, chg, cov: self.save_library_album_edits_now(aid, chg, cov, dlg),
            on_delete=_on_delete_from_dialog,
            on_adopt_tag=self.transport.get_last_unknown_tag,
            on_reset_progress=_on_reset_progress_from_dialog,
            on_reset_statistics=_on_reset_stats_from_dialog,
            on_test_stream=test_radio_stream,
            fetch_cover_bytes=self.transport.get_album_cover_bytes,
            fetch_statistics=self.transport.get_album_statistics,
        )
        return dlg

    def load_spotify_metadata_now(
        self,
        url: Optional[str] = None,
        source_mode: Optional[str] = None,
        local_dir: Optional[str] = None,
    ) -> Optional[SpotifyAlbumMetadata]:
        """Fetch Spotify or local folder album metadata and display preview with cover art."""
        on_main = threading.current_thread() is threading.main_thread()
        resolved_source = (
            source_mode
            if source_mode is not None
            else (self.spotify_importer_view.get_source_mode() if on_main else "spotify")
        )
        target_url = (
            url.strip()
            if url is not None
            else (self.spotify_importer_view.get_spotify_url() if on_main else "")
        )
        target_dir = (
            local_dir.strip()
            if local_dir is not None
            else (self.spotify_importer_view.get_local_directory() if on_main else "")
        )

        loading_msg = (
            "Lese lokale Album-Metadaten ein …"
            if resolved_source == "local"
            else "Lade Spotify-Metadaten …"
        )
        self._run_on_ui_thread(
            lambda: self.spotify_importer_view.set_loading_metadata(True)
        )
        self._run_on_ui_thread(
            lambda: self.spotify_importer_view.set_status_message(
                loading_msg,
                tone="info",
            )
        )
        try:
            if resolved_source == "local":
                metadata = self.importer.fetch_local_metadata(
                    target_dir, include_cover_bytes=True
                )
            else:
                metadata = self.importer.fetch_metadata(target_url, include_cover_bytes=True)
        except (SpotifyImportError, Exception) as exc:
            err_msg = str(exc)
            self._run_on_ui_thread(
                lambda: self.spotify_importer_view.set_status_message(err_msg, tone="danger")
            )
            self._set_footer_status(f"Metadaten-Fehler: {err_msg}", "danger")
            return None
        finally:
            self._run_on_ui_thread(
                lambda: self.spotify_importer_view.set_loading_metadata(False)
            )

        def _apply_preview() -> None:
            self.spotify_importer_view.display_metadata(metadata)
            self.spotify_importer_view.set_status_message(
                f"✓ Metadaten für „{metadata.title or metadata.spotify_id}“ geladen.",
                tone="success",
            )

        self._run_on_ui_thread(_apply_preview)
        self._set_footer_status(
            f"Vorschau geladen: {metadata.title or metadata.spotify_id}.",
            "success",
        )
        return metadata

    def adopt_last_unknown_tag_now(self) -> Optional[str]:
        """Fetch the last scanned unassigned NFC tag from the JoniBox and populate UID input."""
        if threading.current_thread() is threading.main_thread():
            self._sync_transport_params_from_ui()
        try:
            tag_id = self.importer.adopt_last_scanned_tag()
        except SpotifyImportError as exc:
            msg = str(exc)
            self._run_on_ui_thread(
                lambda: self.spotify_importer_view.set_status_message(msg, tone="warning")
            )
            self._set_footer_status(msg, "warning")
            return None

        def _apply_tag() -> None:
            self.spotify_importer_view.set_tag_id(tag_id)
            self.spotify_importer_view.update_last_unknown_tag(tag_id)
            self.spotify_importer_view.set_status_message(
                f"✓ Kachel-UID „{tag_id}“ von der JoniBox übernommen.",
                tone="success",
            )

        self._run_on_ui_thread(_apply_tag)
        self._set_footer_status(f"Kachel-UID „{tag_id}“ übernommen.", "success")
        return tag_id

    def refresh_prepared_albums_now(self) -> list[PreparedAlbumEntry]:
        """Scan the local staging directory and update the prepared albums panel."""
        entries = self.importer.list_prepared_albums()
        self._run_on_ui_thread(
            lambda: self.spotify_importer_view.update_prepared_albums_list(entries)
        )
        return entries

    def _resolve_importer_inputs(
        self,
        spotify_url: Optional[str] = None,
        tag_id: Optional[str] = None,
        title_override: Optional[str] = None,
        artist_override: Optional[str] = None,
        deploy_mode: Optional[str] = None,
        smb_share_root: Optional[str] = None,
        source_mode: Optional[str] = None,
        local_dir: Optional[str] = None,
        audiobook: Optional[bool] = None,
        excluded_track_numbers: Optional[set[int]] = None,
        radio_stream_url: Optional[str] = None,
        radio_stations: Optional[list[dict[str, Any]]] = None,
        radio_cover_bytes: Optional[bytes] = None,
        radio_cover_url: Optional[str] = None,
    ) -> dict[str, Any]:
        """Resolve importer parameters from explicit arguments or active UI widgets."""
        on_main = threading.current_thread() is threading.main_thread()
        if title_override is None or artist_override is None:
            ui_title, ui_artist = (
                self.spotify_importer_view.get_album_overrides() if on_main else ("", "")
            )
            resolved_title = ui_title if title_override is None else title_override
            resolved_artist = ui_artist if artist_override is None else artist_override
        else:
            resolved_title = title_override
            resolved_artist = artist_override

        return {
            "source_mode": (
                source_mode
                if source_mode is not None
                else (self.spotify_importer_view.get_source_mode() if on_main else "spotify")
            ),
            "spotify_url": (
                spotify_url
                if spotify_url is not None
                else (self.spotify_importer_view.get_spotify_url() if on_main else "")
            ),
            "local_dir": (
                local_dir
                if local_dir is not None
                else (self.spotify_importer_view.get_local_directory() if on_main else "")
            ),
            "tag_id": (
                tag_id
                if tag_id is not None
                else (self.spotify_importer_view.get_tag_id() if on_main else "")
            ),
            "title_override": resolved_title,
            "artist_override": resolved_artist,
            "deploy_mode": (
                deploy_mode
                if deploy_mode is not None
                else (self.spotify_importer_view.get_transfer_mode() if on_main else "auto")
            ),
            "smb_share_root": (
                smb_share_root
                if smb_share_root is not None
                else (self.spotify_importer_view.get_smb_share_path() if on_main else None)
            ),
            "audiobook": (
                bool(audiobook)
                if audiobook is not None
                else (self.spotify_importer_view.is_audiobook() if on_main else False)
            ),
            "excluded_track_numbers": (
                set(excluded_track_numbers)
                if excluded_track_numbers is not None
                else (
                    self.spotify_importer_view.get_excluded_track_numbers()
                    if on_main
                    else set()
                )
            ),
            "radio_stream_url": (
                radio_stream_url
                if radio_stream_url is not None
                else (self.spotify_importer_view.get_radio_stream_url() if on_main else "")
            ),
            "radio_stations": (
                list(radio_stations)
                if radio_stations is not None
                else (self.spotify_importer_view.get_radio_stations() if on_main else [])
            ),
            "radio_cover_bytes": (
                radio_cover_bytes
                if radio_cover_bytes is not None
                else (self.spotify_importer_view.get_radio_cover_bytes() if on_main else None)
            ),
            "radio_cover_url": (
                radio_cover_url
                if radio_cover_url is not None
                else (self.spotify_importer_view.get_radio_cover_url() if on_main else None)
            ),
            "cached_metadata": self.spotify_importer_view.get_current_metadata(),
        }

    def _run_import_job(
        self,
        job_fn: Callable[
            [Callable[[ImportProgressUpdate], None], threading.Event],
            AlbumImportResult,
        ],
    ) -> Optional[AlbumImportResult]:
        """Run an exclusive import/staging/deployment job with UI locking and progress marshaling."""
        if self._import_in_flight:
            return None

        self._import_cancel_event.clear()
        self._import_in_flight = True
        self._run_on_ui_thread(
            lambda: self.spotify_importer_view.set_importing_state(True)
        )

        def _progress_cb(upd: ImportProgressUpdate) -> None:
            self._run_on_ui_thread(
                lambda u=upd: self.spotify_importer_view.update_progress(u)
            )

        try:
            return job_fn(_progress_cb, self._import_cancel_event)
        finally:
            self._import_in_flight = False
            self._run_on_ui_thread(
                lambda: self.spotify_importer_view.set_importing_state(False)
            )

    def search_radio_stations_now(
        self,
        query: Optional[str] = None,
    ) -> list[RadioStationPreset]:
        """Query radio-browser.info for web radio stations and populate search results."""
        on_main = threading.current_thread() is threading.main_thread()
        clean_query = (
            query.strip()
            if query is not None
            else (self.spotify_importer_view.get_radio_search_query() if on_main else "")
        )
        if not clean_query:
            self._run_on_ui_thread(
                lambda: self.spotify_importer_view.set_radio_test_status(
                    "Bitte einen Suchbegriff für die Sendersuche eingeben.",
                    tone="warning",
                )
            )
            return []

        self._run_on_ui_thread(lambda: self.spotify_importer_view.set_radio_searching(True))
        self._run_on_ui_thread(
            lambda: self.spotify_importer_view.set_radio_test_status(
                f"Suche Radiosender nach „{clean_query}“ …",
                tone="info",
            )
        )
        try:
            results = search_radio_browser(clean_query)
        except Exception as exc:
            err_msg = str(exc)
            self._run_on_ui_thread(
                lambda: self.spotify_importer_view.set_radio_test_status(err_msg, tone="danger")
            )
            self._set_footer_status(err_msg, "danger")
            return []
        finally:
            self._run_on_ui_thread(lambda: self.spotify_importer_view.set_radio_searching(False))

        def _apply() -> None:
            self.spotify_importer_view.display_radio_search_results(results)
            if results:
                self.spotify_importer_view.set_radio_test_status(
                    f"✓ {len(results)} Sender gefunden. Oben auswählen und übernehmen.",
                    tone="success",
                )
            else:
                self.spotify_importer_view.set_radio_test_status(
                    f"Keine Sender für „{clean_query}“ gefunden.",
                    tone="warning",
                )

        self._run_on_ui_thread(_apply)
        return results

    def test_radio_stream_now(
        self,
        stream_url: Optional[str] = None,
    ) -> StreamCheckResult:
        """Test a web radio stream URL before deployment and show feedback in UI."""
        on_main = threading.current_thread() is threading.main_thread()
        target_url = (
            stream_url.strip()
            if stream_url is not None
            else (self.spotify_importer_view.get_radio_stream_url() if on_main else "")
        )
        self._run_on_ui_thread(lambda: self.spotify_importer_view.set_radio_testing(True))
        self._run_on_ui_thread(
            lambda: self.spotify_importer_view.set_radio_test_status(
                "Prüfe Stream-Erreichbarkeit …",
                tone="info",
            )
        )
        try:
            result = test_radio_stream(target_url)
        finally:
            self._run_on_ui_thread(lambda: self.spotify_importer_view.set_radio_testing(False))

        def _apply() -> None:
            if result.reachable:
                details = [p for p in (result.icy_name, result.content_type) if p]
                if result.bitrate:
                    details.append(f"{result.bitrate} kbps")
                suffix = f" ({', '.join(details)})" if details else ""
                if (
                    result.resolved_from_playlist is True
                    and result.resolved_url
                    and result.resolved_url != target_url
                ):
                    self.spotify_importer_view.set_radio_stream_url(result.resolved_url)
                self.spotify_importer_view.set_radio_test_status(
                    f"✓ Stream erreichbar{suffix}",
                    tone="success",
                )
            else:
                self.spotify_importer_view.set_radio_test_status(
                    f"✖ {result.error_message or 'Stream nicht erreichbar.'}",
                    tone="danger",
                )

        self._run_on_ui_thread(_apply)
        return result

    def deploy_spotify_album_now(
        self,
        spotify_url: Optional[str] = None,
        tag_id: Optional[str] = None,
        title_override: Optional[str] = None,
        artist_override: Optional[str] = None,
        deploy_mode: Optional[str] = None,
        smb_share_root: Optional[str] = None,
        work_dir: Optional[str] = None,
        source_mode: Optional[str] = None,
        local_dir: Optional[str] = None,
        audiobook: Optional[bool] = None,
        excluded_track_numbers: Optional[set[int]] = None,
        radio_stream_url: Optional[str] = None,
        radio_stations: Optional[list[dict[str, Any]]] = None,
        radio_cover_bytes: Optional[bytes] = None,
        radio_cover_url: Optional[str] = None,
    ) -> Optional[AlbumImportResult]:
        """Run the Spotify, local-folder, or web radio packaging and deployment pipeline."""
        if self._import_in_flight:
            return None
        if threading.current_thread() is threading.main_thread():
            self._sync_transport_params_from_ui()

        params = self._resolve_importer_inputs(
            spotify_url=spotify_url,
            tag_id=tag_id,
            title_override=title_override,
            artist_override=artist_override,
            deploy_mode=deploy_mode,
            smb_share_root=smb_share_root,
            source_mode=source_mode,
            local_dir=local_dir,
            audiobook=audiobook,
            excluded_track_numbers=excluded_track_numbers,
            radio_stream_url=radio_stream_url,
            radio_stations=radio_stations,
            radio_cover_bytes=radio_cover_bytes,
            radio_cover_url=radio_cover_url,
        )
        self._run_on_ui_thread(self.spotify_importer_view.reset_track_statuses_for_import)

        def _execute(
            progress_cb: Callable[[ImportProgressUpdate], None],
            cancel_event: threading.Event,
        ) -> AlbumImportResult:
            if params["source_mode"] == "radio":
                return self.importer.run_radio_import_pipeline(
                    stream_url=params["radio_stream_url"],
                    stations=params["radio_stations"],
                    tag_id=params["tag_id"],
                    title_override=params["title_override"],
                    artist_override=params["artist_override"],
                    cover_bytes=params["radio_cover_bytes"],
                    cover_url=params["radio_cover_url"],
                    deploy_mode=params["deploy_mode"],
                    smb_share_root=params["smb_share_root"],
                    on_progress=progress_cb,
                    work_dir=work_dir,
                )
            if params["source_mode"] == "local":
                return self.importer.run_local_import_pipeline(
                    local_dir=params["local_dir"],
                    tag_id=params["tag_id"],
                    title_override=params["title_override"],
                    artist_override=params["artist_override"],
                    metadata=params["cached_metadata"],
                    deploy_mode=params["deploy_mode"],
                    smb_share_root=params["smb_share_root"],
                    on_progress=progress_cb,
                    work_dir=work_dir,
                    audiobook=params["audiobook"],
                    excluded_track_numbers=params["excluded_track_numbers"],
                )
            return self.importer.run_import_pipeline(
                spotify_url=params["spotify_url"],
                tag_id=params["tag_id"],
                title_override=params["title_override"],
                artist_override=params["artist_override"],
                metadata=params["cached_metadata"],
                deploy_mode=params["deploy_mode"],
                smb_share_root=params["smb_share_root"],
                on_progress=progress_cb,
                cancel_event=cancel_event,
                work_dir=work_dir,
                audiobook=params["audiobook"],
                excluded_track_numbers=params["excluded_track_numbers"],
            )

        result = self._run_import_job(_execute)
        if result is None:
            return None

        if result.success:
            if result.media_type == "radio":
                self._set_footer_status(
                    f"Radio-Kachel „{result.titel}“ ({result.station_count} Sender) auf JoniBox übertragen.",
                    "success",
                )
            else:
                self._set_footer_status(
                    f"Album „{result.titel}“ ({result.track_count} Titel) auf JoniBox übertragen.",
                    "success",
                )
            self.refresh_status_now()
            self.refresh_library_now()
            self.refresh_statistics_now()
        else:
            tone = "warning" if self._import_cancel_event.is_set() else "danger"
            self._set_footer_status(
                result.error_message or "Import fehlgeschlagen.",
                tone,
            )
        return result

    def prepare_album_locally_now(
        self,
        spotify_url: Optional[str] = None,
        tag_id: Optional[str] = None,
        title_override: Optional[str] = None,
        artist_override: Optional[str] = None,
        work_dir: Optional[str] = None,
        source_mode: Optional[str] = None,
        local_dir: Optional[str] = None,
        audiobook: Optional[bool] = None,
        excluded_track_numbers: Optional[set[int]] = None,
        radio_stream_url: Optional[str] = None,
        radio_stations: Optional[list[dict[str, Any]]] = None,
        radio_cover_bytes: Optional[bytes] = None,
        radio_cover_url: Optional[str] = None,
    ) -> Optional[AlbumImportResult]:
        """Download or stage an album or radio tile locally into prepared_albums."""
        if self._import_in_flight:
            return None

        params = self._resolve_importer_inputs(
            spotify_url=spotify_url,
            tag_id=tag_id,
            title_override=title_override,
            artist_override=artist_override,
            source_mode=source_mode,
            local_dir=local_dir,
            audiobook=audiobook,
            excluded_track_numbers=excluded_track_numbers,
            radio_stream_url=radio_stream_url,
            radio_stations=radio_stations,
            radio_cover_bytes=radio_cover_bytes,
            radio_cover_url=radio_cover_url,
        )
        self._run_on_ui_thread(self.spotify_importer_view.reset_track_statuses_for_import)

        def _execute(
            progress_cb: Callable[[ImportProgressUpdate], None],
            cancel_event: threading.Event,
        ) -> AlbumImportResult:
            if params["source_mode"] == "radio":
                return self.importer.prepare_radio_locally(
                    stream_url=params["radio_stream_url"],
                    stations=params["radio_stations"],
                    tag_id=params["tag_id"],
                    title_override=params["title_override"],
                    artist_override=params["artist_override"],
                    cover_bytes=params["radio_cover_bytes"],
                    cover_url=params["radio_cover_url"],
                    on_progress=progress_cb,
                    work_dir=work_dir,
                )
            if params["source_mode"] == "local":
                return self.importer.prepare_local_folder_locally(
                    local_dir=params["local_dir"],
                    tag_id=params["tag_id"],
                    title_override=params["title_override"],
                    artist_override=params["artist_override"],
                    metadata=params["cached_metadata"],
                    on_progress=progress_cb,
                    work_dir=work_dir,
                    audiobook=params["audiobook"],
                    excluded_track_numbers=params["excluded_track_numbers"],
                )
            return self.importer.prepare_album_locally(
                spotify_url=params["spotify_url"],
                tag_id=params["tag_id"],
                title_override=params["title_override"],
                artist_override=params["artist_override"],
                metadata=params["cached_metadata"],
                on_progress=progress_cb,
                cancel_event=cancel_event,
                work_dir=work_dir,
                audiobook=params["audiobook"],
                excluded_track_numbers=params["excluded_track_numbers"],
            )

        result = self._run_import_job(_execute)
        if result is None:
            return None

        if result.success:
            self.refresh_prepared_albums_now()
            if result.media_type == "radio":
                self._set_footer_status(
                    f"Radio-Kachel „{result.titel}“ ({result.station_count} Sender) lokal vorbereitet.",
                    "success",
                )
            else:
                self._set_footer_status(
                    f"Album „{result.titel}“ ({result.track_count} Titel) lokal vorbereitet.",
                    "success",
                )
        else:
            tone = "warning" if self._import_cancel_event.is_set() else "danger"
            self._set_footer_status(
                result.error_message or "Lokale Vorbereitung fehlgeschlagen.",
                tone,
            )
        return result

    def deploy_prepared_album_now(
        self,
        folder_name: str,
        tag_id: Optional[str] = None,
        deploy_mode: Optional[str] = None,
        smb_share_root: Optional[str] = None,
        remove_after_deploy: bool = False,
    ) -> Optional[AlbumImportResult]:
        """Deploy an already staged local album package to the connected JoniBox."""
        if self._import_in_flight:
            return None
        on_main = threading.current_thread() is threading.main_thread()
        if on_main:
            self._sync_transport_params_from_ui()

        resolved_tag = (
            tag_id.strip()
            if tag_id is not None
            else (self.spotify_importer_view.get_tag_id() if on_main else "")
        )
        resolved_mode = (
            deploy_mode
            if deploy_mode is not None
            else (self.spotify_importer_view.get_transfer_mode() if on_main else "auto")
        )
        resolved_smb = (
            smb_share_root
            if smb_share_root is not None
            else (self.spotify_importer_view.get_smb_share_path() if on_main else None)
        )

        result = self._run_import_job(
            lambda progress_cb, _cancel: self.importer.deploy_prepared_album(
                folder_name_or_path=folder_name,
                tag_id=resolved_tag or None,
                deploy_mode=resolved_mode,
                smb_share_root=resolved_smb,
                on_progress=progress_cb,
                remove_after_deploy=remove_after_deploy,
            )
        )
        if result is None:
            return None

        if result.success:
            self.refresh_prepared_albums_now()
            self._set_footer_status(
                f"Vorbereitetes Album „{result.titel}“ ({result.track_count} Titel) auf JoniBox übertragen.",
                "success",
            )
            self.refresh_status_now()
            self.refresh_library_now()
            self.refresh_statistics_now()
        else:
            self._set_footer_status(
                result.error_message or "Übertragung des vorbereiteten Albums fehlgeschlagen.",
                "danger",
            )
        return result

    def load_prepared_album_into_preview_now(
        self, folder_path: str
    ) -> Optional[SpotifyAlbumMetadata]:
        """Load a staged album or radio folder into the preview and tag assignment inputs."""
        import json
        import os

        manifest_path = os.path.join(folder_path, "album.json")
        is_radio = False
        if os.path.isfile(manifest_path):
            try:
                with open(manifest_path, "r", encoding="utf-8") as handle:
                    manifest = json.load(handle)
                if isinstance(manifest, dict):
                    raw_type = str(manifest.get("type") or manifest.get("media_type") or "").strip().lower()
                    is_radio = raw_type == "radio"
            except (OSError, json.JSONDecodeError):
                is_radio = False

        if is_radio:
            radio_meta = self.importer.fetch_prepared_radio_metadata(folder_path)

            def _apply_radio_preview() -> None:
                self.spotify_importer_view.set_source_mode("radio")
                self.spotify_importer_view.title_entry.delete(0, "end")
                self.spotify_importer_view.title_entry.insert(0, radio_meta["titel"])
                self.spotify_importer_view.artist_entry.delete(0, "end")
                self.spotify_importer_view.artist_entry.insert(0, radio_meta["interpret"])
                self.spotify_importer_view.set_tag_id(radio_meta["tag_id"])
                self.spotify_importer_view.set_radio_stream_url(radio_meta["stream_url"])
                stations = radio_meta.get("stations") or []
                self.spotify_importer_view.set_radio_stations(
                    stations if len(stations) > 1 else []
                )
                self.spotify_importer_view.set_radio_cover_url(None)
                self.spotify_importer_view.set_radio_cover_bytes(radio_meta.get("cover_bytes"))
                self.spotify_importer_view.set_status_message(
                    f"✓ Vorbereitetes Webradio „{radio_meta['titel']}“ geladen.",
                    tone="success",
                )

            self._run_on_ui_thread(_apply_radio_preview)
            self._set_footer_status(
                f"Vorbereitetes Webradio geladen: {radio_meta['titel']}.",
                "success",
            )
            return None

        self._run_on_ui_thread(
            lambda: self.spotify_importer_view.set_loading_metadata(True)
        )
        self._run_on_ui_thread(
            lambda: self.spotify_importer_view.set_status_message(
                "Lade vorbereitetes Album in die Vorschau …",
                tone="info",
            )
        )
        try:
            metadata = self.importer.fetch_local_metadata(
                folder_path, include_cover_bytes=True
            )
        except (SpotifyImportError, Exception) as exc:
            err_msg = str(exc)
            self._run_on_ui_thread(
                lambda: self.spotify_importer_view.set_status_message(
                    err_msg, tone="danger"
                )
            )
            self._set_footer_status(
                f"Vorbereitetes Album konnte nicht geladen werden: {err_msg}",
                "danger",
            )
            return None
        finally:
            self._run_on_ui_thread(
                lambda: self.spotify_importer_view.set_loading_metadata(False)
            )

        def _apply_preview() -> None:
            self.spotify_importer_view.set_source_mode("local")
            self.spotify_importer_view.set_local_directory(folder_path)
            self.spotify_importer_view.set_tag_id(metadata.tag_id)
            self.spotify_importer_view.set_audiobook(metadata.audiobook)
            self.spotify_importer_view.display_metadata(metadata)
            self.spotify_importer_view.set_status_message(
                f"✓ Vorbereitetes Album „{metadata.title or metadata.spotify_id}“ geladen.",
                tone="success",
            )

        self._run_on_ui_thread(_apply_preview)
        self._set_footer_status(
            f"Vorbereitetes Album geladen: {metadata.title or metadata.spotify_id}.",
            "success",
        )
        return metadata

    def delete_prepared_album_now(self, folder_name: str) -> bool:
        """Delete a locally prepared album from staging and refresh the list."""
        clean_name = str(folder_name or "").strip()
        if not clean_name:
            return False
        deleted = self.importer.delete_prepared_album(clean_name)
        if deleted:
            self.refresh_prepared_albums_now()
            self._set_footer_status(
                f"Vorbereitetes Album „{clean_name}“ lokal gelöscht.",
                "success",
            )
        else:
            self._set_footer_status(
                f"Vorbereitetes Album „{clean_name}“ konnte nicht gelöscht werden.",
                "danger",
            )
        return deleted

    def cancel_spotify_import_now(self) -> None:
        """Signal cancellation to an active spotdl download."""
        if not self._import_in_flight:
            return
        self._import_cancel_event.set()
        self.spotify_importer_view.set_status_message(
            "Breche laufenden Download ab …",
            tone="warning",
        )
        self._set_footer_status("Spotify-Import wird abgebrochen …", "warning")

    def trigger_restart_player_now(self) -> bool:
        """Trigger POST /api/system/restart-player."""
        success = self.transport.restart_player()
        if success:
            self._set_footer_status(
                "Player-Dienst wird auf der JoniBox neu gestartet …",
                "warning",
            )
        else:
            err = self.transport.last_error or "Neustart fehlgeschlagen."
            self._set_footer_status(f"Player-Neustart fehlgeschlagen: {err}", "danger")
        return success

    def trigger_reboot_now(self) -> bool:
        """Trigger POST /api/system/reboot."""
        success = self.transport.reboot_device()
        if success:
            self._set_footer_status(
                "JoniBox startet neu. Verbindung wird kurzzeitig unterbrochen …",
                "warning",
            )
        else:
            err = self.transport.last_error or "Reboot fehlgeschlagen."
            self._set_footer_status(f"Reboot fehlgeschlagen: {err}", "danger")
        return success

    def send_announcement_now(
        self,
        text: str,
        icon: str = "📢",
        preset_id: Optional[str] = None,
        resume_playback: bool = True,
    ) -> bool:
        """Send a preset or custom TTS announcement to the connected JoniBox."""
        clean_text = str(text or "").strip()
        if not clean_text and not preset_id:
            self._run_on_ui_thread(
                lambda: self.status_dashboard.set_announcement_feedback(
                    "Bitte zuerst einen Text eingeben.",
                    is_error=True,
                )
            )
            return False

        try:
            self.transport.send_tts_announcement(
                text=clean_text,
                icon=icon,
                preset_id=preset_id,
                resume_playback=resume_playback,
            )
        except (TransportError, NotImplementedError) as exc:
            err_msg = str(exc) or "Durchsage fehlgeschlagen."
            self._run_on_ui_thread(
                lambda: self.status_dashboard.set_announcement_feedback(err_msg, is_error=True)
            )
            self._set_footer_status(f"Durchsage fehlgeschlagen: {err_msg}", "danger")
            return False

        self._run_on_ui_thread(
            lambda: self.status_dashboard.set_announcement_feedback(
                "✓ Durchsage an JoniBox gesendet!",
                is_error=False,
            )
        )
        self._set_footer_status("Durchsage an JoniBox gesendet.", "success")
        self.refresh_status_now()
        return True

    def dismiss_announcement_now(self) -> bool:
        """Dismiss any active announcement on the connected JoniBox."""
        try:
            ok = self.transport.dismiss_announcement()
        except (TransportError, NotImplementedError) as exc:
            err_msg = str(exc) or "Beenden fehlgeschlagen."
            self._run_on_ui_thread(
                lambda: self.status_dashboard.set_announcement_feedback(err_msg, is_error=True)
            )
            return False

        if ok:
            self._run_on_ui_thread(
                lambda: self.status_dashboard.set_announcement_feedback(
                    "✓ Durchsage beendet.",
                    is_error=False,
                )
            )
            self._set_footer_status("Durchsage beendet.", "success")
            self.refresh_status_now()
        else:
            err_msg = self.transport.last_error or "Beenden fehlgeschlagen."
            self._run_on_ui_thread(
                lambda: self.status_dashboard.set_announcement_feedback(err_msg, is_error=True)
            )
        return ok

    def build_smartphone_announce_url(self) -> str:
        """Return the smartphone-ready root PWA URL using known LAN IP when available."""
        host_override = None
        if self.last_status is not None and self.last_status.wifi.ip_address:
            ip = self.last_status.wifi.ip_address.strip()
            if ip and ip not in ("127.0.0.1", "0.0.0.0"):
                host_override = ip
        if isinstance(self.transport, LocalNetworkTransport):
            return self.transport.get_announce_webapp_url(
                include_token=True,
                host_override=host_override,
            )
        return f"http://{host_override or 'jonibox.local'}:8080/"

    def open_smartphone_announce_dialog(self) -> SmartphoneAnnounceDialog:
        """Open the QR-code and URL pairing dialog for the smartphone Parent PWA."""
        url = self.build_smartphone_announce_url()
        https_url = None
        setup_url = None
        if isinstance(self.transport, LocalNetworkTransport):
            https_url = self.transport.get_webapp_url(
                include_token=True,
                host_override="jonibox.local",
                use_https=True,
            )
            setup_url = self.transport.get_setup_url(
                host_override=(
                    self.last_status.wifi.ip_address.strip()
                    if self.last_status and self.last_status.wifi.ip_address not in ("", "127.0.0.1", "0.0.0.0")
                    else None
                )
            )
        dialog = SmartphoneAnnounceDialog(
            self,
            url=url,
            https_url=https_url,
            setup_url=setup_url,
        )
        return dialog

    def refresh_alarms_now(self) -> list[dict[str, Any]]:
        """Fetch configured alarms and local MP3 sounds from the JoniBox."""
        try:
            alarms_res = self.transport.get_alarms()
            sounds = self.transport.get_alarm_sounds()
        except (TransportError, NotImplementedError) as exc:
            self._run_on_ui_thread(
                lambda: self.alarms_view.set_feedback(f"Fehler: {exc}", is_error=True)
            )
            return []

        alarms = [a for a in alarms_res.get("alarms", []) if isinstance(a, dict)]

        def _apply() -> None:
            self.alarms_view.update_sounds(sounds)
            self.alarms_view.update_alarms(alarms)

        self._run_on_ui_thread(_apply)
        return alarms

    def save_alarm_now(self, alarm_id: Optional[str], payload: dict[str, Any]) -> bool:
        """Create or update an alarm on the JoniBox and refresh lists."""
        try:
            if alarm_id:
                self.transport.update_alarm(alarm_id, payload)
            else:
                self.transport.create_alarm(payload)
        except (TransportError, NotImplementedError) as exc:
            msg = str(exc)
            self._run_on_ui_thread(lambda: self.alarms_view.set_feedback(f"✗ {msg}", is_error=True))
            return False

        self._run_on_ui_thread(
            lambda: self.alarms_view.set_feedback("✓ Wecker gespeichert!", is_error=False)
        )
        self.refresh_alarms_now()
        self.refresh_status_now()
        return True

    def _on_refresh_alarms_clicked(self) -> None:
        self._sync_transport_params_from_ui()
        self._run_async(self.refresh_alarms_now)

    def _on_save_alarm_clicked(self, alarm_id: Optional[str], payload: dict[str, Any]) -> None:
        self._sync_transport_params_from_ui()
        self._run_async(lambda: self.save_alarm_now(alarm_id, payload))

    def _on_delete_alarm_clicked(self, alarm_id: str) -> None:
        self._sync_transport_params_from_ui()

        def _work() -> None:
            if self.transport.delete_alarm(alarm_id):
                self._run_on_ui_thread(
                    lambda: self.alarms_view.set_feedback("✓ Wecker gelöscht.", is_error=False)
                )
                self.refresh_alarms_now()
                self.refresh_status_now()

        self._run_async(_work)

    def _on_toggle_alarm_clicked(self, alarm_id: str, enabled: bool) -> None:
        self._sync_transport_params_from_ui()

        def _work() -> None:
            try:
                self.transport.toggle_alarm(alarm_id, enabled=enabled)
                self.refresh_alarms_now()
                self.refresh_status_now()
            except (TransportError, NotImplementedError) as exc:
                msg = str(exc)
                self._run_on_ui_thread(lambda: self.alarms_view.set_feedback(f"✗ {msg}", is_error=True))

        self._run_async(_work)

    def _on_test_alarm_clicked(self, alarm_id: str) -> None:
        self._sync_transport_params_from_ui()

        def _work() -> None:
            try:
                self.transport.test_alarm(alarm_id)
                self._run_on_ui_thread(
                    lambda: self.alarms_view.set_feedback("▶ Testwecker gestartet!", is_error=False)
                )
                self.refresh_status_now()
            except (TransportError, NotImplementedError) as exc:
                msg = str(exc)
                self._run_on_ui_thread(lambda: self.alarms_view.set_feedback(f"✗ {msg}", is_error=True))

        self._run_async(_work)

    def _on_snooze_alarm_clicked(self) -> None:
        self._sync_transport_params_from_ui()
        self._run_async(lambda: (self.transport.snooze_alarm(), self.refresh_status_now()))

    def _on_dismiss_alarm_clicked(self) -> None:
        self._sync_transport_params_from_ui()
        self._run_async(lambda: (self.transport.dismiss_alarm(), self.refresh_status_now()))

    def _on_send_announcement_clicked(
        self,
        text: str,
        icon: str,
        preset_id: Optional[str],
    ) -> None:
        self._sync_transport_params_from_ui()
        self.status_dashboard.set_announcement_feedback("Sende Durchsage …", is_error=False)
        self._set_footer_status("Sende Durchsage an JoniBox …", "muted")
        self._run_async(
            lambda: self.send_announcement_now(
                text=text,
                icon=icon,
                preset_id=preset_id,
            )
        )

    def _on_dismiss_announcement_clicked(self) -> None:
        self._sync_transport_params_from_ui()
        self._set_footer_status("Beende aktive Durchsage …", "muted")
        self._run_async(self.dismiss_announcement_now)

    def _on_open_smartphone_app_clicked(self) -> None:
        self._sync_transport_params_from_ui()
        self.open_smartphone_announce_dialog()

    def _startup_connect_async(self) -> None:
        self._run_async(self.run_auto_discovery_now)

    def _on_connect_clicked(self) -> None:
        self._sync_transport_params_from_ui()
        self._set_footer_status("Verbinde mit JoniBox …", "muted")
        self._run_async(self.connect_manual_now)

    def _on_discover_clicked(self) -> None:
        self._sync_transport_params_from_ui()
        self._set_footer_status("Suche JoniBox per mDNS im lokalen Netzwerk …", "muted")
        self._run_async(self.run_auto_discovery_now)

    def _on_reload_settings_clicked(self) -> None:
        self._set_footer_status("Lade Einstellungen von der JoniBox …", "muted")
        self._run_async(self.reload_settings_now)

    def _on_save_settings_clicked(self) -> None:
        self._set_footer_status("Speichere Einstellungen …", "muted")
        self._run_async(self.save_settings_now)

    def _on_normalize_library_clicked(self) -> None:
        smb_root = self.spotify_importer_view.get_smb_share_path().strip()
        if not smb_root or not os.path.isdir(smb_root):
            chosen = filedialog.askdirectory(
                title="Musik-Ordner (SMB-Freigabe) für ReplayGain wählen",
                initialdir=smb_root if smb_root and os.path.isdir(smb_root) else os.path.expanduser("~"),
                parent=self,
            )
            if not chosen:
                return
            smb_root = chosen
        self.settings_view.set_normalization_busy(True)
        self.settings_view.set_normalization_status_message(
            "Starte ReplayGain-Scan der Bibliothek …",
            is_error=False,
        )
        self._set_footer_status("Normalisiere Musikbibliothek (ReplayGain) …", "muted")
        self._run_async(lambda: self.normalize_library_now(smb_root))

    def _on_save_backup_snapshot_clicked(self, backup_dir: str, keep_last: int) -> None:
        self._sync_transport_params_from_ui()
        self._set_footer_status("Erstelle Backup-Snapshot …", "muted")
        self._run_async(lambda: self.save_backup_snapshot_now(backup_dir, keep_last))

    def _on_restore_backup_snapshot_clicked(self) -> None:
        zip_path = filedialog.askopenfilename(
            title="JoniBox Snapshot (.zip) wählen",
            filetypes=[("JoniBox Snapshot", "*.zip"), ("Alle Dateien", "*.*")],
            parent=self,
        )
        if not zip_path:
            return
        self._sync_transport_params_from_ui()
        self._set_footer_status("Prüfe Snapshot-Vorschau …", "muted")
        self._run_async(lambda: self.preview_and_restore_snapshot_now(zip_path))

    def _on_rescan_clicked(self) -> None:
        self._set_footer_status("Lese Musikbibliothek neu ein …", "muted")
        self._run_async(self.trigger_rescan_now)

    def _on_refresh_statistics_clicked(self) -> None:
        self._sync_transport_params_from_ui()
        self._set_footer_status("Lade Hörstatistiken von der JoniBox …", "muted")
        self._run_async(self.refresh_statistics_now)

    def _on_reset_album_statistics_clicked(self, album_id: str) -> None:
        if self.confirm_actions:
            confirmed = messagebox.askyesno(
                "Album-Statistik zurücksetzen",
                f"Möchtest du alle Hörstatistiken für „{album_id}“ dauerhaft auf 0 zurücksetzen?",
                parent=self,
            )
            if not confirmed:
                return
        self._sync_transport_params_from_ui()
        self._run_async(lambda: self.reset_album_statistics_now(album_id))

    def _on_load_metadata_clicked(self) -> None:
        source_mode = self.spotify_importer_view.get_source_mode()
        url = self.spotify_importer_view.get_spotify_url()
        local_dir = self.spotify_importer_view.get_local_directory()
        self._set_footer_status(
            "Lese lokale Metadaten ein …" if source_mode == "local" else "Lade Spotify-Metadaten …",
            "muted",
        )
        self._run_async(
            lambda: self.load_spotify_metadata_now(
                url=url,
                source_mode=source_mode,
                local_dir=local_dir,
            )
        )

    def _on_adopt_tag_clicked(self) -> None:
        self._sync_transport_params_from_ui()
        self._set_footer_status("Frage zuletzt erkannte Kachel von JoniBox ab …", "muted")
        self._run_async(self.adopt_last_unknown_tag_now)

    def _on_search_radio_clicked(self) -> None:
        query = self.spotify_importer_view.get_radio_search_query()
        self._set_footer_status(f"Suche Webradio-Sender nach „{query}“ …", "muted")
        self._run_async(lambda: self.search_radio_stations_now(query=query))

    def _on_test_radio_stream_clicked(self) -> None:
        stream_url = self.spotify_importer_view.get_radio_stream_url()
        self._set_footer_status("Prüfe Webradio-Stream …", "muted")
        self._run_async(lambda: self.test_radio_stream_now(stream_url=stream_url))

    def _collect_importer_ui_params(self) -> dict[str, Any]:
        """Collect current source, metadata override, tag, and transfer fields from UI."""
        title_override, artist_override = self.spotify_importer_view.get_album_overrides()
        return {
            "source_mode": self.spotify_importer_view.get_source_mode(),
            "spotify_url": self.spotify_importer_view.get_spotify_url(),
            "local_dir": self.spotify_importer_view.get_local_directory(),
            "tag_id": self.spotify_importer_view.get_tag_id(),
            "title_override": title_override,
            "artist_override": artist_override,
            "deploy_mode": self.spotify_importer_view.get_transfer_mode(),
            "smb_share_root": self.spotify_importer_view.get_smb_share_path(),
            "audiobook": self.spotify_importer_view.is_audiobook(),
            "excluded_track_numbers": self.spotify_importer_view.get_excluded_track_numbers(),
            "radio_stream_url": self.spotify_importer_view.get_radio_stream_url(),
            "radio_stations": self.spotify_importer_view.get_radio_stations(),
            "radio_cover_bytes": self.spotify_importer_view.get_radio_cover_bytes(),
            "radio_cover_url": self.spotify_importer_view.get_radio_cover_url(),
        }

    def _on_deploy_album_clicked(self) -> None:
        if self._import_in_flight:
            return
        self._sync_transport_params_from_ui()
        params = self._collect_importer_ui_params()
        if params["source_mode"] == "radio":
            footer_msg = "Erstelle Radio-Kachel und übertrage auf JoniBox …"
        elif params["source_mode"] == "local":
            footer_msg = "Bereite lokales Album vor und übertrage …"
        else:
            footer_msg = "Starte Spotify-Download und Übertragung …"
        self._set_footer_status(footer_msg, "muted")
        self._run_async(lambda: self.deploy_spotify_album_now(**params))

    def _on_prepare_album_clicked(self) -> None:
        if self._import_in_flight:
            return
        params = self._collect_importer_ui_params()
        if params["source_mode"] == "radio":
            footer_msg = "Bereite Radio-Kachel auf diesem PC vor …"
        elif params["source_mode"] == "local":
            footer_msg = "Bereite lokales Album auf diesem PC vor …"
        else:
            footer_msg = "Lade Album herunter und bereite es lokal vor …"
        self._set_footer_status(footer_msg, "muted")
        self._run_async(
            lambda: self.prepare_album_locally_now(
                spotify_url=params["spotify_url"],
                tag_id=params["tag_id"],
                title_override=params["title_override"],
                artist_override=params["artist_override"],
                source_mode=params["source_mode"],
                local_dir=params["local_dir"],
                audiobook=params["audiobook"],
                excluded_track_numbers=params["excluded_track_numbers"],
                radio_stream_url=params["radio_stream_url"],
                radio_stations=params["radio_stations"],
                radio_cover_bytes=params["radio_cover_bytes"],
                radio_cover_url=params["radio_cover_url"],
            )
        )

    def _on_cancel_import_clicked(self) -> None:
        self.cancel_spotify_import_now()

    def _on_refresh_prepared_clicked(self) -> None:
        self._set_footer_status("Aktualisiere lokal vorbereitete Alben …", "muted")
        self._run_async(self.refresh_prepared_albums_now)

    def _on_deploy_prepared_album_clicked(self, folder_name: str) -> None:
        if self._import_in_flight:
            return
        self._sync_transport_params_from_ui()
        tag_id = self.spotify_importer_view.get_tag_id()
        deploy_mode = self.spotify_importer_view.get_transfer_mode()
        smb_path = self.spotify_importer_view.get_smb_share_path()
        self._set_footer_status(
            f"Übertrage vorbereitetes Album „{folder_name}“ auf JoniBox …",
            "muted",
        )
        self._run_async(
            lambda: self.deploy_prepared_album_now(
                folder_name=folder_name,
                tag_id=tag_id,
                deploy_mode=deploy_mode,
                smb_share_root=smb_path,
            )
        )

    def _on_load_prepared_album_clicked(self, folder_path: str) -> None:
        self._set_footer_status("Lade vorbereitetes Album in die Vorschau …", "muted")
        self._run_async(lambda: self.load_prepared_album_into_preview_now(folder_path))

    def _on_delete_prepared_album_clicked(self, folder_name: str) -> None:
        if self.confirm_actions:
            confirmed = messagebox.askyesno(
                "Vorbereitetes Album löschen",
                f"Möchtest du das lokal vorbereitete Album „{folder_name}“ wirklich löschen?",
                parent=self,
            )
            if not confirmed:
                return
        self._run_async(lambda: self.delete_prepared_album_now(folder_name))

    def _on_refresh_library_clicked(self) -> None:
        self._sync_transport_params_from_ui()
        self._set_footer_status("Lade Album-Bibliothek von der JoniBox …", "muted")
        self._run_async(self.refresh_library_now)

    def _on_edit_album_clicked(self, album: dict[str, Any]) -> None:
        self.open_library_editor_dialog(album)

    def _on_delete_album_clicked(self, album_id: str) -> None:
        if self.confirm_actions:
            confirmed = messagebox.askyesno(
                "Album löschen",
                f"Möchtest du das Album „{album_id}“ wirklich dauerhaft von der JoniBox löschen?",
                parent=self,
            )
            if not confirmed:
                return
        self._sync_transport_params_from_ui()
        self._run_async(lambda: self.delete_library_album_now(album_id))

    def _on_restart_player_clicked(self) -> None:
        if self.confirm_actions:
            confirmed = messagebox.askyesno(
                "Player-Dienst neu starten",
                "Möchtest du den JoniBox-Player-Dienst jetzt neu starten?",
                parent=self,
            )
            if not confirmed:
                return
        self._run_async(self.trigger_restart_player_now)

    def _on_reboot_clicked(self) -> None:
        if self.confirm_actions:
            confirmed = messagebox.askyesno(
                "JoniBox neu starten",
                "Möchtest du die JoniBox jetzt wirklich komplett neu starten? "
                "Eine laufende Wiedergabe wird unterbrochen.",
                parent=self,
            )
            if not confirmed:
                return
        self._run_async(self.trigger_reboot_now)

    def _schedule_next_poll(self) -> None:
        if self._closing:
            return
        self._poll_after_id = self.after(self.poll_interval_ms, self._on_poll_tick)

    def _on_poll_tick(self) -> None:
        if self._closing:
            return
        if self._is_connected and not self._poll_in_flight:
            self._poll_in_flight = True

            def _poll_worker() -> None:
                try:
                    status = self.refresh_status_now()
                    if status is not None and not self._settings_loaded_once:
                        self.reload_settings_now()
                    if status is not None and self._active_view == "dashboard":
                        self.refresh_statistics_now()
                finally:
                    self._poll_in_flight = False

            self._run_async(_poll_worker)
        self._schedule_next_poll()

    def _on_close(self) -> None:
        self.destroy()

    def destroy(self) -> None:
        """Cancel scheduled background polling callbacks and close transport resources."""
        self._closing = True
        self._import_cancel_event.set()
        for after_id in (self._poll_after_id, self._startup_after_id):
            if after_id is not None:
                try:
                    self.after_cancel(after_id)
                except Exception:
                    pass
        self._poll_after_id = None
        self._startup_after_id = None
        try:
            self.importer.close()
        except Exception:
            pass
        try:
            self.transport.close()
        except Exception:
            pass
        try:
            self.update_idletasks()
        except Exception:
            pass
        super().destroy()
        gc.collect()
