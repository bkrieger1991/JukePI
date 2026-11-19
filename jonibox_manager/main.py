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

INTERNAL_SPOTDL_FLAG = "--internal-spotdl"


def _ensure_standard_streams() -> None:
    """Ensure stdout/stderr exist under PyInstaller --noconsole on Windows."""
    if sys.stdout is None:
        sys.stdout = open(os.devnull, "w", encoding="utf-8")
    if sys.stderr is None:
        sys.stderr = open(os.devnull, "w", encoding="utf-8")


def run_internal_spotdl(spotdl_args: Sequence[str]) -> int:
    """Invoke spotdl CLI in-process so frozen builds need no external Python/spotdl."""
    from spotdl.console import console_entry_point

    previous_argv = list(sys.argv)
    sys.argv = ["spotdl", *[str(arg) for arg in spotdl_args]]
    try:
        console_entry_point()
        return 0
    except SystemExit as exc:
        code = exc.code
        if code is None:
            return 0
        return int(code) if isinstance(code, int) else 1
    finally:
        sys.argv = previous_argv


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
    _ensure_standard_streams()
    raw_args = list(sys.argv[1:] if argv is None else argv)
    if raw_args and raw_args[0] == INTERNAL_SPOTDL_FLAG:
        return run_internal_spotdl(raw_args[1:])

    logging.basicConfig(
        level=logging.INFO,
        format="%(asctime)s [%(levelname)s] %(name)s: %(message)s",
    )
    args = parse_args(raw_args)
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
