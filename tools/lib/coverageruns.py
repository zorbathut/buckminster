"""The runs of one test project (src/test-projects/) that count toward the engine's coverage: its desktop executable driven as test-all's smokes drive it, in a window and, where it ends by itself, headless.

A process of its own (`python -m lib.coverageruns <dotnet> <dll> <project-dir> <profiles-dir>`), because coverlet's command-line tool measures an app by wrapping the one command that runs it (tools/coverage.py): it instruments the executable's folder once, and every run of it inside that command adds to the same counts. Wrapping the driver rather than the app leaves the app's output and exit code to the smokes that judge them."""

import dataclasses
import glob
import os
import sys
import tempfile
from collections.abc import Callable

from lib import projectgen
from lib import projectsmoke
from lib import util
from lib import windowlost
from lib import windowsmoke

# The project the scripted smokes know, step by step; any other gets the generic run every project does.
_SCRIPTED = "usergame"
# What every desktop run executes code of, whatever its project.
_HOST_ASSEMBLY = "Buckminster.Host.Desktop"


@dataclasses.dataclass(frozen=True)
class Run:
    name: str
    drive: Callable[[], windowsmoke.Outcome]


def runs(dotnet: str, dll: str, layout: projectgen.Layout) -> list[Run]:
    cwd = util.repo_root()
    modules = list(layout.modules)
    dumps = os.path.join(os.path.dirname(dll), "golden-failures")
    if os.path.basename(layout.project_dir) == _SCRIPTED:
        return [
            Run("windowed", lambda: windowsmoke.run(dotnet, dll, cwd, dumps)),
            Run("window-lost", lambda: windowlost.run(dotnet, dll, cwd, dumps)),
            Run("headless", lambda: projectsmoke.run_headless(dotnet, dll, cwd, modules)),
        ]
    return [Run("windowed", lambda: projectsmoke.run_desktop(dotnet, dll, cwd, os.path.join(os.path.dirname(dll), "project-smoke"), modules, projectsmoke.Ending.CLOSE))]


def _hits() -> dict[str, int]:
    """Where coverlet adds up what every run hit of the desktop host, which each run writes as it exits, by when it was last written: a file of the temp dir named after the assembly, with no extension, unlike the backups beside it."""
    return {path: os.stat(path).st_mtime_ns for path in glob.glob(os.path.join(tempfile.gettempdir(), f"{_HOST_ASSEMBLY}_*")) if not path.endswith((".dll", ".pdb"))}


def main(dotnet: str, dll: str, project_dir: str, profiles: str) -> int:
    layout = projectgen.plan(project_dir, util.repo_root())
    name = os.path.basename(project_dir)
    ok = True
    # For the smokes that give the app none themselves: whoever measures has files of their own.
    with projectsmoke.storage_variables() as storage:
        os.environ.update(storage)
        for run in runs(dotnet, dll, layout):
            directory = os.path.join(profiles, f"{name}-{run.name}")
            # The smokes start the app in this process's environment.
            os.environ["LLVM_PROFILE_FILE"] = os.path.join(directory, "%p-%m.profraw")
            before = _hits()
            print(f"== {name}: {run.name}")
            ok = windowsmoke.report(run.drive) and ok
            # A process that crashes or is killed writes none, and the Rust it reached would read as uncovered.
            if not glob.glob(os.path.join(directory, "*.profraw")):
                print(f"FAIL: {name}'s {run.name} run left no Rust profile, so the Rust it reached can't be counted")
                ok = False
            if _hits() == before:
                print(f"FAIL: {name}'s {run.name} run left no C# coverage of the desktop host, so the C# it reached can't be counted")
                ok = False
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main(*sys.argv[1:]))
