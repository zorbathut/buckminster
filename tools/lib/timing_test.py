"""Unit tests for lib/timing.py: spans written to a sink and read back, and span names that hold across checkouts."""

import io
import json
import os
import subprocess
import sys
import tempfile
import unittest
from collections.abc import Callable
from contextlib import redirect_stdout
from unittest import mock

from lib import timing


def _lines(sink: str) -> list[dict[str, object]]:
    with open(sink, encoding="utf-8") as handle:
        return [json.loads(line) for line in handle]


def write_events(sink: str, events: list[tuple[str, str, str | bool, float]]) -> None:
    """A sink as processes would have written it: (event, id, name or ok, stamp) each. A begin's id names its parent after a slash: "2/1" began inside span 1."""
    with open(sink, "w", encoding="utf-8") as handle:
        for event, ident, value, stamp in events:
            ident, _, parent = ident.partition("/")
            line: dict[str, object] = {"event": event, "id": ident, "t": stamp}
            if event == "begin":
                line.update(name=value, parent=parent or None)
            else:
                line["ok"] = value
            handle.write(json.dumps(line) + "\n")


class Spans(unittest.TestCase):
    def setUp(self) -> None:
        self.work = tempfile.TemporaryDirectory()
        self.sink = os.path.join(self.work.name, "spans")
        # Set in setup, and restored afterwards: the sink is process environment, which a test run may have inherited.
        patcher = mock.patch.dict(os.environ, {timing.SINK_ENV: self.sink})
        patcher.start()
        os.environ.pop(timing.PARENT_ENV, None)
        self.addCleanup(patcher.stop)
        self.addCleanup(self.work.cleanup)

    def test_a_span_writes_its_begin_and_its_end(self) -> None:
        with timing.span("build-rust"):
            pass
        begin, end = _lines(self.sink)
        self.assertEqual((begin["event"], begin["name"], end["event"], end["ok"], end["id"]), ("begin", "build-rust", "end", True, begin["id"]))

    def test_an_exception_fails_the_span_and_goes_on(self) -> None:
        with self.assertRaises(ZeroDivisionError):
            with timing.span("publish"):
                raise ZeroDivisionError("the publish failed")
        self.assertFalse(_lines(self.sink)[1]["ok"])

    def test_the_caller_can_fail_a_span(self) -> None:
        with timing.span("smoke") as handle:
            handle.ok = False
        self.assertFalse(_lines(self.sink)[1]["ok"])

    def test_decorated_functions_report_their_verdicts(self) -> None:
        class Outcome:
            def __init__(self, reasons: list[str]) -> None:
                self.reasons = reasons

        judged: Callable[[list[str]], Outcome] = timing.timed_judged("page")(Outcome)
        passed: Callable[[bool], bool] = timing.timed_passed("smoke")(lambda verdict: verdict)
        judged([])
        judged(["the page logged an error"])
        passed(True)
        passed(False)
        self.assertEqual([span["ok"] for span in timing.read_spans(self.sink, 0.0)], [True, False, True, False])

    def test_spans_nest_in_the_spans_they_began_in_and_in_other_processes(self) -> None:
        # The outer span's open id reaches the processes it starts, whose spans name it as their parent.
        with timing.span("export"):
            subprocess.run([sys.executable, "-c", "from lib import timing\nwith timing.span('build-rust-export'):\n    pass\n"], cwd=os.path.dirname(os.path.dirname(os.path.abspath(__file__))), check=True)
            with timing.span("publish"):
                pass
        self.assertEqual([(span["name"], span["depth"]) for span in timing.read_spans(self.sink, 0.0)], [("export", 0), ("build-rust-export", 1), ("publish", 1)])
        self.assertNotIn(timing.PARENT_ENV, os.environ)

    def test_a_dead_writers_open_span_leaves_the_rest_nested_as_they_were(self) -> None:
        write_events(self.sink, [("begin", "1", "export", 100.0), ("begin", "2/1", "build-rust-export", 101.0), ("begin", "3", "cargo test", 104.0), ("end", "3", False, 105.0)])
        self.assertEqual([(span["name"], span["depth"], span["seconds"]) for span in timing.read_spans(self.sink, 99.0)], [("export", 0, None), ("build-rust-export", 1, None), ("cargo test", 0, 1.0)])

    def test_a_torn_line_is_dropped_and_said(self) -> None:
        write_events(self.sink, [("begin", "1", "publish", 1.0)])
        with open(self.sink, "a", encoding="utf-8") as handle:
            handle.write('{"event": "end", "id"')
        output = io.StringIO()
        with redirect_stdout(output):
            spans = timing.read_spans(self.sink, 0.0)
        self.assertEqual([span["seconds"] for span in spans], [None])
        self.assertTrue(output.getvalue())

    def test_an_unwritable_sink_is_said_once_and_the_span_still_runs(self) -> None:
        output = io.StringIO()
        ran: list[str] = []
        with mock.patch.dict(os.environ, {timing.SINK_ENV: os.path.join(self.work.name, "missing", "spans")}), mock.patch.object(timing, "_sink_failed", False), redirect_stdout(output):
            with timing.span("build"):
                ran.append("build")
            with timing.span("matrix"):
                ran.append("matrix")
        self.assertEqual(ran, ["build", "matrix"])
        self.assertEqual(len(output.getvalue().splitlines()), 1)

    def test_spans_read_back_with_offsets_from_the_anchor(self) -> None:
        write_events(self.sink, [("begin", "1", "export", 100.0), ("begin", "2/1", "build-rust-export", 101.0), ("end", "2", True, 103.5), ("begin", "3/1", "publish", 104.0), ("end", "3", False, 105.0), ("end", "1", True, 106.0)])
        self.assertEqual(timing.read_spans(self.sink, 99.0), [
            {"name": "export", "start": 1.0, "seconds": 6.0, "ok": True, "depth": 0},
            {"name": "build-rust-export", "start": 2.0, "seconds": 2.5, "ok": True, "depth": 1},
            {"name": "publish", "start": 5.0, "seconds": 1.0, "ok": False, "depth": 1},
        ])

    def test_a_span_that_never_ended_reads_as_unfinished(self) -> None:
        write_events(self.sink, [("begin", "1", "page", 10.0)])
        self.assertEqual(timing.read_spans(self.sink, 10.0), [{"name": "page", "start": 0.0, "seconds": None, "ok": None, "depth": 0}])

    def test_no_sink_records_nothing(self) -> None:
        with mock.patch.dict(os.environ, {timing.SINK_ENV: ""}):
            with timing.span("build"):
                pass
        self.assertFalse(os.path.exists(self.sink))
        self.assertEqual(timing.read_spans(self.sink, 0.0), [])


class Labels(unittest.TestCase):
    def test_a_command_is_named_alike_in_every_checkout(self) -> None:
        for root in ("/home/a/checkout", "/workspace"):
            self.assertEqual(timing.command_label([os.path.join(root, ".tools", "cargo", "bin", "cargo"), "test", "-p", "buckminster-rll"], root), "cargo test -p buckminster-rll")
            self.assertEqual(timing.command_label([sys.executable, "-u", os.path.join(root, "tools", "check.py")], root), "python -u tools/check.py")
            self.assertEqual(timing.command_label(["dotnet", "test", "--solution", os.path.join(root, "demo", "usergame", "BuckminsterDemo.slnx")], root), "dotnet test --solution demo/usergame/BuckminsterDemo.slnx")

    def test_a_windows_checkouts_paths_are_named_with_forward_slashes(self) -> None:
        root = "C:\\work\\checkout"
        self.assertEqual(timing.command_label([sys.executable, "-u", root + "\\tools\\check.py"], root), "python -u tools/check.py")
        self.assertEqual(timing.label(f"publish {root}\\demo\\usergame to {root}", root), "publish demo/usergame to .")

    def test_cargos_hash_suffix_is_dropped(self) -> None:
        self.assertEqual(timing.label("buckminster_core-0123456789abcdef.wasm", "/x"), "buckminster_core.wasm")
        self.assertEqual(timing.label("rll-0123456789abcdef", "/x"), "rll")


if __name__ == "__main__":
    unittest.main()
