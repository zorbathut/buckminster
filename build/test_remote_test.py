"""Tests for the remote test client and worker (build/test_remote.py, build/worker.py): snapshots and pushes against real git repositories in temporary directories, the client's run against a fake server, and the worker against fake commands."""

import contextlib
import hashlib
import io
import json
import os
import subprocess
import sys
import tarfile
import tempfile
import time
import unittest
from unittest import mock
from email.message import Message
from typing import Any

import test_remote
import worker

HERE = os.path.dirname(os.path.abspath(__file__))
OVERLAID = {"Dockerfile", ".dockerignore", worker.PIPELINE_SCRIPT, "worker.py"}


def sh(cwd: str, *args: str) -> str:
    return subprocess.run(list(args), cwd=cwd, check=True, capture_output=True, text=True).stdout


def write_dockerfile(repo: str, content: str) -> None:
    path = os.path.join(repo, test_remote.DOCKERFILE)
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w") as f:
        f.write(content)


def make_repo(root: str) -> str:
    repo = os.path.join(root, "repo")
    os.makedirs(repo)
    sh(repo, "git", "init", "-q", "-b", "main")
    sh(repo, "git", "config", "user.email", "test@example.invalid")
    sh(repo, "git", "config", "user.name", "Test")
    with open(os.path.join(repo, "tracked.txt"), "w") as f:
        f.write("committed\n")
    write_dockerfile(repo, "FROM committed\n")
    sh(repo, "git", "add", "-A")
    sh(repo, "git", "commit", "-q", "-m", "first")
    return repo


def tree_files(repo: str, rev: str) -> set[str]:
    return set(sh(repo, "git", "ls-tree", "-r", "--name-only", rev).split())


def quiet_display(repo: str) -> test_remote.Display:
    return test_remote.Display(repo, io.StringIO(), io.StringIO(), io.StringIO())


class Snapshot(unittest.TestCase):
    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory()
        self.repo = make_repo(self.temp.name)

    def tearDown(self) -> None:
        self.temp.cleanup()

    def head(self) -> str:
        return sh(self.repo, "git", "rev-parse", "HEAD").strip()

    def test_a_working_tree_snapshot_carries_changes_untracked_files_the_overlay_and_the_command(self) -> None:
        with open(os.path.join(self.repo, "tracked.txt"), "w") as f:
            f.write("modified\n")
        with open(os.path.join(self.repo, "untracked.txt"), "w") as f:
            f.write("new\n")
        status_before = sh(self.repo, "git", "status", "--porcelain")
        head = self.head()
        sha = test_remote.commit_snapshot(self.repo, head, True, test_remote.snapshot_message(["test"], "abcd"))
        self.assertEqual(sh(self.repo, "git", "show", f"{sha}:tracked.txt"), "modified\n")
        self.assertIn("untracked.txt", tree_files(self.repo, sha))
        self.assertTrue({f"{worker.OVERLAY_DIR}/{name}" for name in OVERLAID} <= tree_files(self.repo, sha))
        self.assertEqual(sh(self.repo, "git", "rev-parse", f"{sha}^").strip(), head)
        self.assertEqual(worker.read_argv(sh(self.repo, "git", "log", "-1", "--format=%B", sha)), ["test"])
        # The real index and refs are untouched.
        self.assertEqual(self.head(), head)
        self.assertEqual(sh(self.repo, "git", "status", "--porcelain"), status_before)

    def test_a_commit_snapshot_is_that_commits_tree_plus_the_overlay(self) -> None:
        first = self.head()
        with open(os.path.join(self.repo, "later.txt"), "w") as f:
            f.write("later\n")
        sh(self.repo, "git", "add", "later.txt")
        sh(self.repo, "git", "commit", "-q", "-m", "second")
        with open(os.path.join(self.repo, "untracked.txt"), "w") as f:
            f.write("never in a commit snapshot\n")
        sha = test_remote.commit_snapshot(self.repo, first, False, test_remote.snapshot_message(["test-all"], "abcd"))
        self.assertEqual(tree_files(self.repo, sha) - {f"{worker.OVERLAY_DIR}/{name}" for name in OVERLAID}, {"tracked.txt", test_remote.DOCKERFILE})
        self.assertEqual(sh(self.repo, "git", "rev-parse", f"{sha}^").strip(), first)

    def test_a_tree_with_an_overlay_directory_already_is_refused(self) -> None:
        os.makedirs(os.path.join(self.repo, worker.OVERLAY_DIR))
        with open(os.path.join(self.repo, worker.OVERLAY_DIR, "x"), "w") as f:
            f.write("x\n")
        with self.assertRaisesRegex(test_remote.UsageError, worker.OVERLAY_DIR):
            test_remote.commit_snapshot(self.repo, self.head(), True, "m")

    def overlaid(self, sha: str, name: str) -> str:
        return sh(self.repo, "git", "show", f"{sha}:{worker.OVERLAY_DIR}/{name}")

    def assert_image(self, sha: str, dockerfile: str) -> None:
        self.assertEqual(self.overlaid(sha, "Dockerfile"), dockerfile)
        script = self.overlaid(sha, worker.PIPELINE_SCRIPT)
        self.assertNotIn("@@", script)
        self.assertIn(f"buckminster-test-remote:{hashlib.sha256(dockerfile.encode()).hexdigest()[:16]}", script)

    def test_a_commits_image_is_its_own_dockerfile_whatever_the_checkout_has(self) -> None:
        first = self.head()
        write_dockerfile(self.repo, "FROM later\n")
        sh(self.repo, "git", "commit", "-q", "-am", "second")
        write_dockerfile(self.repo, "FROM uncommitted\n")
        self.assert_image(test_remote.commit_snapshot(self.repo, first, False, "m"), "FROM committed\n")
        self.assert_image(test_remote.commit_snapshot(self.repo, self.head(), False, "m"), "FROM later\n")

    def test_a_working_trees_image_is_its_dockerfile_as_edited(self) -> None:
        write_dockerfile(self.repo, "FROM uncommitted\n")
        self.assert_image(test_remote.commit_snapshot(self.repo, self.head(), True, "m"), "FROM uncommitted\n")

    def test_the_rest_of_the_harness_is_the_clients_even_when_the_tested_tree_has_its_own(self) -> None:
        for name in test_remote.CLIENT_FILES:
            with open(os.path.join(self.repo, "build", name), "w") as f:
                f.write("the tested tree's\n")
        sh(self.repo, "git", "add", "-A")
        sh(self.repo, "git", "commit", "-q", "-m", "a harness of its own")
        for from_working_tree in (False, True):
            sha = test_remote.commit_snapshot(self.repo, self.head(), from_working_tree, "m")
            for name in test_remote.CLIENT_FILES:
                with open(os.path.join(HERE, name), encoding="utf-8") as f:
                    expected = f.read()
                expected = expected.replace("@@IMAGE_HASH@@", hashlib.sha256(b"FROM committed\n").hexdigest()[:16])
                self.assertEqual(self.overlaid(sha, name), expected, name)


class Pushes(unittest.TestCase):
    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory()
        self.repo = make_repo(self.temp.name)
        self.bare = os.path.join(self.temp.name, "remote.git")
        sh(self.temp.name, "git", "init", "-q", "--bare", self.bare)
        self.remote = test_remote.Remote(self.repo, self.bare)

    def tearDown(self) -> None:
        self.temp.cleanup()

    def heads(self) -> set[str]:
        return {line.split("refs/heads/", 1)[1] for line in sh(self.bare, "git", "for-each-ref", "--format=%(refname)", "refs/heads").split()}

    def test_the_base_and_a_snapshot_branch_are_pushed_and_the_branch_deleted(self) -> None:
        head = sh(self.repo, "git", "rev-parse", "HEAD").strip()
        self.remote.push_base(head)
        self.remote.push(head, "ilmarinen/host/tree/20260101T000000Z-abcd")
        self.assertEqual(self.heads(), {test_remote.BASE_BRANCH, "ilmarinen/host/tree/20260101T000000Z-abcd"})
        self.remote.delete(["ilmarinen/host/tree/20260101T000000Z-abcd"])
        self.assertEqual(self.heads(), {test_remote.BASE_BRANCH})

    def test_the_sweep_deletes_only_stale_snapshot_branches(self) -> None:
        head = sh(self.repo, "git", "rev-parse", "HEAD").strip()
        now = time.time()
        stale = f"ilmarinen/other/tree/{test_remote.branch_timestamp(now - test_remote.STALE_SECONDS - 60)}-a"
        queued_long = f"ilmarinen/me/tree/{test_remote.branch_timestamp(now - test_remote.STALE_SECONDS + 60)}-b"
        fresh = f"ilmarinen/me/tree/{test_remote.branch_timestamp(now)}-c"
        for branch in (stale, queued_long, fresh, test_remote.BASE_BRANCH):
            self.remote.push(head, branch)
        test_remote.sweep(self.remote, lambda: now, quiet_display(self.repo))
        self.assertEqual(self.heads(), {queued_long, fresh, test_remote.BASE_BRANCH})


class FakeServer:
    """Answers the client's requests from a script of job states, records what it was asked, and serves the artifacts given."""

    def __init__(self, artifacts: dict[str, bytes], statuses: list[str], repo_url: str, log_404s: int = 0) -> None:
        self.artifacts = artifacts
        self.statuses = statuses
        self.repo_url = repo_url
        # How many log polls answer 404 first, as during a server redeploy.
        self.log_404s = log_404s
        self.calls: list[tuple[str, str]] = []

    def transport(self, method: str, url: str, body: bytes | None) -> tuple[int, Message, bytes]:
        path = url.split("//", 1)[1].split("/", 1)[1]
        self.calls.append((method, "/" + path))
        headers = Message()
        if path == "api/pipelines":
            return 200, headers, json.dumps([{"name": "p", "id": "pid", "repositoryId": "rid"}]).encode()
        if path == "api/repositories/rid":
            return 200, headers, json.dumps({"repoUrl": self.repo_url}).encode()
        if path == "api/pipelines/pid/trigger":
            return 200, headers, json.dumps({"id": "jid"}).encode()
        if path.startswith("api/jobs/jid/logs/chunks"):
            if self.log_404s:
                self.log_404s -= 1
                return 404, headers, b""
            status = self.statuses.pop(0) if len(self.statuses) > 1 else self.statuses[0]
            headers["X-Job-Status"] = status
            # The job's output, once: chunks after the first carry nothing new.
            first = path.endswith("after=0") and status == "Running"
            headers["X-Log-Last-Sequence"] = "1" if first or not path.endswith("after=0") else "0"
            lines = json.dumps({"t": "o", "d": f"{worker.phase_line(worker.PHASE_TEST)}\nhello /workspace/x\n"}) if first else ""
            return 200, headers, lines.encode()
        if path == "api/jobs/jid":
            return 200, headers, json.dumps({"workerName": "elsewhere"}).encode()
        if path == "api/jobs/jid/artifacts":
            return 200, headers, json.dumps([{"name": name, "id": name} for name in self.artifacts]).encode()
        if path.startswith("api/jobs/jid/artifacts/"):
            return 200, headers, self.artifacts[path.split("/")[4]]
        if method == "DELETE":
            return 200, headers, b""
        return 404, headers, b""


def outputs_archive(files: dict[str, bytes]) -> bytes:
    buffer = io.BytesIO()
    with tarfile.open(fileobj=buffer, mode="w:gz") as tar:
        for name, content in files.items():
            info = tarfile.TarInfo(name)
            info.size = len(content)
            tar.addfile(info, io.BytesIO(content))
    return buffer.getvalue()


class RecordingRemote(test_remote.Remote):
    """A Remote that records, into the server's call list, when it deletes branches, so the order of cancelling and deleting shows."""

    def __init__(self, repo_root: str, url: str, calls: list[tuple[str, str]]) -> None:
        super().__init__(repo_root, url)
        self.calls = calls

    def delete(self, branches: list[str]) -> None:
        self.calls.append(("git", "delete " + " ".join(branches)))
        super().delete(branches)


class Client(unittest.TestCase):
    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory()
        self.repo = make_repo(self.temp.name)
        os.makedirs(os.path.join(self.repo, "tools"))
        with open(os.path.join(self.repo, "tools", "test.py"), "w") as f:
            f.write("")
        sh(self.repo, "git", "add", "tools/test.py")
        sh(self.repo, "git", "commit", "-q", "-m", "a command")
        self.bare = os.path.join(self.temp.name, "remote.git")
        sh(self.temp.name, "git", "init", "-q", "--bare", self.bare)

    def tearDown(self) -> None:
        self.temp.cleanup()

    def run_with(self, server: FakeServer, out_dir: str | None = None, request: test_remote.Request | None = None) -> tuple[int, test_remote.Display]:
        display = quiet_display(self.repo)
        clock = [1_800_000_000.0]

        def sleep(seconds: float) -> None:
            clock[0] += seconds

        request = request or test_remote.Request(self.repo, None, ["test"])
        code = test_remote.run(request, "p", out_dir or os.path.join(self.temp.name, "out"), test_remote.Server("http://ilmarinen.invalid", server.transport, sleep, lambda: clock[0]), RecordingRemote(self.repo, self.bare, server.calls), display, sleep, lambda: clock[0], lambda: None, "abcd", "me", "tree")
        return code, display

    def result(self, **fields: Any) -> bytes:
        return json.dumps(fields).encode()

    def test_a_passing_run_exits_0_and_leaves_no_snapshot_branch(self) -> None:
        server = FakeServer({worker.RESULT_NAME: self.result(phase="test", exit=0, timed_out=False)}, ["Queued", "Running", "Success"], self.bare)
        code, display = self.run_with(server)
        self.assertEqual(code, test_remote.EXIT_PASS)
        out = display.out
        assert isinstance(out, io.StringIO)
        self.assertIn(f"hello {self.repo}/x", out.getvalue())
        branches = sh(self.bare, "git", "for-each-ref", "--format=%(refname)", "refs/heads").split()
        self.assertEqual(branches, [f"refs/heads/{test_remote.BASE_BRANCH}"])
        # Triggered once, never cancelled once finished, and its branch deleted.
        self.assertEqual([call[0] for call in server.calls if call[0] != "GET"], ["POST", "git"])

    def test_a_failing_command_exits_1_and_its_outputs_come_back(self) -> None:
        out = os.path.join(self.temp.name, "dumps")
        server = FakeServer({worker.RESULT_NAME: self.result(phase="test", exit=2, timed_out=False), worker.OUTPUTS_NAME: outputs_archive({"src/x/golden-failures/a.png": b"png"})}, ["Running", "Success"], self.bare)
        code, _ = self.run_with(server, out)
        self.assertEqual(code, test_remote.EXIT_FAIL)
        with open(os.path.join(out, "src/x/golden-failures/a.png"), "rb") as f:
            self.assertEqual(f.read(), b"png")

    def test_a_timing_record_is_filed_beside_its_sidecar(self) -> None:
        record = {"format": 1, "outcome": "passed"}
        server = FakeServer({worker.RESULT_NAME: self.result(phase="test", exit=0, timed_out=False, seconds=60, provision_seconds=5, timings=record)}, ["Running", "Success"], self.bare)
        code, _ = self.run_with(server)
        self.assertEqual(code, test_remote.EXIT_PASS)
        history = os.path.join(self.repo, test_remote.HISTORY_DIR)
        names = sorted(os.listdir(history))
        self.assertEqual(len(names), 2)
        self.assertTrue(names[0].endswith("-remote-abcd.json") and names[1] == names[0] + test_remote.SIDECAR_SUFFIX)
        with open(os.path.join(history, names[0]), encoding="utf-8") as f:
            self.assertEqual(json.load(f), record)
        with open(os.path.join(history, names[1]), encoding="utf-8") as f:
            sidecar = json.load(f)
        self.assertEqual((sidecar["tested_commit"], sidecar["working_tree"], sidecar["worker"], sidecar["provision_seconds"], sidecar["test_seconds"]), (sh(self.repo, "git", "rev-parse", "HEAD").strip(), True, "elsewhere", 5, 60))

    def test_a_commit_without_timing_records_files_nothing_and_says_why(self) -> None:
        server = FakeServer({worker.RESULT_NAME: self.result(phase="test", exit=0, timed_out=False, timings=None, timings_missing="no record here")}, ["Running", "Success"], self.bare)
        code, _ = self.run_with(server)
        self.assertEqual(code, test_remote.EXIT_PASS)
        self.assertFalse(os.path.exists(os.path.join(self.repo, test_remote.HISTORY_DIR)))

    def test_a_provisioning_failure_is_infrastructure(self) -> None:
        server = FakeServer({worker.RESULT_NAME: self.result(phase="provision", exit=1, timed_out=False)}, ["Running", "Success"], self.bare)
        self.assertEqual(self.run_with(server)[0], test_remote.EXIT_INFRA)

    def test_a_build_guard_that_cant_list_its_leftovers_fails_the_commit_not_the_infrastructure(self) -> None:
        server = FakeServer({worker.RESULT_NAME: self.result(phase="clean", exit=1, timed_out=False)}, ["Running", "Success"], self.bare)
        self.assertEqual(self.run_with(server)[0], test_remote.EXIT_FAIL)

    def test_a_timeout_is_a_failure(self) -> None:
        server = FakeServer({worker.RESULT_NAME: self.result(phase="test", exit=124, timed_out=True, timeout_seconds=60)}, ["Running", "Success"], self.bare)
        self.assertEqual(self.run_with(server)[0], test_remote.EXIT_FAIL)

    def test_no_result_is_infrastructure(self) -> None:
        server = FakeServer({}, ["Running", "Failed"], self.bare)
        self.assertEqual(self.run_with(server)[0], test_remote.EXIT_INFRA)

    def test_a_pipeline_building_another_repository_is_refused_before_anything_is_pushed(self) -> None:
        server = FakeServer({}, ["Success"], "https://example.invalid/other.git")
        self.assertEqual(self.run_with(server)[0], test_remote.EXIT_INFRA)
        self.assertEqual(sh(self.bare, "git", "for-each-ref", "refs/heads").strip(), "")

    def test_a_job_running_past_its_deadline_is_cancelled_before_its_branch_is_deleted(self) -> None:
        server = FakeServer({}, ["Running"], self.bare)
        code, _ = self.run_with(server)
        self.assertEqual(code, test_remote.EXIT_INFRA)
        cleanup = [call for call in server.calls if call[0] in ("DELETE", "git")]
        self.assertEqual(cleanup[0], ("DELETE", "/api/jobs/jid"))
        self.assertTrue(cleanup[1][1].startswith("delete ilmarinen/me/tree/"))
        self.assertEqual(sh(self.bare, "git", "for-each-ref", "--format=%(refname)", "refs/heads").split(), [f"refs/heads/{test_remote.BASE_BRANCH}"])

    def test_a_404_once_the_job_exists_is_waited_out_as_a_redeploy(self) -> None:
        server = FakeServer({worker.RESULT_NAME: self.result(phase="test", exit=0, timed_out=False)}, ["Running", "Success"], self.bare, log_404s=2)
        self.assertEqual(self.run_with(server)[0], test_remote.EXIT_PASS)

    def test_a_commit_is_tested_as_committed(self) -> None:
        with open(os.path.join(self.repo, "untracked.txt"), "w") as f:
            f.write("not in the commit\n")
        server = FakeServer({worker.RESULT_NAME: self.result(phase="test", exit=0, timed_out=False)}, ["Running", "Success"], self.bare)
        self.assertEqual(self.run_with(server, request=test_remote.Request(self.repo, "HEAD", ["test"]))[0], test_remote.EXIT_PASS)

    def test_mistakes_in_what_was_asked_exit_2_before_anything_is_pushed(self) -> None:
        for request in (test_remote.Request(self.repo, "no-such-commit", ["test"]), test_remote.Request(self.repo, None, ["tset"]), test_remote.Request(self.repo, "HEAD~1", ["test"])):
            server = FakeServer({}, ["Success"], self.bare)
            self.assertEqual(self.run_with(server, request=request)[0], test_remote.EXIT_USAGE, request)
            self.assertEqual(server.calls, [])
        self.assertEqual(sh(self.bare, "git", "for-each-ref", "refs/heads").strip(), "")

    def test_a_tree_without_a_dockerfile_exits_2_before_anything_is_pushed(self) -> None:
        os.remove(os.path.join(self.repo, test_remote.DOCKERFILE))
        sh(self.repo, "git", "commit", "-q", "-am", "no image")
        # The checkout having one doesn't help a commit that doesn't.
        write_dockerfile(self.repo, "FROM uncommitted\n")
        for commit in ("HEAD", None):
            if commit is None:
                os.remove(os.path.join(self.repo, test_remote.DOCKERFILE))
            server = FakeServer({}, ["Success"], self.bare)
            code, display = self.run_with(server, request=test_remote.Request(self.repo, commit, ["test"]))
            self.assertEqual(code, test_remote.EXIT_USAGE, commit)
            assert isinstance(display.err, io.StringIO)
            self.assertIn(test_remote.DOCKERFILE, display.err.getvalue())
            self.assertEqual(server.calls, [])
        self.assertEqual(sh(self.bare, "git", "for-each-ref", "refs/heads").strip(), "")

    def test_a_provisioning_timeout_is_infrastructure(self) -> None:
        server = FakeServer({worker.RESULT_NAME: self.result(phase="provision", exit=-9, timed_out=True)}, ["Running", "Success"], self.bare)
        self.assertEqual(self.run_with(server)[0], test_remote.EXIT_INFRA)


class Urls(unittest.TestCase):
    def test_remote_urls_compare_across_ssh_https_and_scp_forms(self) -> None:
        expected = test_remote.normalize_remote("https://git.example/owner/repo")
        self.assertEqual(test_remote.normalize_remote("ssh://git@git.example:222/owner/repo.git"), expected)
        self.assertEqual(test_remote.normalize_remote("git@git.example:owner/repo.git"), expected)


@unittest.skipUnless(sys.platform.startswith("linux"), "the worker runs only in its Linux image")
class Worker(unittest.TestCase):
    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory()
        self.repo = make_repo(self.temp.name)

    def tearDown(self) -> None:
        self.temp.cleanup()

    def test_the_command_line_comes_from_the_snapshot_message(self) -> None:
        self.assertEqual(worker.read_argv(test_remote.snapshot_message(["test-all"], "n")), ["test-all"])
        with self.assertRaises(ValueError):
            worker.read_argv("no command here")

    def test_a_command_past_its_timeout_is_killed_with_its_process_group(self) -> None:
        marker = os.path.join(self.temp.name, "child-alive")
        child = os.path.join(self.temp.name, "child.py")
        parent = os.path.join(self.temp.name, "parent.py")
        started = os.path.join(self.temp.name, "child-started")
        with open(child, "w") as f:
            f.write(f"import time\nopen({started!r}, 'w').close()\ntime.sleep(3)\nopen({marker!r}, 'w').close()\n")
        # The child outlives its parent's kill only if the group isn't killed with it.
        with open(parent, "w") as f:
            f.write(f"import subprocess, sys, time\nsubprocess.Popen([sys.executable, {child!r}])\ntime.sleep(60)\n")
        code, timed_out = worker.run_limited([sys.executable, parent], self.repo, dict(os.environ), 2)
        self.assertTrue(timed_out)
        self.assertTrue(os.path.exists(started), "the child never started, so its survival proves nothing")
        self.assertNotEqual(code, 0)
        time.sleep(4)
        self.assertFalse(os.path.exists(marker))

    def test_a_command_within_its_timeout_reports_its_exit(self) -> None:
        self.assertEqual(worker.run_limited([sys.executable, "-c", "raise SystemExit(5)"], self.repo, dict(os.environ), 60), (5, False))

    def test_clean_removes_strays_and_old_outputs_but_spares_ilmarinen_paths_and_ignored_caches(self) -> None:
        with open(os.path.join(self.repo, ".gitignore"), "w") as f:
            f.write("/cache/\n/build-out/\n")
        sh(self.repo, "git", "add", ".gitignore")
        sh(self.repo, "git", "commit", "-q", "-m", "ignore")
        for path in ("stray.cs", ".ilmarinen-remote/result.json", "cache/kept", "build-out/golden-failures/old.png"):
            os.makedirs(os.path.dirname(os.path.join(self.repo, path)) or self.repo, exist_ok=True)
            with open(os.path.join(self.repo, path), "w") as f:
                f.write("x")
        worker.clean(self.repo)
        self.assertFalse(os.path.exists(os.path.join(self.repo, "stray.cs")))
        self.assertTrue(os.path.exists(os.path.join(self.repo, ".ilmarinen-remote/result.json")))
        self.assertTrue(os.path.exists(os.path.join(self.repo, "cache/kept")))
        self.assertFalse(os.path.exists(os.path.join(self.repo, "build-out/golden-failures")))

    def _guard_reporting(self, uncovered: list[str]) -> None:
        # A stand-in for the tested commit's own build guard: the worker calls only uncovered_outputs(tree), whose shape the pin test below ties to the real one.
        # tools/lib is a namespace package, as the real one is.
        os.makedirs(os.path.join(self.repo, "tools", "lib"))
        with open(os.path.join(self.repo, "tools", "lib", "buildguard.py"), "w") as f:
            f.write(f"def uncovered_outputs(tree):\n    assert tree == {self.repo!r}, tree\n    return {uncovered!r}\n")
        with open(os.path.join(self.repo, ".gitignore"), "w") as f:
            f.write("/left/\n/kept/\n")
        sh(self.repo, "git", "add", ".gitignore", "tools")
        sh(self.repo, "git", "commit", "-q", "-m", "guard")
        for path in ("left/over/a.dll", "kept/cache/b.bin"):
            os.makedirs(os.path.dirname(os.path.join(self.repo, path)), exist_ok=True)
            with open(os.path.join(self.repo, path), "w") as f:
                f.write("x")

    def test_clean_removes_exactly_what_the_commits_build_guard_reports_uncovered(self) -> None:
        self._guard_reporting(["left/over/"])
        worker.clean(self.repo)
        self.assertFalse(os.path.exists(os.path.join(self.repo, "left/over")))
        self.assertTrue(os.path.exists(os.path.join(self.repo, "kept/cache/b.bin")))

    def test_clean_leaves_ignored_files_alone_in_a_commit_without_a_build_guard(self) -> None:
        with open(os.path.join(self.repo, ".gitignore"), "w") as f:
            f.write("/left/\n")
        sh(self.repo, "git", "add", ".gitignore")
        sh(self.repo, "git", "commit", "-q", "-m", "no guard")
        os.makedirs(os.path.join(self.repo, "left"))
        with open(os.path.join(self.repo, "left", "a.dll"), "w") as f:
            f.write("x")
        worker.clean(self.repo)
        self.assertTrue(os.path.exists(os.path.join(self.repo, "left/a.dll")))

    def test_clean_fails_when_the_build_guard_cant_say(self) -> None:
        self._guard_reporting([])
        with open(os.path.join(self.repo, "tools", "lib", "buildguard.py"), "w") as f:
            f.write("def uncovered_outputs(tree):\n    raise RuntimeError('no evidence')\n")
        with self.assertRaisesRegex(worker.GuardError, "no evidence"):
            worker.clean(self.repo)

    def test_clean_refuses_a_listed_path_outside_the_tree(self) -> None:
        for listed in ("", ".", "../elsewhere", "left/../..", "/etc"):
            with self.subTest(listed=listed):
                self.tearDown()
                self.setUp()
                self._guard_reporting([listed])
                with self.assertRaises(worker.GuardError):
                    worker.clean(self.repo)
                self.assertTrue(os.path.exists(os.path.join(self.repo, "kept/cache/b.bin")))

    def test_a_build_guard_failure_is_the_runs_verdict(self) -> None:
        self._guard_reporting([])
        with open(os.path.join(self.repo, "tools", "lib", "buildguard.py"), "w") as f:
            f.write("def uncovered_outputs(tree):\n    raise RuntimeError('no evidence')\n")
        sh(self.repo, "git", "commit", "-q", "-am", test_remote.snapshot_message(["test-all"], "n"))
        with contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(worker.work(self.repo, dict(os.environ))["phase"], worker.PHASE_CLEAN)

    def test_provisioning_comes_before_the_command_and_its_failure_is_told_apart(self) -> None:
        self._guard_reporting([])
        sh(self.repo, "git", "commit", "-q", "--allow-empty", "-m", test_remote.snapshot_message(["test", "--native"], "n"))
        tool = os.path.join(self.repo, "tool.bat")
        provision, command = [tool, "provision", "--resolve", "test"], [tool, "test", "--native"]
        for exits, phase, expected in (([0, 1], worker.PHASE_TEST, [provision, command]), ([1], worker.PHASE_PROVISION, [provision])):
            with self.subTest(phase=phase), contextlib.redirect_stdout(io.StringIO()):
                with mock.patch.object(worker, "run_limited", side_effect=[(code, False) for code in exits]) as ran:
                    result = worker.work(self.repo, dict(os.environ))
                self.assertEqual((result["phase"], result["exit"]), (phase, 1))
                self.assertEqual([call.args[0] for call in ran.call_args_list], expected)

    def test_the_tool_has_the_option_the_worker_provisions_with(self) -> None:
        with open(os.path.join(HERE, "..", "tools", "provision.py"), encoding="utf-8") as f:
            self.assertIn('"--resolve"', f.read())

    def test_outputs_are_packed_with_their_paths(self) -> None:
        for path in ("a/golden-failures/x.png", "b/c/smoke-failures/y.png", "a/elsewhere/z.png"):
            os.makedirs(os.path.dirname(os.path.join(self.repo, path)), exist_ok=True)
            with open(os.path.join(self.repo, path), "w") as f:
                f.write("x")
        archive = os.path.join(self.temp.name, "out.tar.gz")
        self.assertEqual(worker.pack_outputs(self.repo, archive), 2)
        with tarfile.open(archive) as tar:
            self.assertEqual(sorted(tar.getnames()), ["a/golden-failures/x.png", "b/c/smoke-failures/y.png"])

    def test_the_coverage_report_is_an_output(self) -> None:
        # The worker can't import the tooling it runs (it runs from the overlay, before the tested tree is trusted), so the name is pinned here; check runs these tests with tools/ on the path.
        from lib import coverage

        self.assertIn(coverage.REPORT_DIR_NAME, worker.OUTPUT_DIR_NAMES)

    def test_build_jobs_are_capped_by_cpus_and_memory(self) -> None:
        gib = 1024 ** 3
        self.assertEqual(worker.build_jobs(64 * gib, 32, 8), 8)
        self.assertEqual(worker.build_jobs(64 * gib, 4, 8), 4)
        self.assertEqual(worker.build_jobs(15 * gib, 32, 8), 5)
        self.assertEqual(worker.build_jobs(1 * gib, 32, 8), 1)

    def test_the_timing_record_is_carried_whole_or_its_absence_explained(self) -> None:
        path = os.path.join(self.temp.name, worker.TIMINGS_NAME)
        missing = worker.collect_timings(path)
        self.assertIsNone(missing["timings"])
        self.assertTrue(missing["timings_missing"])
        with open(path, "w", encoding="utf-8") as f:
            json.dump({"format": 1}, f)
        self.assertEqual(worker.collect_timings(path), {"timings": {"format": 1}})


class Timing(unittest.TestCase):
    def test_the_harness_agrees_with_test_all_on_the_record(self) -> None:
        # This directory can't import tools/lib (it runs before the tool's venv exists), so the names it shares with lib/timing.py are spelled twice.
        with mock.patch.object(sys, "path", [*sys.path, os.path.normpath(os.path.join(HERE, "..", "tools"))]):
            from lib import timing
            from lib import timingrecord

        self.assertEqual(worker.TIMING_RECORD_ENV, timing.RECORD_ENV)
        self.assertEqual(test_remote.HISTORY_DIR, timingrecord.HISTORY_DIR)


class RealBuildGuard(unittest.TestCase):
    def test_the_worker_lists_this_trees_uncovered_outputs_with_the_bare_interpreter(self) -> None:
        # The real tools/, under the interpreter without the tools' venv, as the image runs it before provisioning: the build guard's whole import closure must be stdlib only and print nothing, and its answer must be paths inside the tree.
        root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
        with mock.patch.object(worker.sys, "executable", getattr(sys, "_base_executable", sys.executable)):
            found = worker.find_uncovered(root)
        for path in found:
            self.assertTrue(path.startswith(root + os.sep), path)


class GitLocation(unittest.TestCase):
    def test_check_keeps_the_same_overrides_out_of_the_unit_tests(self) -> None:
        # tools/check.py lists them inline (it can't import this directory's modules); its unit tests build repositories with git, which these would redirect into the real one.
        with open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "tools", "check.py"), encoding="utf-8") as f:
            check = f.read()
        for name in test_remote.GIT_LOCATION_VARS:
            self.assertIn(f'"{name}"', check)

if __name__ == "__main__":
    unittest.main()
