"""Firefox's page driver for the browser cells (wasmbrowser.PageOpener): WebDriver BiDi over a WebSocket on localhost, the only automation protocol Firefox speaks since CDP was removed. One code path for Linux and Windows, since a socket needs no inherited fds.

What the evidence behind its launch configuration found (Firefox 161): on Windows, headless Firefox has no WebGPU at all, so any page that renders runs headed; on Linux, WebGPU is off until `dom.webgpu.enabled`, and headless WebGPU canvases screenshot blank. With no GPU, Linux Firefox's default adapter is the software one, which the driver pins to lavapipe so the browser goldens see the native goldens' rasterizer."""

import base64
import contextlib
import json
import os
import shutil
import subprocess
import sys
import time
from collections.abc import Generator, Mapping

from lib import gpuvalidation
from lib import nosync
from lib import softvulkan
from lib import util
from lib import wasmbrowser
from lib import websocket

# Launch configuration, written into each run's fresh profile as user.js, which Firefox reads before anything starts.
_PREFS: dict[str, object] = {
    # WebGPU is off by default on Linux (161); a no-op where it already ships.
    "dom.webgpu.enabled": True,
    # Firefox blocklists WebGPU on adapters it doesn't trust, which includes a GPU-less Windows runner's (Hyper-V video, WARP underneath): there requestAdapter returns null without it. A no-op on an adapter it allows.
    "gfx.webgpu.ignore-blocklist": True,
    # The pin holds only if the browser never updates itself, and an update check mid-run would be traffic and a prompt.
    "app.update.disabledForTesting": True,
    "app.update.auto": False,
    # Nothing may open a tab or a bar over the page: first-run and privacy pages take the active tab (the page smoke then sees its window lose focus), and a default-browser bar resizes the viewport.
    "browser.shell.checkDefaultBrowser": False,
    "browser.startup.homepage_override.mstone": "ignore",
    "browser.startup.page": 0,
    "datareporting.policy.dataSubmissionEnabled": False,
    "toolkit.telemetry.reportingpolicy.firstRun": False,
    "trailhead.firstrun.didSeeAboutWelcome": True,
    "browser.aboutwelcome.enabled": False,
    # A suite's long synchronous stretch would otherwise put a slow-script bar over the page.
    "dom.max_script_run_time": 0,
    "dom.max_chrome_script_run_time": 0,
    # Windows throttles a window it thinks is covered, which on a developer's desktop is most of the time.
    "widget.windows.window_occlusion_tracking.enabled": False,
    # The title bar is left to the window manager, as Chrome's is under the page smoke's Xvfb, which runs none, so there is no frame at all. Firefox's own (tabs in the title bar) frames its X window in a 5-pixel border on Linux, GTK's client-side decorations, which a capture of the window includes, so its pixels would no longer end where the viewport does. Elsewhere it only moves the tab strip below a native title bar.
    "browser.tabs.inTitlebar": 0,
    # The automation endpoint only, with nothing else remote.
    "remote.active-protocols": 1,
}
_WINDOW_SIZE = ("--width", "1024", "--height", "768")
_COMMAND_TIMEOUT = 30.0
# The BiDi listener's address, which Firefox writes into the profile once it listens.
_SERVER_FILE = "WebDriverBiDiServer.json"


def user_js(device_scale: float | None, overrides: Mapping[str, object] | None) -> str:
    """The profile's user.js: _PREFS, and the device pixel ratio, pinned to 1 when none is asked for so the desktop's display scaling (Windows) never becomes the page's; then `overrides`, for a run that configures the browser otherwise."""
    prefs = dict(_PREFS)
    prefs["layout.css.devPixelsPerPx"] = f"{1.0 if device_scale is None else float(device_scale)}"
    prefs.update(overrides or {})
    return "".join(f"user_pref({json.dumps(name)}, {json.dumps(value)});\n" for name, value in sorted(prefs.items()))


def read_server_port(profile_dir: str) -> int | None:
    """The BiDi port from the profile's server file, or None until Firefox has written it whole. Raises on a file that parses but names no port, which no wait would fix."""
    try:
        with open(os.path.join(profile_dir, _SERVER_FILE), encoding="utf-8") as handle:
            server = json.load(handle)
    except FileNotFoundError:
        return None
    except json.JSONDecodeError:
        # Caught mid-write; the next poll reads it whole.
        return None
    port = server.get("ws_port") if isinstance(server, dict) else None  # pyright: ignore[reportUnknownMemberType, reportUnknownVariableType]
    if not isinstance(port, int):
        raise RuntimeError(f"Firefox's {_SERVER_FILE} names no port: {server!r}")
    return port


# BiDi's console methods and levels onto Chrome's words (wasmbrowser.LoadedPage.console), which name a console call by its method: console.log is "log" whatever its level, and console.warn "warning". An entry without a method falls back to its level.
_METHOD_WORDS = {"warn": "warning"}
_LEVEL_WORDS = {"debug": "debug", "info": "info", "warn": "warning", "error": "error"}


def _as_dict(value: object) -> dict[str, object]:
    return value if isinstance(value, dict) else {}  # pyright: ignore[reportUnknownVariableType]


def _as_list(value: object) -> list[object]:
    return value if isinstance(value, list) else []  # pyright: ignore[reportUnknownVariableType]


def console_line(entry: dict[str, object]) -> str:
    """A log.entryAdded event's params as a console line in Chrome's vocabulary (wasmbrowser.LoadedPage.console)."""
    text = str(entry.get("text") or "")
    # Firefox reports script errors and the engine's own warnings alike as javascript entries; only an error is an exception.
    if entry.get("type") == "javascript" and entry.get("level") == "error":
        frames = [_as_dict(frame) for frame in _as_list(_as_dict(entry.get("stackTrace")).get("callFrames"))]
        where = "".join(f"\n    at {frame.get('functionName') or '(anonymous)'} ({frame.get('url')}:{frame.get('lineNumber')}:{frame.get('columnNumber')})" for frame in frames)
        return f"exception: {text}{where}"
    method = str(entry.get("method") or "")
    if method:
        return f"{_METHOD_WORDS.get(method, method)}: {text}"
    level = str(entry.get("level") or "")
    return f"{_LEVEL_WORDS.get(level, level)}: {text}"


def _launch_env(screen: wasmbrowser.Screen) -> dict[str, str]:
    # Without the user's MOZ_ variables: they reconfigure Firefox from outside the profile (MOZ_HEADLESS flips the mode, MOZ_ENABLE_WAYLAND the window system, MOZ_LOG and MOZ_CRASHREPORTER_* the output), and the launch configuration must be the driver's alone.
    env = nosync.preload_env({name: value for name, value in gpuvalidation.without(os.environ).items() if not name.startswith("MOZ_")})
    if screen.display is not None:
        # X11 on the given display, explicitly: on a Wayland desktop Firefox otherwise opens on the compositor, on the developer's screen, however DISPLAY is set.
        env["DISPLAY"] = screen.display
        env["XDG_SESSION_TYPE"] = "x11"
        env["MOZ_ENABLE_WAYLAND"] = "0"
        env.pop("WAYLAND_DISPLAY", None)
    if sys.platform.startswith("linux"):
        env = softvulkan.vulkan_env_only(env)
    return env


class _Session:
    """A Firefox with a fresh profile and the BiDi session over its WebSocket: commands, and the console events that arrive between their responses."""

    def __init__(self, firefox: str, screen: wasmbrowser.Screen, device_scale: float | None, prefs: Mapping[str, object] | None, profile_dir: str, startup: wasmbrowser.Startup) -> None:
        if screen.headed is False and device_scale is not None:
            raise RuntimeError("a device scale needs a headed Firefox")
        os.makedirs(profile_dir)
        with open(os.path.join(profile_dir, "user.js"), "w", encoding="utf-8") as handle:
            handle.write(user_js(device_scale, prefs))
        self.log_path = os.path.join(profile_dir, "firefox.log")
        # Firefox writes freely to stderr; a file never fills and blocks it the way an unread pipe would.
        self._log = open(self.log_path, "wb")
        # --wait-for-browser: on Windows firefox.exe is a launcher that starts the browser as its child; with it, the launcher lives as long as the browser, so waiting on it waits on the browser (and _kill takes the tree).
        command = [firefox, "--profile", profile_dir, "--no-remote", "--new-instance", "--wait-for-browser", "--remote-debugging-port=0", *_WINDOW_SIZE, *([] if screen.headed else ["--headless"])]
        try:
            self._process = subprocess.Popen(command, env=_launch_env(screen), stdin=subprocess.DEVNULL, stdout=self._log, stderr=self._log)
        except BaseException:
            self._log.close()
            raise
        self._socket: websocket.WebSocket | None = None
        self._next_id = 1
        self.console: list[str] = []
        try:
            with startup.phase("listening"):
                port = self._await_port(profile_dir, startup.remaining())
            nosync.require_mapped(self._process.pid)
            with startup.phase("connect"):
                self._socket = websocket.WebSocket.connect("127.0.0.1", port, "/session", startup.remaining())
            with startup.phase("session.new"):
                self.command("session.new", {"capabilities": {}}, startup.remaining())
            with startup.phase("session.subscribe"):
                self.command("session.subscribe", {"events": ["log.entryAdded"]}, startup.remaining())
        except BaseException:
            print(f"--- Firefox's log tail ({self.log_path}) ---\n{self.log_tail()}")
            # The stall a missing shim brings back shows as the listening phase running out, before the check could say why.
            if (problem := nosync.preload_report(self._process.pid)) is not None:
                print(f"--- {problem}; the loader's line is in the log above")
            self.close()
            raise

    def _await_port(self, profile_dir: str, timeout: float) -> int:
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            port = read_server_port(profile_dir)
            if port is not None:
                return port
            if self._process.poll() is not None:
                raise RuntimeError(f"Firefox exited ({self._process.returncode}) before listening for automation; its log: {self.log_tail()}")
            time.sleep(0.1)
        raise TimeoutError(f"Firefox wrote no {_SERVER_FILE} in {timeout:.0f}s; its log: {self.log_tail()}")

    def log_tail(self) -> str:
        self._log.flush()
        with open(self.log_path, "rb") as handle:
            return handle.read()[-4000:].decode(errors="replace")

    def command(self, method: str, params: dict[str, object], timeout: float = _COMMAND_TIMEOUT) -> dict[str, object]:
        assert self._socket is not None
        message_id = self._next_id
        self._next_id += 1
        self._socket.send_text(json.dumps({"id": message_id, "method": method, "params": params}))
        deadline = time.monotonic() + timeout
        while True:
            try:
                message = _as_dict(json.loads(self._socket.receive_text(deadline)))
            except TimeoutError as error:
                raise TimeoutError(f"BiDi {method} got no response in {timeout:.0f}s") from error
            if message.get("id") == message_id:
                if message.get("type") == "error":
                    raise RuntimeError(f"BiDi {method} failed: {message.get('error')}: {message.get('message')}")
                return _as_dict(message.get("result"))
            if message.get("method") == "log.entryAdded":
                self.console.append(console_line(_as_dict(message.get("params"))))
            # Other events are irrelevant to this driver.

    def close(self) -> None:
        """Asks the browser to close, and kills it when it won't; whatever fails on the way, the process ends and the log closes."""
        try:
            closing = self._socket is not None
            if self._socket is not None:
                try:
                    self.command("browser.close", {}, timeout=10)
                except websocket.ConnectionClosed:
                    # The browser closing the socket as it goes is the expected end.
                    pass
                except Exception as error:
                    closing = False
                    print(f"warning: Firefox didn't close cleanly ({type(error).__name__}: {error}); killing it")
                finally:
                    self._socket.close()
                    self._socket = None
            # A browser that never got as far as automation, or wouldn't close, isn't waited on.
            try:
                self._process.wait(timeout=30 if closing else 0)
            except subprocess.TimeoutExpired:
                self._kill()
        finally:
            self._log.close()

    def _kill(self) -> None:
        if sys.platform == "win32":
            # The launcher's kill leaves its child, the browser, running (and its window on the desktop): the tree goes.
            try:
                completed = util.run_console_text(["taskkill", "/T", "/F", "/PID", str(self._process.pid)], timeout=60)
            except subprocess.TimeoutExpired:
                # A starved machine (a GitHub Windows runner) can leave taskkill itself hanging: the launcher is still killed below and the page's verdict stands, at the cost of the browser it started running on.
                print("warning: taskkill of Firefox's tree hung for 60s; killing the launcher alone")
            else:
                if completed.returncode != 0:
                    print(f"warning: taskkill of Firefox's tree failed ({completed.returncode}): {completed.stdout.strip()} {completed.stderr.strip()}")
        self._process.kill()
        self._process.wait()


class FirefoxPage:
    """A page loaded in Firefox, live for the `open_page` block (wasmbrowser.LoadedPage)."""

    def __init__(self, session: _Session, context: str) -> None:
        self._session = session
        self._context = context

    @property
    def console(self) -> list[str]:
        return self._session.console

    @property
    def caught(self) -> list[str]:
        # BiDi can't pause on caught exceptions (browsers.Browser.trace_opener).
        return []

    def touch(self, fingers: list[list[tuple[int, int]]]) -> None:
        steps = len(fingers[0])
        sources: list[dict[str, object]] = []
        for finger, path in enumerate(fingers):
            # Every finger's actions run in step, one from each a tick, so waiting its turn is a pause.
            pause: dict[str, object] = {"type": "pause"}
            moves: list[dict[str, object]] = [{"type": "pointerMove", "x": x, "y": y} for x, y in path]
            before = [pause] * (2 * finger)
            after = [pause] * (2 * (len(fingers) - 1 - finger))
            lift = [pause] * finger + [{"type": "pointerUp", "button": 0}]
            sources.append({"type": "pointer", "id": f"finger{finger}", "parameters": {"pointerType": "touch"}, "actions": [*before, moves[0], {"type": "pointerDown", "button": 0}, *after, *moves[1:steps], *lift]})
        self._session.command("input.performActions", {"context": self._context, "actions": sources})

    @contextlib.contextmanager
    def hidden(self) -> Generator[None, None, None]:
        tab = self._session.command("browsingContext.create", {"type": "tab", "background": False}).get("context")
        try:
            yield
        finally:
            self._session.command("browsingContext.close", {"context": tab})

    def diagnose(self, reason: str) -> None:
        # Nothing gathered yet for Firefox.
        pass

    def evaluate(self, expression: str, timeout: float | None = None) -> object:
        return self._evaluate(expression, False, timeout)

    def _evaluate(self, expression: str, user_activation: bool, timeout: float | None) -> object:
        params: dict[str, object] = {"expression": expression, "target": {"context": self._context}, "awaitPromise": True, "userActivation": user_activation, "resultOwnership": "none"}
        result = self._session.command("script.evaluate", params, _COMMAND_TIMEOUT if timeout is None else timeout)
        if result.get("type") == "exception":
            details = _as_dict(result.get("exceptionDetails"))
            raise RuntimeError(f"the page threw evaluating {expression[:80]!r}: {details.get('text')}")
        return deserialize(_as_dict(result.get("result")))

    def screenshot_png(self, x: float, y: float, width: float, height: float) -> bytes:
        result = self._session.command("browsingContext.captureScreenshot", {"context": self._context, "origin": "viewport", "clip": {"type": "box", "x": x, "y": y, "width": width, "height": height}})
        data = result.get("data")
        if not isinstance(data, str):
            raise RuntimeError("BiDi browsingContext.captureScreenshot returned no image data")
        return base64.b64decode(data)

    def write_clipboard(self, text: str) -> None:
        # Firefox lets a page write the clipboard only within user activation, which BiDi grants the evaluation itself.
        self._evaluate(f"navigator.clipboard.writeText({json.dumps(text)})", True, None)

    def reload(self) -> None:
        self._session.command("browsingContext.reload", {"context": self._context, "wait": "none"})

    def reload_with_preload(self, source: str) -> None:
        self._session.command("script.addPreloadScript", {"functionDeclaration": f"() => {{ {source} }}", "contexts": [self._context]})
        self.reload()

    def ime_compose(self, text: str) -> None:
        raise RuntimeError("Firefox's automation protocol (WebDriver BiDi) can't drive an IME composition; check browsers.Browser.ime first")

    def ime_commit(self, text: str) -> None:
        raise RuntimeError("Firefox's automation protocol (WebDriver BiDi) can't drive an IME composition; check browsers.Browser.ime first")


def deserialize(value: dict[str, object]) -> object:
    """A BiDi RemoteValue as JSON-shaped Python, as wasmbrowser.LoadedPage.evaluate returns it; values JSON has no form for (functions, nodes, ...) come back as None."""
    kind = value.get("type")
    if kind in ("string", "boolean"):
        return value.get("value")
    if kind == "number":
        number = value.get("value")
        # Non-finite numbers arrive as strings ("NaN", "-0", "Infinity"); JSON has no form for them.
        return number if isinstance(number, (int, float)) else None
    if kind == "array":
        return [deserialize(_as_dict(item)) for item in _as_list(value.get("value"))]
    if kind == "object":
        return {str(_as_list(pair)[0]): deserialize(_as_dict(_as_list(pair)[1])) for pair in _as_list(value.get("value")) if len(_as_list(pair)) == 2}
    return None


@contextlib.contextmanager
def open_page(firefox: str, serve_dir: str, page: str, screen: wasmbrowser.Screen, device_scale: float | None, isolated: bool, prefs: Mapping[str, object] | None = None, head_script: str | None = None) -> Generator[FirefoxPage, None, None]:
    """Firefox's PageOpener, with a throwaway profile under src/target; `prefs` override the driver's own (user_js), and `head_script` runs ahead of the page's own scripts (wasmbrowser.serve). On a failure in the block, Firefox's own log tail is printed, since it is the only place a browser-side failure (a crashed GPU process, a refused pref) shows."""
    profile_dir = os.path.join(util.repo_root(), "src", "target", "browser-profiles", f"firefox-{os.getpid()}-{time.monotonic_ns()}")
    startup = wasmbrowser.Startup("Firefox")
    try:
        session = _Session(firefox, screen, device_scale, prefs, profile_dir, startup)
    except BaseException:
        _remove_profile(profile_dir)
        raise
    failed = True
    try:
        with wasmbrowser.serve(serve_dir, isolated, head_script) as origin:
            with startup.phase("browsingContext.getTree"):
                startup_tabs = [str(_as_dict(entry).get("context")) for entry in _as_list(session.command("browsingContext.getTree", {}, startup.remaining()).get("contexts"))]
            # A tab of its own in the foreground, the startup one closed: the startup tab's focus stays in the address bar whatever it navigates to, so its page never has focus (document.hasFocus(), focus events, keys), while a new tab's does.
            with startup.phase("browsingContext.create"):
                context = str(session.command("browsingContext.create", {"type": "tab", "background": False}, startup.remaining()).get("context"))
            with startup.phase("browsingContext.close"):
                for tab in startup_tabs:
                    session.command("browsingContext.close", {"context": tab}, startup.remaining())
            # Navigation returns at "none": the console is listened to from session start, and the page's own sentinel or the caller's polls say when it's ready.
            with startup.phase("browsingContext.navigate"):
                session.command("browsingContext.navigate", {"context": context, "url": f"{origin}/{page}", "wait": "none"}, startup.remaining())
            print(startup.summary())
            yield FirefoxPage(session, context)
            failed = False
    finally:
        if failed:
            print(f"--- Firefox's log tail ({session.log_path}) ---\n{session.log_tail()}")
        session.close()
        _remove_profile(profile_dir)


def _remove_profile(profile_dir: str) -> None:
    # Retried briefly: on Windows the browser's last handles can outlive its process by a moment. Reported, not raised, when it never comes free: the run's verdict doesn't depend on it.
    for attempt in range(10):
        try:
            shutil.rmtree(profile_dir)
            return
        except FileNotFoundError:
            return
        except OSError as error:
            if attempt == 9:
                print(f"warning: couldn't remove Firefox's profile {profile_dir}: {error}")
                return
            time.sleep(0.5)
