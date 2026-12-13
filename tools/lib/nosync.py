"""The no-sync shim (nosync/nosync.c) that every browser the drivers start on Linux runs with preloaded (ARCHITECTURE.md "Browser starts" says why): built from its committed source by provisioning, with the C compiler Rust's linking already needs, into an install root as an artifact is (provision.resolve_artifact: either root found, a new build where the session says installs go, under the root's lock), keyed by the source and the compile command, so worktrees share one build and an edited source or command builds anew. No system package, so a machine needs nothing installed for it. Linux only: Windows has no preload, and macOS blocks DYLD_INSERT_LIBRARIES for the signed browsers."""

import hashlib
import os
import subprocess
import sys
import tempfile

from lib import provision
from lib import util

SOURCE = os.path.join(os.path.dirname(os.path.abspath(__file__)), "nosync", "nosync.c")
# Its file name, which require_mapped looks for in a browser's mapped libraries.
LIBRARY_NAME = "libbuckminster-nosync.so"
# The compile, less the compiler and the paths. Warnings don't fail it: a newer compiler's new default warning must not cost a machine its browser rows (nosync_test holds the source to -Werror).
_FLAGS = ("-shared", "-fPIC", "-O2", "-Wall")


def _key() -> str:
    with open(SOURCE, "rb") as handle:
        source = handle.read()
    return hashlib.sha256(source + "\0".join(_FLAGS).encode()).hexdigest()[:16]


def _path(root: str) -> str:
    return os.path.join(root, "nosync", _key(), LIBRARY_NAME)


def find(repo: str) -> str | None:
    """The built shim for the source and command as they stand, in the local or the user-wide install root, or None when provisioning hasn't built it."""
    return next((path for path in (_path(root) for root in (provision.local_root(repo), provision.user_cache_root())) if os.path.isfile(path)), None)


def ensure(session: provision.Session, compiler: str | None) -> str:
    """The shim's path, built first when neither root has it: with `compiler` (toolchains' C compiler, None when there is none), into a temporary file renamed into place under the root's lock. Raises provision.Abort when it can't be built."""
    found = find(session.repo)
    if found is not None:
        return found
    if compiler is None:
        raise provision.Abort("building the browsers' no-sync shim needs a C compiler, which the browsers' provisioning should have installed")
    root = provision.user_cache_root() if session.installs_user_wide() else provision.local_root(session.repo)
    path = _path(root)
    with session.lock(root):
        # Another run may have built it while this one waited on the lock.
        if os.path.isfile(path):
            return path
        os.makedirs(os.path.dirname(path), exist_ok=True)
        handle, temporary = tempfile.mkstemp(prefix=LIBRARY_NAME + ".", dir=os.path.dirname(path))
        os.close(handle)
        try:
            completed = subprocess.run([compiler, *_FLAGS, "-o", temporary, SOURCE], capture_output=True, text=True)
            if completed.returncode != 0:
                raise provision.Abort(f"building the browsers' no-sync shim ({SOURCE}) with {compiler} failed: {completed.stderr.strip()}")
            os.replace(temporary, path)
        finally:
            if os.path.exists(temporary):
                os.remove(temporary)
    return path


def preload_env(env: dict[str, str]) -> dict[str, str]:
    """`env` for starting a browser: on Linux, with the shim preloaded after whatever the caller's LD_PRELOAD already holds. Every browser the drivers start goes through here, and its driver checks it took (require_mapped)."""
    if not sys.platform.startswith("linux"):
        return env
    library = find(util.repo_root())
    if library is None:
        raise RuntimeError(f"the browsers' no-sync shim isn't built for {SOURCE} as it stands; provisioning builds it (toolchains.Need.CHROME and FIREFOX), so run through ./tool.bat")
    preloads = env.get("LD_PRELOAD", "")
    return {**env, "LD_PRELOAD": f"{preloads}:{library}" if preloads else library}


def mapped_problem(maps: str) -> str | None:
    """Why a process's /proc/<pid>/maps shows no shim, or None when it's mapped."""
    if not any(line.endswith("/" + LIBRARY_NAME) for line in maps.splitlines()):
        return "the browser runs without the no-sync shim preload_env gave it: the loader drops a preload it can't load (a setuid or sandboxed launcher, such as a snap's or a flatpak's, drops every one; a library for another architecture, or a damaged build) and says so only on the browser's stderr. Use the browser the tool provisions rather than a system one"
    return None


def require_mapped(pid: int) -> None:
    """Refuses a browser running without the shim, on Linux: the loader drops a failed preload without failing the start, which would leave the browser waiting on its fsyncs again with nothing to say so. Called once the browser has answered, so the loader is long done."""
    problem = preload_report(pid)
    if problem is not None:
        raise RuntimeError(problem)


def preload_report(pid: int) -> str | None:
    """mapped_problem for a running process, or None (also off Linux, and when the process is gone): for a start that failed, whose own error may be the stall a missing shim brings back."""
    if not sys.platform.startswith("linux"):
        return None
    try:
        with open(f"/proc/{pid}/maps", encoding="utf-8", errors="replace") as handle:
            maps = handle.read()
    except FileNotFoundError:
        return None
    # An exited process not yet reaped maps nothing, which says nothing about its preload.
    return mapped_problem(maps) if maps else None
