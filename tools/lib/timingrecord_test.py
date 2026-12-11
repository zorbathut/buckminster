"""Unit tests for lib/timingrecord.py: test-all's run record built from the scheduler's report and the rows' spans, and the summary printed from it."""

import json
import os
import tempfile
import unittest

from lib import sections
from lib import timingrecord
from lib.timing_test import write_events


def _facts(outcome: str, memory: tuple[float, float] | None = (1000.4, 2000.6)) -> timingrecord.RunFacts:
    return timingrecord.RunFacts(started_utc="2026-12-11T10:00:00Z", commit="abc", dirty=False, worktree="instance6", argv=["--row", "test-cells"], rows=["test-publish", "test-cells", "test-gone", "test-windows-only"], not_run={"test-windows-only": "only on Windows"}, complete=False, host={"name": "test-host"}, outcome=outcome, memory_start_mib=None if memory is None else memory[0], memory_peak_mib=None if memory is None else memory[1])


class Record(unittest.TestCase):
    def setUp(self) -> None:
        self.work = tempfile.TemporaryDirectory()
        self.addCleanup(self.work.cleanup)
        self.report = sections.Report()
        self.report.outcomes["test-publish"] = sections.Outcome("test-publish", True, 30.0, sections.Schedule(10.0, 12.0, sections.Wait(slot=0.5, holds={"cargo": 1.5})))
        self.report.outcomes["test-gone"] = sections.Outcome("test-gone", False, 0.0, None)
        self.report.scheduled["test-cells"] = sections.Schedule(42.0, 42.0)
        self.report.memory_start_mib, self.report.memory_peak_mib = 1000.4, 2000.6
        self.sink = os.path.join(self.work.name, "test-publish.spans")
        write_events(self.sink, [("begin", "1", "publish", 13.0), ("begin", "2/1", "build-rust", 14.0), ("end", "2", True, 20.0), ("end", "1", True, 41.0)])

    def rows(self) -> list[dict[str, object]]:
        return [timingrecord.row_entry(name, self.report, os.path.join(self.work.name, f"{name}.spans"), 10.0, 50.0) for name in ("test-publish", "test-cells", "test-gone")]

    def test_the_record_holds_the_runs_facts_its_spans_and_its_rows(self) -> None:
        record = timingrecord.run_record(_facts("interrupted"), [{"name": "build", "start": 0.0, "seconds": 9.0, "ok": True, "depth": 0}], self.rows())
        self.assertEqual(record, {
            "format": 1,
            "started_utc": "2026-12-11T10:00:00Z",
            "commit": "abc",
            "dirty": False,
            "worktree": "instance6",
            "argv": ["--row", "test-cells"],
            "selection": {"complete": False, "rows": ["test-publish", "test-cells", "test-gone", "test-windows-only"], "not_run": {"test-windows-only": "only on Windows"}},
            "host": {"name": "test-host"},
            "outcome": "interrupted",
            "memory_mib": {"start": 1000, "peak": 2001},
            "spans": [{"name": "build", "start": 0.0, "seconds": 9.0, "ok": True, "depth": 0}],
            "rows": [
                {"name": "test-publish", "verdict": "pass", "ready": 0.0, "start": 2.0, "seconds": 30.0, "wait": {"slot": 0.5, "holds": {"cargo": 1.5}}, "phases": [
                    {"name": "publish", "start": 1.0, "seconds": 28.0, "ok": True, "depth": 0},
                    {"name": "build-rust", "start": 2.0, "seconds": 6.0, "ok": True, "depth": 1},
                ]},
                {"name": "test-cells", "verdict": "interrupted", "ready": 32.0, "start": 32.0, "seconds": 8.0, "wait": {"slot": 0.0, "holds": {}}, "phases": []},
                {"name": "test-gone", "verdict": "unrunnable"},
            ],
        })

    def test_a_killed_row_says_so(self) -> None:
        self.report.killed.add("test-publish")
        self.assertEqual(self.rows()[0]["verdict"], "killed")

    def test_a_row_that_never_started_says_so(self) -> None:
        self.assertEqual(timingrecord.row_entry("test-later", self.report, "", 10.0, 50.0), {"name": "test-later", "verdict": "unstarted"})

    def test_a_row_held_back_when_the_run_stopped_keeps_its_wait(self) -> None:
        self.report.scheduled["test-held"] = sections.Schedule(20.0, None, sections.Wait(holds={"cargo": 30.0}))
        self.assertEqual(timingrecord.row_entry("test-held", self.report, "", 10.0, 50.0), {"name": "test-held", "verdict": "waiting", "ready": 10.0, "wait": {"slot": 0.0, "holds": {"cargo": 30.0}}})

    def test_a_run_stopped_before_the_matrix_measured_no_memory(self) -> None:
        self.assertEqual(timingrecord.run_record(_facts("build-failed", memory=None), [], [])["memory_mib"], {"start": None, "peak": None})

    def test_an_outcome_outside_the_vocabulary_is_refused(self) -> None:
        with self.assertRaises(ValueError):
            timingrecord.run_record(_facts("sort of passed"), [], [])

    def test_the_summary_marks_only_verdicts_pass_or_fail(self) -> None:
        self.report.scheduled.clear()
        self.report.outcomes["test-cells"] = sections.Outcome("test-cells", False, 3.0, sections.Schedule(42.0, 43.0))
        spans: list[dict[str, object]] = [
            {"name": "provision", "start": 0.0, "seconds": 1.0, "ok": True, "depth": 0},
            {"name": "build", "start": 1.0, "seconds": 9.0, "ok": True, "depth": 0},
            {"name": "build-rust", "start": 2.0, "seconds": 5.0, "ok": True, "depth": 1},
            {"name": "matrix", "start": 10.0, "seconds": 40.0, "ok": True, "depth": 0},
            {"name": timingrecord.COVERED_SPAN, "start": 50.0, "seconds": 1.0, "ok": True, "depth": 0},
        ]
        lines = timingrecord.summary_lines(timingrecord.run_record(_facts("failed"), spans, self.rows()))
        marked = sorted(line.split()[0] for line in lines if " PASS " in line or " FAIL " in line)
        self.assertEqual(marked, sorted([timingrecord.COVERED_SPAN, "test-publish", "test-cells", "test-gone"]))
        # The build's target and its remainder, then the publish row's phase, whose own phase nests a level deeper.
        self.assertEqual(len([line for line in lines if line.startswith("  ") and not line.startswith("    ")]), 3)
        self.assertTrue(any(line.startswith("    build-rust") for line in lines))
        # The hold a row waited on is named on its line, and a row that didn't wait says nothing of it.
        (published,) = [line for line in lines if line.startswith("test-publish")]
        (cells,) = [line for line in lines if line.startswith("test-cells")]
        self.assertIn("cargo", published)
        self.assertNotIn("cargo", cells)
        self.assertTrue(any(line.startswith("test-windows-only") and "NOT RUN" in line for line in lines))

    def test_a_record_is_written_whole(self) -> None:
        path = os.path.join(self.work.name, timingrecord.HISTORY_DIR, "run.json")
        timingrecord.write_record(path, {"format": 1})
        self.assertEqual(os.listdir(os.path.dirname(path)), ["run.json"])
        with open(path, encoding="utf-8") as handle:
            self.assertEqual(json.load(handle), {"format": 1})


if __name__ == "__main__":
    unittest.main()
