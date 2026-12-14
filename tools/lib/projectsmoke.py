"""The generic project smokes: the run every project gets from the tooling, whatever its code does, so a project can't go unrun. A desktop run starts the project's executable windowed in an X session of its own (xsession) on lavapipe, waits for its first frame, lets it run DWELL seconds, then asks each of its windows to close, as a window manager's close button does, and requires a clean exit: code 0, the host's exit sentinel after at least one tick, nothing on stderr. A web run loads the project's published page in a headed browser, on whatever screen the caller gives it, waits for its first frame, lets it run DWELL seconds, and requires a console with nothing at warning level or above; a canvas has no close request, so the web run has no shutdown to judge. The evidence of a first frame is the RLL's first-present record (websmoke.FIRST_PRESENT). Either run also requires the engine's record of its initialized modules (MODULES_INITIALIZED) to name every package module of the project's closure, which the caller derives from the project (projectgen), so a package listed is a module started, with code or without. The pure verdicts are pinned by projectsmoke_test.py."""

import os
import subprocess
import time
from collections.abc import Callable

from lib import browsers
from lib import desktopsmoke
from lib import timing
from lib import wasmbrowser
from lib import websmoke
from lib import windowsmoke
from lib import xsession

# How long a run goes on past its first frame before it's judged, so a project that logs a warning or an error, or a desktop one that crashes, after its first frame fails too.
DWELL = 3.0
# How long a run may take to show its first frame, and a desktop host to exit once asked to close.
_START_TIMEOUT = 60.0
_EXIT_TIMEOUT = 30.0
# The display scale the desktop run uses: the windowed smoke covers scaling.
_DESKTOP_SCALE = 1.0
# What the desktop run needs from the system: an Xvfb, the desktop host's keyboard library, a window search, the close request's libX11, and lavapipe.
_DESKTOP_PREREQUISITES = [xsession.XVFB, xsession.XDOTOOL, xsession.XKBCOMMON, xsession.LIBX11, xsession.LAVAPIPE]


# The start of the engine's record of its initialized modules (src/core/cs/Engine.cs ModulesInitialized, which projectsmoke_test pins to this).
MODULES_INITIALIZED = "modules initialized:"


def _present_reasons(lines: list[str]) -> list[str]:
    return [] if websmoke.presented(lines) else [f"the RLL never logged a surface's first present ('{websmoke.FIRST_PRESENT}'): the project never drew a frame"]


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


def judge_web(console: list[str], modules: list[str]) -> list[str]:
    """Why a web run's console fails it, or an empty list for a pass. `modules` are the full type names of the project's package modules."""
    return websmoke.console_errors(console) + _present_reasons(console) + _modules_reasons(console, modules)


@timing.timed_judged("smoke")
def run_desktop(dotnet: str, dll: str, cwd: str, log_dir: str, modules: list[str]) -> windowsmoke.Outcome:
    """Runs a project's built desktop executable `dll` windowed and judges it, `modules` being its package modules' full type names; the Xvfb's log goes into `log_dir`. Raises RuntimeError when Xvfb fails to start."""
    missing = xsession.missing(_DESKTOP_PREREQUISITES)
    if missing:
        return windowsmoke.Outcome("", "", missing)
    os.makedirs(log_dir, exist_ok=True)
    with xsession.xvfb(os.path.join(log_dir, "xvfb.log"), xsession.SCREEN) as display:
        env = xsession.host_env(display, _DESKTOP_SCALE)
        print(f"Executing on {display} with {env['VK_DRIVER_FILES']}: {dotnet} {dll}")
        host = subprocess.Popen([dotnet, dll], cwd=cwd, env=env, stdout=subprocess.PIPE, stderr=subprocess.PIPE, encoding="utf-8", errors="replace")
        try:
            assert host.stdout is not None and host.stderr is not None
            stdout = xsession.OutputCollector(host.stdout)
            stderr = xsession.OutputCollector(host.stderr)
            try:
                broke_off = _drive_desktop(host, stdout, display, env)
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


def _drive_desktop(host: subprocess.Popen[str], stdout: xsession.OutputCollector, display: str, env: dict[str, str]) -> str | None:
    """Waits for the first frame, dwells, asks every window of the host to close, and waits for the host to exit. Returns why the smoke had to end the run, or None once the host exited by itself."""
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
    windows = _host_windows(host.pid, env)
    if not windows:
        return "the host has no visible window to ask to close"
    xsession.request_close(display, windows)
    try:
        host.wait(timeout=_EXIT_TIMEOUT)
    except subprocess.TimeoutExpired:
        return f"the desktop host was still running {_EXIT_TIMEOUT}s after each of its windows was asked to close: it ignores close requests, which the engine's demos must honor, or its loop hung"
    return None


def _host_windows(pid: int, env: dict[str, str]) -> list[int]:
    """The host's visible X windows, found by the _NET_WM_PID winit sets on them. xdotool exits 1 when it finds none, which is an answer here, not a failure."""
    completed = subprocess.run(["xdotool", "search", "--onlyvisible", "--pid", str(pid)], env=env, capture_output=True, text=True, timeout=_EXIT_TIMEOUT)
    if completed.returncode not in (0, 1):
        raise RuntimeError(f"xdotool search failed with exit code {completed.returncode}: {completed.stderr.strip()}")
    return [int(window) for window in completed.stdout.split()]


@timing.timed_judged("page")
def run_web(browser: browsers.Browser, executable: str, page_dir: str, screen: wasmbrowser.Screen, isolated: bool, modules: list[str]) -> websmoke.Outcome:
    """Loads the published page in `page_dir` in `browser` on `screen`, headed (isolated as wasmbrowser.PageOpener's: a threaded web variant's page needs it), and judges its console, `modules` being the project's package modules' full type names, once it has drawn and run DWELL seconds more, or once it has had _START_TIMEOUT seconds to draw."""
    with browser.open_page(executable, page_dir, "index.html", screen, None, isolated) as page:
        try:
            _poll(page, lambda: websmoke.presented(page.console), _START_TIMEOUT)
            if websmoke.presented(page.console):
                _poll(page, lambda: False, DWELL)
            broke_off: list[str] = []
        except (RuntimeError, TimeoutError) as error:
            # The page or the browser broke under the driver; the console so far is what explains it.
            broke_off = [f"the smoke couldn't drive the page: {error}"]
        console = list(page.console)
    return websmoke.Outcome(console, broke_off + judge_web(console, modules))


def _poll(page: wasmbrowser.LoadedPage, done: Callable[[], bool], seconds: float) -> None:
    """Polls `done` for up to `seconds`. Each poll evaluates in the page, since console lines arrive only with the driver's protocol traffic."""
    deadline = time.monotonic() + seconds
    while not done() and time.monotonic() < deadline:
        page.evaluate("0")
        time.sleep(0.1)
