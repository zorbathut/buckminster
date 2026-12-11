"""Unit tests for the web page smoke's verdict pieces: the screenshot decoder and the console check."""

import struct
import unittest
import zlib

from lib import websmoke


def _png(width: int, height: int, channels: int, rows: list[tuple[int, bytes]]) -> bytes:
    def chunk(kind: bytes, body: bytes) -> bytes:
        return struct.pack(">I", len(body)) + kind + body + struct.pack(">I", zlib.crc32(kind + body))
    color = 2 if channels == 3 else 6
    header = struct.pack(">IIBBBBB", width, height, 8, color, 0, 0, 0)
    raw = b"".join(bytes([kind]) + line for kind, line in rows)
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", header) + chunk(b"IDAT", zlib.compress(raw)) + chunk(b"IEND", b"")


class DecodePng(unittest.TestCase):
    def test_unfiltered_rgba_drops_alpha(self) -> None:
        image = websmoke.decode_png(_png(2, 1, 4, [(0, bytes([1, 2, 3, 255, 4, 5, 6, 255]))]))
        self.assertEqual((image.width, image.height), (2, 1))
        self.assertEqual(image.rgb, bytes([1, 2, 3, 4, 5, 6]))

    # Each filter predicts from neighbors; a row of +1 deltas under each filter must undo to known values.
    def test_every_filter_type_reconstructs(self) -> None:
        first = bytes([10, 20, 30, 40, 50, 60])
        rows = [(0, first), (1, bytes([1, 1, 1, 1, 1, 1])), (2, bytes([1, 1, 1, 1, 1, 1])), (3, bytes([1, 1, 1, 1, 1, 1])), (4, bytes([1, 1, 1, 1, 1, 1]))]
        image = websmoke.decode_png(_png(2, 5, 3, rows))
        self.assertEqual(image.rgb[0:6], first)
        # Sub: left neighbor (0 for the first pixel), so 1,1,1 then 2,2,2.
        self.assertEqual(image.rgb[6:12], bytes([1, 1, 1, 2, 2, 2]))
        # Up: the row above plus one.
        self.assertEqual(image.rgb[12:18], bytes([2, 2, 2, 3, 3, 3]))
        # Average: (left + up) // 2 plus one.
        self.assertEqual(image.rgb[18:24], bytes([2, 2, 2, 3, 3, 3]))
        # Paeth: picks up (the closest predictor here) plus one.
        self.assertEqual(image.rgb[24:30], bytes([3, 3, 3, 4, 4, 4]))

    def test_other_shapes_are_refused(self) -> None:
        with self.assertRaises(ValueError):
            websmoke.decode_png(b"GIF89a")


class Console(unittest.TestCase):
    def test_a_clean_console_with_the_window_passes(self) -> None:
        self.assertEqual(websmoke.console_reasons(["log: [Info] cs ./x.cs:1 " + websmoke.WINDOW_LINE + "1 created at 640x360"]), [])

    def test_errors_warnings_and_exceptions_fail_and_a_missing_window_is_named(self) -> None:
        reasons = websmoke.console_reasons(["error: [Error] boom", "warning: careful", "exception: RuntimeError: unreachable"])
        self.assertEqual(len(reasons), 4)


class Notice(unittest.TestCase):
    _FAILED = "error: [Error] rust ./src/rll/rust/render.rs:1 render init failed on demesne 0x1: adapter request ended with status 3: no WebGPU"

    def test_the_notice_with_only_the_render_init_failure_passes(self) -> None:
        self.assertEqual(websmoke.notice_reasons(["log: [Info] starting", self._FAILED], websmoke.NOTICE_DIAGNOSIS), [])

    def test_a_missing_or_other_notice_fails(self) -> None:
        self.assertEqual(len(websmoke.notice_reasons([self._FAILED], None)), 1)
        self.assertEqual(len(websmoke.notice_reasons([self._FAILED], "unknown")), 1)

    def test_other_errors_and_a_missing_failure_line_fail(self) -> None:
        reasons = websmoke.notice_reasons(["error: [Error] boom", "warning: careful"], websmoke.NOTICE_DIAGNOSIS)
        self.assertEqual(len(reasons), 3)


if __name__ == "__main__":
    unittest.main()
