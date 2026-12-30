"""Safari's page driver for the browser cells (wasmbrowser.PageOpener): WebDriver classic over HTTP to safaridriver, the only automation protocol Safari speaks (WAITING.md "Safari: no WebDriver BiDi"). macOS only, and Safari is the system's, never pinned (PLAN.md "Install-requirement policy").

What classic lacks, and what stands in:
- The console: no log endpoint and no preload script, so the page server injects CONSOLE_HOOK into every HTML page it serves (wasmbrowser.serve), which records console calls, uncaught errors and unhandled rejections in a page global this driver reads. What the browser itself reports there (a failed load, a CSP refusal, a WebGPU error not routed through the console) never reaches it, so "logged errors are failures" is weaker under Safari than under Chrome or Firefox.
- No caught-exception trace (browsers.Browser.trace_opener), no IME, no preload reload, no clipboard write and no screenshots: the page smoke runs in Safari without what needs them, judged by the demo's log lines alone (websmoke).

safaridriver serves one session per machine, so Safari rows hold "safari" (matrix.holds_on). Each session starts with empty storage, and ends the Safari it launched (_end_safaris). A page gets a session of its own (open_page), except the pages of a row that loads many in turn, which share one (shared_pages). Safari has no headless mode."""

import contextlib
import json
import os
import signal
import socket
import subprocess
import time
import urllib.error
import urllib.request
from collections.abc import Callable, Generator
from contextlib import AbstractContextManager
from typing import cast

from lib import gpuvalidation
from lib import safaridiag
from lib import util
from lib import wasmbrowser

# The page global CONSOLE_HOOK fills, one line per entry in LoadedPage.console's level words.
_CONSOLE_GLOBAL = "__buckminsterConsole"
# The page global CONSOLE_HOOK's heartbeat keeps (_HEARTBEAT).
_BEAT_GLOBAL = "__buckminsterBeat"
# Installed before any of the page's own scripts (wasmbrowser.inject_head). Besides the console it keeps a heartbeat (a 200 ms timer and an animation-frame loop on the page's thread), which every Safari page then carries, under test or not. Chrome's level words: console.warn is "warning"; uncaught errors and rejections are "exception:" lines, as CDP's are.
CONSOLE_HOOK = f"""(() => {{
  const lines = window.{_CONSOLE_GLOBAL} = [];
  const text = (values) => values.map((value) => {{
    if (typeof value === 'string') {{ return value; }}
    if (value instanceof Error) {{ return String(value.stack || value); }}
    try {{ return JSON.stringify(value) ?? String(value); }} catch (error) {{ return String(value); }}
  }}).join(' ');
  for (const [method, level] of [['log', 'log'], ['info', 'info'], ['debug', 'debug'], ['warn', 'warning'], ['error', 'error']]) {{
    const original = console[method].bind(console);
    console[method] = (...values) => {{ lines.push(level + ': ' + text(values)); original(...values); }};
  }}
  const assert = console.assert.bind(console);
  console.assert = (condition, ...values) => {{ if (!condition) {{ lines.push('assert: ' + text(values)); }} assert(condition, ...values); }};
  addEventListener('error', (event) => {{ lines.push('exception: ' + (event.error && event.error.stack ? event.error.stack : event.message)); }});
  addEventListener('unhandledrejection', (event) => {{ lines.push('exception: Uncaught (in promise) ' + (event.reason && event.reason.stack ? event.reason.stack : String(event.reason))); }});
  // The heartbeat a stalled page's diagnosis reads (_HEARTBEAT): whether the page's own thread still runs its timers and animation frames, and what the page went through.
  const beat = window.{_BEAT_GLOBAL} = {{ timer: 0, frame: 0, events: [] }};
  setInterval(() => {{ beat.timer = performance.now(); }}, 200);
  const frame = () => {{ beat.frame = performance.now(); requestAnimationFrame(frame); }};
  requestAnimationFrame(frame);
  for (const name of ['visibilitychange', 'pagehide', 'pageshow', 'freeze', 'resume']) {{
    document.addEventListener(name, () => {{ beat.events.push([performance.now(), name, document.visibilityState]); }});
  }}
  for (const name of ['blur', 'focus']) {{
    addEventListener(name, () => {{ beat.events.push([performance.now(), name]); }});
  }}
}})();"""
# CONSOLE_HOOK's heartbeat as JSON: seconds since the page loaded, since its last timer tick and its last animation frame, its visibility and focus, and its last lifecycle events, each with how long ago.
_HEARTBEAT = f"const beat = window.{_BEAT_GLOBAL}; const now = performance.now(); return beat === undefined ? null : JSON.stringify({{loaded: now / 1000, timer: (now - beat.timer) / 1000, frame: (now - beat.frame) / 1000, visibility: document.visibilityState, focus: document.hasFocus(), events: beat.events.slice(-10).map((event) => [(now - event[0]) / 1000].concat(event.slice(1)))}});"
# Evaluates its first argument as a script, awaiting a promise, and reports the value or what it threw (wasmbrowser.LoadedPage.evaluate): an indirect eval, so a statement list's last value is the result, as CDP's Runtime.evaluate gives it.
_EVALUATE = "const [source, done] = arguments; Promise.resolve().then(() => (0, eval)(source)).then((value) => done({value: value === undefined ? null : value}), (error) => done({thrown: String(error && error.stack || error)}));"
# GPUAdapterInfo's fields are getters on its prototype, which JSON.stringify doesn't see, so they're named.
_ADAPTER_INFO = "navigator.gpu ? navigator.gpu.requestAdapter().then((adapter) => adapter ? JSON.stringify({vendor: adapter.info.vendor, architecture: adapter.info.architecture, device: adapter.info.device, description: adapter.info.description}) : 'none (requestAdapter returned null)') : 'none (no navigator.gpu)'"
_COMMAND_TIMEOUT = 30.0
# How many times safaridriver is started before an exit before serving fails the page (_Session._await_driver).
_STARTS = 3
# The script timeout the session runs under: longer than any evaluate's own, which the HTTP wait bounds.
_SCRIPT_TIMEOUT_MS = 3_600_000


class WebDriverError(RuntimeError):
    """A WebDriver command safaridriver refused or failed."""


def error_message(method: str, path: str, status: int, body: bytes) -> str:
    """A refused command's message from its JSON error body (WebDriver's {"value": {"error", "message"}}), or the raw body when it isn't one."""
    try:
        value = cast(dict[str, object], json.loads(body)).get("value")
    except (ValueError, AttributeError):
        value = None
    if isinstance(value, dict):
        fields = cast(dict[str, object], value)
        return f"{method} {path}: {fields.get('error')}: {fields.get('message')} (HTTP {status})"
    return f"{method} {path}: HTTP {status}: {body[:500].decode(errors='replace')}"


def evaluate_result(expression: str, result: object) -> object:
    """The value _EVALUATE reported, or raises with what the page threw."""
    fields = cast(dict[str, object], result) if isinstance(result, dict) else {}
    if "thrown" in fields:
        raise RuntimeError(f"the page threw evaluating {expression[:80]!r}: {fields['thrown']}")
    if "value" not in fields:
        raise RuntimeError(f"evaluating {expression[:80]!r} reported neither a value nor an exception: {result!r}")
    return fields["value"]


def console_lines(fresh: object) -> list[str]:
    """The lines a console read returned, raising when the page has no CONSOLE_HOOK to read: the console would otherwise pass as clean with nothing gathered."""
    if not isinstance(fresh, list):
        raise RuntimeError("the page holds no console hook (wasmbrowsersafari.CONSOLE_HOOK), so its console can't be read: was it served as HTML through wasmbrowser.serve?")
    return [str(line) for line in cast(list[object], fresh)]


def _safari_processes() -> set[int]:
    """The pids of the running Safaris."""
    found = subprocess.run(["pgrep", "-x", "Safari"], capture_output=True, text=True)
    # pgrep exits 1 when nothing matches.
    if found.returncode not in (0, 1):
        raise RuntimeError(f"pgrep failed ({found.returncode}): {found.stderr.strip()}")
    return {int(pid) for pid in found.stdout.split()}


def _end_safaris(pids: set[int]) -> None:
    """Ends the Safaris a session launched, which outlive its end. One left running keeps the next session's window from coming up frontmost (a system dialog that took focus meanwhile, as GitHub's runner shows, stays in front of it), while a freshly launched Safari takes focus; one the user had running is never in `pids`. SIGTERM rather than AppleScript, which can ask the user for permission to control Safari."""
    for pid in pids:
        try:
            os.kill(pid, signal.SIGTERM)
        except ProcessLookupError:
            # Gone on its own since pgrep saw it: what was wanted.
            continue
    deadline = time.monotonic() + 15
    while pids & _safari_processes():
        if time.monotonic() > deadline:
            raise RuntimeError(f"Safari (pids {sorted(pids & _safari_processes())}) didn't end within 15s of SIGTERM")
        time.sleep(0.2)


def _free_port() -> int:
    # safaridriver takes a port, not 0; the gap before it binds this one is a race only another process taking it in that instant loses.
    with socket.socket() as probe:
        probe.bind(("127.0.0.1", 0))
        return int(probe.getsockname()[1])


class _Session:
    """safaridriver and the one WebDriver session it serves."""

    def __init__(self, safaridriver: str, log_path: str, startup: wasmbrowser.Startup) -> None:
        self.log_path = log_path
        self._log = open(log_path, "wb")
        self._safaridriver = safaridriver
        # The Safaris already running, which the session's end leaves alone (close).
        self._safaris_before = _safari_processes()
        # When the session began (wall clock), bounding what a diagnosis reads (safaridiag.collect).
        self.began = time.time()
        try:
            self._start()
        except BaseException:
            self._log.close()
            raise
        self._session: str | None = None
        try:
            with startup.phase("safaridriver"):
                self._await_driver(startup)
            with startup.phase("session"):
                value = cast(dict[str, object], self._call("POST", "/session", {"capabilities": {"alwaysMatch": {"browserName": "safari"}}}, startup.remaining()))
                self._session = str(value["sessionId"])
                capabilities = cast(dict[str, object], value.get("capabilities") or {})
                print(f"Safari {capabilities.get('browserVersion')} on macOS {capabilities.get('safari:platformVersion')}")
                self.command("POST", "/timeouts", {"script": _SCRIPT_TIMEOUT_MS})
        except Exception as error:
            print(f"--- safaridriver's log ({log_path}) ---\n{self.log_tail()}")
            safaridiag.collect(f"the session didn't start: {error}", self.began)
            self.close()
            raise
        except BaseException:
            # Interrupted (Ctrl-C): nothing to diagnose, only the session to end.
            print(f"--- safaridriver's log ({log_path}) ---\n{self.log_tail()}")
            self.close()
            raise

    def _start(self) -> None:
        self._port = _free_port()
        # Under CI, --diagnose: safaridriver logs its side of every session to ~/Library/Logs/com.apple.WebDriver, which a failure's diagnostics copy (safaridiag); on a developer's Mac those logs would pile up, since nothing removes them.
        diagnose = ["--diagnose"] if os.environ.get("CI") else []
        self._process = subprocess.Popen([self._safaridriver, *diagnose, "-p", str(self._port)], env=gpuvalidation.without(os.environ), stdin=subprocess.DEVNULL, stdout=self._log, stderr=self._log)

    def _await_driver(self, startup: wasmbrowser.Startup) -> None:
        exits = 0
        while True:
            if self._process.poll() is not None:
                # Started right after another session of the machine's ended, safaridriver has exited at once with nothing logged, in CI: a start racing that one's teardown, so it gets a second and third try, within the startup budget.
                exits += 1
                if exits == _STARTS:
                    raise RuntimeError(f"safaridriver exited ({self._process.returncode}) before serving, {_STARTS} times; its log: {self.log_tail()}")
                print(f"safaridriver exited ({self._process.returncode}) before serving; starting it again")
                time.sleep(min(1.0, startup.remaining()))
                self._start()
                continue
            try:
                self._call("GET", "/status", None, min(2.0, startup.remaining()))
                return
            except (urllib.error.URLError, ConnectionError):
                # Not listening yet.
                time.sleep(0.1)

    def log_tail(self) -> str:
        self._log.flush()
        with open(self.log_path, "rb") as handle:
            return handle.read()[-4000:].decode(errors="replace")

    def _call(self, method: str, path: str, body: object, timeout: float) -> object:
        data = None if body is None else json.dumps(body).encode()
        request = urllib.request.Request(f"http://127.0.0.1:{self._port}{path}", data=data, method=method, headers={"Content-Type": "application/json"})
        try:
            with urllib.request.urlopen(request, timeout=timeout) as response:
                payload = response.read()
        except urllib.error.HTTPError as error:
            raise WebDriverError(error_message(method, path, error.code, error.read())) from None
        except TimeoutError as error:
            raise TimeoutError(f"WebDriver {method} {path} got no response in {timeout:.0f}s") from error
        return cast(dict[str, object], json.loads(payload or b"{}")).get("value")

    def command(self, method: str, path: str, body: object = None, timeout: float = _COMMAND_TIMEOUT) -> object:
        """A command of the session."""
        assert self._session is not None
        return self._call(method, f"/session/{self._session}{path}", body, timeout)

    def close(self) -> None:
        """Ends the session and the driver, which closes Safari's automation window; whatever fails on the way, the driver ends and the log closes."""
        try:
            if self._session is not None:
                try:
                    self.command("DELETE", "", None, timeout=30)
                except (WebDriverError, OSError) as error:
                    print(f"warning: Safari's session didn't end cleanly ({type(error).__name__}: {error})")
                self._session = None
            self._process.terminate()
            try:
                self._process.wait(timeout=10)
            except subprocess.TimeoutExpired:
                self._process.kill()
                self._process.wait()
            _end_safaris(_safari_processes() - self._safaris_before)
        finally:
            self._log.close()


class SafariPage:
    """A page loaded in Safari, live for the `open_page` block (wasmbrowser.LoadedPage)."""

    def __init__(self, session: _Session) -> None:
        self._session = session
        self._console: list[str] = []
        # How many of the lines the page itself holds were read.
        self._read = 0

    @property
    def console(self) -> list[str]:
        # Read from the page on each access, since nothing pushes it: every line CONSOLE_HOOK added since the last read.
        fresh = self._session.command("POST", "/execute/sync", {"script": f"const lines = window.{_CONSOLE_GLOBAL}; return lines === undefined ? null : lines.slice(arguments[0]);", "args": [self._read]})
        lines = console_lines(fresh)
        self._read += len(lines)
        self._console += lines
        return self._console

    @property
    def caught(self) -> list[str]:
        # WebDriver classic can't pause on caught exceptions (browsers.Browser.trace_opener).
        return []

    def diagnose(self, reason: str) -> None:
        try:
            heartbeat = str(self._session.command("POST", "/execute/sync", {"script": _HEARTBEAT, "args": []}, 10))
        except (WebDriverError, OSError) as error:
            heartbeat = f"unreadable ({type(error).__name__}: {error})"
        print(f"page heartbeat: {heartbeat}")
        safaridiag.collect(reason, self._session.began)

    def evaluate(self, expression: str, timeout: float | None = None) -> object:
        result = self._session.command("POST", "/execute/async", {"script": _EVALUATE, "args": [expression]}, _COMMAND_TIMEOUT if timeout is None else timeout)
        return evaluate_result(expression, result)

    def screenshot_png(self, x: float, y: float, width: float, height: float) -> bytes:
        raise RuntimeError("the Safari driver takes no screenshots: on GitHub's macOS VM, Safari's GPU canvases come out blank (wasmbrowsersafari's module doc)")

    def write_clipboard(self, text: str) -> None:
        raise RuntimeError("the Safari driver can't write the clipboard (wasmbrowsersafari's module doc)")

    def ime_compose(self, text: str) -> None:
        raise RuntimeError("Safari's automation protocol (WebDriver classic) can't drive an IME composition; check browsers.Browser.ime first")

    def ime_commit(self, text: str) -> None:
        raise RuntimeError("Safari's automation protocol (WebDriver classic) can't drive an IME composition; check browsers.Browser.ime first")

    def touch(self, fingers: list[list[tuple[int, int]]]) -> None:
        raise RuntimeError("the Safari driver makes no touches: a Mac has no touchscreen")

    def hidden(self) -> AbstractContextManager[None]:
        raise RuntimeError("the Safari driver doesn't hide its page: its smoke runs without the hiding step")

    def reload(self) -> None:
        # The lines so far go with the page that has them.
        _ = self.console
        self._session.command("POST", "/refresh", {})
        self._read = 0

    def reload_with_preload(self, source: str) -> None:
        raise RuntimeError("WebDriver classic has no preload script, and Safari has no devicePixelContentBoxSize to take away")

    def perform(self, sources: list[dict[str, object]]) -> None:
        """Performs WebDriver Actions input sources (smokeinput.WebDriverInput). It never releases the actions, which would end a scroll with one back the other way; a call releases what it presses itself, since safaridriver loses a key held from an earlier call once another is pressed."""
        self._session.command("POST", "/actions", {"actions": sources})

    def window_size(self) -> tuple[int, int]:
        """The browser window's outer size in CSS pixels."""
        rect = self._session.command("GET", "/window/rect")
        if not isinstance(rect, dict) or not isinstance(rect.get("width"), int) or not isinstance(rect.get("height"), int):  # pyright: ignore[reportUnknownMemberType]
            raise WebDriverError(f"safaridriver's window rect isn't one: {rect!r}")
        return (cast(int, rect["width"]), cast(int, rect["height"]))

    def resize(self, size: tuple[int, int]) -> None:
        """Sets the browser window's outer size in CSS pixels."""
        self._session.command("POST", "/window/rect", {"width": size[0], "height": size[1]})


# What safaridriver answers a new session with until `safaridriver --enable` has run on the machine.
_NOT_ENABLED = "allow remote automation"


def refused_as_not_enabled(error: WebDriverError) -> bool:
    """Whether a refused new session means safaridriver hasn't been enabled, rather than any other failure."""
    return _NOT_ENABLED in str(error).lower()


def automation_enabled(safaridriver: str) -> bool:
    """Whether safaridriver may drive Safari, found by asking it for a session: `safaridriver --enable` leaves no preference to read. Any refusal but that one raises, since it isn't an answer to the question."""
    log_dir = os.path.join(util.repo_root(), "src", "target", "browser-profiles")
    os.makedirs(log_dir, exist_ok=True)
    log_path = os.path.join(log_dir, f"safaridriver-probe-{os.getpid()}-{time.monotonic_ns()}.log")
    try:
        _Session(safaridriver, log_path, wasmbrowser.Startup("Safari")).close()
        return True
    except WebDriverError as error:
        if refused_as_not_enabled(error):
            return False
        raise
    finally:
        if os.path.exists(log_path):
            os.remove(log_path)


def _has_focus(session: _Session) -> bool:
    return session.command("POST", "/execute/sync", {"script": "return document.hasFocus();", "args": []}) is True


def _await_focus(session: _Session, startup: wasmbrowser.Startup, seconds: float) -> bool:
    deadline = time.monotonic() + min(seconds, startup.remaining())
    while not _has_focus(session):
        if time.monotonic() > deadline:
            return False
        time.sleep(0.1)
    return True


def _took_focus(session: _Session, startup: wasmbrowser.Startup) -> bool:
    """Whether the page has the browser's focus, which a web window counts as its own (src/host-web/cs/host.js), switching to its own window when it comes up without."""
    if _await_focus(session, startup, 2.0):
        return True
    session.command("POST", "/window", {"handle": session.command("GET", "/window")})
    return _await_focus(session, startup, 3.0)


def _reactivated(session: _Session, startup: wasmbrowser.Startup) -> bool:
    """Whether the page has focus once its Safari is activated again, as a fresh launch would: a system dialog taking the focus after Safari's first launch keeps it from a new window of that Safari (GitHub's runner). Names the frontmost app first, so a log shows what had the focus."""
    front = safaridiag.run_command(["lsappinfo", "info", "-only", "name", "front"], 10).strip()
    print(f"Safari's page has no focus; the frontmost app is {front or 'unknown'}; activating Safari again")
    activated = safaridiag.run_command(["open", "-b", "com.apple.Safari"], 20).strip()
    if activated:
        print(f"activating Safari: {activated}")
    return _await_focus(session, startup, 3.0)


# How many sessions an open starts before a page without focus fails it (_open_focused).
_FOCUS_TRIES = 2


def _open_focused(safaridriver: str, log_path: str, startup: wasmbrowser.Startup, url: str) -> _Session:
    """A session with `url` loaded and focused. A system dialog arriving while Safari starts (GitHub's runner raises local-network prompts unasked) takes the focus and keeps it from that Safari, while a freshly launched one takes it back, so a page without focus gets one more session; a page that still has none fails the open, since every focus-dependent check would fail later for no visible reason."""
    for attempt in range(1, _FOCUS_TRIES + 1):
        session = _Session(safaridriver, log_path, startup)
        try:
            with startup.phase("navigate"):
                # Navigation returns once the page has loaded; the page's own sentinel or the caller's polls say when it's ready.
                session.command("POST", "/url", {"url": url}, startup.remaining())
            with startup.phase("focus"):
                focused = _took_focus(session, startup)
        except BaseException:
            print(f"--- safaridriver's log ({log_path}) ---\n{session.log_tail()}")
            session.close()
            raise
        if focused:
            return session
        session.close()
        if attempt < _FOCUS_TRIES:
            print("Safari's page has no focus; ending that Safari and starting another")
    raise RuntimeError(f"Safari's page has no focus, in {_FOCUS_TRIES} sessions")


# What starts a session with a page loaded and focused (_open_focused; a fake in the tests).
_Starter = Callable[[str, str, wasmbrowser.Startup, str], "_Session"]
# How many page servers a shared session binds before one comes up on a port none of its pages had (_SharedSession._serve_unused).
_PORT_TRIES = 5


def _new_log_path() -> str:
    log_dir = os.path.join(util.repo_root(), "src", "target", "browser-profiles")
    os.makedirs(log_dir, exist_ok=True)
    return os.path.join(log_dir, f"safaridriver-{os.getpid()}-{time.monotonic_ns()}.log")


class _SharedSession:
    """One Safari session that pages share (shared_pages): the first page starts it, and so does the first after a failure."""

    def __init__(self, start: _Starter) -> None:
        self._start = start
        self._session: _Session | None = None
        self._log_path = ""
        # The page servers' ports so far, so no two pages share an origin.
        self._ports: set[int] = set()

    @contextlib.contextmanager
    def open_page(self, safaridriver: str, serve_dir: str, page: str, screen: wasmbrowser.Screen, device_scale: float | None, isolated: bool) -> Generator[SafariPage, None, None]:
        """A PageOpener (wasmbrowser.PageOpener) loading `page` in the shared session, on the session's own desktop: Safari has no headless mode (a headless or X screen is refused, browsers.Browser.headless), and renders at the display's own pixel ratio (a device_scale is refused). On a failure in the block, safaridriver's log tail is printed, the Mac's evidence gathered (safaridiag), and the session ended."""
        if screen != wasmbrowser.DESKTOP:
            raise RuntimeError(f"Safari shows its window on the session's own desktop, not on {screen}")
        if device_scale is not None:
            raise RuntimeError("Safari renders at the display's pixel ratio; the driver can't set one")
        startup = wasmbrowser.Startup("Safari")
        with contextlib.ExitStack() as served:
            origin = self._serve_unused(served, serve_dir, isolated)
            session = self._load(safaridriver, startup, f"{origin}/{page}")
            try:
                print(startup.summary())
                loaded = SafariPage(session)
                # The adapter a runner-image update can change under the rows (Safari is the system's), named where a failure's log shows it.
                print(f"Safari's WebGPU adapter: {loaded.evaluate(_ADAPTER_INFO)}")
                yield loaded
            except Exception as error:
                print(f"--- safaridriver's log ({self._log_path}) ---\n{session.log_tail()}")
                safaridiag.collect(f"the page failed: {error}", session.began)
                self.end()
                raise
            except BaseException:
                # Interrupted (Ctrl-C), or the block abandoned: nothing to diagnose.
                print(f"--- safaridriver's log ({self._log_path}) ---\n{session.log_tail()}")
                self.end()
                raise

    def _serve_unused(self, served: contextlib.ExitStack, serve_dir: str, isolated: bool) -> str:
        """Serves `serve_dir` for the block `served` holds, on a port none of this session's pages had, so the page's origin is its own: nothing an earlier page stored (storage, caches, service workers) is the page's. A server on a used port stays bound until the block ends, so the next bind can't land on it again."""
        for _ in range(_PORT_TRIES):
            origin = served.enter_context(wasmbrowser.serve(serve_dir, isolated, head_script=CONSOLE_HOOK))
            port = int(origin.rsplit(":", 1)[1])
            if port not in self._ports:
                self._ports.add(port)
                return origin
        raise RuntimeError(f"the page server came up on ports this Safari session's pages already had, {_PORT_TRIES} times")

    def _load(self, safaridriver: str, startup: wasmbrowser.Startup, url: str) -> _Session:
        """The session with `url` loaded and focused: the shared one, in a fresh window, when there is one that will; else a new one (self._start), with its own retries."""
        if self._session is not None:
            try:
                with startup.phase("navigate"):
                    self._replace_window(self._session)
                    self._session.command("POST", "/url", {"url": url}, startup.remaining())
                with startup.phase("focus"):
                    if _took_focus(self._session, startup) or _reactivated(self._session, startup):
                        return self._session
                print("warning: Safari's page has no focus in the shared session, even with Safari activated again; starting another session")
            except (WebDriverError, OSError) as error:
                print(f"warning: the shared Safari session couldn't load the next page ({type(error).__name__}: {error}); starting another session\n--- safaridriver's log ({self._log_path}) ---\n{self._session.log_tail()}")
            self.end()
        self._log_path = _new_log_path()
        self._session = self._start(safaridriver, self._log_path, startup, url)
        return self._session

    def _replace_window(self, session: _Session) -> None:
        """Clears what the last page left that its origin doesn't hold apart, and closes its window for a fresh one: cookies are kept per host, not per port, and a closed window takes its page with it whatever Safari's page cache would keep, along with its history and window.name."""
        session.command("DELETE", "/cookie", None, 10)
        fresh = session.command("POST", "/window/new", {"type": "window"}, 30)
        if not isinstance(fresh, dict) or not isinstance(fresh.get("handle"), str):  # pyright: ignore[reportUnknownMemberType]
            raise WebDriverError(f"safaridriver's new window isn't one: {fresh!r}")
        handle = cast(str, fresh["handle"])
        session.command("DELETE", "/window", None, 30)
        session.command("POST", "/window", {"handle": handle}, 30)

    def end(self) -> None:
        if self._session is None:
            return
        session, self._session = self._session, None
        session.close()
        try:
            os.remove(self._log_path)
        except OSError as error:
            print(f"warning: couldn't remove safaridriver's log {self._log_path}: {error}")


@contextlib.contextmanager
def shared_pages() -> Generator[wasmbrowser.PageOpener, None, None]:
    """A PageOpener whose pages share one Safari session for the block, for a row that loads many pages in turn (browsers.Browser.shared_opener). On purpose, against a session per page: a session started right after another ended fails to connect to its Safari about once in a hundred on GitHub's runner ("waiting for its RWIApplication to appear"), and the Rust wasm suite's row loads one page per test binary, fifteen in a row. Each page loads in a fresh window, on an origin of its own, with the last page's cookies cleared (_SharedSession._replace_window). What one Safari keeps across them stays shared: its WebContent process, reused across same-site pages, and whatever a page set up beyond its origin and window. The caller ends the session after a page that fails, so a wedged Safari fails only that page."""
    shared = _SharedSession(_open_focused)
    try:
        yield shared.open_page
    finally:
        shared.end()


@contextlib.contextmanager
def open_page(safaridriver: str, serve_dir: str, page: str, screen: wasmbrowser.Screen, device_scale: float | None, isolated: bool) -> Generator[SafariPage, None, None]:
    """Safari's PageOpener: a shared session of one page (shared_pages), so a page of its own goes through the same code as a row's."""
    shared = _SharedSession(_open_focused)
    try:
        with shared.open_page(safaridriver, serve_dir, page, screen, device_scale, isolated) as loaded:
            yield loaded
    finally:
        shared.end()
