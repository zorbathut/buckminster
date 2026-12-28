"""Unit tests for the windowed smoke's pure parts: the line matcher, the PPM parser, the color check and the judge."""

import unittest
from collections.abc import Callable

from lib import windowsmoke

# Host-desktop's softbuffer fallback fill (platform.rs CLEAR_COLOR).
_SLATE = (0x20, 0x24, 0x30)


def _demo_line(tail: str) -> str:
    return f"[Info] cs ./ModuleDemoWindowed.cs:37 ModuleDemoWindowed: {tail}"


def _concrete(pattern: str) -> str:
    # The live host prints a value wherever a step leaves modifiers unasserted (`modifiers=*`).
    return pattern.replace("modifiers=*", "modifiers=None")


def _clean_stdout(extra_tails: list[str] | None = None) -> str:
    tails = [_concrete(pattern) for pattern in windowsmoke.expected_events(windowsmoke.STEPS)]
    lines = [_demo_line("window 1 created at 640x360")]
    lines += [_demo_line(tail) for tail in (extra_tails or []) + tails]
    lines += [_demo_line("shutting down"), "BUCKMINSTER-EXIT ticks=190"]
    return "\n".join(lines) + "\n"


def _solid(width: int, height: int, color: tuple[int, int, int]) -> windowsmoke.Image:
    return windowsmoke.Image(width, height, bytes(color) * (width * height))


def _checker(rgb: bytearray, width: int, pixel: Callable[[int, int], tuple[int, int, int]]) -> None:
    """Paints the demo's pixel checker's square with `pixel(x, y)`."""
    height = len(rgb) // 3 // width
    end = windowsmoke.PIXEL_CHECKER_ORIGIN + windowsmoke.PIXEL_CHECKER_SIZE
    for y in range(height - end, height - windowsmoke.PIXEL_CHECKER_ORIGIN):
        for x in range(windowsmoke.PIXEL_CHECKER_ORIGIN, end):
            at = (y * width + x) * 3
            rgb[at:at + 3] = bytes(pixel(x, y))


def _alternating(x: int, y: int) -> tuple[int, int, int]:
    return (255, 255, 255) if (x + y) % 2 == 0 else (0, 0, 0)


def _framed(width: int, height: int, clear: tuple[int, int, int], ring: bool = True, checker: Callable[[int, int], tuple[int, int, int]] = _alternating) -> windowsmoke.Image:
    """The clear color with black pixels standing in for the demo's content: one at the center for the cube, and one on the ring for the quads, unless `ring` is false; and the pixel checker painted by `checker`."""
    rgb = bytearray(bytes(clear) * (width * height))
    marks = [(width // 2, height // 2)] + ([windowsmoke.ring_points(width, height)[0]] if ring else [])
    for x, y in marks:
        at = (y * width + x) * 3
        rgb[at:at + 3] = bytes(3)
    _checker(rgb, width, checker)
    return windowsmoke.Image(width, height, bytes(rgb))


def _painted(image: windowsmoke.Image, x: int, y: int) -> windowsmoke.Image:
    """`image` with one pixel red."""
    rgb = bytearray(image.rgb)
    at = (y * image.width + x) * 3
    rgb[at:at + 3] = bytes([255, 0, 0])
    return windowsmoke.Image(image.width, image.height, bytes(rgb))


class Judge(unittest.TestCase):
    def test_a_clean_run_passes_whatever_its_tick_count(self) -> None:
        for ticks in ("1", "190", "4000"):
            self.assertEqual(windowsmoke.judge(0, _clean_stdout().replace("ticks=190", f"ticks={ticks}"), "", windowsmoke.STEPS), [])

    def test_extra_focus_and_resize_lines_are_allowed(self) -> None:
        self.assertEqual(windowsmoke.judge(0, _clean_stdout(["focus lost", "resized to 640x360"]), "", windowsmoke.STEPS), [])

    def test_a_missing_line_fails(self) -> None:
        stdout = _clean_stdout().replace(_demo_line("key KeyB up char=b modifiers=Control") + "\n", "")
        self.assertEqual(len(windowsmoke.judge(0, stdout, "", windowsmoke.STEPS)), 1)

    def test_key_and_text_lines_out_of_order_fail(self) -> None:
        down = _demo_line("key KeyA down char=a modifiers=None")
        text = _demo_line("text Typed 'a'")
        stdout = _clean_stdout().replace(f"{down}\n{text}", f"{text}\n{down}", 1)
        self.assertEqual(len(windowsmoke.judge(0, stdout, "", windowsmoke.STEPS)), 1)

    def test_a_missing_text_line_fails(self) -> None:
        stdout = _clean_stdout().replace(_demo_line("text Typed 'A'") + "\n", "")
        self.assertEqual(len(windowsmoke.judge(0, stdout, "", windowsmoke.STEPS)), 1)

    def test_an_extra_key_line_fails(self) -> None:
        self.assertEqual(len(windowsmoke.judge(0, _clean_stdout(["key KeyZ down modifiers=None"]), "", windowsmoke.STEPS)), 1)

    def test_a_wrong_modifier_set_fails(self) -> None:
        stdout = _clean_stdout().replace("key KeyA down char=a modifiers=Shift", "key KeyA down char=a modifiers=None")
        self.assertEqual(len(windowsmoke.judge(0, stdout, "", windowsmoke.STEPS)), 1)

    def test_stderr_fails(self) -> None:
        self.assertEqual(len(windowsmoke.judge(0, _clean_stdout(), "[buckminster:2] warning\n", windowsmoke.STEPS)), 1)

    def test_a_missing_or_inexact_sentinel_fails(self) -> None:
        stdout = _clean_stdout()
        self.assertEqual(len(windowsmoke.judge(0, stdout.replace("ticks=190", "ticks="), "", windowsmoke.STEPS)), 1)
        self.assertEqual(len(windowsmoke.judge(0, stdout.replace("BUCKMINSTER", "prefix BUCKMINSTER"), "", windowsmoke.STEPS)), 1)

    def test_the_output_verdict_skips_exit_and_sentinel(self) -> None:
        stdout = _clean_stdout().replace("BUCKMINSTER-EXIT ticks=190", "")
        self.assertEqual(windowsmoke.judge_output(stdout, "", windowsmoke.STEPS), [])
        self.assertEqual(len(windowsmoke.judge_output(stdout, "boom\n", windowsmoke.STEPS)), 1)

    def test_every_reason_is_reported_and_each_reads_differently(self) -> None:
        reasons = windowsmoke.judge(3, "", "boom\n", windowsmoke.STEPS)
        self.assertEqual(len(reasons), 4)
        self.assertEqual(len(set(reasons)), 4)


class MatchEvents(unittest.TestCase):
    def test_progress_counts_the_expectations_met_so_far(self) -> None:
        expected = ["focus gained", "key KeyA down modifiers=None"]
        self.assertEqual(windowsmoke.match_events(["focus lost", "focus gained"], expected), (1, None))
        self.assertEqual(windowsmoke.match_events(["focus gained", "key KeyA down modifiers=None"], expected), (2, None))

    def test_an_unasserted_modifier_set_matches_any(self) -> None:
        self.assertEqual(windowsmoke.match_events(["key ShiftLeft down modifiers=Shift, Control"], ["key ShiftLeft down modifiers=*"]), (1, None))

    def test_a_contradicting_key_line_breaks_off_matching(self) -> None:
        matched, broke = windowsmoke.match_events(["key KeyB down modifiers=None"], ["key KeyA down modifiers=None"])
        self.assertEqual(matched, 0)
        self.assertIsNotNone(broke)

    def test_a_doubled_mouse_line_breaks_off_matching(self) -> None:
        wheel = "mouse wheel 0,1 at 201,123 modifiers=None"
        matched, broke = windowsmoke.match_events([wheel, wheel], [wheel, "mouse outside"])
        self.assertEqual(matched, 1)
        self.assertIsNotNone(broke)

    def test_only_the_demos_key_mouse_focus_and_resize_tails_are_events(self) -> None:
        stdout = "\n".join([_demo_line("window 1 created at 640x360"), _demo_line("focus gained"), _demo_line("mouse inside"), "[Info] key KeyA down from elsewhere", _demo_line("shutting down")])
        self.assertEqual(windowsmoke.demo_events(stdout), ["focus gained", "mouse inside"])


class Ppm(unittest.TestCase):
    def test_an_8_bit_ppm_parses_to_its_pixels(self) -> None:
        image = windowsmoke.parse_ppm(b"P6\n# comment\n2 1\n255\n" + bytes([1, 2, 3, 4, 5, 6]))
        self.assertEqual((image.width, image.height), (2, 1))
        self.assertEqual(image.pixel(1, 0), (4, 5, 6))

    def test_samples_that_start_with_a_whitespace_byte_survive(self) -> None:
        image = windowsmoke.parse_ppm(b"P6 1 1 255\n" + bytes([10, 32, 9]))
        self.assertEqual(image.pixel(0, 0), (10, 32, 9))

    def test_a_16_bit_ppm_is_refused(self) -> None:
        with self.assertRaises(ValueError):
            windowsmoke.parse_ppm(b"P6\n1 1\n65535\n" + bytes(6))

    def test_a_short_or_foreign_ppm_is_refused(self) -> None:
        with self.assertRaises(ValueError):
            windowsmoke.parse_ppm(b"P6\n2 2\n255\n" + bytes(3))
        with self.assertRaises(ValueError):
            windowsmoke.parse_ppm(b"P3\n1 1\n255\n0 0 0\n")


class Shot(unittest.TestCase):
    def test_the_clear_color_is_the_srgb_encoding_of_the_demos_linear_color(self) -> None:
        # Measured from a lavapipe screenshot of the demo.
        self.assertEqual(windowsmoke.clear_color_srgb(), (0x89, 0xC4, 0xA0))

    def test_the_clear_color_around_a_drawn_center_passes_within_tolerance(self) -> None:
        red, green, blue = windowsmoke.clear_color_srgb()
        self.assertEqual(windowsmoke.shot_reasons(_framed(300, 200, (red + windowsmoke.COLOR_TOLERANCE, green, blue)), (300, 200)), [])

    def test_a_slate_or_black_window_fails(self) -> None:
        self.assertGreaterEqual(len(windowsmoke.shot_reasons(_solid(300, 200, _SLATE), (300, 200))), 1)
        self.assertGreaterEqual(len(windowsmoke.shot_reasons(_solid(300, 200, (0, 0, 0)), (300, 200))), 1)

    def test_a_frame_without_the_ring_fails(self) -> None:
        reasons = windowsmoke.shot_reasons(_framed(300, 200, windowsmoke.clear_color_srgb(), ring=False), (300, 200))
        self.assertEqual(len(reasons), 1)
        self.assertIn("ring", reasons[0])

    def test_a_clear_window_without_the_content_fails(self) -> None:
        reasons = windowsmoke.shot_reasons(_solid(300, 200, windowsmoke.clear_color_srgb()), (300, 200))
        self.assertEqual(len(reasons), 3, "neither the pixel checker, nor the cube at the center, nor the quads on the ring")
        self.assertIn("checker", reasons[0])
        self.assertIn("center", reasons[1])
        self.assertIn("ring", reasons[2])

    def test_a_resampled_pixel_checker_fails(self) -> None:
        # A fractional scale blends neighbors into grays; a whole one doubles pixels.
        gray = windowsmoke.shot_reasons(_framed(300, 200, windowsmoke.clear_color_srgb(), checker=lambda x, y: (128, 128, 128) if x == 15 else _alternating(x, y)), (300, 200))
        doubled = windowsmoke.shot_reasons(_framed(300, 200, windowsmoke.clear_color_srgb(), checker=lambda x, y: _alternating(x // 2, y // 2)), (300, 200))
        self.assertEqual((len(gray), len(doubled)), (1, 1))
        self.assertIn("neither black nor white", gray[0])
        self.assertIn("alternate", doubled[0])

    def test_a_black_region_beyond_the_old_size_fails(self) -> None:
        image = _framed(800, 450, windowsmoke.clear_color_srgb())
        rows = [image.rgb[y * 2400:y * 2400 + 1920] + bytes(3) * 160 for y in range(450)]
        self.assertEqual(len(windowsmoke.shot_reasons(windowsmoke.Image(800, 450, b"".join(rows)), (800, 450))), 1)

    def test_what_the_display_covers_is_passed_over_and_nothing_beside_it(self) -> None:
        image = _framed(300, 200, windowsmoke.clear_color_srgb())
        rgb = bytearray(image.rgb)
        rgb[(5 * 300 + 100) * 3:(5 * 300 + 110) * 3] = bytes(30)
        cut = windowsmoke.Image(300, 200, bytes(rgb))
        self.assertEqual(windowsmoke.shot_reasons(cut, (300, 200), [(100, 5, 110, 6)]), [])
        self.assertEqual(len(windowsmoke.shot_reasons(cut, (300, 200), [(100, 5, 109, 6)])), 1)
        # Each area is passed over by itself.
        self.assertEqual(windowsmoke.shot_reasons(cut, (300, 200), [(100, 5, 104, 6), (104, 5, 110, 6)]), [])

    def test_the_content_is_what_two_shots_are_compared_by_and_not_the_margin(self) -> None:
        image = _framed(300, 200, windowsmoke.clear_color_srgb())
        # The content's box is a tenth in from each edge, less a pixel.
        for x, y in ((27, 100), (273, 100), (150, 17), (150, 183)):
            self.assertEqual(windowsmoke.content(_painted(image, x, y)), windowsmoke.content(image), f"({x}, {y}) is margin")
        for x, y in ((30, 100), (269, 100), (150, 20), (150, 179)):
            self.assertNotEqual(windowsmoke.content(_painted(image, x, y)), windowsmoke.content(image), f"({x}, {y}) is content")

    def test_a_wrong_size_fails(self) -> None:
        self.assertEqual(len(windowsmoke.shot_reasons(_framed(640, 360, windowsmoke.clear_color_srgb()), (800, 450))), 1)


class LostReleases(unittest.TestCase):
    def test_only_the_command_chord_differs_where_releases_under_command_are_lost(self) -> None:
        # The one divergence the hosts keep: K's release comes cancelled as Command comes up, in place of its own.
        losing = [pattern for step in windowsmoke.KEY_STEPS for pattern in step.expected(True)]
        kept = [pattern for step in windowsmoke.KEY_STEPS for pattern in step.expected(False)]
        self.assertEqual(kept, windowsmoke.expected_events(windowsmoke.KEY_STEPS))
        self.assertEqual([line for line in kept if line not in losing], ["key KeyK up char=k modifiers=Meta"])
        self.assertEqual(len(losing), len(kept))
        self.assertLess(losing.index("key KeyK up (cancelled) char=k modifiers=None"), losing.index("key MetaLeft up modifiers=None"))


if __name__ == "__main__":
    unittest.main()
