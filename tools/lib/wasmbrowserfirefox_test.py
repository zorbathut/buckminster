"""Unit tests for the Firefox driver's protocol mapping: console lines, the server file, values and the profile's prefs."""

import os
import subprocess
import tempfile
import unittest
from unittest import mock

from lib import wasmbrowserfirefox


class ConsoleLines(unittest.TestCase):
    # Shaped like BiDi's log.entryAdded params.
    def test_console_methods_map_to_chromes_words(self) -> None:
        for method, level, word in (("log", "info", "log"), ("info", "info", "info"), ("debug", "debug", "debug"), ("warn", "warn", "warning"), ("error", "error", "error"), ("trace", "debug", "trace")):
            self.assertEqual(wasmbrowserfirefox.console_line({"type": "console", "method": method, "level": level, "text": "hello there"}), f"{word}: hello there", method)

    def test_an_entry_without_a_method_falls_back_to_its_level(self) -> None:
        self.assertEqual(wasmbrowserfirefox.console_line({"type": "console", "level": "warn", "text": "x"}), "warning: x")

    def test_an_assert_keeps_its_method_whatever_its_level(self) -> None:
        self.assertEqual(wasmbrowserfirefox.console_line({"type": "console", "method": "assert", "level": "error", "text": "Assertion failed"}), "assert: Assertion failed")

    def test_a_warning_reads_as_chromes(self) -> None:
        self.assertTrue(wasmbrowserfirefox.console_line({"type": "console", "method": "warn", "level": "warn", "text": "x"}).startswith("warning:"))

    def test_a_script_warning_is_a_warning_not_an_exception(self) -> None:
        self.assertEqual(wasmbrowserfirefox.console_line({"type": "javascript", "level": "warn", "text": "unreachable code after return statement"}), "warning: unreachable code after return statement")

    def test_an_uncaught_exception_names_itself_and_its_frames(self) -> None:
        entry: dict[str, object] = {"type": "javascript", "level": "error", "text": "TypeError: a is null", "stackTrace": {"callFrames": [{"functionName": "probe", "url": "http://host/main.js", "lineNumber": 12, "columnNumber": 4}, {"functionName": "", "url": "http://host/x.wasm", "lineNumber": 0, "columnNumber": 9}]}}
        line = wasmbrowserfirefox.console_line(entry)
        self.assertTrue(line.startswith("exception: TypeError: a is null"))
        self.assertIn("at probe (http://host/main.js:12:4)", line)
        self.assertIn("at (anonymous) (http://host/x.wasm:0:9)", line)


class ServerFile(unittest.TestCase):
    def test_the_port_is_read_once_written_whole(self) -> None:
        with tempfile.TemporaryDirectory() as profile:
            self.assertIsNone(wasmbrowserfirefox.read_server_port(profile))
            path = os.path.join(profile, "WebDriverBiDiServer.json")
            with open(path, "w") as handle:
                handle.write('{\n  "ws_host": "127.0.0.1",\n  "ws_po')
            self.assertIsNone(wasmbrowserfirefox.read_server_port(profile))
            with open(path, "w") as handle:
                handle.write('{\n  "ws_host": "127.0.0.1",\n  "ws_port": 52723\n}')
            self.assertEqual(wasmbrowserfirefox.read_server_port(profile), 52723)

    def test_a_file_naming_no_port_raises(self) -> None:
        with tempfile.TemporaryDirectory() as profile:
            with open(os.path.join(profile, "WebDriverBiDiServer.json"), "w") as handle:
                handle.write('{"ws_host": "127.0.0.1"}')
            with self.assertRaises(RuntimeError):
                wasmbrowserfirefox.read_server_port(profile)


class Values(unittest.TestCase):
    def test_remote_values_come_back_json_shaped(self) -> None:
        value: dict[str, object] = {"type": "array", "value": [{"type": "number", "value": 3}, {"type": "string", "value": "a"}, {"type": "boolean", "value": True}, {"type": "null"}, {"type": "object", "value": [["k", {"type": "number", "value": 1.5}]]}]}
        self.assertEqual(wasmbrowserfirefox.deserialize(value), [3, "a", True, None, {"k": 1.5}])

    def test_a_non_finite_number_is_none(self) -> None:
        self.assertIsNone(wasmbrowserfirefox.deserialize({"type": "number", "value": "NaN"}))


class Prefs(unittest.TestCase):
    def test_the_device_scale_defaults_to_one_and_follows_the_request(self) -> None:
        self.assertIn('user_pref("layout.css.devPixelsPerPx", "1.0");', wasmbrowserfirefox.user_js(None, None))
        self.assertIn('user_pref("layout.css.devPixelsPerPx", "2.0");', wasmbrowserfirefox.user_js(2, None))

    def test_webgpu_is_on_and_updates_off(self) -> None:
        prefs = wasmbrowserfirefox.user_js(None, None)
        self.assertIn('user_pref("dom.webgpu.enabled", true);', prefs)
        self.assertIn('user_pref("app.update.disabledForTesting", true);', prefs)

    def test_overrides_replace_the_drivers_prefs(self) -> None:
        prefs = wasmbrowserfirefox.user_js(None, {"dom.webgpu.enabled": False})
        self.assertIn('user_pref("dom.webgpu.enabled", false);', prefs)
        self.assertNotIn('user_pref("dom.webgpu.enabled", true);', prefs)



class Kill(unittest.TestCase):
    def test_a_hung_taskkill_is_reported_and_the_launcher_still_killed(self) -> None:
        session = wasmbrowserfirefox._Session.__new__(wasmbrowserfirefox._Session)  # pyright: ignore[reportPrivateUsage]
        process = mock.Mock(pid=1234)
        session._process = process  # pyright: ignore[reportPrivateUsage]
        hung = subprocess.TimeoutExpired(["taskkill"], 60)
        with mock.patch.object(wasmbrowserfirefox.sys, "platform", "win32"), mock.patch.object(wasmbrowserfirefox.subprocess, "run", side_effect=hung), mock.patch("builtins.print") as printed:
            session._kill()  # pyright: ignore[reportPrivateUsage]
        process.kill.assert_called_once_with()
        process.wait.assert_called_once_with()
        self.assertIn("taskkill", printed.call_args.args[0])

if __name__ == "__main__":
    unittest.main()
