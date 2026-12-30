"""The web page smoke: the demo project's web executable, published and loaded in a headed browser (Chrome or Firefox, lib/browsers.py) on an Xvfb of its own, at a device pixel ratio of 2 so CSS and device pixels differ. Its window must fill the viewport and draw its frame there, report its size as the canvas's in device pixels, take real X keystrokes and mouse input (the windowed smoke's key and mouse steps, so the hosts must agree on what a key or a click reports, positions included) and follow a resize of the browser window, then a change of the device pixel ratio, which it reports as its scale and a resize and draws one texel per pixel at, the last again on the page reloaded without devicePixelContentBoxSize (Safari's fallback), all with nothing on the console at warning level or above. The pixels are judged by the windowed smoke's verdict (windowsmoke.shot_reasons), since both show the same demo frame: the same clear color, sRGB-encoded on both, and the same content inside it.

Headed because headless Chrome both loses the WebGPU device when a canvas frame is acquired and leaves canvases blank in screenshots (wasmbrowser._ChromePipe), and headless Firefox's WebGPU canvases screenshot blank too (wasmbrowserfirefox).

Under a browser whose protocol can't drive an IME (browsers.Browser.ime: Firefox), the text steps skip the composition and check the rest; see WAITING.md "WebDriver BiDi: no IME composition".

On Android the page fills a browser on the virtual device's own screen, nothing drives its input, and the frame is judged from that screen (_run_android)."""

import dataclasses
import json
import os
import re
import shutil
import struct
import time
import zlib
from collections.abc import Callable
from types import MappingProxyType
from typing import cast

from lib import browsers
from lib import smokeinput
from lib import timing
from lib import wasmbrowser
from lib import wasmbrowserandroid
from lib import wasmbrowserfirefox
from lib import wasmbrowsersafari
from lib import wasmnative
from lib import windowsmoke
from lib import xsession

# The demo logs this when its window is up (src/test-projects/usergame's ModuleDemoWindowed), the sign the project's code ran in the page.
WINDOW_LINE = "ModuleDemoWindowed: window "
# The page's title while the demo runs (its window's), which names the browser window to xdotool.
_TITLE = "^Buckminster demo"
DEVICE_SCALE = 2
# The smoke's own screen, roomier than the other drivers' (xsession.SCREEN), so its browser windows fit at sizes every browser honours.
SCREEN = (1280, 1024)
# Firefox's narrowest content, in CSS pixels: in a narrower window it lays its content out at this width anyway (161).
FIREFOX_NARROWEST_CSS = 500
# Browser window sizes, the first frame's then the resize step's: kept small, because every frame check decodes the screenshot in Python, but each width clear of FIREFOX_NARROWEST_CSS in device pixels.
FIRST_SIZE = (1100, 600)
RESIZED_SIZE = (1200, 700)
_TIMEOUT = 60.0


@dataclasses.dataclass(frozen=True)
class Geometry:
    """An X window's place and size on the screen, as xdotool reports it."""
    x: int
    y: int
    width: int
    height: int


def parse_geometry(shell: str) -> Geometry:
    """`xdotool getwindowgeometry --shell`'s output as a Geometry; raises ValueError on anything else."""
    values = dict(line.split("=", 1) for line in shell.splitlines() if "=" in line)
    try:
        return Geometry(int(values["X"]), int(values["Y"]), int(values["WIDTH"]), int(values["HEIGHT"]))
    except (KeyError, ValueError) as error:
        raise ValueError(f"not xdotool's window geometry: {shell!r}") from error


def resize_shortfall(asked: tuple[int, int], window: Geometry, viewport_width: float, scale: float) -> str | None:
    """Why the browser window isn't yet at the size `asked` of it, or None when it is: the X window must be that size, and the viewport must span its width in device pixels at the ratio `scale` (no frame), since a browser can keep its content wider than a window it was made to shrink to."""
    if (window.width, window.height) != asked:
        return f"the window is {window.width}x{window.height}, asked for {asked[0]}x{asked[1]}"
    spanned = round(viewport_width * scale)
    if spanned != asked[0]:
        return f"the page's viewport spans {spanned} device pixels of the window's {asked[0]}: the browser laid its content out at another width"
    return None


def viewport_contains(window: Geometry, viewport_height: float, scale: float, point: tuple[int, int]) -> bool:
    """Whether the screen `point` is in the browser window's viewport: the window's bottom `viewport_height` CSS pixels at `scale`, below its toolbars, across its whole width."""
    top = window.y + window.height - round(viewport_height * scale)
    return window.x <= point[0] < window.x + window.width and top <= point[1] < window.y + window.height


def leave_point(x: int, y: int, sizes: tuple[tuple[int, int], ...], screen: tuple[int, int]) -> tuple[int, int] | None:
    """A screen point clear of a browser window at (x, y) at every one of its `sizes`, the web side of the shared steps' MOUSE_LEAVE (a point on the desktop smoke's screen): the mouse is left there from the mouse steps through the resize step. Midway between the tallest size's bottom edge and the screen's, below the narrowest's middle, since the screen has more room below the window than beside it. None when there is no room below."""
    bottom = y + max(height for _, height in sizes)
    if bottom >= screen[1]:
        return None
    return (x + min(width for width, _ in sizes) // 2, (bottom + screen[1]) // 2)


def decode_png(data: bytes) -> windowsmoke.Image:
    """An 8-bit, non-interlaced RGB or RGBA PNG, as Chrome's screenshots are, flattened to RGB (alpha dropped: screenshots are opaque). Anything else raises ValueError."""
    if data[:8] != b"\x89PNG\r\n\x1a\n":
        raise ValueError("not a PNG")
    position = 8
    width = height = channels = 0
    compressed = b""
    while position < len(data):
        (length,) = struct.unpack(">I", data[position:position + 4])
        kind = data[position + 4:position + 8]
        body = data[position + 8:position + 8 + length]
        position += 12 + length
        if kind == b"IHDR":
            width, height, depth, color, _, _, interlace = struct.unpack(">IIBBBBB", body)
            if depth != 8 or color not in (2, 6) or interlace != 0:
                raise ValueError(f"unsupported PNG (bit depth {depth}, color type {color}, interlace {interlace})")
            channels = 3 if color == 2 else 4
        elif kind == b"IDAT":
            compressed += body
        elif kind == b"IEND":
            break
    if channels == 0:
        raise ValueError("PNG has no IHDR")
    raw = zlib.decompress(compressed)
    stride = width * channels
    previous = bytearray(stride)
    rgb = bytearray()
    for y in range(height):
        start = y * (stride + 1)
        kind = raw[start]
        line = bytearray(raw[start + 1:start + 1 + stride])
        for i in range(stride):
            left = line[i - channels] if i >= channels else 0
            up = previous[i]
            upper_left = previous[i - channels] if i >= channels else 0
            if kind == 1:
                line[i] = (line[i] + left) & 0xFF
            elif kind == 2:
                line[i] = (line[i] + up) & 0xFF
            elif kind == 3:
                line[i] = (line[i] + (left + up) // 2) & 0xFF
            elif kind == 4:
                estimate = left + up - upper_left
                distances = (abs(estimate - left), abs(estimate - up), abs(estimate - upper_left))
                predictor = left if distances[0] <= distances[1] and distances[0] <= distances[2] else up if distances[1] <= distances[2] else upper_left
                line[i] = (line[i] + predictor) & 0xFF
            elif kind != 0:
                raise ValueError(f"unknown PNG filter type {kind}")
        for x in range(width):
            rgb += line[x * channels:x * channels + 3]
        previous = line
    return windowsmoke.Image(width=width, height=height, rgb=bytes(rgb))


# What the RLL logs on a surface's first successful present (src/rll/rust/surface.rs FIRST_PRESENT, which projectsmoke_test pins to this): the generic evidence that a project drew, since a project with no code has no log line of its own and draws black, which a page's own background is too. On web it means the frame was submitted, not shown.
FIRST_PRESENT = "presented its first frame"


def presented(lines: list[str]) -> bool:
    """Whether a run's output holds the RLL's first-present record."""
    return any(FIRST_PRESENT in line for line in lines)


# The console levels that fail a page (wasmbrowser.LoadedPage.console's words): the engine's Warn and Error records reach the console's error stream.
_FAILING_LEVELS = ("error:", "warning:", "exception:", "assert:")


def console_errors(console: list[str]) -> list[str]:
    """Why a page's console fails any page smoke: each line at a failing level."""
    return [f"the page logged: {line}" for line in console if line.startswith(_FAILING_LEVELS)]


def console_reasons(console: list[str]) -> list[str]:
    """Why the page's console fails the demo usergame's smoke: console_errors, and a missing window line."""
    reasons = console_errors(console)
    if not any(WINDOW_LINE in line for line in console):
        reasons.append(f"the page never logged its window ({WINDOW_LINE!r}): the project's code didn't run, or didn't get as far")
    return reasons


@dataclasses.dataclass
class Outcome:
    console: list[str]
    reasons: list[str]


@timing.timed_judged("page")
def run(browser: browsers.Browser, executable: str, page_dir: str, dump_dir: str, isolated: bool) -> Outcome:
    """Loads the page and drives it through the browser's input driver (browsers.Browser.page_input), or only watches it where that is none: the first passing frame, the key steps, a resize and its passing frame. A step that never completes ends the drive with its reason (the last frame checked is dumped into dump_dir). isolated as wasmbrowser.open_page: a threaded web variant's page needs it."""
    if browser.page_input is smokeinput.Driver.WEBDRIVER:
        return _run_webdriver(browser, executable, page_dir, isolated)
    if browser.page_input is smokeinput.Driver.NONE:
        return _run_android(browser, executable, page_dir, dump_dir, isolated)
    missing = xsession.missing([xsession.XVFB, xsession.XDOTOOL])
    if missing:
        return Outcome(console=[], reasons=missing)
    os.makedirs(dump_dir, exist_ok=True)
    with xsession.xvfb(os.path.join(dump_dir, "xvfb.log"), SCREEN) as display:
        with browser.open_page(executable, page_dir, "index.html", wasmbrowser.x_display(display), DEVICE_SCALE, isolated) as page:
            env = dict(os.environ)
            env["DISPLAY"] = display
            expected: list[str] = []
            try:
                _drive(page, browser, env, dump_dir, expected)
                drive_reasons: list[str] = []
            except windowsmoke.StepFailed as error:
                drive_reasons = [str(error)]
            console = list(page.console)
    return Outcome(console=console, reasons=console_reasons(console) + drive_reasons + _event_reasons(console, expected))


def _event_reasons(console: list[str], expected: list[str]) -> list[str]:
    """Why the demo's lines in the console fail `expected`, or an empty list."""
    matched, broke_off = windowsmoke.match_events(_demo_events(_console_text(console)), expected)
    if broke_off is not None:
        return [broke_off]
    if matched < len(expected):
        return [f"the demo logged only {matched} of the {len(expected)} expected lines; the next was '{expected[matched]}'"]
    return []


# The browser window's sizes under WebDriver, the first frame's then the resize step's, inside the macOS runner's 1024x768 screen.
WEBDRIVER_FIRST_SIZE = (900, 600)
WEBDRIVER_RESIZED_SIZE = (1000, 700)


def _run_webdriver(browser: browsers.Browser, executable: str, page_dir: str, isolated: bool) -> Outcome:
    """run() under a WebDriver input driver (Safari), judged by the demo's log lines alone: its driver takes no screenshots, so a frame is the RLL's first-present record, logged once per surface, which a resize reconfigures rather than replaces: what the page draws after the resize goes unjudged. What WebDriver can't do goes undriven: both Shifts at once, more than one wheel notch, Tab out of the window, zoom and a ratio change (the page runs at the browser's own ratio), a reload without devicePixelContentBoxSize (Safari lacks it, so its window sizes take the fallback anyway), the mouse leaving the viewport, a clipboard write, and IME."""
    with browser.open_page(executable, page_dir, "index.html", wasmbrowser.DESKTOP, None, isolated) as page:
        if not isinstance(page, wasmbrowsersafari.SafariPage):
            raise RuntimeError(f"{browser.name}'s page isn't driven over WebDriver, which its page_input says it is")
        expected: list[str] = []
        try:
            _drive_webdriver(page, browser, expected)
            drive_reasons: list[str] = []
        except windowsmoke.StepFailed as error:
            drive_reasons = [str(error)]
        console = list(page.console)
    return Outcome(console=console, reasons=console_reasons(console) + drive_reasons + _event_reasons(console, expected))


def _drive_webdriver(page: wasmbrowsersafari.SafariPage, browser: browsers.Browser, expected: list[str]) -> None:
    """_drive's steps under WebDriver, appending each step's expected demo lines to `expected`."""
    if not _await(page, lambda: WINDOW_LINE in _console_text(page.console)):
        raise windowsmoke.StepFailed("the page never logged its window")
    ratio = page.evaluate("devicePixelRatio")
    if not isinstance(ratio, (int, float)):
        raise windowsmoke.StepFailed(f"the page's devicePixelRatio isn't a number: {ratio!r}")
    scale = float(ratio)
    created = [line for line in _console_text(page.console).splitlines() if WINDOW_LINE in line]
    if not created[0].endswith(f"created at {round(640 * scale)}x{round(360 * scale)} scale {scale:g}"):
        raise windowsmoke.StepFailed(f"the demo's 640x360 logical window wasn't created at its device size at scale {scale:g}: {created[0]!r}")
    actions = smokeinput.WebDriverInput(scale)

    def press(action: smokeinput.Action) -> None:
        page.perform(actions.sources([action]))

    page.resize(WEBDRIVER_FIRST_SIZE)
    _resized_and_presented(page, expected, "first-frame", WEBDRIVER_FIRST_SIZE, scale)
    print("Both Shifts held at once not driven over WebDriver: safaridriver hangs on it")
    if not _drive_webdriver_steps(page, browser, actions, [step for step in windowsmoke.KEY_STEPS if not any(step is both for both in windowsmoke.BOTH_SHIFTS_STEPS)], expected):
        return
    if not _drive_gamepads(page, expected):
        return
    # The pointer starts at the viewport's corner, outside nothing but the canvas's first pixel, so the steps start with no move into it.
    page.evaluate(f"console.log({_MOUSE_STEPS_MARKER!r}); 0")
    # Safari itself shows the page both buttons (seen with native CGEvents on GitHub's macOS runner, 2026-12-14).
    print("Back and Forward clicks not driven over WebDriver: safaridriver refuses pointer actions with buttons 3 and 4")
    print("The mouse steps that leave the window not driven over WebDriver: its pointer can't leave the viewport")
    # Safaridriver scrolls the last scroll back as the next one begins, so a second notch reads as two.
    print("Only the first wheel notch driven over WebDriver: safaridriver scrolls each scroll back as the next begins")
    later_wheels = [step for step in windowsmoke.MOUSE_STEPS if isinstance(step.action, smokeinput.Wheel)][1:]
    mouse_steps = [step for step in windowsmoke.MOUSE_STEPS if step.action not in _BACK_FORWARD_CLICKS and not any(step is wheel for wheel in later_wheels)]
    if not _drive_webdriver_steps(page, browser, actions, mouse_steps, expected):
        return
    if not _drive_text(page, browser, press, expected, pastes=False):
        return
    if not _drive_semantics(page, press, expected, tab_leaves=False):
        return
    page.resize(WEBDRIVER_RESIZED_SIZE)
    _resized_and_presented(page, expected, "resized-frame", WEBDRIVER_RESIZED_SIZE, scale)


def _drive_webdriver_steps(page: wasmbrowsersafari.SafariPage, browser: browsers.Browser, actions: smokeinput.WebDriverInput, steps: list[windowsmoke.Step], expected: list[str]) -> bool:
    """Runs `steps` over WebDriver, appending their expected lines; True when every step's lines arrived. Steps from a press to the last release go as one call (smokeinput.WebDriverInput), awaited together."""
    group = smokeinput.WebDriverGroup()
    for step in steps:
        assert step.action is not None
        expected += step.expected(browser.loses_releases_under_command)
        if group.add(step.action):
            page.perform(actions.sources(group.actions))
            group = smokeinput.WebDriverGroup()
            if not _await_events(page, expected):
                return False
    if group.actions:
        raise RuntimeError(f"the steps leave something held down: {group.actions}")
    return True


def _resized_and_presented(page: wasmbrowsersafari.SafariPage, expected: list[str], name: str, asked: tuple[int, int], scale: float) -> None:
    """_resized_and_drawn for a driver without screenshots: waits for the browser window to reach `asked` and the canvas to fill the viewport, its size in device pixels logged by the demo as a resize, with the RLL's first-present record logged (once per surface: after a resize it shows only that a frame came at some point). Raises StepFailed when it never does."""
    rect: list[float] = []
    shortfall: str | None = None

    def settled() -> bool:
        nonlocal rect, shortfall
        rect = _canvas_rect(page)
        viewport = _viewport(page)
        window = page.window_size()
        shortfall = resize_shortfall(asked, Geometry(0, 0, window[0], window[1]), viewport[0], scale) if viewport else "the page couldn't say how big its viewport is"
        size = _device_size(rect, scale)
        return shortfall is None and size is not None and _fills_viewport(rect, viewport) and f"resized to {size[0]}x{size[1]}" in _demo_events(_console_text(page.console)) and presented(page.console)

    if not _await(page, settled):
        raise windowsmoke.StepFailed(f"{name}: " + (shortfall if shortfall is not None else f"the canvas never settled filling the viewport with its size logged as a resize and a frame presented (canvas {rect}, presented {presented(page.console)}, the demo's resize lines {[line for line in _demo_events(_console_text(page.console)) if line.startswith('resized to ')]})"))
    size = _device_size(rect, scale)
    assert size is not None
    expected.append(f"resized to {size[0]}x{size[1]}")


# How long a frame that passed is watched for: the page must still be drawing after it, since a graphics device can be lost once the first frames are out.
_ANDROID_DWELL = 3.0
# The rows of the viewport's top that the hairline under Android Chromium's toolbar covers, at the device's scale (162).
_ANDROID_HAIRLINE = 3


def _run_android(browser: browsers.Browser, executable: str, page_dir: str, dump_dir: str, isolated: bool) -> Outcome:
    """run() on the Android device, whose input nothing drives yet: the page draws its frame, filling the viewport at the device's scale, and goes on drawing. Judged by the desktop smoke's verdict (windowsmoke.shot_reasons) on the pixels the device's screen shows."""
    with browser.open_page(executable, page_dir, "index.html", wasmbrowser.DESKTOP, None, isolated) as page:
        if not isinstance(page, wasmbrowserandroid.AndroidPage):
            raise RuntimeError(f"{browser.name}'s page isn't on the Android device, where its smoke runs")
        drive_reasons: list[str] = []
        try:
            _drive_android(page, dump_dir)
        except (windowsmoke.StepFailed, RuntimeError, OSError) as error:
            drive_reasons.append(str(error))
            page.diagnose("the page smoke failed")
        console = list(page.console)
    return Outcome(console=console, reasons=console_reasons(console) + drive_reasons)


def _drive_android(page: wasmbrowserandroid.AndroidPage, dump_dir: str) -> None:
    if not _await(page, lambda: presented(page.console)):
        raise windowsmoke.StepFailed("the page never presented a frame")
    ratio = page.evaluate("devicePixelRatio")
    if not isinstance(ratio, (int, float)):
        raise windowsmoke.StepFailed(f"the page's devicePixelRatio isn't a number: {ratio!r}")
    scale = float(ratio)
    rect: list[float] = []

    def settled() -> bool:
        nonlocal rect
        rect = _canvas_rect(page)
        size = _device_size(rect, scale)
        return size is not None and _fills_viewport(rect, _viewport(page)) and f"resized to {size[0]}x{size[1]}" in windowsmoke.demo_events(_console_text(page.console))

    if not _await(page, settled):
        raise windowsmoke.StepFailed(f"the canvas never settled filling the viewport with its size logged as a resize (canvas {rect}, viewport {_viewport(page)}, scale {scale})")
    size = _device_size(rect, scale)
    assert size is not None
    first = _await_android_frame(page, size, dump_dir, "first-frame")
    # Polled, so the console keeps arriving.
    _await_seconds(page, _ANDROID_DWELL)
    if _await_android_frame(page, size, dump_dir, "later-frame").rgb == first.rgb:
        raise windowsmoke.StepFailed(f"the screen shows the same frame {_ANDROID_DWELL:.0f}s on, though the demo's cube spins: the page stopped drawing")


def _await_seconds(page: wasmbrowser.LoadedPage, seconds: float) -> None:
    until = time.monotonic() + seconds
    while time.monotonic() < until:
        page.evaluate("0")
        time.sleep(0.1)


def _await_android_frame(page: wasmbrowserandroid.AndroidPage, size: tuple[int, int], dump_dir: str, name: str) -> windowsmoke.Image:
    """Polls the device's screen until the canvas there passes at `size`, and returns it; raises StepFailed with the last screen's reasons, dumping it, when none does."""
    deadline = time.monotonic() + _TIMEOUT
    while True:
        screen = page.screen_png()
        canvas, reasons = android_canvas(decode_png(screen), size)
        if canvas is not None:
            reasons = windowsmoke.shot_reasons(canvas, size)
            if not reasons:
                return canvas
        if time.monotonic() > deadline:
            os.makedirs(dump_dir, exist_ok=True)
            path = os.path.join(dump_dir, f"web-page-smoke-android-{name}.png")
            with open(path, "wb") as handle:
                handle.write(screen)
            raise windowsmoke.StepFailed(f"{name}: after {_TIMEOUT}s of screenshots: {'; '.join(reasons)}; last screen dumped to {path}")
        page.evaluate("0")


def android_canvas(screen: windowsmoke.Image, size: tuple[int, int]) -> tuple[windowsmoke.Image | None, list[str]]:
    """The demo's canvas, `size` pixels, cut out of the device's `screen`; None with the reason when it isn't there. The page can't say where on the screen it is, so it is found by its bottom edge: the last row that starts in the demo's clear color, the browser's bar being below. The rows the toolbar's hairline covers at the top are taken as clear."""
    clear = windowsmoke.clear_color_srgb()
    if screen.width != size[0]:
        return None, [f"the screen is {screen.width} pixels wide, not the {size[0]} of a canvas filling its width"]
    bottom = next((y + 1 for y in reversed(range(screen.height)) if windowsmoke.color_matches(screen.pixel(0, y), clear)), 0)
    if bottom < size[1]:
        return None, [f"the screen shows no {size[0]}x{size[1]} canvas: the demo's clear color ends at row {bottom} of {screen.height} (0: it is nowhere on the left edge)"]
    stride = screen.width * 3
    covered = bytes(clear) * (screen.width * _ANDROID_HAIRLINE)
    return windowsmoke.Image(size[0], size[1], covered + screen.rgb[(bottom - size[1] + _ANDROID_HAIRLINE) * stride:bottom * stride]), []


# The notice row: the page in a desktop Firefox with WebGPU turned off, which must show the player the notice for it (src/host-web/cs/host.js) rather than a blank canvas. The one diagnosis a browser can be configured into; the others need hardware or hosting the matrix doesn't have.
NOTICE_PREFS = MappingProxyType({"dom.webgpu.enabled": False})
NOTICE_DIAGNOSIS = "firefox-pref"
# The engine's log line for the failure (src/rll/rust/render.rs), the one error the notice row expects.
_RENDER_INIT_FAILED = "render init failed on demesne "


def notice_reasons(console: list[str], diagnosis: str | None) -> list[str]:
    """Why the notice row fails: the notice missing or diagnosing something else, no render-init failure logged, or any other error, warning or uncaught exception."""
    reasons = [f"the page logged: {line}" for line in console if line.startswith(_FAILING_LEVELS) and not (line.startswith("error:") and _RENDER_INIT_FAILED in line)]
    if not any(_RENDER_INIT_FAILED in line for line in console):
        reasons.append(f"the page never logged its render-init failure ({_RENDER_INIT_FAILED!r}): the engine didn't get as far, or WebGPU came up after all")
    if diagnosis is None:
        reasons.append("the page showed no .buckminster-notice")
    elif diagnosis != NOTICE_DIAGNOSIS:
        reasons.append(f"the notice diagnosed {diagnosis!r}, not {NOTICE_DIAGNOSIS!r}")
    return reasons


@timing.timed_judged("notice")
def run_notice(firefox: str, page_dir: str, isolated: bool) -> Outcome:
    """Loads the page in Firefox with NOTICE_PREFS and waits for the render-failure notice. Headless, since nothing is drawn or driven."""
    with wasmbrowserfirefox.open_page(firefox, page_dir, "index.html", wasmbrowser.HEADLESS, None, isolated, prefs=NOTICE_PREFS) as page:
        def diagnosis() -> str | None:
            value = page.evaluate("document.querySelector('.buckminster-notice')?.dataset.diagnosis ?? null")
            return value if isinstance(value, str) else None

        _await(page, lambda: diagnosis() is not None and any(_RENDER_INIT_FAILED in line for line in page.console))
        shown = diagnosis()
        console = list(page.console)
    return Outcome(console=console, reasons=notice_reasons(console, shown))


# The start-notice row: the page broken so that something fails to start, each way a player can meet it, which must show the entry script's notice (src/host-web/cs/page-start.js) rather than a blank page.
@dataclasses.dataclass(frozen=True)
class Breakage:
    name: str
    # What the notice must diagnose, or None when the game must run, with the start notice gone.
    diagnosis: str | None
    # Run ahead of the page's own scripts, or None.
    head_script: str | None = None
    # Takes files out of a copy of the served page, given its folder, or None.
    remove: Callable[[str], None] | None = None
    # Whether the page is served without the isolation headers its variant needs.
    unisolated: bool = False
    # How a line the page must log starts, where that isn't the entry script's line for the failure.
    logged: str | None = None


def _remove_loader(page_dir: str) -> None:
    index = os.path.join(page_dir, "index.html")
    with open(index, encoding="utf-8") as handle:
        loader = re.search(r'"\./_framework/dotnet\.js": "\./(_framework/[^"]+)"', handle.read())
    if loader is None:
        raise RuntimeError(f"{index}'s import map names no _framework/dotnet.js")
    os.remove(os.path.join(page_dir, loader.group(1)))


def _remove_native(page_dir: str) -> None:
    os.remove(wasmnative.served_module(page_dir))


_BREAKAGES = (
    Breakage("missing-loader", "runtime", remove=_remove_loader),
    Breakage("missing-native", "runtime", remove=_remove_native),
    # As a browser without a feature the runtime needs answers .NET's own checks and the notice's. The runtime's failure then never settles what starts it, only leaving a rejection unhandled.
    Breakage("old-browser", "browser-too-old", head_script="WebAssembly.validate = () => false;"),
    Breakage("no-wasm", "wasm-off", head_script="delete globalThis.WebAssembly;"),
    # What a page served over plain http from another machine has: the smoke's own, on localhost, counts as secure.
    Breakage("insecure", "insecure-context", head_script="Object.defineProperty(window, 'isSecureContext', { value: false }); Object.defineProperty(crypto, 'subtle', { value: undefined });"),
    # A rejection that isn't the runtime's, left unhandled as soon as the entry script listens for one: its notice must go again once the runtime is up.
    Breakage("stray-rejection", None, head_script="const add = window.addEventListener; window.addEventListener = (kind, ...rest) => { add.call(window, kind, ...rest); if (kind === 'unhandledrejection') { Promise.reject(new Error('stray, for the start-notice smoke')); } };"),
    # The demo's window can't be made, so a module fails setting itself up, in the first frame.
    Breakage("failing-project", "project", head_script="const make = document.createElement.bind(document); document.createElement = (name, options) => { if (name === 'canvas') { throw new Error('no canvas for the start-notice smoke'); } return make(name, options); };"),
)
# How the threaded start's check for WebKit bug 303387 (src/host-web/cs/wwwroot/Buckminster.Host.Web.lib.module.js) says that it couldn't tell.
_UNDECIDED = "warning: buckminster: couldn't tell whether this browser has WebKit bug 303387"
# The check's own MessageChannel is the first the page makes, so only that one is broken: the runtime makes more. No browser here has the bug, so growth that goes unseen stands in for it, which tests what the page does about it and not that the check finds it.
_THREADED = (
    Breakage("unisolated", "not-isolated", unisolated=True),
    Breakage("growth-unseen", "shared-memory-bug", head_script="WebAssembly.Memory.prototype.grow = () => 1;"),
    Breakage("growth-check-throws", None, head_script="const Real = MessageChannel; globalThis.MessageChannel = function () { globalThis.MessageChannel = Real; throw new Error('no channel for the start-notice smoke'); };", logged=_UNDECIDED),
    Breakage("growth-check-silent", None, head_script="const Real = MessageChannel; globalThis.MessageChannel = function () { globalThis.MessageChannel = Real; const channel = new Real(); channel.port2.postMessage = () => {}; return channel; };", logged=_UNDECIDED),
)


def breakages(isolated: bool) -> tuple[Breakage, ...]:
    """What the start-notice row breaks in a page that needs isolation (a threaded web variant's) or doesn't."""
    return (*_BREAKAGES, *_THREADED) if isolated else _BREAKAGES


# The entry script's own line for each failure, which it must log whatever else does.
_START_FAILED = "error: the .NET runtime failed to start:"
_PROJECT_FAILED = "error: the project failed:"
# The frame loop's record of the exception that stopped it (src/host-web/cs/FrameLoopWeb.cs).
_FRAME_THREW = "the frame threw; stopping the frames"


def start_notice_reasons(breakage: Breakage, console: list[str], shown: list[str]) -> list[str]:
    """Why a broken page fails the start-notice row: not exactly one notice, diagnosing `breakage` (or a start notice at all, when the game must run); the line it must log missing; the game not running when it must; or, for a project, any other error. A runtime that can't start logs errors and unhandled rejections of its own, .NET's, which aren't judged."""
    wanted = [] if breakage.diagnosis is None else [breakage.diagnosis]
    if breakage.diagnosis is None:
        # Only the rejection's own notice is judged: the running game may tell of failed rendering, which a headless Firefox can give it.
        shown = [diagnosis for diagnosis in shown if diagnosis == "runtime"]
    reasons = [] if shown == wanted else [f"{breakage.name}: the page's notices diagnosed {shown}, not {wanted}"]
    expected = breakage.logged or (_PROJECT_FAILED if breakage.diagnosis == "project" else _START_FAILED)
    if not any(line.startswith(expected) for line in console):
        reasons.append(f"{breakage.name}: the page never logged {expected!r}")
    if breakage.diagnosis is None and not any(WINDOW_LINE in line for line in console):
        reasons.append(f"{breakage.name}: the page never logged its window ({WINDOW_LINE!r}): the game didn't run")
    if breakage.diagnosis == "project":
        reasons += [f"{breakage.name}: the page logged: {line}" for line in console if line.startswith(_FAILING_LEVELS) and not line.startswith(expected) and _FRAME_THREW not in line]
    return reasons


@timing.timed_judged("start-notice")
def run_start_notice(firefox: str, page_dir: str, work_dir: str, isolated: bool) -> Outcome:
    """Loads the page under each of breakages(), headless, and waits for its notice, or for the game. Each is a copy, of hard links, under `work_dir`, which must be on the publish's filesystem."""
    consoles: list[str] = []
    reasons: list[str] = []
    for breakage in breakages(isolated):
        copy = os.path.join(work_dir, breakage.name)
        # What a killed run left.
        if os.path.isdir(copy):
            shutil.rmtree(copy)
        shutil.copytree(page_dir, copy, copy_function=os.link)
        try:
            if breakage.remove is not None:
                breakage.remove(copy)
            with wasmbrowserfirefox.open_page(firefox, copy, "index.html", wasmbrowser.HEADLESS, None, isolated and not breakage.unisolated, head_script=breakage.head_script) as page:
                def notices() -> list[str]:
                    value = page.evaluate("[...document.querySelectorAll('.buckminster-notice')].map(notice => notice.dataset.diagnosis)")
                    return [str(diagnosis) for diagnosis in cast(list[object], value)] if isinstance(value, list) else []

                _await(page, lambda: any(WINDOW_LINE in line for line in page.console) if breakage.diagnosis is None else bool(notices()))
                console = list(page.console)
                reasons += start_notice_reasons(breakage, console, notices())
                consoles += [f"--- {breakage.name}", *console]
        finally:
            shutil.rmtree(copy)
    return Outcome(console=consoles, reasons=reasons)


def _console_text(console: list[str]) -> str:
    return "\n".join(console)


# Logged to the page's console by the smoke itself when the mouse steps begin. The browser opens over the whole screen, wherever Xvfb left the pointer, so the page can see the mouse enter and leave before then; those lines are dropped.
_MOUSE_STEPS_MARKER = "buckminster-smoke: mouse steps begin"
# Logged by the smoke when its mouse diagnosis (_diagnose_mouse) starts moving the mouse; the demo lines after it are the diagnosis's own, never a step's.
_MOUSE_DIAGNOSIS_MARKER = "buckminster-smoke: mouse diagnosis moves begin"


def _demo_events(text: str) -> list[str]:
    """The demo's event lines in the console text, as windowsmoke.demo_events, less the mouse lines logged before the mouse steps began and every line after a mouse diagnosis began its moves."""
    before, _, after = text.partition(_MOUSE_DIAGNOSIS_MARKER)[0].partition(_MOUSE_STEPS_MARKER)
    return [event for event in windowsmoke.demo_events(before) if not event.startswith("mouse ")] + windowsmoke.demo_events(after)


def _drive(page: wasmbrowser.LoadedPage, browser: browsers.Browser, env: dict[str, str], dump_dir: str, expected: list[str]) -> None:
    """Runs the steps against the live page, appending each step's expected demo lines to `expected` as it goes. Returns early when a step's lines are missing or contradicted, leaving run() to name the line; raises StepFailed when the drive itself cannot go on."""
    if not _await(page, lambda: WINDOW_LINE in _console_text(page.console)):
        raise windowsmoke.StepFailed("the page never logged its window")
    # Created at the page's ratio, its logical size in device pixels before the page's CSS sizes it.
    created = [line for line in _console_text(page.console).splitlines() if WINDOW_LINE in line]
    if not created[0].endswith(f"created at 1280x720 scale {DEVICE_SCALE}"):
        raise windowsmoke.StepFailed(f"the demo's 640x360 logical window wasn't created at 1280x720 device pixels and scale {DEVICE_SCALE}: {created[0]!r}")
    found = windowsmoke.xdotool(["search", "--sync", "--name", _TITLE], env).split()
    if len(found) != 1:
        raise windowsmoke.StepFailed(f"expected exactly one browser window titled {_TITLE!r}, xdotool found {found}")
    wid = found[0]
    page.evaluate(_POINTER_RECORDER)
    windowsmoke.xdotool(["windowsize", "--sync", wid, str(FIRST_SIZE[0]), str(FIRST_SIZE[1])], env)
    # The window fills the viewport, so its size is the viewport's in device pixels, reported as a resize.
    _resized_and_drawn(page, env, wid, dump_dir, expected, "first-frame", FIRST_SIZE, DEVICE_SCALE, 0)
    windowsmoke.xdotool(["windowfocus", "--sync", wid], env)
    # Keys go to the focused window, so they need neither a leave point nor an origin.
    keys = smokeinput.XdotoolTarget(wid, None, None)

    def press(action: smokeinput.Action) -> None:
        windowsmoke.xdotool(smokeinput.xdotool_args(action, keys), env)

    for step in windowsmoke.KEY_STEPS:
        assert step.action is not None
        press(step.action)
        expected += step.expected(browser.loses_releases_under_command)
        if not _await_events(page, expected):
            return
    if not _drive_gamepads(page, expected):
        return
    if not _drive_hidden(page, press, expected):
        return
    if not _drive_mouse(page, browser, env, wid, dump_dir, expected):
        return
    if not _drive_touch(page, expected):
        return
    if not _drive_text(page, browser, press, expected, pastes=True):
        return
    if not _drive_semantics(page, press, expected, tab_leaves=True):
        return
    windowsmoke.xdotool(["windowsize", "--sync", wid, str(RESIZED_SIZE[0]), str(RESIZED_SIZE[1])], env)
    resized = _resized_and_drawn(page, env, wid, dump_dir, expected, "resized-frame", RESIZED_SIZE, DEVICE_SCALE, 0)
    # A browser zoom changes the ratio and, on a canvas filling the viewport, not its device size: the window reports only its new scale, and still draws one texel per pixel.
    _zoom(page, env, "ctrl+equal")
    zoomed = _zoomed_ratio(page)
    _scaled_and_drawn(page, env, wid, dump_dir, zoomed, resized, "zoomed-frame", 0)
    _drive_css_box_fallback(page, env, wid, dump_dir, resized, zoomed)


# Makes the page scroll, with no scrollbar to resize the canvas, so a drag the canvas lets the browser have becomes a scroll and the touch is cancelled.
_SCROLLABLE = """
(() => {
    const style = document.createElement('style');
    style.id = 'smoke-scrollable';
    style.textContent = 'html, body { overflow: visible !important; scrollbar-width: none !important; } body::after { content: ""; position: absolute; top: 300vh; width: 1px; height: 1px; }';
    document.head.append(style);
    return document.scrollingElement.scrollHeight > document.scrollingElement.clientHeight;
})()
"""


def _drive_touch(page: wasmbrowser.LoadedPage, expected: list[str]) -> bool:
    """Touches the page with two fingers at once, then drags one down it, though the page could scroll, then taps: each is a contact of its own that comes up where it lifted, never cancelled, and the tap, after which a browser makes up mouse events, reaches the demo as nothing else. True when the demo's lines met it."""
    if page.evaluate(_SCROLLABLE) is not True:
        raise windowsmoke.StepFailed("the smoke couldn't make the page scrollable, so its drag would prove nothing")
    page.touch([[(100, 60), (120, 70)], [(200, 60), (210, 80)]])
    expected += ["touch 1 down at 200,120", "touch 2 down at 400,120", "touch 1 up at 240,140", "touch 2 up at 420,160"]
    if not _await_events(page, expected):
        return False
    page.touch([[(100, 130), (100, 105), (100, 80), (100, 55), (100, 30)]])
    expected += ["touch 3 down at 200,260", "touch 3 up at 200,60"]
    if not _await_events(page, expected):
        return False
    page.touch([[(150, 100)]])
    expected += ["touch 4 down at 300,200", "touch 4 up at 300,200"]
    if not _await_events(page, expected):
        return False
    page.evaluate("document.getElementById('smoke-scrollable').remove(); 0")
    return True


def _drive_hidden(page: wasmbrowser.LoadedPage, press: Callable[[smokeinput.Action], None], expected: list[str]) -> bool:
    """Hides the page behind another tab, then shows it again: the app is told while the page is still hidden, though a hidden page gets no animation frames, and takes keys once it is back. True when the demo's lines met it."""
    with page.hidden():
        expected += ["focus lost", "app suspended"]
        if not _await_events(page, expected):
            return False
        if page.evaluate("document.visibilityState") != "hidden":
            raise windowsmoke.StepFailed("the page behind another tab isn't hidden, so its suspension came from something else")
    expected += ["app resumed", "focus gained"]
    if not _await_events(page, expected):
        return False
    press(_tap("KeyB"))
    expected += ["key KeyB down char=b modifiers=None", "text Typed 'b'", "key KeyB up char=b modifiers=None"]
    return _await_events(page, expected)


def _zoom(page: wasmbrowser.LoadedPage, env: dict[str, str], keys: str) -> None:
    """Zooms the page with the browser's own chord. The canvas blocks every key's default, so focus leaves it first, for the page, whose keys go to the browser."""
    page.evaluate("document.activeElement.blur(); 0")
    windowsmoke.xdotool(["key", keys], env)


def _zoomed_ratio(page: wasmbrowser.LoadedPage) -> float:
    """The device pixel ratio once the page is zoomed to 110%, as the page reports it: the browser's own, which differs by browser (2.2 in Chrome, Firefox's 2.2222 snapped to its whole app units per device pixel). It must be fractional, so a canvas a pixel off its device box would be resampled and show it. DevTools' emulated ratio changes devicePixelRatio without the media-query or resize notifications a real change sends, so the smoke zooms for real."""
    ratio: list[float] = []

    def zoomed() -> bool:
        value = page.evaluate("devicePixelRatio")
        ratio[:] = [float(value)] if isinstance(value, (int, float)) else []
        return bool(ratio) and ratio[0] != DEVICE_SCALE

    if not _await(page, zoomed):
        raise windowsmoke.StepFailed(f"the browser's zoom never changed the page's device pixel ratio from {DEVICE_SCALE} ({ratio})")
    if ratio[0].is_integer():
        raise windowsmoke.StepFailed(f"zoomed, the page's device pixel ratio is {ratio[0]}, a whole number, which can't show a canvas a pixel off its device box")
    return ratio[0]


def _logs_scale(lines: list[str], scale: float) -> bool:
    """Whether the demo's event `lines` hold a scale line of `scale`: the demo logs a C# float, the page reports a JS double."""
    return any(abs(float(line.removeprefix("scale ")) - scale) < 1e-5 for line in lines if line.startswith("scale "))


def _scaled_and_drawn(page: wasmbrowser.LoadedPage, env: dict[str, str], wid: str, dump_dir: str, scale: float, size: tuple[int, int], name: str, start: int) -> None:
    """Waits for the demo to log the window's scale as `scale` in the console from line `start` on, with the canvas still filling the viewport at `size` device pixels at that ratio, then for a frame passing at that size. Raises StepFailed when it never does."""
    rect: list[float] = []

    def settled() -> bool:
        nonlocal rect
        rect = _canvas_rect(page)
        return _logs_scale(_demo_events(_console_text(page.console[start:])), scale) and _fills_viewport(rect, _viewport(page)) and _device_size(rect, scale) == size

    if not _await(page, settled):
        raise windowsmoke.StepFailed(f"{name}: the demo never logged the scale {scale} with the canvas filling the viewport at {size[0]}x{size[1]} device pixels (canvas {rect}, the demo's scale lines {[line for line in _demo_events(_console_text(page.console[start:])) if line.startswith('scale ')]})")
    _await_frame(page, env, wid, rect, size, scale != DEVICE_SCALE, dump_dir, name)


def _drive_css_box_fallback(page: wasmbrowser.LoadedPage, env: dict[str, str], wid: str, dump_dir: str, size: tuple[int, int], zoomed: float) -> None:
    """The page reloaded without devicePixelContentBoxSize, as Safari lacks it, where the window's device size is its CSS box times the ratio: still zoomed at `zoomed` (Chrome and Firefox keep a site's zoom), it must start one texel per pixel at `size`, and zooming back out must keep it so."""
    start = len(page.console)
    page.reload_with_preload("delete ResizeObserverEntry.prototype.devicePixelContentBoxSize;")
    if not _await(page, lambda: WINDOW_LINE in _console_text(page.console[start:])):
        raise windowsmoke.StepFailed("the page reloaded without devicePixelContentBoxSize never logged its window")
    created = [line for line in page.console[start:] if WINDOW_LINE in line]
    if not _logs_scale(["scale " + created[0].rpartition(" scale ")[2]], zoomed):
        raise windowsmoke.StepFailed(f"the reloaded page's window wasn't created at the zoomed scale {zoomed}: {created[0]!r}")
    _resized_and_drawn(page, env, wid, dump_dir, [], "fallback-zoomed-frame", None, zoomed, start)
    _zoom(page, env, "ctrl+minus")
    _scaled_and_drawn(page, env, wid, dump_dir, DEVICE_SCALE, size, "fallback-unzoomed-frame", start)


# The mouse steps' Back and Forward clicks, which safaridriver can't make.
_BACK_FORWARD_CLICKS = (smokeinput.MouseButton(smokeinput.Button.BACK, smokeinput.Motion.TAP), smokeinput.MouseButton(smokeinput.Button.FORWARD, smokeinput.Motion.TAP))


def _drive_mouse(page: wasmbrowser.LoadedPage, browser: browsers.Browser, env: dict[str, str], wid: str, dump_dir: str, expected: list[str]) -> bool:
    """Runs the windowed smoke's mouse steps against the page, appending their expected lines; True when every step's lines arrived, and False after a diagnosis (_diagnose_mouse) when one's didn't. Their moves are in the canvas's device pixels, translated to the screen through where the canvas is on it, which this learns from a listener of its own rather than from the host's reports, so the host's coordinate scaling is checked, not assumed. At the device pixel ratio the browser runs at, X screen pixels are device pixels."""
    # Out of the browser window first, so the steps start with the mouse outside the canvas, as on desktop.
    window = _window_geometry(wid, env)
    leave = leave_point(window.x, window.y, (FIRST_SIZE, RESIZED_SIZE), SCREEN)
    if leave is None:
        raise windowsmoke.StepFailed(f"the browser window at ({window.x}, {window.y}) leaves no room below it on the {SCREEN[0]}x{SCREEN[1]} screen for the mouse to leave it")
    around_window = smokeinput.XdotoolTarget(wid, leave, None)
    viewport = _viewport(page)
    if not viewport:
        raise windowsmoke.StepFailed("the page couldn't say how big its viewport is")

    def mouse_lines() -> list[str]:
        return [event for event in windowsmoke.demo_events(_console_text(page.console)) if event.startswith("mouse ")]

    # Xvfb leaves the pointer mid-screen, still, and the browser opens under it. Where that is over the canvas, which fills the viewport, the page must have seen the mouse enter, as a desktop window opening under a still pointer reports it: an enter the host missed leaves the engine treating the mouse as outside until it leaves and comes back.
    # A tripwire rather than a test: the lost enter it guards against came from a race, so a regression trips it only sometimes.
    location = dict(field.split("=", 1) for field in windowsmoke.xdotool(["getmouselocation", "--shell"], env).split() if "=" in field)
    if "X" not in location or "Y" not in location:
        raise windowsmoke.StepFailed(f"xdotool getmouselocation gave no position: {location!r}")
    pointer = (int(location["X"]), int(location["Y"]))
    if not viewport_contains(window, viewport[1], DEVICE_SCALE, pointer):
        print(f"The enter under a still pointer not checked: the pointer starts at {pointer}, outside the viewport of the browser window at {window}")
    elif not _await(page, lambda: "mouse inside" in mouse_lines()):
        _diagnose_mouse(page, env, around_window, dump_dir, (window.width // 2, window.height // 2))
        raise windowsmoke.StepFailed("the page never saw the mouse it opened under enter its canvas (mouse diagnosis above)")
    _move(page, env, smokeinput.MouseLeave(), around_window)

    def outside() -> bool:
        lines = mouse_lines()
        return not lines or lines[-1] == "mouse outside"

    if not _await(page, outside):
        _diagnose_mouse(page, env, around_window, dump_dir, (window.width // 2, window.height // 2))
        raise windowsmoke.StepFailed("the page never saw the mouse leave its canvas before the mouse steps (mouse diagnosis above)")
    page.evaluate(f"console.log({_MOUSE_STEPS_MARKER!r}); 0")
    page.evaluate("window.addEventListener('pointermove', (event) => { window.smokeMouse = [event.screenX, event.screenY, event.clientX, event.clientY]; }, true); 0")
    # The middle of the viewport, which the canvas fills: the viewport is the bottom of the browser window, below its toolbars, and spans its width. The window's size comes from X, the authority on it, not the page's outerWidth and outerHeight, which Chrome reports wrong for a narrow window.
    first, *rest = windowsmoke.MOUSE_STEPS
    entry = (window.width // 2, window.height - round(viewport[1] * DEVICE_SCALE / 2))
    _move(page, env, smokeinput.MouseMove(*entry), around_window)
    expected += first.expect
    if not _await_events(page, expected):
        _diagnose_mouse(page, env, around_window, dump_dir, entry)
        return False
    # Polled, not read once: the demo's "mouse inside" comes from pointerenter, which Firefox dispatches a refresh tick ahead of the coalesced pointermove.
    sample: object = None

    def sampled() -> bool:
        nonlocal sample
        sample = page.evaluate("window.smokeMouse ?? null")
        return isinstance(sample, list) and len(sample) == 4  # pyright: ignore[reportUnknownArgumentType]

    if not _await(page, sampled):
        raise windowsmoke.StepFailed(f"the smoke's own pointermove listener saw no move into the canvas: {sample!r}")
    assert isinstance(sample, list)
    sample_screen_x, sample_screen_y, client_x, client_y = (float(value) for value in sample)  # pyright: ignore[reportUnknownVariableType, reportUnknownArgumentType]
    # The canvas sits at the viewport's corner (_resized_and_drawn checked), so the viewport's screen origin is the canvas's.
    canvas = smokeinput.XdotoolTarget(wid, leave, (round((sample_screen_x - client_x) * DEVICE_SCALE), round((sample_screen_y - client_y) * DEVICE_SCALE)))
    for step in [*rest, *windowsmoke.MOUSE_LEAVE_STEPS]:
        assert step.action is not None
        _move(page, env, step.action, canvas)
        expected += step.expect
        if not _await_events(page, expected):
            _diagnose_mouse(page, env, around_window, dump_dir, entry)
            return False
    return True


# What the page itself received of the pointer, recorded at the window from when the drive finds the browser window, for _diagnose_mouse: a count of each event type, and the latest events (page milliseconds, type, pointerType, target, client and screen position) with the smoke's own moves marked among them. No pointerrawupdate: listening for it makes Chrome dispatch raw input on top of the aligned events, which would change the timing this watches.
_POINTER_TRACE_KEPT = 200
_POINTER_RECORDER = f"""
window.smokePointer = {{ counts: {{}}, trace: [] }};
window.smokePointerRecord = (entry) => {{
    const trace = window.smokePointer.trace;
    trace.push(entry);
    if (trace.length > {_POINTER_TRACE_KEPT}) {{
        trace.shift();
    }}
}};
for (const type of ['pointerover', 'pointerenter', 'pointermove', 'pointerdown', 'pointerup', 'pointercancel', 'pointerout', 'pointerleave', 'mouseover', 'mousemove', 'mouseout']) {{
    window.addEventListener(type, (event) => {{
        window.smokePointer.counts[type] = (window.smokePointer.counts[type] ?? 0) + 1;
        window.smokePointerRecord([Math.round(performance.now()), type, event.pointerType ?? null, event.target?.id || event.target?.nodeName || String(event.target), event.clientX, event.clientY, event.screenX, event.screenY, event.button, event.buttons]);
    }}, true);
}}
0
"""
# The page's view of the pointer's surroundings: its focus, the canvas's box, what is at the viewport's middle (where the mouse steps enter), and the window's place on the screen.
_POINTER_PAGE_STATE = "JSON.stringify({ now: Math.round(performance.now()), focus: document.hasFocus(), visibility: document.visibilityState, active: document.activeElement?.id || document.activeElement?.nodeName, canvas: (() => { const rect = document.querySelector('canvas')?.getBoundingClientRect(); return rect ? [rect.x, rect.y, rect.width, rect.height] : null; })(), middle: (() => { const element = document.elementFromPoint(innerWidth / 2, innerHeight / 2); return element ? element.id || element.nodeName : null; })(), screen: [screenX, screenY], inner: [innerWidth, innerHeight] })"
# The diagnosis's moves around the mouse steps' entry point, in the browser window's pixels, before it moves out and back in.
_DIAGNOSIS_OFFSETS = ((-40, 0), (-20, -10), (20, 10))


def _mark_pointer(page: wasmbrowser.LoadedPage, args: list[str]) -> None:
    page.evaluate(f"window.smokePointerRecord([Math.round(performance.now()), {json.dumps('smoke: xdotool ' + ' '.join(args))}]); 0")


def _move(page: wasmbrowser.LoadedPage, env: dict[str, str], action: smokeinput.Action, target: smokeinput.XdotoolTarget) -> None:
    """Performs a mouse step's `action` through xdotool, marked among the page's recorded pointer events first."""
    args = smokeinput.xdotool_args(action, target)
    _mark_pointer(page, args)
    windowsmoke.xdotool(args, env)


def _diagnose_mouse(page: wasmbrowser.LoadedPage, env: dict[str, str], window: smokeinput.XdotoolTarget, dump_dir: str, entry: tuple[int, int]) -> None:
    """Prints what the page and the X server show of the pointer once a mouse step's lines haven't arrived, dumps the screen, then moves the mouse around `entry` (pixels of the browser `window`), out to its leave point and back, to see whether later moves reach the page. Their demo lines follow _MOUSE_DIAGNOSIS_MARKER, which keeps them out of the verdict. A step that failed mid-drag leaves its button held through these moves. Each part reports its own failure and the rest still run, since a wedged page or a vanished window is what may be under diagnosis."""
    def section(produce: Callable[[], str]) -> bool:
        try:
            print(f"mouse diagnosis: {produce()}")
            return True
        except (windowsmoke.StepFailed, RuntimeError, OSError) as error:
            print(f"mouse diagnosis: cut short: {type(error).__name__}: {error}")
            return False

    section(lambda: f"the page: {page.evaluate(_POINTER_PAGE_STATE)}")
    section(lambda: f"pointer events the page received, by type: {page.evaluate('JSON.stringify(window.smokePointer.counts)')}")
    section(lambda: f"the latest, oldest first, as [page ms, type, pointerType, target, clientX, clientY, screenX, screenY, button, buttons]: {page.evaluate('JSON.stringify(window.smokePointer.trace)')}")
    section(lambda: f"the X pointer: {windowsmoke.xdotool(['getmouselocation', '--shell'], env).split()}; focused window: {windowsmoke.xdotool(['getwindowfocus'], env).strip()}; the browser window: {window.wid}")
    visible: list[str] = []

    def listed() -> str:
        visible.extend(windowsmoke.xdotool(["search", "--onlyvisible", "--name", ""], env).split())
        return f"visible windows: {visible}"

    section(listed)
    for shown in visible:
        section(lambda shown=shown: f"visible window {shown} {windowsmoke.xdotool(['getwindowname', shown], env).strip()!r}: {windowsmoke.xdotool(['getwindowgeometry', '--shell', shown], env).split()}")
    section(lambda: f"the screen dumped to {windowsmoke.dump_image(windowsmoke.capture_window('root', env), dump_dir, 'web-page-smoke-mouse-screen')}")
    def marked() -> str:
        page.evaluate(f"console.log({json.dumps(_MOUSE_DIAGNOSIS_MARKER)}); 0")
        return "moving the mouse; the demo lines from here on are the diagnosis's"

    # Unmarked, the moves' lines would count toward the verdict.
    if not section(marked):
        return
    around: list[smokeinput.Action] = [smokeinput.MouseMove(entry[0] + dx, entry[1] + dy) for dx, dy in _DIAGNOSIS_OFFSETS]
    for action in [*around, smokeinput.MouseLeave(), around[0]]:
        def moved(action: smokeinput.Action = action) -> str:
            before = len(page.console)
            args = smokeinput.xdotool_args(action, window)
            windowsmoke.xdotool(args, env)
            time.sleep(1.0)
            counts = page.evaluate("JSON.stringify(window.smokePointer.counts)")
            lines = [event for event in windowsmoke.demo_events(_console_text(page.console[before:])) if event.startswith("mouse ")]
            return f"after xdotool {' '.join(args)}: the demo logged {lines}; counts {counts}"
        section(moved)


# The pad the gamepad steps show the page in place of the browser's own (navigator.getGamepads, replaced), as the browser would report a mapped Xbox 360 pad in Firefox's id form, so the steps need no pad: buttons and axes as `samplePad` takes them, which stamps each sample as the browser stamps a change.
_PAD_STUB = """
window.smokePads = [];
window.smokePadStamp = 0;
window.samplePad = (pressed, axes) => {
    window.smokePadStamp += 1;
    window.smokePads = [{ index: 0, id: '045e-028e-Smoke Pad', mapping: 'standard', connected: true, timestamp: window.smokePadStamp, buttons: Array.from({ length: 17 }, (_, at) => ({ value: pressed.includes(at) ? 1 : 0, pressed: pressed.includes(at) })), axes }];
};
Object.defineProperty(navigator, 'getGamepads', { configurable: true, value: () => window.smokePads });
0
"""


def _drive_gamepads(page: wasmbrowser.LoadedPage, expected: list[str]) -> bool:
    """Drives the page's pad sampling with a stubbed pad while the canvas has focus: its appearance with a button held (the press that reveals a pad to a page), the button's release, a stick moved, and its removal, which centres the stick before the pad goes. Runs host.js's sampling and host-web's translation for real; the browser's own pad discovery (its privacy rule) is untested. True when every step's lines arrived."""
    page.evaluate(_PAD_STUB)
    page.evaluate("samplePad([0], [0, 0, 0, 0]); 0")
    expected += ["pad 0 connected 'Smoke Pad' 045e:028e mapped", "pad 0 FaceSouth down"]
    if not _await_events(page, expected):
        return False
    page.evaluate("samplePad([], [0.5, 0, 0, 0]); 0")
    expected += ["pad 0 FaceSouth up", "pad 0 StickLeftX 0.5"]
    if not _await_events(page, expected):
        return False
    page.evaluate("window.smokePads = []; 0")
    expected += ["pad 0 StickLeftX 0", "pad 0 disconnected"]
    return _await_events(page, expected)


# Logged to the page's console by the smoke itself when the text steps begin, so the check that the window never lost focus looks only at them.
_TEXT_STEPS_MARKER = "buckminster-smoke: text steps begin"


def _tap(code: str) -> smokeinput.Key:
    return smokeinput.Key(code, smokeinput.Motion.TAP)


def _drive_text(page: wasmbrowser.LoadedPage, browser: browsers.Browser, press: Callable[[smokeinput.Action], None], expected: list[str], *, pastes: bool) -> bool:
    """Drives the page's text agent, which only the web has: F2 has the demo say a field is editing, so the hidden textarea takes focus; then typing, an IME composition (through the protocol, as no IME runs under Xvfb), Backspace (a key, not text) and, where the driver can write the clipboard (`pastes`), a paste reach the demo as the same records desktop sends, and F3 hands focus back to the canvas. The window counts as focused throughout. True when every step's lines arrived."""
    page.evaluate(f"console.log({_TEXT_STEPS_MARKER!r}); 0")
    press(_tap("F2"))
    expected += ["key F2 down modifiers=None", "key F2 up modifiers=None"]
    if not _await_events(page, expected):
        return False
    if not _await(page, lambda: page.evaluate("document.activeElement !== null && document.activeElement.className === 'buckminster-text-agent'") is True):
        raise windowsmoke.StepFailed("the page's text element never took focus after the demo turned text input on")
    press(_tap("KeyX"))
    expected += ["key KeyX down char=x modifiers=None", "text Typed 'x'", "key KeyX up char=x modifiers=None"]
    if not _await_events(page, expected):
        return False
    if browser.ime:
        page.ime_compose("\u306b")
        expected += ["preedit '\u306b'"]
        if not _await_events(page, expected):
            return False
        # Committing, the browser shows the final text as the composition, then clears it as the text goes in.
        page.ime_commit("\u65e5\u672c")
        expected += ["preedit '\u65e5\u672c'", "preedit ''", "text Composed '\u65e5\u672c'"]
        if not _await_events(page, expected):
            return False
    else:
        print(f"IME composition not driven under {browser.name}: its automation protocol can't (WAITING.md \"WebDriver BiDi: no IME composition\")")
    press(_tap("Backspace"))
    expected += ["key Backspace down modifiers=None", "key Backspace up modifiers=None"]
    if not _await_events(page, expected):
        return False
    if pastes:
        page.write_clipboard("pasted")
        # Control held around the V, as the shared key steps hold modifiers: xdotool's chord form lets Control go first.
        press(smokeinput.Key("ControlLeft", smokeinput.Motion.DOWN))
        press(_tap("KeyV"))
        press(smokeinput.Key("ControlLeft", smokeinput.Motion.UP))
        expected += ["key ControlLeft down modifiers=Control", "key KeyV down char=v modifiers=Control", "text Pasted 'pasted'", "key KeyV up char=v modifiers=Control", "key ControlLeft up modifiers=None"]
        if not _await_events(page, expected):
            return False
    else:
        print(f"Paste not driven under {browser.name}: its driver can't write the clipboard")
    press(_tap("F3"))
    expected += ["key F3 down modifiers=None", "key F3 up modifiers=None"]
    if not _await_events(page, expected):
        return False
    if not _await(page, lambda: page.evaluate("document.activeElement !== null && document.activeElement.tagName === 'CANVAS'") is True):
        raise windowsmoke.StepFailed("the canvas never took focus back after the demo turned text input off")
    _, _, during = _console_text(page.console).partition(_TEXT_STEPS_MARKER)
    if "focus lost" in during:
        raise windowsmoke.StepFailed("the window lost focus while its text element held it; the canvas and the textarea are one window as far as focus goes")
    return True


# Logged to the page's console by the smoke itself when the semantics steps begin.
_SEMANTICS_STEPS_MARKER = "buckminster-smoke: semantics steps begin"

_MIRROR = "document.querySelector('.buckminster-semantics')"


def _drive_semantics(page: wasmbrowser.LoadedPage, press: Callable[[smokeinput.Action], None], expected: list[str], *, tab_leaves: bool) -> bool:
    """Drives the page's accessibility mirror, which only the web has, with the demo's stand-in tree (F4 pushes it, F5 moves its focus on): the mirror shows it with ARIA roles and names and hides the canvas; DOM focus follows the engine's; a click and a focus from assistive tech come back as requests; the textarea moves into the focused field's element while text input is on, and from one field to the next, without the window losing focus; and Tab on the last field leaves the window. True when every step's lines arrived."""
    if "semantics active" not in windowsmoke.demo_events(_console_text(page.console)):
        raise windowsmoke.StepFailed("the page never reported its accessibility mirror active")
    page.evaluate(f"console.log({_SEMANTICS_STEPS_MARKER!r}); 0")
    press(_tap("F4"))
    expected += ["key F4 down modifiers=None", "key F4 up modifiers=None"]
    if not _await_events(page, expected):
        return False
    button = f"{_MIRROR}?.querySelector('[role=button]')"
    if not _await(page, lambda: page.evaluate(f"{button}?.getAttribute('aria-label') === '[demo button]' && document.activeElement === {button}") is True):
        raise windowsmoke.StepFailed(f"the mirror never showed the demo's button with its name and the focus: {page.evaluate(f'{_MIRROR}?.outerHTML ?? null')!r}")
    if page.evaluate("document.querySelector('canvas.buckminster-window').getAttribute('aria-hidden')") != "true":
        raise windowsmoke.StepFailed("the canvas isn't hidden from assistive tech while the mirror shows its contents")
    page.evaluate(f"{button}.click(); 0")
    expected += ["semantic Click on 2"]
    if not _await_events(page, expected):
        return False
    page.evaluate(f"{_MIRROR}.querySelector('[data-node=\"3\"]').focus(); 0")
    expected += ["semantic Focus on 3"]
    if not _await_events(page, expected):
        return False
    press(_tap("F5"))
    press(_tap("F2"))
    expected += ["key F5 down modifiers=None", "key F5 up modifiers=None", "key F2 down modifiers=None", "key F2 up modifiers=None"]
    if not _await_events(page, expected):
        return False
    hosted = "(node) => document.activeElement?.className === 'buckminster-text-agent' && document.activeElement.parentElement?.dataset.node === node"
    if not _await(page, lambda: page.evaluate(f"({hosted})('3')") is True):
        raise windowsmoke.StepFailed("the textarea never moved into the focused field's element when text input turned on")
    press(_tap("KeyX"))
    expected += ["key KeyX down char=x modifiers=None", "text Typed 'x'", "key KeyX up char=x modifiers=None"]
    if not _await_events(page, expected):
        return False
    press(_tap("F5"))
    expected += ["key F5 down modifiers=None", "key F5 up modifiers=None"]
    if not _await_events(page, expected):
        return False
    if not _await(page, lambda: page.evaluate(f"({hosted})('4')") is True):
        raise windowsmoke.StepFailed("the textarea never followed the focus to the next field")
    _, _, during = _console_text(page.console).partition(_SEMANTICS_STEPS_MARKER)
    if "focus lost" in during:
        raise windowsmoke.StepFailed("the window lost focus while the mirror and the textarea held it")
    if not tab_leaves:
        print("Tab out of the window not driven: the driver's browser keeps focus in the page on it")
        return True
    # On the last field, Tab is the browser's: focus leaves the window, and the engine sees no key.
    press(_tap("Tab"))
    expected += ["focus lost"]
    return _await_events(page, expected)


def _resized_and_drawn(page: wasmbrowser.LoadedPage, env: dict[str, str], wid: str, dump_dir: str, expected: list[str], name: str, asked: tuple[int, int] | None, scale: float, start: int) -> tuple[int, int]:
    """Waits for the browser window to reach the size `asked` of it (resize_shortfall), when the step resized it, and for the canvas to fill the viewport, its size in device pixels at the device pixel ratio `scale` logged by the demo as a resize in the console from line `start` on; then for a frame passing at that size; returns the size. Raises StepFailed when the canvas never settles there. A step that resized must wait for the size it asked for, polling, since the page catches up with the X window on its own clock: until it does, it shows its old size, filling the viewport and logged as a resize too."""
    rect: list[float] = []
    viewport: list[float] = []
    shortfall: str | None = None

    def settled() -> bool:
        nonlocal rect, viewport, shortfall
        rect = _canvas_rect(page)
        viewport = _viewport(page)
        size = _device_size(rect, scale)
        if asked is not None:
            shortfall = resize_shortfall(asked, _window_geometry(wid, env), viewport[0], scale) if viewport else "the page couldn't say how big its viewport is"
            if shortfall is not None:
                return False
        return size is not None and _fills_viewport(rect, viewport) and f"resized to {size[0]}x{size[1]}" in _demo_events(_console_text(page.console[start:]))

    if not _await(page, settled):
        raise windowsmoke.StepFailed(f"{name}: " + (shortfall if shortfall is not None else f"the canvas never settled filling the viewport with its size logged as a resize (canvas {rect}, viewport {viewport}, the demo's resize lines {[line for line in _demo_events(_console_text(page.console[start:])) if line.startswith('resized to ')]})"))
    size = _device_size(rect, scale)
    assert size is not None
    expected.append(f"resized to {size[0]}x{size[1]}")
    _await_frame(page, env, wid, rect, size, scale != DEVICE_SCALE, dump_dir, name)
    return size


def _window_geometry(wid: str, env: dict[str, str]) -> Geometry:
    try:
        return parse_geometry(windowsmoke.xdotool(["getwindowgeometry", "--shell", wid], env))
    except ValueError as error:
        raise windowsmoke.StepFailed(str(error)) from error


def _fills_viewport(rect: list[float], viewport: list[float]) -> bool:
    """Whether the canvas's CSS rect fills the viewport from its corner. The viewport's size is reported in whole CSS pixels, which a zoomed page's needn't be, so the sizes agree to within a pixel; the device size each caller checks pins the rest."""
    return len(rect) == 4 and len(viewport) == 2 and rect[:2] == [0.0, 0.0] and abs(rect[2] - viewport[0]) < 1 and abs(rect[3] - viewport[1]) < 1


def _viewport(page: wasmbrowser.LoadedPage) -> list[float]:
    size = page.evaluate("[innerWidth, innerHeight]")
    if not isinstance(size, list) or len(size) != 2:  # pyright: ignore[reportUnknownArgumentType]
        return []
    return [float(value) for value in size]  # pyright: ignore[reportUnknownVariableType, reportUnknownArgumentType]


def _canvas_rect(page: wasmbrowser.LoadedPage) -> list[float]:
    rect = page.evaluate("(() => { const c = document.querySelector('canvas'); if (!c) { return null; } const r = c.getBoundingClientRect(); return [r.x, r.y, r.width, r.height]; })()")
    if not isinstance(rect, list) or len(rect) != 4:  # pyright: ignore[reportUnknownArgumentType]
        return []
    return [float(value) for value in rect]  # pyright: ignore[reportUnknownVariableType, reportUnknownArgumentType]


def _device_size(rect: list[float], scale: float) -> tuple[int, int] | None:
    """The canvas's size in device pixels at the device pixel ratio `scale`, as the page's ResizeObserver reports it."""
    if not rect:
        return None
    return (round(rect[2] * scale), round(rect[3] * scale))


def _await_frame(page: wasmbrowser.LoadedPage, env: dict[str, str], wid: str, rect: list[float], size: tuple[int, int], zoomed: bool, dump_dir: str, name: str) -> None:
    """Polls until the canvas at CSS `rect` passes at `size` device pixels, both as DevTools screenshots it and as the screen shows it; raises StepFailed with the last frame's reasons, dumping it, when none does. DevTools' screenshot renders the page again rather than reading the screen, so it passes a frame the screen may not be showing: the demo's pixel checker is also judged from the X server's pixels, where the canvas fills the viewport, which is the bottom of the browser window and its full width, the browser drawing no frame of its own around it, and the checker sits in its bottom-left corner, clear of the shadow the browser's toolbar casts over the viewport's top rows. DevTools captures only at the browser's own device scale (it renders a zoomed page again without the zoom and resamples), so a `zoomed` page is judged by the pixel checker on the screen alone."""
    deadline = time.monotonic() + _TIMEOUT
    frame: windowsmoke.Image | None = None
    source = "screenshot"
    reasons = ["no screenshot was taken"]
    # Whether the last poll failed on the screen's pixel checker, which the stuck-frame diagnostics explain.
    shown_failed = False
    while time.monotonic() < deadline:
        shown_failed = False
        if not zoomed:
            frame, source = decode_png(page.screenshot_png(rect[0], rect[1], rect[2], rect[3])), "DevTools screenshot"
            reasons = windowsmoke.shot_reasons(frame, size)
        if zoomed or not reasons:
            shown, reasons = _shown_viewport(wid, env, size)
            if shown is not None:
                frame, source = shown, "screen capture"
                reasons = windowsmoke.pixel_checker_reasons(shown)
                shown_failed = bool(reasons)
            if reasons and not zoomed:
                reasons = ["DevTools' screenshot of the page passes, but the screen doesn't: " + reasons[0]]
        if not reasons:
            return
        # Polling for a frame: the page renders on the browser's clock.
        time.sleep(0.5)
    if frame is not None:
        reasons.append(f"last {source} dumped to {windowsmoke.dump_image(frame, dump_dir, f'web-page-smoke-{name}')}")
    if shown_failed:
        try:
            reasons += _resampled_facts(page, env, wid, size)
        except windowsmoke.StepFailed as error:
            reasons.append(f"gathering what the page and the screen say failed: {error}")
    raise windowsmoke.StepFailed(f"{name}: after {_TIMEOUT}s of screenshots: " + "; ".join(reasons))


def _shown_viewport(wid: str, env: dict[str, str], size: tuple[int, int]) -> tuple[windowsmoke.Image | None, list[str]]:
    """The bottom `size` of the browser window as the X server shows it, which is the viewport when the canvas fills it at that many device pixels; None with the reason when the window can't hold it."""
    window = windowsmoke.capture_window(wid, env)
    if window.width != size[0]:
        return None, [f"the browser window shows {window.width}x{window.height}, not the width of a {size[0]}x{size[1]} canvas filling its width"]
    if window.height < size[1]:
        return None, [f"the browser window shows {window.width}x{window.height}, too short for a {size[0]}x{size[1]} canvas filling its width"]
    top = window.height - size[1]
    stride = window.width * 3
    return windowsmoke.Image(size[0], size[1], b"".join(window.rgb[(top + y) * stride:(top + y + 1) * stride] for y in range(size[1]))), []


def _checker_extent(frame: windowsmoke.Image) -> str:
    """The box, in shown pixels, of what isn't the clear color in the corner the pixel checker sits in: 16 pixels square when shown one texel per pixel, larger when stretched."""
    clear = windowsmoke.clear_color_srgb()
    corner = 4 * windowsmoke.PIXEL_CHECKER_ORIGIN + windowsmoke.PIXEL_CHECKER_SIZE
    found = [(x, y) for y in range(max(0, frame.height - corner), frame.height) for x in range(min(corner, frame.width)) if not windowsmoke.color_matches(frame.pixel(x, y), clear)]
    if not found:
        return "nothing but the clear color in the pixel checker's corner"
    xs, ys = [x for x, _ in found], [y for _, y in found]
    return f"the pixel checker's corner differs from the clear color over x {min(xs)}..{max(xs)}, y {min(ys)}..{max(ys)} of {frame.width}x{frame.height}"


def _resampled_facts(page: wasmbrowser.LoadedPage, env: dict[str, str], wid: str, size: tuple[int, int]) -> list[str]:
    """What the page and the X server say when the shown frame stays resampled: the page's ratio and the canvas's sizes, whether the shown frame still changes (the demo's cube spins), how big the checker is shown, and whether resizing the window 2 pixels narrower and back, which reconfigures the surface, recovers it."""
    facts = page.evaluate("(() => { const c = document.querySelector('canvas'); const r = c.getBoundingClientRect(); return `devicePixelRatio ${devicePixelRatio}, canvas attributes ${c.width}x${c.height}, CSS box ${r.width}x${r.height} at ${r.x},${r.y}, viewport ${innerWidth}x${innerHeight}`; })()")
    lines = [f"the page says: {facts}"]
    first, _ = _shown_viewport(wid, env, size)
    time.sleep(1.0)
    second, _ = _shown_viewport(wid, env, size)
    if first is not None and second is not None:
        lines.append("the shown frame " + ("changed" if first.rgb != second.rgb else "didn't change") + " over a second")
        lines.append(_checker_extent(second))
    window = windowsmoke.capture_window(wid, env)
    start = len(page.console)
    windowsmoke.xdotool(["windowsize", "--sync", wid, str(window.width - 2), str(window.height)], env)
    time.sleep(2.0)
    windowsmoke.xdotool(["windowsize", "--sync", wid, str(window.width), str(window.height)], env)
    time.sleep(2.0)
    # Console lines arrive only with the driver's protocol traffic.
    page.evaluate("0")
    after, reasons = _shown_viewport(wid, env, size)
    if after is not None:
        reasons = windowsmoke.pixel_checker_reasons(after)
    extent = f"; {_checker_extent(after)}" if after is not None else ""
    lines.append("after resizing the window 2 pixels narrower and back, the pixel checker is " + ("shown one texel per pixel" if not reasons else "still wrong: " + "; ".join(reasons)) + f"{extent} (the demo logged {[line for line in _demo_events(_console_text(page.console[start:])) if line.startswith(('resized to ', 'scale '))]})")
    return lines


def _await_events(page: wasmbrowser.LoadedPage, expected: list[str]) -> bool:
    """Waits until the demo's lines meet `expected` or contradict it; True when met."""
    def outcome() -> tuple[int, str | None]:
        return windowsmoke.match_events(_demo_events(_console_text(page.console)), expected)

    _await(page, lambda: outcome()[1] is not None or outcome()[0] == len(expected))
    return outcome() == (len(expected), None)


def _await(page: wasmbrowser.LoadedPage, done: Callable[[], bool]) -> bool:
    """Polls `done` until it holds or the timeout passes. Each poll evaluates in the page, since console lines arrive only with the driver's protocol traffic."""
    deadline = time.monotonic() + _TIMEOUT
    while time.monotonic() < deadline:
        page.evaluate("0")
        if done():
            return True
        time.sleep(0.1)
    return done()
