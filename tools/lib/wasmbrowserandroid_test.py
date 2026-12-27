"""Unit tests for Chromium's driver on Android, against a stand-in device: a Chromium that never comes up fails with the device's side of it."""

import contextlib
import io
import tempfile
import unittest
from collections.abc import Generator
from typing import cast
from unittest import mock

from lib import androidemulator
from lib import wasmbrowser
from lib import wasmbrowserandroid


class _Device:
    """A device whose Chromium dies as it starts, so nothing answers at the port forwarded to it."""

    def install(self, apk: str) -> None:
        pass

    def shell(self, command: str, timeout: float = 0.0) -> str:
        return ""

    def reverse(self, port: int) -> None:
        pass

    def forward(self, remote: str) -> int:
        # Port 1 on localhost: refused.
        return 1

    def log_position(self) -> str:
        return "0"

    def logcat(self, since: str) -> str:
        return "I ActivityManager: Process org.chromium.chrome has died\nI other: unrelated\n"

    def condition(self) -> str:
        return "the device still answers"


class Startup(unittest.TestCase):
    def test_a_chromium_that_never_answers_fails_with_the_devices_log(self) -> None:
        @contextlib.contextmanager
        def turn() -> Generator[androidemulator.Device]:
            yield cast(androidemulator.Device, _Device())

        with tempfile.TemporaryDirectory() as served, mock.patch.object(androidemulator, "turn", turn), mock.patch.object(wasmbrowser, "STARTUP_TIMEOUT", 1.0), mock.patch("sys.stdout", new_callable=io.StringIO) as out:
            with self.assertRaisesRegex(TimeoutError, "DevTools"), wasmbrowserandroid.open_page("app.apk", served, "index.html", wasmbrowser.DESKTOP, None, False):
                self.fail("opened")
        self.assertIn("has died", out.getvalue())
        self.assertNotIn("unrelated", out.getvalue())


if __name__ == "__main__":
    unittest.main()
