"""Unit tests for the Android device's life, with scripts standing in for the emulator and adb: a run's device goes with the run however it ends, a dead run's leftovers go with the next, a live run's stay, and a device that dies or hangs fails what uses it, naming the cause."""

# pyright: reportPrivateUsage=false

import contextlib
import io
import os
import signal
import socket
import subprocess
import sys
import tempfile
import time
import unittest
from collections.abc import Callable
from unittest import mock

from lib import androidemulator
from lib import androidsupervisor
from lib import provision
from lib import util

# Records its pid beside itself, then runs until killed, unless the test left it a `dies` file with the code to exit with.
_EMULATOR = """#!/bin/sh
here="$(dirname "$0")"
echo $$ > "$here/pid"
echo "emulator says hello"
if [ -e "$here/grows" ]; then exec "$(cat "$here/grows")" -c "import time; held = b'x' * (120 << 20); time.sleep(1000)"; fi
if [ -e "$here/dies" ]; then echo "emulator says goodbye"; exit "$(cat "$here/dies")"; fi
exec sleep 1000
"""

# Answers the requests the module makes, noting each; a `slow` shell command never ends.
_ADB = """#!/bin/sh
here="$(dirname "$0")"
echo "$*" >> "$here/requests"
if [ "$*" = start-server ] && [ -e "$here/port-taken" ]; then rm "$here/port-taken"; exit 255; fi
case "$*" in
    *"shell getprop sys.boot_completed") if [ -e "$here/unbooted" ] || ! [ -s "$here/../emulator/pid" ]; then exit 1; fi; echo 1;;
    *"shell pm list packages -3") echo package:left.over;;
    *"shell slow") exec sleep 1000;;
    *"shell refused") echo "no such thing" >&2; exit 3;;
    *"shell id -u") echo 2000;;
    *"shell dumpsys window windows") echo "  Window #5 Window{453f792 u0 Application Not Responding: com.slow.launcher}:";;
    *"exec-out screencap"*) printf 'half a picture';;
    *"forward tcp:0 "*) echo 41234;;
esac
"""

# A run in a process of its own, so a test can kill it: starts a device, waits for it to boot, says so and stays.
_RUN = """
import sys, time
sys.path.insert(0, sys.argv[1])
from unittest import mock
from lib import androidemulator, provision
with mock.patch.object(provision, "user_cache_root", return_value=sys.argv[2]):
    with androidemulator.for_run(sys.argv[3]), androidemulator.turn():
        print("up", flush=True)
        time.sleep(1000)
"""


def _until(done: Callable[[], bool]) -> bool:
    deadline = time.monotonic() + 30
    while not done() and time.monotonic() < deadline:
        time.sleep(0.05)
    return done()


def _runs(pid: int) -> bool:
    try:
        os.kill(pid, 0)
    except ProcessLookupError:
        return False
    return True


def _kill_group(pid: int) -> None:
    assert sys.platform != "win32", "the tests here are Linux's"
    os.killpg(pid, signal.SIGKILL)


@unittest.skipUnless(sys.platform.startswith("linux"), "the emulator runs on Linux only")
class Device(unittest.TestCase):
    def setUp(self) -> None:
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.cache = os.path.join(temp.name, "cache")
        self.sdk = os.path.join(temp.name, "sdk")
        self.emulator = self._script("emulator", "emulator", _EMULATOR)
        self.adb = self._script("platform-tools", "adb", _ADB)
        for patcher in (mock.patch.object(provision, "user_cache_root", return_value=self.cache), mock.patch("sys.stdout", new_callable=io.StringIO)):
            patcher.start()
            self.addCleanup(patcher.stop)

    def _script(self, package: str, name: str, text: str) -> str:
        directory = os.path.join(self.sdk, package)
        os.makedirs(directory)
        path = os.path.join(directory, name)
        with open(path, "w", encoding="utf-8") as handle:
            handle.write(text)
        os.chmod(path, 0o755)
        return directory

    def _leave(self, directory: str, name: str, text: str) -> None:
        with open(os.path.join(directory, name), "w", encoding="utf-8") as handle:
            handle.write(text)

    def _requests(self) -> list[str]:
        with open(os.path.join(self.adb, "requests"), encoding="utf-8") as handle:
            return handle.read().splitlines()

    def _emulator_pid(self) -> int:
        with open(os.path.join(self.emulator, "pid"), encoding="utf-8") as handle:
            return int(handle.read())

    def _slots(self) -> dict[str, list[str]]:
        root = androidemulator.slots_root()
        return {name: sorted(os.listdir(os.path.join(root, name))) for name in sorted(os.listdir(root))}

    def test_a_run_has_a_device_and_leaves_nothing_of_it(self) -> None:
        with androidemulator.for_run(self.sdk):
            with androidemulator.turn() as device:
                pid = self._emulator_pid()
                self.assertTrue(_runs(pid))
                self.assertEqual(device.forward("localabstract:x"), 41234)
        self.assertFalse(_runs(pid))
        self.assertEqual(list(self._slots().values()), [["lock"]])
        self.assertEqual(self._requests()[-1], "kill-server")

    def test_a_failure_inside_the_run_is_the_one_raised_and_the_device_goes(self) -> None:
        with self.assertRaises(ZeroDivisionError), androidemulator.for_run(self.sdk):
            raise ZeroDivisionError
        self.assertEqual(list(self._slots().values()), [["lock"]])

    def test_two_runs_at_once_have_a_device_each(self) -> None:
        with androidemulator.for_run(self.sdk):
            with contextlib.ExitStack() as second:
                second.enter_context(androidemulator.for_run(self.sdk))
                self.assertEqual([len(held) > 1 for held in self._slots().values()], [True, True])

    def test_a_turn_starts_without_what_an_earlier_one_left(self) -> None:
        with androidemulator.for_run(self.sdk), androidemulator.turn():
            requests = self._requests()
        for expected in ("uninstall left.over", "forward --remove-all", "reverse --remove-all", "settings put global hide_error_dialogs 1", "am force-stop com.slow.launcher"):
            self.assertTrue(any(request.endswith(expected) for request in requests), expected)

    def test_a_killed_runs_device_goes_with_it(self) -> None:
        run = subprocess.Popen([sys.executable, "-c", _RUN, os.path.join(util.repo_root(), "tools"), self.cache, self.sdk], stdout=subprocess.PIPE, text=True, start_new_session=True)
        self.addCleanup(run.wait)
        self.addCleanup(run.kill)
        assert run.stdout is not None
        self.addCleanup(run.stdout.close)
        self.assertTrue(any(line == "up\n" for line in run.stdout))
        pid = self._emulator_pid()
        self.assertTrue(_runs(pid))
        # The whole group, as a run's own caller may.
        _kill_group(run.pid)
        self.assertTrue(_until(lambda: list(self._slots().values()) == [["lock"]]), self._slots())
        self.assertFalse(_runs(pid))

    def test_a_port_an_earlier_device_just_left_is_not_free(self) -> None:
        # adb can't listen there until the closed connections are forgotten, a minute on.
        with socket.socket() as server:
            server.bind(("127.0.0.1", 0))
            server.listen()
            port = server.getsockname()[1]
            with socket.create_connection(("127.0.0.1", port)):
                accepted, _ = server.accept()
                # The server's end closes first, so it is the one that waits.
                accepted.close()
        self.assertFalse(androidemulator._bindable(port))

    def test_a_dead_runs_leftovers_go_and_a_live_ones_stay(self) -> None:
        with androidemulator.for_run(self.sdk):
            (live,) = self._slots()
            root = androidemulator.slots_root()
            dead = os.path.join(root, "5600")
            os.makedirs(os.path.join(dead, "avd"))
            before = self._slots()[live]
            androidemulator.delete_leftovers(root)
            self.assertEqual(self._slots(), {live: before, "5600": ["lock"]})

    def test_an_emulator_that_dies_fails_the_wait_with_its_code_and_last_words(self) -> None:
        self._leave(self.emulator, "dies", "7")
        self._leave(self.adb, "unbooted", "")
        with androidemulator.for_run(self.sdk), self.assertRaisesRegex(androidemulator.DeviceError, "(?s)exit code 7.*emulator says goodbye"):
            with androidemulator.turn():
                pass

    def test_a_device_that_never_boots_fails_the_wait(self) -> None:
        self._leave(self.adb, "unbooted", "")
        with mock.patch.object(androidemulator, "_BOOT_TIMEOUT", 0.0), androidemulator.for_run(self.sdk), self.assertRaisesRegex(androidemulator.DeviceError, "didn't boot"):
            with androidemulator.turn():
                pass

    def test_a_request_that_fails_or_hangs_says_what_it_was_and_how_the_device_is(self) -> None:
        with androidemulator.for_run(self.sdk), androidemulator.turn() as device:
            with self.assertRaisesRegex(androidemulator.DeviceError, "shell refused.*exit code 3.*no such thing.*still answers"):
                device.shell("refused")
            with self.assertRaisesRegex(androidemulator.DeviceError, "shell slow.*didn't finish.*still answers"):
                device.shell("slow", timeout=0.5)

    def test_a_request_to_a_dead_emulator_fails_at_once_with_its_code(self) -> None:
        with androidemulator.for_run(self.sdk), androidemulator.turn() as device:
            _kill_group(self._emulator_pid())
            self.assertTrue(_until(lambda: "died" in device.condition()))
            requests = self._requests()
            with self.assertRaisesRegex(androidemulator.DeviceError, "(?s)died of signal 9.*emulator says hello"):
                device.logcat("0")
            self.assertEqual(self._requests(), requests)

    def test_a_port_taken_for_a_moment_costs_only_the_moment(self) -> None:
        self._leave(self.adb, "port-taken", "")
        with androidemulator.for_run(self.sdk), androidemulator.turn():
            self.assertEqual(self._requests().count("start-server"), 2)

    def test_an_emulator_that_cant_start_says_so_at_once(self) -> None:
        os.remove(os.path.join(self.emulator, "emulator"))
        self._leave(self.adb, "unbooted", "")
        with androidemulator.for_run(self.sdk), self.assertRaisesRegex(androidemulator.DeviceError, "couldn't be started"):
            with androidemulator.turn():
                pass
        self.assertEqual(list(self._slots().values()), [["lock"]])

    def test_an_emulator_over_its_memory_limit_is_killed_and_says_why(self) -> None:
        self._leave(self.emulator, "grows", sys.executable)
        # Around the whole turn: on a slow machine the kill comes while it still resets the device.
        with mock.patch.object(androidemulator, "_EMULATOR_LIMIT_MIB", 60), androidemulator.for_run(self.sdk), self.assertRaisesRegex(androidemulator.DeviceError, "killed for taking .* over its limit of 60"), androidemulator.turn() as device:
            self.assertTrue(_until(lambda: "over its limit of 60" in device.condition()), device.condition())
            device.shell("anything")

    def test_a_supervisors_death_takes_the_emulator_and_leaves_the_run_its_slot(self) -> None:
        with androidemulator.for_run(self.sdk):
            with androidemulator.turn():
                pid = self._emulator_pid()
            with open(f"/proc/{pid}/stat", encoding="utf-8") as handle:
                parent = int(handle.read().rpartition(")")[2].split()[1])
            os.kill(parent, signal.SIGTERM)
            self.assertTrue(_until(lambda: not _runs(pid)))
            held = self._slots()
            androidemulator.delete_leftovers(androidemulator.slots_root())
            self.assertEqual(self._slots(), held)
        androidemulator.delete_leftovers(androidemulator.slots_root())
        self.assertEqual(list(self._slots().values()), [["lock"]])

    def test_half_a_picture_is_a_failure(self) -> None:
        with androidemulator.for_run(self.sdk), androidemulator.turn() as device, self.assertRaisesRegex(androidemulator.DeviceError, "14 bytes"):
            device.screenshot_png()

    def test_the_users_own_android_settings_and_directories_stay_out(self) -> None:
        users = {"ADB_SERVER_SOCKET": "tcp:1", "ANDROID_SERIAL": "phone", "XDG_RUNTIME_DIR": "/run/user/0", "XDG_CONFIG_HOME": "/users", "HOME": "/users", "TMPDIR": "/users"}
        with mock.patch.dict(os.environ, users), androidemulator.for_run(self.sdk):
            with androidemulator.turn():
                with open(f"/proc/{self._emulator_pid()}/environ", encoding="utf-8") as handle:
                    seen = dict(entry.split("=", 1) for entry in handle.read().split("\0") if entry)
                (slot,) = self._slots()
        for name, value in users.items():
            self.assertNotEqual(seen.get(name), value, name)
        for name in ("XDG_RUNTIME_DIR", "HOME", "TMPDIR", "ANDROID_AVD_HOME"):
            self.assertTrue(seen[name].startswith(os.path.join(androidemulator.slots_root(), slot)), name)

    @unittest.skipIf(sys.platform != "win32" and os.geteuid() == 0, "root opens anything")
    def test_a_slot_of_another_account_is_passed_over(self) -> None:
        slot = os.path.join(androidemulator.slots_root(), "5586")
        os.makedirs(os.path.join(slot, "avd"))
        self._leave(slot, "lock", "")
        os.chmod(os.path.join(slot, "lock"), 0)
        with androidemulator.for_run(self.sdk):
            # Which other one depends on the ports in use on this machine.
            slots = self._slots()
            self.assertEqual((len(slots), slots["5586"]), (2, ["avd", "lock"]))

    def test_the_supervisor_needs_nothing_but_the_standard_library(self) -> None:
        # It runs isolated, from a tree the run's end may replace.
        subprocess.run([sys.executable, "-X", "utf8", "-I", "-S", "-c", f"import runpy; runpy.run_path({androidsupervisor.__file__!r})"], check=True)


if __name__ == "__main__":
    unittest.main()
