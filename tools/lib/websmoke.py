"""The web page smoke: the demo project's web executable, published and loaded in a headed Chrome on an Xvfb of its own, must open its window as a canvas and draw its frame on it, with nothing on the console at warning level or above. The pixels are judged by the windowed smoke's verdict (windowsmoke.shot_reasons), since both show the same demo frame: the same clear color, sRGB-encoded on both, and the same content inside it.

Headed because headless Chrome both loses the WebGPU device when a canvas frame is acquired and leaves canvases blank in screenshots (wasmbrowser._ChromePipe)."""

import dataclasses
import os
import struct
import time
import zlib

from lib import wasmbrowser
from lib import windowsmoke

# The demo logs this when its window is up (demo/usergame's ModuleDemoWindowed), the sign the project's code ran in the page.
WINDOW_LINE = "ModuleDemoWindowed: window "
# The demo's window as it opens, the windowed smoke's first shot.
WINDOW_SIZE = windowsmoke.STEPS[0].shot
_TIMEOUT = 60.0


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


def console_reasons(console: list[str]) -> list[str]:
    """Why the page's console fails the smoke: any error, warning or uncaught exception (the engine's Warn and Error records reach the console's error stream), and a missing window line."""
    reasons = [f"the page logged: {line}" for line in console if line.startswith(("error:", "warning:", "exception:", "assert:"))]
    if not any(WINDOW_LINE in line for line in console):
        reasons.append(f"the page never logged its window ({WINDOW_LINE!r}): the project's code didn't run, or didn't get as far")
    return reasons


@dataclasses.dataclass
class Outcome:
    console: list[str]
    reasons: list[str]


def run(chrome: str, page_dir: str, dump_dir: str) -> Outcome:
    """Load the page and wait for its first passing frame, or time out with the last frame's reasons (that frame is dumped into dump_dir)."""
    assert WINDOW_SIZE is not None
    os.makedirs(dump_dir, exist_ok=True)
    with windowsmoke.xvfb(os.path.join(dump_dir, "xvfb.log")) as display:
        with wasmbrowser.open_page(chrome, page_dir, "index.html", display) as page:
            deadline = time.monotonic() + _TIMEOUT
            shot: bytes | None = None
            frame_reasons = ["the page never showed a canvas"]
            while time.monotonic() < deadline and frame_reasons:
                time.sleep(0.5)
                rect = page.evaluate("(() => { const c = document.querySelector('canvas'); if (!c) { return null; } const r = c.getBoundingClientRect(); return [r.x, r.y, r.width, r.height]; })()")
                if not isinstance(rect, list) or len(rect) != 4:  # pyright: ignore[reportUnknownArgumentType]
                    continue
                x, y, width, height = (float(value) for value in rect)  # pyright: ignore[reportUnknownVariableType, reportUnknownArgumentType]
                shot = page.screenshot_png(x, y, width, height)
                frame_reasons = windowsmoke.shot_reasons(decode_png(shot), WINDOW_SIZE)
            console = list(page.console)
    if frame_reasons and shot is not None:
        with open(os.path.join(dump_dir, "web-page-smoke.png"), "wb") as handle:
            handle.write(shot)
    return Outcome(console=console, reasons=console_reasons(console) + frame_reasons)
