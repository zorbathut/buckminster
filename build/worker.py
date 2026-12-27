"""The worker half of build/test_remote.py, run by test-remote.csx inside the test image (build/Dockerfile) from the snapshot's overlay, .ilmarinen-remote/. See build/README.md.

It provisions what the requested tool.bat command needs, runs the command under a timeout, and writes the verdict (with test-all's timing record, when the command wrote one) to result.json and its outputs (failure dumps, a coverage report) to out.tar.gz, which the pipeline saves as artifacts. A failing command still exits 0, with its outcome in result.json: the job's own status only says whether the infrastructure worked. Exiting nonzero (no verdict written) is reported by the client as an infrastructure failure.

It runs on the tested tree's image, which may be as old as build/Dockerfile itself (a731ece5), so it may use only what every version of that file has: python3 and its stdlib, before the tool's own venv exists, and git. The same goes for the one piece of the tested commit it runs before provisioning, its build guard's uncovered-output check (find_uncovered). This module is also the protocol's one home: the client imports its constants."""

import json
import os
import signal
import subprocess
import sys
import tarfile
import time
import typing

# Where the client overlays the pipeline files in each snapshot, relative to the repository root, and the name the pipeline compiles from it.
OVERLAY_DIR = ".ilmarinen-remote"
PIPELINE_SCRIPT = "test-remote.csx"
# The tool.bat command line rides in the snapshot commit's message, on a line of its own after this prefix, as a JSON list.
ARGV_PREFIX = "test-remote-argv: "
DEFAULT_ARGV = ["test-all"]
RESULT_NAME = "result.json"
OUTPUTS_NAME = "out.tar.gz"
# Where the command writes test-all's timing record, by the environment variable tools/lib/timing.py's RECORD_ENV names (test_remote_test pins the two together): the overlay, which result.json then carries it out of. A commit from before the variable existed writes none.
TIMING_RECORD_ENV = "BUCKMINSTER_TIMING_RECORD"
TIMINGS_NAME = "timings.json"
# Printed alone on a line as each phase starts; the client shows the test phase's output as it comes.
PHASE_PREFIX = "##buckminster-remote## phase="
PHASE_CLEAN = "clean"
PHASE_PROVISION = "provision"
PHASE_TEST = "test"
# ilmarinen has no job timeout, so this is what stops a hung run holding the worker. Long enough for a worker's first, cold build: toolchains, then the native, wasm and .NET builds from nothing.
TIMEOUT_SECONDS = 90 * 60
# Provisioning downloads the toolchains on a worker's first run; past this something is stuck.
PROVISION_TIMEOUT_SECONDS = 30 * 60
# After the timeout's SIGTERM to the command's process group, how long before SIGKILL.
KILL_GRACE_SECONDS = 60
# The directories a run's outputs for the client go in, by name wherever they are: the ones failed golden tests and smokes dump into, which test-all writes in several places, and collecting by name keeps a new one from being missed; and the coverage report (tools/lib/coverage.py REPORT_DIR_NAME).
OUTPUT_DIR_NAMES = ("golden-failures", "smoke-failures", "coverage-report")
# Directories never searched for outputs: huge, and never holding one.
OUTPUT_SEARCH_SKIP = {".git", ".tools", ".ilmarinen-cache", "node_modules", "deps", "incremental", ".fingerprint", "obj", "registry"}
# Each compile job can take a few GB (rustc and emcc links, MSBuild alongside), and a worker that runs out of memory locks up and loses the job silently.
BYTES_PER_BUILD_JOB = 3 * 1024 * 1024 * 1024
MAX_BUILD_JOBS = 8


def phase_line(phase: str) -> str:
    return f"{PHASE_PREFIX}{phase} ##"


def read_argv(message: str) -> list[str]:
    """The tool.bat command line a snapshot commit's message carries; ValueError when it carries none or a malformed one, since a snapshot without one wasn't made by the client."""
    for line in message.splitlines():
        if line.startswith(ARGV_PREFIX):
            argv = json.loads(line[len(ARGV_PREFIX):])
            if not isinstance(argv, list) or not argv or not all(isinstance(part, str) for part in argv):  # pyright: ignore[reportUnknownVariableType]
                raise ValueError(f"the snapshot's command line {argv!r} isn't a non-empty list of strings")
            return [str(part) for part in argv]  # pyright: ignore[reportUnknownVariableType, reportUnknownArgumentType]
    raise ValueError(f"the snapshot commit's message has no {ARGV_PREFIX!r} line")


def git(root: str, args: list[str]) -> str:
    return subprocess.run(["git", "-C", root] + args, check=True, capture_output=True, text=True).stdout


def build_jobs(memory_bytes: int, cpus: int, requested: int) -> int:
    """Parallel compile jobs: what was requested, but no more than the CPUs or the memory allow."""
    return max(1, min(requested, cpus, memory_bytes // BYTES_PER_BUILD_JOB))


def memory_bytes() -> int:
    """The memory this container may use: the host's, or its cgroup limit when lower."""
    with open("/proc/meminfo", encoding="ascii") as f:
        total = next(int(line.split()[1]) * 1024 for line in f if line.startswith("MemTotal:"))
    try:
        with open("/sys/fs/cgroup/memory.max", encoding="ascii") as f:
            limit = f.read().strip()
    except OSError:
        return total
    return min(total, int(limit)) if limit.isdigit() else total


def find_output_dirs(root: str) -> list[str]:
    found: list[str] = []
    for directory, subdirs, _ in os.walk(root):
        for name in sorted(subdirs):
            if name in OUTPUT_DIR_NAMES:
                found.append(os.path.join(directory, name))
        subdirs[:] = sorted(name for name in subdirs if name not in OUTPUT_SEARCH_SKIP and name not in OUTPUT_DIR_NAMES)
    return found


def clean(root: str) -> None:
    """Untracked files a killed job left behind removed (an SDK-style project would compile a stray .cs), and old outputs removed so they can't come back as this run's. Ignored files are the persistent caches and stay, except what this commit's build guard would refuse as output no root covers: another branch's run built something here this commit doesn't have, and the checkout left its ignored output behind. `.ilmarinen-*` holds this run's overlay and the caches the image points at."""
    git(root, ["clean", "-fdq", "-e", ".ilmarinen-*"])
    for directory in find_output_dirs(root) + find_uncovered(root):
        subprocess.run(["rm", "-rf", directory], check=True)


class GuardError(Exception):
    """The tested commit's build guard couldn't list its uncovered outputs: the commit's failure, reported as its verdict, not the worker's."""


# Run in the tested tree with the image's own Python: buildguard.uncovered_outputs and everything it imports are stdlib only (test_remote_test pins that against the real tools/), so it runs before provisioning.
_UNCOVERED_SCRIPT = "import json, sys; sys.path.insert(0, sys.argv[1] + '/tools'); from lib import buildguard; print(json.dumps(buildguard.uncovered_outputs(sys.argv[1])))"


def find_uncovered(root: str) -> list[str]:
    """The ignored paths the tested commit's own build guard reports as uncovered (buildguard.uncovered_outputs), the same rule its build-outputs-covered check fails on. A commit from before the build guard has no such check, so nothing ignored needs to go. Only meaningful after `git clean`, whose leftovers would otherwise be listed too."""
    if not os.path.exists(os.path.join(root, "tools", "lib", "buildguard.py")):
        return []
    # -X utf8 as the tool runs it (ARCHITECTURE.md "Build tooling"): -I ignores PYTHONUTF8.
    result = subprocess.run([sys.executable, "-X", "utf8", "-I", "-c", _UNCOVERED_SCRIPT, root], cwd=root, capture_output=True, text=True)
    if result.returncode != 0:
        raise GuardError(f"the tested commit's build guard couldn't list its uncovered outputs:\n{result.stderr}")
    try:
        listed = json.loads(result.stdout)
    except json.JSONDecodeError as error:
        raise GuardError(f"the tested commit's build guard printed something other than its list of uncovered outputs ({error}):\n{result.stdout}\n{result.stderr}") from error
    if not isinstance(listed, list):
        raise GuardError(f"the tested commit's build guard listed its uncovered outputs as something other than a list of paths: {result.stdout}")
    found: list[str] = []
    for path in typing.cast(list[object], listed):
        if not isinstance(path, str):
            raise GuardError(f"the tested commit's build guard listed {path!r} as an uncovered output, which isn't a path")
        # Another commit's code, maybe a half-edited working tree, choosing what gets deleted: only a path inside the tree, never the tree itself.
        parts = path.rstrip("/").split("/")
        if not path or os.path.isabs(path) or any(part in ("", ".", "..") for part in parts):
            raise GuardError(f"the tested commit's build guard listed {path!r} as an uncovered output, which isn't a path inside the tree")
        found.append(os.path.join(root, *parts))
    return found


def kill_group(pgid: int) -> None:
    """Kills every process left in the group; it may already be empty."""
    if sys.platform == "win32":
        raise RuntimeError("the remote test worker runs only in its Linux image")
    try:
        os.killpg(pgid, signal.SIGKILL)
    except ProcessLookupError:
        pass  # Expected: nothing in the group outlived its leader.


def group_alive(pgid: int) -> bool:
    if sys.platform == "win32":
        raise RuntimeError("the remote test worker runs only in its Linux image")
    try:
        os.killpg(pgid, 0)
    except ProcessLookupError:
        return False
    return True


def run_limited(argv: list[str], cwd: str, env: dict[str, str], timeout: int) -> tuple[int, bool]:
    """Runs argv in a process group of its own and returns its exit code and whether it timed out. Afterwards nothing of the group survives, however the command ended: a straggler (an Xvfb, a Chrome, a build server) would hold the step's output open, and ilmarinen has no job timeout."""
    if sys.platform == "win32":
        raise RuntimeError("the remote test worker runs only in its Linux image")
    process = subprocess.Popen(argv, cwd=cwd, env=env, start_new_session=True)
    timed_out = False
    try:
        process.wait(timeout=timeout)
    except subprocess.TimeoutExpired:
        timed_out = True
        try:
            os.killpg(process.pid, signal.SIGTERM)
        except ProcessLookupError:
            pass  # Expected: the whole group ended at the deadline's edge.
        # The leader (tool.bat's bootstrap) can end at once on SIGTERM while its children still run, so the grace period is the group's, not the leader's.
        deadline = time.monotonic() + KILL_GRACE_SECONDS
        while time.monotonic() < deadline:
            # Reaps the leader once it has ended, which an unreaped zombie would otherwise keep the group alive as.
            process.poll()
            if not group_alive(process.pid):
                break
            time.sleep(0.5)
    kill_group(process.pid)
    process.wait()
    return process.returncode, timed_out


def pack_outputs(root: str, archive: str) -> int:
    """Every output directory's files into archive, paths relative to root; returns how many files."""
    count = 0
    with tarfile.open(archive, "w:gz") as tar:
        for directory in find_output_dirs(root):
            for walked, _, files in os.walk(directory):
                for name in sorted(files):
                    path = os.path.join(walked, name)
                    tar.add(path, arcname=os.path.relpath(path, root))
                    count += 1
    return count


def resolves_separately(root: str) -> bool:
    """Whether the tested tree's tool.bat has `provision --resolve`. A commit from before it can still be tested, but its provisioning happens inside the command, where a failure reads as the command's."""
    with open(os.path.join(root, "tools", "provision.py"), encoding="utf-8") as f:
        return "--resolve" in f.read()


def collect_timings(path: str) -> dict[str, object]:
    """result.json's timing fields: the record the command wrote at `path`, carried as is, or why there is none."""
    if not os.path.exists(path):
        return {"timings": None, "timings_missing": "the command wrote no timing record: a commit from before test-all kept them, a command other than test-all, or a run killed before it could write one"}
    with open(path, encoding="utf-8") as f:
        return {"timings": json.load(f)}


def work(root: str, env: dict[str, str]) -> dict[str, object]:
    """The run itself, returning the verdict result.json records."""
    argv = read_argv(git(root, ["log", "-1", "--format=%B", "HEAD"]))
    print(phase_line(PHASE_CLEAN), flush=True)
    try:
        clean(root)
    except GuardError as error:
        print(f"[worker] {error}", flush=True)
        return {"phase": PHASE_CLEAN, "exit": 1, "timed_out": False}
    tool = os.path.join(root, "tool.bat")
    timings = os.path.join(root, OVERLAY_DIR, TIMINGS_NAME)
    if os.path.exists(timings):
        os.remove(timings)
    env = dict(env, **{TIMING_RECORD_ENV: timings})
    print(phase_line(PHASE_PROVISION), flush=True)
    provision_started = time.monotonic()
    if resolves_separately(root):
        code, timed_out = run_limited([tool, "provision", "--resolve", argv[0]], root, env, PROVISION_TIMEOUT_SECONDS)
        if code != 0 or timed_out:
            return {"phase": PHASE_PROVISION, "exit": code, "timed_out": timed_out}
    else:
        print("[worker] this commit's tool.bat has no `provision --resolve`; provisioning happens inside the command, so its failures read as the command's", flush=True)
    provision_seconds = round(time.monotonic() - provision_started)
    print(phase_line(PHASE_TEST), flush=True)
    started = time.monotonic()
    code, timed_out = run_limited([tool] + argv, root, env, TIMEOUT_SECONDS)
    return {"phase": PHASE_TEST, "exit": code, "timed_out": timed_out, "timeout_seconds": TIMEOUT_SECONDS, "seconds": round(time.monotonic() - started), "provision_seconds": provision_seconds, **collect_timings(timings)}


def main() -> None:
    overlay = os.path.dirname(os.path.abspath(__file__))
    root = os.path.dirname(overlay)
    env = dict(os.environ)
    env["CARGO_BUILD_JOBS"] = str(build_jobs(memory_bytes(), os.cpu_count() or 1, int(env.get("CARGO_BUILD_JOBS", str(MAX_BUILD_JOBS)))))
    print(f"[worker] CARGO_BUILD_JOBS={env['CARGO_BUILD_JOBS']} for {memory_bytes() // 1024 ** 3} GB", flush=True)
    for name in (RESULT_NAME, OUTPUTS_NAME):
        path = os.path.join(overlay, name)
        if os.path.exists(path):
            os.remove(path)
    result = work(root, env)
    # The verdict before the outputs, so a failure packing them can't lose it.
    with open(os.path.join(overlay, RESULT_NAME), "w", encoding="utf-8") as f:
        json.dump(result, f)
    try:
        count = pack_outputs(root, os.path.join(overlay, OUTPUTS_NAME))
        print(f"[worker] {count} output file(s) packed", flush=True)
    except OSError as error:
        # The verdict stands without the outputs; the job still saves result.json, and the client reports the archive missing.
        print(f"[worker] warning: couldn't pack the outputs: {error!r}", flush=True)
        with tarfile.open(os.path.join(overlay, OUTPUTS_NAME), "w:gz"):
            pass


if __name__ == "__main__":
    # An exception here is a nonzero exit with no verdict written, which the client reports as an infrastructure failure, the traceback in the job log.
    main()
