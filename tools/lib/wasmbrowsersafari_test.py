"""Unit tests for Safari's driver: what it makes of WebDriver's replies and of its evaluations' results."""

import unittest

from lib import wasmbrowsersafari


class Errors(unittest.TestCase):
    def test_a_webdriver_error_body_reads_as_its_error_and_message(self) -> None:
        body = b'{"value": {"error": "session not created", "message": "Could not create a session", "stacktrace": ""}}'
        message = wasmbrowsersafari.error_message("POST", "/session", 500, body)
        self.assertIn("session not created", message)
        self.assertIn("Could not create a session", message)
        self.assertIn("500", message)

    def test_a_body_that_isnt_one_is_shown_raw(self) -> None:
        self.assertIn("<html>oops", wasmbrowsersafari.error_message("GET", "/status", 502, b"<html>oops"))

    def test_only_the_remote_automation_refusal_means_not_enabled(self) -> None:
        refused = wasmbrowsersafari.WebDriverError(wasmbrowsersafari.error_message("POST", "/session", 500, b'{"value": {"error": "session not created", "message": "You must enable the \'Allow remote automation\' option in Safari\'s Develop menu to control Safari via WebDriver."}}'))
        self.assertTrue(wasmbrowsersafari.refused_as_not_enabled(refused))
        timed_out = wasmbrowsersafari.WebDriverError(wasmbrowsersafari.error_message("POST", "/session", 500, b'{"value": {"error": "session not created", "message": "The session timed out while connecting to a Safari instance."}}'))
        self.assertFalse(wasmbrowsersafari.refused_as_not_enabled(timed_out))


class Evaluate(unittest.TestCase):
    def test_a_value_comes_back(self) -> None:
        self.assertEqual(wasmbrowsersafari.evaluate_result("1 + 1", {"value": 2}), 2)
        self.assertIsNone(wasmbrowsersafari.evaluate_result("undefined", {"value": None}))

    def test_what_the_page_threw_raises(self) -> None:
        with self.assertRaisesRegex(RuntimeError, "ReferenceError"):
            wasmbrowsersafari.evaluate_result("nope", {"thrown": "ReferenceError: Can't find variable: nope"})

    def test_a_reply_with_neither_raises(self) -> None:
        with self.assertRaises(RuntimeError):
            wasmbrowsersafari.evaluate_result("x", None)


class Console(unittest.TestCase):
    def test_a_read_comes_back_as_lines(self) -> None:
        self.assertEqual(wasmbrowsersafari.console_lines(["log: a", "warning: b"]), ["log: a", "warning: b"])

    def test_a_page_without_the_hook_raises_rather_than_reading_clean(self) -> None:
        with self.assertRaises(RuntimeError):
            wasmbrowsersafari.console_lines(None)

if __name__ == "__main__":
    unittest.main()
