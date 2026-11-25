"""FastAPI route modules for JoniBox REST API."""

from jonibox.api.routes.alarms import create_alarms_router
from jonibox.api.routes.announce import create_announce_api_router
from jonibox.api.routes.backup import create_backup_router
from jonibox.api.routes.library import create_library_router
from jonibox.api.routes.settings import create_settings_router
from jonibox.api.routes.status import create_status_router
from jonibox.api.routes.system import create_system_router
from jonibox.api.routes.webapp import create_webapp_router

__all__ = [
    "create_alarms_router",
    "create_announce_api_router",
    "create_backup_router",
    "create_library_router",
    "create_settings_router",
    "create_status_router",
    "create_system_router",
    "create_webapp_router",
]
