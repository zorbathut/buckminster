"""The windowed desktop smoke: the real desktop host on an owned Xvfb display with lavapipe, driven by xdotool through the step table below, judged from the demo's log lines and from screenshots. Linux/X11 only, in an X session of its own (xsession); the pure parts (line matcher, PPM parser, color check, judge) are pinned by windowsmoke_test.py."""

import fnmatch
import glob
import math
import os
import subprocess
import tempfile
import time
from collections.abc import Callable, Sequence
from dataclasses import dataclass

from lib import desktopsmoke
from lib import smokeinput
from lib import timing
from lib import xsession

# The demo's clear color, linear: ModuleDemoSurface.cs's ClearRed/ClearGreen/ClearBlue. The first-frame shot pins the two together, since a mismatch fails the smoke.
CLEAR_COLOR_LINEAR = (0.25, 0.55, 0.35)

# The half-extent in normalized device coordinates the demo's content keeps inside (ModuleDemoSurface.cs): outside the box it spans, the window is clear color, and its center is covered.
CONTENT_EXTENT = 0.8

# The radius of the demo's ring of quads (ModuleDemoSurface.cs's QuadRingRadius), in normalized device coordinates of the window's shorter side: the ring is round in pixels, its radius 0.6 of half the shorter side.
RING_RADIUS = 0.6


# The demo's checker of single device pixels (ModuleDemoSurface.cs's PixelCheckerOrigin and PixelCheckerSize): a square of this many pixels, this far from the window's bottom-left corner in both directions, inside the margin the content leaves.
PIXEL_CHECKER_ORIGIN = 8
PIXEL_CHECKER_SIZE = 16

# The display scale the windowed smoke runs the desktop host at (winit's WINIT_X11_SCALE_FACTOR), so the demo's logical window size and its reported scale differ from its pixels.
DESKTOP_SCALE = 1.5

# The demo's 640x360 logical window in device pixels at DESKTOP_SCALE.
DEMO_SIZE = (960, 540)


def ring_points(width: int, height: int) -> list[tuple[int, int]]:
    """Pixels on the circle the demo's quads are centered on, one per degree."""
    radius = RING_RADIUS * min(width, height) / 2
    return [(int(width / 2 + radius * math.cos(math.radians(degree))), int(height / 2 - radius * math.sin(math.radians(degree)))) for degree in range(360)]

# Per channel, in 8-bit sRGB: room for a rasterizer's rounding, far short of host-desktop's slate fallback or black.
COLOR_TOLERANCE = 3

_DEMO_MARKER = "ModuleDemoWindowed: "
_DUMP_PREFIX = "windowed-smoke-"

_STEP_TIMEOUT = 30.0
_EXIT_TIMEOUT = 30.0


@dataclass(frozen=True)
class Step:
    """One driver action and what it must produce. `action` is None for none; `expect` holds structured log tails as fnmatch patterns, in order; `shot`, when set, is the size the window must then show entirely in the clear color. `expect_losing` replaces `expect` on a platform that loses the release of a key let go under Command (macOS browsers), where the engine releases it as Command comes up (buckminster_windowing::keys): the one divergence the hosts keep, so it is spelled out rather than wildcarded."""
    action: smokeinput.Action | None
    expect: list[str]
    shot: tuple[int, int] | None
    expect_losing: list[str] | None = None

    def expected(self, loses_releases_under_command: bool) -> list[str]:
        return self.expect_losing if loses_releases_under_command and self.expect_losing is not None else self.expect


def _tap(code: str) -> smokeinput.Key:
    return smokeinput.Key(code, smokeinput.Motion.TAP)


def _down(code: str) -> smokeinput.Key:
    return smokeinput.Key(code, smokeinput.Motion.DOWN)


def _up(code: str) -> smokeinput.Key:
    return smokeinput.Key(code, smokeinput.Motion.UP)


def _click(button: smokeinput.Button) -> smokeinput.MouseButton:
    return smokeinput.MouseButton(button, smokeinput.Motion.TAP)


_LEFT, _MIDDLE, _RIGHT = smokeinput.Button.LEFT, smokeinput.Button.MIDDLE, smokeinput.Button.RIGHT

# Both Shifts held at once: releasing one keeps Shift. Safaridriver hangs on a second key of a modifier held, so the Safari page smoke leaves these out of KEY_STEPS.
BOTH_SHIFTS_STEPS = [
    Step(_down("ShiftLeft"), ["key ShiftLeft down modifiers=Shift"], None),
    Step(_down("ShiftRight"), ["key ShiftRight down modifiers=Shift"], None),
    Step(_up("ShiftLeft"), ["key ShiftLeft up modifiers=Shift"], None),
    Step(_up("ShiftRight"), ["key ShiftRight up modifiers=None"], None),
]

# The key steps, shared with the web page smoke (websmoke), which drives the same keys into a browser: the hosts must agree on what a key reports.
KEY_STEPS = [
    # A key's text follows its press; Control makes a shortcut, which types nothing, and the character stays the key's own.
    Step(_tap("KeyA"), ["key KeyA down char=a modifiers=None", "text Typed 'a'", "key KeyA up char=a modifiers=None"], None),
    Step(_down("ShiftLeft"), ["key ShiftLeft down modifiers=Shift"], None),
    Step(_tap("KeyA"), ["key KeyA down char=a modifiers=Shift", "text Typed 'A'", "key KeyA up char=a modifiers=Shift"], None),
    Step(_up("ShiftLeft"), ["key ShiftLeft up modifiers=None"], None),
    Step(_down("ControlLeft"), ["key ControlLeft down modifiers=Control"], None),
    Step(_tap("KeyB"), ["key KeyB down char=b modifiers=Control", "key KeyB up char=b modifiers=Control"], None),
    Step(_up("ControlLeft"), ["key ControlLeft up modifiers=None"], None),
    *BOTH_SHIFTS_STEPS,
    Step(_down("ShiftLeft"), ["key ShiftLeft down modifiers=Shift"], None),
    Step(_down("AltLeft"), ["key AltLeft down modifiers=Shift, Alt"], None),
    Step(_up("AltLeft"), ["key AltLeft up modifiers=Shift"], None),
    Step(_up("ShiftLeft"), ["key ShiftLeft up modifiers=None"], None),
    # Command (Super on X) held around a key, as Cmd+S saves.
    Step(_down("MetaLeft"), ["key MetaLeft down modifiers=Meta"], None),
    Step(_tap("KeyK"), ["key KeyK down char=k modifiers=Meta", "key KeyK up char=k modifiers=Meta"], None, ["key KeyK down char=k modifiers=Meta"]),
    Step(_up("MetaLeft"), ["key MetaLeft up modifiers=None"], None, ["key KeyK up (cancelled) char=k modifiers=None", "key MetaLeft up modifiers=None"]),
    # A key held across a Command tap is released, cancelled, as Command comes up, since macOS browsers lose the release of a key let go under Command; its real release pairs with nothing. One burst, as a key held across awaited steps would auto-repeat.
    Step(smokeinput.Burst((_down("KeyK"), _tap("MetaLeft"), _up("KeyK"))), ["key KeyK down char=k modifiers=None", "text Typed 'k'", "key MetaLeft down modifiers=Meta", "key KeyK up (cancelled) char=k modifiers=None", "key MetaLeft up modifiers=None"], None),
]

# The mouse steps, shared with the web page smoke like KEY_STEPS. Moves are in the window's device pixels from its client-area corner, which the web smoke translates to the screen (smokeinput.XdotoolTarget.origin), so the hosts must agree on positions too; the first step only enters the window, since the web smoke uses that move to learn where the canvas is on the screen. MOUSE_LEAVE is a screen point outside the desktop demo's window, which the web smoke swaps for one outside the browser's on its own screen.
MOUSE_LEAVE = (1000, 740)
MOUSE_STEPS = [
    Step(smokeinput.MouseMove(60, 40), ["mouse inside"], None),
    Step(smokeinput.MouseMove(100, 50), [], None),
    Step(_click(_LEFT), ["mouse Left down at 100,50 modifiers=None", "mouse Left up at 100,50 modifiers=None"], None),
    Step(_click(_RIGHT), ["mouse Right down at 100,50 modifiers=None", "mouse Right up at 100,50 modifiers=None"], None),
    Step(_click(_MIDDLE), ["mouse Middle down at 100,50 modifiers=None", "mouse Middle up at 100,50 modifiers=None"], None),
    Step(_click(smokeinput.Button.BACK), ["mouse Back down at 100,50 modifiers=None", "mouse Back up at 100,50 modifiers=None"], None),
    Step(_click(smokeinput.Button.FORWARD), ["mouse Forward down at 100,50 modifiers=None", "mouse Forward up at 100,50 modifiers=None"], None),
    Step(smokeinput.MouseMove(201, 123), [], None),
    Step(_down("ShiftLeft"), ["key ShiftLeft down modifiers=Shift"], None),
    Step(_click(_LEFT), ["mouse Left down at 201,123 modifiers=Shift", "mouse Left up at 201,123 modifiers=Shift"], None),
    Step(_up("ShiftLeft"), ["key ShiftLeft up modifiers=None"], None),
    # A chord: the right button goes down and up while the left is held.
    Step(smokeinput.MouseButton(_LEFT, smokeinput.Motion.DOWN), ["mouse Left down at 201,123 modifiers=None"], None),
    Step(_click(_RIGHT), ["mouse Right down at 201,123 modifiers=None", "mouse Right up at 201,123 modifiers=None"], None),
    Step(smokeinput.MouseButton(_LEFT, smokeinput.Motion.UP), ["mouse Left up at 201,123 modifiers=None"], None),
    Step(smokeinput.Wheel(0, 1), ["mouse wheel 0,1 at 201,123 modifiers=None"], None),
    Step(smokeinput.Wheel(0, -1), ["mouse wheel 0,-1 at 201,123 modifiers=None"], None),
    Step(smokeinput.Wheel(-1, 0), ["mouse wheel -1,0 at 201,123 modifiers=None"], None),
    Step(smokeinput.Wheel(1, 0), ["mouse wheel 1,0 at 201,123 modifiers=None"], None),
]

# The mouse steps that take the mouse out of the window, after MOUSE_STEPS, for drivers whose mouse can leave it.
MOUSE_LEAVE_STEPS = [
    # A drag out of the window: it keeps the mouse until the release, wherever that is, and only then does the mouse leave.
    Step(smokeinput.MouseButton(_LEFT, smokeinput.Motion.DOWN), ["mouse Left down at 201,123 modifiers=None"], None),
    Step(smokeinput.MouseLeave(), [], None),
    # The release is where the drag left the mouse, a screen point each host places differently.
    Step(smokeinput.MouseButton(_LEFT, smokeinput.Motion.UP), ["mouse Left up at * modifiers=None", "mouse outside"], None),
]

# The demo's window is 640x360 logical pixels, shown at DESKTOP_SCALE. It opens under the pointer, which Xvfb starts mid-screen and which ignores moves until a client has a window, so the mouse first leaves it, and the mouse steps start outside as on the web.
STEPS = [
    Step(None, ["mouse inside"], DEMO_SIZE),
    Step(smokeinput.MouseLeave(), ["mouse outside"], None),
    # A key held since before focus never counts as pressed, its release included.
    Step(_down("KeyT"), [], None),
    Step(smokeinput.WindowFocus(), ["focus gained"], None),
    Step(_up("KeyT"), [], None),
    # Focus goes to the root window and comes back with a press in the same xdotool call, which usually lands before the host has handled the focus change, so X11 reports it among the keys already down; its release is a step of its own, since one that also came first would leave nothing down to report.
    Step(smokeinput.WindowUnfocus(), ["focus lost"], None),
    Step(smokeinput.Burst((smokeinput.WindowFocus(), _down("KeyS"))), ["focus gained", "key KeyS down char=s modifiers=None", "text Typed 's'"], None),
    Step(_up("KeyS"), ["key KeyS up char=s modifiers=None"], None),
    *KEY_STEPS,
    *MOUSE_STEPS,
    *MOUSE_LEAVE_STEPS,
    Step(smokeinput.WindowResize(800, 450), ["resized to 800x450"], (800, 450)),
    Step(_tap("Escape"), ["key Escape down modifiers=None"], None),
]


def srgb_encode(linear: float) -> int:
    """One linear channel in [0, 1] as the 8-bit value an sRGB surface stores."""
    encoded = linear * 12.92 if linear <= 0.0031308 else 1.055 * linear ** (1 / 2.4) - 0.055
    return round(encoded * 255)


def clear_color_srgb() -> tuple[int, int, int]:
    red, green, blue = (srgb_encode(channel) for channel in CLEAR_COLOR_LINEAR)
    return (red, green, blue)


def demo_events(stdout: str) -> list[str]:
    """The structured tails of ModuleDemoWindowed's key, text, mouse, touch, pad, focus, app, resize, scale and semantics lines, in order."""
    tails: list[str] = []
    for line in stdout.splitlines():
        index = line.find(_DEMO_MARKER)
        if index < 0:
            continue
        tail = line[index + len(_DEMO_MARKER):]
        if tail.startswith(("key ", "text ", "preedit ", "delete ", "mouse ", "touch ", "pad ", "focus ", "app ", "resized to ", "scale ", "semantic")):
            tails.append(tail)
    return tails


def expected_events(steps: list[Step]) -> list[str]:
    """The lines `steps` expect where releases under Command arrive, as on every desktop host."""
    return [pattern for step in steps for pattern in step.expected(False)]


def match_events(events: list[str], expected: list[str]) -> tuple[int, str | None]:
    """How many of `expected` the events meet in order, and why matching broke off, if it did. Key, text, mouse and touch lines must match exactly in sequence; an extra focus, resize or scale line is skipped, since Xvfb without a window manager sends some of its own, and so is an extra app line, since a page on its way out for a reload may get to say it is suspended."""
    matched = 0
    for event in events:
        if matched < len(expected) and fnmatch.fnmatchcase(event, expected[matched]):
            matched += 1
        elif event.startswith(("key ", "text ", "preedit ", "delete ", "mouse ", "touch ")):
            wanted = f"'{expected[matched]}'" if matched < len(expected) else "no further key, text, mouse or touch line"
            return (matched, f"the demo logged '{event}' where the smoke expected {wanted}")
    return (matched, None)


def judge(returncode: int, stdout: str, stderr: str, steps: list[Step]) -> list[str]:
    """Why a run that went to completion failed, from its exit, output and log lines, or an empty list. The screenshot verdicts come from shot_reasons during the run."""
    return desktopsmoke.returncode_reasons(returncode) + desktopsmoke.sentinel_reasons(stdout, 0) + judge_output(stdout, stderr, steps)


def judge_output(stdout: str, stderr: str, steps: list[Step]) -> list[str]:
    """Why the host's output fails the smoke, or an empty list: the part of the verdict that still means something when the smoke had to kill the host."""
    reasons = desktopsmoke.stderr_reasons(stderr)
    expected = expected_events(steps)
    matched, broke = match_events(demo_events(stdout), expected)
    if broke is not None:
        reasons.append(broke)
    elif matched < len(expected):
        reasons.append(f"the demo never logged '{expected[matched]}'")
    return reasons


@dataclass(frozen=True)
class Image:
    width: int
    height: int
    # Packed 8-bit RGB, row-major.
    rgb: bytes

    def pixel(self, x: int, y: int) -> tuple[int, int, int]:
        offset = (y * self.width + x) * 3
        return (self.rgb[offset], self.rgb[offset + 1], self.rgb[offset + 2])


def parse_ppm(data: bytes) -> Image:
    """A binary 8-bit PPM (P6, maxval 255), as `import -depth 8 ppm:-` writes it. Anything else raises."""
    fields: list[bytes] = []
    position = 0
    while len(fields) < 4:
        while position < len(data) and data[position:position + 1].isspace():
            position += 1
        if data[position:position + 1] == b"#":
            position = data.index(b"\n", position)
            continue
        start = position
        while position < len(data) and not data[position:position + 1].isspace():
            position += 1
        if start == position:
            raise ValueError("truncated PPM header")
        fields.append(data[start:position])
    if fields[0] != b"P6":
        raise ValueError(f"not a binary PPM (magic {fields[0]!r})")
    width, height, maxval = int(fields[1]), int(fields[2]), int(fields[3])
    if maxval != 255:
        raise ValueError(f"PPM maxval {maxval}, expected 255 (8 bits per sample)")
    # Exactly one whitespace byte separates the header from the samples.
    rgb = data[position + 1:]
    if len(rgb) != width * height * 3:
        raise ValueError(f"PPM holds {len(rgb)} sample bytes, expected {width * height * 3} for {width}x{height}")
    return Image(width, height, rgb)


def color_matches(actual: tuple[int, int, int], expected: tuple[int, int, int]) -> bool:
    return all(abs(a - e) <= COLOR_TOLERANCE for a, e in zip(actual, expected))


def _pixel_checker_rows(height: int) -> range:
    return range(height - PIXEL_CHECKER_ORIGIN - PIXEL_CHECKER_SIZE, height - PIXEL_CHECKER_ORIGIN)


def _pixel_checker_columns() -> range:
    return range(PIXEL_CHECKER_ORIGIN, PIXEL_CHECKER_ORIGIN + PIXEL_CHECKER_SIZE)


def pixel_checker_reasons(image: Image) -> list[str]:
    """Why the demo's checker of single device pixels isn't shown one texel per pixel, or an empty list: every pixel of it black or white, and each unlike its right and lower neighbors. A surface the compositor resamples shows grays (a fractional scale) or doubled pixels (a whole one)."""
    black, white = (0, 0, 0), (255, 255, 255)
    rows = _pixel_checker_rows(image.height)
    columns = _pixel_checker_columns()
    for y in rows:
        for x in columns:
            actual = image.pixel(x, y)
            if not color_matches(actual, black) and not color_matches(actual, white):
                return [f"pixel ({x}, {y}) of the demo's pixel checker is #{actual[0]:02X}{actual[1]:02X}{actual[2]:02X}, neither black nor white: the surface is resampled, not one texel per display pixel"]
            for neighbor in ((x + 1, y), (x, y + 1)):
                if neighbor[0] in columns and neighbor[1] in rows and color_matches(image.pixel(*neighbor), actual):
                    return [f"pixels ({x}, {y}) and {neighbor} of the demo's pixel checker are both #{actual[0]:02X}{actual[1]:02X}{actual[2]:02X}, where they alternate: the surface is scaled, not one texel per display pixel"]
    return []


def _content_box(image: Image) -> tuple[int, int, int, int]:
    """The box (left, top, right, bottom) the demo's content keeps inside, in pixels, widened a pixel each way for edge coverage."""
    margin_x = (1 - CONTENT_EXTENT) / 2 * image.width - 1
    margin_y = (1 - CONTENT_EXTENT) / 2 * image.height - 1
    return (math.ceil(margin_x), math.ceil(margin_y), math.ceil(image.width - margin_x), math.ceil(image.height - margin_y))


def content(image: Image) -> bytes:
    """The pixels inside the content's box of a screenshot of the demo. They differ between any two frames, since the content turns all the time."""
    left, top, right, bottom = _content_box(image)
    return b"".join(image.rgb[(y * image.width + left) * 3:(y * image.width + right) * 3] for y in range(top, bottom))


def shot_reasons(image: Image, size: tuple[int, int], covered: Sequence[tuple[int, int, int, int]] = ()) -> list[str]:
    """Why a screenshot is not the demo's frame filling a window of `size`, or an empty list: clear color everywhere outside the content's box but the pixel checker, which shows single pixels, content (anything but the clear color) at the center where the cube is, and somewhere on the ring the quads are centered on. The whole margin is checked, so after a resize the area beyond the old size proves the surface was reconfigured, but for the `covered` areas (left, top, right, bottom), where the display shows something of its own over the window."""
    if (image.width, image.height) != size:
        return [f"the window shows {image.width}x{image.height}, expected {size[0]}x{size[1]}"]
    expected = clear_color_srgb()
    left, top, right, bottom = _content_box(image)
    reasons: list[str] = []
    checker_rows = _pixel_checker_rows(image.height)
    checker_columns = _pixel_checker_columns()
    stride = image.width * 3
    for y in range(image.height):
        row = image.rgb[y * stride:(y + 1) * stride]
        inside_y = top <= y < bottom
        for x in range(image.width):
            if (inside_y and left <= x < right) or (y in checker_rows and x in checker_columns):
                continue
            if any(area[0] <= x < area[2] and area[1] <= y < area[3] for area in covered):
                continue
            actual = (row[x * 3], row[x * 3 + 1], row[x * 3 + 2])
            if not color_matches(actual, expected):
                reasons.append(f"pixel ({x}, {y}) of the {size[0]}x{size[1]} window is #{actual[0]:02X}{actual[1]:02X}{actual[2]:02X}, expected the demo's clear color #{expected[0]:02X}{expected[1]:02X}{expected[2]:02X} (a dark slate is host-desktop's softbuffer fallback: no frame was rendered)")
                break
        if reasons:
            break
    reasons += pixel_checker_reasons(image)
    center = image.pixel(image.width // 2, image.height // 2)
    if color_matches(center, expected):
        reasons.append(f"the center of the {size[0]}x{size[1]} window is the clear color #{center[0]:02X}{center[1]:02X}{center[2]:02X}, where the demo's cube should be")
    if all(color_matches(image.pixel(x, y), expected) for x, y in ring_points(image.width, image.height)):
        reasons.append(f"the ring of radius {RING_RADIUS} around the center of the {size[0]}x{size[1]} window is all clear color, where the demo's quads should be")
    return reasons


class StepFailed(Exception):
    """The drive cannot go on; the message says why."""


def xdotool(args: list[str], env: dict[str, str]) -> str:
    try:
        completed = subprocess.run(["xdotool", *args], env=env, capture_output=True, text=True, timeout=_STEP_TIMEOUT)
    except subprocess.TimeoutExpired:
        raise StepFailed(f"xdotool {' '.join(args)} hung for {_STEP_TIMEOUT}s")
    if completed.returncode != 0:
        raise StepFailed(f"xdotool {' '.join(args)} failed with exit code {completed.returncode}: {completed.stderr.strip()}")
    return completed.stdout


class CaptureFailed(StepFailed):
    """ImageMagick's import failed, as it does until the window is mapped."""


def capture_window(wid: str, env: dict[str, str]) -> Image:
    """The X window `wid` as the server shows it, through ImageMagick's import. Raises CaptureFailed when import fails, as it does for a window not yet mapped, and StepFailed when it hangs or writes something unreadable."""
    try:
        completed = subprocess.run(["import", "-window", wid, "-depth", "8", "ppm:-"], env=env, capture_output=True, timeout=_STEP_TIMEOUT)
    except subprocess.TimeoutExpired:
        raise StepFailed(f"ImageMagick's import hung for {_STEP_TIMEOUT}s")
    if completed.returncode != 0:
        raise CaptureFailed(f"import failed with exit code {completed.returncode}: {completed.stderr.decode(errors='replace').strip()}")
    try:
        return parse_ppm(completed.stdout)
    except ValueError as error:
        raise StepFailed(f"ImageMagick's import wrote an unreadable screenshot: {error}")


def dump_image(image: Image, dump_dir: str, name: str) -> str:
    """Writes `image` into `dump_dir` as `name`.ppm, for a failure to point at; returns its path."""
    os.makedirs(dump_dir, exist_ok=True)
    path = os.path.join(dump_dir, f"{name}.ppm")
    with open(path, "wb") as dump:
        dump.write(b"P6\n%d %d\n255\n" % (image.width, image.height) + image.rgb)
    return path


def await_shot(wid: str, size: tuple[int, int], env: dict[str, str], dump_dir: str, name: str) -> None:
    """Polls screenshots until one passes or the step timeout passes; a failure dumps the last shot into `dump_dir`."""
    deadline = time.monotonic() + _STEP_TIMEOUT
    reasons = ["no screenshot was taken"]
    image: Image | None = None
    while time.monotonic() < deadline:
        try:
            image = capture_window(wid, env)
            reasons = shot_reasons(image, size)
            if not reasons:
                return
        except CaptureFailed as error:
            # Expected until the window is mapped; kept in case it never is.
            reasons = [str(error)]
        # Polling for a frame, not pacing the steps: the window maps and renders on the host's own clock.
        time.sleep(0.1)
    if image is not None:
        reasons.append(f"last screenshot dumped to {dump_image(image, dump_dir, f'{_DUMP_PREFIX}{name}')}")
    raise StepFailed(f"after {_STEP_TIMEOUT}s of screenshots: " + "; ".join(reasons))


def find_demo_window(env: dict[str, str]) -> str:
    """The demo window's X id, waiting for it to exist; its title is the demo's, a prefix match."""
    found = xdotool(["search", "--sync", "--name", "^Buckminster demo"], env).split()
    if len(found) != 1:
        raise StepFailed(f"expected exactly one 'Buckminster demo' window, xdotool found {found}")
    return found[0]


@dataclass(frozen=True)
class Outcome:
    stdout: str
    stderr: str
    reasons: list[str]


def report(run: Callable[[], Outcome]) -> bool:
    """Runs a smoke's driver and prints the host's output and each reason it failed; True for a pass."""
    try:
        outcome = run()
    except (RuntimeError, OSError) as error:
        print(f"FAIL: {error}")
        return False
    print(outcome.stdout, end="")
    if outcome.stderr:
        print("--- host stderr ---")
        print(outcome.stderr, end="")
    for reason in outcome.reasons:
        print(f"FAIL: {reason}")
    return not outcome.reasons


@timing.timed_judged("smoke")
def run(dotnet: str, host_dll: str, cwd: str, dump_dir: str) -> Outcome:
    """Runs the windowed demo through STEPS and judges it. Each step's action waits for the previous step's lines, so the table drives the host in lockstep with no fixed delays. Raises RuntimeError when Xvfb fails to start."""
    missing = xsession.missing(xsession.PREREQUISITES)
    if missing:
        return Outcome("", "", missing)
    for stale in glob.glob(os.path.join(dump_dir, f"{_DUMP_PREFIX}*.ppm")):
        os.remove(stale)
    with tempfile.TemporaryFile() as xvfb_log:
        xvfb, display = xsession.start_xvfb(xvfb_log, xsession.SCREEN)
        host: subprocess.Popen[str] | None = None
        try:
            env = xsession.host_env(display, DESKTOP_SCALE)
            print(f"Executing on {display} with {env['VK_DRIVER_FILES']}: {dotnet} {host_dll}")
            host = subprocess.Popen([dotnet, host_dll], cwd=cwd, env=env, stdout=subprocess.PIPE, stderr=subprocess.PIPE, encoding="utf-8", errors="replace")
            assert host.stdout is not None and host.stderr is not None
            stdout = xsession.OutputCollector(host.stdout)
            stderr = xsession.OutputCollector(host.stderr)
            try:
                _drive(host, stdout, env, dump_dir)
                broke_off = None
            except StepFailed as error:
                broke_off = str(error)
            if broke_off is None and _met(stdout.text(), expected_events(STEPS)):
                try:
                    host.wait(timeout=_EXIT_TIMEOUT)
                except subprocess.TimeoutExpired:
                    broke_off = f"the desktop host was still running {_EXIT_TIMEOUT}s after the last step"
            if broke_off is not None or host.poll() is None:
                # The smoke ended the run, so the exit code and the missing sentinel are its doing, not the host's.
                xsession.stop(host)
                stdout.join(_STEP_TIMEOUT)
                stderr.join(_STEP_TIMEOUT)
                reasons = ([broke_off] if broke_off is not None else []) + judge_output(stdout.text(), stderr.text(), STEPS)
            else:
                stdout.join(_STEP_TIMEOUT)
                stderr.join(_STEP_TIMEOUT)
                reasons = judge(host.returncode, stdout.text(), stderr.text(), STEPS)
            return Outcome(stdout.text(), stderr.text(), reasons)
        finally:
            if host is not None:
                xsession.stop(host)
            xsession.stop(xvfb)


def _drive(host: subprocess.Popen[str], stdout: xsession.OutputCollector, env: dict[str, str], dump_dir: str) -> None:
    """Runs STEPS against the live host. Returns early, leaving the judge to name the line, when a step's lines are missing or contradicted; raises StepFailed when the drive itself cannot go on."""
    # The window exists once the demo logs its creation; its title is the demo's, a prefix match.
    if not _await_lines(host, stdout, lambda text: f"{_DEMO_MARKER}window " in text):
        raise StepFailed("the demo never logged its window's creation")
    created = f"created at {DEMO_SIZE[0]}x{DEMO_SIZE[1]} scale {DESKTOP_SCALE}"
    if created not in stdout.text():
        raise StepFailed(f"the demo's window wasn't {created}: {[line for line in stdout.text().splitlines() if f'{_DEMO_MARKER}window ' in line]}")
    target = smokeinput.XdotoolTarget(find_demo_window(env), MOUSE_LEAVE, None)
    expected: list[str] = []
    for index, step in enumerate(STEPS):
        if step.action is not None:
            xdotool(smokeinput.xdotool_args(step.action, target), env)
        expected += step.expect
        _await_lines(host, stdout, lambda text: _settled(text, expected))
        if not _met(stdout.text(), expected):
            return
        if step.shot is not None:
            await_shot(target.wid, step.shot, env, dump_dir, f"step{index}")


def _met(text: str, expected: list[str]) -> bool:
    return match_events(demo_events(text), expected) == (len(expected), None)


def _settled(text: str, expected: list[str]) -> bool:
    matched, broke = match_events(demo_events(text), expected)
    return broke is not None or matched == len(expected)


def _await_lines(host: subprocess.Popen[str], stdout: xsession.OutputCollector, done: Callable[[str], bool]) -> bool:
    """Waits until `done(stdout so far)` holds; False if the host exits or the step times out first."""
    deadline = time.monotonic() + _STEP_TIMEOUT
    while not done(stdout.text()):
        remaining = deadline - time.monotonic()
        if remaining <= 0 or host.poll() is not None:
            return done(stdout.text())
        stdout.wait(min(remaining, 1.0))
    return True
