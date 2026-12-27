"""Unit tests for telling this machine's architecture."""

import platform
import sys
import unittest
from unittest import mock

from lib import arch
from lib.arch import Arch


class Current(unittest.TestCase):
    def test_windows_answers_for_an_emulated_python(self) -> None:
        # Whatever Python says of itself: AMD64 before 3.12, ARM64 since.
        for claimed in ("AMD64", "ARM64"):
            with self.subTest(claimed=claimed), mock.patch.object(sys, "platform", "win32"), mock.patch.object(platform, "machine", return_value=claimed), mock.patch.object(arch, "_windows_machine", return_value=0xAA64):
                self.assertEqual(Arch.current(), Arch.ARM64)

    def test_an_unknown_machine_is_refused(self) -> None:
        with mock.patch.object(sys, "platform", "linux"), mock.patch.object(platform, "machine", return_value="test-riscv"), self.assertRaisesRegex(RuntimeError, "test-riscv"):
            Arch.current()


if __name__ == "__main__":
    unittest.main()
