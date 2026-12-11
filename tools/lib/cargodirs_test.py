"""Unit tests for the export build's path remap: which prefixes map where, and in what order rustc sees them."""

import os
import unittest

from lib import cargodirs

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


if __name__ == "__main__":
    unittest.main()
