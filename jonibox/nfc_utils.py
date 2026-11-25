"""Shared NFC serial number parsing and normalization utilities for JoniBox."""

import re
from typing import Optional

_NFC_7BYTE_SEPARATED_RE = re.compile(r"^[0-9A-Fa-f]{2}(?:[:\-\s]+[0-9A-Fa-f]{2}){6}$")
_NFC_10BYTE_SEPARATED_RE = re.compile(r"^[0-9A-Fa-f]{2}(?:[:\-\s]+[0-9A-Fa-f]{2}){9}$")
_NFC_4BYTE_SEPARATED_RE = re.compile(r"^[0-9A-Fa-f]{2}(?:[:\-\s]+[0-9A-Fa-f]{2}){3}$")
_NFC_7BYTE_CONTIGUOUS_RE = re.compile(r"^04[0-9A-Fa-f]{12}$")


def _extract_nfc_serial_bytes(raw_tag: str) -> Optional[list[int]]:
    """Parse a 7-byte, 10-byte, or separated 4-byte NFC hex serial into byte integers."""
    text = str(raw_tag or "").strip()
    if not text:
        return None
    if (
        _NFC_7BYTE_SEPARATED_RE.match(text)
        or _NFC_10BYTE_SEPARATED_RE.match(text)
        or _NFC_4BYTE_SEPARATED_RE.match(text)
    ):
        return [int(part, 16) for part in re.split(r"[:\-\s]+", text)]
    if _NFC_7BYTE_CONTIGUOUS_RE.match(text):
        return [int(text[i : i + 2], 16) for i in range(0, 14, 2)]
    return None


def is_nfc_tools_serial(raw_tag: str) -> bool:
    """Return True when raw_tag matches a supported Web NFC or NFC Tools hex serial."""
    return _extract_nfc_serial_bytes(raw_tag) is not None


def normalize_tag_id(raw_tag: str) -> str:
    """Convert a 7-byte/10-byte/separated 4-byte NFC hex serial into SimpleMFRC522 decimal ID.

    Existing JoniBox decimal IDs (e.g. '584191175012') and custom identifiers
    (e.g. '04A23B5C', 'TAG_001') are returned stripped and unchanged.
    """
    text = str(raw_tag or "").strip()
    uid_bytes = _extract_nfc_serial_bytes(text)
    if uid_bytes is None:
        return text

    if len(uid_bytes) in (7, 10):
        b0, b1, b2 = uid_bytes[0], uid_bytes[1], uid_bytes[2]
        bcc = 0x88 ^ b0 ^ b1 ^ b2
        five_bytes = [0x88, b0, b1, b2, bcc]
    elif len(uid_bytes) == 4:
        b0, b1, b2, b3 = uid_bytes
        bcc = b0 ^ b1 ^ b2 ^ b3
        five_bytes = [b0, b1, b2, b3, bcc]
    else:
        return text

    num = 0
    for byte_val in five_bytes:
        num = num * 256 + byte_val
    return str(num)
