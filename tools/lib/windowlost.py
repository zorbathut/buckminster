"""The window-lost smoke: the windowed demo on an owned Xvfb with lavapipe, its window destroyed from outside (another X client's XDestroyWindow) once it has presented a frame. The engine must end the run through the game's close path, cleanly, as for a close request."""

import os
import subprocess
import tempfile

from lib import desktopsmoke
from lib import timing
from lib import windowsmoke
from lib import xsession

# The demo's close handler logs this before it destroys its window and quits; seeing it proves the run ended through the close path rather than some other exit.
CLOSE_LINE = "ModuleDemoWindowed: close requested"

_EXIT_TIMEOUT = 30.0


def judge(returncode: int, stdout: str, stderr: str) -> list[str]:
    """Why a run that ended by itself failed, or an empty list."""
    reasons = desktopsmoke.returncode_reasons(returncode)
    if not any(CLOSE_LINE in line for line in stdout.splitlines()):
        reasons.append(f"the demo never logged '{CLOSE_LINE}': the lost window didn't reach its close handler")
    return reasons + desktopsmoke.sentinel_reasons(stdout, 0) + desktopsmoke.stderr_reasons(stderr)


@timing.timed_judged("window-lost")
def run(dotnet: str, host_dll: str, cwd: str, dump_dir: str) -> windowsmoke.Outcome:
    """Runs the windowed demo, destroys its window from outside once it shows a frame (a failed wait dumps its last screenshot into `dump_dir`), and judges the exit. Raises RuntimeError when Xvfb fails to start."""
    missing = xsession.missing([*xsession.PREREQUISITES, xsession.LAVAPIPE])
    if missing:
        return windowsmoke.Outcome("", "", missing)
    with tempfile.TemporaryDirectory() as scratch, xsession.xvfb(os.path.join(scratch, "xvfb.log"), xsession.SCREEN) as display:
        env = xsession.host_env(display, windowsmoke.DESKTOP_SCALE)
        stdout_path = os.path.join(scratch, "stdout")
        stderr_path = os.path.join(scratch, "stderr")
        print(f"Executing on {display} with {env['VK_DRIVER_FILES']}: {dotnet} {host_dll}")
        with open(stdout_path, "w") as stdout_file, open(stderr_path, "w") as stderr_file:
            host = subprocess.Popen([dotnet, host_dll], cwd=cwd, env=env, stdout=stdout_file, stderr=stderr_file)
        try:
            broke_off: str | None = None
            try:
                wid = windowsmoke.find_demo_window(env)
                # A presented frame, so a configured surface is live when the window dies.
                windowsmoke.await_shot(wid, windowsmoke.DEMO_SIZE, env, dump_dir, "lost-first-frame")
                # XDestroyWindow from this client, not a close request.
                windowsmoke.xdotool(["windowclose", wid], env)
            except windowsmoke.StepFailed as error:
                broke_off = str(error)
            if broke_off is None:
                try:
                    host.wait(timeout=_EXIT_TIMEOUT)
                except subprocess.TimeoutExpired:
                    broke_off = f"the desktop host was still running {_EXIT_TIMEOUT}s after its window was destroyed"
        finally:
            if host.poll() is None:
                host.kill()
                host.wait()
        with open(stdout_path, encoding="utf-8", errors="replace") as stdout_file, open(stderr_path, encoding="utf-8", errors="replace") as stderr_file:
            stdout = stdout_file.read()
            stderr = stderr_file.read()
        if broke_off is not None:
            return windowsmoke.Outcome(stdout, stderr, [broke_off])
        return windowsmoke.Outcome(stdout, stderr, judge(host.returncode, stdout, stderr))
