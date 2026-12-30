"""Unit tests for the web page smoke's verdict pieces: the screenshot decoder, the console check, the window-geometry checks, and the canvas cut out of an Android screen."""

import struct
import unittest
import zlib

from lib import websmoke
from lib import windowsmoke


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


class StartNotice(unittest.TestCase):
    _RUNTIME = websmoke.Breakage("test-runtime", "runtime")
    _PROJECT = websmoke.Breakage("test-project", "project")
    _RUNTIME_LINE = "error: the .NET runtime failed to start: TypeError: test"
    _PROJECT_LINES = ["error: [buckminster:1] cs FrameLoopWeb.cs:39 the frame threw; stopping the frames: test", "error: the project failed: Error: test"]

    def test_one_notice_of_its_diagnosis_and_the_failures_line_pass(self) -> None:
        self.assertEqual(websmoke.start_notice_reasons(self._RUNTIME, ["error: MONO_WASM: test", self._RUNTIME_LINE], ["runtime"]), [])
        self.assertEqual(websmoke.start_notice_reasons(self._PROJECT, self._PROJECT_LINES, ["project"]), [])

    def test_any_other_notices_fail(self) -> None:
        for shown in ([], ["project"], ["runtime", "runtime"]):
            self.assertEqual(len(websmoke.start_notice_reasons(self._RUNTIME, [self._RUNTIME_LINE], shown)), 1)

    def test_a_missing_line_and_a_projects_other_errors_fail(self) -> None:
        self.assertEqual(len(websmoke.start_notice_reasons(self._RUNTIME, [], ["runtime"])), 1)
        self.assertEqual(len(websmoke.start_notice_reasons(self._PROJECT, [*self._PROJECT_LINES, "exception: test"], ["project"])), 1)

    def test_a_game_that_must_run_passes_only_running_with_no_notice(self) -> None:
        stray = websmoke.Breakage("test-stray", None)
        running = [self._RUNTIME_LINE, f"log: {websmoke.WINDOW_LINE}1"]
        self.assertEqual(websmoke.start_notice_reasons(stray, running, []), [])
        self.assertEqual(websmoke.start_notice_reasons(stray, running, ["unknown"]), [])
        self.assertEqual(len(websmoke.start_notice_reasons(stray, running, ["runtime"])), 1)
        self.assertEqual(len(websmoke.start_notice_reasons(stray, [self._RUNTIME_LINE], [])), 1)

    def test_only_a_page_that_needs_isolation_is_broken_by_its_absence(self) -> None:
        self.assertEqual([breakage.name for breakage in websmoke.breakages(True) if breakage.unisolated], ["unisolated"])
        self.assertFalse(any(breakage.unisolated for breakage in websmoke.breakages(False)))

    def test_a_line_of_its_own_stands_in_for_the_failures(self) -> None:
        undecided = websmoke.Breakage("test-undecided", None, logged="warning: test")
        window = f"log: {websmoke.WINDOW_LINE}1"
        self.assertEqual(websmoke.start_notice_reasons(undecided, ["warning: test, and why", window], []), [])
        self.assertEqual(len(websmoke.start_notice_reasons(undecided, [self._RUNTIME_LINE, window], [])), 1)


class Resize(unittest.TestCase):
    def test_a_window_and_viewport_at_the_size_asked_for_meet_it(self) -> None:
        self.assertIsNone(websmoke.resize_shortfall((1100, 600), websmoke.Geometry(0, 0, 1100, 600), 550, 2))

    def test_a_page_still_at_its_launch_size_falls_short(self) -> None:
        # The X window took the resize, the page hasn't caught up: its viewport is still the launch window's.
        self.assertIsNotNone(websmoke.resize_shortfall((1100, 600), websmoke.Geometry(0, 0, 1100, 600), 1024, 2))

    def test_a_window_the_browser_widened_back_falls_short(self) -> None:
        # Firefox asked for 640 resizes its window back to 1000.
        self.assertIsNotNone(websmoke.resize_shortfall((640, 560), websmoke.Geometry(0, 0, 1000, 560), 500, 2))

    def test_content_wider_than_its_window_falls_short(self) -> None:
        # Firefox asked for 900 takes it at the X level, but lays its content out at 1000.
        self.assertIsNotNone(websmoke.resize_shortfall((900, 560), websmoke.Geometry(0, 0, 900, 560), 500, 2))

    def test_the_sizes_fit_the_smokes_screen_and_clear_firefoxs_narrowest(self) -> None:
        for size in (websmoke.FIRST_SIZE, websmoke.RESIZED_SIZE):
            self.assertLessEqual(size[0], websmoke.SCREEN[0])
            self.assertLessEqual(size[1], websmoke.SCREEN[1])
            self.assertGreater(size[0], websmoke.FIREFOX_NARROWEST_CSS * websmoke.DEVICE_SCALE)


class Geometry(unittest.TestCase):
    def test_xdotools_shell_output_parses(self) -> None:
        self.assertEqual(websmoke.parse_geometry("WINDOW=2097156\nX=0\nY=0\nWIDTH=1100\nHEIGHT=600\nSCREEN=0\n"), websmoke.Geometry(0, 0, 1100, 600))

    def test_anything_else_is_refused(self) -> None:
        with self.assertRaises(ValueError):
            websmoke.parse_geometry("Window 2097156\n  Geometry: 1100x600\n")

    def test_the_leave_point_is_on_the_screen_and_off_the_window_at_every_size(self) -> None:
        sizes = ((1100, 600), (1200, 700))
        for x, y in ((0, 0), (30, 200)):
            point = websmoke.leave_point(x, y, sizes, (1280, 1024))
            assert point is not None
            self.assertTrue(0 <= point[0] < 1280 and 0 <= point[1] < 1024)
            for width, height in sizes:
                self.assertFalse(x <= point[0] < x + width and y <= point[1] < y + height, (x, y, width, height))

    def test_the_smokes_window_has_room_below_it(self) -> None:
        self.assertIsNotNone(websmoke.leave_point(0, 0, (websmoke.FIRST_SIZE, websmoke.RESIZED_SIZE), websmoke.SCREEN))

    def test_a_window_reaching_the_screens_bottom_leaves_no_point(self) -> None:
        self.assertIsNone(websmoke.leave_point(0, 324, ((1100, 600), (1200, 700)), (1280, 1024)))

    def test_the_viewport_is_the_windows_bottom_below_its_toolbars_across_its_width(self) -> None:
        window = websmoke.Geometry(10, 20, 1100, 600)
        # A 157 CSS pixel viewport at scale 2 is the window's bottom 314 pixels: y 306 to 620, x 10 to 1110, half-open.
        for point in ((10, 306), (1109, 619), (560, 500)):
            self.assertTrue(websmoke.viewport_contains(window, 157.0, 2.0, point), point)
        for point in ((560, 305), (560, 620), (9, 500), (1110, 500)):
            self.assertFalse(websmoke.viewport_contains(window, 157.0, 2.0, point), point)


class AndroidCanvas(unittest.TestCase):
    _SIZE = (4, 20)

    def _screen(self, canvas: tuple[int, int, int], rows: int) -> windowsmoke.Image:
        """A 4 wide screen: 5 rows of toolbar, 3 of its hairline, `rows` rows of `canvas` with a black one last but one right of the edge, and 6 rows of the bar below."""
        body = [bytes(canvas) * 4 for _ in range(rows)]
        if rows > 1:
            body[-2] = bytes(canvas) + bytes(9)
        return windowsmoke.Image(4, 5 + 3 + rows + 6, bytes((250, 250, 250)) * 20 + bytes((227, 226, 233)) * 12 + b"".join(body) + bytes((232, 231, 239)) * 24)

    def test_it_is_cut_out_by_its_bottom_edge_with_the_hairline_over_it_cleared(self) -> None:
        clear = windowsmoke.clear_color_srgb()
        canvas, reasons = websmoke.android_canvas(self._screen(clear, 17), self._SIZE)
        assert canvas is not None, reasons
        self.assertEqual((canvas.width, canvas.height, len(canvas.rgb)), (4, 20, 4 * 20 * 3))
        self.assertEqual([canvas.pixel(0, y) for y in range(20)], [clear] * 20)
        self.assertEqual(canvas.pixel(3, 18), (0, 0, 0))

    def test_a_canvas_that_never_drew_or_another_width_is_not_there(self) -> None:
        clear = windowsmoke.clear_color_srgb()
        for screen, size in ((self._screen((0, 0, 0), 17), self._SIZE), (self._screen(clear, 2), self._SIZE), (self._screen(clear, 17), (5, 20))):
            canvas, reasons = websmoke.android_canvas(screen, size)
            self.assertIsNone(canvas)
            self.assertTrue(reasons)


if __name__ == "__main__":
    unittest.main()
