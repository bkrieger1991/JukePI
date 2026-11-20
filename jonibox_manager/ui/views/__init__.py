"""Main view panels for JoniBox Manager."""

from jonibox_manager.ui.views.settings_view import SettingsView
from jonibox_manager.ui.views.spotify_importer_view import SpotifyImporterView
from jonibox_manager.ui.views.statistics_view import StatisticsDashboardView
from jonibox_manager.ui.views.status_dashboard import StatusDashboardView

__all__ = [
    "SettingsView",
    "SpotifyImporterView",
    "StatisticsDashboardView",
    "StatusDashboardView",
]
