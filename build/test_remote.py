"""Runs a tool.bat command (by default test-all) on an ilmarinen worker against a snapshot of this working tree, or of a given commit, and reports back as a local run would. See build/README.md.

Usage: python3 build/test_remote.py --git URL --ilmarinen URL [--commit REV] [--out DIR] [-- TOOL.BAT COMMAND...]

The snapshot is a commit of the tested tree plus this directory's pipeline files, and the tested tree's own Dockerfile, overlaid under .ilmarinen-remote/, pushed to a throwaway ilmarinen/<host>/<worktree>/<time>-<nonce> branch of the private repository --git names, never to this repository's own remotes. The worker reports its verdict as a result.json artifact rather than in the log, which is followed for display only.

Run with plain python3, not through tool.bat (ARCHITECTURE "Remote test runs" says why). Stdlib only. Exit codes: 0 passed, 1 failed, 2 a mistake in what was asked (nothing was pushed), 3 infrastructure (ilmarinen, provisioning, or this client; rerun locally), 130 interrupted."""

import argparse
import calendar
import collections
import dataclasses
import hashlib
import http.client
import io
import json
import os
import re
import secrets
import shutil
import signal
import socket
import subprocess
import sys
import tarfile
import tempfile
import time
import traceback
import urllib.error
import urllib.request
from collections.abc import Callable
from email.message import Message
from types import FrameType
from typing import IO, Any, TypeVar

import worker

HERE = os.path.dirname(os.path.abspath(__file__))
# The harness files overlaid into each snapshot from this directory, whatever tree is under test: the script and the worker are the other end of this client's protocol, and .dockerignore names the worker's artifacts.
CLIENT_FILES = (".dockerignore", worker.PIPELINE_SCRIPT, "worker.py")
# The test image's Dockerfile, by its path in the tested tree, which is where it's overlaid from: it lists what that tree's own provisioner needs.
DOCKERFILE = "build/Dockerfile"
GIT_ENV = "BUCKMINSTER_REMOTE_GIT"
ILMARINEN_ENV = "BUCKMINSTER_REMOTE_ILMARINEN"
DEFAULT_PIPELINE = "buckminster_test_remote"
# Kept pointing at the last commit a run was based on, so the history stays referenced between runs: without it, once every snapshot branch is deleted, each push and each worker's mirror fetch carries the whole history again. Forgejo makes the first branch pushed to an empty repository its default, and the base is pushed before any snapshot for that reason.
BASE_BRANCH = "snapshot-base"
BRANCH_PREFIX = "ilmarinen/"

EXIT_PASS = 0
EXIT_FAIL = 1
EXIT_USAGE = 2
EXIT_INFRA = 3
EXIT_INTERRUPTED = 130

TERMINAL_STATUSES = {"Success", "Failed", "Cancelled"}
POLL_SECONDS = 1
# The server can report a job finished a moment before its final log chunks are stored; this is how long to keep draining for them.
GRACE_SECONDS = 2
HTTP_TIMEOUT_SECONDS = 30
# Long enough to ride out an ilmarinen server restart.
RETRY_SECONDS = 60
# Once a job is triggered it runs whether or not this client can reach the server, so following it and fetching its result ride out an outage this long rather than throwing the run away.
OUTAGE_SECONDS = 60 * 60
OUTAGE_PAUSE_SECONDS = 30
# A snapshot branch must outlive its job's time in the queue, which is unbounded, since the worker fetches it when the job starts; two days is far past any queue so far.
STALE_SECONDS = 48 * 60 * 60
# Once a job is running, the time it may spend building its image and provisioning on top of the run's own timeout. Past both, the client gives up on the job: cancels it and exits 3. Time spent queued doesn't count: waiting behind other jobs is normal, however long it takes.
JOB_ALLOWANCE_SECONDS = 60 * 60
TAIL_LINES = 80
LARGE_UNTRACKED_BYTES = 1024 * 1024
RUN_KEEP_SECONDS = 7 * 24 * 60 * 60
# Cleanup pushes run with signals ignored, which their children inherit, so a stalled network must not be able to hold them forever.
CLEANUP_GIT_TIMEOUT_SECONDS = 120
# This repository's own location overrides, which would point git at the wrong repository from inside a hook or a worktree script.
GIT_LOCATION_VARS = ("GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_OBJECT_DIRECTORY", "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_COMMON_DIR", "GIT_PREFIX")

Transport = Callable[[str, str, "bytes | None"], "tuple[int, Message, bytes]"]
Sleep = Callable[[float], None]
Clock = Callable[[], float]
T = TypeVar("T")


class Unavailable(Exception):
    """Git or the local machine failed: an infrastructure failure."""


class UsageError(Exception):
    """What was asked for can't be run as asked (a commit that doesn't exist, a command or a Dockerfile the tree doesn't have, a tree a snapshot can't carry): the user's to fix, reported before anything is pushed."""


class TransientError(Exception):
    pass


class ServerError(Exception):
    pass


class ServerUnavailable(ServerError):
    """The server didn't answer, or answered 5xx, for all of RETRY_SECONDS: an outage, not a refusal."""


class ServerNotFound(ServerError):
    """A 404. Before a job exists it's a refusal; after, it's the server's routes going away during a redeploy, which ilmarinen's own log follower retries too."""


class DeadlineExceeded(Exception):
    pass


def git(repo: str, args: list[str], index_file: str | None = None, stdin: bytes | None = None, timeout: float | None = None) -> bytes:
    # Never prompts: a run in the background has nobody to answer a credential prompt, and would hang on it.
    env = {k: v for k, v in os.environ.items() if k not in GIT_LOCATION_VARS}
    env["GIT_TERMINAL_PROMPT"] = "0"
    # ssh asks on the terminal itself, which GIT_TERMINAL_PROMPT doesn't reach.
    env["GIT_SSH_COMMAND"] = env.get("GIT_SSH_COMMAND", "ssh") + " -o BatchMode=yes"
    # git's messages in English, which the base push's race check reads.
    env["LC_ALL"] = "C"
    if index_file is not None:
        env["GIT_INDEX_FILE"] = index_file
    try:
        result = subprocess.run(["git", "-C", repo] + args, capture_output=True, env=env, input=stdin, timeout=timeout)
    except FileNotFoundError:
        raise Unavailable("git not found")
    except subprocess.TimeoutExpired:
        raise Unavailable(f"`git {' '.join(args)}` timed out after {timeout} s")
    if result.returncode != 0:
        stderr = " / ".join(result.stderr.decode("utf-8", "replace").strip().splitlines())
        raise Unavailable(f"`git {' '.join(args)}` failed: {stderr}")
    return result.stdout


def normalize_remote(url: str) -> str:
    """host/path for every spelling of one repository: scheme, user info, port, scp-style `git@host:`, a trailing slash or `.git`, and the host's case don't matter. The client pushes over SSH while workers clone over HTTPS, so the two are compared this way."""
    url = url.strip()
    match = re.match(r"^[\w.+-]+://(?:[^@/]*@)?([^/:]+)(?::\d+)?/(.*)$", url) or re.match(r"^(?:[^@/]*@)?([^/:]+):(.*)$", url)
    if not match:
        return url.lower()
    path = match.group(2).rstrip("/")
    if path.endswith(".git"):
        path = path[:-4]
    return f"{match.group(1).lower()}/{path}"


# Snapshot

def tested_dockerfile(repo_root: str, temp_index: str) -> bytes:
    """The Dockerfile of the tree in the temporary index. A tree without one is refused rather than run on this checkout's image, which was made for another tree."""
    if not git(repo_root, ["ls-files", "--", f":/{DOCKERFILE}"], index_file=temp_index).strip():
        raise UsageError(f"the tested tree has no {DOCKERFILE}, which says what image to run it in; a commit from before that file existed can only be tested locally")
    return git(repo_root, ["cat-file", "blob", f":{DOCKERFILE}"], index_file=temp_index)


def overlay_files(dockerfile: bytes) -> dict[str, bytes]:
    """The pipeline files a snapshot carries, as {path in the tree: bytes}: the client's own, and the tested tree's `dockerfile`. The script is rendered here because the server compiles it from the commit before anything is checked out."""
    files: dict[str, bytes] = {"Dockerfile": dockerfile}
    for name in CLIENT_FILES:
        with open(os.path.join(HERE, name), "rb") as f:
            files[name] = f.read()
    image_hash = hashlib.sha256(dockerfile).hexdigest()[:16]
    files[worker.PIPELINE_SCRIPT] = files[worker.PIPELINE_SCRIPT].replace(b"@@IMAGE_HASH@@", image_hash.encode("ascii"))
    return {f"{worker.OVERLAY_DIR}/{name}": content for name, content in files.items()}


def snapshot_message(argv: list[str], nonce: str) -> str:
    return f"test_remote snapshot {nonce}\n\n{worker.ARGV_PREFIX}{json.dumps(argv)}\n"


def write_overlaid_tree(repo_root: str, temp_index: str, files: dict[str, bytes]) -> str:
    """Adds `files` to the temporary index and writes its tree, refusing a tree that already has the overlay directory or carries a nested repository."""
    if git(repo_root, ["ls-files", "--", f":/{worker.OVERLAY_DIR}"], index_file=temp_index).strip():
        raise UsageError(f"the tree already has a {worker.OVERLAY_DIR}/ directory, which the snapshot needs for the pipeline's files")
    for path, content in files.items():
        blob = git(repo_root, ["hash-object", "-w", "--stdin"], stdin=content).decode("ascii").strip()
        git(repo_root, ["update-index", "--add", "--cacheinfo", f"100644,{blob},{path}"], index_file=temp_index)
    tree = git(repo_root, ["write-tree"], index_file=temp_index).decode("ascii").strip()
    # A gitlink is a nested repository recorded by its HEAD commit, so its contents never reach the tree.
    for entry in git(repo_root, ["ls-tree", "-r", "-z", tree]).split(b"\0"):
        if entry.startswith(b"160000 "):
            nested = os.fsdecode(entry.split(b"\t", 1)[1])
            raise UsageError(f"nested repository or submodule at {nested}, whose contents a snapshot can't carry")
    return tree


def commit_snapshot(repo_root: str, base: str, from_working_tree: bool, message: str) -> str:
    """A commit, with `base` as its parent, of the working tree (untracked files included) or of `base`'s own tree, plus the overlay. Neither the real index nor any ref is touched."""
    # A shallow clone's history ends at a commit whose parents it doesn't have, and a repository receiving it refuses the push.
    if git(repo_root, ["rev-parse", "--is-shallow-repository"]).strip() == b"true":
        raise UsageError("this is a shallow clone, which a snapshot can't be pushed from; run `git fetch --unshallow` first")
    try:
        with tempfile.TemporaryDirectory() as temp_dir:
            temp_index = os.path.join(temp_dir, "index")
            if from_working_tree:
                # copy2 keeps the index's mtime, which git compares against file mtimes to decide which entries it can trust without rehashing.
                index_path = git(repo_root, ["rev-parse", "--git-path", "index"]).decode("utf-8").strip()
                shutil.copy2(os.path.join(repo_root, index_path), temp_index)
                git(repo_root, ["add", "-A", "--", ":/"], index_file=temp_index)
            else:
                git(repo_root, ["read-tree", base], index_file=temp_index)
            tree = write_overlaid_tree(repo_root, temp_index, overlay_files(tested_dockerfile(repo_root, temp_index)))
    except OSError as e:
        raise Unavailable(repr(e))
    return git(repo_root, ["commit-tree", tree, "-p", base, "-m", message]).decode("ascii").strip()


class Display:
    """Splits the job's output into lines and decides what reaches the terminal. Everything goes to the log, and its last lines are kept to print if no verdict comes back. Only the run's own output, from the test phase on, is printed as it comes, with worker paths mapped back to this checkout. Phase lines are searched for anywhere in a line, because output that precedes them on the same line (an ANSI reset, say) is common."""

    def __init__(self, repo_root: str, out: IO[str], err: IO[str], log: IO[str]) -> None:
        self.repo_root = repo_root
        self.out = out
        self.err = err
        self.log = log
        self.partial: dict[str, str] = {}
        self.phase: str | None = None
        self.tail: collections.deque[str] = collections.deque(maxlen=TAIL_LINES)

    def progress(self, message: str) -> None:
        self.err.write(f"[test_remote] {message}\n")
        self.err.flush()

    def echo(self, line: str) -> None:
        self.err.write(line + "\n")

    def feed(self, kind: str, data: str) -> None:
        lines = (self.partial.get(kind, "") + data).split("\n")
        self.partial[kind] = lines.pop()
        for line in lines:
            self.line(kind, line.rstrip("\r"))

    def finish(self) -> None:
        partial = self.partial
        self.partial = {}
        for kind, line in partial.items():
            if line:
                self.line(kind, line.rstrip("\r"))
        self.out.flush()
        self.err.flush()

    def line(self, kind: str, line: str) -> None:
        self.log.write(line + "\n")
        at = line.find(worker.PHASE_PREFIX)
        if at >= 0:
            self.phase = line[at + len(worker.PHASE_PREFIX):].split(" ", 1)[0]
            self.progress({worker.PHASE_CLEAN: "clearing leftovers", worker.PHASE_PROVISION: "provisioning toolchains", worker.PHASE_TEST: "running the command"}.get(self.phase, f"phase {self.phase}"))
            return
        local = line.replace("/workspace/", self.repo_root + "/")
        self.tail.append(local)
        # "m" is the worker's own commentary on the job (steps starting and ending), kept for the tail and the log.
        if self.phase == worker.PHASE_TEST and kind != "m":
            stream = self.out if kind == "o" else self.err
            stream.write(local + "\n")


def report_untracked(repo_root: str, display: Display) -> None:
    # Everything pushed stays in the repository's object store after the branch is deleted, so say what went along that git status wouldn't show as committed.
    listing = git(repo_root, ["ls-files", "-z", "--others", "--exclude-standard", "--", ":/"])
    paths = [os.fsdecode(p) for p in listing.split(b"\0") if p]
    if not paths:
        return
    display.progress(f"snapshot includes {len(paths)} untracked file(s):")
    for path in paths:
        size = os.lstat(os.path.join(repo_root, *path.split("/"))).st_size
        display.progress(f"  {path}" + (f" ({size / LARGE_UNTRACKED_BYTES:.1f} MB)" if size >= LARGE_UNTRACKED_BYTES else ""))


def branch_timestamp(epoch: float) -> str:
    return time.strftime("%Y%m%dT%H%M%SZ", time.gmtime(epoch))


def ref_component(name: str) -> str:
    # No dots: git refuses a component that starts with one or ends in ".lock".
    return re.sub(r"[^A-Za-z0-9_-]", "_", name)


class Remote:
    """The snapshot repository, pushed to by URL so this repository gets no remote or remote-tracking ref. Every push names its refs and carries no tags, whatever the push config says."""

    PUSH = ["push", "--no-verify", "--no-follow-tags", "--quiet"]

    def __init__(self, repo_root: str, url: str) -> None:
        self.repo_root = repo_root
        self.url = url

    def push(self, sha: str, branch: str) -> None:
        git(self.repo_root, self.PUSH + [self.url, f"{sha}:refs/heads/{branch}"])

    def push_base(self, sha: str) -> None:
        # Separate from the snapshot's push: a force push still checks the old value it saw, so two runs racing on the base would otherwise fail the loser's whole push.
        git(self.repo_root, self.PUSH + [self.url, f"+{sha}:refs/heads/{BASE_BRANCH}"])

    def delete(self, branches: list[str]) -> None:
        git(self.repo_root, self.PUSH + [self.url, "--delete"] + [f"refs/heads/{b}" for b in branches], timeout=CLEANUP_GIT_TIMEOUT_SECONDS)

    def list(self, prefix: str) -> list[str]:
        listing = git(self.repo_root, ["ls-remote", "--heads", self.url, f"refs/heads/{prefix}*"], timeout=CLEANUP_GIT_TIMEOUT_SECONDS).decode("utf-8")
        return [line.split("\trefs/heads/", 1)[1] for line in listing.splitlines() if "\trefs/heads/" in line]


def sweep(remote: Remote, clock: Clock, display: Display) -> None:
    """The backstop for runs killed too hard to clean up after themselves: snapshot branches older than STALE_SECONDS, from any host. Failing at it is only a warning; another run may be deleting the same branches."""
    try:
        branches = remote.list(BRANCH_PREFIX)
    except Unavailable as e:
        display.progress(f"warning: couldn't list stale snapshot branches: {e}")
        return
    stale: list[str] = []
    for branch in branches:
        stamp = branch.rsplit("/", 1)[-1].split("-", 1)[0]
        try:
            created = calendar.timegm(time.strptime(stamp, "%Y%m%dT%H%M%SZ"))
        except ValueError:
            display.progress(f"warning: snapshot branch {branch} has no timestamp, so it's never swept; delete it by hand")
            continue
        if clock() - created > STALE_SECONDS:
            stale.append(branch)
    if stale:
        display.progress(f"deleting {len(stale)} stale snapshot branch(es)")
        try:
            remote.delete(stale)
        except Unavailable as e:
            display.progress(f"warning: couldn't delete stale snapshot branches: {e}")


# Server

def urllib_transport(method: str, url: str, body: bytes | None) -> tuple[int, Message, bytes]:
    request = urllib.request.Request(url, data=body, method=method, headers={"Content-Type": "application/json"} if body is not None else {})
    try:
        with urllib.request.urlopen(request, timeout=HTTP_TIMEOUT_SECONDS) as response:
            return response.status, response.headers, response.read()
    except urllib.error.HTTPError as e:
        return e.code, e.headers, e.read()
    except (OSError, http.client.HTTPException) as e:
        raise TransientError(repr(e))


class Server:
    def __init__(self, base_url: str, transport: Transport, sleep: Sleep, clock: Clock) -> None:
        self.base_url = base_url.rstrip("/")
        self.transport = transport
        self.sleep = sleep
        self.clock = clock

    def get(self, path: str) -> tuple[Message, bytes]:
        return self.request("GET", path, None)

    def post_once(self, path: str, payload: object) -> tuple[Message, bytes]:
        # Not retried: a response lost after the server acted would make a retry do it twice.
        try:
            status, headers, content = self.transport("POST", self.base_url + path, json.dumps(payload).encode("utf-8"))
        except TransientError as e:
            raise ServerError(f"POST {path}: {e}")
        if status >= 400:
            raise ServerError(f"POST {path}: HTTP {status}")
        return headers, content

    def delete(self, path: str) -> tuple[Message, bytes]:
        return self.request("DELETE", path, None)

    def request(self, method: str, path: str, body: bytes | None) -> tuple[Message, bytes]:
        # Connection failures and 5xx are retried until RETRY_SECONDS have passed; anything else is the caller's problem.
        deadline = self.clock() + RETRY_SECONDS
        delay = 1.0
        while True:
            try:
                status, headers, content = self.transport(method, self.base_url + path, body)
                if status < 500:
                    if status == 404:
                        raise ServerNotFound(f"{method} {path}: HTTP 404")
                    if status >= 400:
                        raise ServerError(f"{method} {path}: HTTP {status}")
                    return headers, content
                problem = f"HTTP {status}"
            except TransientError as e:
                problem = str(e)
            if self.clock() + delay > deadline:
                raise ServerUnavailable(f"{method} {path}: {problem}, still failing after {RETRY_SECONDS} s")
            self.sleep(delay)
            delay = min(delay * 2, 8.0)


def json_of(content: bytes) -> Any:
    return json.loads(content)


def find_pipeline(server: Server, name: str, push_url: str) -> str:
    """The pipeline's id, after checking its repository is where snapshots are pushed: otherwise the worker looks for the commit somewhere else and fails confusingly."""
    _, content = server.get("/api/pipelines")
    for pipeline in json_of(content):
        if pipeline["name"] == name:
            _, repository = server.get(f"/api/repositories/{pipeline['repositoryId']}")
            repo_url = str(json_of(repository)["repoUrl"])
            if normalize_remote(repo_url) != normalize_remote(push_url):
                raise ServerError(f"pipeline {name} builds {repo_url}, but snapshots are pushed to {push_url}")
            return str(pipeline["id"])
    raise ServerError(f"no pipeline named {name} on {server.base_url}; see build/README.md \"Registering\"")


def trigger(server: Server, pipeline_id: str, sha: str) -> str:
    _, content = server.post_once(f"/api/pipelines/{pipeline_id}/trigger", {"ref": sha})
    return str(json_of(content)["id"])


def poll(server: Server, job_id: str, cursor: int, display: Display) -> tuple[str | None, int, int]:
    headers, content = server.get(f"/api/jobs/{job_id}/logs/chunks?after={cursor}")
    count = 0
    for line in content.decode("utf-8", "replace").splitlines():
        if not line.strip():
            continue
        count += 1
        # ilmarinen's own reader drops stored lines it can't parse too.
        try:
            chunk = json.loads(line)
            kind, data = str(chunk["t"]), str(chunk["d"])
        except (ValueError, TypeError, KeyError):
            display.progress(f"skipped a corrupt log line: {line[:80]!r}")
            continue
        display.feed(kind, data)
    last = headers.get("X-Log-Last-Sequence")
    return headers.get("X-Job-Status"), count, int(last) if last is not None else cursor


def patiently(call: Callable[[], T], display: Display, sleep: Sleep, clock: Clock) -> T:
    """call(), retried through a server outage of up to OUTAGE_SECONDS: no answer, a 5xx, or a 404, since this is only used once the job exists. Any other refusal (4xx) still raises at once."""
    since: float | None = None
    while True:
        try:
            return call()
        except (ServerUnavailable, ServerNotFound) as e:
            if since is None:
                since = clock()
                display.progress(f"server unreachable ({e}); still waiting for it, since the job carries on regardless")
            if clock() - since > OUTAGE_SECONDS:
                raise ServerUnavailable(f"{e}; gave up after {OUTAGE_SECONDS // 60} minutes")
            sleep(OUTAGE_PAUSE_SECONDS)


@dataclasses.dataclass
class Followed:
    """How a followed job ended, and the worker that ran it, when it was seen running."""

    status: str | None
    worker_name: object


def follow(server: Server, job_id: str, display: Display, sleep: Sleep, clock: Clock, run_limit: float, host: str) -> Followed:
    """Follows the job's log to its end, for display only: the verdict comes from the result artifact, so a chunk this misses costs a line on screen, not a wrong answer. A job still unfinished `run_limit` seconds after it started running raises DeadlineExceeded; a queued one is waited for indefinitely."""
    cursor: int = 0
    worker_name: object = None
    announced: str | None = None
    started: float | None = None
    status: str | None = None
    while True:
        status, count, cursor = patiently(lambda: poll(server, job_id, cursor, display), display, sleep, clock)
        state = "queued" if status in ("Pending", "Queued") else status
        if state != announced:
            announced = state
            if state == "queued":
                display.progress("queued, waiting for a worker")
            elif state == "Running":
                started = clock()
                _, content = patiently(lambda: server.get(f"/api/jobs/{job_id}"), display, sleep, clock)
                worker_name = json_of(content).get("workerName")
                # Workers include the developers' own machines, so the run may be competing with the very work it was meant to move off one.
                display.progress(f"running on {worker_name}" + (" (this machine)" if worker_name == host else ""))
        if count:
            continue
        if status in TERMINAL_STATUSES:
            break
        if started is not None and clock() - started > run_limit:
            raise DeadlineExceeded(f"job still {state} {JOB_ALLOWANCE_SECONDS // 60} minutes past the run's own timeout; giving up on it")
        sleep(POLL_SECONDS)
    sleep(GRACE_SECONDS)
    while True:
        _, count, cursor = patiently(lambda: poll(server, job_id, cursor, display), display, sleep, clock)
        if not count:
            return Followed(status, worker_name)


def fetch_artifacts(server: Server, job_id: str, names: set[str]) -> dict[str, bytes]:
    _, content = server.get(f"/api/jobs/{job_id}/artifacts")
    found: dict[str, bytes] = {}
    for artifact in json_of(content):
        if artifact["name"] in names:
            _, found[str(artifact["name"])] = server.get(f"/api/jobs/{job_id}/artifacts/{artifact['id']}/download")
    return found


def unpack_outputs(archive: bytes, out_dir: str, display: Display) -> None:
    """The outputs the worker packed, unpacked into out_dir with their paths in the checkout. Nothing is created when there are none."""
    with tarfile.open(fileobj=io.BytesIO(archive), mode="r:gz") as tar:
        members = [m for m in tar.getmembers() if m.isfile()]
        if not members:
            return
        tar.extractall(out_dir, filter="data")
    display.progress(f"{len(members)} output file(s) in {out_dir}")


def verdict(result: dict[str, Any] | None, display: Display, where: str) -> int:
    # The command's exit code is folded to 0 or 1, so it can't be mistaken for this script's own 3 or 130.
    if result is None:
        display.progress(f"ilmarinen infrastructure failure ({where}, no result); the job's last lines:")
        for line in display.tail:
            display.echo(line)
        display.progress("run the command locally instead")
        return EXIT_INFRA
    if result["phase"] == worker.PHASE_CLEAN:
        display.progress("the tested commit's build guard couldn't say which leftover outputs to clear before the run; its last lines:")
        for line in display.tail:
            display.echo(line)
        return EXIT_FAIL
    if result["phase"] == worker.PHASE_PROVISION:
        display.progress(f"provisioning the toolchains failed on the worker (exit {result['exit']}{', timed out' if result.get('timed_out') else ''}); its last lines:")
        for line in display.tail:
            display.echo(line)
        return EXIT_INFRA
    if result.get("timed_out"):
        display.progress(f"the command timed out after {int(result['timeout_seconds']) // 60} minutes")
        return EXIT_FAIL
    code = int(result["exit"])
    if code == 0:
        return EXIT_PASS
    display.progress(f"the command failed (exit {code})")
    return EXIT_FAIL


# Running

@dataclasses.dataclass(frozen=True)
class Request:
    """What one run tests: the working tree (commit None) or a commit, and the tool.bat command line."""

    repo_root: str
    commit: str | None
    argv: list[str]


# The main checkout's history of test-all's timing records, as tools/lib/timing.py's HISTORY_DIR (test_remote_test pins the two together), where a remote run's record is filed beside a sidecar of what only the client knows.
HISTORY_DIR = ".timings"
# The sidecar's suffix, after the record's name, so a listing of the records (*.json) holds only records.
SIDECAR_SUFFIX = ".remote"
SIDECAR_FORMAT = 1


def file_timings(request: Request, base: str, result: dict[str, Any], job: str, worker_name: object, requested: float, nonce: str, display: Display) -> None:
    """Files the run's timing record, as the worker carried it in result.json, into the main checkout's history as `<UTC>-remote-<nonce>.json`, named by when the run was asked for, beside its sidecar (SIDECAR_SUFFIX), which names the tested commit (the record's own is the snapshot's), the job, the worker, and the worker's provisioning and test times. Says why when the tested commit's command wrote none. A failure is reported and leaves the run's verdict alone."""
    if result.get("timings") is None:
        display.progress(f"no timing record: {result.get('timings_missing', 'the worker reported none')}")
        return
    try:
        common = git(request.repo_root, ["rev-parse", "--path-format=absolute", "--git-common-dir"]).decode("utf-8").strip()
    except Unavailable as e:
        display.progress(f"warning: couldn't find the main checkout to file the timing record in: {e}")
        return
    history = os.path.join(os.path.dirname(os.path.normpath(common)), HISTORY_DIR)
    record = os.path.join(history, f"{branch_timestamp(requested)}-remote-{nonce}.json")
    sidecar = {"format": SIDECAR_FORMAT, "tested_commit": base, "working_tree": request.commit is None, "argv": request.argv, "job": job, "worker": worker_name, "provision_seconds": result.get("provision_seconds"), "test_seconds": result.get("seconds")}
    try:
        os.makedirs(history, exist_ok=True)
        # The sidecar first, so a record is never without it.
        for path, content in ((record + SIDECAR_SUFFIX, sidecar), (record, result["timings"])):
            with open(path + ".partial", "w", encoding="utf-8", newline="\n") as f:
                json.dump(content, f, indent=1, sort_keys=True)
                f.write("\n")
            os.replace(path + ".partial", path)
    except OSError as e:
        display.progress(f"warning: couldn't file the timing record into {history}: {e!r}")
        return
    display.progress(f"timing record: {record}")


def check_request(request: Request) -> str:
    """The commit the snapshot is based on, after checking the request can run: the commit exists, and the tested tree has the command. UsageError otherwise, before anything is pushed."""
    try:
        base = git(request.repo_root, ["rev-parse", "--verify", "--quiet", f"{request.commit or 'HEAD'}^{{commit}}"]).decode("ascii").strip()
    except Unavailable:
        raise UsageError(f"{request.commit or 'HEAD'} isn't a commit")
    command = f"tools/{request.argv[0]}.py"
    if request.commit is None:
        exists = os.path.isfile(os.path.join(request.repo_root, command))
    else:
        exists = bool(git(request.repo_root, ["ls-tree", "--name-only", base, "--", command]).strip())
    if not exists:
        raise UsageError(f"`{request.argv[0]}` isn't a tool.bat command in the tested tree (no {command})")
    return base


def run(request: Request, pipeline: str, out_dir: str, server: Server, remote: Remote, display: Display, sleep: Sleep, clock: Clock, ignore_signals: Callable[[], None], nonce: str, host: str, worktree: str) -> int:
    requested = clock()
    pushed: str | None = None
    job_id: str | None = None
    status: str | None = None
    failure: str | None = None
    warnings: list[str] = []
    try:
        # The snapshot comes first, being local and quick, so the tree is free to change as soon as possible.
        base = check_request(request)
        sha = commit_snapshot(request.repo_root, base, request.commit is None, snapshot_message(request.argv, nonce))
        if request.commit is None:
            report_untracked(request.repo_root, display)
            display.progress("snapshot taken; the working tree is free to change")
        else:
            display.progress(f"snapshot of {request.commit} ({base[:12]}) taken")
        pipeline_id = find_pipeline(server, pipeline, remote.url)
        sweep(remote, clock, display)
        try:
            remote.push_base(base)
        except Unavailable as e:
            # Runs started together race on the base; the loser's push is rejected, and the winner's base serves just as well.
            if any(sign in str(e) for sign in ("incorrect old value", "stale info", "cannot lock ref")):
                display.progress(f"another run updated {BASE_BRANCH} at the same moment; that's harmless")
            else:
                display.progress(f"warning: couldn't update {BASE_BRANCH}: {e}")
        branch = f"{BRANCH_PREFIX}{ref_component(host)}/{ref_component(worktree)}/{branch_timestamp(clock())}-{nonce}"
        display.progress(f"pushing to {branch}")
        # Set before the push, which can create the branch and still fail; deleting a branch that isn't there is harmless.
        pushed = branch
        remote.push(sha, branch)
        job_id = trigger(server, pipeline_id, sha)
        display.progress(f"job {server.base_url}/jobs/{job_id}")
        followed = follow(server, job_id, display, sleep, clock, worker.PROVISION_TIMEOUT_SECONDS + worker.TIMEOUT_SECONDS + JOB_ALLOWANCE_SECONDS, host)
        status = followed.status
        display.finish()
        found_job = job_id
        artifacts = patiently(lambda: fetch_artifacts(server, found_job, {worker.RESULT_NAME, worker.OUTPUTS_NAME}), display, sleep, clock)
        result = json_of(artifacts[worker.RESULT_NAME]) if worker.RESULT_NAME in artifacts else None
        code = verdict(result, display, f"job {status}")
        # After the verdict, which a history that can't be written mustn't overturn; only a run that reached its test phase has times to file.
        if result is not None and result["phase"] == worker.PHASE_TEST:
            file_timings(request, base, result, found_job, followed.worker_name, requested, nonce, display)
        # After the verdict, which a bad archive or an unwritable --out mustn't overturn.
        if worker.OUTPUTS_NAME in artifacts:
            try:
                unpack_outputs(artifacts[worker.OUTPUTS_NAME], out_dir, display)
            except (OSError, tarfile.TarError) as e:
                display.progress(f"warning: couldn't unpack the outputs into {out_dir}: {e!r}")
    except KeyboardInterrupt:
        code, failure = EXIT_INTERRUPTED, "interrupted"
    except UsageError as e:
        code, failure = EXIT_USAGE, str(e)
    except (ServerError, Unavailable, DeadlineExceeded) as e:
        code, failure = EXIT_INFRA, f"error: {e}"
    except Exception:
        # Anything else is a bug here or a surprise from the server, never a test result, so it mustn't come out as the command's 1.
        code, failure = EXIT_INFRA, f"unexpected error:\n{traceback.format_exc()}"
    finally:
        # Cleanup comes before any output, which can itself fail (a hung-up terminal, a closed pipe). Cancel before deleting the branch: a job still queued when its branch disappears would fail on a worker anyway, wasting the slot.
        ignore_signals()
        if job_id is not None and status not in TERMINAL_STATUSES:
            try:
                server.delete(f"/api/jobs/{job_id}")
            except ServerError as e:
                warnings.append(f"warning: couldn't cancel job {job_id}: {e}")
        if pushed is not None:
            try:
                remote.delete([pushed])
            except Unavailable as e:
                warnings.append(f"warning: couldn't delete branch {pushed}: {e}")
    display.finish()
    if failure is not None:
        display.progress(failure)
    for warning in warnings:
        display.progress(warning)
    return code


def cache_root() -> str:
    # On disk, never in the temp directory, which is often a RAM tmpfs shared with everything else on the machine.
    root = os.path.join(os.environ.get("XDG_CACHE_HOME") or os.path.expanduser("~/.cache"), "buckminster-test-remote")
    os.makedirs(root, exist_ok=True)
    return root


def prune_runs(runs_dir: str, clock: Clock) -> list[str]:
    """Deletes the run directories (job log, outputs) older than RUN_KEEP_SECONDS, and returns what it couldn't delete: another run may be removing the same directory."""
    problems: list[str] = []
    for name in os.listdir(runs_dir):
        path = os.path.join(runs_dir, name)
        try:
            if clock() - os.stat(path).st_mtime > RUN_KEEP_SECONDS:
                shutil.rmtree(path)
        except OSError as e:
            problems.append(f"{path}: {e}")
    return problems


# The signals that end a run from outside; Windows has no SIGHUP.
TERMINATION_SIGNALS: tuple[signal.Signals, ...] = (signal.SIGTERM,) if sys.platform == "win32" else (signal.SIGTERM, signal.SIGHUP)


def raise_interrupt(signum: int, frame: FrameType | None) -> None:
    raise KeyboardInterrupt


def ignore_signals() -> None:
    for signum in (signal.SIGINT, *TERMINATION_SIGNALS):
        signal.signal(signum, signal.SIG_IGN)


def main() -> None:
    parser = argparse.ArgumentParser(description="Run a tool.bat command on an ilmarinen worker against a snapshot of this working tree or of a commit (build/README.md).")
    parser.add_argument("--git", default=os.environ.get(GIT_ENV), help=f"the private repository snapshots are pushed to (default: ${GIT_ENV})")
    parser.add_argument("--ilmarinen", default=os.environ.get(ILMARINEN_ENV), help=f"the ilmarinen server's URL (default: ${ILMARINEN_ENV})")
    parser.add_argument("--pipeline", default=DEFAULT_PIPELINE, help=f"the ilmarinen pipeline to trigger (default: {DEFAULT_PIPELINE})")
    parser.add_argument("--commit", help="test this commit as committed, instead of the working tree; the working tree, index and refs are untouched")
    parser.add_argument("--out", help="directory to unpack the run's outputs (failure dumps, a coverage report) into (default: next to the job log)")
    parser.add_argument("command", nargs=argparse.REMAINDER, help=f"the tool.bat command line to run, after -- (default: {' '.join(worker.DEFAULT_ARGV)})")
    options = parser.parse_args()
    argv: list[str] = options.command[1:] if options.command[:1] == ["--"] else options.command
    missing: list[str] = []
    if not options.git:
        missing.append(f"--git (or ${GIT_ENV})")
    if not options.ilmarinen:
        missing.append(f"--ilmarinen (or ${ILMARINEN_ENV})")
    if missing:
        # Required, never defaulted: this repository's own remotes are public.
        parser.error(f"missing {' and '.join(missing)}")

    for signum in TERMINATION_SIGNALS:
        signal.signal(signum, raise_interrupt)
    try:
        repo_root = git(os.getcwd(), ["rev-parse", "--show-toplevel"]).decode("utf-8").strip()
    except Unavailable as e:
        print(f"[test_remote] {e}", file=sys.stderr)
        sys.exit(EXIT_INFRA)
    nonce = secrets.token_hex(4)
    runs_dir = os.path.join(cache_root(), "runs")
    os.makedirs(runs_dir, exist_ok=True)
    pruning_problems = prune_runs(runs_dir, time.time)
    log_dir = tempfile.mkdtemp(prefix=time.strftime("%Y%m%dT%H%M%SZ-", time.gmtime()), dir=runs_dir)
    log_path = os.path.join(log_dir, "job.log")
    out_dir = os.path.abspath(options.out) if options.out else os.path.join(log_dir, "out")
    # The job's log is UTF-8, and a crash while relaying it cancels the job. Redirected on Windows, the streams default to the locale's code page, which can't encode most of it.
    for stream in (sys.stdout, sys.stderr):
        if isinstance(stream, io.TextIOWrapper):
            stream.reconfigure(encoding="utf-8")
    with open(log_path, "w", encoding="utf-8") as log:
        display = Display(repo_root, sys.stdout, sys.stderr, log)
        for problem in pruning_problems:
            display.progress(f"warning: couldn't prune an old run: {problem}")
        server = Server(options.ilmarinen, urllib_transport, time.sleep, time.time)
        request = Request(repo_root, options.commit, argv or list(worker.DEFAULT_ARGV))
        code = run(request, options.pipeline, out_dir, server, Remote(repo_root, options.git), display, time.sleep, time.time, ignore_signals, nonce, socket.gethostname(), os.path.basename(repo_root))
    try:
        display.progress(f"log: {log_path}")
    except OSError:
        # A closed pipe or a hung-up terminal mustn't turn the verdict into Python's own exit 1.
        pass
    sys.exit(code)


if __name__ == "__main__":
    main()
