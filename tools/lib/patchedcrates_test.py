"""Unit tests for the patched crates: reading a series and refusing malformed ones, the key, making a tree from a .crate (exactly, outside any repository, under a hostile git config, without an identity), refusing an edited tree, the generated config, the manifest and lock checks, and the cargo behaviour the scheme leans on, against the real cargo."""

import hashlib
import io
import json
import os
import shutil
import stat
import subprocess
import tarfile
import tempfile
import unittest
from collections.abc import Callable
from unittest import mock

from lib import patchedcrates
from lib import provision
from lib import rustc
from lib import util

_LIB = "pub fn answer() -> u32 {\n    41\n}\n"
_PATCH_ONE = """From 0000000000000000000000000000000000000000 Mon Sep 17 00:00:00 2001
From: Upstream <upstream@example.com>
Subject: [PATCH] Fix the answer

---
diff --git a/src/lib.rs b/src/lib.rs
--- a/src/lib.rs
+++ b/src/lib.rs
@@ -1,3 +1,3 @@
 pub fn answer() -> u32 {
-    41
+    42
 }
"""
# Adds a line ending in whitespace, which a user's apply.whitespace=error would refuse and =fix would rewrite.
_PATCH_TWO = """diff --git a/src/lib.rs b/src/lib.rs
--- a/src/lib.rs
+++ b/src/lib.rs
@@ -1,3 +1,4 @@
 pub fn answer() -> u32 {
     42
 }
+// trailing\x20\x20\x20
"""


def _crate_bytes(name: str, version: str, lib: str) -> bytes:
    """A .crate as crates.io serves it: a gzipped tar of <name>-<version>/."""
    buffer = io.BytesIO()
    with tarfile.open(fileobj=buffer, mode="w:gz") as bundle:
        for relative, text in ((f"{name}-{version}/Cargo.toml", f'[package]\nname = "{name}"\nversion = "{version}"\nedition = "2021"\n\n[lib]\npath = "src/lib.rs"\n'), (f"{name}-{version}/src/lib.rs", lib)):
            data = text.encode("utf-8")
            info = tarfile.TarInfo(relative)
            info.size = len(data)
            bundle.addfile(info, io.BytesIO(data))
    return buffer.getvalue()


def _write(path: str, text: str) -> None:
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8", newline="\n") as handle:
        handle.write(text)


def _remove_read_only(path: str) -> None:
    """Removes one of a tree's read-only files, as a user would: Windows refuses to delete a read-only file until it's writable."""
    os.chmod(path, stat.S_IRUSR | stat.S_IWUSR)
    os.remove(path)


class _Fixture:
    """A repo with one series (fake 1.0.0, two patches), its manifest and lock, and install roots of its own; downloads are served from memory."""

    def __init__(self, test: unittest.TestCase, inside_repository: bool = False) -> None:
        self.base = tempfile.mkdtemp()
        test.addCleanup(provision.remove_tree, self.base)
        self.repo = os.path.join(self.base, "repo")
        self.local = os.path.join(self.repo, ".tools")
        self.user = os.path.join(self.base, "user-cache")
        if inside_repository:
            # As the main checkout's .tools/ is: inside a work tree, where git apply would take paths from the repository's root.
            subprocess.run(["git", "init", "--quiet", self.repo], check=True)
        self.crate = _crate_bytes("fake", "1.0.0", _LIB)
        self.checksum = hashlib.sha256(self.crate).hexdigest()
        self.series_dir = os.path.join(self.repo, "src", "patches", "fake+1.0.0")
        _write(os.path.join(self.repo, "src", "patches", "Cargo.toml"), "[PLACEHOLDER]\n")
        _write(os.path.join(self.series_dir, "sha256"), self.checksum + "\n")
        _write(os.path.join(self.series_dir, "0001-fix-the-answer.patch"), _PATCH_ONE)
        _write(os.path.join(self.series_dir, "0002-trailing-comment.patch"), _PATCH_TWO)
        _write(os.path.join(self.repo, "src", "Cargo.toml"), '[workspace]\n\n[patch.crates-io]\nfake = { path = "patches" }\n')
        _write(os.path.join(self.repo, "src", "Cargo.lock"), 'version = 4\n\n[[package]]\nname = "fake"\nversion = "1.0.0"\n')
        os.makedirs(os.path.join(self.repo, "src", ".cargo"))
        self.downloads = 0
        for patcher in (mock.patch.object(provision, "local_root", return_value=self.local), mock.patch.object(provision, "user_cache_root", return_value=self.user), mock.patch.object(provision, "download", side_effect=self._download)):
            patcher.start()
            test.addCleanup(patcher.stop)
        self.session = provision.Session(self.repo, interactive=False, assume_yes=True)

    def _download(self, url: str, dest: str) -> None:
        self.downloads += 1
        assert url == "https://static.crates.io/crates/fake/fake-1.0.0.crate", url
        with open(dest, "wb") as handle:
            handle.write(self.crate)

    def series(self) -> patchedcrates.Series:
        (one,) = patchedcrates.read_series(self.repo)
        return one


class ReadSeries(unittest.TestCase):
    def test_a_series_reads_with_its_patches_in_number_order(self) -> None:
        fixture = _Fixture(self)
        one = fixture.series()
        self.assertEqual((one.name, one.version, one.checksum), ("fake", "1.0.0", fixture.checksum))
        self.assertEqual(one.patch_names(), ["0001-fix-the-answer.patch", "0002-trailing-comment.patch"])

    def test_malformed_series_are_refused(self) -> None:
        cases: list[tuple[str, Callable[[str], object]]] = [
            ("a stray file", lambda d: _write(os.path.join(d, "notes.txt"), "x")),
            ("an unnumbered patch", lambda d: _write(os.path.join(d, "fix.patch"), "x")),
            ("a repeated number", lambda d: _write(os.path.join(d, "0001-again.patch"), "x")),
            ("a bad checksum", lambda d: _write(os.path.join(d, "sha256"), "nothex\n")),
            ("no checksum", lambda d: os.remove(os.path.join(d, "sha256"))),
            ("no patches", lambda d: [os.remove(os.path.join(d, name)) for name in os.listdir(d) if name.endswith(".patch")]),
            ("a badly named series", lambda d: os.rename(d, os.path.join(os.path.dirname(d), "fake-1.0.0"))),
            ("a stray file beside the series", lambda d: _write(os.path.join(os.path.dirname(d), "README"), "x")),
            ("two versions of one crate", lambda d: shutil.copytree(d, os.path.join(os.path.dirname(d), "fake+1.0.1"))),
        ]
        for case, change in cases:
            with self.subTest(case):
                fixture = _Fixture(self)
                change(fixture.series_dir)
                with self.assertRaises(patchedcrates.SeriesError):
                    patchedcrates.read_series(fixture.repo)

    def test_the_key_moves_with_every_input_and_only_with_them(self) -> None:
        fixture = _Fixture(self)
        key = fixture.series().key()
        self.assertEqual(fixture.series().key(), key)
        changes: list[tuple[str, Callable[[str], object]]] = [
            ("a patch's bytes", lambda d: _write(os.path.join(d, "0002-trailing-comment.patch"), _PATCH_TWO + "\n")),
            ("a patch's name", lambda d: os.rename(os.path.join(d, "0002-trailing-comment.patch"), os.path.join(d, "0003-trailing-comment.patch"))),
            ("the checksum", lambda d: _write(os.path.join(d, "sha256"), "0" * 64 + "\n")),
            ("the version", lambda d: os.rename(d, os.path.join(os.path.dirname(d), "fake+1.0.1"))),
        ]
        for case, change in changes:
            with self.subTest(case):
                changed = _Fixture(self)
                change(changed.series_dir)
                self.assertNotEqual(changed.series().key(), key)


class Trees(unittest.TestCase):
    def _lib(self, tree: str) -> str:
        with open(os.path.join(tree, "src", "lib.rs"), encoding="utf-8") as handle:
            return handle.read()

    def test_a_tree_is_the_crate_with_the_series_applied_and_is_reused(self) -> None:
        fixture = _Fixture(self)
        trees = patchedcrates.ensure(fixture.session)
        ((series, tree),) = trees
        self.assertEqual(self._lib(tree), "pub fn answer() -> u32 {\n    42\n}\n// trailing   \n")
        self.assertTrue(tree.startswith(os.path.realpath(fixture.local)))
        self.assertEqual(os.path.basename(tree), series.tree_dirname())
        self.assertFalse(os.stat(os.path.join(tree, "src", "lib.rs")).st_mode & stat.S_IWUSR, "a tree's files are read-only")
        self.assertEqual(patchedcrates.ensure(fixture.session), trees)
        self.assertEqual(fixture.downloads, 1)

    def test_it_applies_inside_an_enclosing_repository_without_an_identity_or_the_users_config(self) -> None:
        fixture = _Fixture(self, inside_repository=True)
        hostile = os.path.join(fixture.base, "hostile.gitconfig")
        _write(hostile, "[apply]\n\twhitespace = error\n[core]\n\tautocrlf = true\n")
        # No identity anywhere: HOME without a gitconfig, and no author or committer variables.
        environment = {"GIT_CONFIG_GLOBAL": hostile, "HOME": fixture.base, "GIT_AUTHOR_NAME": "", "GIT_COMMITTER_NAME": "", "EMAIL": ""}
        with mock.patch.dict(os.environ, environment):
            ((_series, tree),) = patchedcrates.ensure(fixture.session)
        self.assertEqual(self._lib(tree), "pub fn answer() -> u32 {\n    42\n}\n// trailing   \n")

    def test_a_patch_that_doesnt_apply_is_refused_and_leaves_no_tree(self) -> None:
        fixture = _Fixture(self)
        _write(os.path.join(fixture.series_dir, "0003-stale.patch"), _PATCH_ONE)
        with self.assertRaisesRegex(provision.Abort, "0003-stale.patch"):
            patchedcrates.ensure(fixture.session)
        trees = os.path.join(fixture.local, patchedcrates.TREES_DIRNAME)
        self.assertEqual(os.listdir(trees), [])

    def test_a_download_that_doesnt_match_the_pin_is_refused(self) -> None:
        fixture = _Fixture(self)
        fixture.crate = _crate_bytes("fake", "1.0.0", "tampered\n")
        with self.assertRaisesRegex(provision.Abort, "refusing it"):
            patchedcrates.ensure(fixture.session)
        self.assertFalse(os.path.exists(os.path.join(fixture.local, patchedcrates.CRATES_DIRNAME, "fake", "1.0.0", "fake-1.0.0.crate")))

    def test_a_new_patch_makes_a_new_tree_from_the_kept_download(self) -> None:
        fixture = _Fixture(self)
        ((_series, first),) = patchedcrates.ensure(fixture.session)
        os.remove(os.path.join(fixture.series_dir, "0002-trailing-comment.patch"))
        ((_series, second),) = patchedcrates.ensure(fixture.session)
        self.assertNotEqual(first, second)
        self.assertEqual(self._lib(second), "pub fn answer() -> u32 {\n    42\n}\n")
        self.assertEqual(fixture.downloads, 1, "offline after one download")

    def test_an_edited_tree_is_refused_naming_the_file_and_never_rebuilt(self) -> None:
        fixture = _Fixture(self)
        ((_series, tree),) = patchedcrates.ensure(fixture.session)
        lib = os.path.join(tree, "src", "lib.rs")
        os.chmod(lib, stat.S_IRUSR | stat.S_IWUSR)
        _write(lib, "edited\n")
        with self.assertRaisesRegex(provision.Abort, "src/lib.rs"):
            patchedcrates.ensure(fixture.session)
        self.assertEqual(self._lib(tree), "edited\n")
        provision.remove_tree(tree)
        ((_series, again),) = patchedcrates.ensure(fixture.session)
        self.assertEqual(again, tree, "a deleted tree is made again under the same key")

    def test_a_file_added_to_a_tree_doesnt_count_but_a_removed_one_does(self) -> None:
        fixture = _Fixture(self)
        ((_series, tree),) = patchedcrates.ensure(fixture.session)
        # What an editor or Finder leaves beside a file it opened.
        _write(os.path.join(tree, "src", ".lib.rs.swp"), "swap")
        self.assertEqual(patchedcrates.ensure(fixture.session)[0][1], tree)
        _remove_read_only(os.path.join(tree, "Cargo.toml"))
        with self.assertRaisesRegex(provision.Abort, "Cargo.toml"):
            patchedcrates.ensure(fixture.session)

    def test_a_tree_without_its_digest_is_made_again(self) -> None:
        fixture = _Fixture(self)
        ((_series, tree),) = patchedcrates.ensure(fixture.session)
        # As a partial delete leaves it: Windows' rmdir /s skips the read-only files.
        _remove_read_only(os.path.join(tree, patchedcrates.TREE_STATE_DIRNAME, "digest"))
        ((_series, again),) = patchedcrates.ensure(fixture.session)
        self.assertEqual(again, tree)
        self.assertEqual(self._lib(tree), "pub fn answer() -> u32 {\n    42\n}\n// trailing   \n")
        self.assertEqual(fixture.downloads, 1)

    def test_a_kept_download_that_doesnt_match_is_replaced(self) -> None:
        fixture = _Fixture(self)
        kept = os.path.join(fixture.local, patchedcrates.CRATES_DIRNAME, "fake", "1.0.0", "fake-1.0.0.crate")
        os.makedirs(os.path.dirname(kept))
        with open(kept, "wb") as handle:
            handle.write(b"truncated")
        patchedcrates.ensure(fixture.session)
        self.assertEqual(provision.sha256_of(kept), fixture.checksum)
        self.assertEqual(fixture.downloads, 1)

    def test_a_tree_in_the_user_cache_is_used(self) -> None:
        fixture = _Fixture(self)
        with mock.patch.object(fixture.session, "installs_user_wide", return_value=True):
            ((_series, tree),) = patchedcrates.ensure(fixture.session)
        self.assertTrue(tree.startswith(os.path.realpath(fixture.user)))
        self.assertEqual(patchedcrates.ensure(fixture.session)[0][1], tree)


class Config(unittest.TestCase):
    def test_the_config_points_cargo_at_the_trees_with_slashes_and_names_them_for_the_tripwire(self) -> None:
        series = patchedcrates.Series(name="fake", version="1.0.0", checksum="0" * 64, directory="", patches=(), checksum_file=b"")
        text = patchedcrates.config_text([(series, os.path.join("C:" + os.sep + "tools", 'we"ird'))])
        self.assertIn("[patch.crates-io]", text)
        self.assertIn('fake = { path = "C:/tools/we\\"ird" }', text)
        self.assertIn(f'{patchedcrates.ENV_VAR} = "C:/tools/we\\"ird"', text)

    def test_without_series_the_config_patches_nothing(self) -> None:
        text = patchedcrates.config_text([])
        self.assertNotIn("[patch", text)
        self.assertNotIn(patchedcrates.ENV_VAR, text)

    def test_an_unchanged_config_isnt_rewritten(self) -> None:
        fixture = _Fixture(self)
        patchedcrates.ensure(fixture.session)
        path = patchedcrates.config_path(fixture.repo)
        os.utime(path, (1, 1))
        patchedcrates.ensure(fixture.session)
        self.assertEqual(os.stat(path).st_mtime, 1)


class Consistency(unittest.TestCase):
    def _series(self, name: str = "fake", version: str = "1.0.0") -> list[patchedcrates.Series]:
        return [patchedcrates.Series(name=name, version=version, checksum="0" * 64, directory="", patches=(patchedcrates.Patch(name="0001-x.patch", data=b""),), checksum_file=b"")]

    def test_the_manifests_placeholder_entries_must_be_the_series(self) -> None:
        patchedcrates.check_manifest('[patch.crates-io]\nfake = { path = "patches" }\nother = { git = "x" }\n', self._series())
        for case, manifest in [("no entry", "[patch.crates-io]\n"), ("an entry without a series", '[patch.crates-io]\nfake = { path = "patches" }\nmore = { path = "patches" }\n'), ("an entry in another section", '[dependencies]\nfake = { path = "patches" }\n')]:
            with self.subTest(case), self.assertRaises(patchedcrates.SeriesError):
                patchedcrates.check_manifest(manifest, self._series())

    def test_the_lock_must_build_the_patched_tree(self) -> None:
        patchedcrates.check_lock('[[package]]\nname = "fake"\nversion = "1.0.0"\n\n[[package]]\nname = "x"\nversion = "2.0.0"\nsource = "registry+y"\n', self._series())
        for case, lock in [
            ("crates.io's crate", '[[package]]\nname = "fake"\nversion = "1.0.0"\nsource = "registry+https://github.com/rust-lang/crates.io-index"\nchecksum = "abc"\n'),
            ("another version", '[[package]]\nname = "fake"\nversion = "0.9.0"\n'),
            ("the patch unused", '[[package]]\nname = "fake"\nversion = "1.0.0"\nsource = "registry+y"\n\n[[patch.unused]]\nname = "fake"\nversion = "1.0.0"\n'),
            ("absent", '[[package]]\nname = "x"\nversion = "1.0.0"\n'),
        ]:
            with self.subTest(case), self.assertRaisesRegex(patchedcrates.SeriesError, "cargo update -p fake"):
                patchedcrates.check_lock(lock, self._series())


class Notices(unittest.TestCase):
    def test_a_trees_notice_note_lists_its_patches(self) -> None:
        fixture = _Fixture(self)
        ((_series, tree),) = patchedcrates.ensure(fixture.session)
        self.assertEqual(patchedcrates.patch_note(tree), " (patched: 0001-fix-the-answer, 0002-trailing-comment)")
        self.assertIsNone(patchedcrates.patch_note(fixture.repo))


class RealCargo(unittest.TestCase):
    """The cargo behaviour the scheme leans on, against the engine's pinned cargo and the committed placeholder and include: a [patch] in the included config overrides the manifest's same key, and without the config cargo fails on the placeholder's line."""

    def test_the_placeholder_names_the_fix_until_the_config_points_at_a_tree(self) -> None:
        repo = util.repo_root()
        name, version = "buckminster-probe-fake", "1.0.0"
        base = tempfile.mkdtemp()
        self.addCleanup(shutil.rmtree, base)
        workspace = os.path.join(base, "ws")
        _write(os.path.join(workspace, "Cargo.toml"), f'[package]\nname = "probe"\nversion = "0.0.0"\nedition = "2021"\n\n[dependencies]\n{name} = "={version}"\n\n[patch.crates-io]\n{name} = {{ path = "patches" }}\n')
        _write(os.path.join(workspace, "src", "lib.rs"), "")
        os.makedirs(os.path.join(workspace, "patches"))
        shutil.copy(os.path.join(repo, "src", "patches", "Cargo.toml"), os.path.join(workspace, "patches", "Cargo.toml"))
        shutil.copytree(os.path.join(repo, "src", ".cargo"), os.path.join(workspace, ".cargo"), ignore=shutil.ignore_patterns(os.path.basename(patchedcrates.config_path(repo))))
        command = ["cargo", "metadata", "--format-version", "1", "--offline"]
        # The engine's pinned cargo, and a cargo home of the test's own: nothing from the registry or the user's config takes part.
        env = {**os.environ, "RUSTUP_TOOLCHAIN": rustc.pinned_channel(repo), "CARGO_HOME": os.path.join(base, "cargo-home")}
        unprovisioned = subprocess.run(command, cwd=workspace, env=env, capture_output=True, text=True)
        self.assertNotEqual(unprovisioned.returncode, 0)
        with open(os.path.join(repo, "src", "patches", "Cargo.toml"), encoding="utf-8") as handle:
            self.assertIn(handle.read().strip(), unprovisioned.stderr)
        tree = os.path.join(base, "tree")
        _write(os.path.join(tree, "Cargo.toml"), f'[package]\nname = "{name}"\nversion = "{version}"\nedition = "2021"\n')
        _write(os.path.join(tree, "src", "lib.rs"), "")
        series = patchedcrates.Series(name=name, version=version, checksum="0" * 64, directory="", patches=(), checksum_file=b"")
        _write(os.path.join(workspace, ".cargo", "patched-crates.toml"), patchedcrates.config_text([(series, tree)]))
        provisioned = subprocess.run(command, cwd=workspace, env=env, capture_output=True, text=True)
        self.assertEqual(provisioned.returncode, 0, provisioned.stderr)
        packages = json.loads(provisioned.stdout)["packages"]
        (patched,) = [package for package in packages if package["name"] == name]
        self.assertEqual(os.path.realpath(os.path.dirname(patched["manifest_path"])), os.path.realpath(tree))


if __name__ == "__main__":
    unittest.main()
