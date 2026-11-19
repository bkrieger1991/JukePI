"""mDNS and Zeroconf auto-discovery for JoniBox devices on the local network."""

from dataclasses import dataclass, field
import logging
import socket
import threading
import time
from typing import Optional, Sequence

from zeroconf import IPVersion, ServiceBrowser, ServiceListener, Zeroconf

from jonibox_manager.models import ConnectionHealth
from jonibox_manager.transport import LocalNetworkTransport, normalize_host_port

logger = logging.getLogger(__name__)

DEFAULT_DISCOVERY_HOSTS: tuple[str, ...] = (
    "musikbox.local",
    "jonibox.local",
    "musikbox",
    "jonibox",
)
SERVICE_TYPES: tuple[str, ...] = ("_jonibox._tcp.local.", "_http._tcp.local.")
_MATCH_TOKENS: tuple[str, ...] = ("musikbox", "jonibox")


@dataclass
class DiscoveryResult:
    """Outcome of a local network scan for JoniBox REST API instances."""

    health: ConnectionHealth
    tried_candidates: list[tuple[str, int]] = field(default_factory=list)


class _JoniBoxServiceListener(ServiceListener):
    """Collects Zeroconf services matching JoniBox or MusikBox identifiers."""

    def __init__(self) -> None:
        self._lock = threading.Lock()
        self.candidates: list[tuple[str, int]] = []

    def add_service(self, zc: Zeroconf, type_: str, name: str) -> None:
        self._inspect_service(zc, type_, name)

    def update_service(self, zc: Zeroconf, type_: str, name: str) -> None:
        self._inspect_service(zc, type_, name)

    def remove_service(self, zc: Zeroconf, type_: str, name: str) -> None:
        return

    def _inspect_service(self, zc: Zeroconf, type_: str, name: str) -> None:
        try:
            info = zc.get_service_info(type_, name, timeout=500)
        except Exception:
            return
        if info is None:
            return

        server_name = (info.server or "").rstrip(".").lower()
        service_name = name.lower()
        is_jonibox_service = type_ == "_jonibox._tcp.local." or any(
            token in service_name or token in server_name for token in _MATCH_TOKENS
        )
        if not is_jonibox_service:
            return

        port = int(info.port or 8080)
        addresses = info.parsed_addresses(IPVersion.V4Only)
        targets: list[str] = list(addresses)
        if server_name and server_name not in targets:
            targets.append(server_name)

        with self._lock:
            for target in targets:
                pair = (target, port)
                if pair not in self.candidates:
                    self.candidates.append(pair)


class JoniBoxDiscovery:
    """Discovers JoniBox REST API servers over LAN via mDNS, Zeroconf, and HTTP probes."""

    def __init__(
        self,
        default_hosts: Sequence[str] = DEFAULT_DISCOVERY_HOSTS,
        default_port: int = 8080,
    ) -> None:
        self.default_hosts: tuple[str, ...] = tuple(default_hosts)
        self.default_port: int = max(1, min(65535, int(default_port)))

    @staticmethod
    def resolve_mdns_hostname(hostname: str, port: int = 8080) -> Optional[str]:
        """Resolve an mDNS or LAN hostname to an IPv4 address if reachable via DNS/mDNS."""
        clean_host, clean_port = normalize_host_port(hostname, port)
        try:
            infos = socket.getaddrinfo(
                clean_host,
                clean_port,
                family=socket.AF_INET,
                type=socket.SOCK_STREAM,
            )
        except OSError:
            return None

        for entry in infos:
            sockaddr = entry[4]
            if sockaddr and len(sockaddr) >= 1:
                return str(sockaddr[0])
        return None

    def discover_zeroconf_hosts(self, timeout: float = 1.2) -> list[tuple[str, int]]:
        """Browse local Zeroconf/mDNS advertisements for JoniBox HTTP services."""
        zc: Optional[Zeroconf] = None
        browser: Optional[ServiceBrowser] = None
        listener = _JoniBoxServiceListener()
        try:
            zc = Zeroconf(ip_version=IPVersion.V4Only)
            browser = ServiceBrowser(zc, list(SERVICE_TYPES), listener)
            time.sleep(max(0.1, float(timeout)))
        except Exception as exc:
            logger.debug("Zeroconf browse failed or unavailable: %s", exc)
            return []
        finally:
            if browser is not None:
                try:
                    browser.cancel()
                except Exception:
                    pass
            if zc is not None:
                try:
                    zc.close()
                except Exception:
                    pass

        return list(listener.candidates)

    def probe_candidate(
        self,
        host: str,
        port: int = 8080,
        api_token: str = "",
        timeout: float = 1.5,
    ) -> ConnectionHealth:
        """Probe a single host/port with GET /api/status and attach resolved IPv4."""
        clean_host, clean_port = normalize_host_port(host, port)
        transport = LocalNetworkTransport(
            host=clean_host,
            port=clean_port,
            api_token=api_token,
            timeout=timeout,
        )
        try:
            health = transport.check_connection()
        finally:
            transport.close()
        if health.ip_address is None:
            resolved_ip = self.resolve_mdns_hostname(clean_host, clean_port)
            if resolved_ip:
                health.ip_address = resolved_ip
        return health

    def _probe_batch(
        self,
        candidates: list[tuple[str, int]],
        seen: set[tuple[str, int]],
        tried: list[tuple[str, int]],
        api_token: str,
        timeout: float,
    ) -> Optional[ConnectionHealth]:
        """Probe unseen (host, port) candidates in order until one responds as JoniBox."""
        for raw_host, raw_port in candidates:
            pair = normalize_host_port(raw_host, raw_port)
            if pair in seen:
                continue
            seen.add(pair)
            tried.append(pair)
            health = self.probe_candidate(
                host=pair[0],
                port=pair[1],
                api_token=api_token,
                timeout=timeout,
            )
            if health.connected or health.auth_required:
                return health
        return None

    def discover_with_details(
        self,
        port: Optional[int] = None,
        api_token: str = "",
        extra_hosts: Optional[Sequence[str]] = None,
        timeout: float = 1.5,
        use_zeroconf: bool = True,
        zeroconf_timeout: float = 1.0,
    ) -> DiscoveryResult:
        """Scan extra hosts, default mDNS hostnames, and Zeroconf services for a JoniBox."""
        target_port = self.default_port if port is None else max(1, min(65535, int(port)))
        seen: set[tuple[str, int]] = set()
        tried: list[tuple[str, int]] = []

        direct_candidates: list[tuple[str, int]] = []
        if extra_hosts:
            for host in extra_hosts:
                if str(host).strip():
                    direct_candidates.append((str(host), target_port))
        for host in self.default_hosts:
            direct_candidates.append((host, target_port))

        hit = self._probe_batch(direct_candidates, seen, tried, api_token, timeout)
        if hit is not None:
            return DiscoveryResult(health=hit, tried_candidates=tried)

        if use_zeroconf:
            zc_candidates = self.discover_zeroconf_hosts(timeout=zeroconf_timeout)
            hit = self._probe_batch(zc_candidates, seen, tried, api_token, timeout)
            if hit is not None:
                return DiscoveryResult(health=hit, tried_candidates=tried)

        fallback_host = self.default_hosts[0] if self.default_hosts else "musikbox.local"
        return DiscoveryResult(
            health=ConnectionHealth(
                connected=False,
                host=fallback_host,
                port=target_port,
                error_message=(
                    f"Keine JoniBox im lokalen Netzwerk gefunden "
                    f"({fallback_host}:{target_port})."
                ),
            ),
            tried_candidates=tried,
        )

    def discover_jonibox(
        self,
        port: Optional[int] = None,
        api_token: str = "",
        extra_hosts: Optional[Sequence[str]] = None,
        timeout: float = 1.5,
        use_zeroconf: bool = True,
        zeroconf_timeout: float = 1.0,
    ) -> ConnectionHealth:
        """Locate the first reachable JoniBox on the LAN and return its ConnectionHealth."""
        return self.discover_with_details(
            port=port,
            api_token=api_token,
            extra_hosts=extra_hosts,
            timeout=timeout,
            use_zeroconf=use_zeroconf,
            zeroconf_timeout=zeroconf_timeout,
        ).health
