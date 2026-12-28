"""Draft text waiting for the owner's words, marked `[PLACEHOLDER-COPY: …]` (CLAUDE.md "Interaction Guidelines"), and whose it is: what `./tool.bat placeholders` lists, and an export of one of this repository's own projects refuses.

It reads the source rather than what an export wrote: the source gives a line to go and fix, and compiled output can hide text (UTF-16 in an assembly, compression)."""

import dataclasses
import os

from lib import projectgen
from lib import util

# The marker, matched without its brackets and colon, so one missing either is still found; any other spelling isn't. Put together here, so the scan doesn't find itself.
TOKEN = "PLACEHOLDER" + "-COPY"
# The marker with nothing written in it, which is how prose names it.
MENTION = f"[{TOKEN}: …]"


@dataclasses.dataclass(frozen=True)
class Placeholder:
    # Relative to the engine's root and '/'-separated.
    path: str
    line: int
    text: str

    def __str__(self) -> str:
        return f"{self.path}:{self.line}: {self.text}"


def find_all(engine_root: str) -> list[Placeholder]:
    """Every placeholder in the engine and in the projects it tracks, by path and line. Raises util.GitError when git can't list the files."""
    return _find(engine_root, _own_projects(engine_root))


def find_for_project(engine_root: str, project_dir: str) -> list[Placeholder]:
    """What an export of `project_dir` answers for: the engine's placeholders and its own when it's one of the engine repository's projects, and nothing when it's anyone else's, whose text is their business and who can't write the engine's. Raises util.GitError as find_all does."""
    # An engine that isn't itself a checkout (an unpacked archive, a copy inside someone's own repository) is not where its projects are worked on.
    if not os.path.exists(os.path.join(engine_root, ".git")):
        return []
    project_file = os.path.join(project_dir, projectgen.PROJECT_FILE)
    if not os.path.isfile(project_file):
        return []
    # samefile, so a link to the project or another spelling of its path (Windows, macOS) is still the project.
    own = [project for project in _own_projects(engine_root) if os.path.samefile(project_file, os.path.join(engine_root, project, projectgen.PROJECT_FILE))]
    return _find(engine_root, own) if own else []


def _project_dirs(engine_root: str, args: list[str]) -> list[str]:
    files = util.git_ls_files(engine_root, [*args, "--", f":(glob)**/{projectgen.PROJECT_FILE}"])
    return sorted({os.path.dirname(path) for path in files if os.path.isfile(os.path.join(engine_root, path))})


def _own_projects(engine_root: str) -> list[str]:
    """The projects of the engine's repository, relative to its root: those its git tracks, since someone may keep their own game, untracked, inside their clone."""
    return _project_dirs(engine_root, ["--cached"])


def _find(engine_root: str, projects: list[str]) -> list[Placeholder]:
    """The placeholders outside every project, and in `projects`."""
    everything = ["--cached", "--others", "--exclude-standard"]
    skipped = tuple(f"{project}/" for project in _project_dirs(engine_root, everything) if project not in projects)
    found: list[Placeholder] = []
    for path in sorted(set(util.git_ls_files(engine_root, everything))):
        absolute = os.path.join(engine_root, path)
        # git still lists a file deleted but not yet staged as such.
        if path.startswith(skipped) or not os.path.isfile(absolute):
            continue
        with open(absolute, "rb") as handle:
            content = handle.read()
        if TOKEN.encode() not in content:
            continue
        for number, line in enumerate(content.decode("utf-8", "replace").split("\n"), start=1):
            if TOKEN in line.replace(MENTION, ""):
                found.append(Placeholder(path, number, line.strip()))
    return found
