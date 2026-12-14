"""Unit tests for the macOS session's readings of osascript's output."""

import unittest

from lib import macsession


class ErrorCode(unittest.TestCase):
    def test_the_number_ending_the_message_is_read(self) -> None:
        self.assertEqual(macsession.error_code("40:44: execution error: System Events got an error: Can’t get process 1 whose unix id = 70733. Invalid index. (-1719)\n"), -1719)

    def test_a_message_without_a_number_has_none(self) -> None:
        for stderr in ("", "osascript: something broke", "ends in (words)"):
            with self.subTest(stderr):
                self.assertIsNone(macsession.error_code(stderr))


if __name__ == "__main__":
    unittest.main()
