"""The desktop host's run verdicts, separate from running the host so the tools tests can pin them: the pieces every desktop smoke judges a run by (its exit code, its exit sentinel, its stderr), and the demo usergame's headless smoke's verdict built from them."""

import re

# The line HostDesktop.Run prints on a clean exit, with the ticks the run took.
_SENTINEL_PATTERN = re.compile(r"BUCKMINSTER-EXIT ticks=(\d+)")
# The demo usergame's headless composition runs exactly this many ticks.
_DEMO_TICKS = 100
SENTINEL = f"BUCKMINSTER-EXIT ticks={_DEMO_TICKS}"


def returncode_reasons(returncode: int) -> list[str]:
    """Why the host's exit code fails a smoke, or an empty list for 0."""
    return [] if returncode == 0 else [f"the desktop host exited with code {returncode}"]


def sentinel_ticks(stdout: str) -> int | None:
    """The tick count of the host's exact exit sentinel line in `stdout`, or None when it never printed one."""
    for line in stdout.splitlines():
        if match := _SENTINEL_PATTERN.fullmatch(line):
            return int(match.group(1))
    return None


def sentinel_reasons(stdout: str, min_ticks: int) -> list[str]:
    """Why the host's exit sentinel fails a smoke that wants at least `min_ticks` ticks, or an empty list."""
    ticks = sentinel_ticks(stdout)
    if ticks is None:
        return ["the desktop host never printed a 'BUCKMINSTER-EXIT ticks=N' sentinel line, so it never reached a clean shutdown"]
    if ticks < min_ticks:
        return [f"the desktop host exited after {ticks} ticks, short of the {min_ticks} the smoke requires"]
    return []


# The line Metal writes to stderr, through NSLog, whenever its API validation is on (MTL_DEBUG_LAYER, GPU validation on macOS: lib/gpuvalidation.py): a notice that validation runs, not a finding.
_METAL_VALIDATION_NOTICE = re.compile(r"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d+ \S+\[\d+:\d+\] Metal API Validation Enabled$")


def stderr_reasons(stderr: str) -> list[str]:
    """Why the host's stderr fails a smoke, or an empty list when it wrote nothing there but Metal's notice that its validation is on. The host echoes Warn and Error records to stderr (HostDesktop.Run's LogStderrLevelMax), so stderr is a smoke's logged-errors check."""
    findings = [line for line in stderr.splitlines() if not _METAL_VALIDATION_NOTICE.match(line)]
    return ["the desktop host wrote to stderr (host stderr above): a Warn or Error record, or a dependency's own complaint; a clean run writes nothing there"] if any(findings) else []


def judge(returncode: int, stdout: str, stderr: str) -> list[str]:
    """Why the demo usergame's headless smoke failed, or an empty list for a pass. Exit 0 alone is not a pass: the exact sentinel line proves the demo ran its 100 ticks."""
    reasons = returncode_reasons(returncode)
    if sentinel_ticks(stdout) != _DEMO_TICKS:
        reasons.append(f"the desktop host never printed the exact '{SENTINEL}' sentinel line; exit 0 without the demo provably running is not a pass")
    return reasons + stderr_reasons(stderr)
