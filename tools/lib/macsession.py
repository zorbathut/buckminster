"""A desktop host's windows on macOS, through System Events (osascript): found by the host's pid, and closed by pressing their close buttons. Driving another process's windows takes the Accessibility grant (System Settings > Privacy & Security > Accessibility) for whatever runs the tool, and System Events the Automation grant; GitHub's macOS runner holds both for bash and osascript. The windows show on the session's own desktop, which no test owns (matrix.Platform.shared_desktop). The pure parsers are pinned by macsession_test.py."""

import os
import subprocess

# How long one System Events request may take: the runner is slow, and System Events starts on its first request.
_TIMEOUT = 60.0

# What osascript reports when the grants are missing: Apple events to System Events not authorized, and no assistive access.
_NOT_AUTHORIZED = -1743
_NO_ASSISTIVE_ACCESS = -25211
# What System Events reports for a process that isn't (yet, or any longer) among its processes: an answer, not a failure.
_NO_SUCH_PROCESS = (-1719, -1728)

ACCESS_MISSING = "System Events can't drive the host's windows: grant the app that runs the tool (the terminal, or bash) Accessibility in System Settings > Privacy & Security > Accessibility, and System Events in > Automation"


class Refused(RuntimeError):
    """System Events refused a request for want of a grant (ACCESS_MISSING)."""


def error_code(stderr: str) -> int | None:
    """The error number osascript ends a failure's message with ("… (-1719)"), or None when it gives none."""
    text = stderr.strip()
    if not text.endswith(")") or "(" not in text:
        return None
    try:
        return int(text[text.rindex("(") + 1:-1])
    except ValueError:
        return None


def window_count(stdout: str) -> int:
    """The window count a `count windows` request printed."""
    return int(stdout.strip())


def _request(script: str, pid: int) -> str | None:
    """`script` run in the host's process's System Events scope: its output, or None when the process isn't there. Raises Refused without the grants, and RuntimeError on any other failure."""
    return _system_events(f"tell (first process whose unix id is {pid}) to {script}")


def _system_events(script: str) -> str | None:
    completed = subprocess.run(["osascript", "-e", f'tell application "System Events" to {script}'], capture_output=True, text=True, timeout=_TIMEOUT)
    if completed.returncode == 0:
        return completed.stdout
    code = error_code(completed.stderr)
    if code in _NO_SUCH_PROCESS:
        return None
    if code in (_NOT_AUTHORIZED, _NO_ASSISTIVE_ACCESS):
        raise Refused(ACCESS_MISSING)
    raise RuntimeError(f"System Events failed with exit code {completed.returncode}: {completed.stderr.strip()}")


def access_problem() -> str | None:
    """Why System Events can't drive windows here, or None when it can: the windows of whichever app is in front, which only the grants can keep from it."""
    try:
        _system_events("count windows of (first process whose frontmost is true)")
    except Refused as refused:
        return str(refused)
    except subprocess.TimeoutExpired:
        return f"System Events didn't answer within {_TIMEOUT}s, so it can't drive the host's windows"
    return None


class Session:
    """The macOS session for a desktop run (projectsmoke.DesktopSession): the host shows on the session's own desktop, on the machine's GPU."""

    def __init__(self) -> None:
        self.env = dict(os.environ)
        self.where = "the session's desktop"

    def windows(self, pid: int) -> list[str]:
        output = _request("count windows", pid)
        count = 0 if output is None else window_count(output)
        # System Events numbers a process's windows from 1, front to back, so an id holds only while no window of the host comes forward: fine for the single-window projects the smoke runs.
        return [f"{pid}/{index}" for index in range(1, count + 1)]

    def request_close(self, windows: list[str]) -> None:
        # From the back, so closing one doesn't renumber those still to close.
        for window in sorted(windows, key=lambda window: int(window.split("/")[1]), reverse=True):
            pid, index = (int(part) for part in window.split("/"))
            if _request(f'click (first button of window {index} whose subrole is "AXCloseButton")', pid) is None:
                raise RuntimeError(f"the host (pid {pid}) went away before its window {index} could be asked to close")

    def request_quit(self, pid: int) -> None:
        # The app menu's last item, winit's Quit, which sends the same terminate: Cmd+Q does; clicked in the host's own menu bar rather than typed, since a keystroke goes to whichever app is in front.
        if _request("click (last menu item of menu 1 of menu bar item 2 of menu bar 1)", pid) is None:
            raise RuntimeError(f"the host (pid {pid}) went away before it could be asked to quit")
