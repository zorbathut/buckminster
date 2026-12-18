"""Unit tests for linkset: which packages' Rust an export links, and the shape check over a root's features, against fixture packages and manifests."""

import os
import tempfile
import unittest

from lib import features
from lib import linkset
from lib import projectgen


def _package(directory: str, name: str, rust: bool) -> projectgen.Package:
    module = os.path.join(directory, "src", name)
    os.makedirs(os.path.join(module, "cs"))
    if rust:
        with open(os.path.join(module, "Cargo.toml"), "w", encoding="utf-8") as handle:
            handle.write("")
    return projectgen.Package(name=name, project=os.path.join(module, "cs", f"Test.{name}.csproj"), depends=(), auto=False, module=None, features=features.NONE)


class LinkFeatures(unittest.TestCase):
    def test_the_closures_packages_with_a_rust_half_sorted(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            packages = {name: _package(directory, name, rust) for name, rust in [("testcore", True), ("testui", False), ("testtext", True), ("testunused", True)]}
            self.assertEqual(linkset.link_features(packages, ["testui", "testtext", "testcore"]), ["testcore", "testtext"])

    def test_a_closure_of_csharp_only_packages_links_nothing(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            packages = {"testui": _package(directory, "testui", False)}
            self.assertEqual(linkset.link_features(packages, ["testui"]), [])


class UnlinkedPackages(unittest.TestCase):
    def test_a_shipped_assembly_whose_rust_isnt_linked_is_named(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            packages = {name: _package(directory, name, rust) for name, rust in [("testcore", True), ("testtext", True), ("testpng", True), ("testui", False)]}
            # The web's fingerprinted name counts; a C#-only package has no Rust to miss; a package that doesn't ship needs none.
            shipped = {"Test.testcore", "Test.testtext.ab12cd34ef", "Test.testui", "TestGame"}
            self.assertEqual(linkset.unlinked_packages(packages, shipped, {"testcore"}), ["testtext"])
            self.assertEqual(linkset.unlinked_packages(packages, shipped, {"testcore", "testtext"}), [])


_CRATES = {"testcore": "test-core", "testtext": "test-text"}
# testcore is the floor, testtext optional.
_FLOOR = frozenset({"test-root", "test-core"})


def _root(features: dict[str, tuple[str, ...]], optional: frozenset[str] = frozenset({"test-text"})) -> linkset.RootManifest:
    return linkset.RootManifest(name="test-root", features=features, optional=optional)


_GOOD = {"default": ("testcore", "testtext"), "testcore": (), "testtext": ("dep:test-text",), "ffi-dump": ("test-core/ffi-dump",)}


class RootProblems(unittest.TestCase):
    def test_the_shape_passes(self) -> None:
        self.assertEqual(linkset.root_problems(_root(_GOOD), _FLOOR, _CRATES), [])

    def test_a_package_without_a_feature_is_refused(self) -> None:
        features = {"default": ("testcore",), "testcore": ()}
        problems = linkset.root_problems(_root(features), _FLOOR, _CRATES)
        self.assertTrue(any("'testtext'" in problem for problem in problems))

    def test_a_feature_that_is_no_package_is_refused(self) -> None:
        self.assertNotEqual(linkset.root_problems(_root({**_GOOD, "testextra": ()}), _FLOOR, _CRATES), [])

    def test_a_default_missing_a_package_is_refused(self) -> None:
        self.assertNotEqual(linkset.root_problems(_root({**_GOOD, "default": ("testcore",)}), _FLOOR, _CRATES), [])

    def test_a_default_holding_an_own_switch_is_refused(self) -> None:
        self.assertNotEqual(linkset.root_problems(_root({**_GOOD, "default": ("testcore", "testtext", "ffi-dump")}), _FLOOR, _CRATES), [])

    def test_a_floor_package_with_a_nonempty_feature_is_refused(self) -> None:
        self.assertNotEqual(linkset.root_problems(_root({**_GOOD, "testcore": ("dep:test-core",)}), _FLOOR, _CRATES), [])

    def test_an_optional_dependency_the_floor_reaches_anyway_is_refused(self) -> None:
        # Optional in the manifest, yet another dependency links it: the feature would leave nothing out.
        self.assertNotEqual(linkset.root_problems(_root(_GOOD, optional=frozenset({"test-text"})), _FLOOR | {"test-text"}, _CRATES), [])

    def test_a_package_outside_the_floor_must_be_an_optional_dependency(self) -> None:
        self.assertNotEqual(linkset.root_problems(_root(_GOOD, optional=frozenset()), _FLOOR, _CRATES), [])

    def test_an_optional_packages_feature_must_enable_its_dependency(self) -> None:
        self.assertNotEqual(linkset.root_problems(_root({**_GOOD, "testtext": ()}), _FLOOR, _CRATES), [])
        self.assertNotEqual(linkset.root_problems(_root({**_GOOD, "testtext": ("test-host/testtext",)}), _FLOOR, _CRATES), [])

    def test_an_optional_packages_feature_may_forward_to_the_same_feature_of_a_host_crate(self) -> None:
        self.assertEqual(linkset.root_problems(_root({**_GOOD, "testtext": ("dep:test-text", "test-host/testtext")}), _FLOOR, _CRATES), [])

    def test_a_forward_to_another_feature_or_no_crate_is_refused(self) -> None:
        self.assertNotEqual(linkset.root_problems(_root({**_GOOD, "testtext": ("dep:test-text", "test-host/other")}), _FLOOR, _CRATES), [])
        self.assertNotEqual(linkset.root_problems(_root({**_GOOD, "testtext": ("dep:test-text", "testtext")}), _FLOOR, _CRATES), [])


if __name__ == "__main__":
    unittest.main()
