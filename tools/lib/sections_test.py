"""Unit tests for test-all's section scheduler: what starts when, what never runs, and when a log may print."""

import io
import os
import sys
import tempfile
import unittest
from contextlib import redirect_stdout

from lib import sections


def _section(name: str, needs: tuple[str, ...] = (), holds: tuple[str, ...] = ()) -> sections.Section:
    return sections.Section(name, lambda: True, needs, holds)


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


@unittest.skipIf(sys.platform == "win32", "sections run in forked children, which Windows doesn't have")
class Run(unittest.TestCase):
    def test_every_section_runs_in_a_child_and_reports_its_verdict(self) -> None:
        # The real fork path, on sections that only print: verdicts, unrun dependents, and the logs printed whole in declared order.
        def say(text: str, passed: bool) -> bool:
            print(text)
            return passed

        listed = [
            sections.Section("first", lambda: say("first's output", True)),
            sections.Section("broken", lambda: say("broken's output", False)),
            sections.Section("after-broken", lambda: say("never printed", True), needs=("broken",)),
            sections.Section("raises", lambda: 1 / 0 == 0),
        ]
        with tempfile.TemporaryDirectory() as logs:
            captured = io.StringIO()
            # The children write to their own logs; only the parent's prints come here, and the parent copies the logs in.
            with redirect_stdout(captured):
                report = sections.run(listed, logs, lambda name: print(f"== {name}"))
            self.assertEqual(sorted(os.listdir(logs)), ["broken.log", "first.log", "raises.log"])
        self.assertEqual([(outcome.name, outcome.passed) for outcome in report.outcomes], [("first", True), ("broken", False), ("after-broken", False), ("raises", False)])
        text = captured.getvalue()
        banners = [line for line in text.splitlines() if line.startswith("== ")]
        self.assertEqual(banners, ["== first", "== broken", "== after-broken", "== raises"])
        self.assertIn("first's output", text)
        self.assertNotIn("never printed", text)
        self.assertIn("ZeroDivisionError", text)


if __name__ == "__main__":
    unittest.main()
