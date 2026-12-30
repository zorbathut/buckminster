"""What three of the engine's projects are put through on an Android device beyond any project's run (projectsmoke.run_android, which calls these). The demo: its pixels, real input, and everything Android does to an app's screen, through which one run must go on. The phone fixture: what the demo isn't made for, Back with a dialog open, a start cut short and a save that takes too long. The app fixture: exported, as a player has it."""

import os
import re
import time
from collections.abc import Callable
from typing import TypeVar

from lib import androidapp
from lib import androidemulator
from lib import androidinput
from lib import desktopsmoke
from lib import projectsmoke
from lib import websmoke
from lib import windowsmoke

T = TypeVar("T")

_TIMEOUT = 60.0
# How long the app stays in the background, long enough that Android has stopped it.
_AWAY = 3.0
# What the demo logs (src/test-projects/usergame/ModuleDemoWindowed.cs) as it leaves the screen and as it returns.
LEAVING = ["focus lost", "app suspended"]
RETURNING = ["app resumed", "focus gained"]
# A launch as if by a tool that wants the app anew: Android replaces its activity, over the run.
_REPLACING = "-f 0x10008000"
# The device's command that waits until the app has printed its exit line, when its activity begins to close.
_AWAIT_EXIT_LINE = f"logcat -T 1 -m 1 --regex=BUCKMINSTER-EXIT -s {androidapp.STDOUT_TAG} > /dev/null"
# Android's note of an activity's having stopped, with how many milliseconds the app took over it.
_STOPPED = re.compile(r"wm_on_stop_called: \[.*,(\d+)\]")
# Half of what Android's UI thread waits there for a run (src/host-android/rust/app.rs), and far more than it takes without one.
_STOP_LIMIT = 2000

# The phone fixture's lines (src/test-projects/fixture-phone/ModuleFixturePhone.cs), and the host's of a save that took too long (src/host-android/rust/app.rs).
_STARTING = "a slow start"
_DIALOG_OPEN = "a dialog is open"
_DIALOG_CLOSED = "Back closed the dialog"
_CLOSE_REQUESTED = "close requested"
_SUSPENDED = "ModuleFixturePhone: suspended"
_SLOW_SAVE_NEXT = "the next save is slow"
_SLOW_SAVE_DONE = "the slow save is done"
_SLOW_SHUTDOWN_NEXT = "the shutdown will be slow"
_SLOW_SHUTDOWN = "a slow shutdown"
_SAVE_TOO_SLOW = "android app: the game took more than"


class _Failed(Exception):
    """The drive can't go on; the message says why."""


# --- The demo ---


def drive_demo(device: androidemulator.Device, output_dir: str, app: androidapp.RunningApp) -> list[str]:
    """Why the demo running as `app` failed, or an empty list for a pass; its screenshots go into `output_dir`. The run ends by Escape, the demo's own way to quit."""
    try:
        _DemoDrive(device, output_dir, app).run()
    except _Failed as error:
        return [str(error)]
    return []


def drive_demo_headless(app: androidapp.RunningApp) -> list[str]:
    """Waits for the demo running headless as `app` to end, which projectsmoke then judges by its exit line."""
    try:
        _await(lambda: not app.running(), "the demo, which ends by itself, to end: it never quit, or its shutdown hung")
    except _Failed as error:
        return [str(error)]
    return []


class _DemoDrive:
    def __init__(self, device: androidemulator.Device, output_dir: str, app: androidapp.RunningApp) -> None:
        self._device = device
        self._output_dir = output_dir
        self._app = app
        self._seen = 0

    def run(self) -> None:
        # What it logged as it started, its focus last.
        self._expect("starting", ["focus gained"])
        self._drawing("started", androidemulator.SCREEN)
        self._input()
        self._recreated()
        self._turned()
        self._rescaled()
        self._replaced_while_away(self._quit_and_relaunch())
        self._quit_for_good()

    def _input(self) -> None:
        self._device.shell("input tap 300 500")
        self._expect("a tap", ["touch 1 down at 300,500", "touch 1 up at 300,500"])
        androidinput.two_fingers(self._device, (300, 500), (700, 900))
        self._expect("two fingers", ["touch 2 down at 300,500", "touch 3 down at 700,900", "touch 2 up at 300,500", "touch 3 up at 700,900"])
        androidinput.keyboard(self._device, "KEY_A")
        self._expect("a keyboard's A", ["key KeyA down char=a modifiers=None", "key KeyA up char=a modifiers=None"])
        androidinput.mouse(self._device, [[("EV_REL", "REL_X", 20)], [("EV_KEY", "BTN_RIGHT", 1)], [("EV_KEY", "BTN_RIGHT", 0)], [("EV_REL", "REL_WHEEL", 1)]])
        at = r"at [\d.]+,[\d.]+ modifiers=None"
        # The pointer goes with the mouse, when it is unplugged.
        self._expect("a mouse", ["mouse inside", rf"mouse Right down {at}", rf"mouse Right up {at}", rf"mouse wheel 0,1 {at}", "mouse outside"])

    def _recreated(self) -> None:
        """What Android does to an app's screen, through which the game's run goes on: it is told of each as of a trip to the background."""
        self._device.shell("input keyevent KEYCODE_HOME")
        self._expect("another app taking the screen", LEAVING)
        time.sleep(_AWAY)
        self._launch("")
        self._expect("coming back", RETURNING)
        self._drawing("returned", androidemulator.SCREEN)
        # Which nothing in the demo takes.
        self._device.shell("input keyevent KEYCODE_BACK")
        self._expect("Back putting the app away", LEAVING)
        self._launch("")
        self._expect("coming back after Back", RETURNING)
        # The one setting the app has Android make its activity anew for (src/host-android-app/cs/GameActivity.cs).
        self._device.shell("settings put system font_scale 1.3")
        self._expect("Android making its activity anew", LEAVING + RETURNING)
        self._drawing("recreated", androidemulator.SCREEN)
        self._launch(_REPLACING)
        self._expect("a second launch replacing its activity", LEAVING + RETURNING)
        self._drawing("replaced", androidemulator.SCREEN)

    def _turned(self) -> None:
        width, height = androidemulator.SCREEN
        for turned, size in ((1, (height, width)), (0, (width, height))):
            # Which turns auto-rotation off too: a device just booted has it back on after its reset.
            self._device.shell(f"wm user-rotation lock {turned}")
            self._await_but_focus(f"resized to {size[0]}x{size[1]}")
            self._drawing(f"turned-{turned}", size)

    def _rescaled(self) -> None:
        """The user makes everything on the screen larger, and back, for which Android keeps the activity."""
        for command, density in (("wm density 480", 480), ("wm density reset", androidemulator.DENSITY)):
            self._device.shell(command)
            self._await_but_focus(f"scale {density / 160:g}")

    def _await_but_focus(self, change: str) -> None:
        """The one event of a change to the screen, and the focus still the app's, which Android may take and give back meanwhile."""
        def changed() -> bool:
            events = self._events()[self._seen:]
            focus = [event for event in events if event.startswith("focus ")]
            if [event for event in events if event not in focus] != [change] or focus[-1:] == ["focus lost"]:
                return False
            self._seen += len(events)
            return True
        try:
            _await(changed, f"the demo to log {change!r} and nothing but its focus besides")
        except _Failed as error:
            raise _Failed(f"{error}; it logged {self._events()[self._seen:]}") from error

    def _quit_and_relaunch(self) -> androidapp.RunningApp:
        """Launched again while its last activity closes, the app comes up as a new run, in a process of its own, which this returns."""
        position = self._device.log_position()
        self._device.shell(f"input keyevent KEYCODE_ESCAPE; {_AWAIT_EXIT_LINE}; {androidapp.start_command(self._app.package, [], fresh=False)}")
        _await(lambda: not self._app.running(), "the demo to end after Escape")
        after = _await(lambda: _successor(self._device, self._app, position), "the demo launched while quitting to start anew")
        _await(lambda: websmoke.presented(after.stdout().splitlines()), "the demo launched while quitting to draw")
        _clean(after)
        return after

    def _replaced_while_away(self, app: androidapp.RunningApp) -> None:
        """The app replaced from the background, where Android closes its activity ahead of making the next: the run goes on in that one, or ends for it to have a run of its own, by which comes first. Either way the player gets the game."""
        self._device.shell("input keyevent KEYCODE_HOME")
        time.sleep(_AWAY)
        position = self._device.log_position()
        self._launch(_REPLACING)
        self._drawing("replaced-while-away", androidemulator.SCREEN)
        newest = androidapp.find(self._device, app.package, position) or app
        for run in {app.pid: app, newest.pid: newest}.values():
            _clean(run)
        if newest.pid != app.pid and desktopsmoke.sentinel_ticks(app.stdout()) is None:
            raise _Failed(f"the demo replaced while away ended without its exit line; its output ends {app.stdout()[-1500:]!r}")
        newest.terminate()

    def _quit_for_good(self) -> None:
        """Launched again as it runs and then quit, the app stays closed: that launch had its game."""
        app = androidapp.launch(self._device, self._app.package, [])
        _await(lambda: websmoke.presented(app.stdout().splitlines()), "the demo to draw")
        self._launch("")
        time.sleep(_AWAY)
        position = self._device.log_position()
        self._device.shell("input keyevent KEYCODE_ESCAPE")
        _await(lambda: not app.running(), "the demo to end after Escape")
        _clean(app)
        time.sleep(_AWAY)
        if (again := _successor(self._device, app, position)) is not None:
            raise _Failed(f"the demo, launched while it ran and then quit, started again by itself, as process {again.pid}")

    def _events(self) -> list[str]:
        """What the demo logged, but for a key's repeats, which Android makes when it is slow to pass on that the key came up."""
        return [event for event in windowsmoke.demo_events(self._app.stdout()) if "(repeat)" not in event]

    def _launch(self, flags: str) -> None:
        self._device.shell(f"{androidapp.start_command(self._app.package, [], fresh=False)} {flags}")

    def _expect(self, what: str, expected: list[str]) -> None:
        """Waits until the demo's events since the last wait are `expected`, regular expressions where one isn't its text."""
        events: list[str] = []

        def matched() -> bool:
            nonlocal events
            running = self._app.running()
            events = self._events()[self._seen:]
            if len(events) > len(expected) or not all(event == pattern or re.fullmatch(pattern, event) for event, pattern in zip(events, expected)):
                raise _Failed(f"{what}: the demo logged {events}, expected {expected}")
            if len(events) < len(expected) and not running:
                raise _Failed(f"{what}: the demo ended, having logged {events}, expected {expected}")
            return len(events) == len(expected)

        try:
            _await(matched, f"the demo to log {expected}")
        except _Failed as error:
            raise _Failed(f"{error}; it logged {events}" if str(error).startswith("waited") else str(error)) from error
        self._seen += len(expected)

    def _drawing(self, name: str, size: tuple[int, int]) -> None:
        """The demo's frame fills the screen, and it draws new ones: its content turns all the time."""
        first = self._shot(name)

        def drawn() -> bool:
            nonlocal first
            first = self._shot(name)
            return not windowsmoke.shot_reasons(websmoke.decode_png(first), size)

        try:
            # What the system slides over the app as its screen changes takes a moment to go.
            _await(drawn, "the demo's frame")
        except _Failed as error:
            reasons = windowsmoke.shot_reasons(websmoke.decode_png(first), size)
            raise _Failed(f"{name}: " + "; ".join(reasons)) from error
        # Its content alone tells: a system bar can fade over a frozen frame.
        shown = windowsmoke.content(websmoke.decode_png(first))
        _await(lambda: windowsmoke.content(websmoke.decode_png(self._shot(f"{name}-later"))) != shown, f"{name}: the demo to draw another frame")

    def _shot(self, name: str) -> bytes:
        png = self._device.screenshot_png()
        with open(os.path.join(self._output_dir, f"{name}.png"), "wb") as handle:
            handle.write(png)
        return png


# --- The phone fixture ---


def drive_fixture(device: androidemulator.Device, output_dir: str, app: androidapp.RunningApp) -> list[str]:
    """Why the phone fixture failed, or an empty list for a pass: Back in the run `app`, then runs of its own."""
    del output_dir
    try:
        _back(device, app)
        _start_cut_short(device, app.package)
        _slow_save(device, app.package)
        for flags in ("", _REPLACING):
            _launched_as_it_shuts_down(device, app.package, flags)
        _refused(device, app.package)
    except _Failed as error:
        return [str(error)]
    return []


def _back(device: androidemulator.Device, app: androidapp.RunningApp) -> None:
    _await_line(app, _DIALOG_OPEN)
    device.shell("input keyevent KEYCODE_BACK")
    _await_line(app, _DIALOG_CLOSED)
    time.sleep(_AWAY)
    if _SUSPENDED in app.stdout():
        raise _Failed("the Back that closed the dialog put the app away too")
    device.shell("input keyevent KEYCODE_BACK")
    _await_line(app, _SUSPENDED)
    device.shell(androidapp.start_command(app.package, [], fresh=False))
    device.shell("input keyevent KEYCODE_X")
    _await(lambda: not app.running(), "the fixture, back after Back, to quit")
    if _CLOSE_REQUESTED in app.stdout():
        raise _Failed("a Back asked the fixture's window to close")


def _start_cut_short(device: androidemulator.Device, package: str) -> None:
    """Home, in the middle of a start: the engine comes up off the screen, with no window, and draws once it is back."""
    app = androidapp.launch(device, package, [])
    _await_line(app, _STARTING)
    if _DIALOG_OPEN in app.stdout():
        raise _Failed("the fixture's start was over before it could be cut short")
    device.shell("input keyevent KEYCODE_HOME")
    _await_line(app, _DIALOG_OPEN)
    time.sleep(_AWAY)
    if websmoke.presented(app.stdout().splitlines()):
        raise _Failed("the fixture drew while off the screen")
    device.shell(androidapp.start_command(package, [], fresh=False))
    _await(lambda: websmoke.presented(app.stdout().splitlines()), "the fixture, off the screen as it started, to draw once back")
    _clean(app)
    app.terminate()


def _slow_save(device: androidemulator.Device, package: str) -> None:
    """A save longer than Android's UI thread waits: it goes on, saying so, the save is finished, and so is the way back."""
    app = androidapp.launch(device, package, [])
    _await(lambda: websmoke.presented(app.stdout().splitlines()), "the fixture to draw")
    device.shell("input keyevent KEYCODE_S")
    _await_line(app, _SLOW_SAVE_NEXT)
    device.shell("input keyevent KEYCODE_HOME")
    _await_line(app, _SLOW_SAVE_DONE)
    # The one error a run here may log, which also shows that Rust's reach the log's error stream.
    if _SAVE_TOO_SLOW not in app.stderr():
        raise _Failed(f"the host didn't log an error for a save past what Android's UI thread waits; the error stream had {app.stderr()!r}")
    if (frozen := app.frozen()) is not None:
        raise _Failed(f"Android took the app for frozen as it saved:\n{frozen}")
    device.shell(androidapp.start_command(package, [], fresh=False))
    device.shell("input keyevent KEYCODE_BACK")
    _await_line(app, _DIALOG_CLOSED)
    app.terminate()


def _launched_as_it_shuts_down(device: androidemulator.Device, package: str, flags: str) -> None:
    """The app launched while the engine shuts down has missed the run, and gets one of its own: whether Android makes an activity for it, as with _REPLACING for `flags`, or gives it to the one that is closing, as a player's launch is."""
    app = androidapp.launch(device, package, [])
    _await_line(app, _DIALOG_OPEN)
    _await(lambda: websmoke.presented(app.stdout().splitlines()), "the fixture to draw")
    device.shell("input keyevent KEYCODE_Q")
    _await_line(app, _SLOW_SHUTDOWN_NEXT)
    position = device.log_position()
    device.shell(f"input keyevent KEYCODE_X; logcat -T {position} -m 1 --regex='{_SLOW_SHUTDOWN}' -s {androidapp.STDOUT_TAG} > /dev/null; {androidapp.start_command(package, [], fresh=False)} {flags}")
    after = _await(lambda: _successor(device, app, position), "the fixture, launched as it shut down, to start anew")
    _await_line(after, _DIALOG_OPEN)
    if desktopsmoke.sentinel_ticks(app.stdout()) is None:
        raise _Failed(f"the fixture launched as it shut down never finished that; its output ends {app.stdout()[-1500:]!r}")
    for run in (app, after):
        _clean(run)
    after.terminate()


def _refused(device: androidemulator.Device, package: str) -> None:
    """An argument the app doesn't know ends it at once, its screen's going waiting for nothing."""
    position = device.log_position()
    app = androidapp.launch(device, package, ["foo"])
    _await(lambda: not app.running(), "the fixture, launched with an argument it doesn't know, to end")
    if "unknown argument 'foo'" not in app.stderr():
        raise _Failed(f"the fixture didn't say what was wrong with its argument; its error stream had {app.stderr()!r}")
    log = device.shell(f"logcat -b events -d -T {position} --pid={app.pid} -s wm_on_stop_called", timeout=60)
    stops = [int(took) for took in _STOPPED.findall(log)]
    if not stops:
        raise _Failed(f"Android doesn't say how long the refused fixture took to stop: {log[-1500:]!r}")
    if max(stops) > _STOP_LIMIT:
        raise _Failed(f"the fixture took {max(stops)}ms to leave the screen after refusing its argument, so it waited for a run it never had")


def _successor(device: androidemulator.Device, app: androidapp.RunningApp, since: str) -> androidapp.RunningApp | None:
    """The app's next process, once it has one that goes by the app's name, which a new one doesn't at first."""
    found = androidapp.find(device, app.package, since)
    return found if found is not None and found.pid != app.pid and found.running() else None


# --- An exported app ---


# What the app fixture fills its window with (src/test-projects/fixture-app/content/decs/fill.xml).
_FILL = (40, 120, 200)


def drive_exported(device: androidemulator.Device, output_dir: str, run: int, on_device: int, app: androidapp.RunningApp) -> list[str]:
    """Why the app fixture, as players get it, failed its `run`th run by what it saved, and the `on_device`th since it was first installed on this device, or an empty list for a pass: what it saved is one run on, in every part, and it fills a screen that its project.xml turned on its side. X quits it."""
    try:
        # Every run before it was suspended as it quit.
        _await_line(app, f"{projectsmoke.fixture_run(run, on_device, on_device, True)}{run - 1} times")
        width, height = androidemulator.SCREEN

        def filled() -> bool:
            png = device.screenshot_png()
            with open(os.path.join(output_dir, "filled.png"), "wb") as handle:
                handle.write(png)
            image = websmoke.decode_png(png)
            return (image.width, image.height) == (height, width) and all(image.pixel(x, y) == _FILL for x in (0, height // 2, height - 1) for y in (0, width // 2, width - 1))

        _await(filled, f"the app to fill a {height}x{width} screen with {_FILL}")
        device.shell("input keyevent KEYCODE_X")
        _await(lambda: not app.running(), "the app to end after X")
    except _Failed as error:
        return [str(error)]
    return []


def back_up_and_restore(device: androidemulator.Device, package: str, apk: str) -> None:
    """Runs the app and leaves it for the home screen, has Android back it up as it would to the player's Google account, but on the device itself, removes the app with all its files, and installs it again, which restores the backup, as on a new phone."""
    # In the background, as a player leaves it: Android passes over an app that was stopped by force, as the smokes end one.
    app = androidapp.launch(device, package, [])
    try:
        _await(lambda: websmoke.presented(app.stdout().splitlines()), "the app to draw")
        device.shell("input keyevent KEYCODE_HOME")
        # Time for it to save.
        time.sleep(_AWAY)
        _clean(app)
    except _Failed as error:
        raise androidemulator.DeviceError(f"the app wasn't ready to be backed up: {error}") from error
    before = _selected_transport(device)
    enabled = "currently enabled" in device.shell("bmgr enabled")
    device.shell("bmgr enable true && settings put secure backup_local_transport_parameters is_encrypted=true")
    device.shell(f"bmgr transport {_LOCAL_BACKUPS}")
    if _selected_transport(device) != _LOCAL_BACKUPS:
        raise androidemulator.DeviceError(f"this Android has no {_LOCAL_BACKUPS}, to back an app up without a Google account: {device.shell('bmgr list transports')}")
    try:
        told = device.shell(f"bmgr backupnow {package}", timeout=120)
        if f"Package {package} with result: Success" not in told:
            raise androidemulator.DeviceError(f"Android didn't back up {package}: {told}")
        device.uninstall(package)
        device.install(apk)
    finally:
        device.shell(f"bmgr transport {before} && settings delete secure backup_local_transport_parameters && bmgr enable {str(enabled).lower()}")


# Android's own, which keeps the backups on the device.
_LOCAL_BACKUPS = "com.android.localtransport/.LocalTransport"


def _selected_transport(device: androidemulator.Device) -> str:
    """Where Android's backups go, marked with a star among those it could use."""
    selected = [line.strip().removeprefix("* ") for line in device.shell("bmgr list transports").splitlines() if line.strip().startswith("* ")]
    if len(selected) != 1:
        raise androidemulator.DeviceError(f"expected one selected backup transport, found {selected}")
    return selected[0]


# --- Waiting ---


def _clean(app: androidapp.RunningApp) -> None:
    """That a run the drive started itself, which projectsmoke doesn't judge, logged no error."""
    app.stdout()
    if problems := [*desktopsmoke.stderr_reasons(app.stderr()), *app.log_problems()]:
        raise _Failed("; ".join([*problems, app.stderr()]))


def _await_line(app: androidapp.RunningApp, line: str) -> None:
    def printed() -> bool:
        running = app.running()
        if line in app.stdout():
            return True
        if not running:
            raise _Failed(f"the app ended without logging {line!r}; its output ends {app.stdout()[-1500:]!r}")
        return False
    _await(printed, f"the app to log {line!r}")


def _await(met: Callable[[], T | None], what: str) -> T:
    """Waits for `met` to give something, and returns that."""
    deadline = time.monotonic() + _TIMEOUT
    while not (found := met()):
        if time.monotonic() > deadline:
            raise _Failed(f"waited {_TIMEOUT:.0f}s for {what}")
        time.sleep(0.2)
    return found
