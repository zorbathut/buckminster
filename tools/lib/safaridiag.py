"""What the Mac shows when a Safari page or session fails or stalls (wasmbrowsersafari): the browser's processes, the unified log's lines from Safari, WebKit and the automation stack, crash and jetsam reports, memory, a spindump of each WebKit process (its threads' stacks, through `sudo -n`, which CI's runner allows and a developer's Mac refuses without asking), and under CI a capture of the screen, where a system dialog over Safari shows. Everything goes into a directory of its own under dump_root(), which CI uploads on failure; a summary is printed. Diagnostic only: a piece that can't be gathered says so and the rest go on, since none of it changes the row's outcome."""

import glob
import os
import shutil
import subprocess
import time
from collections.abc import Callable

from lib import util

# The processes a Safari session runs on, by a fragment of their command line.
_PROCESSES = ("Safari", "WebKit", "safaridriver", "webinspectord", "remoted")
# The unified log's sources worth reading around a failure, jetsam's kills among them.
_LOG_PREDICATE = 'process == "Safari" OR process BEGINSWITH "com.apple.WebKit" OR process == "safaridriver" OR process == "webinspectord" OR process == "SafariLaunchAgent" OR process == "remoted" OR (process == "kernel" AND eventMessage CONTAINS[c] "jetsam") OR eventMessage CONTAINS[c] "memorystatus"'
# Crash and jetsam reports, and safaridriver's own log of each run (`--diagnose`, wasmbrowsersafari).
_REPORT_DIRS = ("~/Library/Logs/DiagnosticReports", "/Library/Logs/DiagnosticReports", "~/Library/Logs/com.apple.WebDriver")
# Reports and log lines from this long before the session began still count: a session's own start is what fails.
_SLACK_SECONDS = 30
# A command's output, with its stderr and a nonzero exit appended, or why it couldn't run.
Runner = Callable[[list[str], float], str]


def dump_root() -> str:
    return os.path.join(util.repo_root(), "src", "target", "browser-profiles", "safari-diagnostics")


def run_command(command: list[str], timeout: float) -> str:
    try:
        done = subprocess.run(command, capture_output=True, text=True, timeout=timeout)
    except subprocess.TimeoutExpired as error:
        # What it wrote before the timeout is still worth having (a long `log show`).
        partial = error.stdout.decode(errors="replace") if isinstance(error.stdout, bytes) else (error.stdout or "")
        return partial + f"\n({command[0]} timed out after {timeout:.0f}s)"
    except OSError as error:
        return f"({command[0]} couldn't run: {error})"
    out = done.stdout
    if done.stderr.strip():
        out += f"\n(stderr) {done.stderr.strip()}"
    if done.returncode != 0:
        out += f"\n({command[0]} exited {done.returncode})"
    return out


def _write(directory: str, name: str, text: str) -> None:
    with open(os.path.join(directory, name), "w") as handle:
        handle.write(text)


def collect(reason: str, since: float) -> None:
    """Gathers the evidence for a Safari failure (`reason`) into a new directory under dump_root(); `since` is the wall-clock time (time.time()) its session began, which bounds the log and the reports. Never raises: it runs on the way out of a failure, before the session closes, so a failure of its own is printed and must neither hide that failure nor keep the session open."""
    try:
        gather(reason, since, run_command, _REPORT_DIRS, bool(os.environ.get("CI")))
    except Exception as error:
        print(f"Safari diagnostics failed partway ({type(error).__name__}: {error})")


def gather(reason: str, since: float, run: Runner, report_dirs: tuple[str, ...], under_ci: bool) -> str:
    """collect's work, returning the directory, with the commands, the report directories and whether this is CI passed in."""
    directory = os.path.join(dump_root(), time.strftime("%Y%m%dT%H%M%S") + f"-{os.getpid()}-{time.monotonic_ns()}")
    os.makedirs(directory)
    print(f"--- Safari diagnostics ({reason}), in {directory} ---")
    ps = run(["ps", "-axo", "pid,ppid,stat,rss,%cpu,etime,command"], 20)
    _write(directory, "ps.txt", ps)
    rows = ps.splitlines()
    ours = [row for row in rows[1:] if any(name in row for name in _PROCESSES)]
    print("processes:\n" + "\n".join(rows[:1] + ours))
    start = time.strftime("%Y-%m-%d %H:%M:%S", time.localtime(since - _SLACK_SECONDS))
    log = run(["log", "show", "--start", start, "--style", "compact", "--info", "--predicate", _LOG_PREDICATE], 120)
    _write(directory, "log.txt", log)
    print(f"unified log since {start}: {len(log.splitlines())} lines in log.txt, its last 40:\n" + "\n".join(log.splitlines()[-40:]))
    for pattern in report_dirs:
        for path in sorted(glob.glob(os.path.join(os.path.expanduser(pattern), "*"))):
            try:
                if os.path.getmtime(path) < since - _SLACK_SECONDS:
                    continue
                shutil.copy(path, directory)
                print(f"report since the session began, copied: {path}")
            except OSError as error:
                print(f"report not copied ({error}): {path}")
    print("memory: " + " | ".join(run(["memory_pressure", "-Q"], 20).strip().splitlines()))
    _write(directory, "vm_stat.txt", run(["vm_stat"], 20))
    for row in ours:
        if "com.apple.WebKit." in row:
            pid = row.split()[0]
            out = os.path.join(directory, f"spindump-{pid}.txt")
            result = run(["sudo", "-n", "spindump", pid, "3", "-file", out], 90)
            print(f"spindump of {pid}: {out if os.path.exists(out) else result.strip()}")
    if under_ci:
        # Only on CI's throwaway desktop: on a developer's Mac the screen holds whatever else they have open.
        shot = os.path.join(directory, "screen.png")
        result = run(["screencapture", "-x", shot], 20)
        print(f"screen: {shot if os.path.exists(shot) else result.strip()}")
    return directory
