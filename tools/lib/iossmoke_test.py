"""Unit tests for what the simulator smoke makes of the demo's screenshots around its trip to the background, with a stand-in for the device and the app."""

import contextlib
import io
import tempfile
import unittest
import unittest.mock

from lib import iossmoke
from lib import simulator
from lib import websmoke
from lib import windowsmoke

# iOS's home indicator in a screenshot of a run (left, top, right, bottom), partway through its fade.
_BAR = (387, 2583, 819, 2598)
_BAR_COLOR = (0x80, 0xB6, 0x95)


def _shot(content: int, bar: bool) -> windowsmoke.Image:
    """The demo on the device's screen, its content one flat gray, `content`, with iOS 27's square in the corner, and iOS's bar over it or not."""
    width, height = simulator.SCREEN
    rgb = bytearray(bytes(windowsmoke.clear_color_srgb()) * (width * height))

    def fill(left: int, top: int, right: int, bottom: int, color: tuple[int, int, int]) -> None:
        for y in range(top, bottom):
            rgb[(y * width + left) * 3:(y * width + right) * 3] = bytes(color) * (right - left)

    fill(width // 5, height // 5, width - width // 5, height - height // 5, (content, content, content))
    ring_x, ring_y = windowsmoke.ring_points(width, height)[0]
    fill(ring_x, ring_y, ring_x + 1, ring_y + 1, (content, content, content))
    origin, size = windowsmoke.PIXEL_CHECKER_ORIGIN, windowsmoke.PIXEL_CHECKER_SIZE
    for y in range(height - origin - size, height - origin):
        for x in range(origin, origin + size):
            fill(x, y, x + 1, y + 1, (255, 255, 255) if (x + y) % 2 == 0 else (0, 0, 0))
    fill(0, 0, 3, 3, (0, 0, 0))
    if bar:
        fill(*_BAR, _BAR_COLOR)
    return windowsmoke.Image(width, height, bytes(rgb))


def _resampled(shot: windowsmoke.Image) -> windowsmoke.Image:
    """`shot` as iOS shows it at the end of its zoom into the app: right but for the checker of single pixels, blurred to gray."""
    rgb = bytearray(shot.rgb)
    origin, size = windowsmoke.PIXEL_CHECKER_ORIGIN, windowsmoke.PIXEL_CHECKER_SIZE
    for y in range(shot.height - origin - size, shot.height - origin):
        rgb[(y * shot.width + origin) * 3:(y * shot.width + origin + size) * 3] = bytes((0xA4, 0xA4, 0xA4)) * size
    return windowsmoke.Image(shot.width, shot.height, bytes(rgb))


# iOS's Settings, as far as the smoke can tell it from the demo.
_OTHER_APP = windowsmoke.Image(*simulator.SCREEN, bytes((0xF2, 0xF2, 0xF7)) * (simulator.SCREEN[0] * simulator.SCREEN[1]))


def _drive(shots: list[windowsmoke.Image], shot_time: float = 0.0, judging_time: float = 0.0) -> list[str]:
    """What drive_window reports of a demo that logs all it should and whose screenshots are `shots`, in order, each taking `shot_time` seconds and `judging_time` more to judge, the only time that passes."""
    now = 0.0
    device = unittest.mock.create_autospec(simulator.Simulator, instance=True)
    taken = iter(range(len(shots)))

    def screenshot(path: str) -> None:
        nonlocal now
        now += shot_time
        # The file holds which shot it is, for decode_png's stand-in.
        with open(path, "w", encoding="utf-8") as handle:
            handle.write(str(next(taken)))

    def decoded(data: bytes) -> windowsmoke.Image:
        nonlocal now
        now += judging_time
        return shots[int(data)]

    device.screenshot.side_effect = screenshot
    events = [*iossmoke.LEAVING, *iossmoke.RETURNING]
    app = unittest.mock.create_autospec(simulator.RunningApp, instance=True)
    app.running.return_value = True
    logs = [[], events[:len(iossmoke.LEAVING)], events]
    app.stdout.side_effect = ["\n".join(f"[Info] ModuleDemoWindowed: {event}" for event in log) for log in logs]
    with tempfile.TemporaryDirectory() as output_dir, unittest.mock.patch.object(iossmoke, "time") as clock, unittest.mock.patch.object(websmoke, "decode_png", decoded):
        clock.monotonic.side_effect = lambda: now
        return iossmoke.drive_window(device, "app", output_dir, app)


class DriveWindow(unittest.TestCase):
    def test_a_demo_that_draws_on_passes_with_the_home_indicator_still_fading(self) -> None:
        self.assertEqual(_drive([_shot(10, False), _shot(20, True), _shot(30, False)]), [])

    def test_a_frozen_demo_fails_though_the_home_indicator_fades_over_it(self) -> None:
        reasons = _drive([_shot(10, False), _shot(20, True), _shot(20, False)])
        self.assertEqual(len(reasons), 1)
        self.assertIn("no new frames", reasons[0])

    def test_a_frame_still_settling_after_the_return_is_waited_out_and_said_so(self) -> None:
        with contextlib.redirect_stdout(io.StringIO()) as printed:
            self.assertEqual(_drive([_shot(10, False), _OTHER_APP, _resampled(_shot(20, False)), _shot(30, False), _shot(40, False)]), [])
        lines = printed.getvalue().splitlines()
        self.assertEqual(len(lines), 2)
        self.assertIn("#F2F2F7", lines[0])
        self.assertIn("resampled", lines[1])

    def test_a_demo_that_freezes_once_settled_fails(self) -> None:
        with contextlib.redirect_stdout(io.StringIO()):
            reasons = _drive([_shot(10, False), _resampled(_shot(20, False)), _shot(30, False), _shot(30, False)])
        self.assertEqual(len(reasons), 1)
        self.assertIn("no new frames", reasons[0])

    def test_a_frame_that_never_settles_fails_for_what_it_last_showed(self) -> None:
        with contextlib.redirect_stdout(io.StringIO()):
            reasons = _drive([_shot(10, False), _OTHER_APP, _OTHER_APP, _OTHER_APP, _resampled(_shot(20, False)), _shot(30, False), _shot(40, False)], shot_time=iossmoke.SETTLE * 0.4)
        self.assertEqual(len(reasons), 1)
        self.assertIn("resampled", reasons[0])

    def test_a_machine_slow_to_judge_a_frame_still_takes_another(self) -> None:
        with contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(_drive([_shot(10, False), _OTHER_APP, _shot(20, False), _shot(30, False)], judging_time=iossmoke.SETTLE * 1.5), [])

    def test_the_first_frame_is_not_waited_for(self) -> None:
        reasons = _drive([_resampled(_shot(10, False)), _shot(20, False), _shot(30, False)])
        self.assertEqual(len(reasons), 1)
        self.assertIn("resampled", reasons[0])
