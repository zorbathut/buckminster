"""Unit tests for projectgen: package discovery and closure over fixture engines built in temp dirs, and the real tree's packages."""

import os
import tempfile
import unittest

from lib import projectgen
from lib import util


def _write(path: str, content: str) -> None:
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8") as handle:
        handle.write(content)


def _csproj(references: list[str]) -> str:
    items = "".join(f'<ProjectReference Include="{reference}" />' for reference in references)
    return f'<Project Sdk="Microsoft.NET.Sdk"><ItemGroup>{items}</ItemGroup></Project>'


def _package(engine: str, name: str, depends: list[str]) -> None:
    _write(os.path.join(engine, "src", name, "package.xml"), "<package/>")
    _write(os.path.join(engine, "src", name, "cs", f"Test.{name}.csproj"), _csproj([f"../../{dependency}/cs/Test.{dependency}.csproj" for dependency in depends]))


def _engine(directory: str) -> str:
    # testcore <- testinput <- testwindow, plus an unrelated testgeneral: the shape of the real engine's graph, with test-prefixed names.
    engine = os.path.join(directory, "engine")
    _package(engine, "testcore", [])
    _package(engine, "testinput", ["testcore"])
    _package(engine, "testwindow", ["testcore", "testinput"])
    _package(engine, "testgeneral", [])
    return engine


class Packages(unittest.TestCase):
    def test_edges_come_from_project_references(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            packages = projectgen.load_packages(_engine(directory))
            self.assertEqual(sorted(packages), ["testcore", "testgeneral", "testinput", "testwindow"])
            self.assertEqual(packages["testwindow"].depends, ("testcore", "testinput"))

    def test_closure_is_transitive_and_dependencies_first(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            packages = projectgen.load_packages(_engine(directory))
            self.assertEqual(projectgen.package_closure(packages, ("testwindow", "testgeneral"), "p.xml"), ["testgeneral", "testcore", "testinput", "testwindow"])

    def test_unknown_package_is_refused(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            packages = projectgen.load_packages(_engine(directory))
            with self.assertRaises(projectgen.ProjectError) as raised:
                projectgen.package_closure(packages, ("testaudio",), "p.xml")
            self.assertIn("testaudio", str(raised.exception))

    def test_cycle_is_refused_and_named(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            engine = os.path.join(directory, "engine")
            _package(engine, "testa", ["testb"])
            _package(engine, "testb", ["testa"])
            packages = projectgen.load_packages(engine)
            with self.assertRaises(projectgen.ProjectError) as raised:
                projectgen.package_closure(packages, ("testa",), "p.xml")
            self.assertIn("testa -> testb -> testa", str(raised.exception))

    def test_reference_to_a_non_package_is_refused(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            engine = _engine(directory)
            _write(os.path.join(engine, "src", "testtool", "cs", "Test.testtool.csproj"), _csproj([]))
            _write(os.path.join(engine, "src", "testinput", "cs", "Test.testinput.csproj"), _csproj(["../../testtool/cs/Test.testtool.csproj"]))
            with self.assertRaises(projectgen.ProjectError) as raised:
                projectgen.load_packages(engine)
            self.assertIn("not a package", str(raised.exception))

    def test_backslash_references_resolve(self) -> None:
        # Visual Studio's spelling, which MSBuild accepts on every platform.
        with tempfile.TemporaryDirectory() as directory:
            engine = _engine(directory)
            _write(os.path.join(engine, "src", "testinput", "cs", "Test.testinput.csproj"), _csproj(["..\\..\\testcore\\cs\\Test.testcore.csproj"]))
            self.assertEqual(projectgen.load_packages(engine)["testinput"].depends, ("testcore",))

    def test_references_must_be_unconditional_literals(self) -> None:
        cases = {
            "property": _csproj(["$(Root)/testcore/cs/Test.testcore.csproj"]),
            "wildcard": _csproj(["../../testcore/cs/*.csproj"]),
            "conditional item": '<Project><ItemGroup><ProjectReference Include="../../testcore/cs/Test.testcore.csproj" Condition="true" /></ItemGroup></Project>',
            "conditional group": '<Project><ItemGroup Condition="true"><ProjectReference Include="../../testcore/cs/Test.testcore.csproj" /></ItemGroup></Project>',
        }
        for case, csproj in cases.items():
            with self.subTest(case=case):
                with tempfile.TemporaryDirectory() as directory:
                    engine = _engine(directory)
                    _write(os.path.join(engine, "src", "testinput", "cs", "Test.testinput.csproj"), csproj)
                    with self.assertRaises(projectgen.ProjectError) as raised:
                        projectgen.load_packages(engine)
                    self.assertIn("literal", str(raised.exception))

    def test_malformed_markers_are_refused(self) -> None:
        cases = {
            "not xml": ("<package", None),
            "wrong root": ("<module/>", None),
            "content": ("<package><depends/></package>", None),
            "two projects": ("<package/>", "Test.Extra.csproj"),
        }
        for case, (marker, extra) in cases.items():
            with self.subTest(case=case):
                with tempfile.TemporaryDirectory() as directory:
                    engine = _engine(directory)
                    _write(os.path.join(engine, "src", "testcore", "package.xml"), marker)
                    if extra is not None:
                        _write(os.path.join(engine, "src", "testcore", "cs", extra), _csproj([]))
                    with self.assertRaises(projectgen.ProjectError) as raised:
                        projectgen.load_packages(engine)
                    self.assertIn("package.xml", str(raised.exception))

    def test_the_real_engines_packages_resolve(self) -> None:
        # The engine's own graph: every marker has its one project, every edge lands on a package, and no cycle exists.
        packages = projectgen.load_packages(util.repo_root())
        self.assertTrue(packages)
        projectgen.package_closure(packages, tuple(packages), "the real tree")
