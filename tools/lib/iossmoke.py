"""What the demo is put through in the iOS Simulator beyond any project's run (projectsmoke.run_ios, which calls these). In its window: its pixels, then another app taking the screen and the demo coming back, which must suspend the engine, resume it and leave it drawing. Headless: ending by itself, shutdown included."""

import os
import time

from lib import simulator
from lib import websmoke
from lib import windowsmoke

# Apple's Settings, which every simulator has.
_OTHER_APP = "com.apple.Preferences"
# What the demo logs (src/test-projects/usergame/ModuleDemoWindowed.cs) as it leaves the screen and as it returns.
LEAVING = ["focus lost", "app suspended"]
RETURNING = ["app resumed", "focus gained"]
# How long the app stays in the background, long enough that iOS has stopped it.
_AWAY = 5.0
_TIMEOUT = 60.0
# Seconds iOS may take, once the demo has the focus again, to show nothing but the demo's frame. In 180 returns on GitHub's runners it took under three, but for one whose screenshot itself took longer.
SETTLE = 10.0


def drive_window(device: simulator.Simulator, bundle_id: str, output_dir: str, app: simulator.RunningApp) -> list[str]:
    """Why the demo running as `app` failed, or an empty list for a pass; its screenshots go into `output_dir`."""
    reasons = _screen_reasons(device, os.path.join(output_dir, "demo.png"))
    before = len(windowsmoke.demo_events(app.stdout()))
    device.bring_up(_OTHER_APP)
    if missing := _await_events(app, before, LEAVING):
        return [*reasons, missing]
    time.sleep(_AWAY)
    device.bring_up(bundle_id)
    if missing := _await_events(app, before, LEAVING + RETURNING):
        return [*reasons, missing]
    returned = os.path.join(output_dir, "demo-returned.png")
    reasons += [f"back from the background, {reason}" for reason in _settled_reasons(device, returned)]
    later = os.path.join(output_dir, "demo-returned-later.png")
    device.screenshot(later)
    # The demo's content turns all the time, while the frame it left the screen with would stay as it was. Only the content tells: iOS's home indicator fades over a frozen frame too.
    if windowsmoke.content(_shot(returned)) == windowsmoke.content(_shot(later)):
        reasons.append("back from the background, two screenshots in a row show the same content: the demo draws no new frames")
    return reasons


def drive_headless(app: simulator.RunningApp) -> list[str]:
    """Waits for the demo running headless as `app` to end, which projectsmoke then judges by its exit line."""
    deadline = time.monotonic() + _TIMEOUT
    while app.running():
        if time.monotonic() > deadline:
            return [f"the demo, which ends by itself, was still running {_TIMEOUT}s later: it never quit, or its shutdown hung"]
        time.sleep(0.2)
    return []


def _screen_reasons(device: simulator.Simulator, path: str) -> list[str]:
    device.screenshot(path)
    return windowsmoke.shot_reasons(_shot(path), simulator.SCREEN, [simulator.CUTOUT, simulator.HOME_INDICATOR, simulator.CORNER_SQUARE])


def _settled_reasons(device: simulator.Simulator, path: str) -> list[str]:
    """As _screen_reasons, of the first screenshot that passes, or of the first one begun SETTLE seconds in or later. Each one passed over is printed with its reasons.

    The demo has the focus before iOS has finished showing it. Until then the screen can hold the other app, the demo's frame resampled by the zoom's last steps, or iOS's own still picture of the demo, whose colors are off (#76C69D for the clear color). No line of iOS's log marks the end of all three, so any frame that fails is waited out, whatever its reasons: one the demo itself drew wrong passes too, if it is right again in time."""
    back = time.monotonic()
    while True:
        # When the screenshot was asked for, not when it had been judged, which can take ten seconds by itself on GitHub's runners.
        waited = time.monotonic() - back
        reasons = _screen_reasons(device, path)
        if not reasons:
            return []
        if waited >= SETTLE:
            return [f"{waited:.1f}s after it came back, {reason}" for reason in reasons]
        print(f"{waited:.1f}s after the demo came back its frame wasn't as it should be yet, so another screenshot is taken: {'; '.join(reasons)}")


def _shot(path: str) -> windowsmoke.Image:
    with open(path, "rb") as handle:
        return websmoke.decode_png(handle.read())


def _await_events(app: simulator.RunningApp, skipped: int, expected: list[str]) -> str | None:
    """Waits until the demo's events past the first `skipped` are `expected`. Returns what came instead, or None."""
    deadline = time.monotonic() + _TIMEOUT
    while True:
        running = app.running()
        events = windowsmoke.demo_events(app.stdout())[skipped:]
        if events == expected:
            return None
        if not running or time.monotonic() > deadline or len(events) >= len(expected):
            return f"the demo logged {events} as another app took the screen and gave it back, expected {expected}{'' if running else '; it had ended by then'}"
        time.sleep(0.2)
