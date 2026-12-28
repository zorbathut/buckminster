"""Unit tests for cargodirs: the build dir as cargo reports it, the probes that tell whether a config gives each workspace its own, and the export build's path remap (which prefixes map where, and in what order rustc sees them)."""

import os
import shutil
import tempfile
import unittest

from lib import cargodirs
from lib import util

_WORKSPACE = os.path.normpath("/home/u/game/src")
_TARGET = os.path.join(_WORKSPACE, "target", "export")
_BUILD = os.path.normpath("/home/u/.cache/cargo-build/x-export")
_CARGO_HOME = os.path.normpath("/home/u/.cargo")
_RUST_SRC = os.path.normpath("/home/u/.rustup/toolchains/t/lib/rustlib/src/rust")
_PATCHED = [os.path.normpath("/home/u/game/.tools/patched-crates"), os.path.normpath("/home/u/.cache/buckminster/patched-crates")]


def _remaps(build_dir: str | None) -> list[tuple[str, str]]:
    pairs: list[tuple[str, str]] = []
    for flag in cargodirs.remap_flags(_WORKSPACE, _TARGET, build_dir, _CARGO_HOME, _RUST_SRC, _PATCHED):
        source, _, replacement = flag.removeprefix("--remap-path-prefix=").rpartition("=")
        pairs.append((source, replacement))
    return pairs


def _apply(remaps: list[tuple[str, str]], path: str) -> str:
    """rustc's rule: the last remap whose source is a prefix of the path, by whole components."""
    for source, replacement in reversed(remaps):
        if path == source or path.startswith(source + os.sep):
            rest = path[len(source):].lstrip(os.sep).replace(os.sep, "/")
            return rest if not replacement else replacement + ("/" + rest if rest else "")
    return path


class Remap(unittest.TestCase):
    def test_the_workspace_stays_relative_as_the_engines_own(self) -> None:
        remaps = _remaps(_BUILD)
        # Cargo hands rustc workspace paths relative already; an absolute one (the debug info's compile dir) maps to the same relative form, which src/core/rust/logging.rs reads as the engine's.
        self.assertEqual(_apply(remaps, os.path.join(_WORKSPACE, "core", "rust", "lib.rs")), "core/rust/lib.rs")
        self.assertEqual(_apply(remaps, _WORKSPACE), "")

    def test_everything_else_is_absolute_shaped(self) -> None:
        remaps = _remaps(_BUILD)
        for path, expected in [
            (os.path.join(_TARGET, "x86_64-unknown-linux-gnu", "export", "build", "out.rs"), "/target/x86_64-unknown-linux-gnu/export/build/out.rs"),
            (os.path.join(_BUILD, "build", "x", "out", "gen.rs"), "/build/build/x/out/gen.rs"),
            (os.path.join(_CARGO_HOME, "registry", "src", "index", "wgpu-1.0", "lib.rs"), "/cargo/registry/src/index/wgpu-1.0/lib.rs"),
            (os.path.join(_CARGO_HOME, "git", "checkouts", "winit", "lib.rs"), "/cargo/git/checkouts/winit/lib.rs"),
            (os.path.join(_RUST_SRC, "library", "std", "src", "lib.rs"), "/rust/library/std/src/lib.rs"),
            (os.path.join(_PATCHED[0], "winit-0.30.13-0123456789abcdef", "src", "lib.rs"), "/cargo/patched/winit-0.30.13-0123456789abcdef/src/lib.rs"),
            (os.path.join(_PATCHED[1], "winit-0.30.13-0123456789abcdef", "src", "lib.rs"), "/cargo/patched/winit-0.30.13-0123456789abcdef/src/lib.rs"),
        ]:
            with self.subTest(expected=expected):
                self.assertEqual(_apply(remaps, path), expected)
                # The logging rule: a relative path is the engine's, so nothing but the workspace may map to one.
                self.assertTrue(_apply(remaps, path).startswith("/"))

    def test_without_a_build_dir_the_rest_still_map(self) -> None:
        self.assertNotIn("/build", [replacement for _, replacement in _remaps(None)])
        self.assertEqual(_apply(_remaps(None), os.path.join(_TARGET, "a.rs")), "/target/a.rs")


def _env(**overrides: str) -> dict[str, str]:
    env = dict(os.environ)
    for name in ("CARGO_BUILD_BUILD_DIR", "CARGO_TARGET_DIR", "CARGO_BUILD_TARGET_DIR"):
        env.pop(name, None)
    env.update(overrides)
    return env


class ResolveBuildDir(unittest.TestCase):
    """Against the real cargo, the engine's pinned one: what it reports is the contract, and its hash is its own."""

    def setUp(self) -> None:
        self.cache = tempfile.mkdtemp()
        self.addCleanup(os.rmdir, self.cache)
        self.repo = util.repo_root()

    def test_the_hash_template_resolves_to_a_dir_of_this_workspace_alone(self) -> None:
        env = _env(CARGO_BUILD_BUILD_DIR=self.cache + "/{workspace-path-hash}")
        build_dir = cargodirs.resolve_build_dir(self.repo, "cargo", env)
        assert build_dir is not None
        self.assertTrue(os.path.isabs(build_dir))
        self.assertNotIn("{", build_dir)
        self.assertTrue(build_dir.startswith(os.path.join(self.cache, "")))
        probes = cargodirs.probe_build_dirs(self.repo, "cargo", env)
        self.assertNotEqual(probes[0], probes[1])
        for name in cargodirs.SEPARATE:
            sibling = cargodirs.separate_build_dir(build_dir, name)
            for probe in probes:
                with self.subTest(sibling=sibling, probe=probe):
                    self.assertNotEqual(os.path.normcase(sibling), os.path.normcase(probe))
                    self.assertFalse(os.path.normcase(sibling).startswith(os.path.normcase(os.path.join(probe, ""))))

    @unittest.skipIf(os.name == "nt", "cargo substitutes {workspace-root} as text, which can't nest under a prefix on Windows")
    def test_the_workspace_root_template_comes_back_normalized(self) -> None:
        build_dir = cargodirs.resolve_build_dir(self.repo, "cargo", _env(CARGO_BUILD_BUILD_DIR=self.cache + "/{workspace-root}"))
        self.assertEqual(build_dir, os.path.normpath(self.cache + "/" + cargodirs.workspace_root(self.repo)))

    def test_a_build_dir_that_is_the_target_dir_is_none(self) -> None:
        # What cargo reports with none configured, which this machine's user config can't show.
        self.assertIsNone(cargodirs.resolve_build_dir(self.repo, "cargo", _env(CARGO_BUILD_BUILD_DIR=cargodirs.target_dir(self.repo))))

    def test_configs_that_give_workspaces_one_dir_make_the_probes_agree(self) -> None:
        shared = [os.path.join(self.cache, "shared")]
        if os.name != "nt":
            # Climbs out of the workspace, so sibling checkouts meet in one dir.
            shared.append("{workspace-root}/../shared")
        for configured in shared:
            with self.subTest(configured=configured):
                probes = cargodirs.probe_build_dirs(self.repo, "cargo", _env(CARGO_BUILD_BUILD_DIR=configured))
                self.assertEqual(probes[0], probes[1])

    def test_a_target_dir_cargo_puts_elsewhere_is_refused(self) -> None:
        with self.assertRaises(cargodirs.TargetDirError):
            cargodirs.resolve_build_dir(self.repo, "cargo", _env(CARGO_TARGET_DIR=os.path.join(self.cache, "target")))

    def test_trybuilds_workspaces_get_build_dirs_of_their_own_cargo_names(self) -> None:
        with tempfile.TemporaryDirectory() as fixture:
            repo = self._trybuild_fixture(fixture)
            # As a crash can leave trybuild's manifest: zeroed.
            zeroed = os.path.join(cargodirs.target_dir(repo), *cargodirs.TRYBUILD_DIR, "fixture-compile-tests", "Cargo.toml")
            os.makedirs(os.path.dirname(zeroed))
            with open(zeroed, "wb") as handle:
                handle.write(b"\0" * 16)
            hashed = _env(CARGO_BUILD_BUILD_DIR=self.cache + "/{workspace-path-hash}")
            dirs = cargodirs.trybuild_build_dirs(repo, "cargo", hashed)
            self.assertEqual(len(dirs), 1)
            self.assertTrue(dirs[0].startswith(os.path.join(self.cache, "")))
            self.assertNotEqual(dirs[0], cargodirs.resolve_build_dir(repo, "cargo", hashed))
            # One cargo can read, trybuild's own, is left as it is: a test run may be using it.
            with open(zeroed, "w", encoding="utf-8") as handle:
                handle.write('[workspace]\n[package]\nname = "trybuilds-own"\nversion = "0.0.0"\n[[bin]]\nname = "case"\npath = "case.rs"\n')
            with open(zeroed, encoding="utf-8") as handle:
                own = handle.read()
            self.assertEqual(cargodirs.trybuild_build_dirs(repo, "cargo", hashed), dirs)
            with open(zeroed, encoding="utf-8") as handle:
                self.assertEqual(handle.read(), own)
            # With the build dir in the target dir, trybuild's are too, where deleting the target dir covers them.
            self.assertEqual(cargodirs.trybuild_build_dirs(repo, "cargo", _env(CARGO_BUILD_BUILD_DIR=cargodirs.target_dir(repo))), [])

    def _trybuild_fixture(self, root: str) -> str:
        """A repository whose workspace has one crate dev-depending on trybuild (the one trybuild names a workspace for) and one not, on the engine's toolchain pin."""
        src = cargodirs.workspace_root(root)
        for package, dev_dependencies in (("fixture-compile-tests", '[dev-dependencies]\ntrybuild = "1"\n'), ("fixture-plain", "")):
            os.makedirs(os.path.join(src, package, "src"))
            with open(os.path.join(src, package, "Cargo.toml"), "w", encoding="utf-8") as handle:
                handle.write(f'[package]\nname = "{package}"\nversion = "0.0.0"\nedition = "2021"\n\n{dev_dependencies}')
            with open(os.path.join(src, package, "src", "lib.rs"), "w", encoding="utf-8") as handle:
                handle.write("")
        with open(os.path.join(src, "Cargo.toml"), "w", encoding="utf-8") as handle:
            handle.write('[workspace]\nmembers = ["fixture-compile-tests", "fixture-plain"]\nresolver = "2"\n')
        shutil.copy(os.path.join(cargodirs.workspace_root(self.repo), "rust-toolchain.toml"), src)
        return root

    def test_a_cargo_failure_carries_its_reason(self) -> None:
        with self.assertRaises(cargodirs.MetadataError) as raised:
            cargodirs.resolve_build_dir(self.repo, "cargo", _env(CARGO_BUILD_BUILD_DIR="/x/{no-such-template}"))
        self.assertIn("no-such-template", str(raised.exception))


if __name__ == "__main__":
    unittest.main()
