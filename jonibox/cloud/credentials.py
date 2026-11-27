"""Secure storage for JoniBox Cloud device credentials (chmod 600 on POSIX)."""

from dataclasses import asdict, dataclass
from datetime import datetime, timezone
import json
import logging
import os
import stat
import tempfile
import uuid
from typing import Optional

from jonibox.config_manager import resolve_credentials_path

logger = logging.getLogger(__name__)


def get_hardware_id() -> str:
    """Return a stable hardware identifier for this Raspberry Pi or dev machine."""
    env_override = os.environ.get("JONIBOX_HARDWARE_ID", "").strip()
    if env_override:
        return env_override[:128]

    # Prefer Raspberry Pi device-tree serial number if available.
    dt_serial_path = "/sys/firmware/devicetree/base/serial-number"
    if os.path.isfile(dt_serial_path):
        try:
            with open(dt_serial_path, "r", encoding="utf-8", errors="ignore") as handle:
                serial = handle.read().replace("\x00", "").strip()
            if serial:
                return f"rpi-{serial}"[:128]
        except OSError:
            pass

    # Fallback to /proc/cpuinfo Serial line on Linux/Raspberry Pi.
    cpuinfo_path = "/proc/cpuinfo"
    if os.path.isfile(cpuinfo_path):
        try:
            with open(cpuinfo_path, "r", encoding="utf-8", errors="ignore") as handle:
                for line in handle:
                    if line.lower().startswith("serial"):
                        parts = line.split(":", 1)
                        if len(parts) == 2 and parts[1].strip():
                            return f"rpi-{parts[1].strip()}"[:128]
        except OSError:
            pass

    return f"dev-{uuid.getnode():012x}"


@dataclass
class DeviceCredentials:
    """Persistent authentication credentials obtained after cloud pairing."""

    device_id: str
    device_token: str
    server_url: str
    paired_at: str = ""

    def __post_init__(self) -> None:
        if not self.paired_at:
            self.paired_at = datetime.now(timezone.utc).isoformat()


class CredentialsStore:
    """Reads, writes, and deletes device_credentials.json with restrictive permissions."""

    def __init__(self, path: Optional[str] = None) -> None:
        self.path: str = path or resolve_credentials_path()

    def has_credentials(self) -> bool:
        """Return True when valid credentials exist on disk."""
        return self.load() is not None

    def load(self) -> Optional[DeviceCredentials]:
        """Load credentials from disk, returning None if absent or malformed."""
        if not os.path.isfile(self.path):
            return None

        try:
            with open(self.path, "r", encoding="utf-8") as handle:
                data = json.load(handle)
            if not isinstance(data, dict):
                return None

            device_id = str(data.get("device_id") or "").strip()
            device_token = str(data.get("device_token") or "").strip()
            server_url = str(data.get("server_url") or "").strip().rstrip("/")
            paired_at = str(data.get("paired_at") or "").strip()

            if not device_id or not device_token:
                return None

            return DeviceCredentials(
                device_id=device_id,
                device_token=device_token,
                server_url=server_url,
                paired_at=paired_at,
            )
        except (OSError, ValueError, json.JSONDecodeError) as exc:
            logger.warning("Failed to read credentials from %s: %s", self.path, exc)
            return None

    def save(self, credentials: DeviceCredentials) -> bool:
        """Persist credentials atomically with 0600 permissions on POSIX."""
        parent_dir = os.path.dirname(os.path.abspath(self.path))
        if parent_dir:
            os.makedirs(parent_dir, exist_ok=True)

        tmp_path: Optional[str] = None
        try:
            fd, tmp_path = tempfile.mkstemp(prefix=".cred_", suffix=".tmp", dir=parent_dir or ".")
            if os.name == "posix":
                os.fchmod(fd, stat.S_IRUSR | stat.S_IWUSR)

            with os.fdopen(fd, "w", encoding="utf-8") as handle:
                json.dump(asdict(credentials), handle, indent=2, ensure_ascii=False)
                handle.write("\n")
                handle.flush()
                os.fsync(handle.fileno())

            os.replace(tmp_path, self.path)
            if os.name == "posix":
                os.chmod(self.path, stat.S_IRUSR | stat.S_IWUSR)
            logger.info("Saved device credentials to %s.", self.path)
            return True
        except OSError as exc:
            logger.error("Failed to save credentials to %s: %s", self.path, exc)
            if tmp_path and os.path.exists(tmp_path):
                try:
                    os.remove(tmp_path)
                except OSError:
                    pass
            return False

    def delete(self) -> bool:
        """Remove stored credentials from disk if present."""
        if not os.path.exists(self.path):
            return False

        try:
            os.remove(self.path)
            logger.info("Deleted device credentials at %s.", self.path)
            return True
        except OSError as exc:
            logger.error("Failed to delete credentials at %s: %s", self.path, exc)
            return False
