"""Unit tests for test-all's section scheduler: what starts when, what never runs, and when a log may print."""

import contextlib
import io
import os
import sys
import tempfile
import time
import unittest
from collections.abc import Generator
from contextlib import redirect_stdout
from unittest import mock

from lib import sections


def _section(name: str, needs: tuple[str, ...] = (), holds: tuple[str, ...] = ()) -> sections.Section:
    return sections.Section(name, (sys.executable, "-c", "pass"), needs, holds)


def _python(code: str) -> tuple[str, ...]:
    return (sys.executable, "-c", code)


# A process that touches `path` every tenth of a second until killed: alive while the file's mtime keeps moving.
_HEARTBEAT = "import os, sys, time\nwhile True:\n    open(sys.argv[1], 'w').close()\n    time.sleep(0.1)\n"


def _beating(path: str) -> bool:
    before = os.stat(path).st_mtime_ns
    time.sleep(1.0)
    return os.stat(path).st_mtime_ns != before


_HOLDS = {"tree": 1, "budget": 2}


class NextStep(unittest.TestCase):
    def test_a_section_waits_for_its_needs_to_pass(self) -> None:
        listed = [_section("publish"), _section("cell", needs=("publish",))]
        self.assertEqual(sections.next_step(listed, {}, [], 4, _HOLDS).start, ["publish"])
        self.assertEqual(sections.next_step(listed, {}, ["publish"], 4, _HOLDS).start, [])
        self.assertEqual(sections.next_step(listed, {"publish": True}, [], 4, _HOLDS).start, ["cell"])

    def test_a_failed_need_makes_its_dependents_unrunnable(self) -> None:
        listed = [_section("publish"), _section("cell", needs=("publish",)), _section("other")]
        step = sections.next_step(listed, {"publish": False}, [], 4, _HOLDS)
        self.assertEqual(step.unrunnable, [("cell", "publish")])
        self.assertEqual(step.start, ["other"])

    def test_a_hold_admits_no_more_than_its_capacity(self) -> None:
        listed = [_section("a", holds=("tree",)), _section("b", holds=("tree",)), _section("c", holds=("budget",)), _section("d", holds=("budget",)), _section("e", holds=("budget",))]
        self.assertEqual(sections.next_step(listed, {}, [], 8, _HOLDS).start, ["a", "c", "d"])
        self.assertEqual(sections.next_step(listed, {}, ["a", "c"], 8, _HOLDS).start, ["d"])

    def test_no_more_start_than_there_are_free_slots(self) -> None:
        listed = [_section(name) for name in "abcde"]
        self.assertEqual(sections.next_step(listed, {}, ["a"], 3, _HOLDS).start, ["b", "c"])

    def test_the_longest_chain_starts_first_and_declared_order_breaks_ties(self) -> None:
        listed = [_section("lone"), _section("other-lone"), _section("publish"), _section("cell", needs=("publish",)), _section("after-cell", needs=("cell",))]
        self.assertEqual(sections.next_step(listed, {}, [], 2, _HOLDS).start, ["publish", "lone"])


    def test_what_holds_a_section_back_is_named(self) -> None:
        listed = [_section("a", holds=("tree",)), _section("b", holds=("tree",)), _section("c"), _section("d", holds=("tree",))]
        step = sections.next_step(listed, {}, ["a"], 2, _HOLDS)
        self.assertEqual(step.start, ["c"])
        # b's hold is at capacity even though a slot was free when its turn came; d is held back by the same hold, though the slots ran out before its turn too.
        self.assertEqual(step.blocked, {"b": "tree", "d": "tree"})

    def test_a_section_whose_holds_are_free_waits_on_a_slot(self) -> None:
        listed = [_section("a"), _section("b", holds=("budget",)), _section("c")]
        step = sections.next_step(listed, {}, ["a"], 2, _HOLDS)
        self.assertEqual(step.start, ["b"])
        self.assertEqual(step.blocked, {"c": None})


class Validate(unittest.TestCase):
    def test_a_need_declared_later_is_refused(self) -> None:
        with self.assertRaises(ValueError):
            sections.validate([_section("cell", needs=("publish",)), _section("publish")], _HOLDS)

    def test_an_undeclared_hold_is_refused(self) -> None:
        with self.assertRaises(ValueError):
            sections.validate([_section("a", holds=("nope",))], _HOLDS)

    def test_a_duplicate_name_is_refused(self) -> None:
        with self.assertRaises(ValueError):
            sections.validate([_section("a"), _section("a")], _HOLDS)


class Printable(unittest.TestCase):
    def test_logs_print_in_declared_order_only(self) -> None:
        listed = [_section(name) for name in "abc"]
        self.assertEqual(sections.printable(listed, {"b", "c"}, 0), 0)
        self.assertEqual(sections.printable(listed, {"a", "c"}, 0), 1)
        self.assertEqual(sections.printable(listed, {"a", "b", "c"}, 1), 3)


class Run(unittest.TestCase):
    def test_every_section_runs_as_a_child_and_reports_its_verdict(self) -> None:
        # The real child path, on sections that only print: verdicts, unrun dependents, the logs printed whole in declared order, and a log that isn't ASCII.
        listed = [
            sections.Section("first", _python("print(\"first's output \\u306b\")")),
            sections.Section("broken", _python("import sys; print(\"broken's output\"); sys.exit(1)")),
            sections.Section("after-broken", _python("print('never printed')"), needs=("broken",)),
            sections.Section("raises", _python("1 / 0")),
        ]
        with tempfile.TemporaryDirectory() as logs:
            captured = io.StringIO()
            # The children write to their own logs; only the parent's prints come here, and the parent copies the logs in.
            with redirect_stdout(captured):
                report = sections.Report()
                sections.run(listed, logs, lambda name: print(f"== {name}"), report)
            self.assertEqual(sorted(os.listdir(logs)), ["broken.log", "first.log", "raises.log"])
        self.assertEqual([(outcome.name, outcome.passed) for outcome in [report.outcomes[section.name] for section in listed]], [("first", True), ("broken", False), ("after-broken", False), ("raises", False)])
        text = captured.getvalue()
        banners = [line for line in text.splitlines() if line.startswith("== ")]
        self.assertEqual(banners, ["== first", "== broken", "== after-broken", "== raises"])
        self.assertIn("first's output \u306b", text)
        self.assertNotIn("never printed", text)
        self.assertIn("ZeroDivisionError", text)

    def test_a_hung_section_is_killed_with_what_it_started(self) -> None:
        with tempfile.TemporaryDirectory() as work:
            heartbeat = os.path.join(work, "beat")
            script = os.path.join(work, "beat.py")
            with open(script, "w", encoding="utf-8") as f:
                f.write(_HEARTBEAT)
            hung = _python(f"import subprocess, sys, time\nsubprocess.Popen([sys.executable, {script!r}, {heartbeat!r}])\ntime.sleep(600)\n")
            logs = os.path.join(work, "logs")
            os.makedirs(logs)
            with mock.patch.object(sections, "SECTION_TIMEOUT", 3.0), redirect_stdout(io.StringIO()):
                report = sections.Report()
                sections.run([sections.Section("hung", hung)], logs, lambda _: None, report)
            self.assertEqual([(outcome.name, outcome.passed) for outcome in report.outcomes.values()], [("hung", False)])
            self.assertEqual(report.killed, {"hung"})
            self.assertFalse(_beating(heartbeat), "the hung section's grandchild outlived the kill")

    def test_a_finished_sections_processes_live_until_the_run_ends(self) -> None:
        # An MSBuild node a finished section started may serve another section's build, so the section's group or job stays until the run ends, and goes then.
        with tempfile.TemporaryDirectory() as work:
            heartbeat = os.path.join(work, "beat")
            script = os.path.join(work, "beat.py")
            with open(script, "w", encoding="utf-8") as f:
                f.write(_HEARTBEAT)
            starts = _python(f"import subprocess, sys, time\nsubprocess.Popen([sys.executable, {script!r}, {heartbeat!r}])\ntime.sleep(0.5)\n")
            checks = _python(f"import os, sys, time\nbefore = os.stat({heartbeat!r}).st_mtime_ns\ntime.sleep(1.0)\nsys.exit(0 if os.stat({heartbeat!r}).st_mtime_ns != before else 1)\n")
            logs = os.path.join(work, "logs")
            os.makedirs(logs)
            with redirect_stdout(io.StringIO()):
                listed = [sections.Section("starts", starts), sections.Section("checks", checks, needs=("starts",))]
                report = sections.Report()
                sections.run(listed, logs, lambda _: None, report)
            self.assertEqual([(outcome.name, outcome.passed) for outcome in [report.outcomes[section.name] for section in listed]], [("starts", True), ("checks", True)])
            self.assertFalse(_beating(heartbeat), "a section's processes outlived the run")


class Waits(unittest.TestCase):
    def test_a_section_is_ready_once_its_need_passes_and_waits_on_a_held_tree(self) -> None:
        # first holds the tree for a moment, so second, which needs nothing, waits on the tree; after waits on first and then not at all.
        listed = [
            sections.Section("first", _python("import time; time.sleep(1.0)"), holds=("tree",)),
            sections.Section("second", _python("pass"), holds=("tree",)),
            sections.Section("after", _python("pass"), needs=("first",)),
        ]
        # Slots enough for all three, so nothing waits on one.
        with tempfile.TemporaryDirectory() as logs, redirect_stdout(io.StringIO()), mock.patch.object(sections, "HOLDS", _HOLDS), mock.patch.object(sections, "SLOTS", 4):
            report = sections.Report()
            sections.run(listed, logs, lambda _: None, report)
        first, second, after = [report.outcomes[section.name].schedule for section in listed]
        assert first is not None and second is not None and after is not None and first.started_at is not None and second.started_at is not None
        first_ended = first.started_at + report.outcomes["first"].seconds
        self.assertGreaterEqual(second.started_at, first_ended)
        self.assertGreater(second.wait.holds["tree"], 0.8)
        self.assertEqual(second.wait.slot, 0.0)
        self.assertGreaterEqual(after.ready_at, first_ended)
        self.assertEqual((after.wait.slot, after.wait.holds), (0.0, {}))

    def test_a_section_never_run_has_no_times(self) -> None:
        listed = [sections.Section("broken", _python("import sys; sys.exit(1)")), sections.Section("after", _python("pass"), needs=("broken",))]
        with tempfile.TemporaryDirectory() as logs, redirect_stdout(io.StringIO()):
            report = sections.Report()
            sections.run(listed, logs, lambda _: None, report)
        self.assertIsNone(report.outcomes["after"].schedule)

    def test_a_resource_is_open_just_while_sections_hold_it(self) -> None:
        events: list[str] = []

        @contextlib.contextmanager
        def device() -> Generator[None]:
            events.append("open")
            os.environ["BUCKMINSTER_TEST_RESOURCE"] = "here"
            try:
                yield
            finally:
                del os.environ["BUCKMINSTER_TEST_RESOURCE"]
                events.append("closed")

        needs_it = _python("import os; os.environ['BUCKMINSTER_TEST_RESOURCE']")
        lacks_it = _python("import os, sys; sys.exit('BUCKMINSTER_TEST_RESOURCE' in os.environ)")
        listed = [sections.Section("before", lacks_it), sections.Section("one", needs_it, ("before",), ("cargo",)), sections.Section("two", needs_it, ("one",), ("cargo",)), sections.Section("after", lacks_it, ("two",))]
        report = sections.Report()
        with tempfile.TemporaryDirectory() as logs, redirect_stdout(io.StringIO()):
            sections.run(listed, logs, lambda _: None, report, {"cargo": device})
        self.assertEqual([outcome.passed for outcome in report.outcomes.values()], [True] * 4)
        self.assertEqual(events, ["open", "closed"])

    def test_a_resource_that_cant_be_opened_fails_its_sections_alone(self) -> None:
        def device() -> contextlib.AbstractContextManager[None]:
            raise RuntimeError("no device to be had")

        listed = [_section("wants", holds=("cargo",)), _section("dependent", needs=("wants",)), _section("other")]
        report = sections.Report()
        with tempfile.TemporaryDirectory() as logs, redirect_stdout(io.StringIO()) as out:
            sections.run(listed, logs, lambda _: None, report, {"cargo": device})
        self.assertEqual({name: outcome.passed for name, outcome in report.outcomes.items()}, {"wants": False, "dependent": False, "other": True})
        self.assertIn("no device to be had", out.getvalue())

    def test_a_sections_env_reaches_its_child(self) -> None:
        listed = [sections.Section("reads", _python("import os, sys; sys.exit(0 if os.environ['BUCKMINSTER_SECTIONS_TEST'] == 'given' else 1)"), env={"BUCKMINSTER_SECTIONS_TEST": "given"})]
        with tempfile.TemporaryDirectory() as logs, redirect_stdout(io.StringIO()):
            report = sections.Report()
            sections.run(listed, logs, lambda _: None, report)
        self.assertTrue(report.outcomes["reads"].passed)


if __name__ == "__main__":
    unittest.main()
