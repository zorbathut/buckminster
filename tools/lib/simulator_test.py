"""Unit tests for the simulator driver's choices: the runtime and device it creates, which leftovers it removes, and what reaches a process inside. The JSON has the shape `simctl list --json` prints, cut to the fields read."""

import json
import os
import subprocess
import unittest
import unittest.mock

from lib import simulator

IOS_26_2 = "com.apple.CoreSimulator.SimRuntime.iOS-26-2"
IOS_26_10 = "com.apple.CoreSimulator.SimRuntime.iOS-26-10"
IOS_27_2_ONE_DEVICE = "com.apple.CoreSimulator.SimRuntime.iOS-27-2-iPhone19-4"
WATCH = "com.apple.CoreSimulator.SimRuntime.watchOS-26-2"


def _runtime(identifier: str, version: str, devices: list[str], available: bool = True) -> dict[str, object]:
    return {"identifier": identifier, "version": version, "isAvailable": available, "supportedDeviceTypes": [{"identifier": device} for device in devices]}


def _runtimes(*runtimes: dict[str, object]) -> str:
    return json.dumps({"runtimes": list(runtimes)})


class NewestRuntime(unittest.TestCase):
    def test_the_newest_version_wins_whatever_the_order(self) -> None:
        # 26.10 is newer than 26.2, though it sorts before it as text.
        listed = [_runtime(IOS_26_10, "26.10", [simulator.DEVICE_TYPE]), _runtime(IOS_26_2, "26.2", [simulator.DEVICE_TYPE])]
        self.assertEqual(simulator.newest_runtime(_runtimes(*listed)), IOS_26_10)
        self.assertEqual(simulator.newest_runtime(_runtimes(*reversed(listed))), IOS_26_10)

    def test_a_runtime_that_cant_run_the_device_is_passed_over(self) -> None:
        # Xcode 27 installs a second runtime that takes a single other device type, listed last.
        listed = _runtimes(_runtime(IOS_26_2, "26.2", [simulator.DEVICE_TYPE]), _runtime(IOS_27_2_ONE_DEVICE, "27.2", ["com.apple.CoreSimulator.SimDeviceType.iPhone-19"]))
        self.assertEqual(simulator.newest_runtime(listed), IOS_26_2)

    def test_an_unavailable_runtime_is_passed_over(self) -> None:
        self.assertIsNone(simulator.newest_runtime(_runtimes(_runtime(IOS_26_2, "26.2", [simulator.DEVICE_TYPE], available=False))))

    def test_another_systems_runtime_is_passed_over(self) -> None:
        self.assertIsNone(simulator.newest_runtime(_runtimes(_runtime(WATCH, "26.2", [simulator.DEVICE_TYPE]))))


class Leftovers(unittest.TestCase):
    def test_only_a_dead_runs_devices_are_leftovers(self) -> None:
        own = simulator.device_name(os.getpid())
        dead = simulator.device_name(1234)
        listed = json.dumps({"devices": {
            IOS_26_2: [{"udid": "A", "name": own}, {"udid": "B", "name": dead}, {"udid": "C", "name": "iPhone 17"}],
            IOS_26_10: [{"udid": "D", "name": dead}, {"udid": "E", "name": "buckminster-mine"}],
        }})
        self.assertEqual(simulator.leftovers(listed, lambda pid: pid == os.getpid()), ["B", "D"])


class ForRun(unittest.TestCase):
    """The run's device over a stand-in for simctl, which records what it's asked and refuses what it's told to."""

    def setUp(self) -> None:
        self.asked: list[str] = []
        self.refused: dict[str, str] = {}
        self.watched: list[subprocess.Popen[bytes]] = []
        for name, stand_in in (("_simctl", self._simctl), ("_watch", self._watch)):
            patch = unittest.mock.patch.object(simulator, name, stand_in)
            patch.start()
            self.addCleanup(patch.stop)

    def _simctl(self, arguments: list[str], timeout: float = 0) -> str:
        self.asked.append(" ".join(arguments[:2]) if arguments[0] != "create" else "create")
        if arguments[0] in self.refused:
            raise simulator.SimulatorError(self.refused[arguments[0]])
        if arguments[0] == "create":
            return "NEW\n"
        return _runtimes(_runtime(IOS_26_2, "26.2", [simulator.DEVICE_TYPE])) if arguments[-1] == "runtimes" else json.dumps({"devices": {}})

    def _watch(self, pid: int, udid: str) -> subprocess.Popen[bytes]:
        self.watched.append(subprocess.Popen(["sleep", "60"]))
        return self.watched[-1]

    def test_the_device_is_booted_for_the_run_and_deleted_after_it(self) -> None:
        with simulator.for_run():
            self.assertEqual(self.asked[-2:], ["create", "boot NEW"])
            self.assertEqual(simulator.wait_booted().udid, "NEW")
        self.assertEqual(self.asked[-2:], ["shutdown NEW", "delete NEW"])
        self.assertIsNotNone(self.watched[0].returncode)
        with self.assertRaises(RuntimeError):
            simulator.wait_booted()

    def test_a_device_that_wont_boot_is_deleted_too(self) -> None:
        self.refused = {"boot": "no", "shutdown": "Unable to shutdown device in current state: Shutdown"}
        with self.assertRaises(simulator.SimulatorError), simulator.for_run():
            self.fail("the run went on")
        self.assertEqual(self.asked[-1], "delete NEW")
        self.assertIsNotNone(self.watched[0].returncode)

    def test_a_delete_that_fails_leaves_the_runs_own_failure_standing(self) -> None:
        self.refused = {"delete": "busy"}
        with self.assertRaises(ZeroDivisionError), simulator.for_run():
            raise ZeroDivisionError


class ChildEnvironment(unittest.TestCase):
    def test_variables_reach_the_process_inside_under_simctls_prefix(self) -> None:
        self.assertEqual(simulator.env_for_child({"MTL_DEBUG_LAYER": "1"}), {"SIMCTL_CHILD_MTL_DEBUG_LAYER": "1"})


if __name__ == "__main__":
    unittest.main()
