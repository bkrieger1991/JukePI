"""Module execution wrapper enabling `python -m jonibox_manager`."""

from jonibox_manager.main import main

if __name__ == "__main__":
    raise SystemExit(main())
