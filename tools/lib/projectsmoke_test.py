"""Unit tests for the generic project smokes' verdicts."""

import os
import unittest

from lib import projectsmoke
from lib import util
from lib import websmoke

_PRESENT = f"[Info] buckminster_rll::surface ./src/rll/rust/surface.rs:1 render_surface_present: surface 0x1 {websmoke.FIRST_PRESENT}"
_CLEAN = f"{_PRESENT}\nBuckminster Test: finished after 12 ticks, shutting down clean\nBUCKMINSTER-EXIT ticks=12\n"


class JudgeDesktop(unittest.TestCase):
    def test_a_clean_run_passes(self) -> None:
        self.assertEqual(projectsmoke.judge_desktop(0, _CLEAN, ""), [])

    def test_any_tick_count_from_one_passes(self) -> None:
        self.assertEqual(projectsmoke.judge_desktop(0, _CLEAN.replace("ticks=12", "ticks=1"), ""), [])

    def test_each_failure_fails_alone(self) -> None:
        cases = {
            "a nonzero exit": (134, _CLEAN, ""),
            "no sentinel": (0, _PRESENT + "\n", ""),
            "a sentinel inside a line": (0, f"{_PRESENT}\nsaid BUCKMINSTER-EXIT ticks=12\n", ""),
            "no ticks": (0, _CLEAN.replace("ticks=12", "ticks=0"), ""),
            "no first present": (0, _CLEAN.replace(websmoke.FIRST_PRESENT, "configured"), ""),
            "anything on stderr": (0, _CLEAN, "[Warn] cs something\n"),
        }
        for name, (returncode, stdout, stderr) in cases.items():
            with self.subTest(name):
                self.assertEqual(len(projectsmoke.judge_desktop(returncode, stdout, stderr)), 1)

    def test_every_reason_is_reported_and_each_reads_differently(self) -> None:
        reasons = projectsmoke.judge_desktop(1, "", "boom\n")
        self.assertEqual(len(reasons), 4)
        self.assertEqual(len(set(reasons)), 4)


class JudgeWeb(unittest.TestCase):
    def test_a_clean_console_that_presented_passes(self) -> None:
        self.assertEqual(projectsmoke.judge_web([f"log: {_PRESENT}"]), [])

    def test_no_first_present_fails(self) -> None:
        self.assertEqual(len(projectsmoke.judge_web(["log: [Info] render init"])), 1)

    def test_each_error_level_line_fails(self) -> None:
        for line in ("error: [Error] cs broke", "warning: [Warn] cs odd", "exception: TypeError", "assert: failed"):
            with self.subTest(line):
                self.assertEqual(len(projectsmoke.judge_web([f"log: {_PRESENT}", line])), 1)


class FirstPresent(unittest.TestCase):
    def test_the_rll_logs_the_text_the_smokes_wait_for(self) -> None:
        # The two must agree and can't share code; a mismatch would fail every project row only after a full build.
        with open(os.path.join(util.repo_root(), "src", "rll", "rust", "surface.rs"), encoding="utf-8") as source:
            self.assertIn(f'const FIRST_PRESENT: &str = "{websmoke.FIRST_PRESENT}";', source.read())


if __name__ == "__main__":
    unittest.main()
