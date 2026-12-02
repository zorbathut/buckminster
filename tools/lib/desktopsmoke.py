"""The desktop demo smoke's verdict, separate from running the host so the tools tests can pin it."""

SENTINEL = "BUCKMINSTER-EXIT ticks=100"


def judge(returncode: int, stdout: str, stderr: str) -> list[str]:
    """Why the smoke failed, or an empty list for a pass. Exit 0 alone is not a pass: the sentinel line proves the demo ran. Any stderr fails it too: the host echoes Warn and Error records there (HostDesktop.Run's LogStderrLevelMax), so stderr is the smoke's logged-errors check."""
    reasons: list[str] = []
    if returncode != 0:
        reasons.append(f"the desktop host exited with code {returncode}")
    if SENTINEL not in stdout.splitlines():
        reasons.append(f"the desktop host never printed the exact '{SENTINEL}' sentinel line; exit 0 without the demo provably running is not a pass")
    if stderr:
        reasons.append("the desktop host wrote to stderr (host stderr above): a Warn or Error record, or a dependency's own complaint; a clean run writes nothing there")
    return reasons
