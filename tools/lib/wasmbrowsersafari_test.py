"""Unit tests for Safari's driver: what it makes of WebDriver's replies and of its evaluations' results, and how a shared session's pages come and go."""
# pyright: reportPrivateUsage=false

import contextlib
import io
import os
import tempfile
import unittest
from typing import cast

from lib import wasmbrowser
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


class _FakeSession:
    """Stands in for wasmbrowsersafari._Session: records each WebDriver command, answers what the shared session asks, and refuses the paths in `refuse`."""

    def __init__(self, name: str, url: str, refuse: set[str]) -> None:
        self.name = name
        self.began = 0.0
        self.closed = False
        self.calls: list[tuple[str, str]] = [("POST", "/url " + url)]
        self._refuse = refuse

    def command(self, method: str, path: str, body: object = None, timeout: float = 30.0) -> object:
        if path in self._refuse:
            raise wasmbrowsersafari.WebDriverError(f"{method} {path} refused")
        self.calls.append((method, path if path != "/url" else "/url " + str(cast(dict[str, object], body)["url"])))
        if path == "/execute/sync":
            return True
        if path == "/execute/async":
            return {"value": "adapter"}
        if path == "/window/new":
            return {"handle": "fresh"}
        return None

    def log_tail(self) -> str:
        return ""

    def close(self) -> None:
        self.closed = True


class SharedSession(unittest.TestCase):
    def setUp(self) -> None:
        self.started: list[_FakeSession] = []
        self.refuse: set[str] = set()
        self.shared = wasmbrowsersafari._SharedSession(self._start)
        self.pages = tempfile.TemporaryDirectory()
        self.addCleanup(self.pages.cleanup)
        with open(os.path.join(self.pages.name, "index.html"), "w", encoding="utf-8") as handle:
            handle.write("<html></html>")

    def _start(self, safaridriver: str, log_path: str, startup: wasmbrowser.Startup, url: str) -> wasmbrowsersafari._Session:
        session = _FakeSession(f"session {len(self.started) + 1}", url, self.refuse)
        self.started.append(session)
        open(log_path, "w").close()
        return cast(wasmbrowsersafari._Session, session)

    def _load(self) -> None:
        with contextlib.redirect_stdout(io.StringIO()), self.shared.open_page("safaridriver", self.pages.name, "index.html", wasmbrowser.DESKTOP, None, False):
            pass

    def _urls(self, session: _FakeSession) -> list[str]:
        return [path.split(" ", 1)[1] for _, path in session.calls if path.startswith("/url ")]

    def test_later_pages_reuse_the_session_each_in_a_fresh_window_on_an_origin_of_its_own(self) -> None:
        self._load()
        self._load()
        self.assertEqual(len(self.started), 1)
        session = self.started[0]
        between = session.calls[session.calls.index(("DELETE", "/cookie")):]
        self.assertEqual([call for call in between if call[1] in ("/cookie", "/window/new", "/window")], [("DELETE", "/cookie"), ("POST", "/window/new"), ("DELETE", "/window"), ("POST", "/window")])
        urls = self._urls(session)
        self.assertEqual(len(urls), 2)
        self.assertNotEqual(urls[0].rsplit("/", 1)[0], urls[1].rsplit("/", 1)[0])
        self.shared.end()
        self.assertTrue(session.closed)

    def test_a_page_that_raises_ends_the_session_and_the_next_page_starts_another(self) -> None:
        with self.assertRaises(RuntimeError), contextlib.redirect_stdout(io.StringIO()), self.shared.open_page("safaridriver", self.pages.name, "index.html", wasmbrowser.DESKTOP, None, False):
            raise RuntimeError("the page failed")
        self.assertTrue(self.started[0].closed)
        self._load()
        self.assertEqual(len(self.started), 2)
        self.assertNotIn(("DELETE", "/cookie"), self.started[1].calls)

    def test_a_session_that_cant_change_windows_is_ended_and_the_page_loads_in_another(self) -> None:
        self._load()
        self.refuse.add("/window/new")
        self._load()
        self.assertTrue(self.started[0].closed)
        self.assertEqual(len(self.started), 2)
        self.assertFalse(self.started[1].closed)

    def test_an_interrupted_page_ends_the_session(self) -> None:
        with self.assertRaises(KeyboardInterrupt), contextlib.redirect_stdout(io.StringIO()), self.shared.open_page("safaridriver", self.pages.name, "index.html", wasmbrowser.DESKTOP, None, False):
            raise KeyboardInterrupt
        self.assertTrue(self.started[0].closed)

    def test_ending_with_no_session_does_nothing(self) -> None:
        self.shared.end()
        self.assertEqual(self.started, [])


if __name__ == "__main__":
    unittest.main()
