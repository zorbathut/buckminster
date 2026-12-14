"""Unit tests for the Safari failure diagnostics: they gather into a directory of their own and carry on past every command that fails."""

import os
import shutil
import tempfile
import time
import unittest
from unittest import mock

from lib import safaridiag


class Collect(unittest.TestCase):
    def setUp(self) -> None:
        self.root = tempfile.mkdtemp()
        self.addCleanup(shutil.rmtree, self.root, True)
        patcher = mock.patch.object(safaridiag, "dump_root", return_value=os.path.join(self.root, "dumps"))
        patcher.start()
        self.addCleanup(patcher.stop)
        self.reports = os.path.join(self.root, "reports")
        os.makedirs(self.reports)

    def test_every_command_failing_still_leaves_a_directory_with_what_each_said(self) -> None:
        calls: list[list[str]] = []

        def failing(command: list[str], timeout: float) -> str:
            calls.append(command)
            return f"({command[0]} couldn't run: refused)"

        directory = safaridiag.gather("a test", time.time(), failing, (self.reports,), True)
        self.assertTrue(directory.startswith(self.root))
        for name in ("ps.txt", "log.txt", "vm_stat.txt"):
            with open(os.path.join(directory, name)) as handle:
                self.assertIn("couldn't run", handle.read())
        self.assertIn("screencapture", [command[0] for command in calls])

    def test_each_webkit_process_is_spindumped_and_the_screen_only_under_ci(self) -> None:
        calls: list[list[str]] = []

        def runner(command: list[str], timeout: float) -> str:
            calls.append(command)
            if command[0] == "ps":
                return "  PID  PPID STAT RSS %CPU ELAPSED COMMAND\n 11 1 Ss 1 0 01:00 /x/com.apple.WebKit.WebContent\n 12 1 Ss 1 0 01:00 /x/com.apple.WebKit.GPU\n 13 1 Ss 1 0 01:00 /usr/bin/unrelated\n"
            return ""

        safaridiag.gather("a test", time.time(), runner, (self.reports,), False)
        spindumped = [command[3] for command in calls if command[:3] == ["sudo", "-n", "spindump"]]
        self.assertEqual(spindumped, ["11", "12"])
        self.assertNotIn("screencapture", [command[0] for command in calls])

    def test_only_reports_since_the_session_began_are_copied(self) -> None:
        began = time.time()
        for name, age in (("old.ips", 3600), ("new.ips", 0)):
            path = os.path.join(self.reports, name)
            with open(path, "w") as handle:
                handle.write(name)
            os.utime(path, (began - age, began - age))
        directory = safaridiag.gather("a test", began, lambda command, timeout: "", (self.reports,), False)
        self.assertTrue(os.path.exists(os.path.join(directory, "new.ips")))
        self.assertFalse(os.path.exists(os.path.join(directory, "old.ips")))

    def test_collect_never_raises(self) -> None:
        with mock.patch.object(safaridiag, "gather", side_effect=OSError("disk full")):
            safaridiag.collect("a test", time.time())


if __name__ == "__main__":
    unittest.main()
