"""Unit tests for buildtargets' scons graph, recorded from define() rather than read from a list: what a command's targets actually build once scons follows their edges, and that every target running cargo comes after the bindings gate."""

import unittest
from collections.abc import Iterable
from unittest import mock

from lib import buildtargets
from lib import buildtype
from lib import export
from lib import matrix
from lib import util
from lib import webvariant
from lib.arch import Arch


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
_WHOLE_TREE = {"build", *buildtargets.WHOLE_TREE_ONLY}
_EXPORTS = ["linux-x64", "web-release", "web-release-aot", "web-release-aot-threads"]
_EXECUTABLES: list[tuple[webvariant.WebVariant | None, buildtargets.BuildKind]] = [(variant, kind) for variant in [None, *webvariant.ALL] for kind in buildtargets.BuildKind]


class Graph(unittest.TestCase):
    def setUp(self) -> None:
        self.graph = _record()

    def test_every_target_compiling_webgpu_sys_comes_after_the_bindings_gate(self) -> None:
        for name in ["build-rust", "link-rust-tests", "build-rust-wasm", "build-rust-wasm-release", "build-rust-wasm-threads-release", "build-rust-coverage", "build-codegen"]:
            with self.subTest(target=name):
                self.assertIn("check-webgpu-bindings", self.graph.built([name]))

    def test_an_executable_builds_no_whole_tree_target(self) -> None:
        for variant, kind in _EXECUTABLES:
            with self.subTest(variant=variant, kind=kind):
                built = self.graph.built(buildtargets.executable_targets(variant, kind))
                self.assertFalse(built & _WHOLE_TREE, sorted(built & _WHOLE_TREE))

    def test_a_desktop_build_type_builds_its_own_native_library_and_no_whole_tree_target(self) -> None:
        for build_type in buildtype.BuildType:
            with self.subTest(build_type=build_type.value):
                built = self.graph.built(buildtargets.desktop_targets(build_type))
                self.assertFalse(built & _WHOLE_TREE)
                self.assertEqual({name for name in built if name.startswith("build-rust")}, {build_type.native_target})

    def test_a_release_web_publish_links_no_dev_profile_archive(self) -> None:
        for variant in webvariant.ALL:
            with self.subTest(variant=variant.name):
                built = self.graph.built(buildtargets.executable_targets(variant, buildtargets.BuildKind.DEV))
                self.assertEqual("build-rust-wasm" in built, not variant.release)

    def test_every_full_build_target_is_needed_by_an_executable_or_whole_tree_only(self) -> None:
        assert self.graph.default is not None
        needed = set[str]().union(*(self.graph.built(buildtargets.executable_targets(variant, kind)) for variant, kind in _EXECUTABLES))
        for name in self.graph.built([self.graph.default]) - {self.graph.default}:
            with self.subTest(target=name):
                self.assertNotEqual(name in needed, name in buildtargets.WHOLE_TREE_ONLY, "a full-build target is either built for an executable or listed in buildtargets.WHOLE_TREE_ONLY, never both or neither")

    def test_a_desktop_export_builds_no_dev_native_library(self) -> None:
        built = self.graph.built(export.parse_target("linux-x64", matrix.Host(matrix.Platform.LINUX, Arch.X64)).scons_targets())
        self.assertFalse(built & {"build-rust", "build-rust-wasm"})

    # An export builds its own library after scons, once it has read its project (buildtargets.export_native_desktop, export_native_web), from webgpu-sys sources the bindings gate has made current.
    def test_an_export_leaves_its_native_library_to_the_export_after_the_bindings_gate(self) -> None:
        for name in _EXPORTS:
            with self.subTest(target=name):
                target = export.parse_target(name, matrix.Host(matrix.Platform.LINUX, Arch.X64))
                built = self.graph.built(target.scons_targets())
                self.assertIn("check-webgpu-bindings", built)
                self.assertFalse(built & {"build-rust", "build-rust-wasm", "build-rust-wasm-release", "build-rust-wasm-threads-release", "build-rust-coverage"})

    # Only desktop executables carry the desktop native library (src/NativeDesktop.props), so a web build never needs it.
    def test_a_web_executable_builds_no_desktop_native_library(self) -> None:
        for variant in webvariant.ALL:
            for kind in buildtargets.BuildKind:
                with self.subTest(variant=variant.name, kind=kind):
                    self.assertNotIn("build-rust", self.graph.built(buildtargets.executable_targets(variant, kind)))

    def test_the_full_build_builds_the_whole_tree_and_the_dev_executables_needs(self) -> None:
        assert self.graph.default is not None
        built = self.graph.built([self.graph.default])
        self.assertLessEqual(_WHOLE_TREE - {"build"}, built)
        self.assertLessEqual(self.graph.built(buildtargets.executable_targets(None, buildtargets.BuildKind.DEV)) | self.graph.built(buildtargets.executable_targets(webvariant.DEFAULT, buildtargets.BuildKind.DEV)), built)


class Table(unittest.TestCase):
    def test_define_makes_exactly_the_tables_targets_and_the_default_group(self) -> None:
        graph = _record()
        names = [target.name for target in buildtargets.TARGETS]
        self.assertEqual(len(names), len(set(names)))
        self.assertEqual(graph.defined, {*names, buildtargets.BUILD_GROUP})
        self.assertEqual(graph.default, buildtargets.BUILD_GROUP)
        self.assertEqual([entry.name for entry in buildtargets.target_entries(matrix.Host(matrix.Platform.LINUX, Arch.X64))], [buildtargets.BUILD_GROUP, *names])

    def test_every_target_test_all_asks_for_is_defined(self) -> None:
        rows: list[matrix.Row[object]] = util.load_command("test-all").ROWS
        self.assertLessEqual(set(matrix.scons_targets(rows)), _record().defined)


class DesktopLink(unittest.TestCase):
    _ENV = {"PATH": "/bin", "PKG_CONFIG_PATH": "/usr/lib/pkgconfig", "HOST_PKG_CONFIG_LIBDIR": "/usr/lib/pkgconfig", "PKG_CONFIG_PATH_x86_64-unknown-linux-gnu": "/usr/lib/pkgconfig", "BUCKMINSTER_LINUX_SYSROOT": "/pinned/root", "BUCKMINSTER_LINUX_PKGCONFIG": "/pinned/pkgconfig"}

    def test_desktop_linux_links_the_pinned_libraries_and_none_of_the_machines(self) -> None:
        for triple in ("x86_64-unknown-linux-gnu", "aarch64-unknown-linux-gnu"):
            env, flags = buildtargets.desktop_link(triple, self._ENV)
            self.assertIn("link-arg=--sysroot=/pinned/root", flags)
            self.assertEqual({name: value for name, value in env.items() if "PKG_CONFIG_" in name}, {"PKG_CONFIG_LIBDIR": "/pinned/pkgconfig"})

    def test_no_other_system_does(self) -> None:
        # Android's name has -linux- in it too.
        for triple in ("x86_64-pc-windows-msvc", "aarch64-linux-android", "x86_64-linux-android"):
            self.assertEqual(buildtargets.desktop_link(triple, self._ENV), (self._ENV, []))


if __name__ == "__main__":
    unittest.main()
