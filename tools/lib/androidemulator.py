"""The Android emulator, from the SDK packages lib/androidsdk.py pins. A run boots one virtual device when the first of what needs it starts, and deletes it once the last has finished (for_run, which test-all's scheduler enters: sections.Resources), and everything it runs there takes turns on that device (turn, and matrix's `android` hold): a boot takes most of a minute, and the device 4 to 6 GB of memory, which the rest of a run needs back. Linux on x86-64 with KVM only.

A device lives in a slot, a directory in the user cache named by the port it listens on and locked by whoever has it. A supervisor outside the run's process tree (lib/androidsupervisor.py) runs the emulator and empties the slot when the run ends, however it ends. A slot nobody has locked that isn't empty was left when the supervisor died too, as in a crash of the machine, and the next run empties it.

It draws with the emulator's own lavapipe, so it needs no GPU and draws alike everywhere, and it runs apart from any other emulator or adb of the user's: its ports lie past the ones an adb server looks through, and its adb server, keys and settings are its own."""

import contextlib
import dataclasses
import json
import os
import re
import socket
import subprocess
import sys
import time
from collections.abc import Callable, Generator, Mapping
from typing import BinaryIO

from lib import androidsdk
from lib import androidsupervisor
from lib import filelock
from lib import provision
from lib import timing

# The screen of every device, in pixels, upright, and its density: a common phone's.
SCREEN = (1080, 2400)
DENSITY = 420
# Memory for Android itself, in MiB; the emulator's process takes about 1 GB more.
_MEMORY_MIB = 3072
_CORES = 4
# How much memory the emulator may take, swapped out or not, before its supervisor kills it: about twice what a device takes at work, and what GitHub's 16 GB runner can spare.
_EMULATOR_LIMIT_MIB = 9 * 1024

# The console ports a device may take, each with the next for its adb. adb servers look for emulators on 5555 to 5585, so one of the user's never meets a device of ours; past 5682 the emulator refuses.
_CONSOLE_PORTS = range(5586, 5682, 2)
# A slot's adb server listens this far above its console port: fixed, since the slot's lock then covers it too.
_ADB_SERVER_OFFSET = 1000

# Names the run's slot to the processes it starts, test-all's row children among them.
_SLOT_ENV = "BUCKMINSTER_ANDROID_DEVICE"
_LOCK_FILE = "lock"
_SETTINGS_FILE = "device.json"
_AVD_NAME = "buckminster"

# How long one adb request may take: an install of a 431 MB app took up to 55 s on GitHub's runner.
_REQUEST_TIMEOUT = 300.0
# How long a boot may take: up to 66 s measured, on an idle machine.
_BOOT_TIMEOUT = 400.0
# How long the supervisor may take to empty the slot at the end.
_CLEANUP_TIMEOUT = 60.0
# How much of the emulator's log a failure shows.
_LOG_TAIL_LINES = 25

class DeviceError(RuntimeError):
    """The device refused a request, stopped answering or died; the message says which, with what adb and the emulator printed."""


def slots_root() -> str:
    return os.path.join(provision.user_cache_root(), "android-devices")


@dataclasses.dataclass(frozen=True)
class _Settings:
    """What a slot's device.json tells the processes that use the device."""
    sdk: str
    console_port: int

    @property
    def serial(self) -> str:
        return f"emulator-{self.console_port}"

    @property
    def adb(self) -> str:
        return os.path.join(self.sdk, "platform-tools", "adb")


def _environment(slot: str, settings: _Settings) -> dict[str, str]:
    """What adb and the emulator run with: the slot in place of every directory of the user's they would write to, and none of the user's own Android settings, one of which (ADB_SERVER_SOCKET) would send our requests, and the kill at the end, to the user's adb server."""
    home = os.path.join(slot, "home")
    inherited = {name: value for name, value in os.environ.items() if not name.startswith(("ADB_", "ANDROID_", "QEMU_", "XDG_"))}
    # The emulator's network helper, netsimd, is one per XDG_RUNTIME_DIR, so there each device gets its own.
    return {**inherited, "XDG_RUNTIME_DIR": os.path.join(slot, "tmp"), "ANDROID_HOME": settings.sdk, "ANDROID_SDK_ROOT": settings.sdk, "ANDROID_AVD_HOME": os.path.join(slot, "avd"), "ANDROID_USER_HOME": home, "ANDROID_EMULATOR_HOME": home, "HOME": home, "TMPDIR": os.path.join(slot, "tmp"), "ANDROID_ADB_SERVER_PORT": str(settings.console_port + _ADB_SERVER_OFFSET)}


def avd_config() -> str:
    """The virtual device's config.ini, written here rather than by Google's avdmanager, which needs Java."""
    values: Mapping[str, object] = {
        "avd.ini.encoding": "UTF-8",
        "AvdId": _AVD_NAME,
        "abi.type": "x86_64",
        "hw.cpu.arch": "x86_64",
        "hw.cpu.ncore": _CORES,
        "hw.ramSize": _MEMORY_MIB,
        "hw.lcd.width": SCREEN[0],
        "hw.lcd.height": SCREEN[1],
        "hw.lcd.density": DENSITY,
        "hw.gpu.enabled": "yes",
        "hw.gpu.mode": "lavapipe",
        # None, as on a phone: with one, Android keeps its on-screen keyboard away.
        "hw.keyboard": "no",
        "image.sysdir.1": androidsdk.SYSTEM_IMAGE.path + "/",
        "tag.id": "google_apis",
        "disk.dataPartition.size": "6G",
    }
    return "".join(f"{name}={value}\n" for name, value in values.items())


def _emulator_command(settings: _Settings, window: bool) -> list[str]:
    return [os.path.join(settings.sdk, "emulator", "emulator"), "-avd", _AVD_NAME, "-port", str(settings.console_port), "-gpu", "lavapipe", *([] if window else ["-no-window"]), "-no-audio", "-no-snapshot", "-no-boot-anim", "-no-metrics"]


def _write(path: str, text: str) -> None:
    with open(path, "w", encoding="utf-8") as handle:
        handle.write(text)


def _read(path: str) -> str:
    # The emulator may be halfway through writing a character.
    with open(path, encoding="utf-8", errors="replace") as handle:
        return handle.read()


# --- Slots ---


def _bindable(port: int) -> bool:
    with socket.socket() as probe:
        # Without SO_REUSEADDR, as adb binds its own: an earlier device's connections, closed within the last minute, still keep it from the port.
        try:
            probe.bind(("127.0.0.1", port))
        except OSError:
            return False
    return True


def _lock(slot: str) -> BinaryIO | None:
    """The slot's lock, taken; None while someone has it."""
    try:
        handle = open(os.path.join(slot, _LOCK_FILE), "ab")
    except PermissionError as error:
        # Left by another account, as a container running as root leaves them.
        print(f"warning: passing over the Android device slot {slot}: {error}")
        return None
    if filelock.acquire(handle, wait=False):
        return handle
    handle.close()
    return None


def delete_leftovers(root: str) -> None:
    """Empties every slot under `root` that holds a device nobody has locked."""
    for name in sorted(os.listdir(root)) if os.path.isdir(root) else []:
        slot = os.path.join(root, name)
        if os.listdir(slot) == [_LOCK_FILE]:
            continue
        lock = _lock(slot)
        if lock is not None:
            with lock:
                print(f"Deleting the Android device in {slot}, which a run that was killed left.")
                try:
                    androidsupervisor.empty(slot, _LOCK_FILE)
                except OSError as error:
                    # Its slot is lost, not this run's device.
                    print(f"warning: couldn't: {error}")


def _claim(root: str, free: Callable[[int], bool]) -> tuple[str, int, BinaryIO]:
    """A slot of the caller's own: its directory, its console port and its lock."""
    for port in _CONSOLE_PORTS:
        if not all(free(needed) for needed in (port, port + 1, port + _ADB_SERVER_OFFSET)):
            continue
        slot = os.path.join(root, str(port))
        os.makedirs(slot, exist_ok=True)
        lock = _lock(slot)
        if lock is not None:
            return slot, port, lock
    raise DeviceError(f"every port an Android device may take, {_CONSOLE_PORTS.start} to {_CONSOLE_PORTS.stop}, is in use")


@contextlib.contextmanager
def for_run(sdk: str, window: bool = False) -> Generator[None]:
    """This run's device, with a `window` for a user to see it in or without, from the SDK root `sdk` (androidsdk.ensure with DEVICE_PACKAGES), for the processes it starts (turn), deleted at the end. Its boot begins here and isn't waited for. Raises DeviceError when there's no device to be had."""
    root = slots_root()
    delete_leftovers(root)
    slot, port, lock = _claim(root, _bindable)
    settings = _Settings(sdk, port)
    try:
        androidsupervisor.empty(slot, _LOCK_FILE)
        avd = os.path.join(slot, "avd", f"{_AVD_NAME}.avd")
        os.makedirs(avd)
        for name in ("home", "tmp"):
            os.makedirs(os.path.join(slot, name))
        _write(os.path.join(avd, "config.ini"), avd_config())
        _write(os.path.join(slot, "avd", f"{_AVD_NAME}.ini"), f"avd.ini.encoding=UTF-8\npath={avd}\ntarget=android-36\n")
        _write(os.path.join(slot, _SETTINGS_FILE), json.dumps(dataclasses.asdict(settings)))
        with open(os.path.join(slot, androidsupervisor.LOG), "ab") as log:
            # It inherits the lock's open file, so the slot is held until both this run and it are done. Its output goes to the slot, since it outlives the run and would hold the run's own open.
            supervisor = subprocess.Popen([sys.executable, "-X", "utf8", "-I", androidsupervisor.__file__, slot, _LOCK_FILE, str(_EMULATOR_LIMIT_MIB), settings.adb, *_emulator_command(settings, window)], stdin=subprocess.PIPE, stdout=log, stderr=log, pass_fds=(lock.fileno(),), env=_environment(slot, settings), start_new_session=True)
    except OSError as error:
        lock.close()
        raise DeviceError(f"couldn't set an Android device up in {slot}: {error}") from error
    assert supervisor.stdin is not None
    print(f"Android device: {settings.serial} in {slot}")
    os.environ[_SLOT_ENV] = slot
    try:
        yield
    finally:
        os.environ.pop(_SLOT_ENV, None)
        supervisor.stdin.close()
        try:
            code = supervisor.wait(timeout=_CLEANUP_TIMEOUT)
            problem = None if code == 0 else f"its supervisor exited with code {code}"
        except subprocess.TimeoutExpired:
            problem = f"its supervisor is still at it after {_CLEANUP_TIMEOUT:.0f}s"
        lock.close()
        if problem is not None:
            # Reported and not raised: it would replace the run's own outcome, and the next run tries again.
            print(f"warning: the Android device in {slot} may not be deleted: {problem}")


# --- The device ---


class Device:
    """A booted device, for one row at a time (turn). Whatever a method here can't do goes through shell: turning the screen, Home and Back, killing an app."""

    def __init__(self, slot: str, settings: _Settings) -> None:
        self._slot = slot
        self._settings = settings
        self._env = _environment(slot, settings)

    def adb(self, arguments: list[str], timeout: float = _REQUEST_TIMEOUT) -> bytes:
        """What `adb <arguments>` prints for this device; raises DeviceError when it fails or takes longer than `timeout`."""
        command = [self._settings.adb, "-s", self._settings.serial, *arguments]
        shown = "adb " + " ".join(arguments)
        if self._emulator_died():
            # Asked first: some of adb's requests wait for a device to come back.
            raise DeviceError(f"`{shown}` has no device to go to; {self.condition()}")
        try:
            completed = subprocess.run(command, stdin=subprocess.DEVNULL, capture_output=True, env=self._env, timeout=timeout)
        except subprocess.TimeoutExpired as error:
            raise DeviceError(f"`{shown}` didn't finish within {timeout:.0f}s; {self.condition()}") from error
        if completed.returncode != 0:
            printed = (completed.stderr or completed.stdout).decode("utf-8", errors="replace").strip()
            raise DeviceError(f"`{shown}` failed with exit code {completed.returncode}: {printed}; {self.condition()}")
        return completed.stdout

    def _emulator_died(self) -> bool:
        return os.path.exists(os.path.join(self._slot, androidsupervisor.EXITED))

    def condition(self) -> str:
        """What state the device is in, for a failure to name its cause: whether the emulator still runs, whether Android answers, and where it doesn't, the end of the emulator's log."""
        if self._emulator_died():
            state = _read(os.path.join(self._slot, androidsupervisor.EXITED))
        else:
            try:
                answered = subprocess.run([self._settings.adb, "-s", self._settings.serial, "shell", "echo", "alive"], stdin=subprocess.DEVNULL, capture_output=True, text=True, env=self._env, timeout=10)
                if answered.returncode == 0:
                    return "the device still answers"
                state = f"the device doesn't answer, though its emulator wasn't seen to end ({answered.stderr.strip()})"
            except subprocess.TimeoutExpired:
                state = "the device hangs, though its emulator wasn't seen to end"
        log = os.path.join(self._slot, androidsupervisor.LOG)
        tail = _read(log).splitlines()[-_LOG_TAIL_LINES:] if os.path.exists(log) else []
        return "\n    ".join([f"{state}. The emulator's log ends:", *tail])

    def shell(self, command: str, timeout: float = _REQUEST_TIMEOUT) -> str:
        """What `command` prints in the device's shell; raises DeviceError when it exits with anything but 0."""
        return self.adb(["shell", command], timeout).decode("utf-8", errors="replace")

    def install(self, apk: str) -> None:
        """Installs the app at `apk`, over an earlier install of it, with every permission it may ask for granted. The next turn's reset removes it."""
        self.adb(["install", "-r", "-g", apk])

    def uninstall(self, package: str) -> None:
        self.adb(["uninstall", package])

    def forward(self, remote: str) -> int:
        """Opens a port on this machine's localhost that leads to `remote` on the device ("tcp:<port>", "localabstract:<name>"), and returns it."""
        return int(self.adb(["forward", "tcp:0", remote]))

    def reverse(self, port: int) -> None:
        """Makes `port` on the device's localhost lead to the same port on this machine's."""
        self.adb(["reverse", f"tcp:{port}", f"tcp:{port}"])

    def screenshot_png(self) -> bytes:
        """What the screen shows, in its own pixels."""
        png = self.adb(["exec-out", "screencap", "-p"])
        # exec-out passes on no exit code.
        if not png.startswith(b"\x89PNG") or not png.endswith(b"IEND\xaeB`\x82"):
            raise DeviceError(f"screencap gave {len(png)} bytes that aren't a whole PNG ({png[:80]!r}); {self.condition()}")
        return png

    def log_position(self) -> str:
        """The device's log as it stands, for logcat to start from."""
        return self.shell("date +%s.%3N").strip()

    def logcat(self, since: str) -> str:
        """The device's log from the position `since` (log_position) on."""
        # Through the shell: `adb logcat` waits for a device that has gone.
        return self.shell(f"logcat -d -T {since}", timeout=60)

    def reset(self) -> None:
        """Undoes what an earlier turn did: root, its apps, the debug app and the files in /data/local/tmp, its ports, the font size, and the screen's size and turning. Keeps the screen on, which would else go off under a row. Has Android not explain how to leave an app that takes the whole screen, over the first one that does. Clears away Android's "isn't responding" and "keeps stopping" dialogs and keeps new ones from showing, since any app's covers whatever a row runs, and the system's own apps are slow enough on a busy machine to raise them; an app that hangs or crashes says so in the log."""
        self.shell("settings put global hide_error_dialogs 1")
        # The setting leaves a dialog already up, which goes with its app.
        for package in sorted(set(re.findall(r"(?:Application Not Responding|Application Error): ([\w.]+)", self.shell("dumpsys window windows")))):
            self.shell(f"am force-stop {package}")
        if self.shell("id -u").strip() == "0":
            # adb's half on the device starts again without it.
            self.adb(["unroot"])
            self.adb(["wait-for-device"], timeout=60)
        for line in self.shell("pm list packages -3").splitlines():
            self.uninstall(line.removeprefix("package:").strip())
        self.adb(["forward", "--remove-all"])
        self.adb(["reverse", "--remove-all"])
        self.shell("settings put system accelerometer_rotation 0 && am clear-debug-app && settings put secure immersive_mode_confirmations confirmed && wm size reset && wm density reset && rm -rf /data/local/tmp/* && settings put system font_scale 1.0 && settings put system user_rotation 0 && svc power stayon true && input keyevent KEYCODE_HOME")

    def _booted(self) -> bool:
        """Whether Android is up. Asked straight, not through adb(), since a device that isn't there yet is no failure."""
        try:
            answered = subprocess.run([self._settings.adb, "-s", self._settings.serial, "shell", "getprop", "sys.boot_completed"], stdin=subprocess.DEVNULL, capture_output=True, text=True, env=self._env, timeout=10)
        except subprocess.TimeoutExpired:
            return False
        return answered.returncode == 0 and answered.stdout.strip() == "1"

    def wait_booted(self) -> None:
        deadline = time.monotonic() + _BOOT_TIMEOUT
        while not self._booted():
            if self._emulator_died():
                raise DeviceError(f"the Android device never booted: {self.condition()}")
            if time.monotonic() > deadline:
                raise DeviceError(f"the Android device didn't boot within {_BOOT_TIMEOUT:.0f}s: {self.condition()}")
            time.sleep(1)


@contextlib.contextmanager
def turn() -> Generator[Device]:
    """The run's device for the block, once it has booted (up to minutes), reset. The reset comes before a turn and not after, so a row that was killed leaves nothing to the next either. Rows take the `android` hold, so no two have it at once."""
    slot = os.environ.get(_SLOT_ENV)
    if slot is None:
        raise RuntimeError(f"{_SLOT_ENV} is unset: what uses the Android device runs inside androidemulator.for_run")
    device = Device(slot, _Settings(**json.loads(_read(os.path.join(slot, _SETTINGS_FILE)))))
    with timing.span("android boot"):
        device.wait_booted()
    device.reset()
    yield device
