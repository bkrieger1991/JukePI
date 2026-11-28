"""CLI helper to remove local JukePI Cloud credentials and trigger re-pairing.

Usage:
    python3 -m jukepi.cloud.unpair
"""

import sys

from jukepi.cloud.credentials import CredentialsStore


def main() -> int:
    """Delete device_credentials.json so JukePI enters PairingScreen on next start."""
    store = CredentialsStore()
    if store.delete():
        print(f"JukePI wurde entkoppelt ({store.path} entfernt).")
        return 0

    print(f"Keine gespeicherten Zugangsdaten unter {store.path} gefunden.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
