"""The windowed desktop smoke: the real desktop host on an owned Xvfb display with lavapipe, driven by xdotool through the step table below, judged from the demo's log lines and from screenshots. Linux/X11 only; the pure parts (line matcher, PPM parser, color check, ICD glob, judge) are pinned by windowsmoke_test.py."""

import contextlib
import ctypes.util
import fnmatch
import glob
import math
import os
import platform
import re
import select
import shutil
import subprocess
import tempfile
import threading
import time
from collections.abc import Callable, Generator
from dataclasses import dataclass
from typing import IO

from lib import provision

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

SENTINEL = re.compile(r"BUCKMINSTER-EXIT ticks=\d+")

_DEMO_MARKER = "ModuleDemoWindowed: "
_DUMP_PREFIX = "windowed-smoke-"

_STEP_TIMEOUT = 30.0
_XVFB_TIMEOUT = 10.0
_EXIT_TIMEOUT = 30.0

_ICD_DIRS = ["/usr/share/vulkan/icd.d", "/usr/local/share/vulkan/icd.d", "/etc/vulkan/icd.d"]


@dataclass(frozen=True)
class Step:
    """One driver action and what it must produce. `action` is xdotool's argv tail (`{wid}` stands for the demo window), empty for none; `expect` holds structured log tails as fnmatch patterns, in order; `shot`, when set, is the size the window must then show entirely in the clear color."""
    action: list[str]
    expect: list[str]
    shot: tuple[int, int] | None


# The key steps, shared with the web page smoke (websmoke), which drives the same keys into a browser: the hosts must agree on what a key reports. Keys go through XTEST to the focused window, never `key --window`, which falls back to XSendEvent: synthetic events whose modifier state xdotool makes up.
KEY_STEPS = [
    # A key's text follows its press; Control makes a shortcut, which types nothing, and the character stays the key's own.
    Step(["key", "a"], ["key KeyA down char=a modifiers=None", "text Typed 'a'", "key KeyA up char=a modifiers=None"], None),
    Step(["keydown", "Shift_L"], ["key ShiftLeft down modifiers=Shift"], None),
    Step(["key", "a"], ["key KeyA down char=a modifiers=Shift", "text Typed 'A'", "key KeyA up char=a modifiers=Shift"], None),
    Step(["keyup", "Shift_L"], ["key ShiftLeft up modifiers=None"], None),
    Step(["keydown", "Control_L"], ["key ControlLeft down modifiers=Control"], None),
    Step(["key", "b"], ["key KeyB down char=b modifiers=Control", "key KeyB up char=b modifiers=Control"], None),
    Step(["keyup", "Control_L"], ["key ControlLeft up modifiers=None"], None),
    Step(["keydown", "Shift_L"], ["key ShiftLeft down modifiers=Shift"], None),
    Step(["keydown", "Shift_R"], ["key ShiftRight down modifiers=Shift"], None),
    Step(["keyup", "Shift_L"], ["key ShiftLeft up modifiers=Shift"], None),
    Step(["keyup", "Shift_R"], ["key ShiftRight up modifiers=None"], None),
    Step(["keydown", "Shift_L"], ["key ShiftLeft down modifiers=Shift"], None),
    Step(["keydown", "Alt_L"], ["key AltLeft down modifiers=Shift, Alt"], None),
    Step(["keyup", "Alt_L"], ["key AltLeft up modifiers=Shift"], None),
    Step(["keyup", "Shift_L"], ["key ShiftLeft up modifiers=None"], None),
]

# The mouse steps, shared with the web page smoke like KEY_STEPS. Moves are in the window's device pixels from its client-area corner (`--window {wid}`), which the web smoke translates to the screen, so the hosts must agree on positions too; the first step only enters the window, since the web smoke uses that move to learn where the canvas is on the screen. Buttons and the wheel go through XTEST at the pointer: 1 left, 2 middle, 3 right, 4 to 7 the wheel (up, down, left, right), 8 back, 9 forward. MOUSE_LEAVE is a screen point outside both hosts' windows.
MOUSE_LEAVE = ["mousemove", "1000", "740"]
MOUSE_STEPS = [
    Step(["mousemove", "--window", "{wid}", "60", "40"], ["mouse inside"], None),
    Step(["mousemove", "--window", "{wid}", "100", "50"], [], None),
    Step(["click", "1"], ["mouse Left down at 100,50 modifiers=None", "mouse Left up at 100,50 modifiers=None"], None),
    Step(["click", "3"], ["mouse Right down at 100,50 modifiers=None", "mouse Right up at 100,50 modifiers=None"], None),
    Step(["click", "2"], ["mouse Middle down at 100,50 modifiers=None", "mouse Middle up at 100,50 modifiers=None"], None),
    Step(["click", "8"], ["mouse Back down at 100,50 modifiers=None", "mouse Back up at 100,50 modifiers=None"], None),
    Step(["click", "9"], ["mouse Forward down at 100,50 modifiers=None", "mouse Forward up at 100,50 modifiers=None"], None),
    Step(["mousemove", "--window", "{wid}", "201", "123"], [], None),
    Step(["keydown", "Shift_L"], ["key ShiftLeft down modifiers=Shift"], None),
    Step(["click", "1"], ["mouse Left down at 201,123 modifiers=Shift", "mouse Left up at 201,123 modifiers=Shift"], None),
    Step(["keyup", "Shift_L"], ["key ShiftLeft up modifiers=None"], None),
    # A chord: the right button goes down and up while the left is held.
    Step(["mousedown", "1"], ["mouse Left down at 201,123 modifiers=None"], None),
    Step(["click", "3"], ["mouse Right down at 201,123 modifiers=None", "mouse Right up at 201,123 modifiers=None"], None),
    Step(["mouseup", "1"], ["mouse Left up at 201,123 modifiers=None"], None),
    Step(["click", "4"], ["mouse wheel 0,1 at 201,123 modifiers=None"], None),
    Step(["click", "5"], ["mouse wheel 0,-1 at 201,123 modifiers=None"], None),
    Step(["click", "6"], ["mouse wheel -1,0 at 201,123 modifiers=None"], None),
    Step(["click", "7"], ["mouse wheel 1,0 at 201,123 modifiers=None"], None),
    # A drag out of the window: it keeps the mouse until the release, wherever that is, and only then does the mouse leave.
    Step(["mousedown", "1"], ["mouse Left down at 201,123 modifiers=None"], None),
    Step(MOUSE_LEAVE, [], None),
    # The release is where the drag left the mouse, a screen point each host places differently.
    Step(["mouseup", "1"], ["mouse Left up at * modifiers=None", "mouse outside"], None),
]

# The demo's window is 640x360 logical pixels, shown at DESKTOP_SCALE. It opens under the pointer, which Xvfb starts mid-screen and which ignores moves until a client has a window, so the mouse first leaves it, and the mouse steps start outside as on the web.
STEPS = [
    Step([], ["mouse inside"], DEMO_SIZE),
    Step(MOUSE_LEAVE, ["mouse outside"], None),
    Step(["windowfocus", "--sync", "{wid}"], ["focus gained"], None),
    *KEY_STEPS,
    *MOUSE_STEPS,
    Step(["windowsize", "--sync", "{wid}", "800", "450"], ["resized to 800x450"], (800, 450)),
    Step(["key", "Escape"], ["key Escape down modifiers=None"], None),
]


def srgb_encode(linear: float) -> int:
    """One linear channel in [0, 1] as the 8-bit value an sRGB surface stores."""
    encoded = linear * 12.92 if linear <= 0.0031308 else 1.055 * linear ** (1 / 2.4) - 0.055
    return round(encoded * 255)


def clear_color_srgb() -> tuple[int, int, int]:
    red, green, blue = (srgb_encode(channel) for channel in CLEAR_COLOR_LINEAR)
    return (red, green, blue)


def demo_events(stdout: str) -> list[str]:
    """The structured tails of ModuleDemoWindowed's key, text, mouse, focus, resize, scale and semantics lines, in order."""
    tails: list[str] = []
    for line in stdout.splitlines():
        index = line.find(_DEMO_MARKER)
        if index < 0:
            continue
        tail = line[index + len(_DEMO_MARKER):]
        if tail.startswith(("key ", "text ", "preedit ", "delete ", "mouse ", "focus ", "resized to ", "scale ", "semantic")):
            tails.append(tail)
    return tails


def expected_events(steps: list[Step]) -> list[str]:
    return [pattern for step in steps for pattern in step.expect]


def match_events(events: list[str], expected: list[str]) -> tuple[int, str | None]:
    """How many of `expected` the events meet in order, and why matching broke off, if it did. Key, text and mouse lines must match exactly in sequence; an extra focus, resize or scale line is skipped, since Xvfb without a window manager sends some of its own."""
    matched = 0
    for event in events:
        if matched < len(expected) and fnmatch.fnmatchcase(event, expected[matched]):
            matched += 1
        elif event.startswith(("key ", "text ", "preedit ", "delete ", "mouse ")):
            wanted = f"'{expected[matched]}'" if matched < len(expected) else "no further key, text or mouse line"
            return (matched, f"the demo logged '{event}' where the smoke expected {wanted}")
    return (matched, None)


def judge(returncode: int, stdout: str, stderr: str, steps: list[Step]) -> list[str]:
    """Why a run that went to completion failed, from its exit, output and log lines, or an empty list. The screenshot verdicts come from shot_reasons during the run."""
    reasons: list[str] = []
    if returncode != 0:
        reasons.append(f"the desktop host exited with code {returncode}")
    if not any(SENTINEL.fullmatch(line) for line in stdout.splitlines()):
        reasons.append("the desktop host never printed a 'BUCKMINSTER-EXIT ticks=N' sentinel line")
    return reasons + judge_output(stdout, stderr, steps)


def judge_output(stdout: str, stderr: str, steps: list[Step]) -> list[str]:
    """Why the host's output fails the smoke, or an empty list: the part of the verdict that still means something when the smoke had to kill the host."""
    reasons: list[str] = []
    if stderr:
        reasons.append("the desktop host wrote to stderr (host stderr above): a Warn or Error record, or a dependency's own complaint; a clean run writes nothing there")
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


def shot_reasons(image: Image, size: tuple[int, int]) -> list[str]:
    """Why a screenshot is not the demo's frame filling a window of `size`, or an empty list: clear color everywhere outside the content's box but the pixel checker, which shows single pixels, content (anything but the clear color) at the center where the cube is, and somewhere on the ring the quads are centered on. The whole margin is checked, so after a resize the area beyond the old size proves the surface was reconfigured."""
    if (image.width, image.height) != size:
        return [f"the window shows {image.width}x{image.height}, expected {size[0]}x{size[1]}"]
    expected = clear_color_srgb()
    # The box in pixels, widened a pixel each way for edge coverage.
    margin_x = (1 - CONTENT_EXTENT) / 2 * image.width - 1
    margin_y = (1 - CONTENT_EXTENT) / 2 * image.height - 1
    reasons: list[str] = []
    checker_rows = _pixel_checker_rows(image.height)
    checker_columns = _pixel_checker_columns()
    stride = image.width * 3
    for y in range(image.height):
        row = image.rgb[y * stride:(y + 1) * stride]
        inside_y = margin_y <= y < image.height - margin_y
        for x in range(image.width):
            if (inside_y and margin_x <= x < image.width - margin_x) or (y in checker_rows and x in checker_columns):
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


def find_lavapipe_icd(directories: list[str]) -> str | None:
    """This machine's lavapipe ICD manifest from `directories`: the one named for its architecture (Debian's `lvp_icd.x86_64.json`), else an unsuffixed one (Arch's `lvp_icd.json`). Another architecture's manifest alone is None, never a guess."""
    found = sorted(path for directory in directories for path in glob.glob(os.path.join(directory, "lvp_icd*.json")))
    for name in (f"lvp_icd.{platform.machine()}.json", "lvp_icd.json"):
        for path in found:
            if os.path.basename(path) == name:
                return path
    return None


def _on_path(tool: str) -> Callable[[], bool]:
    return lambda: shutil.which(tool) is not None


# What the smoke needs from the system beyond LAVAPIPE (below), which test-all offers to install before it starts (tools/lib/provision.py) and run() re-checks.
PREREQUISITES = [
    provision.Prerequisite(name="Xvfb", purpose="the windowed smoke's display", present=_on_path("Xvfb"), packages={"pacman": ("xorg-server-xvfb",), "apt-get": ("xvfb",), "dnf": ("xorg-x11-server-Xvfb",)}),
    provision.Prerequisite(name="xdotool", purpose="the windowed smoke's input driver", present=_on_path("xdotool"), packages={"pacman": ("xdotool",), "apt-get": ("xdotool",), "dnf": ("xdotool",)}),
    provision.Prerequisite(name="ImageMagick's import", purpose="the windowed smoke's screenshots", present=_on_path("import"), packages={"pacman": ("imagemagick",), "apt-get": ("imagemagick",), "dnf": ("ImageMagick",)}),
    # winit loads it at run time to read the keyboard on X11 (and panics without it), so no link step catches its absence; desktops have it, minimal systems and containers don't.
    provision.Prerequisite(name="libxkbcommon-x11", purpose="the windowed smoke's keyboard input under X11", present=lambda: ctypes.util.find_library("xkbcommon-x11") is not None, packages={"pacman": ("libxkbcommon-x11",), "apt-get": ("libxkbcommon-x11-0",), "dnf": ("libxkbcommon-x11",)}),
]


def lavapipe_icd() -> str | None:
    """This machine's lavapipe ICD manifest, for a driver that points VK_DRIVER_FILES at it; None when lavapipe isn't installed."""
    return find_lavapipe_icd(_ICD_DIRS)


# The GPU-less renderer the smoke and the native GPU tests share (toolchains.Need.SOFTWARE_VULKAN). Here because the smoke points VK_DRIVER_FILES at it (find_lavapipe_icd).
LAVAPIPE = provision.Prerequisite(name="lavapipe (mesa's software Vulkan driver)", purpose="GPU-less native rendering (the windowed smoke and the native GPU tests)", present=lambda: lavapipe_icd() is not None, packages={"pacman": ("vulkan-swrast",), "apt-get": ("mesa-vulkan-drivers",), "dnf": ("mesa-vulkan-drivers",)})


class _OutputCollector:
    """Reads a child's stream on a thread, so the driver can wait on lines as they arrive."""

    def __init__(self, stream: IO[str]) -> None:
        self._lock = threading.Condition()
        self._chunks: list[str] = []
        self._closed = False
        self._thread = threading.Thread(target=self._pump, args=(stream,), daemon=True)
        self._thread.start()

    def _pump(self, stream: IO[str]) -> None:
        for line in iter(stream.readline, ""):
            with self._lock:
                self._chunks.append(line)
                self._lock.notify_all()
        with self._lock:
            self._closed = True
            self._lock.notify_all()

    def text(self) -> str:
        with self._lock:
            return "".join(self._chunks)

    def wait(self, timeout: float) -> None:
        """Until more output arrives, the stream closes, or `timeout` passes."""
        with self._lock:
            if not self._closed:
                self._lock.wait(timeout)

    def join(self, timeout: float) -> None:
        self._thread.join(timeout)


def _start_xvfb(log: IO[bytes]) -> tuple[subprocess.Popen[bytes], str]:
    """An Xvfb on a display it picks itself (-displayfd), so concurrent runs never collide. Its own output goes to `log`, a file, so a chatty server can never block on a full pipe."""
    read_end, write_end = os.pipe()
    try:
        # A repeat delay far past any step: a stalled machine must not turn a held key into auto-repeat lines the step table doesn't expect.
        process = subprocess.Popen(["Xvfb", "-displayfd", str(write_end), "-screen", "0", "1024x768x24", "-nolisten", "tcp", "-ardelay", "3600000"], pass_fds=(write_end,), stdout=log, stderr=log)
    finally:
        os.close(write_end)
    try:
        received = b""
        deadline = time.monotonic() + _XVFB_TIMEOUT
        while not received.endswith(b"\n"):
            remaining = deadline - time.monotonic()
            if remaining <= 0 or not select.select([read_end], [], [], remaining)[0]:
                raise RuntimeError(f"Xvfb never reported its display number within {_XVFB_TIMEOUT}s: {_read_log(log)}")
            chunk = os.read(read_end, 64)
            if not chunk:
                raise RuntimeError(f"Xvfb closed its display pipe without reporting a display number: {_read_log(log)}")
            received += chunk
    except BaseException:
        _stop(process)
        raise
    finally:
        os.close(read_end)
    return (process, ":" + received.decode().strip())


def _read_log(log: IO[bytes]) -> str:
    log.seek(0)
    return log.read().decode(errors="replace").strip()


@contextlib.contextmanager
def xvfb(log_path: str) -> Generator[str, None, None]:
    """An Xvfb of its own for the block, yielding its DISPLAY; its output goes to log_path. For other drivers that need a display (the headed browser cells)."""
    with open(log_path, "wb") as log:
        process, display = _start_xvfb(log)
        try:
            yield display
        finally:
            _stop(process)


def _stop(process: subprocess.Popen[bytes] | subprocess.Popen[str]) -> None:
    if process.poll() is not None:
        return
    process.terminate()
    try:
        process.wait(timeout=10)
    except subprocess.TimeoutExpired:
        process.kill()
        process.wait()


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


def missing_prerequisites() -> list[str]:
    """Why a demo smoke can't run on this machine, or an empty list."""
    return [f"{prerequisite.name} is missing ({prerequisite.purpose}); ./tool.bat test-all offers to install it" for prerequisite in [*PREREQUISITES, LAVAPIPE] if not prerequisite.present()]


def demo_env(display: str, icd: str) -> dict[str, str]:
    """The desktop host's environment for a demo smoke: on the Xvfb `display`, rendering through the lavapipe ICD `icd`, at DESKTOP_SCALE."""
    env = dict(os.environ)
    env["DISPLAY"] = display
    # winit picks Wayland whenever WAYLAND_DISPLAY is set, which would put the window on the developer's desktop instead of Xvfb.
    env.pop("WAYLAND_DISPLAY", None)
    env["VK_DRIVER_FILES"] = icd
    env["WINIT_X11_SCALE_FACTOR"] = str(DESKTOP_SCALE)
    return env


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


def run(dotnet: str, host_dll: str, cwd: str, dump_dir: str) -> Outcome:
    """Runs the windowed demo through STEPS and judges it. Each step's action waits for the previous step's lines, so the table drives the host in lockstep with no fixed delays. Raises RuntimeError when Xvfb fails to start."""
    missing = missing_prerequisites()
    if missing:
        return Outcome("", "", missing)
    icd = find_lavapipe_icd(_ICD_DIRS)
    assert icd is not None
    for stale in glob.glob(os.path.join(dump_dir, f"{_DUMP_PREFIX}*.ppm")):
        os.remove(stale)
    with tempfile.TemporaryFile() as xvfb_log:
        xvfb, display = _start_xvfb(xvfb_log)
        host: subprocess.Popen[str] | None = None
        try:
            env = demo_env(display, icd)
            print(f"Executing on {display} with {icd}: {dotnet} {host_dll}")
            host = subprocess.Popen([dotnet, host_dll], cwd=cwd, env=env, stdout=subprocess.PIPE, stderr=subprocess.PIPE, encoding="utf-8", errors="replace")
            assert host.stdout is not None and host.stderr is not None
            stdout = _OutputCollector(host.stdout)
            stderr = _OutputCollector(host.stderr)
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
                _stop(host)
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
                _stop(host)
            _stop(xvfb)


def _drive(host: subprocess.Popen[str], stdout: _OutputCollector, env: dict[str, str], dump_dir: str) -> None:
    """Runs STEPS against the live host. Returns early, leaving the judge to name the line, when a step's lines are missing or contradicted; raises StepFailed when the drive itself cannot go on."""
    # The window exists once the demo logs its creation; its title is the demo's, a prefix match.
    if not _await_lines(host, stdout, lambda text: f"{_DEMO_MARKER}window " in text):
        raise StepFailed("the demo never logged its window's creation")
    created = f"created at {DEMO_SIZE[0]}x{DEMO_SIZE[1]} scale {DESKTOP_SCALE}"
    if created not in stdout.text():
        raise StepFailed(f"the demo's window wasn't {created}: {[line for line in stdout.text().splitlines() if f'{_DEMO_MARKER}window ' in line]}")
    wid = find_demo_window(env)
    expected: list[str] = []
    for index, step in enumerate(STEPS):
        if step.action:
            xdotool([wid if arg == "{wid}" else arg for arg in step.action], env)
        expected += step.expect
        _await_lines(host, stdout, lambda text: _settled(text, expected))
        if not _met(stdout.text(), expected):
            return
        if step.shot is not None:
            await_shot(wid, step.shot, env, dump_dir, f"step{index}")


def _met(text: str, expected: list[str]) -> bool:
    return match_events(demo_events(text), expected) == (len(expected), None)


def _settled(text: str, expected: list[str]) -> bool:
    matched, broke = match_events(demo_events(text), expected)
    return broke is not None or matched == len(expected)


def _await_lines(host: subprocess.Popen[str], stdout: _OutputCollector, done: Callable[[str], bool]) -> bool:
    """Waits until `done(stdout so far)` holds; False if the host exits or the step times out first."""
    deadline = time.monotonic() + _STEP_TIMEOUT
    while not done(stdout.text()):
        remaining = deadline - time.monotonic()
        if remaining <= 0 or host.poll() is not None:
            return done(stdout.text())
        stdout.wait(min(remaining, 1.0))
    return True
