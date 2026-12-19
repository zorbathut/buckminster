"""Unit tests for the desktop smoke's verdict."""

import unittest

from lib import desktopsmoke

_CLEAN = f"[Info] cs demo ran\n{desktopsmoke.SENTINEL}\n"


class Judge(unittest.TestCase):
    def test_a_clean_run_passes(self) -> None:
        self.assertEqual(desktopsmoke.judge(0, _CLEAN, ""), [])

    def test_a_nonzero_exit_fails(self) -> None:
        self.assertEqual(len(desktopsmoke.judge(1, _CLEAN, "")), 1)

    def test_a_missing_or_inexact_sentinel_fails(self) -> None:
        self.assertEqual(len(desktopsmoke.judge(0, "[Info] cs demo ran\n", "")), 1)
        self.assertEqual(len(desktopsmoke.judge(0, f"prefix {desktopsmoke.SENTINEL}\n", "")), 1)

    def test_the_tick_count_is_pinned_exactly(self) -> None:
        for ticks in (99, 101):
            self.assertEqual(len(desktopsmoke.judge(0, _CLEAN.replace("ticks=100", f"ticks={ticks}"), "")), 1)

    def test_any_stderr_fails_even_with_exit_zero_and_the_sentinel(self) -> None:
        self.assertEqual(len(desktopsmoke.judge(0, _CLEAN, "[buckminster:2] cs late warning\n")), 1)

    def test_metals_validation_notice_alone_passes_and_nothing_beside_it_does(self) -> None:
        notice = "2026-12-19 13:57:04.547 Buckminster.Demo[84483:203437] Metal API Validation Enabled\n"
        self.assertEqual(desktopsmoke.judge(0, _CLEAN, notice), [])
        self.assertEqual(len(desktopsmoke.judge(0, _CLEAN, notice + "[buckminster:2] cs late warning\n")), 1)
        self.assertEqual(len(desktopsmoke.judge(0, _CLEAN, "Metal API Validation Enabled, and more\n")), 1)

    def test_every_reason_is_reported_and_each_reads_differently(self) -> None:
        reasons = desktopsmoke.judge(3, "", "boom\n")
        self.assertEqual(len(reasons), 3)
        self.assertEqual(len(set(reasons)), 3)


if __name__ == "__main__":
    unittest.main()
