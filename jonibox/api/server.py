"""FastAPI application factory and background Uvicorn server manager."""

import logging
import secrets
import threading
import time
from typing import Callable, Optional

from fastapi import Depends, FastAPI, Header, HTTPException, Query
import uvicorn

from jonibox.alarm_manager import AlarmManager
from jonibox.announcement_manager import AnnouncementManager
from jonibox.api.routes import (
    create_alarms_router,
    create_announce_api_router,
    create_backup_router,
    create_library_router,
    create_settings_router,
    create_status_router,
    create_system_router,
    create_webapp_router,
)
from jonibox.backup_manager import BackupManager
from jonibox.config_manager import ConfigManager
from jonibox.library_scanner import LibraryScanner
from jonibox.state_machine import StateMachine

logger = logging.getLogger(__name__)


class _ThreadSafeUvicornServer(uvicorn.Server):
    """Uvicorn server subclass that skips signal handler setup in worker threads."""

    def install_signal_handlers(self) -> None:
        return


def _build_token_verifier(config_manager: ConfigManager) -> Callable[..., None]:
    """Build a FastAPI dependency enforcing optional Bearer/X-API-Token auth."""

    def verify_api_token(
        authorization: Optional[str] = Header(default=None),
        x_api_token: Optional[str] = Header(default=None),
        token: Optional[str] = Query(default=None),
    ) -> None:
        expected_token = config_manager.get_config().network.api_token.strip()
        if not expected_token:
            return

        supplied = ""
        if x_api_token is not None:
            supplied = x_api_token.strip()
        elif authorization is not None:
            parts = authorization.strip().split(None, 1)
            if len(parts) == 2 and parts[0].lower() == "bearer":
                supplied = parts[1].strip()
        elif token is not None:
            supplied = token.strip()

        if not supplied or not secrets.compare_digest(supplied, expected_token):
            raise HTTPException(
                status_code=401,
                detail="Invalid or missing API token.",
                headers={"WWW-Authenticate": "Bearer"},
            )

    return verify_api_token


def create_app(
    config_manager: ConfigManager,
    state_machine: StateMachine,
    library_scanner: LibraryScanner,
    on_restart_player: Optional[Callable[[], None]] = None,
    system_command_runner: Optional[Callable[[list[str]], bool]] = None,
    announcement_manager: Optional[AnnouncementManager] = None,
    alarm_manager: Optional[AlarmManager] = None,
    ca_cert_path: Optional[str] = None,
) -> FastAPI:
    """Create and configure the FastAPI REST application with all JoniBox routers."""
    app = FastAPI(title="JoniBox API", version="1.0.0")
    verify_token = _build_token_verifier(config_manager)
    auth_deps = [Depends(verify_token)]
    ann_manager = announcement_manager or getattr(state_machine, "announcement_manager", None) or AnnouncementManager()
    resolved_alarm_manager = alarm_manager or getattr(state_machine, "alarm_manager", None) or AlarmManager()

    app.include_router(
        create_webapp_router(config_manager, ca_cert_path=ca_cert_path),
    )
    app.include_router(
        create_status_router(state_machine, config_manager, library_scanner),
        dependencies=auth_deps,
    )
    app.include_router(
        create_settings_router(config_manager, state_machine),
        dependencies=auth_deps,
    )
    app.include_router(
        create_library_router(library_scanner, state_machine),
        dependencies=auth_deps,
    )
    app.include_router(
        create_system_router(
            state_machine,
            on_restart_player=on_restart_player,
            command_runner=system_command_runner,
        ),
        dependencies=auth_deps,
    )
    app.include_router(
        create_announce_api_router(config_manager, state_machine, ann_manager),
        dependencies=auth_deps,
    )
    app.include_router(
        create_alarms_router(resolved_alarm_manager, state_machine),
        dependencies=auth_deps,
    )
    backup_manager = BackupManager(
        config_manager=config_manager,
        alarm_manager=resolved_alarm_manager,
        library_scanner=library_scanner,
        state_machine=state_machine,
    )
    app.include_router(
        create_backup_router(backup_manager),
        dependencies=auth_deps,
    )
    return app


class APIServer:
    """Runs the FastAPI REST server asynchronously in a daemon background thread."""

    def __init__(
        self,
        config_manager: ConfigManager,
        state_machine: StateMachine,
        library_scanner: LibraryScanner,
        host: str = "0.0.0.0",
        port: Optional[int] = None,
        on_restart_player: Optional[Callable[[], None]] = None,
        system_command_runner: Optional[Callable[[list[str]], bool]] = None,
        announcement_manager: Optional[AnnouncementManager] = None,
        alarm_manager: Optional[AlarmManager] = None,
        ca_cert_path: Optional[str] = None,
    ) -> None:
        self.config_manager: ConfigManager = config_manager
        self.host: str = host
        self.port: int = (
            int(port)
            if port is not None
            else config_manager.get_config().network.api_port
        )
        self.app: FastAPI = create_app(
            config_manager=config_manager,
            state_machine=state_machine,
            library_scanner=library_scanner,
            on_restart_player=on_restart_player,
            system_command_runner=system_command_runner,
            announcement_manager=announcement_manager,
            alarm_manager=alarm_manager,
            ca_cert_path=ca_cert_path,
        )
        self._uvicorn_server: Optional[_ThreadSafeUvicornServer] = None
        self._thread: Optional[threading.Thread] = None

    @property
    def is_running(self) -> bool:
        """Return True while the API server thread is alive."""
        return self._thread is not None and self._thread.is_alive()

    @property
    def bound_port(self) -> int:
        """Return the active listening TCP port (useful when started with port=0)."""
        server = self._uvicorn_server
        if server is not None and getattr(server, "servers", None):
            for srv in server.servers:
                if srv.sockets:
                    return int(srv.sockets[0].getsockname()[1])
        return self.port

    def start(self, startup_timeout: float = 2.0) -> bool:
        """Start the background Uvicorn server thread and wait until ready."""
        if self.is_running:
            return True

        uv_config = uvicorn.Config(
            self.app,
            host=self.host,
            port=self.port,
            log_level="warning",
            access_log=False,
        )
        server = _ThreadSafeUvicornServer(uv_config)
        self._uvicorn_server = server

        def _run_server() -> None:
            try:
                server.run()
            except SystemExit as exc:
                if exc.code not in (0, None):
                    logger.error("JoniBox REST API server exited with code %s.", exc.code)
            except Exception as exc:
                logger.exception("Unexpected error in JoniBox REST API server: %s", exc)

        thread = threading.Thread(
            target=_run_server,
            name="JoniBoxAPIServer",
            daemon=True,
        )
        self._thread = thread
        thread.start()

        deadline = time.monotonic() + max(0.1, float(startup_timeout))
        while time.monotonic() < deadline:
            if server.started:
                logger.info(
                    "JoniBox REST API server listening on http://%s:%d",
                    self.host,
                    self.bound_port,
                )
                return True
            if not thread.is_alive():
                logger.error("JoniBox REST API server thread exited during startup.")
                return False
            time.sleep(0.02)

        logger.info("JoniBox REST API server thread started on %s:%d", self.host, self.port)
        return thread.is_alive()

    def stop(self, timeout: float = 3.0) -> None:
        """Signal the Uvicorn server to exit and join its background thread."""
        server = self._uvicorn_server
        thread = self._thread
        if server is not None:
            server.should_exit = True
        if thread is not None and thread.is_alive():
            thread.join(timeout=timeout)
        self._thread = None
        self._uvicorn_server = None
        logger.info("JoniBox REST API server stopped.")
