"""Pure-Python QR code generator and smartphone pairing dialog for JoniBox Manager."""

from typing import Any, Optional
import webbrowser

import customtkinter as ctk
from PIL import Image

from jonibox_manager.ui.theme import (
    ACCENT_HOVER,
    ACCENT_PRIMARY,
    ACCENT_SECONDARY,
    ACCENT_SECONDARY_HOVER,
    BG_CARD,
    BG_CARD_INNER,
    BG_PRIMARY,
    BORDER_SUBTLE,
    STATUS_SUCCESS,
    TEXT_MUTED,
    TEXT_PRIMARY,
)

# GF(256) lookup tables for Reed-Solomon ECC (primitive polynomial 0x11d).
_GF_EXP = [0] * 512
_GF_LOG = [0] * 256
_x = 1
for _i in range(255):
    _GF_EXP[_i] = _x
    _GF_LOG[_x] = _i
    _x <<= 1
    if _x & 0x100:
        _x ^= 0x11D
for _i in range(255, 512):
    _GF_EXP[_i] = _GF_EXP[_i - 255]

# ISO/IEC 18004 Versions 1..10, Error Correction Level L:
# (data_codewords, ec_per_block, group1_blocks, group1_data, group2_blocks, group2_data, remainder_bits)
_QR_L_SPEC: dict[int, tuple[int, int, int, int, int, int, int]] = {
    1: (19, 7, 1, 19, 0, 0, 0),
    2: (34, 10, 1, 34, 0, 0, 7),
    3: (55, 15, 1, 55, 0, 0, 7),
    4: (80, 20, 1, 80, 0, 0, 7),
    5: (108, 26, 1, 108, 0, 0, 7),
    6: (136, 18, 2, 68, 0, 0, 7),
    7: (156, 20, 2, 78, 0, 0, 0),
    8: (194, 24, 2, 97, 0, 0, 0),
    9: (232, 30, 2, 116, 0, 0, 0),
    10: (274, 18, 2, 68, 2, 69, 0),
}

_ALIGNMENT_POSITIONS: dict[int, list[int]] = {
    1: [],
    2: [6, 18],
    3: [6, 22],
    4: [6, 26],
    5: [6, 30],
    6: [6, 34],
    7: [6, 22, 38],
    8: [6, 24, 42],
    9: [6, 26, 46],
    10: [6, 28, 50],
}

# Precomputed 15-bit format strings for ECC Level L (01) and masks 0..7.
_FORMAT_STRINGS_L: tuple[int, ...] = (
    0x77C4,
    0x72F3,
    0x7DAA,
    0x789D,
    0x662F,
    0x6318,
    0x6C41,
    0x6976,
)

# Precomputed 18-bit BCH version information strings for versions 7..10.
_VERSION_STRINGS: dict[int, int] = {
    7: 0x07C94,
    8: 0x085BC,
    9: 0x09A99,
    10: 0x0A4D3,
}


def _gf_mul(a: int, b: int) -> int:
    if a == 0 or b == 0:
        return 0
    return _GF_EXP[_GF_LOG[a] + _GF_LOG[b]]


def _rs_generator_poly(degree: int) -> list[int]:
    poly = [1]
    for i in range(degree):
        root = _GF_EXP[i]
        next_poly = [0] * (len(poly) + 1)
        for idx, coeff in enumerate(poly):
            next_poly[idx] ^= coeff
            next_poly[idx + 1] ^= _gf_mul(coeff, root)
        poly = next_poly
    return poly


def _rs_encode(data: list[int], ec_count: int) -> list[int]:
    gen = _rs_generator_poly(ec_count)
    res = list(data) + [0] * ec_count
    for i in range(len(data)):
        factor = res[i]
        if factor != 0:
            for j in range(1, len(gen)):
                res[i + j] ^= _gf_mul(gen[j], factor)
    return res[len(data):]


def _select_qr_version(byte_len: int) -> int:
    for version in range(1, 11):
        data_codewords = _QR_L_SPEC[version][0]
        count_bits = 8 if version <= 9 else 16
        capacity_bits = data_codewords * 8
        required_bits = 4 + count_bits + (byte_len * 8)
        if required_bits <= capacity_bits:
            return version
    raise ValueError("URL ist zu lang für QR-Code (maximal 271 Bytes).")


def _encode_codewords(payload_bytes: bytes, version: int) -> list[int]:
    data_cw, ec_per_block, g1_blocks, g1_data, g2_blocks, g2_data, _ = _QR_L_SPEC[version]
    count_bits = 8 if version <= 9 else 16

    bits: list[int] = []

    def _append_bits(value: int, width: int) -> None:
        for shift in range(width - 1, -1, -1):
            bits.append((value >> shift) & 1)

    _append_bits(0b0100, 4)  # Byte mode indicator
    _append_bits(len(payload_bytes), count_bits)
    for byte_val in payload_bytes:
        _append_bits(byte_val, 8)

    max_bits = data_cw * 8
    terminator_len = min(4, max_bits - len(bits))
    _append_bits(0, terminator_len)
    while len(bits) % 8 != 0:
        bits.append(0)

    data_bytes = [
        sum(bits[i + b] << (7 - b) for b in range(8))
        for i in range(0, len(bits), 8)
    ]
    pad_cycle = (0xEC, 0x11)
    pad_idx = 0
    while len(data_bytes) < data_cw:
        data_bytes.append(pad_cycle[pad_idx % 2])
        pad_idx += 1

    blocks_data: list[list[int]] = []
    blocks_ec: list[list[int]] = []
    offset = 0
    for count, size in ((g1_blocks, g1_data), (g2_blocks, g2_data)):
        for _ in range(count):
            block = data_bytes[offset : offset + size]
            offset += size
            blocks_data.append(block)
            blocks_ec.append(_rs_encode(block, ec_per_block))

    interleaved: list[int] = []
    max_data_len = max(len(block) for block in blocks_data)
    for idx in range(max_data_len):
        for block in blocks_data:
            if idx < len(block):
                interleaved.append(block[idx])
    for idx in range(ec_per_block):
        for ec_block in blocks_ec:
            interleaved.append(ec_block[idx])
    return interleaved


def _place_finder_pattern(
    grid: list[list[Optional[bool]]],
    reserved: list[list[bool]],
    top: int,
    left: int,
) -> None:
    size = len(grid)
    for dy in range(-1, 8):
        for dx in range(-1, 8):
            y, x = top + dy, left + dx
            if not (0 <= y < size and 0 <= x < size):
                continue
            if dy in (-1, 7) or dx in (-1, 7):
                val = False
            elif dy in (0, 6) or dx in (0, 6):
                val = True
            elif 2 <= dy <= 4 and 2 <= dx <= 4:
                val = True
            else:
                val = False
            grid[y][x] = val
            reserved[y][x] = True


def _place_alignment_pattern(
    grid: list[list[Optional[bool]]],
    reserved: list[list[bool]],
    cy: int,
    cx: int,
) -> None:
    for dy in range(-2, 3):
        for dx in range(-2, 3):
            y, x = cy + dy, cx + dx
            val = abs(dy) == 2 or abs(dx) == 2 or (dy == 0 and dx == 0)
            grid[y][x] = val
            reserved[y][x] = True


def _build_base_matrix(version: int) -> tuple[list[list[Optional[bool]]], list[list[bool]]]:
    size = 17 + 4 * version
    grid: list[list[Optional[bool]]] = [[None] * size for _ in range(size)]
    reserved: list[list[bool]] = [[False] * size for _ in range(size)]

    _place_finder_pattern(grid, reserved, 0, 0)
    _place_finder_pattern(grid, reserved, 0, size - 7)
    _place_finder_pattern(grid, reserved, size - 7, 0)

    for i in range(8, size - 8):
        bit = (i % 2) == 0
        if not reserved[6][i]:
            grid[6][i] = bit
            reserved[6][i] = True
        if not reserved[i][6]:
            grid[i][6] = bit
            reserved[i][6] = True

    positions = _ALIGNMENT_POSITIONS[version]
    for cy in positions:
        for cx in positions:
            if reserved[cy][cx]:
                continue
            _place_alignment_pattern(grid, reserved, cy, cx)

    # Dark module at (4 * version + 9, 8).
    grid[4 * version + 9][8] = True
    reserved[4 * version + 9][8] = True

    # Reserve format info strips.
    for i in range(9):
        if i != 6:
            reserved[8][i] = True
            reserved[i][8] = True
    for i in range(size - 8, size):
        reserved[8][i] = True
        if i != size - 8:
            reserved[i][8] = True

    # Place version info for versions 7..10.
    if version >= 7:
        ver_bits = _VERSION_STRINGS[version]
        for bit_idx in range(18):
            bit = bool((ver_bits >> bit_idx) & 1)
            row = bit_idx // 3
            col = size - 11 + (bit_idx % 3)
            grid[row][col] = bit
            reserved[row][col] = True
            grid[col][row] = bit
            reserved[col][row] = True

    return grid, reserved


def _apply_format_info(grid: list[list[bool]], mask_id: int) -> None:
    size = len(grid)
    fmt = _FORMAT_STRINGS_L[mask_id]
    for i in range(15):
        bit = bool((fmt >> i) & 1)
        if i < 6:
            grid[8][i] = bit
        elif i < 8:
            grid[8][i + 1] = bit
        else:
            grid[8][size - 15 + i] = bit

        if i < 8:
            grid[size - 1 - i][8] = bit
        elif i == 8:
            grid[7][8] = bit
        else:
            grid[14 - i][8] = bit


def _mask_condition(mask_id: int, row: int, col: int) -> bool:
    if mask_id == 0:
        return (row + col) % 2 == 0
    if mask_id == 1:
        return row % 2 == 0
    if mask_id == 2:
        return col % 3 == 0
    if mask_id == 3:
        return (row + col) % 3 == 0
    if mask_id == 4:
        return ((row // 2) + (col // 3)) % 2 == 0
    if mask_id == 5:
        return ((row * col) % 2 + (row * col) % 3) == 0
    if mask_id == 6:
        return (((row * col) % 2) + ((row * col) % 3)) % 2 == 0
    return (((row + col) % 2) + ((row * col) % 3)) % 2 == 0


def _score_matrix(grid: list[list[bool]]) -> int:
    size = len(grid)
    penalty = 0

    # N1: 5+ consecutive modules of same color in rows and columns.
    for r in range(size):
        run_color = grid[r][0]
        run_len = 1
        for c in range(1, size):
            if grid[r][c] == run_color:
                run_len += 1
            else:
                if run_len >= 5:
                    penalty += 3 + (run_len - 5)
                run_color = grid[r][c]
                run_len = 1
        if run_len >= 5:
            penalty += 3 + (run_len - 5)

    for c in range(size):
        run_color = grid[0][c]
        run_len = 1
        for r in range(1, size):
            if grid[r][c] == run_color:
                run_len += 1
            else:
                if run_len >= 5:
                    penalty += 3 + (run_len - 5)
                run_color = grid[r][c]
                run_len = 1
        if run_len >= 5:
            penalty += 3 + (run_len - 5)

    # N2: 2x2 blocks of same color.
    for r in range(size - 1):
        for c in range(size - 1):
            val = grid[r][c]
            if val == grid[r][c + 1] == grid[r + 1][c] == grid[r + 1][c + 1]:
                penalty += 3

    # N3: finder-like 1:1:3:1:1 patterns with 4-module light margin.
    p1 = (True, False, True, True, True, False, True, False, False, False, False)
    p2 = (False, False, False, False, True, False, True, True, True, False, True)
    for r in range(size):
        row = grid[r]
        for c in range(size - 10):
            seg = tuple(row[c : c + 11])
            if seg == p1 or seg == p2:
                penalty += 40
    for c in range(size):
        for r in range(size - 10):
            seg = tuple(grid[r + k][c] for k in range(11))
            if seg == p1 or seg == p2:
                penalty += 40

    # N4: dark module balance around 50%.
    dark = sum(1 for row in grid for cell in row if cell)
    percent = (dark * 100) // (size * size)
    prev_mult = abs((percent // 5) * 5 - 50) // 5
    next_mult = abs(((percent // 5) * 5 + 5) - 50) // 5
    penalty += min(prev_mult, next_mult) * 10
    return penalty


def encode_qr_matrix(text: str) -> list[list[bool]]:
    """Encode a UTF-8 string into an ISO/IEC 18004 QR boolean matrix (ECC Level L)."""
    payload = str(text or "").encode("utf-8")
    version = _select_qr_version(len(payload))
    codewords = _encode_codewords(payload, version)
    remainder_bits = _QR_L_SPEC[version][6]

    bitstream: list[bool] = []
    for cw in codewords:
        for shift in range(7, -1, -1):
            bitstream.append(bool((cw >> shift) & 1))
    bitstream.extend([False] * remainder_bits)

    base_grid, reserved = _build_base_matrix(version)
    size = len(base_grid)

    # Place data bits in zigzag column pairs from bottom-right upward.
    bit_idx = 0
    col = size - 1
    upward = True
    while col > 0:
        if col == 6:
            col -= 1
        row_range = range(size - 1, -1, -1) if upward else range(size)
        for row in row_range:
            for dx in (0, -1):
                c = col + dx
                if not reserved[row][c]:
                    bit = bitstream[bit_idx] if bit_idx < len(bitstream) else False
                    bit_idx += 1
                    base_grid[row][c] = bit
        upward = not upward
        col -= 2

    best_matrix: Optional[list[list[bool]]] = None
    best_score: Optional[int] = None
    for mask_id in range(8):
        candidate: list[list[bool]] = [
            [
                (
                    bool(base_grid[r][c])
                    if reserved[r][c]
                    else (bool(base_grid[r][c]) ^ _mask_condition(mask_id, r, c))
                )
                for c in range(size)
            ]
            for r in range(size)
        ]
        _apply_format_info(candidate, mask_id)
        score = _score_matrix(candidate)
        if best_score is None or score < best_score:
            best_score = score
            best_matrix = candidate

    assert best_matrix is not None
    return best_matrix


def render_qr_pil_image(text: str, scale: int = 6, border: int = 4) -> Image.Image:
    """Render a crisp black-on-white Pillow QR code image with quiet zone."""
    matrix = encode_qr_matrix(text)
    modules = len(matrix)
    total = (modules + 2 * border) * scale
    img = Image.new("RGB", (total, total), "white")
    pixels = img.load()
    assert pixels is not None
    for r, row in enumerate(matrix):
        for c, is_dark in enumerate(row):
            if not is_dark:
                continue
            y0 = (r + border) * scale
            x0 = (c + border) * scale
            for dy in range(scale):
                for dx in range(scale):
                    pixels[x0 + dx, y0 + dy] = (0, 0, 0)
    return img


class SmartphoneAnnounceDialog(ctk.CTkToplevel):
    """Modal pairing dialog showing QR code and URL for the JoniBox Parent PWA."""

    def __init__(
        self,
        master: Any,
        url: str,
        https_url: Optional[str] = None,
        setup_url: Optional[str] = None,
    ) -> None:
        super().__init__(master)
        self.url: str = url
        self.http_url: str = url
        self.https_url: str = https_url or ""
        self.setup_url: str = setup_url or ""
        self._qr_ctk_image: Optional[ctk.CTkImage] = None

        self.title("📱 JoniBox Eltern-App (PWA) öffnen")
        self.geometry("480x590")
        self.resizable(False, False)
        self.configure(fg_color=BG_PRIMARY)
        self.transient(master)

        self.grid_columnconfigure(0, weight=1)

        card = ctk.CTkFrame(
            self,
            fg_color=BG_CARD,
            corner_radius=14,
            border_width=1,
            border_color=BORDER_SUBTLE,
        )
        card.grid(row=0, column=0, sticky="nsew", padx=18, pady=18)
        card.grid_columnconfigure(0, weight=1)

        ctk.CTkLabel(
            card,
            text="📱 JoniBox Eltern-App (PWA)",
            font=ctk.CTkFont(size=17, weight="bold"),
            text_color=TEXT_PRIMARY,
        ).grid(row=0, column=0, pady=(16, 4), padx=16)

        ctk.CTkLabel(
            card,
            text="QR-Code mit dem Smartphone scannen (Durchsagen, Wecker, Bibliothek).\n"
            "Für App-Installation & Mikrofon zuerst das Zertifikat (/setup) laden!",
            font=ctk.CTkFont(size=12),
            text_color=TEXT_MUTED,
            justify="center",
        ).grid(row=1, column=0, pady=(0, 10), padx=16)

        mode_options = ["🌐 LAN (HTTP)"]
        self._mode_urls: dict[str, str] = {"🌐 LAN (HTTP)": self.http_url}
        if self.https_url:
            mode_options.insert(0, "🔒 PWA (HTTPS)")
            self._mode_urls["🔒 PWA (HTTPS)"] = self.https_url
        if self.setup_url:
            mode_options.append("📜 Zertifikat (/setup)")
            self._mode_urls["📜 Zertifikat (/setup)"] = self.setup_url

        self.mode_selector = ctk.CTkSegmentedButton(
            card,
            values=mode_options,
            command=self._on_mode_changed,
        )
        self.mode_selector.set(mode_options[0])
        self.mode_selector.grid(row=2, column=0, sticky="ew", padx=16, pady=(0, 10))
        self.url = self._mode_urls[mode_options[0]]

        qr_container = ctk.CTkFrame(card, fg_color="white", corner_radius=12)
        qr_container.grid(row=3, column=0, pady=(0, 12))
        self.qr_label = ctk.CTkLabel(qr_container, text="")
        self.qr_label.grid(row=0, column=0, padx=8, pady=8)

        url_box = ctk.CTkFrame(card, fg_color=BG_CARD_INNER, corner_radius=8)
        url_box.grid(row=4, column=0, sticky="ew", padx=16, pady=(0, 12))
        url_box.grid_columnconfigure(0, weight=1)

        self.url_entry = ctk.CTkEntry(url_box)
        self.url_entry.grid(row=0, column=0, sticky="ew", padx=10, pady=10)

        btn_row = ctk.CTkFrame(card, fg_color="transparent")
        btn_row.grid(row=5, column=0, sticky="ew", padx=16, pady=(0, 8))
        btn_row.grid_columnconfigure((0, 1), weight=1)

        ctk.CTkButton(
            btn_row,
            text="📋 URL kopieren",
            fg_color=ACCENT_SECONDARY,
            hover_color=ACCENT_SECONDARY_HOVER,
            command=self._copy_url,
        ).grid(row=0, column=0, sticky="ew", padx=(0, 6))

        ctk.CTkButton(
            btn_row,
            text="🌐 Im Browser öffnen",
            fg_color=ACCENT_PRIMARY,
            hover_color=ACCENT_HOVER,
            command=self._open_browser,
        ).grid(row=0, column=1, sticky="ew", padx=(6, 0))

        self.copy_feedback_label = ctk.CTkLabel(
            card,
            text="",
            font=ctk.CTkFont(size=12),
            text_color=STATUS_SUCCESS,
        )
        self.copy_feedback_label.grid(row=6, column=0, pady=(2, 12))

        self._render_active_url(self.url)

    def _on_mode_changed(self, selected: str) -> None:
        target = self._mode_urls.get(selected, self.http_url)
        self._render_active_url(target)

    def _render_active_url(self, target_url: str) -> None:
        self.url = target_url
        self.url_entry.configure(state="normal")
        self.url_entry.delete(0, "end")
        self.url_entry.insert(0, target_url)
        self.url_entry.configure(state="readonly")
        try:
            pil_qr = render_qr_pil_image(target_url, scale=5, border=3)
            self._qr_ctk_image = ctk.CTkImage(
                light_image=pil_qr,
                dark_image=pil_qr,
                size=(230, 230),
            )
            self.qr_label.configure(text="", image=self._qr_ctk_image)
        except Exception as exc:
            self.qr_label.configure(
                image=None,
                text=f"QR-Vorschau nicht verfügbar:\n{exc}",
                text_color="#111111",
            )

    def _copy_url(self) -> None:
        self.clipboard_clear()
        self.clipboard_append(self.url)
        self.copy_feedback_label.configure(text="✓ Link in die Zwischenablage kopiert!")

    def _open_browser(self) -> None:
        webbrowser.open(self.url)
