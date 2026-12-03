"""Unit tests for the provisioning machinery: the install root and its worktree link, the user-wide opt-in and its question, and the artifact installer."""

import io
import os
import re
import stat
import subprocess
import sys
import tempfile
import unittest
import zipfile
from collections.abc import Callable
from unittest import mock

from lib import provision
from lib import toolchains
from lib import util


def _session(repo: str, interactive: bool = False, answers: list[str] | None = None) -> provision.Session:
    pending = list(answers or [])
    asked: Callable[[str], str] = lambda prompt: pending.pop(0)
    return provision.Session(repo, interactive=interactive, ask=asked)


class _TempCache(unittest.TestCase):
    """Points the user cache (XDG_CACHE_HOME) at a temp dir, so the marker and the user-wide root are the test's own."""

    def setUp(self) -> None:
        self._temp = tempfile.TemporaryDirectory()
        self.home = self._temp.name
        patcher = mock.patch.dict(os.environ, {"XDG_CACHE_HOME": os.path.join(self.home, "cache"), "LOCALAPPDATA": os.path.join(self.home, "cache")})
        patcher.start()
        self.addCleanup(patcher.stop)
        # A run under a git hook or `git rebase -x` inherits GIT_DIR and friends, which would aim the git commands here (and main_checkout's) at the enclosing repository: a `git init` there flips it to bare.
        for variable in [name for name in os.environ if name.startswith("GIT_")]:
            del os.environ[variable]
        self.addCleanup(self._temp.cleanup)
        # A plain directory, no git: its own main checkout.
        self.repo = os.path.join(self.home, "repo")
        os.makedirs(self.repo)
        # Prompts print; keep the test output to the runner's.
        quiet = mock.patch("sys.stdout", new_callable=io.StringIO)
        quiet.start()
        self.addCleanup(quiet.stop)


class InstallRoot(_TempCache):
    def test_a_tree_without_git_is_its_own_main_checkout(self) -> None:
        self.assertEqual(provision.local_root(self.repo), os.path.join(self.repo, provision.LOCAL_DIRNAME))

    @unittest.skipUnless(sys.platform.startswith("linux"), "worktree links are symlinks here; Windows junctions are covered by CI's build job")
    def test_a_worktree_links_its_tools_to_the_main_checkouts(self) -> None:
        git = ["git", "-c", "user.name=t", "-c", "user.email=t@t", "-c", "init.defaultBranch=main"]
        subprocess.run(git + ["init", "-q", self.repo], check=True)
        subprocess.run(git + ["-C", self.repo, "commit", "-q", "--allow-empty", "-m", "x"], check=True)
        worktree = os.path.join(self.home, "worktree")
        subprocess.run(git + ["-C", self.repo, "worktree", "add", "-q", "--detach", worktree], check=True)
        self.assertEqual(os.path.realpath(provision.main_checkout(worktree)), os.path.realpath(self.repo))
        provision.ensure_worktree_link(worktree)
        link = os.path.join(worktree, provision.LOCAL_DIRNAME)
        self.assertTrue(os.path.islink(link))
        self.assertEqual(os.path.realpath(link), os.path.realpath(os.path.join(self.repo, provision.LOCAL_DIRNAME)))
        # Idempotent: the invariant is checked every run.
        provision.ensure_worktree_link(worktree)

    @unittest.skipUnless(sys.platform.startswith("linux"), "as above")
    def test_a_worktree_with_its_own_tools_dir_is_refused(self) -> None:
        git = ["git", "-c", "user.name=t", "-c", "user.email=t@t", "-c", "init.defaultBranch=main"]
        subprocess.run(git + ["init", "-q", self.repo], check=True)
        subprocess.run(git + ["-C", self.repo, "commit", "-q", "--allow-empty", "-m", "x"], check=True)
        worktree = os.path.join(self.home, "worktree")
        subprocess.run(git + ["-C", self.repo, "worktree", "add", "-q", "--detach", worktree], check=True)
        os.makedirs(os.path.join(worktree, provision.LOCAL_DIRNAME))
        with self.assertRaises(provision.Abort):
            provision.ensure_worktree_link(worktree)


class Locking(_TempCache):
    def test_the_lock_is_reentrant_within_a_session_and_keyed_by_real_path(self) -> None:
        session = _session(self.repo)
        root = provision.local_root(self.repo)
        os.makedirs(root)
        alias = os.path.join(self.home, "alias")
        os.symlink(root, alias)
        # An install inside an install (the wasm workload right after its SDK) takes the same root's lock again; without re-entrancy this hangs.
        with session.lock(root):
            with session.lock(alias):
                with session.lock(root):
                    pass
        # Released: a fresh session can take it.
        with _session(self.repo).lock(root):
            pass


class UserWideOptIn(_TempCache):
    def test_the_marker_exists_only_for_user_wide(self) -> None:
        self.assertFalse(provision.user_wide_selected())
        provision.set_user_wide(True)
        self.assertTrue(provision.user_wide_selected())
        provision.set_user_wide(False)
        self.assertFalse(provision.user_wide_selected())
        # Clearing an absent marker is a no-op.
        provision.set_user_wide(False)

    def test_a_stored_opt_in_answers_without_asking(self) -> None:
        provision.set_user_wide(True)
        session = _session(self.repo, interactive=True, answers=[])
        self.assertTrue(session.installs_user_wide())

    def test_an_interactive_run_asks_once_and_stores_only_user_wide(self) -> None:
        session = _session(self.repo, interactive=True, answers=["l"])
        self.assertFalse(session.installs_user_wide())
        self.assertFalse(session.installs_user_wide())
        self.assertFalse(provision.user_wide_selected())
        session = _session(self.repo, interactive=True, answers=["u"])
        self.assertTrue(session.installs_user_wide())
        self.assertTrue(provision.user_wide_selected())

    def test_without_a_terminal_installs_go_local_unasked(self) -> None:
        self.assertFalse(_session(self.repo, interactive=False, answers=[]).installs_user_wide())
        self.assertFalse(provision.user_wide_selected())


def _zip_with_executable(path: str, probe: str) -> None:
    with zipfile.ZipFile(path, "w") as bundle:
        info = zipfile.ZipInfo(probe)
        info.external_attr = (stat.S_IFREG | 0o755) << 16
        bundle.writestr(info, "#!/bin/sh\n")


class Artifacts(_TempCache):
    def _artifact(self, archive: str, probe: str, digest: str | None = None) -> provision.Artifact:
        asset = provision.Asset(url="file://" + archive, probe=probe)
        return provision.Artifact(name="thing", version="1.0", assets={provision.platform_key(): asset}, unsupported="[unsupported]", sha256=None if digest is None else (lambda _: digest))

    def test_installs_locally_keeping_the_executable_bit(self) -> None:
        archive = os.path.join(self.home, "thing.zip")
        _zip_with_executable(archive, "thing-1.0/bin/thing")
        dest = provision.resolve_artifact(_session(self.repo), self._artifact(archive, os.path.join("thing-1.0", "bin", "thing")))
        self.assertEqual(dest, os.path.join(provision.local_root(self.repo), "thing", "1.0"))
        self.assertTrue(os.access(os.path.join(dest, "thing-1.0", "bin", "thing"), os.X_OK))
        # Nothing left staged beside it.
        self.assertEqual(os.listdir(os.path.dirname(dest)), ["1.0"])

    def test_an_existing_user_wide_install_is_used_rather_than_installing(self) -> None:
        existing = os.path.join(provision.user_cache_root(), "thing", "1.0", "probe")
        os.makedirs(os.path.dirname(existing))
        open(existing, "w").close()
        artifact = self._artifact(os.path.join(self.home, "absent.zip"), "probe")
        self.assertEqual(provision.resolve_artifact(_session(self.repo), artifact), os.path.dirname(existing))

    def test_a_user_wide_opt_in_installs_into_the_user_cache(self) -> None:
        provision.set_user_wide(True)
        archive = os.path.join(self.home, "thing.zip")
        _zip_with_executable(archive, "probe")
        dest = provision.resolve_artifact(_session(self.repo), self._artifact(archive, "probe"))
        self.assertEqual(dest, os.path.join(provision.user_cache_root(), "thing", "1.0"))

    def test_a_checksum_mismatch_is_refused_and_cleaned_up(self) -> None:
        archive = os.path.join(self.home, "thing.zip")
        _zip_with_executable(archive, "probe")
        with self.assertRaises(provision.Abort):
            provision.resolve_artifact(_session(self.repo), self._artifact(archive, "probe", digest="0" * 64))
        self.assertEqual(os.listdir(os.path.join(provision.local_root(self.repo), "thing")), [])

    def test_a_matching_checksum_installs(self) -> None:
        archive = os.path.join(self.home, "thing.zip")
        _zip_with_executable(archive, "probe")
        provision.resolve_artifact(_session(self.repo), self._artifact(archive, "probe", digest=provision.sha256_of(archive)))

    def test_an_incomplete_install_is_replaced(self) -> None:
        dest = os.path.join(provision.local_root(self.repo), "thing", "1.0")
        os.makedirs(os.path.join(dest, "leftover"))
        archive = os.path.join(self.home, "thing.zip")
        _zip_with_executable(archive, "probe")
        self.assertEqual(provision.resolve_artifact(_session(self.repo), self._artifact(archive, "probe")), dest)
        self.assertEqual(sorted(os.listdir(dest)), ["probe"])

    @unittest.skipUnless(sys.platform.startswith("linux"), "zip symlink entries become real symlinks on POSIX")
    def test_zip_symlinks_stay_symlinks(self) -> None:
        archive = os.path.join(self.home, "links.zip")
        with zipfile.ZipFile(archive, "w") as bundle:
            bundle.writestr("pkg/Versions/A/lib", "data")
            link = zipfile.ZipInfo("pkg/Versions/Current")
            link.external_attr = (stat.S_IFLNK | 0o777) << 16
            bundle.writestr(link, "A")
        into = os.path.join(self.home, "out")
        provision.extract(archive, into)
        current = os.path.join(into, "pkg", "Versions", "Current")
        self.assertTrue(os.path.islink(current))
        self.assertEqual(os.readlink(current), "A")

    def test_an_archive_missing_its_probe_is_refused(self) -> None:
        archive = os.path.join(self.home, "thing.zip")
        _zip_with_executable(archive, "elsewhere")
        with self.assertRaises(provision.Abort):
            provision.resolve_artifact(_session(self.repo), self._artifact(archive, "probe"))


class BuildScriptAgreement(unittest.TestCase):
    """webgpu-sys's build.rs resolves wgpu-native for bare cargo runs and must look where the tool installs it."""

    def test_build_rs_names_the_same_roots(self) -> None:
        with open(os.path.join(util.repo_root(), "src", "webgpu-sys", "build.rs"), "r", encoding="utf-8") as handle:
            source = handle.read()
        local = re.search(r'const LOCAL_DIRNAME: &str = "([^"]+)";', source)
        name = re.search(r'const ARTIFACT_NAME: &str = "([^"]+)";', source)
        assert local is not None and name is not None
        self.assertEqual(local.group(1), provision.LOCAL_DIRNAME)
        self.assertEqual(name.group(1), toolchains.wgpu_native_artifact().name)
        # The user cache root's last component; the platform dirs above it mirror user_cache_root's.
        self.assertEqual(os.path.basename(provision.user_cache_root()), "buckminster")
        self.assertIn('root.join("buckminster")', source)


if __name__ == "__main__":
    unittest.main()
