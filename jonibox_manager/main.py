"""Entry point for launching the JoniBox Manager Windows desktop application."""

import argparse
import logging
import os
import sys
from typing import Optional, Sequence

_PACKAGE_DIR = os.path.dirname(os.path.abspath(__file__))
_REPO_ROOT = os.path.dirname(_PACKAGE_DIR)
if _REPO_ROOT not in sys.path:
    sys.path.insert(0, _REPO_ROOT)

from jonibox_manager.ui.app import JoniBoxManagerApp


def parse_args(argv: Optional[Sequence[str]] = None) -> argparse.Namespace:
    """Parse optional CLI arguments for targeting a specific JoniBox host."""
    parser = argparse.ArgumentParser(description="JoniBox Manager (Windows Companion App)")
    parser.add_argument(
        "--host",
        default="musikbox.local",
        help="JoniBox Hostname oder IP-Adresse (Standard: musikbox.local)",
    )
    parser.add_argument(
        "--port",
        type=int,
        default=8080,
        help="JoniBox REST API Port (Standard: 8080)",
    )
    parser.add_argument(
        "--token",
        default="",
        help="Optionales API-Token für geschützte JoniBox-Endpunkte",
    )
    parser.add_argument(
        "--no-auto-connect",
        action="store_true",
        help="Beim Start nicht automatisch nach der JoniBox suchen",
    )
    return parser.parse_args(argv)


def main(argv: Optional[Sequence[str]] = None) -> int:
    """Configure logging, create the CustomTkinter window, and start the event loop."""
    logging.basicConfig(
        level=logging.INFO,
        format="%(asctime)s [%(levelname)s] %(name)s: %(message)s",
    )
    args = parse_args(argv)
    app = JoniBoxManagerApp(
        host=args.host,
        port=args.port,
        api_token=args.token,
        auto_connect=not args.no_auto_connect,
    )
    app.mainloop()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
