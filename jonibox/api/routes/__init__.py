"""FastAPI route modules for JoniBox REST API."""

from jonibox.api.routes.library import create_library_router
from jonibox.api.routes.settings import create_settings_router
from jonibox.api.routes.status import create_status_router
from jonibox.api.routes.system import create_system_router

__all__ = [
    "create_library_router",
    "create_settings_router",
    "create_status_router",
    "create_system_router",
]
