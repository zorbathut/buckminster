"""The build guard: a tool run that dies partway (a crash, SIGKILL, a cancelled remote job, Ctrl-C) leaves outputs the producers' own up-to-date checks would trust, so the next run that writes outputs in the tree clears the ones that can't be trusted first. ARCHITECTURE.md "Killed builds" has the model; this module is its one home.

A guarded run holds the tree's lock (.build-state/lock) and an `unfinished` marker for as long as it writes outputs, and removes the marker only after a normal end, a failed build included, once its writes are on disk. A marker found at the start of a run therefore means the last one died. What gets cleared depends on how: a killed process within one boot leaves cargo's outputs sound (fingerprints follow outputs, rustc's incremental sessions rename into place) but not MSBuild's, which trusts a truncated obj/*.dll newer than its inputs; a crash (a different boot) can zero any file whose metadata reached disk, so everything goes."""

import contextlib
import ctypes
import dataclasses
import enum
import json
import os
import shutil
import subprocess
import sys
import time
from collections.abc import Callable, Generator
from typing import cast

from lib import cargodirs
from lib import featuregen
from lib import ffigen
from lib import filelock
from lib import patchedcrates
from lib import projectgen
from lib import shadergen
from lib import timingrecord
from lib import util
from lib import wasmnative

STATE_DIR = ".build-state"
_LOCK = "lock"
# Beside the lock rather than in it: msvcrt's lock keeps other processes from reading the locked byte.
_HOLDER = "holder"
_MARKER = "unfinished"
# Left by a nested run that was cut short, so the outer run, whose own end looks normal, keeps the marker.
_TORN = "torn"
# Set to the guarded tree while a guard holds it, so the tool runs it starts (test.py's check, test-all's row children) run inside it instead of waiting on it.
ENV_TOKEN = "BUCKMINSTER_BUILD_GUARD"
# Windows has no boot id; its boot time, now minus the uptime, wanders with clock adjustments.
_BOOT_TIME_TOLERANCE_SECONDS = 60.0


class Scope(enum.Enum):
    """What of a tool command runs under the guard; every tools/*.py declares one as BUILD_GUARD (a meta-test checks)."""

    # The whole command writes outputs (or can't tell its writing apart from the rest).
    WHOLE = "whole"
    # Some phases write outputs and others don't (running a game, serving a page), and only the writing ones hold the tree.
    PHASES = "phases"
    # It writes no build outputs in the tree.
    NONE = "none"


class GuardError(Exception):
    """A recovery that can't proceed without the user: the message says what to do."""


@dataclasses.dataclass(frozen=True)
class Root:
    """An output directory recovery may delete, and why it's in the set."""

    path: str
    why: str


@dataclasses.dataclass(frozen=True)
class Platform:
    """What the guard asks of the machine, swappable in tests."""

    boot: Callable[[], str | float]
    # Flushes everything written under these existing absolute paths to disk.
    sync: Callable[[list[str]], None]
    # Flushes everything on every filesystem, for a build dir whose path can't be worked out.
    sync_all: Callable[[], None]


@dataclasses.dataclass(frozen=True)
class BuildDir:
    """The workspace's cargo build dir as cargo reports it (cargodirs.resolve_build_dir): path None when none is configured, or when problem says why cargo couldn't report it."""

    path: str | None
    problem: str | None


@dataclasses.dataclass(frozen=True)
class CargoQueries:
    """What the guard asks cargo, swappable in tests. Asked only when needed: resolve once the guard knows it's the outermost run, probe only when a crash recovery would delete the build dir."""

    resolve: Callable[[], BuildDir]
    # The build dirs the same config gives two throwaway workspaces (cargodirs.probe_build_dirs).
    probe: Callable[[], tuple[str, str]]
    # The build dirs of trybuild's workspaces outside the target dir (cargodirs.trybuild_build_dirs).
    trybuild: Callable[[], list[str]]


def _linux_boot() -> str:
    with open("/proc/sys/kernel/random/boot_id", encoding="ascii") as handle:
        return handle.read().strip()


def _windows_boot() -> float:
    if sys.platform != "win32":
        raise RuntimeError("the Windows boot time is only read on Windows")
    tick_count = ctypes.windll.kernel32.GetTickCount64
    tick_count.restype = ctypes.c_uint64
    # The tick count includes sleep and hibernation, so this holds across them.
    return time.time() - tick_count() / 1000.0


def _mac_boot() -> str:
    # The per-boot id, where kern.boottime moves when the wall clock steps.
    return subprocess.run(["sysctl", "-n", "kern.bootsessionuuid"], capture_output=True, text=True, check=True).stdout.strip()


def _linux_sync(paths: list[str]) -> None:
    """syncfs on each filesystem holding one of the paths (or, for a path that doesn't exist, its nearest existing ancestor): only those filesystems, where sync() would flush every disk."""
    libc = ctypes.CDLL(None, use_errno=True)
    devices: set[int] = set()
    for path in paths:
        if not os.path.isabs(path):
            raise RuntimeError(f"syncing {path!r}: the guard syncs absolute paths only")
        while not os.path.exists(path):
            # The nearest existing ancestor is on the same filesystem; a filesystem root always exists, so this ends.
            path = os.path.dirname(path)
        device = os.stat(path).st_dev
        if device in devices:
            continue
        devices.add(device)
        fd = os.open(path, os.O_RDONLY)
        try:
            if libc.syncfs(fd) != 0:
                error = ctypes.get_errno()
                raise OSError(error, f"syncfs on {path} failed: {os.strerror(error)}")
        finally:
            os.close(fd)


def _linux_sync_all() -> None:
    if sys.platform == "win32":
        raise RuntimeError("sync() isn't available on Windows")
    os.sync()


def _windows_sync(paths: list[str]) -> None:
    # Accepted limitation (ARCHITECTURE.md "Killed builds"): no unprivileged volume flush, and flushing every output file would walk them all at every finish. A killed process is still caught; a crash shortly after a finished build may not be.
    pass


def _windows_sync_all() -> None:
    # The same accepted limitation as _windows_sync.
    pass


def _mac_sync(paths: list[str]) -> None:
    _linux_sync_all()


def current_platform() -> Platform:
    if sys.platform.startswith("linux"):
        return Platform(boot=_linux_boot, sync=_linux_sync, sync_all=_linux_sync_all)
    if sys.platform == "win32":
        return Platform(boot=_windows_boot, sync=_windows_sync, sync_all=_windows_sync_all)
    if sys.platform == "darwin":
        return Platform(boot=_mac_boot, sync=_mac_sync, sync_all=_linux_sync_all)
    raise RuntimeError(f"Unidentified OS: {sys.platform}")


def same_boot(recorded: object, current: str | float) -> bool:
    if isinstance(current, float):
        # on purpose: a tolerance band, both ends count.
        return isinstance(recorded, (int, float)) and abs(float(recorded) - current) <= _BOOT_TIME_TOLERANCE_SECONDS
    return recorded == current


def _csproj_roots(directory: str, why: str) -> list[Root]:
    return [Root(os.path.join(directory, name), why) for name in ("obj", "bin")]


def _project_roots(project_dir: str) -> list[Root]:
    """A Buckminster project's outputs: its generated dir (glue, executable projects and their builds, shaders, publishes), and its own csprojs' obj/ and bin/, found as projectgen.plan finds them."""
    roots = [Root(os.path.join(project_dir, projectgen.GENERATED_DIR), "a project's generated build glue and its builds")]
    for csproj in sorted(projectgen.project_csprojs(project_dir)):
        roots.extend(_csproj_roots(os.path.dirname(csproj), "MSBuild's outputs, which it trusts by timestamp"))
    return roots


def _tree_csprojs(tree: str) -> list[str]:
    """The tree's csprojs, tracked or not yet added, but not ignored ones (the generated executable projects, under their project's own root)."""
    return sorted(os.path.join(tree, *path.split("/")) for path in util.git_ls_files(tree, ["--cached", "--others", "--exclude-standard", "--", "*.csproj"]))


def output_roots(tree: str, projects: list[str], crashed: bool, build_dir: str | None, trybuild_build_dirs: list[str]) -> list[Root]:
    """What recovery deletes after a dead run: always every MSBuild output and everything generated around it, and after a crash the cargo outputs too. projects are the external project dirs the dead run built; the engine's own come from projectgen.discover. build_dir is the workspace's cargo build dir and trybuild_build_dirs those of trybuild's workspaces, as cargo reports them (CargoQueries). Sorted and without duplicates."""
    roots: list[Root] = []
    for csproj in _tree_csprojs(tree):
        roots.extend(_csproj_roots(os.path.dirname(csproj), "MSBuild's outputs, which it trusts by timestamp"))
    roots.append(Root(wasmnative.tool_publish_root(tree), "the tool's own web publishes, MSBuild output under src/target"))
    for project_dir in [*projectgen.discover(tree), *projects]:
        roots.extend(_project_roots(project_dir))
    roots.extend(Root(path, "FFI codegen output") for path in ffigen.output_dirs(tree))
    roots.extend(Root(path, "experimental-feature codegen output") for path in featuregen.output_dirs(tree))
    roots.extend(Root(shader_tree.out_dir, "shader codegen output, trusted by its stamp") for shader_tree in shadergen.discover_engine(tree))
    if crashed:
        roots.append(Root(cargodirs.target_dir(tree), "cargo's outputs, which a crash can zero behind fingerprints that reached disk"))
        if build_dir is not None:
            roots.append(Root(build_dir, "cargo's intermediates (build.build-dir)"))
            roots.extend(Root(cargodirs.separate_build_dir(build_dir, name), "a separate build's cargo intermediates") for name in cargodirs.SEPARATE)
        roots.extend(Root(path, "the cargo intermediates of a trybuild workspace in the target dir") for path in trybuild_build_dirs)
    unique: dict[str, Root] = {}
    for root in roots:
        unique.setdefault(os.path.normcase(os.path.abspath(root.path)), root)
    return [unique[key] for key in sorted(unique)]


# test-all's export rows' folders (test-all's _export_out). Not recovered, since an export refuses a folder recovery deletes; each row clears its own before exporting, and the rows reading one need it in the same run, so nothing torn or stale is ever read.
TEST_EXPORTS = ".test-exports"
# Ignored paths in the tree that aren't build outputs, so recovery never deletes them: the toolchains and the tools' venv and caches (each with its own owner), the cargo config pointing at the patched crates (rewritten by every tool run), the remote worker's caches, this module's own state, the history of test-all's timing records, IDE and user settings, and test scratch that each run of its tests rewrites whole: trybuild's (the ffi-macros tests) and test-all's exports (its export rows).
NOT_OUTPUTS = (".tools", "/".join(patchedcrates.CONFIG_RELATIVE), ".ilmarinen-cache", STATE_DIR, timingrecord.HISTORY_DIR, ".idea", ".vs", "tools/lib/.venv", "tools/lib/.pytest_cache", "src/ffi-macros/wip", TEST_EXPORTS)
# Directories of these names, anywhere: Python's caches, and Claude Code's own files (settings, worktrees, and session state such as a scheduled task's lock, which it adds to .git/info/exclude itself), where none of this tree's producers write.
NOT_OUTPUT_NAMES = ("__pycache__", ".claude")
NOT_OUTPUT_SUFFIXES = (".csproj.user", ".DotSettings.user", ".pyc")


def _under(path: str, root: str) -> bool:
    """Of git's paths, '/'-separated and relative to the tree; util.is_under is for paths on disk."""
    return path == root or path.startswith(root.rstrip("/") + "/")


def uncovered_outputs(tree: str) -> list[str]:
    """The ignored paths in the tree that neither lie under a recovery root nor are declared not to be outputs: what a producer wrote without registering where (output_roots). A path that only holds roots (src/core/cs/Ffi/, holding the generated dir) is covered.

    The remote worker (build/worker.py find_uncovered) calls this from any commit's tree, with the test image's bare python3 before provisioning, to clear what other branches' runs left behind: so this module and everything it imports stay stdlib only and print nothing, and this keeps its name, its one argument and its answer of '/'-separated paths relative to the tree. build/test_remote_test.py runs it that way against this tree."""
    listed = util.git_ls_files(tree, ["--others", "--ignored", "--exclude-standard", "--directory"])
    roots = [os.path.relpath(root.path, tree).replace(os.sep, "/") for root in output_roots(tree, [], crashed=True, build_dir=None, trybuild_build_dirs=[])]
    uncovered: list[str] = []
    for entry in sorted(listed):
        path = entry.rstrip("/")
        if any(_under(path, root) or _under(root, path) for root in roots):
            continue
        if any(_under(path, name) for name in NOT_OUTPUTS) or any(part in NOT_OUTPUT_NAMES for part in path.split("/")) or ("/" + path).endswith(NOT_OUTPUT_SUFFIXES):
            continue
        # A directory's contents are listed after it; the directory alone says it.
        if any(_under(path, reported.rstrip("/")) for reported in uncovered):
            continue
        uncovered.append(entry)
    return uncovered


def check_build_dir(tree: str, build_dir: str, probes: tuple[str, str]) -> None:
    """Refuses a cargo build dir that isn't this workspace's own: one other workspaces share would lose their caches too, and may be mid-build. Own means the config gives each workspace a dir of its own, which probes, the dirs it gives two throwaway workspaces (cargodirs.probe_build_dirs), tell: they differ under {workspace-path-hash} or {workspace-root}, and agree under a literal path or a template climbing out of the workspace."""
    workspace = cargodirs.workspace_root(tree)
    if _same_dir(build_dir, workspace) or util.is_under(tree, build_dir):
        raise GuardError(f"cargo's build.build-dir, {build_dir}, is or holds this workspace's sources, so recovery won't delete it. Point build.build-dir elsewhere, then delete {os.path.join(tree, STATE_DIR, _MARKER)} and rerun.")
    if os.path.normcase(probes[0]) == os.path.normcase(probes[1]):
        raise GuardError(f"cargo's build.build-dir, {build_dir}, isn't this workspace's own (cargo's config gives other workspaces the same dir, {probes[0]}), so recovery won't delete it: other workspaces may share it, and a crash may have torn their files in it too. Give each workspace its own with {{workspace-path-hash}} in build.build-dir, delete the intermediates in it by hand, then delete {os.path.join(tree, STATE_DIR, _MARKER)} and rerun.")


def _fsync_dir(directory: str) -> None:
    if sys.platform == "win32":
        # Windows can't open a directory to flush it; the accepted limitation above.
        return
    fd = os.open(directory, os.O_RDONLY)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)


def _write_durably(path: str, content: str) -> None:
    """Replaces path's content so that a crash leaves either the old or the new file, never a torn one."""
    partial = path + ".partial"
    with open(partial, "w", encoding="utf-8") as handle:
        handle.write(content)
        handle.flush()
        os.fsync(handle.fileno())
    os.replace(partial, path)
    _fsync_dir(os.path.dirname(path))


def _read_marker(path: str) -> dict[str, object] | None:
    """The marker's record, or None when the marker is there but torn (written by no version of this module, or zeroed by a crash), which recovery treats as a crash."""
    with open(path, encoding="utf-8", errors="replace") as handle:
        text = handle.read()
    try:
        record: object = json.loads(text)
    except json.JSONDecodeError:
        return None
    if not isinstance(record, dict):
        return None
    return {str(key): value for key, value in record.items()}  # pyright: ignore[reportUnknownVariableType, reportUnknownArgumentType]


def _projects(record: dict[str, object] | None) -> list[str]:
    """The external projects a marker records."""
    listed = record.get("projects") if record is not None else None
    if not isinstance(listed, list):
        return []
    return [str(path) for path in cast(list[object], listed)]


def _refuse_tracked(tree: str, roots: list[Root]) -> None:
    """Refuses to delete a root holding a tracked file (one force-added under a bin/, say): recovery deletes outputs, never sources."""
    inside = [os.path.relpath(root.path, tree) for root in roots if util.is_under(root.path, tree)]
    if not inside:
        return
    tracked = sorted(util.git_ls_files(tree, ["--", *inside]))
    if tracked:
        raise GuardError(f"recovery would delete tracked files, {', '.join(tracked[:5])}{' and more' if len(tracked) > 5 else ''}, which an output directory shouldn't hold. Move them out of it (or untrack them), then rerun.")


def _recover(tree: str, marker: str, platform: Platform, build_dir: BuildDir, cargo: CargoQueries) -> None:
    record = _read_marker(marker)
    if record is None:
        crashed = True
        command = "unknown (its marker is unreadable)"
        projects: list[str] = []
    else:
        crashed = not same_boot(record.get("boot"), platform.boot())
        command = str(record.get("command"))
        projects = _projects(record)
    resolved = None
    trybuild_dirs: list[str] = []
    if crashed:
        if build_dir.problem is not None:
            raise GuardError(f"{build_dir.problem}, so recovery from a crash can't find cargo's build dir to clear it. Fix that and rerun, or delete this workspace's intermediates in it by hand, then delete {marker} and rerun.")
        resolved = build_dir.path
        if resolved is not None:
            try:
                probes = cargo.probe()
                trybuild_dirs = cargo.trybuild()
            except cargodirs.MetadataError as error:
                raise GuardError(f"{error}, so recovery from a crash can't tell whether cargo's build.build-dir, {resolved}, is this workspace's own, or find trybuild's. Fix that and rerun, or delete this workspace's intermediates in it by hand, then delete {marker} and rerun.") from error
            for path in [resolved, *trybuild_dirs]:
                check_build_dir(tree, path, probes)
    roots = output_roots(tree, projects, crashed, resolved, trybuild_dirs)
    _refuse_tracked(tree, roots)
    how = "the machine went down during it" if crashed else "it was killed or interrupted"
    print(f"The last tool run in this tree ({command}) didn't finish: {how}. Deleting the outputs it may have left half-written:")
    for root in roots:
        # A root the dead run never created (or an external project since removed) has nothing to clear.
        if os.path.lexists(root.path):
            print(f"  {root.path} ({root.why})")
            try:
                shutil.rmtree(root.path)
            except OSError as error:
                raise GuardError(f"couldn't delete {root.path} ({error}); close whatever has files open in it (a running game, an IDE's build) and rerun") from error
    # The deletions on disk before the marker that asked for them goes, or a crash now would leave outputs half-deleted with nothing to say so.
    platform.sync([tree, *[project for project in projects if os.path.exists(project)], *([resolved] if resolved is not None else []), *trybuild_dirs])
    torn = os.path.join(os.path.dirname(marker), _TORN)
    if os.path.exists(torn):
        os.remove(torn)


def roots_around(tree: str, project_dir: str, path: str, build_dir: str | None, cargo: str, env: dict[str, str]) -> list[Root]:
    """What a recovery in this tree, whatever run it cleans up after, could delete that `path` lies in: for a command that builds `project_dir` and writes something meant to last to `path`. output_roots, as after a crash of a run that built that project and every one `path` is inside, since nothing knows which projects a later run will build. build_dir is cargodirs.resolve_build_dir's. Raises cargodirs.MetadataError when cargo can't say where trybuild's build dirs are."""
    projects = [project_dir]
    directory = os.path.dirname(os.path.realpath(path))
    while True:
        if os.path.isfile(os.path.join(directory, projectgen.PROJECT_FILE)):
            projects.append(directory)
        parent = os.path.dirname(directory)
        if parent == directory:
            break
        directory = parent
    return output_roots(tree, projects, crashed=True, build_dir=build_dir, trybuild_build_dirs=cargodirs.trybuild_build_dirs(tree, cargo, env))


def _same_dir(a: str, b: str) -> bool:
    return os.path.normcase(os.path.realpath(a)) == os.path.normcase(os.path.realpath(b))


@contextlib.contextmanager
def guard_tree(tree: str, command: str, platform: Platform, cargo: CargoQueries) -> Generator[None]:
    """guard()'s body, with the tree, the platform and what it asks cargo passed in."""
    state = os.path.join(tree, STATE_DIR)
    marker = os.path.join(state, _MARKER)
    held = os.environ.get(ENV_TOKEN)
    if held is not None and _same_dir(held, tree):
        # Nested in a run that holds this tree already (test.py's check, test-all's rows): its guard covers this one, and only needs telling when this run was cut short, since its own end may look normal.
        try:
            yield
        except (KeyboardInterrupt, util.Terminated):
            with open(os.path.join(state, _TORN), "w", encoding="utf-8") as handle:
                handle.write(f"pid {os.getpid()}: {command}\n")
            raise
        return
    os.makedirs(state, exist_ok=True)
    with open(os.path.join(state, _LOCK), "a+b") as lock:
        if not filelock.acquire(lock, wait=False):
            holder_path = os.path.join(state, _HOLDER)
            holder = "unknown"
            if os.path.exists(holder_path):
                with open(holder_path, encoding="utf-8", errors="replace") as handle:
                    holder = handle.read().strip()
            print(f"Another tool run holds this tree ({holder}); waiting for it to finish.")
            filelock.acquire(lock, wait=True)
        with open(os.path.join(state, _HOLDER), "w", encoding="utf-8") as handle:
            handle.write(f"pid {os.getpid()}: {command}\n")
        build_dir = cargo.resolve()
        if os.path.exists(marker):
            _recover(tree, marker, platform, build_dir, cargo)
        _write_durably(marker, json.dumps({"boot": platform.boot(), "command": command, "projects": []}))
        os.environ[ENV_TOKEN] = tree
        try:
            yield
        except (KeyboardInterrupt, util.Terminated):
            # Cut short by a signal, or a child was: Ctrl-C reaches every child and util.run's subprocess.run SIGKILLs its child 0.25s later, and test-all kills its sections on SIGTERM. Whatever was writing may be torn, so the marker stays.
            raise
        except BaseException:
            # An exception of our own, or sys.exit after a failed step: the children ended normally, removing or never stamping what they didn't finish.
            _finish(tree, marker, platform, build_dir)
            raise
        else:
            _finish(tree, marker, platform, build_dir)
        finally:
            if held is None:
                del os.environ[ENV_TOKEN]
            else:
                os.environ[ENV_TOKEN] = held


def _finish(tree: str, marker: str, platform: Platform, build_dir: BuildDir) -> None:
    torn = os.path.join(os.path.dirname(marker), _TORN)
    if os.path.exists(torn):
        with open(torn, encoding="utf-8", errors="replace") as handle:
            print(f"A run inside this one was cut short ({handle.read().strip()}), so the tree stays marked unfinished and the next run clears what it may have torn.")
        return
    projects = _projects(_read_marker(marker))
    # The outputs on disk before the marker goes: unlinked first, a crash could keep the unlink and lose the outputs, the incident this exists for.
    # The build dir's filesystem holds trybuild's build dirs too: one config expands them all under the same prefix (cargodirs.trybuild_build_dirs).
    platform.sync([tree, *[project for project in projects if os.path.exists(project)], *([build_dir.path] if build_dir.path is not None else [])])
    if build_dir.problem is not None:
        platform.sync_all()
    os.remove(marker)
    _fsync_dir(os.path.dirname(marker))


def resolve_build_dir(tree: str, cargo: str, env: dict[str, str]) -> BuildDir:
    """The guard's view of cargo's build dir (cargodirs.resolve_build_dir). Raises GuardError when cargo's target dir isn't the tree's."""
    try:
        return BuildDir(path=cargodirs.resolve_build_dir(tree, cargo, env), problem=None)
    except cargodirs.MetadataError as error:
        # A half-edited Cargo.toml, say: the run goes on, since cargo reports it itself to whatever builds; the end flushes every filesystem in place of the build dir's, and a crash recovery refuses (_recover).
        return BuildDir(path=None, problem=str(error))
    except cargodirs.TargetDirError as error:
        raise GuardError(str(error)) from error


@contextlib.contextmanager
def guard(cargo: str) -> Generator[None]:
    """Holds the engine tree for an output-writing phase of a tool command: waits for any other run in it, recovers from a dead one, and marks the tree unfinished until the phase ends normally. Raises GuardError when recovery needs the user."""
    tree = os.path.realpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", ".."))
    command = " ".join(["./tool.bat", os.path.splitext(os.path.basename(sys.argv[0]))[0], *sys.argv[1:]])
    env = dict(os.environ)
    queries = CargoQueries(resolve=lambda: resolve_build_dir(tree, cargo, env), probe=lambda: cargodirs.probe_build_dirs(tree, cargo, env), trybuild=lambda: cargodirs.trybuild_build_dirs(tree, cargo, env))
    with contextlib.ExitStack() as stack:
        try:
            stack.enter_context(guard_tree(tree, command, current_platform(), queries))
        except GuardError as error:
            print(f"Error: {error}")
            sys.exit(1)
        yield


def record_project(project_dir: str) -> None:
    """Notes in the held tree's marker an external project the run is about to build, so a recovery after this run dies reaches its outputs too. Called before building it, inside a guard."""
    tree = os.environ.get(ENV_TOKEN)
    if tree is None:
        raise RuntimeError("record_project outside a build guard: the project's outputs would be unrecoverable")
    marker = os.path.join(tree, STATE_DIR, _MARKER)
    record = _read_marker(marker)
    if record is None:
        raise RuntimeError(f"{marker} is unreadable while its guard holds the tree")
    projects = _projects(record)
    project_dir = os.path.realpath(project_dir)
    if project_dir in projects:
        return
    record["projects"] = [*projects, project_dir]
    _write_durably(marker, json.dumps(record))
