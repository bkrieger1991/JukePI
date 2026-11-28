"""JoniBox core package for Raspberry Pi kiosk audio playback."""

from pathlib import Path


def _read_version() -> str:
    version_file = Path(__file__).resolve().parent / "version.txt"
    try:
        text = version_file.read_text(encoding="utf-8").strip()
        if text:
            return text
    except OSError:
        pass
    return "0.0.0"


__version__: str = _read_version()
