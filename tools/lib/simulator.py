"""The iOS Simulator, through Xcode's simctl. A run makes one device, boots it once and deletes it at its end (for_run), and everything it runs there takes turns on that device (wait_booted, and matrix's `simulator` hold), since a boot takes a minute or two. A watcher outside the run's process tree deletes the device of a run that dies without doing so, as an ordinary Ctrl+C makes it (tool.bat's bootstrap kills the tool a quarter second after one). Devices carry the pid of the run that made them, so a run also removes those left when the watcher died too, as in a crash of the machine. Everything here runs only on a Mac with Xcode and an iOS runtime (toolchains.Need.SIMULATOR), which the tool never installs: both come under Apple's license, which only the user can accept."""

import codecs
import contextlib
import dataclasses
import glob
import json
import os
import shutil
import subprocess
import time
from collections.abc import Callable, Generator, Mapping
from typing import Any, TextIO

from lib import timing

# The device every run makes: pinned, so its screen and safe area are the same on every machine. The runtime isn't (newest_runtime): it is Xcode's.
DEVICE_TYPE = "com.apple.CoreSimulator.SimDeviceType.iPhone-17"
# Its screen, in pixels, upright.
SCREEN = (1206, 2622)
# Where its camera cutout is on that (left, top, right, bottom), which its screenshots show black over whatever an app draws, with a pixel or two to spare.
CUTOUT = (412, 39, 794, 155)
# Where iOS draws its home indicator on that, likewise with a pixel or two to spare: a bar it shows over an app that comes to the screen, then fades out where the app asks it to, on its own time.
HOME_INDICATOR = (385, 2581, 821, 2600)
# Where iOS 27 draws a black square of about 3 pixels over whatever shows, its own home screen and apps included, likewise with a pixel or two to spare; iOS 26 draws none.
CORNER_SQUARE = (0, 0, 6, 6)
_IOS_RUNTIME_PREFIX = "com.apple.CoreSimulator.SimRuntime.iOS-"
_NAME_PREFIX = "buckminster-"
# Names the run's device to the processes it starts, test-all's row children among them.
_UDID_ENV = "BUCKMINSTER_SIMULATOR"
# What simctl takes off a variable's name on its way to the process it starts inside.
_CHILD_PREFIX = "SIMCTL_CHILD_"

# How long one simctl request may take: the first after a boot is slow, up to 41 s for an install measured on GitHub's runner.
_REQUEST_TIMEOUT = 300.0
# How long a boot may take: up to 153 s measured on GitHub's runner, with nothing else running.
_BOOT_TIMEOUT = 600.0
# Where macOS writes the crash reports of a simulator's apps, and how long after the crash one may take.
_CRASH_REPORTS = os.path.expanduser("~/Library/Logs/DiagnosticReports")
_CRASH_REPORT_WAIT = 20.0


class SimulatorError(RuntimeError):
    """simctl refused a request or didn't answer; the message has what it printed."""


def _simctl(arguments: list[str], timeout: float = _REQUEST_TIMEOUT, variables: Mapping[str, str] | None = None) -> str:
    command = ["xcrun", "simctl", *arguments]
    try:
        completed = subprocess.run(command, capture_output=True, text=True, timeout=timeout, env={**os.environ, **env_for_child(variables or {})})
    except subprocess.TimeoutExpired as error:
        raise SimulatorError(f"`{' '.join(command)}` didn't finish within {timeout:.0f}s") from error
    if completed.returncode != 0:
        raise SimulatorError(f"`{' '.join(command)}` failed with exit code {completed.returncode}: {(completed.stderr or completed.stdout).strip()}")
    return completed.stdout


def newest_runtime(listed: str) -> str | None:
    """The newest installed iOS runtime that can run DEVICE_TYPE, from `simctl list --json runtimes`; None without one. Not merely the newest: Xcode can install runtimes for a single other device."""
    found: list[tuple[tuple[int, ...], str]] = []
    for runtime in json.loads(listed)["runtimes"]:
        supported = {device["identifier"] for device in runtime.get("supportedDeviceTypes", [])}
        if runtime["identifier"].startswith(_IOS_RUNTIME_PREFIX) and runtime["isAvailable"] and DEVICE_TYPE in supported:
            found.append((tuple(int(part) for part in runtime["version"].split(".")), runtime["identifier"]))
    return max(found)[1] if found else None


def device_name(pid: int) -> str:
    return f"{_NAME_PREFIX}{pid}"


def leftovers(listed: str, alive: Callable[[int], bool]) -> list[str]:
    """The udids of devices whose run is gone, from `simctl list --json devices`. A dead run's pid taken by another process keeps its device until that ends."""
    devices: list[dict[str, Any]] = [device for devices in json.loads(listed)["devices"].values() for device in devices]
    found: list[str] = []
    for device in devices:
        pid = device["name"].removeprefix(_NAME_PREFIX)
        if device["name"].startswith(_NAME_PREFIX) and pid.isdecimal() and not alive(int(pid)):
            found.append(device["udid"])
    return found


def _alive(pid: int) -> bool:
    try:
        os.kill(pid, 0)
    except ProcessLookupError:
        return False
    except PermissionError:
        # Another user's process.
        return True
    return True


def usable() -> bool:
    """Whether this machine has simctl and a runtime for DEVICE_TYPE."""
    # xcrun alone isn't enough: the command line tools bring it without simctl.
    if shutil.which("xcrun") is None or subprocess.run(["xcrun", "--find", "simctl"], capture_output=True).returncode != 0:
        return False
    return newest_runtime(_simctl(["list", "--json", "runtimes"])) is not None


def env_for_child(variables: Mapping[str, str]) -> dict[str, str]:
    """`variables` as simctl's own environment must carry them to reach the process it starts inside, which inherits nothing else from the host."""
    return {_CHILD_PREFIX + name: value for name, value in variables.items()}


@dataclasses.dataclass(frozen=True)
class RunningApp:
    """An app launched on a device. Its process is one of the Mac's own, which nothing here is the parent of, so how it exited can't be told: what it printed and its crash report say that."""
    udid: str
    bundle_id: str
    pid: int
    _stdout: str
    _stderr: str
    _launched: float

    def running(self) -> bool:
        return _alive(self.pid)

    def stdout(self) -> str:
        return _read(self._stdout)

    def stderr(self) -> str:
        return _read(self._stderr)

    def follow(self, out: TextIO, err: TextIO) -> None:
        """Copies what the app prints to `out` and `err` as it arrives, until the app ends."""
        with open(self._stdout, "rb") as stdout, open(self._stderr, "rb") as stderr:
            # Incremental, since the app may be halfway through writing a character.
            copies = [(source, codecs.getincrementaldecoder("utf-8")("replace"), sink) for source, sink in ((stdout, out), (stderr, err))]
            while True:
                # Asked first, so what the app wrote last is still copied.
                running = self.running()
                for source, decoder, sink in copies:
                    sink.write(decoder.decode(source.read(), final=not running))
                    sink.flush()
                if not running:
                    return
                time.sleep(0.2)

    def terminate(self) -> None:
        """Ends the app, which may have ended by itself."""
        if self.running():
            try:
                _simctl(["terminate", self.udid, self.bundle_id])
            except SimulatorError:
                if self.running():
                    raise

    def crash_report(self) -> str | None:
        """The crashing thread of the app's crash report, or None when macOS wrote none: it arrives a few seconds after the crash, so this waits for one."""
        deadline = time.monotonic() + _CRASH_REPORT_WAIT
        while True:
            for path in sorted(glob.glob(os.path.join(_CRASH_REPORTS, "*.ips"))):
                if os.path.getmtime(path) >= self._launched and (crash := crash_of(_read(path), self.pid)) is not None:
                    return crash
            if time.monotonic() > deadline:
                return None
            time.sleep(1)


def _read(path: str) -> str:
    # The app may be halfway through writing a character.
    with open(path, encoding="utf-8", errors="replace") as handle:
        return handle.read()


def crash_of(report: str, pid: int) -> str | None:
    """What a macOS crash report (a line of JSON, then a JSON document) says of process `pid`: how it ended and its crashing thread's frames; None for another process's report, or one not written out yet."""
    _, _, body = report.partition("\n")
    try:
        crash = json.loads(body)
    except json.JSONDecodeError:
        return None
    if crash.get("pid") != pid:
        return None
    lines = [f"{key}: {json.dumps(crash[key])}" for key in ("exception", "termination", "asi") if key in crash]
    images: list[dict[str, Any]] = crash.get("usedImages", [])
    threads: list[dict[str, Any]] = crash.get("threads", [])
    faulting: int = crash.get("faultingThread", 0)
    frames: list[dict[str, Any]] = threads[faulting]["frames"] if faulting < len(threads) else []
    for frame in frames:
        index: int = frame.get("imageIndex", len(images))
        image: str = images[index].get("name", "?") if index < len(images) else "?"
        lines.append(f"  {image} {frame.get('symbol', hex(frame.get('imageOffset', 0)))}")
    return "\n".join(lines)


@dataclasses.dataclass(frozen=True)
class Simulator:
    """A booted device."""
    udid: str

    def install(self, app: str) -> None:
        """Installs the app bundle at `app`, over an earlier install of it."""
        _simctl(["install", self.udid, app])

    def launch(self, bundle_id: str, arguments: list[str], variables: Mapping[str, str], output_dir: str) -> RunningApp:
        """Starts an installed app afresh and shows it, with `variables` in its environment and its output going to files in `output_dir`."""
        os.makedirs(output_dir, exist_ok=True)
        stdout, stderr = (os.path.join(os.path.abspath(output_dir), name) for name in ("stdout.log", "stderr.log"))
        for path in (stdout, stderr):
            open(path, "w", encoding="utf-8").close()
        launched = time.time()
        answer = _simctl(["launch", "--terminate-running-process", f"--stdout={stdout}", f"--stderr={stderr}", self.udid, bundle_id, *arguments], variables=variables)
        # "<bundle id>: <pid>"
        return RunningApp(self.udid, bundle_id, int(answer.strip().rpartition(":")[2]), stdout, stderr, launched)

    def bring_up(self, bundle_id: str) -> None:
        """Shows an installed app in place of the one on the screen, which goes to the background: as it is when it runs already, or started."""
        _simctl(["launch", self.udid, bundle_id])

    def screenshot(self, path: str) -> None:
        """Writes what the device's screen shows to `path`, a PNG in the screen's own pixels: its corners square, but its camera cutout black (CUTOUT), the home indicator over the app while iOS shows it (HOME_INDICATOR), and iOS 27's square in the corner (CORNER_SQUARE)."""
        _simctl(["io", self.udid, "screenshot", "--type=png", "--mask=ignored", os.path.abspath(path)])

    def show(self) -> None:
        """Opens Apple's Simulator application, whose window shows the device."""
        completed = subprocess.run(["open", "-a", "Simulator", "--args", "-CurrentDeviceUDID", self.udid], capture_output=True, text=True)
        if completed.returncode != 0:
            raise SimulatorError(f"the Simulator application didn't open: {completed.stderr.strip()}")

    def spawn_command(self) -> list[str]:
        """The command that runs a program built for the simulator inside it, given the program and its arguments after it: outside any app, with the program's output and exit code its own, and the host's files at their own paths, but the device's data dir as its working directory, whatever the command's."""
        return ["xcrun", "simctl", "spawn", self.udid]


@contextlib.contextmanager
def for_run() -> Generator[None]:
    """This run's device, for the processes it starts (wait_booted), deleted at the end. Its boot begins here and isn't waited for, so a build can run meanwhile. Raises SimulatorError when there's no device to be had."""
    for udid in leftovers(_simctl(["list", "--json", "devices"]), _alive):
        print(f"Deleting the simulator {udid}, which a run that was killed left.")
        _delete(udid)
    runtime = newest_runtime(_simctl(["list", "--json", "runtimes"]))
    if runtime is None:
        raise SimulatorError(f"no installed iOS runtime can run {DEVICE_TYPE}")
    udid = _simctl(["create", device_name(os.getpid()), DEVICE_TYPE, runtime]).strip()
    watcher = _watch(os.getpid(), udid)
    try:
        print(f"Simulator: {udid} ({DEVICE_TYPE.rsplit('.', 1)[-1]}, {runtime.rsplit('.', 1)[-1]})")
        _simctl(["boot", udid])
        os.environ[_UDID_ENV] = udid
        yield
    finally:
        os.environ.pop(_UDID_ENV, None)
        _delete(udid)
        watcher.kill()
        watcher.wait()


# Waits for a run ($1) to be gone, then deletes its device ($2). In sh, so it needs nothing of the tree, which the run's end may see replaced.
_WATCHER = 'while kill -0 "$1" 2>/dev/null; do sleep 2; done; xcrun simctl shutdown "$2"; xcrun simctl delete "$2"'


def _watch(pid: int, udid: str) -> subprocess.Popen[bytes]:
    """Starts the watcher, in a session of its own, so what ends the run, a Ctrl+C or a kill of its process group, doesn't reach it."""
    return subprocess.Popen(["/bin/sh", "-c", _WATCHER, "buckminster-simulator-watcher", str(pid), udid], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, start_new_session=True)


def _delete(udid: str) -> None:
    """Deletes a device, shutting it down first. A failure is reported and not raised: it would replace the run's own outcome, and the next run tries again."""
    for request in (["shutdown", udid], ["delete", udid]):
        try:
            _simctl(request)
        except SimulatorError as error:
            # Shutting down a device that isn't booted is refused, and is no failure.
            if request[0] == "delete" or "current state: Shutdown" not in str(error):
                print(f"warning: {error}")


def wait_booted() -> Simulator:
    """Waits for the run's device to finish booting, up to minutes, and returns it. Raises SimulatorError when it doesn't."""
    udid = os.environ.get(_UDID_ENV)
    if udid is None:
        raise RuntimeError(f"{_UDID_ENV} is unset: what uses the simulator runs inside simulator.for_run")
    with timing.span("simulator boot"):
        _simctl(["bootstatus", udid], timeout=_BOOT_TIMEOUT)
    return Simulator(udid)
