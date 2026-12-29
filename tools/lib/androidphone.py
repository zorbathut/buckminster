"""An Android phone on this machine's USB, for `./tool.bat run --target android-device`: the one the user plugged in and let this machine debug. It is theirs, so nothing here changes a setting of it, and an app put there stays, saves and all, until they delete it.

Unlike the emulator's (lib/androidemulator.py), its adb goes through the user's own adb server, on adb's own port and with adb's own key: only one server can have a phone, and the phone remembers the key."""

import contextlib
import os
import socket
import subprocess
from collections.abc import Generator

from lib import androidprocessor
from lib import androidsdk

# How long one adb request may take, an install over a slow cable included.
_REQUEST_TIMEOUT = 600.0
_SERVER_PORT = 5037


class PhoneError(RuntimeError):
    """There is no phone to use, or it refused a request; the message says what to do."""


def choose(listed: str) -> str:
    """The serial number of the phone to use, from `adb devices`. Raises PhoneError unless there is exactly one that lets this machine in."""
    states = dict(line.split("\t", 1) for line in listed.splitlines() if "\t" in line and not line.startswith("emulator-"))
    if not states:
        raise PhoneError("no Android phone is plugged in. Turn on USB debugging on it (Settings > About phone, tap Build number seven times; then Settings > System > Developer options > USB debugging) and connect it by USB")
    if len(states) > 1:
        raise PhoneError(f"several Android phones are plugged in ({', '.join(sorted(states))}); leave one")
    serial, state = next(iter(states.items()))
    if state.startswith("unauthorized"):
        raise PhoneError("the phone hasn't let this machine debug it: unlock it, answer the question it shows, and run this again")
    if not state.startswith("device"):
        raise PhoneError(f"the phone {serial} is {state}; unlock it, plug it in again and run this again")
    return serial


def unusable(api: str, abis: str) -> str | None:
    """Why an app can't run on a phone of this Android version (its API level) that takes these kinds of native code, or None."""
    if int(api) < androidprocessor.MINIMUM_API:
        return f"the phone's Android is too old: the engine needs API level {androidprocessor.MINIMUM_API} (Android 13), and it has {api}"
    if androidprocessor.PHONE.abi not in abis.split(","):
        return f"the phone runs {abis} code, and the engine is built for {androidprocessor.PHONE.abi}"
    return None


class Phone:
    """A phone that is there and lets this machine in (connected)."""

    def __init__(self, adb: str, serial: str) -> None:
        self._adb = adb
        self.serial = serial

    def shell(self, command: str, timeout: float = _REQUEST_TIMEOUT) -> str:
        """What `command` prints in the phone's shell; raises PhoneError when it exits with anything but 0."""
        return _run(self._adb, ["-s", self.serial, "shell", command], timeout)

    def install(self, apk: str) -> None:
        """Installs the app at `apk`, over an earlier install of it, whose saves it keeps. For whoever is using the phone alone: by default adb installs for everyone with a profile on it."""
        user = self.shell("am get-current-user").strip()
        _run(self._adb, ["-s", self.serial, "install", "-r", "--user", user, apk], _REQUEST_TIMEOUT)

    def log_position(self) -> str:
        """The phone's log as it stands, for logcat to start from."""
        return self.shell("date +%s.%3N").strip()


def _run(adb: str, arguments: list[str], timeout: float) -> str:
    shown = "adb " + " ".join(arguments)
    try:
        completed = subprocess.run([adb, *arguments], stdin=subprocess.DEVNULL, capture_output=True, timeout=timeout)
    except subprocess.TimeoutExpired as error:
        raise PhoneError(f"`{shown}` didn't finish within {timeout:.0f}s") from error
    if completed.returncode != 0:
        raise PhoneError(f"`{shown}` failed with exit code {completed.returncode}: {(completed.stderr or completed.stdout).decode('utf-8', errors='replace').strip()}")
    return completed.stdout.decode("utf-8", errors="replace")


def _server_runs() -> bool:
    with socket.socket() as probe:
        return probe.connect_ex(("127.0.0.1", _SERVER_PORT)) == 0


@contextlib.contextmanager
def connected(sdk: str) -> Generator[Phone]:
    """The phone, for the block, by the SDK root `sdk`'s adb. The adb server is stopped again if this started it. Raises PhoneError when there's none to use."""
    adb = os.path.join(sdk, *androidsdk.PLATFORM_TOOLS.path.split("/"), "adb")
    started = not _server_runs()
    try:
        phone = Phone(adb, choose(_run(adb, ["devices"], 60)))
        if (problem := unusable(phone.shell("getprop ro.build.version.sdk").strip(), phone.shell("getprop ro.product.cpu.abilist").strip())) is not None:
            raise PhoneError(problem)
        yield phone
    finally:
        if started:
            _run(adb, ["kill-server"], 60)
