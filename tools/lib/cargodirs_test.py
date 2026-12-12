"""Unit tests for cargodirs: the build dir as cargo reports it, and the export build's path remap (which prefixes map where, and in what order rustc sees them)."""

import os
import tempfile
import unittest

from lib import cargodirs
from lib import util

_WORKSPACE = os.path.normpath("/home/u/game/src")
_TARGET = os.path.join(_WORKSPACE, "target", "export")
_BUILD = os.path.normpath("/home/u/.cache/cargo-build/x-export")
_CARGO_HOME = os.path.normpath("/home/u/.cargo")
_RUST_SRC = os.path.normpath("/home/u/.rustup/toolchains/t/lib/rustlib/src/rust")


def _remaps(build_dir: str | None) -> list[tuple[str, str]]:
    pairs: list[tuple[str, str]] = []
    for flag in cargodirs.remap_flags(_WORKSPACE, _TARGET, build_dir, _CARGO_HOME, _RUST_SRC):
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

    def test_the_hash_template_resolves(self) -> None:
        env = _env(CARGO_BUILD_BUILD_DIR=self.cache + "/{workspace-path-hash}")
        build_dir = cargodirs.resolve_build_dir(self.repo, "cargo", env)
        assert build_dir is not None
        self.assertTrue(os.path.isabs(build_dir))
        self.assertNotIn("{", build_dir)
        self.assertTrue(build_dir.startswith(os.path.join(self.cache, "")))

    @unittest.skipIf(os.name == "nt", "cargo substitutes {workspace-root} as text, which can't nest under a prefix on Windows")
    def test_the_workspace_root_template_comes_back_normalized(self) -> None:
        build_dir = cargodirs.resolve_build_dir(self.repo, "cargo", _env(CARGO_BUILD_BUILD_DIR=self.cache + "/{workspace-root}"))
        self.assertEqual(build_dir, os.path.normpath(self.cache + "/" + cargodirs.workspace_root(self.repo)))

    def test_a_build_dir_that_is_the_target_dir_is_none(self) -> None:
        # What cargo reports with none configured, which this machine's user config can't show.
        self.assertIsNone(cargodirs.resolve_build_dir(self.repo, "cargo", _env(CARGO_BUILD_BUILD_DIR=cargodirs.target_dir(self.repo))))

    def test_a_target_dir_cargo_puts_elsewhere_is_refused(self) -> None:
        with self.assertRaises(cargodirs.TargetDirError):
            cargodirs.resolve_build_dir(self.repo, "cargo", _env(CARGO_TARGET_DIR=os.path.join(self.cache, "target")))

    def test_a_cargo_failure_carries_its_reason(self) -> None:
        with self.assertRaises(cargodirs.MetadataError) as raised:
            cargodirs.resolve_build_dir(self.repo, "cargo", _env(CARGO_BUILD_BUILD_DIR="/x/{no-such-template}"))
        self.assertIn("no-such-template", str(raised.exception))


if __name__ == "__main__":
    unittest.main()
