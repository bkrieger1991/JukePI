"""CLI helper to remove local JoniBox Cloud credentials and trigger re-pairing.

Usage:
    python3 -m jonibox.cloud.unpair
"""

import sys

from jonibox.cloud.credentials import CredentialsStore


def main() -> int:
    """Delete device_credentials.json so JoniBox enters PairingScreen on next start."""
    store = CredentialsStore()
    if store.delete():
        print(f"JoniBox wurde entkoppelt ({store.path} entfernt).")
        return 0

    print(f"Keine gespeicherten Zugangsdaten unter {store.path} gefunden.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
