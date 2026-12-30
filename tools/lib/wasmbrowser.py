"""The browser cells' shared driving, and Chrome's driver. Shared: the DOM-sentinel protocol (the page buffers all output into <pre id="out"> and ends with a BUCKMINSTER-TEST-EXIT:<code> line; two producers, the Rust libtest harness page generated here and the C# web host's main.js), the page server, and the LoadedPage/PageOpener seam every browser's driver meets (Firefox's: wasmbrowserfirefox.py).

Why CDP for Chrome: --dump-dom's snapshot timing follows virtual-time heuristics and races async wasm work. Over --remote-debugging-pipe (\\0-framed JSON on inherited fds 3/4; no websockets or extra binaries) the driver polls the live DOM until the sentinel or a real timeout, so a hung page fails loudly with whatever it produced."""

import sys

if sys.platform != "win32":
    import fcntl
import base64
import contextlib
import dataclasses
import functools
import http.server
import io
import json
import os
import re
import select
import shutil
import subprocess
import threading
import time
from collections.abc import Callable, Generator
from contextlib import AbstractContextManager
from typing import Any, Protocol, cast

from lib import gpuvalidation
from lib import nosync
from lib import util
from lib import webvariant


class _Handler(http.server.SimpleHTTPRequestHandler):
    """The page server's handler: quiet, cross-origin isolated when asked, and with a script injected ahead of each HTML page's own when given one (inject_head)."""

    def __init__(self, *args: Any, isolated: bool, head_script: str | None, **kwargs: Any) -> None:
        self._isolated = isolated
        self._head_script = head_script
        super().__init__(*args, **kwargs)

    def log_message(self, format: str, *args: object) -> None:
        # Per-request logging is noise; failures surface through the captured DOM, not the access log.
        pass

    def end_headers(self) -> None:
        if self._isolated:
            for name, value in webvariant.ISOLATION_HEADERS:
                self.send_header(name, value)
        super().end_headers()

    def send_head(self) -> Any:
        # GET and HEAD both answer through here, so an injected page's headers are right for either.
        if self._head_script is None:
            return super().send_head()
        path = self.translate_path(self.path)
        if os.path.isdir(path):
            if not self.path.split("?", 1)[0].endswith("/"):
                # The base handler's redirect to the slashed URL, which relative URLs in the page need.
                return super().send_head()
            path = os.path.join(path, "index.html")
        if not path.endswith(".html") or not os.path.isfile(path):
            return super().send_head()
        with open(path, "r", encoding="utf-8") as handle:
            body = inject_head(handle.read(), self._head_script).encode()
        self.send_response(200)
        self.send_header("Content-Type", "text/html; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Last-Modified", self.date_time_string(int(os.path.getmtime(path))))
        self.end_headers()
        return io.BytesIO(body)


@dataclasses.dataclass(frozen=True)
class Screen:
    """Where a browser shows its window: nowhere (headless), on an X display of the caller's (an Xvfb), or on the session's own desktop (Windows, macOS: no display there is a test's own)."""
    headed: bool
    # The X display a headed browser opens on; None for headless, and for the desktop.
    display: str | None


HEADLESS = Screen(headed=False, display=None)
DESKTOP = Screen(headed=True, display=None)


def x_display(display: str) -> Screen:
    return Screen(headed=True, display=display)


class LoadedPage(Protocol):
    """A page loaded in a browser, live for its opener's block: what the drivers built on it (run_page, websmoke) may do with it, whichever browser and protocol is underneath."""

    @property
    def console(self) -> list[str]:
        """The page's console as it arrives, one "<level>: <text>" line per entry in Chrome's level words (log, info, debug, warning, error, assert), and "exception: <description>" plus its frames for an uncaught exception. websmoke.console_reasons keys on these prefixes, so every driver maps its protocol's levels onto them."""
        ...

    @property
    def caught(self) -> list[str]:
        """Caught JS exceptions with their stacks, from a run that traced them; empty otherwise."""
        ...

    def evaluate(self, expression: str, timeout: float | None = None) -> object:
        """The expression's value, JSON-shaped, or None when it has none. `timeout` overrides the driver's per-command wait."""
        ...

    def screenshot_png(self, x: float, y: float, width: float, height: float) -> bytes:
        """A PNG of the given CSS-pixel rectangle, in device pixels."""
        ...

    def write_clipboard(self, text: str) -> None:
        """Puts `text` on the system clipboard from the page, as a user-activated write would."""
        ...

    def ime_compose(self, text: str) -> None:
        """An IME composition showing `text` in the focused element, through the browser's own input-method path. Raises where the browser's protocol can't (browsers.Browser.ime)."""
        ...

    def ime_commit(self, text: str) -> None:
        """Commits the composition as `text`. Raises where ime_compose does."""
        ...

    def reload(self) -> None:
        """Reloads the page; returns once the reload is asked for, not once it is done."""
        ...

    def reload_with_preload(self, source: str) -> None:
        """Reloads the page with the script `source` evaluated in it before any of the page's own, as on every later load; returns once the reload is asked for, not once it is done."""
        ...

    def touch(self, fingers: list[list[tuple[int, int]]]) -> None:
        """Touches the page with several fingers at once, each a path of CSS-pixel points: they go down in turn at their first points, move along together a point at a time, and lift in turn at their last. Paths are all as long. Raises where the driver can't."""
        ...

    def hidden(self) -> AbstractContextManager[None]:
        """Hides the page for the block, by opening another tab in front of it, and closes that tab after. Raises where the driver can't."""
        ...

    def diagnose(self, reason: str) -> None:
        """Prints what the page and the machine show of a page that stalled or failed (`reason`), saving what's too long to print, for a failure to name its cause; a driver with nothing to gather does nothing."""
        ...


class PageOpener(Protocol):
    """A browser's driver: serves `serve_dir` and loads `page` in that browser, on `screen`, for the block. device_scale, when set, is the device pixel ratio the browser renders at; isolated serves the page cross-origin isolated (webvariant.ISOLATION_HEADERS)."""

    def __call__(self, executable: str, serve_dir: str, page: str, screen: Screen, device_scale: float | None, isolated: bool, /) -> AbstractContextManager[LoadedPage]:
        ...


def inject_head(html: str, script: str) -> str:
    """`html` with `script` as the first thing its head runs: right after the head's opening tag, else the html element's, else at the very start."""
    tag = f"<script>{script}</script>"
    for opening in (r"<head\b[^>]*>", r"<html\b[^>]*>"):
        found = re.search(opening, html, re.IGNORECASE)
        if found is not None:
            return html[:found.end()] + tag + html[found.end():]
    return tag + html


@contextlib.contextmanager
def serve(serve_dir: str, isolated: bool, head_script: str | None = None) -> Generator[str, None, None]:
    """Serves `serve_dir` over local HTTP for the block, yielding its origin; cross-origin isolated (webvariant.ISOLATION_HEADERS) when asked, as a threaded web variant needs; with `head_script` ahead of each HTML page's own scripts when given, for a driver whose protocol can't add one (Safari's)."""
    handler = functools.partial(_Handler, directory=serve_dir, isolated=isolated, head_script=head_script)
    server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), handler)
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    try:
        yield f"http://127.0.0.1:{server.server_address[1]}"
    finally:
        server.shutdown()
        server.server_close()
        thread.join(timeout=10)


# WebGPU on Chrome's software Vulkan (SwiftShader), the adapter the web goldens are pinned against: no GPU or driver needed, and the same rasterizer everywhere. Lavapipe can't be swapped in (Chrome doesn't adopt an external Vulkan ICD for WebGPU), so the browser cells and the windowed smoke run different software rasterizers, which the goldens' tolerances absorb, or an extra reference where they can't.
WEBGPU_FLAGS = ("--enable-unsafe-webgpu", "--enable-features=Vulkan", "--use-webgpu-adapter=swiftshader", "--enable-unsafe-swiftshader")


# CDP payloads are untyped JSON; these narrow a field to the shape the driver reads, or to empty when it isn't one.
def _as_dict(value: object) -> dict[str, object]:
    return cast(dict[str, object], value) if isinstance(value, dict) else {}


def _as_list(value: object) -> list[object]:
    return cast(list[object], value) if isinstance(value, list) else []


def _require_posix() -> None:
    # A call rather than an inline `if sys.platform == "win32": raise`: pyright, checking as Windows, treats code after an inline guard as unreachable, and would then know none of the attributes _ChromePipe.__init__ assigns.
    if sys.platform == "win32":
        raise RuntimeError("the browser test driver is POSIX-only for now (CDP over inherited fds)")


# A browser start, from launch to its first navigate returning, shares one budget across its phases. On a worker writing a publish beside it, every phase slows together, and a start has taken tens of seconds where an idle machine takes a few.
STARTUP_TIMEOUT = 180.0


class Startup:
    """One browser start's shared deadline (STARTUP_TIMEOUT) and the time each phase took. Every start prints the summary, so a slow but passing start shows. Whatever a phase waits on must be given remaining() as its timeout: a TimeoutError inside a phase is reported as the budget running out, naming the phase, the phases before it, and the machine's load."""

    def __init__(self, browser: str, clock: Callable[[], float] = time.monotonic) -> None:
        self._browser = browser
        self._clock = clock
        self._started = clock()
        self._phases: list[tuple[str, float]] = []

    def remaining(self) -> float:
        """The seconds left of the budget; raises TimeoutError once it is spent, since a zero timeout means "don't wait" to some waits (a socket's) rather than "time out now"."""
        left = self._started + STARTUP_TIMEOUT - self._clock()
        if left <= 0:
            raise TimeoutError("no time left")
        return left

    @contextlib.contextmanager
    def phase(self, name: str) -> Generator[None, None, None]:
        began = self._clock()
        try:
            yield
        except TimeoutError as error:
            # Windows keeps no load average.
            load = "" if sys.platform == "win32" else "; load average " + " ".join(f"{value:.1f}" for value in os.getloadavg())
            raise TimeoutError(f"{self._browser} startup ran out of its {STARTUP_TIMEOUT:.0f}s at {name}, after {self._phase_list() or 'no earlier phase'}{load}: {error}") from error
        self._phases.append((name, self._clock() - began))

    def summary(self) -> str:
        return f"{self._browser} started in {self._clock() - self._started:.1f}s ({self._phase_list()})"

    def _phase_list(self) -> str:
        return ", ".join(f"{name} {seconds:.1f}s" for name, seconds in self._phases)


class CdpTransport(Protocol):
    """How a Chrome's protocol messages travel, each a JSON text."""

    def send(self, message: str) -> None:
        ...

    def receive(self, deadline: float) -> str:
        """The next message; raises TimeoutError past `deadline` (time.monotonic())."""
        ...


class CdpClient:
    """Minimal CDP client over any transport: just enough protocol for navigate + evaluate, plus the console events that arrive between responses."""

    def __init__(self, transport: CdpTransport) -> None:
        self._transport = transport
        self._next_id = 1
        # Console calls and uncaught exceptions from sessions with the Runtime domain enabled, as "<level>: <text>" lines in arrival order.
        self.console: list[str] = []
        # Caught JS exceptions, each with its stack, from sessions traced with trace_exceptions (open_page).
        self.caught: list[str] = []

    def command(self, method: str, params: dict[str, object] | None = None, session: str | None = None, timeout: float = 30) -> dict[str, object]:
        message_id = self._send(method, params or {}, session)
        deadline = time.monotonic() + timeout
        while True:
            if time.monotonic() > deadline:
                # Checked here too: a stream of unsolicited events could otherwise keep the loop fed past the deadline.
                raise TimeoutError(f"CDP {method} got no response in {timeout:.0f}s")
            try:
                message = self._read_message(deadline)
            except TimeoutError as error:
                raise TimeoutError(f"CDP {method} got no response in {timeout:.0f}s") from error
            if message.get("id") == message_id:
                if "error" in message:
                    raise RuntimeError(f"CDP {method} failed: {message['error']}")
                result = message.get("result")
                assert isinstance(result, dict)
                return result  # pyright: ignore[reportUnknownVariableType]
            self._note_event(message)

    def _note_event(self, message: dict[str, object]) -> None:
        params = _as_dict(message.get("params"))
        if message.get("method") == "Runtime.consoleAPICalled":
            parts = [str(arg.get("value", arg.get("description", ""))) for arg in map(_as_dict, _as_list(params.get("args")))]
            self.console.append(f"{params.get('type')}: {' '.join(parts)}")
        elif message.get("method") == "Runtime.exceptionThrown":
            details = _as_dict(params.get("exceptionDetails"))
            description = _as_dict(details.get("exception")).get("description")
            # The frames say where an uncaught exception or wasm trap happened, which the description alone (a trap's is just "RuntimeError: unreachable") doesn't.
            frames = [_as_dict(frame) for frame in _as_list(_as_dict(details.get("stackTrace")).get("callFrames"))]
            where = "".join(f"\n    at {frame.get('functionName') or '(anonymous)'} ({frame.get('url')}:{frame.get('lineNumber')}:{frame.get('columnNumber')})" for frame in frames)
            self.console.append(f"exception: {description or details.get('text')}{where}")
        elif message.get("method") == "Debugger.paused":
            described = describe_paused(params)
            if described is not None:
                self.caught.append(described)
            # Resumed without waiting: the reply arrives among later traffic and, matching no pending command, is ignored here.
            self._send("Debugger.resume", {}, cast(str | None, message.get("sessionId")))
        # Other events and other sessions' traffic are irrelevant to this driver.

    def _send(self, method: str, params: dict[str, object], session: str | None) -> int:
        message_id = self._next_id
        self._next_id += 1
        payload: dict[str, object] = {"id": message_id, "method": method, "params": params}
        if session is not None:
            payload["sessionId"] = session
        self._transport.send(json.dumps(payload))
        return message_id

    def _read_message(self, deadline: float) -> dict[str, object]:
        parsed = json.loads(self._transport.receive(deadline))
        assert isinstance(parsed, dict)
        return parsed  # pyright: ignore[reportUnknownVariableType]


class _ChromePipe:
    """A desktop Chrome of our own and its --remote-debugging-pipe (a CdpTransport): chrome reads commands on its fd 3 and writes responses on its fd 4, each a \\0-terminated JSON blob."""

    def __init__(self, chrome: str, headed: tuple[str, str] | None = None, device_scale: float | None = None) -> None:
        """Headless by default. With headed = (display, profile_dir), a headed browser on that X display with a fresh profile in profile_dir. Canvases need it: headless Chrome destroys the WebGPU device when a canvas frame is acquired, and its screenshots leave canvases blank. device_scale, when set, is the device pixel ratio the browser reports and renders at, in place of the display's."""
        _require_posix()
        command_read, self._command_write = os.pipe()
        self._response_read, response_write = os.pipe()
        # Hoist every pipe fd above 4: with few files open, os.pipe() hands out 3 and 4 themselves, and the claim loop below would close the very ends it's installing.
        command_read = self._hoist(command_read)
        self._command_write = self._hoist(self._command_write)
        self._response_read = self._hoist(self._response_read)
        response_write = self._hoist(response_write)
        # Chrome expects its pipe ends at exactly fds 3 and 4, and subprocess closes any child fd not in pass_fds (even ones dup2'd in a preexec_fn), so claim 3/4 in the parent for the spawn and restore after. Construct before starting any fd-churning thread.
        saved: list[tuple[int, int | None]] = []
        for source, target in ((command_read, 3), (response_write, 4)):
            try:
                saved.append((target, os.dup(target)))
            except OSError:
                saved.append((target, None))
            os.dup2(source, target)
            os.close(source)
        env = nosync.preload_env(gpuvalidation.without(os.environ))
        if headed is None:
            mode = ["--headless=new"]
        else:
            display, profile_dir = headed
            # X11 on the given display, explicitly: on a Wayland desktop Chrome otherwise picks Wayland from XDG_SESSION_TYPE and finds the compositor's default socket, opening on the developer's screen and the real GPU however DISPLAY is set.
            # The GPU process composites in software (SwiftShader for both GL through ANGLE and Vulkan, whichever Chrome picks): an Xvfb has no GPU to composite on, and without this the WebGPU device is lost ("destroyed") the moment a canvas frame is acquired. Either flag alone sufficed on one machine; both cover a machine where Chrome picks the other path.
            mode = [f"--user-data-dir={profile_dir}", "--no-first-run", "--no-default-browser-check", "--window-position=0,0", "--window-size=1024,768", "--ozone-platform=x11", "--use-angle=swiftshader", "--use-vulkan=swiftshader"]
            env["DISPLAY"] = display
            env["XDG_SESSION_TYPE"] = "x11"
            env.pop("WAYLAND_DISPLAY", None)
        try:
            self._process = subprocess.Popen(
                [chrome, *mode, *WEBGPU_FLAGS, *([] if device_scale is None else [f"--force-device-scale-factor={device_scale}"]), "--no-sandbox", "--disable-dev-shm-usage", "--remote-debugging-pipe", "about:blank"],
                pass_fds=(3, 4),
                env=env,
                stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        finally:
            for target, original in saved:
                if original is None:
                    os.close(target)
                else:
                    os.dup2(original, target)
                    os.close(original)
        self._buffer = b""

    @property
    def pid(self) -> int:
        return self._process.pid

    @staticmethod
    def _hoist(fd: int) -> int:
        assert sys.platform != "win32", "__init__ refuses Windows before hoisting"
        if fd > 4:
            return fd
        hoisted = fcntl.fcntl(fd, fcntl.F_DUPFD, 5)
        os.close(fd)
        return hoisted

    def send(self, message: str) -> None:
        os.write(self._command_write, message.encode() + b"\0")

    def receive(self, deadline: float) -> str:
        while b"\0" not in self._buffer:
            # select before read: a wedged-but-alive chrome would otherwise block os.read forever, and no timeout would ever fire.
            remaining = deadline - time.monotonic()
            if remaining <= 0 or not select.select([self._response_read], [], [], remaining)[0]:
                raise TimeoutError("CDP response timed out")
            chunk = os.read(self._response_read, 65536)
            if not chunk:
                raise RuntimeError("chrome closed the CDP pipe")
            self._buffer += chunk
        raw, self._buffer = self._buffer.split(b"\0", 1)
        return raw.decode()

    def close(self) -> None:
        try:
            os.close(self._command_write)
            os.close(self._response_read)
        except OSError:
            pass
        try:
            self._process.terminate()
            self._process.wait(timeout=10)
        except (subprocess.TimeoutExpired, OSError):
            self._process.kill()


@dataclasses.dataclass
class PageRun:
    # The sentinel's exit code; None (a failure) when it never appeared.
    code: int | None
    # The <pre id="out"> text as last read.
    text: str
    # The page's console, as CdpClient.console collects it.
    console: list[str]
    # The caught JS exceptions, as CdpClient.caught collects them; empty unless the run traced them.
    caught: list[str]


class Page:
    """A page served from a directory and loaded in Chrome, live for the `open_page` block (LoadedPage)."""

    def __init__(self, client: CdpClient, session: str) -> None:
        self._client = client
        self._session = session

    @property
    def console(self) -> list[str]:
        return self._client.console

    @property
    def caught(self) -> list[str]:
        return self._client.caught

    def write_clipboard(self, text: str) -> None:
        self._client.command("Browser.grantPermissions", {"permissions": ["clipboardReadWrite", "clipboardSanitizedWrite"]})
        self._client.command("Runtime.evaluate", {"expression": f"navigator.clipboard.writeText({json.dumps(text)})", "awaitPromise": True}, session=self._session)

    def ime_compose(self, text: str) -> None:
        self._client.command("Input.imeSetComposition", {"text": text, "selectionStart": len(text), "selectionEnd": len(text)}, session=self._session)

    def ime_commit(self, text: str) -> None:
        self._client.command("Input.insertText", {"text": text}, session=self._session)

    def reload(self) -> None:
        self._client.command("Page.reload", {}, session=self._session)

    def reload_with_preload(self, source: str) -> None:
        # Without it Chrome takes the script and never runs it.
        self._client.command("Page.enable", session=self._session)
        self._client.command("Page.addScriptToEvaluateOnNewDocument", {"source": source}, session=self._session)
        self.reload()

    def touch(self, fingers: list[list[tuple[int, int]]]) -> None:
        def dispatch(kind: str, points: dict[int, tuple[int, int]]) -> None:
            self._client.command("Input.dispatchTouchEvent", {"type": kind, "touchPoints": [{"x": x, "y": y, "id": finger} for finger, (x, y) in points.items()]}, session=self._session)
        down: dict[int, tuple[int, int]] = {}
        for finger, path in enumerate(fingers):
            down[finger] = path[0]
            dispatch("touchStart", down)
        for step in range(1, len(fingers[0])):
            down = {finger: path[step] for finger, path in enumerate(fingers)}
            dispatch("touchMove", down)
        for finger in range(len(fingers)):
            # Chrome lifts the points a later event leaves out, and a touchEnd names none, so it lifts the last.
            del down[finger]
            dispatch("touchMove" if down else "touchEnd", down)

    @contextlib.contextmanager
    def hidden(self) -> Generator[None, None, None]:
        tab = self._client.command("Target.createTarget", {"url": "about:blank"})["targetId"]
        try:
            yield
        finally:
            self._client.command("Target.closeTarget", {"targetId": tab})

    def diagnose(self, reason: str) -> None:
        # Nothing gathered yet: a Chrome hang gets its traced rerun instead (test-all's _trace_rerun).
        pass

    def evaluate(self, expression: str, timeout: float | None = None) -> object:
        """The expression's value, by value (JSON-shaped), or None when it has none. `timeout` overrides the client's per-command wait, for a caller with a deadline of its own."""
        params: dict[str, object] = {"expression": expression, "returnByValue": True}
        if timeout is None:
            result = self._client.command("Runtime.evaluate", params, session=self._session)
        else:
            result = self._client.command("Runtime.evaluate", params, session=self._session, timeout=timeout)
        return _as_dict(result.get("result")).get("value")

    def screenshot_png(self, x: float, y: float, width: float, height: float) -> bytes:
        """A PNG of the given CSS-pixel rectangle at the browser's device scale (`device_scale`), rendered again for the capture: a page zoom isn't included, and a zoomed page comes out resampled. Headed browsers only see WebGPU canvases."""
        result = self._client.command("Page.captureScreenshot", {"format": "png", "clip": {"x": x, "y": y, "width": width, "height": height, "scale": 1}}, session=self._session)
        data = result.get("data")
        if not isinstance(data, str):
            raise RuntimeError("CDP Page.captureScreenshot returned no image data")
        return base64.b64decode(data)


# What the .NET and Emscripten runtimes throw and catch as ordinary control flow: file-system probes and the exit unwind.
_ROUTINE_EXCEPTIONS = ("ErrnoError", "ExitStatus")


def describe_paused(params: dict[str, object]) -> str | None:
    """A Debugger.paused event's exception and the frames it was thrown through, or None for a pause that isn't an exception or is routine runtime control flow."""
    if params.get("reason") not in ("exception", "promiseRejection"):
        return None
    data = _as_dict(params.get("data"))
    description = str(data.get("description") or data.get("value") or "(no description)")
    if description.startswith(_ROUTINE_EXCEPTIONS):
        return None
    frames = [_as_dict(frame) for frame in _as_list(params.get("callFrames"))]
    where = "".join(f"\n    at {frame.get('functionName') or '(anonymous)'} ({frame.get('url')}:{_as_dict(frame.get('location')).get('lineNumber')})" for frame in frames)
    return f"caught exception: {description}{where}"


def load(client: CdpClient, startup: Startup, target: str, url: str, trace_exceptions: bool) -> str:
    """Loads `url` in the blank tab `target`, listening to its console from before the page's first line runs, and to every exception thrown when traced (open_page); returns the tab's session."""
    with startup.phase("Target.attachToTarget"):
        session = client.command("Target.attachToTarget", {"targetId": target, "flatten": True}, timeout=startup.remaining())["sessionId"]
    assert isinstance(session, str)
    with startup.phase("Runtime.enable"):
        client.command("Runtime.enable", session=session, timeout=startup.remaining())
    if trace_exceptions:
        with startup.phase("Debugger.enable"):
            client.command("Debugger.enable", session=session, timeout=startup.remaining())
            client.command("Debugger.setPauseOnExceptions", {"state": "all"}, session=session, timeout=startup.remaining())
    with startup.phase("Page.navigate"):
        client.command("Page.navigate", {"url": url}, session=session, timeout=startup.remaining())
    return session


@contextlib.contextmanager
def open_page(chrome: str, serve_dir: str, page: str, screen: Screen, device_scale: float | None, isolated: bool, trace_exceptions: bool = False) -> Generator[Page, None, None]:
    """Chrome's PageOpener. A headed Chrome gets a throwaway profile under src/target (see _ChromePipe).

    With trace_exceptions, every JS exception the page throws, caught or not, is collected with its stack (CdpClient.caught). It finds the exception behind an abort a catch swallowed: a JS exception crossing a Rust frame aborts the run with only `panic in a function that cannot unwind`. Each exception pauses the page for a protocol round trip, which shifts timing, so a timing-dependent failure can hide under it."""
    if screen.headed and screen.display is None:
        raise RuntimeError("headed Chrome needs an X display; the desktop transport (Windows) isn't built yet")
    profile_dir = None if screen.display is None else os.path.join(util.repo_root(), "src", "target", "browser-profiles", f"{os.getpid()}-{time.monotonic_ns()}")
    startup = Startup("Chrome")
    pipe = _ChromePipe(chrome, None if screen.display is None or profile_dir is None else (screen.display, profile_dir), device_scale)
    client = CdpClient(pipe)
    try:
        with serve(serve_dir, isolated) as origin:
            # Blank first (load).
            try:
                with startup.phase("Target.createTarget"):
                    target = client.command("Target.createTarget", {"url": "about:blank"}, timeout=startup.remaining())
            except BaseException:
                # The stall a missing shim brings back shows as this timing out, before the check below could say why.
                if (problem := nosync.preload_report(pipe.pid)) is not None:
                    print(f"--- {problem}")
                raise
            nosync.require_mapped(pipe.pid)
            session = load(client, startup, str(target["targetId"]), f"{origin}/{page}", trace_exceptions)
            print(startup.summary())
            yield Page(client, session)
    finally:
        pipe.close()
        if profile_dir is not None:
            shutil.rmtree(profile_dir, ignore_errors=True)


# How long a page may go without a new console line before it is diagnosed as stalled, once: a suite logs each test it starts, so a minute of silence is a hang, not a slow test.
STALL_SECONDS = 60


def run_page(open_loaded: Callable[[], AbstractContextManager[LoadedPage]], timeout: float = 300, clock: Callable[[], float] = time.monotonic, sleep: Callable[[float], None] = time.sleep) -> PageRun:
    """Loads a page of the DOM-sentinel protocol (module doc) through `open_loaded`, a PageOpener with its arguments bound, and polls until the sentinel appears or `timeout` real seconds pass. A page whose console stays silent for STALL_SECONDS, or that never gives the sentinel, is diagnosed (LoadedPage.diagnose) while it is still in that state; the diagnosis's own time is added to the deadline, so it never fails a page that was merely slow."""
    text = ""
    code: int | None = None
    with open_loaded() as loaded:
        deadline = clock() + timeout
        lines = len(loaded.console)
        moved = clock()
        diagnosed = False
        while clock() < deadline:
            # The page answers only between the suite's synchronous stretches, which a loaded machine (test-all's concurrent sections) can stretch past the driver's usual wait; the run's own deadline is the bound that matters.
            raw = loaded.evaluate("(document.getElementById('out') || {}).textContent || ''", timeout=max(1.0, deadline - clock()))
            text = raw if isinstance(raw, str) else ""
            sentinel = re.search(r"BUCKMINSTER-TEST-EXIT:(-?\d+)\s*$", text.strip())
            if sentinel is not None:
                code = int(sentinel.group(1))
                break
            # Read straight after the page answered, so a driver that reads the console from the page (Safari's) asks while it's between synchronous stretches.
            now_lines = len(loaded.console)
            if now_lines != lines:
                lines = now_lines
                moved = clock()
            elif not diagnosed and clock() - moved >= STALL_SECONDS:
                diagnosed = True
                began = clock()
                loaded.diagnose(f"no console line in {began - moved:.0f}s")
                deadline += clock() - began
            sleep(0.25)
        if code is None and not diagnosed:
            loaded.diagnose("the sentinel never came")
        console = list(loaded.console)
        caught = list(loaded.caught)
    return PageRun(code=code, text=text, console=console, caught=caught)


# Indentation allowed: NUnit indents a message it composes from several failures.
GOLDEN_FAILURE = re.compile(r"^\s*BUCKMINSTER-GOLDEN-FAILURE (\S+) ([A-Za-z0-9+/=]+)$", re.M)


def save_golden_failures(text: str, dump_dir: str) -> list[str]:
    """Decode the golden-failure dumps a wasm test run carries in its report (a wasm host has no files a runner can collect; see the C# Golden.ReportDump) into dump_dir, returning the paths written."""
    written: list[str] = []
    for match in GOLDEN_FAILURE.finditer(text):
        name = os.path.basename(match.group(1))
        os.makedirs(dump_dir, exist_ok=True)
        path = os.path.join(dump_dir, name)
        with open(path, "wb") as handle:
            handle.write(base64.b64decode(match.group(2)))
        written.append(path)
    return written


# The Rust harness page: classic (non-MODULARIZE) emscripten output reads the global Module for its stdio and exit hooks. libtest's "test result:" line lands in the pre either way, the breadcrumb if the sentinel never arrives.
_PAGE_RUST = """<!DOCTYPE html>
<html>
<head><meta charset="UTF-8"><title>{name}</title></head>
<body>
<pre id="out"></pre>
<script>
// buckminsterTestOut, not "out": emscripten's shell.js declares a global `var out` (its print fn) in the same scope and clobbers any page variable of that name.
var buckminsterTestOut = document.getElementById('out');
function append(line) {{ buckminsterTestOut.textContent += line + "\\n"; }}
window.onerror = function (message, source, line) {{ append("ONERROR: " + message + " @" + source + ":" + line); append("BUCKMINSTER-TEST-EXIT:101"); }};
var Module = {{
    print: append,
    printErr: append,
    onExit: function (code) {{ append("BUCKMINSTER-TEST-EXIT:" + code); }},
    onAbort: function (what) {{ append("ABORT: " + what); append("BUCKMINSTER-TEST-EXIT:102"); }}
}};
</script>
<script src="{js}"></script>
</body>
</html>
"""


def list_rust_wasm_test_binaries(cargo: str, env: dict[str, str]) -> list[str]:
    """Paths of the wasm test executables (.js files), via cargo's JSON messages -- target/deps globbing lies when stale hash-suffixed binaries accumulate."""
    # Default-members only (no --workspace): buckminster-ffi-dump is host-native tooling and never builds for wasm (src/Cargo.toml).
    result = subprocess.run(
        [cargo, "test", "--target", "wasm32-unknown-emscripten", "--no-run", "--message-format=json"],
        cwd=os.path.join(util.repo_root(), "src"), env=env, capture_output=True, text=True, timeout=600)
    if result.returncode != 0:
        print(result.stderr)
        raise RuntimeError("cargo test --no-run failed while enumerating wasm test binaries")
    binaries: list[str] = []
    for line in result.stdout.splitlines():
        message = json.loads(line)
        if message.get("reason") == "compiler-artifact" and message.get("profile", {}).get("test") and message.get("executable"):
            # Proc-macro crates compile for the host even under --target, so their test executables are native, with no .js/.wasm pair; they belong to the native cell. Emscripten test executables are the .js loaders.
            if message["executable"].endswith(".js"):
                binaries.append(message["executable"])
    return binaries


def rust_staging_root() -> str:
    """Where stage_rust_test stages, one dir per test binary: every browser's Rust row serves what it finds there."""
    return os.path.join(util.repo_root(), "src", "target", "browser-rust-tests")


def stage_rust_test(js_path: str) -> str:
    """Copy one test binary's .js/.wasm pair into a staging dir under rust_staging_root with a generated harness page; returns the dir."""
    name = os.path.splitext(os.path.basename(js_path))[0]
    staging = os.path.join(rust_staging_root(), name)
    os.makedirs(staging, exist_ok=True)
    shutil.copy2(js_path, staging)
    shutil.copy2(os.path.splitext(js_path)[0] + ".wasm", staging)
    with open(os.path.join(staging, "index.html"), "w") as page:
        page.write(_PAGE_RUST.format(name=name, js=os.path.basename(js_path)))
    return staging
