"""Unit tests for projectgen: project.xml parsing and refusals, package discovery and closure over fixture engines built in temp dirs, the generated glue, and the real tree's packages."""

import os
import re
import sys
import tempfile
import time
import unittest
import xml.etree.ElementTree as ElementTree
from unittest import mock

from lib import features
from lib import androidprocessor
from lib import appinfo
from lib import appinfo_test
from lib import conventions
from lib import notices
from lib import projectgen
from lib import util


def _write(path: str, content: str) -> None:
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8") as handle:
        handle.write(content)


def _csproj(references: list[str]) -> str:
    items = "".join(f'<ProjectReference Include="{reference}" />' for reference in references)
    return f'<Project Sdk="Microsoft.NET.Sdk"><ItemGroup>{items}</ItemGroup></Project>'


def _package(engine: str, name: str, depends: list[str], auto: bool = False, module: str | None = None, declared: str = "", version: str = "0.0.1-dev") -> None:
    fields = ("<auto>true</auto>" if auto else "") + (f"<module>{module}</module>" if module is not None else "") + declared
    # The engine's version, which feature records are measured against (tools/lib/features.py).
    _write(os.path.join(engine, "src", "Cargo.toml"), f'[workspace.package]\nversion = "{version}"\n')
    _write(os.path.join(engine, "src", name, "package.xml"), f"<package>{fields}</package>")
    _write(os.path.join(engine, "src", name, "cs", f"Test.{name}.csproj"), _csproj([f"../../{dependency}/cs/Test.{dependency}.csproj" for dependency in depends]))


def _engine(directory: str) -> str:
    # testcore <- testinput <- testwindow, plus an unrelated testgeneral: the shape of the real engine's graph, with test-prefixed names.
    engine = os.path.join(directory, "engine")
    _package(engine, "testcore", [])
    _package(engine, "testinput", ["testcore"])
    _package(engine, "testwindow", ["testcore", "testinput"])
    _package(engine, "testgeneral", [])
    host = os.path.join(engine, "src", "host-web", "cs")
    os.makedirs(host)
    for script, text in (("notice.js", "testNotice();\n"), ("page-start.js", "testStart();\n")):
        with open(os.path.join(host, script), "w", encoding="utf-8") as handle:
            handle.write(text)
    return engine


# A project needs code or packages to run anything; a fixture about something else lists one package of _engine's.
_ANY_PACKAGES = "<packages><li>testgeneral</li></packages>"


def _project_xml(body: str, name: str = "Test Game") -> str:
    return f'<project format="2"><name>{name}</name>{body}</project>'


class Discovery(unittest.TestCase):
    def test_every_projects_dir_is_searched_and_only_for_projects(self) -> None:
        with tempfile.TemporaryDirectory() as engine:
            expected: list[str] = []
            for directory in conventions.PROJECT_DIRS:
                for name in ("testgame", "testleftovers"):
                    os.makedirs(os.path.join(engine, *directory.split("/"), name))
                project = os.path.join(engine, *directory.split("/"), "testgame")
                with open(os.path.join(project, projectgen.PROJECT_FILE), "w", encoding="utf-8") as handle:
                    handle.write(_project_xml(_ANY_PACKAGES))
                expected.append(project)
            self.assertEqual(projectgen.discover(engine), sorted(expected))
            self.assertEqual(projectgen.discover_test_projects(engine), [os.path.join(engine, *conventions.TEST_PROJECTS_DIR.split("/"), "testgame")])

    def test_the_engines_build_settings_stop_short_of_the_test_projects(self) -> None:
        # MSBuild takes the nearest of each file above a project, so without these the projects would build as engine code, and without a word.
        for name in ("Directory.Build.props", "Directory.Build.targets"):
            stop = ElementTree.parse(os.path.join(util.repo_root(), *conventions.TEST_PROJECTS_DIR.split("/"), name)).getroot()
            self.assertEqual(list(stop), [], f"{name} is there to end the walk, so it imports and sets nothing")


class ParseProject(unittest.TestCase):
    def test_a_full_project_parses(self) -> None:
        project = projectgen.parse_project(_project_xml('<packages><li>b</li><li>a</li></packages><entry><usergame>Test.Game.Entry</usergame></entry><experimental><li>b/Shadows</li><li>a-b/Probe2</li></experimental><audiences><li>host</li></audiences>'), "p.xml")
        self.assertEqual(project, projectgen.Project(name="Test Game", packages=("b", "a"), usergame="Test.Game.Entry", experimental=("b/Shadows", "a-b/Probe2"), audiences=("host",), app=appinfo.App(), nuget_licenses=()))

    def test_an_app_group_is_read(self) -> None:
        self.assertEqual(projectgen.parse_project(_project_xml("<app><version>1.2</version></app>"), "p.xml").app, appinfo.App(version="1.2"))

    def test_stated_nuget_licenses_are_read(self) -> None:
        text = _project_xml("<nugetLicenses><li><id>Some.A</id><license>MIT</license><file>licenses/a.txt</file></li><li><file>b.txt</file><version>1.2.0</version><license>Some License</license><id>B</id></li></nugetLicenses>")
        self.assertEqual(projectgen.parse_project(text, "p.xml").nuget_licenses, (notices.NugetLicense(id="Some.A", license="MIT", version=None, file="licenses/a.txt"), notices.NugetLicense(id="B", license="Some License", version="1.2.0", file="b.txt")))

    def test_a_zero_code_project_parses(self) -> None:
        self.assertIsNone(projectgen.parse_project(_project_xml(""), "p.xml").usergame)

    def test_refusals_name_what_is_wrong(self) -> None:
        cases = {
            "unknown element": (_project_xml("<scene/>"), "scene"),
            "an attribute": (_project_xml('<packages><li version="2">a</li></packages>'), "version"),
            "unknown root attribute": ('<project format="2" author="y"><name>x</name></project>', "author"),
            "missing format": ("<project><name>x</name></project>", "format"),
            "format 1": ('<project format="1" name="x"/>', '"1"'),
            "missing name": ('<project format="2"/>', "<name>"),
            "wrong root": ('<game format="2"><name>x</name></game>', "<game>"),
            "duplicate package": (_project_xml("<packages><li>a</li><li>a</li></packages>"), "twice"),
            "empty packages": (_project_xml("<packages/>"), "empty"),
            "two entries": (_project_xml("<entry><usergame>A</usergame></entry><entry><usergame>B</usergame></entry>"), "<entry>"),
            "entry without a usergame": (_project_xml("<entry/>"), "<usergame>"),
            "entry not a type name": (_project_xml("<entry><usergame>new Foo()</usergame></entry>"), "full name"),
            "text content": (_project_xml("hello"), "text"),
            "an opt-in without its package": (_project_xml("<experimental><li>Shadows</li></experimental>"), "package/Feature"),
            "an opt-in with two slashes": (_project_xml("<experimental><li>a/b/Shadows</li></experimental>"), "package/Feature"),
            "a repeated opt-in": (_project_xml("<experimental><li>a/Shadows</li><li>a/Shadows</li></experimental>"), "twice"),
            "an unknown audience": (_project_xml("<audiences><li>hots</li></audiences>"), "hots"),
            "the game-facing audience": (_project_xml("<audiences><li>game</li></audiences>"), "game"),
            "a repeated audience": (_project_xml("<audiences><li>host</li><li>host</li></audiences>"), "twice"),
            "a stated license without its file": (_project_xml("<nugetLicenses><li><id>A</id><license>MIT</license></li></nugetLicenses>"), "entry 1: <li> needs a <file>"),
            "a stated license's file outside the project": (_project_xml("<nugetLicenses><li><id>A</id><license>MIT</license><file>../a.txt</file></li></nugetLicenses>"), "../a.txt"),
            "a package stated twice, in other case": (_project_xml("<nugetLicenses><li><id>Some.A</id><license>MIT</license><file>a.txt</file></li><li><id>some.a</id><license>MIT</license><file>b.txt</file></li></nugetLicenses>"), "some.a"),
            "malformed": ("<project", "well-formed"),
        }
        for case, (text, fragment) in cases.items():
            with self.subTest(case=case):
                with self.assertRaises(projectgen.ProjectError) as raised:
                    projectgen.parse_project(text, "p.xml")
                self.assertIn(fragment, str(raised.exception))
                self.assertIn("p.xml", str(raised.exception))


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
            "not xml": ("<package", None, "well-formed"),
            "wrong root": ("<module/>", None, "<module>"),
            "unknown field": ("<package><depends/></package>", None, "<depends>"),
            "an attribute": ('<package auto="true"/>', None, "'auto'"),
            "a format": ('<package format="2"/>', None, "'format'"),
            "text": ("<package>glue</package>", None, "text"),
            "auto not true": ("<package><auto>yes</auto></package>", None, "yes"),
            "module twice": ("<package><module>A.B</module><module>A.C</module></package>", None, "twice"),
            "module not a type name": ("<package><module>Test.Module Core</module></package>", None, "full name"),
            "two projects": ("<package/>", "Test.Extra.csproj", "exactly one"),
        }
        for case, (marker, extra, fragment) in cases.items():
            with self.subTest(case=case):
                with tempfile.TemporaryDirectory() as directory:
                    engine = _engine(directory)
                    _write(os.path.join(engine, "src", "testcore", "package.xml"), marker)
                    if extra is not None:
                        _write(os.path.join(engine, "src", "testcore", "cs", extra), _csproj([]))
                    with self.assertRaises(projectgen.ProjectError) as raised:
                        projectgen.load_packages(engine)
                    self.assertIn("package.xml", str(raised.exception))
                    self.assertIn(fragment, str(raised.exception))

    def test_the_real_engines_packages_resolve(self) -> None:
        # The engine's own graph: every marker has its one project, every edge lands on a package, and no cycle exists. Glue packages can't be listed, so every other package is, which brings every glue package in.
        packages = projectgen.load_packages(util.repo_root())
        self.assertTrue(packages)
        listable = tuple(name for name, package in packages.items() if not package.auto)
        self.assertEqual(sorted(projectgen.package_closure(packages, listable, "the real tree")), sorted(packages))

    def test_a_glue_package_joins_when_everything_it_bridges_is_in(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            engine = _engine(directory)
            _package(engine, "testglue", ["testgeneral", "testwindow"], auto=True)
            # Glue over glue: it joins once the first glue has.
            _package(engine, "testglue2", ["testglue", "testcore"], auto=True)
            packages = projectgen.load_packages(engine)
            self.assertEqual(projectgen.package_closure(packages, ("testwindow", "testgeneral"), "p.xml"), ["testgeneral", "testcore", "testinput", "testwindow", "testglue", "testglue2"])
            # One side missing: neither joins.
            self.assertEqual(projectgen.package_closure(packages, ("testwindow",), "p.xml"), ["testcore", "testinput", "testwindow"])

    def test_glue_bridging_nothing_is_refused(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            engine = _engine(directory)
            _package(engine, "testglue", [], auto=True)
            with self.assertRaises(projectgen.ProjectError) as raised:
                projectgen.load_packages(engine)
            self.assertIn("testglue", str(raised.exception))

    def test_a_package_declares_its_module(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            engine = _engine(directory)
            _package(engine, "testpad", ["testinput"], module="Test.Pad.ModulePad")
            packages = projectgen.load_packages(engine)
            self.assertEqual(packages["testpad"].module, "Test.Pad.ModulePad")
            self.assertIsNone(packages["testinput"].module)

    def test_a_package_declares_its_features_against_the_engine_version(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            engine = _engine(directory)
            _package(engine, "testpad", ["testinput"], declared="<experimental><li>Rumble</li></experimental><graduated><Gyro>0.0.1</Gyro></graduated>")
            packages = projectgen.load_packages(engine)
            self.assertEqual(packages["testpad"].features.current, ("Rumble",))
            self.assertEqual([name for name, _ in packages["testpad"].features.graduated], ["Gyro"])
            self.assertEqual(packages["testinput"].features, features.NONE)
            # Measured against the engine's own version: a record from its future is refused.
            _package(engine, "testpad", ["testinput"], declared="<removed><Gyro>0.0.2</Gyro></removed>")
            with self.assertRaisesRegex(projectgen.ProjectError, "testpad.package.xml.*later than the engine's version"):
                projectgen.load_packages(engine)

    def test_packages_whose_csharp_names_collide_are_refused(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            engine = _engine(directory)
            _package(engine, "test-pad", [])
            _package(engine, "testPad", [])
            with self.assertRaisesRegex(projectgen.ProjectError, "both TestPad in C#"):
                projectgen.load_packages(engine)

    def test_listing_a_glue_package_is_refused(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            engine = _engine(directory)
            _package(engine, "testglue", ["testgeneral", "testwindow"], auto=True)
            packages = projectgen.load_packages(engine)
            with self.assertRaises(projectgen.ProjectError) as raised:
                projectgen.package_closure(packages, ("testglue",), "p.xml")
            self.assertIn("testglue", str(raised.exception))
            self.assertIn("p.xml", str(raised.exception))


class AssemblyName(unittest.TestCase):
    def test_words_run_together_capitalized(self) -> None:
        self.assertEqual(projectgen.assembly_name("usergame demo-2", "p.xml"), "UsergameDemo2")

    def test_a_name_without_a_leading_letter_is_refused(self) -> None:
        for name in ["2 Fast", "!!!"]:
            with self.subTest(name=name):
                with self.assertRaises(projectgen.ProjectError):
                    projectgen.assembly_name(name, "p.xml")


def _common_import(props: str) -> int:
    match = re.search(r'<Import Project="[^"]*Buckminster\.Common\.props"', props)
    assert match is not None
    return match.start()


class Plan(unittest.TestCase):
    def _project(self, directory: str, body: str, library: bool, name: str = "Test Game") -> str:
        project = os.path.join(directory, "testproject")
        _write(os.path.join(project, "project.xml"), _project_xml(body, name))
        if library:
            _write(os.path.join(project, "Test.Game.csproj"), '<Project Sdk="Microsoft.NET.Sdk"><Import Project=".buckminster/Project.props" /></Project>')
        return project

    # The RLL's test harness, whose fake platform renders offscreen, goes to a project's tests exactly when its closure holds the RLL, here through a dependency; the package's real name is the contract.
    def test_tests_get_the_render_harness_exactly_when_the_closure_holds_the_rll(self) -> None:
        for packages, expected in [('<packages><li>testgame</li></packages>', True), ('<packages><li>testwindow</li></packages>', False)]:
            with self.subTest(packages=packages), tempfile.TemporaryDirectory() as directory:
                engine = _engine(directory)
                _package(engine, "rll", ["testwindow"])
                _package(engine, "testgame", ["rll"])
                layout = projectgen.plan(self._project(directory, packages + '<entry><usergame>Test.Game.Entry</usergame></entry>', library=True), engine)
                self.assertEqual("Buckminster.Tests.Support.Rll.csproj" in layout.files["ProjectTests.props"], expected)
                self.assertIn("Buckminster.Tests.Support.Windowing.csproj", layout.files["ProjectTests.props"])

    def test_a_project_with_code_references_its_closure_and_its_entry(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            engine = _engine(directory)
            project = self._project(directory, '<packages><li>testwindow</li></packages><entry><usergame>Test.Game.Entry</usergame></entry>', library=True)
            layout = projectgen.plan(project, engine)
            props = layout.files["Project.props"]
            for name in ["testcore", "testinput", "testwindow"]:
                self.assertIn(f"Test.{name}.csproj", props)
            self.assertNotIn("testgeneral", props)
            self.assertLess(props.index("Test.testcore.csproj"), props.index("Test.testwindow.csproj"))
            self.assertEqual(layout.closure, ("testcore", "testinput", "testwindow"))
            program = layout.files[os.path.join("desktop", "Program.g.cs")]
            self.assertIn('HostDesktop.Run("Test Game", new global::Test.Game.Entry(), global::System.Array.Empty<global::Buckminster.IModule>(), args)', program)
            executor = layout.files[os.path.join("desktop", "Desktop.csproj")]
            self.assertIn("<AssemblyName>TestGame</AssemblyName>", executor)
            self.assertIn("Test.Game.csproj", executor)

    def _opting(self, directory: str, opt_ins: str, declared: str, version: str = "0.0.1-dev", library: bool = True) -> projectgen.Layout:
        engine = _engine(directory)
        _package(engine, "testpad", ["testinput"], declared=declared, version=version)
        entry = "<entry><usergame>Test.Game.Entry</usergame></entry>" if library else ""
        return projectgen.plan(self._project(directory, f"<packages><li>testpad</li></packages>{entry}<experimental>{opt_ins}</experimental>", library=library), engine)

    def test_opted_features_are_suppressed_everywhere_and_the_library_and_its_tests_filtered(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            layout = self._opting(directory, "<li>testpad/Rumble</li>", "<experimental><li>Rumble</li><li>Gyro</li></experimental>")
            self.assertEqual(layout.opted, (("testpad", "Rumble"),))
            for name in ("Project.props", "ProjectTests.props"):
                with self.subTest(file=name):
                    props = layout.files[name]
                    self.assertEqual(re.findall(r"<BuckminsterExperimentalOpted>(.*)</BuckminsterExperimentalOpted>", props), ["BUCKX_Testpad_Rumble"])
                    # src/RefFilter.targets suppresses them at the compile, where a csproj's own NoWarn can't drop them.
                    self.assertNotIn("<NoWarn>", props)
                    self.assertIn('<Import Project="$(BuckminsterRoot)src/RefFilter.targets" />', props)
            self.assertNotIn("BuckminsterStaleExperimental", layout.files["Project.props"])
            # The executables import Project.props too, and compile only generated code, against the full API: the filter is the library's alone there, while the suppression is everyone's.
            self.assertRegex(layout.files["Project.props"], r"<PropertyGroup>\s*<BuckminsterExperimentalOpted>")
            self.assertRegex(layout.files["Project.props"], r"<PropertyGroup Condition=\"'\$\(\[MSBuild\]::NormalizePath\(\$\(MSBuildProjectFullPath\)\)\)' == [^\"]*\">\s*<BuckminsterFilterReferences>true</BuckminsterFilterReferences>")
            self.assertRegex(layout.files["ProjectTests.props"], r"<PropertyGroup>\s*<BuckminsterFilterReferences>true</BuckminsterFilterReferences>")

    def test_the_executables_of_a_project_without_a_library_suppress_the_opted_features_but_arent_filtered(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            props = self._opting(directory, "<li>testpad/Rumble</li>", "<experimental><li>Rumble</li></experimental>", library=False).files["Project.props"]
            self.assertEqual(re.findall(r"<BuckminsterExperimentalOpted>(.*)</BuckminsterExperimentalOpted>", props), ["BUCKX_Testpad_Rumble"])
            self.assertNotIn("BuckminsterFilterReferences", props)

    def test_without_opt_ins_the_library_is_still_filtered(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            engine = _engine(directory)
            _package(engine, "testpad", ["testinput"], declared="<experimental><li>Rumble</li></experimental>")
            layout = projectgen.plan(self._project(directory, "<packages><li>testpad</li></packages><entry><usergame>Test.Game.Entry</usergame></entry>", library=True), engine)
            self.assertEqual(layout.opted, ())
            props = layout.files["Project.props"]
            self.assertEqual(re.findall(r"<BuckminsterExperimentalOpted>(.*)</BuckminsterExperimentalOpted>", props), [""])
            self.assertIn("<BuckminsterFilterReferences>true</BuckminsterFilterReferences>", props)

    # The library sees what <audiences> grants, implications included; its tests hold the host-facing API on top (owner call, 2026-12-18), which implies the binding-facing.
    def test_the_library_is_granted_its_audiences_and_its_tests_the_host_facing_api_too(self) -> None:
        for opted, library_grant in [("", ""), ("<audiences><li>binding</li></audiences>", "binding"), ("<audiences><li>host</li></audiences>", "binding;host")]:
            with self.subTest(opted=opted), tempfile.TemporaryDirectory() as directory:
                engine = _engine(directory)
                layout = projectgen.plan(self._project(directory, f"{_ANY_PACKAGES}<entry><usergame>Test.Game.Entry</usergame></entry>{opted}", library=True), engine)
                grant = r"<BuckminsterAudiencesGranted>(.*)</BuckminsterAudiencesGranted>"
                self.assertEqual(re.findall(grant, layout.files["Project.props"]), [library_grant])
                self.assertEqual(re.findall(grant, layout.files["ProjectTests.props"]), ["binding;host"])

    def test_an_opt_in_outside_the_closure_or_undeclared_is_refused(self) -> None:
        cases = {
            "<li>testgeneral/Rumble</li>": "'testgeneral' isn't one of the project's packages",
            "<li>testpad/Gyro</li>": "src/testpad/package.xml doesn't declare",
            "<li>testpad/Rumble</li><li>testpad/Rumble</li>": "lists .testpad/Rumble. twice",
        }
        for opt_ins, expected in cases.items():
            with self.subTest(opt_ins=opt_ins), tempfile.TemporaryDirectory() as directory:
                with self.assertRaisesRegex(projectgen.ProjectError, expected):
                    self._opting(directory, opt_ins, "<experimental><li>Rumble</li></experimental><graduated><Old>0.0.1</Old></graduated>")

    def test_a_graduated_or_removed_opt_in_warns_from_the_library_in_its_window(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            layout = self._opting(directory, "<li>testpad/Old</li><li>testpad/Gone</li>", "<graduated><Old>0.1.0</Old></graduated><removed><Gone>0.2.0</Gone></removed>", version="0.2.3")
            props = layout.files["Project.props"]
            self.assertEqual(layout.opted, ())
            self.assertNotIn("<NoWarn>", props)
            warnings = re.findall(r'<Warning Text="([^"]*)" />', props)
            self.assertEqual(len(warnings), 2)
            self.assertIn("testpad/Old, which graduated in 0.1.0", warnings[0])
            self.assertIn("testpad/Gone, which was removed in 0.2.0", warnings[1])
            # From the library alone, which the executables import Project.props beside.
            self.assertIn("BeforeTargets=\"CoreCompile\" Condition=\"'$([MSBuild]::NormalizePath($(MSBuildProjectFullPath)))'", props)
            self.assertNotIn("Warning", layout.files["ProjectTests.props"])

    def test_a_zero_code_projects_stale_opt_in_warns_from_its_executables(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            props = self._opting(directory, "<li>testpad/Old</li>", "<graduated><Old>0.0.1</Old></graduated>", library=False).files["Project.props"]
            self.assertIn('<Target Name="BuckminsterStaleExperimental" BeforeTargets="CoreCompile">', props)

    def test_a_zero_code_project_runs_no_usergame_and_references_no_library(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            layout = projectgen.plan(self._project(directory, _ANY_PACKAGES, library=False), _engine(directory))
            self.assertIn("HostDesktop.Run(\"Test Game\", null, global::System.Array.Empty<global::Buckminster.IModule>(), args)", layout.files[os.path.join("desktop", "Program.g.cs")])
            self.assertNotIn("Test.Game.csproj", layout.files[os.path.join("desktop", "Desktop.csproj")])
            self.assertIsNone(layout.library)

    # Every package in the closure that declares a module boots it, a glue package's included, constructed in closure order (dependencies first, ties by name) rather than project.xml's line order, on both executables.
    def test_the_closures_modules_are_constructed_in_closure_order(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            engine = _engine(directory)
            _package(engine, "testpad", ["testinput"], module="Test.Pad.ModulePad")
            _package(engine, "testaudio", ["testcore"], module="Test.Audio.ModuleAudio")
            _package(engine, "testglue", ["testpad", "testgeneral"], auto=True, module="Test.Glue.ModuleGlue")
            _package(engine, "testinert", ["testcore"], module="Test.Inert.ModuleInert")
            layout = projectgen.plan(self._project(directory, '<packages><li>testpad</li><li>testgeneral</li><li>testaudio</li></packages>', library=False), engine)
            modules = "new global::Buckminster.IModule[] { new global::Test.Audio.ModuleAudio(), new global::Test.Pad.ModulePad(), new global::Test.Glue.ModuleGlue() }"
            self.assertIn(f'HostDesktop.Run("Test Game", null, {modules}, args)', layout.files[os.path.join("desktop", "Program.g.cs")])
            self.assertIn(f'HostWeb.Start("Test Game", null, {modules})', layout.files[os.path.join("web", "Program.g.cs")])

    # The web executable mirrors the desktop one: same assembly name and library, the web host in place of the desktop one, the shared wasm link, and a page whose title is the project's name, escaped. It stays out of the solution, so a desktop build never needs the wasm link's inputs.
    def test_the_web_executable_mirrors_the_desktop_one(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            project = self._project(directory, '<entry><usergame>Test.Game.Entry</usergame></entry>', library=True, name="Test &lt;Game&gt;")
            layout = projectgen.plan(project, _engine(directory))
            web = layout.files[os.path.join("web", "Web.csproj")]
            self.assertIn('Sdk="Microsoft.NET.Sdk.WebAssembly"', web)
            self.assertIn("<AssemblyName>TestGame</AssemblyName>", web)
            self.assertIn("src/WasmLink.props", web)
            self.assertIn("Buckminster.Host.Web.csproj", web)
            self.assertIn("Test.Game.csproj", web)
            self.assertNotIn("Host.Desktop", web)
            self.assertIn('HostWeb.Start("Test <Game>", new global::Test.Game.Entry(), global::System.Array.Empty<global::Buckminster.IModule>())', layout.files[os.path.join("web", "Program.g.cs")])
            self.assertIn("<title>Test &lt;Game&gt;</title>", layout.files[os.path.join("web", "wwwroot", "index.html")])
            self.assertIn("testNotice();\ntestStart();\n", layout.files[os.path.join("web", "wwwroot", "main.js")])
            self.assertNotIn("web/", layout.files["Project.slnx"])
            self.assertEqual(layout.web_project, os.path.join(project, projectgen.GENERATED_DIR, "web", "Web.csproj"))

    # The iOS app's managed half mirrors it likewise: self-contained, with no launcher of .NET's, and out of the solution, which would restore its runtime.
    def test_the_ios_executable_mirrors_the_desktop_one(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            project = self._project(directory, '<entry><usergame>Test.Game.Entry</usergame></entry>', library=True, name="Test &lt;Game&gt;")
            _write(os.path.join(project, "content", "a.png"), "")
            layout = projectgen.plan(project, _engine(directory))
            ios = layout.files[os.path.join("ios", "Ios.csproj")]
            for part in ("<AssemblyName>TestGame</AssemblyName>", "<RuntimeIdentifier>iossimulator-arm64</RuntimeIdentifier>", "<SelfContained>true</SelfContained>", "<UseAppHost>false</UseAppHost>", "Buckminster.Host.Ios.csproj", "Test.Game.csproj", 'Include="Buckminster.ContentDirectory" Value="content"', 'CopyToPublishDirectory="PreserveNewest"'):
                self.assertIn(part, ios)
            self.assertNotIn("Host.Desktop", ios)
            self.assertIn('HostIos.Run("Test <Game>", new global::Test.Game.Entry(), global::System.Array.Empty<global::Buckminster.IModule>(), args)', layout.files[os.path.join("ios", "Program.g.cs")])
            self.assertNotIn("ios/", layout.files["Project.slnx"])
            self.assertEqual(layout.ios_project, os.path.join(project, projectgen.GENERATED_DIR, "ios", "Ios.csproj"))

    def test_the_android_app_is_built_from_the_same_project(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            project = self._project(directory, '<entry><usergame>Test.Game.Entry</usergame></entry>', library=True)
            layout = projectgen.plan(project, _engine(directory))
            android = layout.files[os.path.join("android", "Android.csproj")]
            for part in ("<AssemblyName>TestGame</AssemblyName>", f"<TargetFramework>{projectgen.ANDROID_TARGET_FRAMEWORK}</TargetFramework>", f"<SupportedOSPlatformVersion>{androidprocessor.MINIMUM_API}</SupportedOSPlatformVersion>", "Buckminster.Host.AndroidApp.csproj", "Test.Game.csproj"):
                self.assertIn(part, android)
            self.assertNotIn("Host.Desktop", android)
            # What Android takes for an app's id: parts of letters, digits and underscores, each after a letter.
            self.assertRegex(projectgen.app_id(layout.executable), r"^[A-Za-z]\w*(\.[A-Za-z]\w*)+$")
            self.assertNotIn("com.", "".join(element.text or "" for element in ElementTree.fromstring(android).iter("ApplicationId")))
            self.assertIn(f"<ApplicationId>{projectgen.app_id(layout.executable)}</ApplicationId>", android)
            program = layout.files[os.path.join("android", "Program.g.cs")]
            self.assertIn('return "Test Game";', program)
            self.assertIn("EnableOnBackInvokedCallback = true", program)
            self.assertIn("return new global::Test.Game.Entry();", program)
            self.assertNotIn("android/", layout.files["Project.slnx"])
            self.assertEqual(layout.android_project, os.path.join(project, projectgen.GENERATED_DIR, "android", "Android.csproj"))

    def test_a_development_android_app_is_the_projects_but_for_its_id_and_name(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            project = self._project(directory, _ANY_PACKAGES + "<app><id>com.mystudio.mygame</id><version>1.2.0</version><build>7</build><icon><foreground>art/front.png</foreground><background>art/back.png</background></icon><orientation>landscape</orientation></app>", library=False)
            for name in ("front.png", "back.png"):
                os.makedirs(os.path.join(project, "art"), exist_ok=True)
                with open(os.path.join(project, "art", name), "wb") as handle:
                    handle.write(appinfo_test.png(512, 512))
            layout = projectgen.plan(project, _engine(directory))
            android = ElementTree.fromstring(layout.files[os.path.join("android", "Android.csproj")])
            groups: dict[str | None, dict[str, str | None]] = {}
            for group in android.iter("PropertyGroup"):
                groups.setdefault(group.get("Condition"), {}).update({element.tag: element.text for element in group})
            development, exported = groups[None], groups["'$(BuckminsterExport)' == 'true'"]
            self.assertEqual({tag: development[tag] for tag in ("ApplicationId", "ApplicationTitle", "ApplicationVersion", "ApplicationDisplayVersion")}, {"ApplicationId": projectgen.app_id(layout.executable), "ApplicationTitle": "Test Game (dev)", "ApplicationVersion": "7", "ApplicationDisplayVersion": "1.2.0"})
            # What an export makes of the same files.
            self.assertEqual((exported["ApplicationId"], exported["ApplicationTitle"]), ("com.mystudio.mygame", "Test Game"))
            self.assertEqual({item.get("Link") for item in android.iter("AndroidResource")}, {"Resources/xml/backup_rules.xml", "Resources/mipmap-anydpi/icon.xml", "Resources/drawable-nodpi/icon_foreground.png", "Resources/drawable-nodpi/icon_background.png"})
            projectgen.write(layout)
            for item in android.iter("AndroidResource"):
                self.assertTrue(os.path.isfile(os.path.join(os.path.dirname(layout.android_project), item.get("Include", ""))))
            # Android copies a game's saves and nothing else, and nothing of a development app.
            copied: dict[str | None, set[str | None]] = {}
            for item in android.iter("AndroidResource"):
                if item.get("Link") == "Resources/xml/backup_rules.xml":
                    rules = ElementTree.fromstring(layout.files[os.path.join("android", item.get("Include", ""))])
                    self.assertEqual([mode.tag for mode in rules], ["cloud-backup", "device-transfer"])
                    copied[item.get("Condition")] = {include.get("path") for mode in rules for include in mode}
            self.assertEqual(copied["'$(BuckminsterExport)' == 'true'"], {"saves"})
            self.assertNotIn("saves", copied["'$(BuckminsterExport)' != 'true'"])
            manifest = ElementTree.fromstring(layout.files[os.path.join("android", "manifest.xml")])
            application, activity = manifest.find("application"), manifest.find("application/activity")
            assert application is not None and activity is not None
            android_attribute = "{http://schemas.android.com/apk/res/android}"
            self.assertEqual(application.get(android_attribute + "icon"), "@mipmap/icon")
            self.assertEqual(application.get(android_attribute + "dataExtractionRules"), "@xml/backup_rules")
            self.assertEqual(activity.get(android_attribute + "screenOrientation"), "sensorLandscape")

    def test_an_older_image_put_back_as_the_icon_is_new_to_the_build(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            engine = _engine(directory)
            project = self._project(directory, _ANY_PACKAGES + "<app><icon><foreground>front.png</foreground><background>front.png</background></icon></app>", library=False)
            source = os.path.join(project, "front.png")
            copy = os.path.join(project, projectgen.GENERATED_DIR, projectgen.ANDROID_ICON_FOREGROUND)
            for size, dated in ((512, 2_000_000_000), (600, 1_000_000_000)):
                with open(source, "wb") as handle:
                    handle.write(appinfo_test.png(size, size))
                os.utime(source, (dated, dated))
                before = time.time_ns()
                projectgen.write(projectgen.plan(project, engine))
                with open(copy, "rb") as handle:
                    self.assertEqual(handle.read(), appinfo_test.png(size, size))
                # Coarser than the clock on some filesystems.
                self.assertGreater(os.stat(copy).st_mtime_ns, before - 5_000_000_000)
            unchanged = os.stat(copy).st_mtime_ns
            projectgen.write(projectgen.plan(project, engine))
            self.assertEqual(os.stat(copy).st_mtime_ns, unchanged)

    def test_storage_goes_by_the_id_and_by_another_in_development(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            layout = projectgen.plan(self._project(directory, _ANY_PACKAGES + "<app><id>com.mystudio.mygame</id></app>", library=False), _engine(directory))
            for name in ("Desktop", "Android", "Ios", "Web"):
                with self.subTest(executable=name):
                    text = layout.files[os.path.join(name.lower(), f"{name}.csproj")]
                    ids = {element.get("Condition"): element.text for element in ElementTree.fromstring(text).iter("BuckminsterStorageId")}
                    self.assertEqual(ids["'$(BuckminsterExport)' == 'true'"], "com.mystudio.mygame")
                    # Beside the installed game's, and no id a game can have, so never another game's either.
                    with self.assertRaises(projectgen.ProjectError):
                        projectgen.parse_project(_project_xml(f"<app><id>{ids[None]}</id></app>"), "p.xml")
                    self.assertIn('Include="Buckminster.StorageId" Value="$(BuckminsterStorageId)"', text)
            # A test has the storage it makes itself, and no other.
            self.assertNotIn("StorageId", layout.files["ProjectTests.props"] + layout.files["Project.props"])

    def test_a_project_without_an_id_has_no_storage(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            layout = projectgen.plan(self._project(directory, _ANY_PACKAGES, library=False), _engine(directory))
            self.assertFalse([name for name, text in layout.files.items() if "StorageId" in text and not name.endswith(".js")])

    def test_a_project_without_an_app_group_leaves_the_icon_and_the_orientation_to_android(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            layout = projectgen.plan(self._project(directory, _ANY_PACKAGES, library=False), _engine(directory))
            self.assertNotIn("mipmap", layout.files[os.path.join("android", "Android.csproj")])
            for attribute in ("android:icon", "screenOrientation"):
                self.assertNotIn(attribute, layout.files[os.path.join("android", "manifest.xml")])

    # A project's content/ reaches every executable that runs it: the desktop one reads it in place unless an export ships it, the game's tests read it in place, and the web one stages its mirror into the in-memory filesystem. The library compiles nothing from it.
    def test_content_reaches_each_executable(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            project = self._project(directory, '<entry><usergame>Test.Game.Entry</usergame></entry>', library=True)
            _write(os.path.join(project, "content", "a.png"), "")
            layout = projectgen.plan(project, _engine(directory))
            self.assertEqual(layout.content, os.path.join(project, "content"))
            # As the generated MSBuild writes paths, with forward slashes.
            content = os.path.join(project, "content").replace("\\", "/")
            desktop = layout.files[os.path.join("desktop", "Desktop.csproj")]
            self.assertIn(f"<BuckminsterContentDirectory>{content}</BuckminsterContentDirectory>", desktop)
            self.assertIn("'$(BuckminsterExport)' == 'true'\">content</BuckminsterContentDirectory>", desktop)
            self.assertIn('RuntimeHostConfigurationOption Include="Buckminster.ContentDirectory" Value="$(BuckminsterContentDirectory)"', desktop)
            self.assertIn(f'RuntimeHostConfigurationOption Include="Buckminster.ContentDirectory" Value="{content}"', layout.files["ProjectTests.props"])
            web = layout.files[os.path.join("web", "Web.csproj")]
            self.assertIn('RuntimeHostConfigurationOption Include="Buckminster.ContentDirectory" Value="/content"', web)
            self.assertIn("WasmFilesToIncludeInFileSystem", web)
            self.assertIn("content/**", layout.files["Project.props"])

    def test_no_content_means_no_content_glue(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            layout = projectgen.plan(self._project(directory, '<entry><usergame>Test.Game.Entry</usergame></entry>', library=True), _engine(directory))
            self.assertIsNone(layout.content)
            for name in [os.path.join("desktop", "Desktop.csproj"), os.path.join("web", "Web.csproj"), "ProjectTests.props"]:
                self.assertNotIn("ContentDirectory", layout.files[name], name)
            self.assertNotIn("WasmFilesToIncludeInFileSystem", layout.files[os.path.join("web", "Web.csproj")])

    # A web build variant's directories (src/WasmVariant.props) can only be set ahead of the SDK's props, and Project.props defines what the rest of the file names, so the generated project imports them in exactly this order.
    def test_the_web_executable_imports_the_variant_dirs_before_the_sdk(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            layout = projectgen.plan(self._project(directory, _ANY_PACKAGES, library=False), _engine(directory))
            web = layout.files[os.path.join("web", "Web.csproj")]
            order = [web.index(marker) for marker in ("WasmVariant.props", 'Project="Sdk.props"', "../Project.props", "src/WasmLink.props", 'Project="Sdk.targets"')]
            self.assertEqual(order, sorted(order))
            self.assertTrue(web.lstrip().startswith("<Project>"), "an explicit SDK import, not <Project Sdk=...>")

    # An export stamps each assembly with its own repository's commit (src/Buckminster.Common.props sets SourceRevisionId from BuckminsterRevision): a project's generated props pick the project's revision, before the shared props read it, and the engine's own props the engine's. The engine's demos share the engine's repository, so an export of one can't tell the two apart; this pins the wiring instead.
    def test_each_side_stamps_its_own_repositorys_revision(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            layout = projectgen.plan(self._project(directory, _ANY_PACKAGES, library=True), _engine(directory))
            for name in ("Project.props", "ProjectTests.props"):
                with self.subTest(props=name):
                    props = layout.files[name]
                    self.assertIn("<BuckminsterRevision>$(BuckminsterProjectRevision)</BuckminsterRevision>", props)
                    self.assertNotIn("BuckminsterEngineRevision", props)
                    self.assertLess(props.index("<BuckminsterRevision>"), _common_import(props))
        with open(os.path.join(util.repo_root(), "src", "Directory.Build.props"), encoding="utf-8") as handle:
            engine = handle.read()
        self.assertIn("<BuckminsterRevision>$(BuckminsterEngineRevision)</BuckminsterRevision>", engine)
        self.assertNotIn("BuckminsterProjectRevision", engine)
        self.assertLess(engine.index("<BuckminsterRevision>"), _common_import(engine))
        with open(os.path.join(util.repo_root(), "src", "Buckminster.Common.props"), encoding="utf-8") as handle:
            common = handle.read()
        self.assertIn("<SourceRevisionId Condition=\"'$(BuckminsterRevision)' != ''\">$(BuckminsterRevision)</SourceRevisionId>", common)

    def test_a_project_with_no_entry_and_no_packages_is_refused(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            with self.assertRaises(projectgen.ProjectError) as raised:
                projectgen.plan(self._project(directory, "", library=False), _engine(directory))
            self.assertIn("project.xml", str(raised.exception))

    # The project's name reaches the running game as a runtime option (the stage's default title), set where every executable and the game's tests import it, as an MSBuild literal.
    def test_the_name_is_a_runtime_option_everywhere(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            layout = projectgen.plan(self._project(directory, _ANY_PACKAGES, library=True, name="Game: 50% of $(It); &amp; more"), _engine(directory))
            option = '<RuntimeHostConfigurationOption Include="Buckminster.ProjectName" Value="Game: 50%25 of %24(It)%3B &amp; more" />'
            self.assertIn(option, layout.files["Project.props"])
            self.assertIn(option, layout.files["ProjectTests.props"])
            for executable in [os.path.join("desktop", "Desktop.csproj"), os.path.join("web", "Web.csproj")]:
                self.assertIn('<Import Project="../Project.props" />', layout.files[executable])

    def test_the_name_is_a_safe_cs_literal(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            layout = projectgen.plan(self._project(directory, _ANY_PACKAGES, library=False, name='Say &quot;hi&quot; \\o/'), _engine(directory))
            self.assertIn('Run("Say \\"hi\\" \\\\o/", null, ', layout.files[os.path.join("desktop", "Program.g.cs")])

    def test_an_icon_that_isnt_there_is_refused(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            with self.assertRaises(projectgen.ProjectError) as raised:
                projectgen.plan(self._project(directory, _ANY_PACKAGES + "<app><icon><foreground>front.png</foreground><background>back.png</background></icon></app>", library=False), _engine(directory))
            self.assertIn("front.png", str(raised.exception))
            self.assertIn("project.xml", str(raised.exception))

    def test_structural_refusals(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            engine = _engine(directory)
            entry_without_code = self._project(directory, '<entry><usergame>Test.Game.Entry</usergame></entry>', library=False)
            with self.assertRaises(projectgen.ProjectError):
                projectgen.plan(entry_without_code, engine)
        with tempfile.TemporaryDirectory() as directory:
            engine = _engine(directory)
            two_libraries = self._project(directory, _ANY_PACKAGES, library=True)
            _write(os.path.join(two_libraries, "Test.Other.csproj"), "<Project/>")
            with self.assertRaises(projectgen.ProjectError) as raised:
                projectgen.plan(two_libraries, engine)
            self.assertIn("at most one library", str(raised.exception))
        with tempfile.TemporaryDirectory() as directory:
            with self.assertRaises(projectgen.ProjectError) as raised:
                projectgen.plan(os.path.join(directory, "nothing"), _engine(directory))
            self.assertIn("project.xml", str(raised.exception))

    # project.xml's packages are the one way a project takes engine packages, which an export's native link follows (tools/lib/linkset.py).
    def test_a_library_referencing_an_engine_package_directly_is_refused(self) -> None:
        for include in ["$(BuckminsterRoot)src/testgeneral/cs/Test.testgeneral.csproj", "../engine/src/testgeneral/cs/Test.testgeneral.csproj"]:
            with self.subTest(include=include), tempfile.TemporaryDirectory() as directory:
                engine = _engine(directory)
                project = self._project(directory, '<packages><li>testcore</li></packages>', library=False)
                _write(os.path.join(project, "Test.Game.csproj"), _csproj([include]))
                with self.assertRaises(projectgen.ProjectError) as raised:
                    projectgen.plan(project, engine)
                self.assertIn("testgeneral", str(raised.exception))
                self.assertIn("project.xml", str(raised.exception))

    # Only packages are a game's API: an engine project that isn't one (test support, the hosts, the tools) isn't the reference filter's to judge, and nothing ships it.
    def test_a_library_referencing_an_engine_project_that_isnt_a_package_is_refused(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            engine = _engine(directory)
            _write(os.path.join(engine, "src", "testsupport", "cs", "Test.testsupport.csproj"), _csproj([]))
            project = self._project(directory, _ANY_PACKAGES, library=False)
            _write(os.path.join(project, "Test.Game.csproj"), _csproj(["$(BuckminsterRoot)src/testsupport/cs/Test.testsupport.csproj"]))
            with self.assertRaises(projectgen.ProjectError) as raised:
                projectgen.plan(project, engine)
            # Lowercased on Windows, where the walk compares normcased paths.
            self.assertIn("test.testsupport.csproj", str(raised.exception).lower())

    def test_a_project_kept_in_the_engine_may_have_libraries_of_its_own(self) -> None:
        for home in conventions.PROJECT_DIRS:
            with self.subTest(home=home), tempfile.TemporaryDirectory() as directory:
                engine = _engine(directory)
                project = os.path.join(engine, *home.split("/"), "testproject")
                _write(os.path.join(project, projectgen.PROJECT_FILE), _project_xml(_ANY_PACKAGES))
                _write(os.path.join(project, "Test.Game.csproj"), _csproj(["libs/Test.Lib.csproj"]))
                _write(os.path.join(project, "libs", "Test.Lib.csproj"), _csproj([]))
                projectgen.plan(project, engine)

    def test_an_engine_package_reached_through_the_projects_own_csproj_is_refused(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            engine = _engine(directory)
            project = self._project(directory, _ANY_PACKAGES, library=False)
            _write(os.path.join(project, "Test.Game.csproj"), _csproj(["../shared/Test.Shared.csproj"]))
            _write(os.path.join(directory, "shared", "Test.Shared.csproj"), _csproj(["$(MSBuildThisFileDirectory)../engine/src/testcore/cs/Test.testcore.csproj"]))
            with self.assertRaises(projectgen.ProjectError) as raised:
                projectgen.plan(project, engine)
            self.assertIn("testcore", str(raised.exception))

    def test_the_projects_own_references_and_its_tests_references_pass(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            engine = _engine(directory)
            project = self._project(directory, '<packages><li>testcore</li></packages>', library=False)
            _write(os.path.join(project, "Test.Game.csproj"), _csproj(["../shared/Test.Shared.csproj"]))
            _write(os.path.join(directory, "shared", "Test.Shared.csproj"), _csproj([]))
            # Tests never ship, so they may reach any engine project.
            _write(os.path.join(project, "tests", "Unit", "Test.Game.Tests.csproj"), _csproj(["$(BuckminsterRoot)src/testgeneral/cs/Test.testgeneral.csproj"]))
            projectgen.plan(project, engine)

    def test_a_library_reference_the_tool_cant_resolve_is_refused(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            engine = _engine(directory)
            project = self._project(directory, _ANY_PACKAGES, library=False)
            _write(os.path.join(project, "Test.Game.csproj"), _csproj(["$(SomewhereElse)Test.Shared.csproj"]))
            with self.assertRaises(projectgen.ProjectError):
                projectgen.plan(project, engine)

    def test_an_executable_named_like_its_library_is_refused(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            project = self._project(directory, _ANY_PACKAGES, library=False, name="Test Game")
            _write(os.path.join(project, "TestGame.csproj"), "<Project/>")
            with self.assertRaises(projectgen.ProjectError) as raised:
                projectgen.plan(project, _engine(directory))
            self.assertIn("collides", str(raised.exception))

    # Engine assemblies let assemblies named like engine tests see their internals (tools/lib/conventions.py), so a project assembly named that way would see every internal, the reference filter's hidden API included.
    def test_a_project_assembly_named_like_an_engine_test_assembly_is_refused(self) -> None:
        for relative in ["Buckminster.Tests.Core.csproj", os.path.join("tests", "Unit", "Buckminster.Tests.csproj"), "buckminster.tests.Game.csproj"]:
            with self.subTest(relative=relative), tempfile.TemporaryDirectory() as directory:
                project = self._project(directory, _ANY_PACKAGES, library=True)
                _write(os.path.join(project, relative), "<Project/>")
                with self.assertRaises(projectgen.ProjectError) as raised:
                    projectgen.plan(project, _engine(directory))
                self.assertIn(os.path.basename(relative), str(raised.exception))

    # A shader set's generated class is written against the RHL, so a project with one must list the RHL's package (named rhl here as in the engine, since the rule names it).
    def test_a_shader_set_needs_the_rhl_package(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            engine = _engine(directory)
            _package(engine, "rhl", ["testcore"])
            without = self._project(directory, _ANY_PACKAGES, library=True)
            _write(os.path.join(without, "quad.shaderset"), "")
            with self.assertRaises(projectgen.ProjectError) as raised:
                projectgen.plan(without, engine)
            self.assertIn("rhl", str(raised.exception))
            _write(os.path.join(without, "project.xml"), _project_xml('<packages><li>rhl</li></packages>'))
            self.assertIsNotNone(projectgen.plan(without, engine).shaders)

    def test_tests_without_a_library_are_refused(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            project = self._project(directory, _ANY_PACKAGES, library=False)
            _write(os.path.join(project, "tests", "Unit", "Test.Game.Tests.csproj"), "<Project/>")
            with self.assertRaises(projectgen.ProjectError) as raised:
                projectgen.plan(project, _engine(directory))
            self.assertIn("no library", str(raised.exception))

    def test_tests_are_found_and_solved(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            project = self._project(directory, _ANY_PACKAGES, library=True)
            _write(os.path.join(project, "tests", "Unit", "Test.Game.Tests.csproj"), "<Project/>")
            layout = projectgen.plan(project, _engine(directory))
            self.assertEqual(len(layout.tests), 1)
            self.assertIn("../tests/Unit/Test.Game.Tests.csproj", layout.files["Project.slnx"])
            self.assertIn("../Test.Game.csproj", layout.files["Project.slnx"])

    def test_shaders_compile_into_the_library_alone(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            project = self._project(directory, _ANY_PACKAGES, library=True)
            _write(os.path.join(project, "shaders", "tri.hlsl"), "")
            layout = projectgen.plan(project, _engine(directory))
            assert layout.shaders is not None
            self.assertEqual([os.path.basename(path) for path in layout.shaders.sources], ["tri.hlsl"])
            self.assertEqual(layout.shaders.namespace, "Test.Game")
            props = layout.files["Project.props"]
            # The executable imports Project.props too, so the shader items are conditioned on the library's own path.
            self.assertIn("NormalizePath($(MSBuildProjectFullPath))", props)
            self.assertIn("Test.Game.csproj", props)
            self.assertIn("shaders/*.g.cs", props)

    def test_shaders_without_a_library_are_refused(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            project = self._project(directory, _ANY_PACKAGES, library=False)
            _write(os.path.join(project, "tri.hlsl"), "")
            with self.assertRaises(projectgen.ProjectError) as raised:
                projectgen.plan(project, _engine(directory))
            self.assertIn("tri.hlsl is a shader", str(raised.exception))

    def test_write_is_idempotent(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            layout = projectgen.plan(self._project(directory, _ANY_PACKAGES, library=False), _engine(directory))
            projectgen.write(layout)
            program = os.path.join(layout.project_dir, projectgen.GENERATED_DIR, "desktop", "Program.g.cs")
            before = os.stat(program).st_mtime_ns
            os.utime(program, ns=(before - 10_000_000_000, before - 10_000_000_000))
            projectgen.write(layout)
            self.assertEqual(os.stat(program).st_mtime_ns, before - 10_000_000_000, "an unchanged file must not be rewritten")


# How a project's tests run is the project's choice, so the setup it shares with the engine's own test projects brings neither the engine cycle around each test nor the engine's meta-tests; those come from the engine's own half.
class TestPolicy(unittest.TestCase):
    def test_only_the_engines_own_test_projects_get_the_engines_test_policy(self) -> None:
        def policy(name: str) -> tuple[list[str], list[str]]:
            root = ElementTree.parse(os.path.join(util.repo_root(), "src", name)).getroot()
            return [item.get("Include", "") for item in root.iter("AssemblyAttribute")], [item.get("Include", "") for item in root.iter("Compile")]

        self.assertEqual(policy("Buckminster.Tests.props"), ([], []))
        self.assertEqual(policy("Directory.Build.props"), (["Buckminster.Tests.EngineScopeAfterEachTestAttribute"], ["$(MSBuildThisFileDirectory)test-support/meta/*.cs"]))


# Only desktop executables carry the desktop native libraries (src/NativeDesktop.props), so no library carries them into a wasm build: in the tree, the test runners' Buckminster.Tests.props alone; among generated projects, the desktop executable, never the web one.
class NativeDesktop(unittest.TestCase):
    def test_only_the_test_runners_props_imports_it_in_the_tree(self) -> None:
        src = os.path.join(util.repo_root(), "src")
        importers: list[str] = []
        for directory, subdirs, names in os.walk(src):
            subdirs[:] = sorted(name for name in subdirs if name not in ("bin", "obj", "target", "node_modules", projectgen.GENERATED_DIR))
            for name in sorted(names):
                if name.endswith((".csproj", ".props", ".targets")):
                    root = ElementTree.parse(os.path.join(directory, name)).getroot()
                    if any(item.get("Project", "").replace("\\", "/").endswith("NativeDesktop.props") for item in root.iter("Import")):
                        importers.append(os.path.relpath(os.path.join(directory, name), src).replace(os.sep, "/"))
        self.assertEqual(importers, ["Buckminster.Tests.props"])

    def test_a_projects_own_csproj_importing_a_platforms_wiring_is_refused(self) -> None:
        for csproj, imported in [("Test.Game.csproj", "$(BuckminsterRoot)src/NativeDesktop.props"), (os.path.join("tests", "Unit", "Test.Game.Tests.csproj"), "../../engine/src/WasmLink.props")]:
            with self.subTest(csproj=csproj), tempfile.TemporaryDirectory() as directory:
                engine = _engine(directory)
                project = os.path.join(directory, "testproject")
                _write(os.path.join(project, "project.xml"), _project_xml(_ANY_PACKAGES))
                _write(os.path.join(project, "Test.Game.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />")
                _write(os.path.join(project, csproj), f"<Project Sdk=\"Microsoft.NET.Sdk\"><Import Project=\"{imported}\" /></Project>")
                with self.assertRaises(projectgen.ProjectError) as raised:
                    projectgen.plan(project, engine)
                self.assertIn(os.path.basename(imported), str(raised.exception))

    def test_the_generated_desktop_executable_imports_it_and_the_web_one_doesnt(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            engine = _engine(directory)
            project = os.path.join(directory, "testproject")
            _write(os.path.join(project, "project.xml"), _project_xml(_ANY_PACKAGES))
            layout = projectgen.plan(project, engine)
            self.assertIn("src/NativeDesktop.props", layout.files[os.path.join("desktop", "Desktop.csproj")])
            self.assertNotIn("NativeDesktop.props", layout.files[os.path.join("web", "Web.csproj")])
            self.assertNotIn("NativeDesktop.props", layout.files["Project.props"])


class Mirror(unittest.TestCase):
    def test_mirror_copies_updates_and_prunes(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            source = os.path.join(directory, "source")
            target = os.path.join(directory, "target")
            _write(os.path.join(source, "a.png"), "a")
            _write(os.path.join(source, "sub", "b.txt"), "b")
            _write(os.path.join(target, "stale.txt"), "x")
            _write(os.path.join(target, "gone", "c.txt"), "x")
            projectgen.mirror(source, target)
            self.assertEqual(sorted(os.path.relpath(os.path.join(root, name), target) for root, _, names in os.walk(target) for name in names), ["a.png", os.path.join("sub", "b.txt")])
            unchanged = os.stat(os.path.join(target, "a.png")).st_mtime_ns
            _write(os.path.join(source, "sub", "b.txt"), "bb")
            projectgen.mirror(source, target)
            with open(os.path.join(target, "sub", "b.txt"), encoding="utf-8") as handle:
                self.assertEqual(handle.read(), "bb")
            self.assertEqual(os.stat(os.path.join(target, "a.png")).st_mtime_ns, unchanged, "an unchanged file must not be copied again")
            projectgen.mirror(None, target)
            self.assertFalse(os.path.exists(target))


def _link_folder(target: str, link: str) -> None:
    """A link to the folder `target` at `link`: on Windows a junction, which needs no privilege, where a symlink needs Developer Mode or elevation."""
    if sys.platform == "win32":
        import _winapi
        _winapi.CreateJunction(target, link)
    else:
        os.symlink(target, link)


class ProjectDirGiven(unittest.TestCase):
    @unittest.skipIf(sys.platform == "win32", "Windows keeps the path as given")
    def test_a_project_reached_through_a_symlink_is_named_where_it_is(self) -> None:
        with tempfile.TemporaryDirectory() as scratch:
            root = os.path.realpath(scratch)
            game = os.path.join(root, "deeper", "down", "game")
            os.makedirs(game)
            os.symlink(os.path.dirname(game), os.path.join(root, "link"))
            with mock.patch.dict(os.environ, {util.INVOCATION_DIR_ENV: root}):
                self.assertEqual(projectgen.project_dir_given(os.path.join("link", "game")), game)
                self.assertEqual(projectgen.project_dir_given(os.path.join("deeper", "down", "game")), game)


class GameLicenses(unittest.TestCase):
    def _notices(self, directory: str, files: dict[str, str]) -> str | None:
        project = os.path.join(directory, "testproject")
        _write(os.path.join(project, "project.xml"), _project_xml(_ANY_PACKAGES))
        for path, text in files.items():
            _write(os.path.join(project, *path.split("/")), text)
        return projectgen.plan(project, _engine(directory)).notices.own

    def test_a_project_without_license_files_has_no_notices(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            self.assertIsNone(self._notices(directory, {"content/a.png": "png", "Licenses.cs": "class Licenses {}", "content/credits.png": "png"}))

    def test_license_files_are_found_in_every_folder_the_game_can_ship_from(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            text = self._notices(directory, {
                "content/art/LICENSE.txt": "Art credits",
                "content/art/sprites/a.png": "png",
                "Ported/License.md": "Ported code license",
                "Ported/Game.cs": "class Game {}",
                "Fonts/OFL.txt": "Font license",
                "LICENSE": "The game's own license",
                "tests/Unit/LICENSE.txt": "test data's license",
                "bin/LICENSE.txt": "a build output",
                ".git/LICENSE": "elsewhere",
            })
            assert text is not None
            self.assertTrue(text.startswith("Test Game: notices\n"))
            for line in ["\ncontent/art: LICENSE.txt\n", "\nPorted: License.md\n", "\nFonts: OFL.txt\n", "\n(project folder): LICENSE\n"]:
                self.assertIn(line, text)
            for absent in ["test data's license", "a build output", "elsewhere"]:
                self.assertNotIn(absent, text)

    def test_the_project_folders_own_license_ships_without_content_or_code(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            self.assertIsNotNone(self._notices(directory, {"LICENSE": "The game's own license"}))

    def test_a_symlinked_content_folder_is_followed(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            _write(os.path.join(directory, "pack", "a.png"), "png")
            _write(os.path.join(directory, "pack", "LICENSE.txt"), "Pack credits")
            os.makedirs(os.path.join(directory, "testproject", "content"))
            _link_folder(os.path.join(directory, "pack"), os.path.join(directory, "testproject", "content", "pack"))
            text = self._notices(directory, {})
            assert text is not None
            self.assertIn("\ncontent/pack: LICENSE.txt\n", text)

    def test_a_content_license_file_crediting_nothing_is_refused(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            with self.assertRaisesRegex(projectgen.ProjectError, "content/gone/LICENSE.txt credits nothing"):
                self._notices(directory, {"content/a.png": "png", "content/gone/LICENSE.txt": "credits", "content/gone/sub/CREDITS.md": "more credits"})

    def test_a_file_named_almost_like_a_license_is_refused(self) -> None:
        for name in ["MyLicense.txt", "readme-license.txt", "LICENSE (copy).txt"]:
            with self.subTest(name=name), tempfile.TemporaryDirectory() as directory:
                with self.assertRaisesRegex(projectgen.ProjectError, "named like a license file but not quite"):
                    self._notices(directory, {"content/a.png": "png", f"content/{name}": "credits"})

    def _stating(self, directory: str, file: str, files: dict[str, str]) -> projectgen.Layout:
        """A project stating one NuGet package's license, with its text in `file`."""
        project = os.path.join(directory, "testproject")
        _write(os.path.join(project, "project.xml"), _project_xml(f"{_ANY_PACKAGES}<nugetLicenses><li><id>Some.Package</id><license>MIT</license><file>{file}</file></li></nugetLicenses>"))
        for path, text in files.items():
            _write(os.path.join(project, *path.split("/")), text)
        return projectgen.plan(project, _engine(directory))

    def test_a_stated_nuget_licenses_text_is_read_whatever_its_name(self) -> None:
        for name in ["Some.Package.txt", "Some-license.txt"]:
            with self.subTest(name=name), tempfile.TemporaryDirectory() as directory:
                layout = self._stating(directory, f"licenses/{name}", {f"licenses/{name}": "Copyright Some\n", "LICENSE": "The game's own license"})
                self.assertEqual(layout.notices.nuget, (notices.StatedLicense(entry=notices.NugetLicense(id="Some.Package", license="MIT", version=None, file=f"licenses/{name}"), text="Copyright Some"),))
                assert layout.notices.own is not None
                self.assertIn("The game's own license", layout.notices.own)
                self.assertNotIn("Copyright Some", layout.notices.own)

    def test_stating_a_license_never_drops_one_of_the_games_own(self) -> None:
        for file in ["content/pack/LICENSE.txt", "LICENSE"]:
            with self.subTest(file=file), tempfile.TemporaryDirectory() as directory:
                layout = self._stating(directory, file, {file: "Pack credits", "content/pack/a.png": "png"})
                self.assertEqual([stated.text for stated in layout.notices.nuget], ["Pack credits"])
                assert layout.notices.own is not None
                self.assertIn("Pack credits", layout.notices.own)

    def test_a_stated_nuget_licenses_bad_file_is_refused(self) -> None:
        for case, file, files, fragment in [("missing", "licenses/a.txt", {}, "doesn't exist"), ("empty", "a.txt", {"a.txt": " \n"}, "empty")]:
            with self.subTest(case=case), tempfile.TemporaryDirectory() as directory:
                with self.assertRaises(projectgen.ProjectError) as raised:
                    self._stating(directory, file, files)
                for part in [file, "Some.Package", fragment]:
                    self.assertIn(part, str(raised.exception))

    def test_a_license_file_that_isnt_text_is_refused(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            with self.assertRaisesRegex(projectgen.ProjectError, "LICENSE.txt is empty"):
                self._notices(directory, {"content/a.png": "png", "content/LICENSE.txt": ""})
