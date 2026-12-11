"""Writes the decoder's test fixtures beside this file: each a PNG of an exact chunk layout, from the standard library alone, so the Rust tests need no encoder (the png crate's needs more stack than a wasm test has). Run it with python3 after changing a fixture; the files are committed."""

import os
import struct
import zlib


def chunk(kind: bytes, data: bytes) -> bytes:
    return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))


def png(width: int, height: int, depth: int, color: int, rows: list[bytes], extra: tuple[bytes, ...] = ()) -> bytes:
    header = struct.pack(">IIBBBBB", width, height, depth, color, 0, 0, 0)
    # Filter type 0 (None) before each row.
    raw = b"".join(b"\0" + row for row in rows)
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", header) + b"".join(extra) + chunk(b"IDAT", zlib.compress(raw)) + chunk(b"IEND", b"")


FIXTURES = {
    "rgba.png": png(2, 1, 8, 6, [bytes([10, 20, 30, 0, 200, 100, 50, 128])]),
    "rgb.png": png(2, 1, 8, 2, [bytes([1, 2, 3, 4, 5, 6])]),
    "grey-alpha.png": png(2, 1, 8, 4, [bytes([90, 255, 7, 33])]),
    # 1-bit grey: pixels 1, 0, 1; grey 0 is transparent.
    "grey-1bit-key.png": png(3, 1, 1, 0, [bytes([0b1010_0000])], (chunk(b"tRNS", bytes([0, 0])),)),
    # 2-bit palette, indices 0..3, the transparency chunk covering the first two entries.
    "palette-2bit-trns.png": png(4, 1, 2, 3, [bytes([0b00_01_10_11])], (chunk(b"PLTE", bytes([0, 0, 0, 255, 0, 0, 0, 255, 0, 9, 8, 7])), chunk(b"tRNS", bytes([0, 128])))),
    "palette-8bit.png": png(2, 1, 8, 3, [bytes([1, 0])], (chunk(b"PLTE", bytes([1, 2, 3, 4, 5, 6])),)),
    "rgba-16bit.png": png(1, 1, 16, 6, [bytes(8)]),
    # One frame, playing forever: acTL before IDAT makes the default image the first frame.
    "animated.png": png(1, 1, 8, 6, [bytes(4)], (chunk(b"acTL", struct.pack(">II", 1, 0)), chunk(b"fcTL", struct.pack(">IIIIIHHBB", 0, 1, 1, 0, 0, 1, 1, 0, 0)))),
    "oversized.png": png(16385, 1, 1, 0, [bytes(2049)]),
    # 8x8 of one colour, for damaging and truncating.
    "rgba-8x8.png": png(8, 8, 8, 6, [bytes([77] * 32)] * 8),
}

if __name__ == "__main__":
    here = os.path.dirname(os.path.abspath(__file__))
    for name, data in sorted(FIXTURES.items()):
        with open(os.path.join(here, name), "wb") as handle:
            handle.write(data)
