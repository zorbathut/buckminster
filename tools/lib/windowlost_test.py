"""Unit tests for the window-lost smoke's verdict."""

import unittest

from lib import windowlost

_CLEAN = f"[Info] cs ./ModuleDemoWindowed.cs:42 {windowlost.CLOSE_LINE}\n[Info] cs ./ModuleDemoWindowed.cs:140 ModuleDemoWindowed: shutting down\nBUCKMINSTER-EXIT ticks=57\n"


class JudgeTests(unittest.TestCase):
    def test_a_clean_close_path_exit_passes(self) -> None:
        self.assertEqual(windowlost.judge(0, _CLEAN, ""), [])

    def test_each_missing_proof_fails_on_its_own(self) -> None:
        cases = {
            "abort": (-6, _CLEAN, ""),
            "no close line": (0, _CLEAN.replace(windowlost.CLOSE_LINE, "ModuleDemoWindowed: something else"), ""),
            "no sentinel": (0, _CLEAN.replace("BUCKMINSTER-EXIT ticks=57\n", ""), ""),
            "stderr": (0, _CLEAN, "[Warn] something\n"),
        }
        for name, (returncode, stdout, stderr) in cases.items():
            with self.subTest(name):
                self.assertEqual(len(windowlost.judge(returncode, stdout, stderr)), 1)


if __name__ == "__main__":
    unittest.main()
