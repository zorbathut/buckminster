"""Unit tests for the machine's roots and what the Windows export's linker is handed, on a fixture machine whose roots exist only in the test."""

import os
import unittest

from lib import pathleaks
from lib import util


def _path(*parts: str) -> str:
    """An absolute path on this OS."""
    return os.path.join(os.path.abspath(os.sep), *parts)


def _roots() -> pathleaks.MachineRoots:
    return pathleaks.MachineRoots(
        checkout=_path("work", "someone", "game-engine"),
        cargo_home=_path("home", "someone", ".cargo"),
        toolchain=_path("home", "someone", ".rustup", "toolchains", "1.0-x86_64"),
        build_dir=_path("cache", "someone", "cargo-build-export"),
        user_cache=_path("home", "someone", ".cache", "buckminster"),
    )


def _under(path: str, roots: tuple[str, ...]) -> bool:
    return any(os.path.normcase(path) == os.path.normcase(root) or os.path.normcase(path).startswith(os.path.normcase(root) + os.sep) for root in roots)


class Link(unittest.TestCase):
    def test_the_stages_sit_outside_every_root_they_link(self) -> None:
        self.assertFalse(_under(pathleaks.link_stages_dir(), tuple(path for _, path in _roots().link_roots())))

    def test_the_linker_reads_the_environment_the_tool_sets(self) -> None:
        with open(os.path.join(util.repo_root(), "src", "export-link", "rust", "main.rs"), encoding="utf-8") as handle:
            source = handle.read()
        for name in (pathleaks.LINK_ROOTS_VAR, pathleaks.LINK_LLD_VAR, pathleaks.LINK_STAGES_VAR):
            self.assertIn(f'"{name}"', source)
        self.assertEqual(set(pathleaks.link_env(_roots(), "x86_64-pc-windows-msvc")), {pathleaks.LINK_ROOTS_VAR, pathleaks.LINK_LLD_VAR, pathleaks.LINK_STAGES_VAR})


if __name__ == "__main__":
    unittest.main()
