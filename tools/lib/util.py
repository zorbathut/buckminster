"""Shared helpers for tools/ scripts."""

import importlib.util
import os
import subprocess
import sys
from types import ModuleType
from typing import TypeVar

T = TypeVar("T")


class Terminated(SystemExit):
    """The run was cut short by a signal, its own or a child's: whatever its children were writing may be torn, unlike after a step that failed. The build guard keeps the tree marked unfinished for it (tools/lib/buildguard.py)."""


def repo_root() -> str:
    # This file lives in tools/lib/, so the root is three levels up.
    return os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))


# Where the user ran the tool, for the commands that take a path.
INVOCATION_DIR_ENV = "BUCKMINSTER_INVOCATION_DIR"


def invocation_dir() -> str:
    """Where the user ran the tool, which the bootstrap records before it changes directory (bootstrap.execute): what a path they gave is relative to."""
    recorded = os.environ.get(INVOCATION_DIR_ENV)
    if recorded is None:
        raise RuntimeError(f"{INVOCATION_DIR_ENV} is not set -- run this through ./tool.bat, which records the directory it was invoked from")
    return recorded


def command_names() -> list[str]:
    """Every tool.bat command: each tools/*.py is one, since support code lives in tools/lib/."""
    return sorted(name[:-3] for name in os.listdir(os.path.join(repo_root(), "tools")) if name.endswith(".py"))


def load_command(command: str) -> ModuleType:
    """The module of tools/<command>.py, loaded under a name of its own, for what a command declares (its NEEDS, its CLI)."""
    path = os.path.join(repo_root(), "tools", f"{command}.py")
    spec = importlib.util.spec_from_file_location(f"buckminster_command_{command.replace('-', '_')}", path)
    if spec is None or spec.loader is None:
        raise RuntimeError(f"can't load {path} as a module")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


class GitError(Exception):
    """git failed to list a tree's files: no git, or a tree without git metadata (an extracted archive)."""


def is_under(path: str, root: str) -> bool:
    """Whether `path` is `root` or lies inside it, links resolved and, on Windows, whatever the letter case. Not by os.path.commonpath, which raises for paths on two drives, as Windows checkouts and per-user installs often are."""
    # Known limit: normcase leaves a path as it is on macOS, whose volumes mostly ignore case, so there a path typed in another case than the folder's own isn't recognized.
    path, root = (os.path.normcase(os.path.realpath(each)) for each in (path, root))
    return path == root or path.startswith(root.rstrip(os.path.sep) + os.path.sep)


def git_ls_files(tree: str, args: list[str]) -> list[str]:
    """The paths `git ls-files <args>` lists in tree, relative to it and '/'-separated, in git's order. Every tool lists files through here (tools/lib/conventions.py refuses a direct call): NUL-separated, so a path with spaces or one git would quote comes through whole, and decoded as file names are (os.fsdecode), not in the locale's encoding, which is cp1252 on Windows where git writes UTF-8."""
    try:
        result = subprocess.run(["git", "ls-files", "-z", *args], cwd=tree, capture_output=True)
    except FileNotFoundError as error:
        raise GitError("git isn't installed; install it") from error
    if result.returncode != 0:
        raise GitError(f"git ls-files {' '.join(args)} failed in {tree} (exit {result.returncode}): {os.fsdecode(result.stderr).strip()}")
    return [os.fsdecode(path) for path in result.stdout.split(b"\0") if path]


def platformswitch(linux: T, windows: T, mac: T) -> T:
    if sys.platform.startswith("linux"):
        return linux
    elif sys.platform.startswith("win32"):
        return windows
    elif sys.platform.startswith("darwin"):
        return mac
    else:
        raise RuntimeError(f"Unidentified OS: {sys.platform}")


def run_console_text(command: list[str], cwd: str | None = None, env: dict[str, str] | None = None, timeout: float | None = None) -> subprocess.CompletedProcess[str]:
    """Runs `command` and captures its output as text, for output that only a message or a verdict reads. On Windows, cmd, taskkill, the dotnet CLI, dxc and C# hosts write the console's code page, which UTF-8 mode refuses to decode (ARCHITECTURE.md "Build tooling"), so whatever isn't UTF-8 reads as replacement characters rather than failing the command."""
    return subprocess.run(command, cwd=cwd, env=env, capture_output=True, encoding="utf-8", errors="replace", timeout=timeout)


def run(command: list[str], check: bool = True, cwd: str | None = None, env: dict[str, str] | None = None) -> int:
    """Run a command, echoing it first. With check, a failure prints the exit code and exits the process with it: tool scripts have nothing useful to do past a failed step, and the command has already printed its own error."""
    print("Executing: " + " ".join(command))
    result = subprocess.run(command, cwd=cwd, env=env)
    if result.returncode < 0:
        # Killed by a signal (the OOM killer, a kill -9) rather than failing: it may have died mid-write.
        print(f"Command killed by signal {-result.returncode}: " + " ".join(command))
        raise Terminated(128 - result.returncode)
    if check and result.returncode != 0:
        print(f"Command failed with exit code {result.returncode}: " + " ".join(command))
        sys.exit(result.returncode)
    return result.returncode
