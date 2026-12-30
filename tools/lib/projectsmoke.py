"""The generic project smokes: the run every project gets from the tooling, whatever its code does, so a project can't go unrun. A desktop run starts the project's executable windowed, on Linux in an X session of its own (xsession) on lavapipe, on macOS on the session's own desktop (macsession), waits for its first frame, lets it run DWELL seconds, then asks each of its windows to close, as a window manager's close button does, and requires a clean exit: code 0, the host's exit sentinel after at least one tick, nothing on stderr. A web run loads the project's published page in a headed browser, on whatever screen the caller gives it, waits for its first frame, lets it run DWELL seconds, and requires a console with nothing at warning level or above; a canvas has no close request, so the web run has no shutdown to judge. The evidence of a first frame is the RLL's first-present record (websmoke.FIRST_PRESENT). A headless run starts the project's executable with --headless, waits for the engine to be ready (ENGINE_READY), the game's load included, lets it run DWELL seconds, then ends it unless it exited by itself, which is judged by its exit code and sentinel; it requires nothing on stderr, and neither a frame nor a clean shutdown, since a headless run has no frame and nothing in it need quit. So a run that hangs once the engine is ready, or never ticks, still passes: a headless run logs nothing per tick to check. Every run also requires the engine's record of its initialized modules (MODULES_INITIALIZED) to name every package module of the project's closure, which the caller derives from the project (projectgen), so a package listed is a module started, with code or without, windowed or headless. The pure verdicts are pinned by projectsmoke_test.py."""

import contextlib
import enum
import os
import subprocess
import tempfile
import time
from collections.abc import Callable, Generator, Mapping
from typing import Protocol, TypeVar

from lib import androidapp
from lib import androidemulator
from lib import browsers
from lib import desktopsmoke
from lib import iosapp
from lib import macsession
from lib import projectgen
from lib import simulator
from lib import timing
from lib import util
from lib import wasmbrowser
from lib import websmoke
from lib import windowsmoke
from lib import xsession

# How long a run goes on past its first frame before it's judged, so a project that logs a warning or an error, or a desktop one that crashes, after its first frame fails too.
DWELL = 3.0
# How long a run may take to show its first frame, and a desktop host to exit once asked to close.
_START_TIMEOUT = 60.0
_EXIT_TIMEOUT = 30.0
# The same for an app in the iOS Simulator, whose C# is interpreted and whose first launch is slow.
_IOS_START_TIMEOUT = 180.0
# And on the Android emulator, whose first launch of an app takes seconds.
_ANDROID_START_TIMEOUT = 120.0
# The display scale the desktop run uses: the windowed smoke covers scaling.
_DESKTOP_SCALE = 1.0
# What the desktop run needs from the system: an Xvfb, the desktop host's keyboard library, a window search and the close request's libX11 (its software Vulkan driver comes from provisioning, softvulkan).
_DESKTOP_PREREQUISITES = [xsession.XVFB, xsession.XDOTOOL, xsession.XKBCOMMON, xsession.LIBX11]


# The start of the engine's record of its initialized modules (src/core/cs/Engine.cs ModulesInitialized, which projectsmoke_test pins to this).
MODULES_INITIALIZED = "modules initialized:"
# The engine's record that every module and the game started, so the game has loaded (src/core/cs/Engine.cs Ready, which projectsmoke_test pins to this).
ENGINE_READY = "engine ready"


def _present_reasons(lines: list[str]) -> list[str]:
    return [] if websmoke.presented(lines) else [f"the RLL never logged a surface's first present ('{websmoke.FIRST_PRESENT}'): the project never drew a frame"]


def _ready_reasons(lines: list[str]) -> list[str]:
    return [] if any(ENGINE_READY in line for line in lines) else [f"the engine never logged that it was ready ('{ENGINE_READY}'): a module or the game never finished starting"]


def _modules_reasons(lines: list[str], modules: list[str]) -> list[str]:
    """Why the run's record of its initialized modules lacks any of `modules` (full type names), or an empty list when it names them all."""
    records = [line.split(MODULES_INITIALIZED, 1)[1] for line in lines if MODULES_INITIALIZED in line]
    if not records:
        return [f"the engine never logged its initialized modules ('{MODULES_INITIALIZED}'): the modules never all initialized"]
    initialized = {name.strip() for name in records[0].split(",")}
    missing = [module for module in modules if module not in initialized]
    return [f"the project's packages declare {', '.join(missing)}, which never initialized (initialized:{records[0]})"] if missing else []


def judge_desktop(returncode: int, stdout: str, stderr: str, modules: list[str]) -> list[str]:
    """Why a desktop run that exited failed, or an empty list for a pass. `modules` are the full type names of the project's package modules."""
    lines = stdout.splitlines()
    return desktopsmoke.returncode_reasons(returncode) + desktopsmoke.sentinel_reasons(stdout, 1) + _present_reasons(lines) + _modules_reasons(lines, modules) + desktopsmoke.stderr_reasons(stderr)


def judge_headless(returncode: int | None, stdout: str, stderr: str, modules: list[str]) -> list[str]:
    """Why a headless run failed, or an empty list for a pass. `returncode` is None when the run was still going when the smoke ended it, which is no failure; a run that exited by itself is judged by how. `modules` are the full type names of the project's package modules."""
    exited = [] if returncode is None else desktopsmoke.returncode_reasons(returncode) + desktopsmoke.sentinel_reasons(stdout, 1)
    lines = stdout.splitlines()
    return exited + _ready_reasons(lines) + _modules_reasons(lines, modules) + desktopsmoke.stderr_reasons(stderr)


def judge_phone(ended: bool, headless: bool, stdout: str, stderr: str, modules: list[str]) -> list[str]:
    """Why a run on a phone's simulator or emulator failed, or an empty list for a pass. An app has no close request, or not on every phone, and its launcher can't see an exit code, so a run still going when the smoke ended it passes as a web run does, and one that `ended` by itself is judged by its exit sentinel. `modules` are the full type names of the project's package modules."""
    lines = stdout.splitlines()
    return (desktopsmoke.sentinel_reasons(stdout, 1) if ended else []) + (_ready_reasons(lines) if headless else _present_reasons(lines)) + _modules_reasons(lines, modules) + desktopsmoke.stderr_reasons(stderr)


def judge_web(console: list[str], modules: list[str]) -> list[str]:
    """Why a web run's console fails it, or an empty list for a pass. `modules` are the full type names of the project's package modules."""
    return websmoke.console_errors(console) + _present_reasons(console) + _modules_reasons(console, modules)


@contextlib.contextmanager
def storage_variables() -> Generator[dict[str, str], None, None]:
    """What a run of a game on this machine adds to its environment, for as long as it lasts: a storage of its own (Buckminster.Storage), so no test writes among the files of whoever runs it, or of another test."""
    with tempfile.TemporaryDirectory(prefix="buckminster-storage-") as folder:
        yield {"BUCKMINSTER_STORAGE": os.path.realpath(folder)}


class DesktopSession(Protocol):
    """Where a desktop run's windows show, and the platform's verbs for them: the environment the host runs in, its windows found by its pid, and a close request to each, as the window's close button makes."""

    env: dict[str, str]
    # Where the host runs, for the log.
    where: str

    def windows(self, pid: int) -> list[str]:
        """The host's visible windows, as ids request_close takes; empty when it has none."""
        ...

    def request_close(self, windows: list[str]) -> None:
        """Asks each of `windows` to close. Raises RuntimeError when the request can't be made."""
        ...

    def request_quit(self, pid: int) -> None:
        """Asks the host to quit as the platform's user does, where the platform has an app-wide Quit. Raises RuntimeError when the request can't be made."""
        ...


class _XvfbSession:
    """An Xvfb of the run's own, with lavapipe: windows found by the _NET_WM_PID winit sets on them, closed by WM_DELETE_WINDOW as a window manager's close button does."""

    def __init__(self, display: str, env: dict[str, str]) -> None:
        self.display = display
        self.env = env
        self.where = f"{display} with {env['VK_DRIVER_FILES']}"

    def windows(self, pid: int) -> list[str]:
        # xdotool exits 1 when it finds none, which is an answer here, not a failure.
        completed = subprocess.run(["xdotool", "search", "--onlyvisible", "--pid", str(pid)], env=self.env, capture_output=True, text=True, timeout=_EXIT_TIMEOUT)
        if completed.returncode not in (0, 1):
            raise RuntimeError(f"xdotool search failed with exit code {completed.returncode}: {completed.stderr.strip()}")
        return completed.stdout.split()

    def request_close(self, windows: list[str]) -> None:
        xsession.request_close(self.display, [int(window) for window in windows])

    def request_quit(self, pid: int) -> None:
        raise RuntimeError("X11 has no app-wide Quit")


@contextlib.contextmanager
def _xvfb_session(log_dir: str) -> Generator[DesktopSession, None, None]:
    """The Linux session; the Xvfb's log goes into `log_dir`. Raises RuntimeError when Xvfb fails to start."""
    with xsession.xvfb(os.path.join(log_dir, "xvfb.log"), xsession.SCREEN) as display:
        yield _XvfbSession(display, xsession.host_env(display, _DESKTOP_SCALE))


@contextlib.contextmanager
def _mac_session() -> Generator[DesktopSession, None, None]:
    yield macsession.Session()


class Ending(enum.Enum):
    """How the smoke asks the host to end."""

    # Each window's close button.
    CLOSE = "close"
    # The platform's app-wide Quit (macOS's app menu), which the host turns into a close request on each window.
    QUIT = "quit"


@timing.timed_judged("smoke")
def run_desktop(dotnet: str, dll: str, cwd: str, log_dir: str, modules: list[str], ending: Ending) -> windowsmoke.Outcome:
    """Runs a project's built desktop executable `dll` windowed and judges it, `modules` being its package modules' full type names, asking it to end by `ending`; its session's logs go into `log_dir`. Raises RuntimeError when the session fails to start."""
    on_linux = util.platformswitch(linux=True, windows=None, mac=False)
    if on_linux is None:
        raise RuntimeError("the project smoke has no desktop session on Windows yet: its row is NOT RUN there")
    access = None if on_linux else macsession.access_problem()
    missing = xsession.missing(_DESKTOP_PREREQUISITES) if on_linux else [] if access is None else [access]
    if missing:
        return windowsmoke.Outcome("", "", missing)
    os.makedirs(log_dir, exist_ok=True)
    with (_xvfb_session(log_dir) if on_linux else _mac_session()) as session, storage_variables() as storage:
        print(f"Executing on {session.where}: {dotnet} {dll}")
        host = subprocess.Popen([dotnet, dll], cwd=cwd, env={**session.env, **storage}, stdout=subprocess.PIPE, stderr=subprocess.PIPE, encoding="utf-8", errors="replace")
        try:
            assert host.stdout is not None and host.stderr is not None
            stdout = xsession.OutputCollector(host.stdout)
            stderr = xsession.OutputCollector(host.stderr)
            try:
                broke_off = _drive_desktop(host, stdout, session, ending)
            except (RuntimeError, subprocess.TimeoutExpired) as error:
                broke_off = f"the smoke couldn't drive the host: {error}"
            if broke_off is not None:
                # The smoke ended the run, so the exit code and the missing sentinel are its doing; what the host wrote still counts.
                xsession.stop(host)
            stdout.join(_EXIT_TIMEOUT)
            stderr.join(_EXIT_TIMEOUT)
            if broke_off is not None:
                return windowsmoke.Outcome(stdout.text(), stderr.text(), [broke_off, *desktopsmoke.stderr_reasons(stderr.text())])
            assert host.returncode is not None
            return windowsmoke.Outcome(stdout.text(), stderr.text(), judge_desktop(host.returncode, stdout.text(), stderr.text(), modules))
        finally:
            xsession.stop(host)


@timing.timed_judged("smoke")
def run_headless(dotnet: str, dll: str, cwd: str, modules: list[str]) -> windowsmoke.Outcome:
    """Runs a project's built desktop executable `dll` with --headless and judges it, `modules` being its package modules' full type names."""
    command = [dotnet, dll, "--headless"]
    print("Executing: " + " ".join(command))
    with storage_variables() as storage:
        host = subprocess.Popen(command, cwd=cwd, env={**os.environ, **storage}, stdout=subprocess.PIPE, stderr=subprocess.PIPE, encoding="utf-8", errors="replace")
        try:
            assert host.stdout is not None and host.stderr is not None
            stdout = xsession.OutputCollector(host.stdout)
            stderr = xsession.OutputCollector(host.stderr)
            broke_off = _drive_headless(host, stdout)
            # None while it still runs after the dwell, when ending it is the smoke's doing, not a failure.
            returncode = host.poll()
            xsession.stop(host)
            stdout.join(_EXIT_TIMEOUT)
            stderr.join(_EXIT_TIMEOUT)
            if broke_off is not None:
                return windowsmoke.Outcome(stdout.text(), stderr.text(), [broke_off, *desktopsmoke.stderr_reasons(stderr.text())])
            return windowsmoke.Outcome(stdout.text(), stderr.text(), judge_headless(returncode, stdout.text(), stderr.text(), modules))
        finally:
            xsession.stop(host)


class PhoneApp(Protocol):
    """An app launched on a phone's simulator or emulator."""

    def running(self) -> bool: ...

    def stdout(self) -> str: ...

    def stderr(self) -> str: ...

    def terminate(self) -> None:
        """Ends the app, which may have ended by itself."""
        ...

    def crash_report(self) -> str | None:
        """What the system says of how the app ended, or None when that is nothing."""
        ...


PhoneAppT = TypeVar("PhoneAppT", bound=PhoneApp)


@timing.timed_judged("smoke")
def run_ios(device: simulator.Simulator, layout: projectgen.Layout, headless: bool, drive: Callable[[simulator.RunningApp], list[str]] | None, variables: Mapping[str, str], output_dir: str) -> windowsmoke.Outcome:
    """Runs a project's app, installed on `device`, with `variables` in its environment (_run_phone). The app's output goes to files in `output_dir`, with a screenshot of a run that draws. Raises simulator.SimulatorError when the device won't run it."""
    app = device.launch(iosapp.bundle_id(layout), _phone_arguments(headless), variables, output_dir)
    print(f"Launched {' '.join([layout.executable, *_phone_arguments(headless)])} on the simulator {device.udid}, pid {app.pid}")
    return _run_phone(app, layout, headless, _IOS_START_TIMEOUT, drive, lambda: device.screenshot(os.path.join(output_dir, "screen.png")))


@timing.timed_judged("smoke")
def run_android(device: androidemulator.Device, layout: projectgen.Layout, package: str, headless: bool, drive: Callable[[androidapp.RunningApp], list[str]] | None, output_dir: str) -> windowsmoke.Outcome:
    """Runs a project's app, installed on `device` under the id `package` (_run_phone), and fails it too for an app Android found frozen, and for output Android's log lost. Raises androidemulator.DeviceError, or androidapp.LaunchError, when the device won't run it."""
    os.makedirs(output_dir, exist_ok=True)
    app = androidapp.launch(device, package, _phone_arguments(headless))
    print(f"Launched {' '.join([layout.executable, *_phone_arguments(headless)])} on the Android device, pid {app.pid}")

    def screenshot() -> None:
        with open(os.path.join(output_dir, "screen.png"), "wb") as handle:
            handle.write(device.screenshot_png())

    outcome = _run_phone(app, layout, headless, _ANDROID_START_TIMEOUT, drive, screenshot)
    frozen = app.frozen()
    outcome.reasons.extend([*([] if frozen is None else [f"Android found the app frozen:\n{frozen}"]), *app.log_problems()])
    for name, text in (("stdout.log", outcome.stdout), ("stderr.log", outcome.stderr)):
        with open(os.path.join(output_dir, name), "w", encoding="utf-8") as handle:
            handle.write(text)
    return outcome


def _phone_arguments(headless: bool) -> list[str]:
    return ["--headless"] if headless else []


def _run_phone(app: PhoneAppT, layout: projectgen.Layout, headless: bool, start_timeout: float, drive: Callable[[PhoneAppT], list[str]] | None, screenshot: Callable[[], None]) -> windowsmoke.Outcome:
    """Judges an app just launched once it has drawn, or headless become ready, and run DWELL seconds more. `drive`, when given, then acts on the running app and returns why that failed it."""
    def started() -> bool:
        stdout = app.stdout()
        return ENGINE_READY in stdout if headless else websmoke.presented(stdout.splitlines())

    broke_off: list[str] = []
    try:
        deadline = time.monotonic() + start_timeout
        while not started() and app.running():
            if time.monotonic() > deadline:
                broke_off = [f"{'the engine was never ready' if headless else 'no first frame'} within {start_timeout}s"]
                break
            time.sleep(0.2)
        deadline = time.monotonic() + (0 if broke_off else DWELL)
        while app.running() and time.monotonic() < deadline:
            time.sleep(0.2)
        # While it still runs, ending it is the smoke's doing, not a failure.
        ended = not app.running()
        if not headless and not ended:
            screenshot()
        if drive is not None and not ended and not broke_off:
            broke_off = drive(app)
            ended = not app.running()
    finally:
        app.terminate()
    stdout, stderr = app.stdout(), app.stderr()
    reasons = broke_off + judge_phone(ended, headless, stdout, stderr, list(layout.modules))
    if ended and desktopsmoke.sentinel_ticks(stdout) is None and (crash := app.crash_report()) is not None:
        reasons.append(f"the app crashed:\n{crash}")
    return windowsmoke.Outcome(stdout, stderr, reasons)


def _drive_headless(host: subprocess.Popen[str], stdout: xsession.OutputCollector) -> str | None:
    """Waits for the engine to be ready, then dwells. Returns why the smoke had to end the run early, or None."""
    deadline = time.monotonic() + _START_TIMEOUT
    while ENGINE_READY not in stdout.text():
        remaining = deadline - time.monotonic()
        if host.poll() is not None:
            # Exited before the engine was ready: the verdict names what's missing.
            return None
        if remaining <= 0:
            return f"the engine was never ready within {_START_TIMEOUT}s"
        stdout.wait(min(remaining, 1.0))
    try:
        host.wait(timeout=DWELL)
    except subprocess.TimeoutExpired:
        pass
    return None


def _drive_desktop(host: subprocess.Popen[str], stdout: xsession.OutputCollector, session: DesktopSession, ending: Ending) -> str | None:
    """Waits for the first frame, dwells, asks every window of the host to close (or the host to quit), and waits for the host to exit. Returns why the smoke had to end the run, or None once the host exited by itself."""
    deadline = time.monotonic() + _START_TIMEOUT
    while not websmoke.presented(stdout.text().splitlines()):
        remaining = deadline - time.monotonic()
        if host.poll() is not None:
            # Exited before its first frame: the verdict names what's missing.
            return None
        if remaining <= 0:
            return f"no first frame within {_START_TIMEOUT}s"
        stdout.wait(min(remaining, 1.0))
    try:
        host.wait(timeout=DWELL)
        # A project that quits by itself within the dwell is judged like one that was asked to: by how it exited.
        return None
    except subprocess.TimeoutExpired:
        pass
    windows = session.windows(host.pid)
    if not windows:
        return "the host has no visible window to ask to close"
    if ending is Ending.QUIT:
        session.request_quit(host.pid)
    else:
        session.request_close(windows)
    try:
        host.wait(timeout=_EXIT_TIMEOUT)
    except subprocess.TimeoutExpired:
        asked = "it was asked to quit" if ending is Ending.QUIT else "each of its windows was asked to close"
        return f"the desktop host was still running {_EXIT_TIMEOUT}s after {asked}: it ignores close requests, which the engine's own projects must honor, or its loop hung"
    return None


@timing.timed_judged("page")
def run_web(browser: browsers.Browser, executable: str, page_dir: str, screen: wasmbrowser.Screen, isolated: bool, modules: list[str], drive: Callable[[wasmbrowser.LoadedPage], list[str]] | None) -> websmoke.Outcome:
    """Loads the published page in `page_dir` in `browser` on `screen`, headed (isolated as wasmbrowser.PageOpener's: a threaded web variant's page needs it), and judges its console, `modules` being the project's package modules' full type names, once it has drawn and run DWELL seconds more, or once it has had _START_TIMEOUT seconds to draw. `drive`, when given, then takes the page further, returning why that failed; what the page logs meanwhile is its to judge."""
    with browser.open_page(executable, page_dir, "index.html", screen, None, isolated) as page:
        try:
            _poll(page, lambda: websmoke.presented(page.console), _START_TIMEOUT)
            if websmoke.presented(page.console):
                _poll(page, lambda: False, DWELL)
            reasons = judge_web(list(page.console), modules)
            if drive is not None and not reasons:
                reasons = drive(page)
        except (RuntimeError, TimeoutError) as error:
            # The page or the browser broke under the driver; the console so far is what explains it.
            reasons = [f"the smoke couldn't drive the page: {error}", *judge_web(list(page.console), modules)]
        console = list(page.console)
    return websmoke.Outcome(console, reasons)


# How the app fixture names each run it counts in its storage (src/test-projects/fixture-app/UsergameFixtureApp.cs).
def fixture_run(run: int, on_device: int, cached: int, kept: bool) -> str:
    """All but how often it was suspended before, which the line ends with."""
    return f"UsergameFixtureApp: run {run}, steps ({101 - run}, {2 * run}), on this device {on_device}, cached {cached}, kept {kept}, suspended "


def drive_second_run(app: PhoneApp) -> list[str]:
    """Why the app fixture's second run on a phone, its first having been the headless one, didn't find what that saved, or an empty list for a pass."""
    # Up to what depends on how the first run ended.
    line = "UsergameFixtureApp: run 2, steps (99, 4), on this device 2, cached 2, "
    deadline = time.monotonic() + _EXIT_TIMEOUT
    while line not in app.stdout():
        if time.monotonic() > deadline:
            return [f"the app never logged {line!r}, what its first run saved"]
        time.sleep(0.2)
    return []


# What a browser that stores nothing does to a page that asks.
_REFUSES_STORAGE = "IDBFactory.prototype.open = () => { throw new Error('the smoke refuses storage'); };"


def drive_web_storage(automated: bool, page: wasmbrowser.LoadedPage) -> list[str]:
    """Why the app fixture's page doesn't keep what it saves, or an empty list for a pass: once reloaded it finds its first run and what it saved as the page was hidden, but nothing in its cache, and in a browser that refuses to store anything it runs all the same, says so, and logs an error. A browser that isn't `automated` as far as hiding a page and running a script before it, as Safari isn't, is only reloaded."""
    def logged(line: str, since: int) -> bool:
        _poll(page, lambda: any(line in entry for entry in page.console[since:]), _START_TIMEOUT)
        return any(line in entry for entry in page.console[since:])

    if not logged(line := fixture_run(1, 1, 1, True), 0):
        return [f"the page never logged {line!r}"]
    with page.hidden() if automated else contextlib.nullcontext():
        # Time for the page to hear of it, save and have the browser store it.
        _poll(page, lambda: False, 1.0)
    since = len(page.console)
    page.reload()
    if not logged(line := fixture_run(2, 2, 1, True), since):
        return [f"the reloaded page never logged {line!r}, what it saved before"]
    # Once at least: the reload hides the page too, but no browser promises to store what is saved then, and Safari doesn't.
    if automated and any(f"{line}0 times" in entry for entry in page.console[since:]):
        return ["the reloaded page lost what it saved as it was hidden"]
    if errors := websmoke.console_errors(page.console):
        return errors
    if not automated:
        return []
    since = len(page.console)
    page.reload_with_preload(_REFUSES_STORAGE)
    if not logged(line := fixture_run(1, 1, 1, False), since):
        return [f"in a browser that refuses storage the page never logged {line!r}"]
    if not logged("the smoke refuses storage", since):
        return ["in a browser that refuses storage the page logged no error saying so"]
    return []


def _poll(page: wasmbrowser.LoadedPage, done: Callable[[], bool], seconds: float) -> None:
    """Polls `done` for up to `seconds`. Each poll evaluates in the page, since console lines arrive only with the driver's protocol traffic."""
    deadline = time.monotonic() + seconds
    while not done() and time.monotonic() < deadline:
        page.evaluate("0")
        time.sleep(0.1)
