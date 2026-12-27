"""Unit tests for the browser driver's report and event parsing, its protocol client, its startup budget, the page run's stall diagnosis, and the page server's script injection."""

import base64
import contextlib
import json
import os
import tempfile
import unittest
import urllib.request

from collections.abc import Generator

from lib import wasmbrowser
from lib import webvariant


class GoldenFailures(unittest.TestCase):
    # The C# Golden.ReportDump writes these lines into a failing test's message, which the report indents only on its first line.
    def test_report_lines_decode_into_the_dump_dir(self) -> None:
        png = b"\x89PNG fake bytes"
        report = f"FAIL Some.Test\n    golden 'tri': 3 of 16 pixels differ; actual at the report line below\nBUCKMINSTER-GOLDEN-FAILURE tri.actual.png {base64.b64encode(png).decode()}\nPASS Other.Test\n"
        with tempfile.TemporaryDirectory() as scratch:
            written = wasmbrowser.save_golden_failures(report, os.path.join(scratch, "dumps"))
            self.assertEqual(written, [os.path.join(scratch, "dumps", "tri.actual.png")])
            with open(written[0], "rb") as handle:
                self.assertEqual(handle.read(), png)

    def test_an_indented_line_still_decodes(self) -> None:
        report = f"  Multiple failures:\n    BUCKMINSTER-GOLDEN-FAILURE tri.diff.png {base64.b64encode(b'y').decode()}\n"
        with tempfile.TemporaryDirectory() as scratch:
            self.assertEqual(len(wasmbrowser.save_golden_failures(report, scratch)), 1)

    def test_a_name_cannot_escape_the_dump_dir(self) -> None:
        report = f"BUCKMINSTER-GOLDEN-FAILURE ../../escape.png {base64.b64encode(b'x').decode()}\n"
        with tempfile.TemporaryDirectory() as scratch:
            written = wasmbrowser.save_golden_failures(report, os.path.join(scratch, "dumps"))
            self.assertEqual(written, [os.path.join(scratch, "dumps", "escape.png")])



class _Chrome:
    """A CdpTransport whose browser answers each command with the next of `replies`: the messages it sends, the last of which answers the command unless `answers` is False."""

    def __init__(self, replies: list[list[dict[str, object]]], answers: bool = True) -> None:
        self.sent: list[dict[str, object]] = []
        self._replies = replies
        self._answers = answers
        self._pending: list[dict[str, object]] = []

    def send(self, message: str) -> None:
        command: dict[str, object] = json.loads(message)
        self.sent.append(command)
        if self._replies:
            *events, reply = self._replies.pop(0)
            self._pending += [*events, {**reply, "id": command["id"]} if self._answers else reply]

    def receive(self, deadline: float) -> str:
        if not self._pending:
            raise TimeoutError("nothing to read")
        return json.dumps(self._pending.pop(0))


class Protocol(unittest.TestCase):
    def test_a_commands_reply_is_found_among_events_whose_console_lines_are_kept(self) -> None:
        said: dict[str, object] = {"method": "Runtime.consoleAPICalled", "params": {"type": "warning", "args": [{"value": "careful"}, {"value": 3}]}}
        thrown: dict[str, object] = {"method": "Runtime.exceptionThrown", "params": {"exceptionDetails": {"exception": {"description": "Error: no"}, "stackTrace": {"callFrames": [{"functionName": "f", "url": "u", "lineNumber": 1, "columnNumber": 2}]}}}}
        client = wasmbrowser.CdpClient(_Chrome([[said, thrown, {"result": {"value": 1}}]]))
        self.assertEqual(client.command("Runtime.evaluate"), {"value": 1})
        self.assertEqual(client.console, ["warning: careful 3", "exception: Error: no\n    at f (u:1:2)"])

    def test_a_refused_command_raises_what_chrome_said(self) -> None:
        with self.assertRaisesRegex(RuntimeError, "Page.reload.*no such page"):
            wasmbrowser.CdpClient(_Chrome([[{"error": {"message": "no such page"}}]])).command("Page.reload")

    def test_an_unanswered_command_times_out_naming_itself(self) -> None:
        with self.assertRaisesRegex(TimeoutError, "Page.reload"):
            wasmbrowser.CdpClient(_Chrome([[{"id": 99, "result": {}}]], answers=False)).command("Page.reload")

    def test_a_traced_exception_is_kept_and_the_page_resumed_in_its_session(self) -> None:
        paused: dict[str, object] = {"method": "Debugger.paused", "sessionId": "S", "params": {"reason": "exception", "data": {"description": "TypeError: x"}, "callFrames": []}}
        chrome = _Chrome([[paused, {"result": {}}]])
        client = wasmbrowser.CdpClient(chrome)
        client.command("Runtime.enable", session="S")
        self.assertEqual(client.caught, ["caught exception: TypeError: x"])
        self.assertEqual((chrome.sent[-1]["method"], chrome.sent[-1]["sessionId"]), ("Debugger.resume", "S"))


class PausedExceptions(unittest.TestCase):
    # Shaped like Chrome's Debugger.paused for a caught exception: the frames are what makes the report worth having.
    def test_an_exception_names_itself_and_its_frames(self) -> None:
        params: dict[str, object] = {
            "reason": "exception",
            "data": {"description": "TypeError: Cannot read properties of null (reading 'getContext')"},
            "callFrames": [
                {"functionName": "_wgpuInstanceCreateSurface", "url": "http://host/dotnet.native.js", "location": {"lineNumber": 6256}},
                {"functionName": "", "url": "http://host/dotnet.native.wasm", "location": {"lineNumber": 0}},
            ],
        }
        described = wasmbrowser.describe_paused(params)
        assert described is not None
        self.assertIn("TypeError: Cannot read properties of null", described)
        self.assertIn("_wgpuInstanceCreateSurface (http://host/dotnet.native.js:6256)", described)
        self.assertIn("(anonymous) (http://host/dotnet.native.wasm:0)", described)

    def test_routine_runtime_control_flow_is_dropped(self) -> None:
        for description in ("ErrnoError", "ExitStatus"):
            self.assertIsNone(wasmbrowser.describe_paused({"reason": "exception", "data": {"description": description}, "callFrames": []}))

    def test_a_pause_that_is_not_an_exception_is_dropped(self) -> None:
        self.assertIsNone(wasmbrowser.describe_paused({"reason": "other", "callFrames": []}))


class _Clock:
    def __init__(self) -> None:
        self.now = 1000.0

    def __call__(self) -> float:
        return self.now


class Startup(unittest.TestCase):
    def test_the_phases_share_one_budget(self) -> None:
        clock = _Clock()
        startup = wasmbrowser.Startup("Browser", clock)
        with startup.phase("first"):
            clock.now += 50
        self.assertEqual(startup.remaining(), wasmbrowser.STARTUP_TIMEOUT - 50)
        clock.now += wasmbrowser.STARTUP_TIMEOUT
        with self.assertRaises(TimeoutError) as raised:
            with startup.phase("second"):
                startup.remaining()
        self.assertIn("second", str(raised.exception))

    def test_the_summary_names_every_phase(self) -> None:
        clock = _Clock()
        startup = wasmbrowser.Startup("Browser", clock)
        for name in ("first", "second"):
            with startup.phase(name):
                clock.now += 2
        summary = startup.summary()
        self.assertIn("first", summary)
        self.assertIn("second", summary)

    def test_a_phase_that_runs_out_names_itself_and_the_phases_before_it(self) -> None:
        startup = wasmbrowser.Startup("Browser", _Clock())
        with startup.phase("first"):
            pass
        with self.assertRaises(TimeoutError) as raised:
            with startup.phase("second"):
                raise TimeoutError("no response")
        self.assertIn("second", str(raised.exception))
        self.assertIn("first", str(raised.exception))
        self.assertIn("no response", str(raised.exception))


class _Page:
    """A LoadedPage whose console grows by `lines_per_poll` lines each poll, and whose report gives the sentinel at poll `exit_at`, if ever."""

    def __init__(self, clock: _Clock, lines_per_poll: int, exit_at: int | None) -> None:
        self._clock = clock
        self._lines_per_poll = lines_per_poll
        self._exit_at = exit_at
        self.polls = 0
        self.console: list[str] = []
        self.caught: list[str] = []
        self.diagnosed: list[tuple[float, str]] = []

    def evaluate(self, expression: str, timeout: float | None = None) -> object:
        self.polls += 1
        self.console += ["log: a test"] * self._lines_per_poll
        return "BUCKMINSTER-TEST-EXIT:0" if self.polls == self._exit_at else ""

    def diagnose(self, reason: str) -> None:
        self.diagnosed.append((self._clock.now, reason))
        # A diagnosis takes time of its own, which comes out of the page's deadline.
        self._clock.now += 30


def _run(page: _Page, clock: _Clock, timeout: float) -> wasmbrowser.PageRun:
    @contextlib.contextmanager
    def opener() -> Generator[_Page, None, None]:
        yield page

    def sleep(seconds: float) -> None:
        clock.now += seconds

    return wasmbrowser.run_page(opener, timeout, clock, sleep)  # type: ignore[arg-type]


class RunPageStall(unittest.TestCase):
    def test_a_silent_page_is_diagnosed_once_and_the_diagnosis_extends_its_deadline(self) -> None:
        clock = _Clock()
        start = clock.now
        page = _Page(clock, lines_per_poll=0, exit_at=None)
        run = _run(page, clock, 300)
        self.assertIsNone(run.code)
        self.assertEqual(len(page.diagnosed), 1)
        self.assertGreaterEqual(page.diagnosed[0][0] - start, wasmbrowser.STALL_SECONDS)
        # The 30s the fake diagnosis took went onto the deadline.
        self.assertGreaterEqual(clock.now - start, 330)
        self.assertLess(clock.now - start, 331)

    def test_a_page_that_keeps_logging_is_diagnosed_only_when_the_sentinel_never_comes(self) -> None:
        clock = _Clock()
        page = _Page(clock, lines_per_poll=1, exit_at=None)
        _run(page, clock, 300)
        self.assertEqual([reason for _, reason in page.diagnosed], ["the sentinel never came"])

    def test_a_page_that_exits_in_time_is_never_diagnosed(self) -> None:
        clock = _Clock()
        page = _Page(clock, lines_per_poll=1, exit_at=500)
        run = _run(page, clock, 300)
        self.assertEqual(run.code, 0)
        self.assertEqual(page.diagnosed, [])


class HeadScript(unittest.TestCase):
    def test_the_script_runs_first_in_the_head(self) -> None:
        self.assertEqual(wasmbrowser.inject_head('<html><HEAD lang="en"><script src="main.js"></script></head></html>', "hook()"), '<html><HEAD lang="en"><script>hook()</script><script src="main.js"></script></head></html>')

    def test_without_a_head_it_follows_the_html_tag_else_leads(self) -> None:
        self.assertEqual(wasmbrowser.inject_head("<html><body></body></html>", "hook()"), "<html><script>hook()</script><body></body></html>")
        self.assertEqual(wasmbrowser.inject_head("<p>bare</p>", "hook()"), "<script>hook()</script><p>bare</p>")

    def test_a_header_element_is_not_the_head(self) -> None:
        self.assertEqual(wasmbrowser.inject_head("<html><header></header></html>", "hook()"), "<html><script>hook()</script><header></header></html>")


class Serve(unittest.TestCase):
    def _fetch(self, origin: str, path: str) -> str:
        with urllib.request.urlopen(f"{origin}/{path}", timeout=10) as response:
            return response.read().decode()

    def test_only_html_gets_the_script_and_only_when_asked(self) -> None:
        with tempfile.TemporaryDirectory() as site:
            with open(os.path.join(site, "index.html"), "w", encoding="utf-8") as handle:
                handle.write("<html><head></head></html>")
            with open(os.path.join(site, "main.js"), "w", encoding="utf-8") as handle:
                handle.write("<head>")
            with wasmbrowser.serve(site, False, head_script="hook()") as origin:
                self.assertEqual(self._fetch(origin, ""), "<html><head><script>hook()</script></head></html>")
                self.assertEqual(self._fetch(origin, "index.html"), "<html><head><script>hook()</script></head></html>")
                self.assertEqual(self._fetch(origin, "main.js"), "<head>")
            with wasmbrowser.serve(site, False) as origin:
                self.assertEqual(self._fetch(origin, "index.html"), "<html><head></head></html>")

    def test_an_injected_page_keeps_its_isolation_headers(self) -> None:
        with tempfile.TemporaryDirectory() as site:
            with open(os.path.join(site, "index.html"), "w", encoding="utf-8") as handle:
                handle.write("<html></html>")
            with wasmbrowser.serve(site, True, head_script="hook()") as origin:
                with urllib.request.urlopen(f"{origin}/index.html", timeout=10) as response:
                    for name, value in webvariant.ISOLATION_HEADERS:
                        self.assertEqual(response.headers[name], value)


if __name__ == "__main__":
    unittest.main()
