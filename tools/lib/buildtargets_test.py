"""Unit tests for buildtargets' scons graph, recorded from define() rather than read from a list: what a command's targets actually build once scons follows their edges, and that every target running cargo comes after the bindings gate."""

import unittest
from collections.abc import Iterable
from unittest import mock

from lib import buildtargets
from lib import export
from lib import matrix


class _Graph:
    """define()'s targets by name, each with what building it pulls in (an edge's prerequisite, or a group's member), and the default target."""

    def __init__(self) -> None:
        self.defined: set[str] = set()
        self.pulls: dict[str, set[str]] = {}
        self.default: str | None = None

    def phony(self, name: str, action: object) -> str:
        if name in self.defined:
            raise AssertionError(f"target {name} defined twice")
        self.defined.add(name)
        self.pulls[name] = set()
        return name

    def group(self, name: str, members: list[str]) -> str:
        self.phony(name, None)
        self.pulls[name].update(members)
        return name

    def depends(self, dependent: str, prerequisite: str) -> None:
        self.pulls[dependent].add(prerequisite)

    def set_default(self, target: str) -> None:
        self.default = target

    def built(self, targets: Iterable[str]) -> set[str]:
        """Everything scons builds when asked for `targets`."""
        seen: set[str] = set()
        pending = list(targets)
        while pending:
            name = pending.pop()
            if name not in self.defined:
                raise AssertionError(f"{name} is not a defined target")
            if name not in seen:
                seen.add(name)
                pending.extend(self.pulls[name])
        return seen


def _record() -> _Graph:
    graph = _Graph()
    with mock.patch.object(buildtargets.sconsfacade, "phony", graph.phony), mock.patch.object(buildtargets.sconsfacade, "group", graph.group), mock.patch.object(buildtargets.sconsfacade, "depends", graph.depends), mock.patch.object(buildtargets.sconsfacade, "default", graph.set_default):
        buildtargets.define()
    return graph


# What only the full build (and the test suites run on it) needs: the engine's tests, its whole solution and every demo.
_WHOLE_TREE = {"build", "build-dotnet", "build-projects", "build-shaders", "link-rust-tests"}
_EXPORTS = ["linux-x64", "web-release", "web-release-aot", "web-release-aot-threads"]


class Graph(unittest.TestCase):
    def setUp(self) -> None:
        self.graph = _record()

    def test_every_target_compiling_webgpu_sys_comes_after_the_bindings_gate(self) -> None:
        for name in ["build-rust", "link-rust-tests", "build-rust-wasm", "build-rust-wasm-threads", "build-rust-export", "build-rust-wasm-export", "build-rust-wasm-export-threads", "build-rust-coverage", "build-codegen"]:
            with self.subTest(target=name):
                self.assertIn("check-webgpu-bindings", self.graph.built([name]))

    def test_an_export_builds_no_whole_tree_target(self) -> None:
        for name in _EXPORTS:
            with self.subTest(target=name):
                built = self.graph.built(export.scons_targets(export.parse_target(name, matrix.Platform.LINUX)))
                self.assertFalse(built & _WHOLE_TREE, sorted(built & _WHOLE_TREE))

    def test_a_desktop_export_builds_no_dev_native_library(self) -> None:
        built = self.graph.built(export.scons_targets(export.parse_target("linux-x64", matrix.Platform.LINUX)))
        self.assertFalse(built & {"build-rust", "build-rust-wasm"})

    def test_the_full_build_builds_everything_but_the_other_builds(self) -> None:
        assert self.graph.default is not None
        built = self.graph.built([self.graph.default])
        self.assertLessEqual(_WHOLE_TREE, built)
        self.assertFalse({name for name in built if "export" in name or "coverage" in name or "threads" in name})


if __name__ == "__main__":
    unittest.main()
