"""Non-blocking RC522 RFID polling service with removal debouncing."""

import logging
import sys
import threading
import time
from typing import Any, Callable, Optional

logger = logging.getLogger(__name__)


class RFIDService:
    """Polls an RC522 NFC reader on a background thread and emits debounced events."""

    MIN_POLL_INTERVAL_SECONDS: float = 0.15

    def __init__(
        self,
        on_tag_placed: Optional[Callable[[str], None]] = None,
        on_tag_removed: Optional[Callable[[str], None]] = None,
        poll_interval_seconds: float = 0.2,
        removal_debounce_seconds: float = 1.2,
        error_backoff_seconds: float = 0.5,
        reader: Optional[Any] = None,
    ) -> None:
        self.on_tag_placed: Optional[Callable[[str], None]] = on_tag_placed
        self.on_tag_removed: Optional[Callable[[str], None]] = on_tag_removed
        self.poll_interval_seconds: float = max(
            self.MIN_POLL_INTERVAL_SECONDS,
            float(poll_interval_seconds),
        )
        self.removal_debounce_seconds: float = max(0.0, float(removal_debounce_seconds))
        self.error_backoff_seconds: float = max(0.1, float(error_backoff_seconds))

        self._reader: Optional[Any] = reader
        self._stop_event = threading.Event()
        self._thread: Optional[threading.Thread] = None

        self.tag_present: bool = False
        self.current_tag_id: Optional[str] = None
        self.last_seen_time: float = 0.0

    def _ensure_reader(self) -> Optional[Any]:
        """Lazily initialize SimpleMFRC522 when running on Raspberry Pi hardware."""
        if self._reader is not None:
            return self._reader
        try:
            from mfrc522 import SimpleMFRC522

            self._reader = SimpleMFRC522()
            logger.info("Initialized SimpleMFRC522 reader.")
        except Exception as exc:
            logger.warning("RC522 reader unavailable (%s); RFID polling disabled.", exc)
            self._reader = None
        return self._reader

    def start(self) -> None:
        """Start the background RFID polling thread if not already running."""
        if self._thread is not None and self._thread.is_alive():
            return

        self._stop_event.clear()
        reader = self._ensure_reader()
        if reader is None:
            return

        self._thread = threading.Thread(
            target=self._poll_loop,
            name="jonibox-rfid-poller",
            daemon=True,
        )
        self._thread.start()

    def stop(self) -> None:
        """Signal the polling thread to exit, wait for completion, and release GPIO."""
        self._stop_event.set()
        if self._thread is not None and self._thread.is_alive():
            self._thread.join(timeout=2.0)
        self._thread = None
        self._cleanup_gpio()

    def _cleanup_gpio(self) -> None:
        """Clean up RPi.GPIO state if the library was loaded in this process."""
        gpio_module = sys.modules.get("RPi.GPIO")
        if gpio_module is not None and hasattr(gpio_module, "cleanup"):
            try:
                gpio_module.cleanup()
            except Exception as exc:
                logger.debug("Ignoring GPIO cleanup error: %s", exc)

    def process_poll_sample(self, tag_id_int: Optional[int], now: float) -> None:
        """Evaluate a single non-blocking poll sample and trigger callbacks."""
        tag_id = str(tag_id_int).strip() if tag_id_int else ""
        if tag_id:
            self.last_seen_time = now
            if not self.tag_present or tag_id != self.current_tag_id:
                self.tag_present = True
                self.current_tag_id = tag_id
                if self.on_tag_placed is not None:
                    self.on_tag_placed(tag_id)
        else:
            if self.tag_present and (now - self.last_seen_time > self.removal_debounce_seconds):
                self.tag_present = False
                removed_id = self.current_tag_id or ""
                if self.on_tag_removed is not None:
                    self.on_tag_removed(removed_id)

    def _poll_loop(self) -> None:
        """Continuously poll the RC522 reader with non-blocking reads."""
        while not self._stop_event.is_set():
            reader = self._reader
            if reader is None:
                break

            try:
                tag_id_int, _ = reader.read_no_block()
                self.process_poll_sample(tag_id_int, time.time())
                self._stop_event.wait(self.poll_interval_seconds)
            except Exception as exc:
                logger.debug("RFID read error: %s", exc)
                self._stop_event.wait(self.error_backoff_seconds)
