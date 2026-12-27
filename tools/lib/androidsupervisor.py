"""Runs an Android emulator for one run of the tooling and cleans up after it: started by lib/androidemulator.py as a process of its own, outside the run's sessions and process groups, so what ends the run, a Ctrl+C or a kill, doesn't reach it. Its stdin is a pipe only the run holds the other end of: however the run ends, the pipe closes, and this kills the emulator and its adb server and empties the device's directory. It holds the directory's lock (inherited, open) until that is done. Its own death takes the emulator with it.

    androidsupervisor.py <device dir> <kept name> <memory limit, MiB> <adb> <emulator command...>

It also kills an emulator that takes more memory than its limit: one was seen growing by 100 MB a second, to 26 GB, once the browser on it had stopped drawing.

An emulator that ends by itself, is killed for its memory, or never starts, leaves what happened in the device dir's `exited`, for the rows to name. Stdlib only, and read whole before it starts, so it needs nothing of a tree the run's end may see replaced."""

import ctypes
import os
import shutil
import signal
import subprocess
import sys
import threading
import time

LOG = "emulator.log"
EXITED = "exited"
# How long adb's server may take to start or stop.
_ADB_TIMEOUT = 30.0
# How long to go on trying to start it: its port may still be another device's, or remembered as its for a minute after.
_ADB_PORT_WAIT = 90.0
_PR_SET_PDEATHSIG = 1
_MEMORY_POLL = 1.0


def empty(device_dir: str, kept: str) -> None:
    """Deletes everything in the device's directory but the file `kept`, its lock."""
    for name in sorted(os.listdir(device_dir)):
        path = os.path.join(device_dir, name)
        if name == kept:
            continue
        if os.path.isdir(path) and not os.path.islink(path):
            shutil.rmtree(path)
        else:
            os.remove(path)


def _say_exited(device_dir: str, what: str) -> None:
    path = os.path.join(device_dir, EXITED)
    with open(path + ".partial", "w", encoding="utf-8") as handle:
        handle.write(what)
    os.replace(path + ".partial", path)


def _memory_mib(pid: int) -> int:
    """What process `pid` has of its own in memory and in swap, not counting files mapped into it."""
    with open(f"/proc/{pid}/status", encoding="utf-8") as handle:
        fields = dict(line.split(":", 1) for line in handle)
    # A process that has ended has none of them.
    return sum(int(fields.get(name, "0 kB").split()[0]) for name in ("RssAnon", "RssShmem", "VmSwap")) // 1024


def _start(adb: str, command: list[str]) -> subprocess.Popen[bytes]:
    if sys.platform != "linux":
        raise RuntimeError("the emulator runs on Linux only")
    # Before the emulator, which registers with a server it finds, and here, so the server is no child of a row's.
    deadline = time.monotonic() + _ADB_PORT_WAIT
    while subprocess.run([adb, "start-server"], stdin=subprocess.DEVNULL, timeout=_ADB_TIMEOUT).returncode != 0:
        if time.monotonic() > deadline:
            raise subprocess.SubprocessError(f"adb's server didn't start in {_ADB_PORT_WAIT:.0f}s of trying")
        time.sleep(1)
    libc = ctypes.CDLL(None)

    def die_with_us() -> None:
        libc.prctl(_PR_SET_PDEATHSIG, signal.SIGKILL)

    # Safe in a fork, as nothing here has started a thread yet.
    return subprocess.Popen(command, stdin=subprocess.DEVNULL, start_new_session=True, preexec_fn=die_with_us)


def main(device_dir: str, kept: str, memory_limit_mib: int, adb: str, command: list[str]) -> None:
    if sys.platform != "linux":
        raise RuntimeError("the emulator runs on Linux only")
    emulator: subprocess.Popen[bytes] | None = None
    try:
        emulator = _start(adb, command)
    except (OSError, subprocess.SubprocessError) as error:
        _say_exited(device_dir, f"the emulator couldn't be started: {error}")
    if emulator is not None:
        pid = emulator.pid
        # What it was killed for, once it was.
        killed_for: list[str] = []

        def watch() -> None:
            assert sys.platform == "linux"
            # Without reaping it, so its pid, which its group is named by, stays its own until the kill below.
            ended = os.waitid(os.P_PID, pid, os.WEXITED | os.WNOWAIT)
            assert ended is not None
            _say_exited(device_dir, killed_for[0] if killed_for else f"the emulator died {'with exit code' if ended.si_code == os.CLD_EXITED else 'of signal'} {ended.si_status}")

        watcher = threading.Thread(target=watch, daemon=True)
        watcher.start()

        def limit() -> None:
            assert sys.platform == "linux"
            try:
                while (taken := _memory_mib(pid)) <= memory_limit_mib:
                    time.sleep(_MEMORY_POLL)
            except (FileNotFoundError, ProcessLookupError):
                # Gone, as the cleanup below leaves it.
                return
            killed_for.append(f"the emulator was killed for taking {taken} MiB of memory, over its limit of {memory_limit_mib}")
            os.kill(pid, signal.SIGKILL)

        threading.Thread(target=limit, daemon=True).start()
        sys.stdin.buffer.read()
        # Its whole group: the emulator starts helpers of its own. Killed rather than asked, since nothing of the device is kept.
        os.killpg(pid, signal.SIGKILL)
        watcher.join()
        emulator.wait()
    else:
        sys.stdin.buffer.read()
    try:
        subprocess.run([adb, "kill-server"], stdin=subprocess.DEVNULL, timeout=_ADB_TIMEOUT)
    finally:
        empty(device_dir, kept)


if __name__ == "__main__":
    main(sys.argv[1], sys.argv[2], int(sys.argv[3]), sys.argv[4], sys.argv[5:])
