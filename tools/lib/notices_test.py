"""Unit tests for notices: license expressions, how a component's notice texts are found or refused, the cargo and NuGet listings it reads, and the rendered file."""

import contextlib
import io
import os
import tempfile
import unittest

from lib import notices
from lib import util


def _write(path: str, text: str) -> str:
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8", newline="") as handle:
        handle.write(text)
    return path


def _crate(directory: str, license: str | None, name: str = "testcrate", workspace: bool = False) -> notices.Crate:
    return notices.Crate(name=name, version="1.0.0", source_note="", license=license, license_file=None, directory=directory, workspace=workspace)


class Expressions(unittest.TestCase):
    def test_parse_reads_and_or_with_and_parentheses(self) -> None:
        expression = notices.parse_expression("(MIT OR Apache-2.0) AND Unicode-3.0 OR Apache-2.0 WITH LLVM-exception", "t")
        self.assertEqual(
            expression,
            notices.AnyOf(
                (
                    notices.AllOf((notices.AnyOf((notices.License("MIT"), notices.License("Apache-2.0"))), notices.License("Unicode-3.0"))),
                    notices.License("Apache-2.0 WITH LLVM-exception"),
                )
            ),
        )

    def test_slash_reads_as_or(self) -> None:
        self.assertEqual(notices.parse_expression("MIT/Apache-2.0", "t"), notices.AnyOf((notices.License("MIT"), notices.License("Apache-2.0"))))

    def test_malformed_expressions_are_refused_naming_the_owner(self) -> None:
        for text in ["MIT OR", "(MIT", "MIT)", "OR MIT", "MIT Apache-2.0", "MIT, Apache-2.0"]:
            with self.subTest(text=text):
                with self.assertRaises(notices.NoticesError) as raised:
                    notices.parse_expression(text, "crate t")
                self.assertIn("crate t", str(raised.exception))

    def test_an_id_off_the_allow_list_is_refused_even_as_an_alternative(self) -> None:
        with self.assertRaises(notices.NoticesError) as raised:
            notices.check_allowed(notices.parse_expression("MIT OR LGPL-2.1-or-later", "t"), "crate t")
        self.assertIn("LGPL-2.1-or-later", str(raised.exception))
        notices.check_allowed(notices.parse_expression("MIT OR Apache-2.0", "t"), "crate t")



class CrateTexts(unittest.TestCase):
    def test_every_license_like_file_is_carried(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            for name in ["LICENSE-MIT", "LICENSE-THIRD-PARTY", "COPYRIGHT", "UNLICENSE", "THIRD-PARTY-NOTICES.TXT", "README.md", "Cargo.toml"]:
                _write(os.path.join(directory, name), f"text of {name}\r\n")
            texts = notices.crate_texts(_crate(directory, "MIT OR Unlicense"), {}, set())
        self.assertEqual([text.name for text in texts], ["COPYRIGHT", "LICENSE-MIT", "LICENSE-THIRD-PARTY", "THIRD-PARTY-NOTICES.TXT", "UNLICENSE"])
        self.assertEqual(texts[0].body, "text of COPYRIGHT")

    def test_a_file_less_crate_is_refused_whatever_its_license(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            for license in ["MIT", "MIT OR Apache-2.0", "CC0-1.0"]:
                with self.subTest(license=license):
                    with self.assertRaises(notices.NoticesError) as raised:
                        notices.crate_texts(_crate(directory, license), {}, set())
                    self.assertIn("testcrate@1.0.0.txt", str(raised.exception))

    def test_an_override_for_a_crate_with_files_is_refused(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            _write(os.path.join(directory, "crate", "LICENSE"), "text")
            _write(os.path.join(directory, "overrides", "testcrate@1.0.0.txt"), "Source: https://example.invalid/LICENSE\n\ntext\n")
            with self.assertRaises(notices.NoticesError):
                notices.crate_texts(_crate(os.path.join(directory, "crate"), "MIT"), notices.load_overrides(os.path.join(directory, "overrides")), set())

    def test_an_override_supplies_a_missing_text_and_is_recorded_as_used(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            overrides_dir = os.path.join(directory, "overrides")
            _write(os.path.join(overrides_dir, "testcrate@1.0.0.txt"), "Source: https://example.invalid/LICENSE\n\nCopyright someone\n")
            overrides = notices.load_overrides(overrides_dir)
            used: set[tuple[str, str]] = set()
            crate_dir = os.path.join(directory, "crate")
            os.makedirs(crate_dir)
            texts = notices.crate_texts(_crate(crate_dir, "MIT"), overrides, used)
        self.assertEqual([text.body for text in texts], ["Copyright someone"])
        self.assertIn("https://example.invalid/LICENSE", texts[0].name)
        self.assertEqual(used, {("testcrate", "1.0.0")})
        self.assertEqual(notices.stale_overrides(overrides, used), [])

    def test_an_unused_override_is_stale(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            _write(os.path.join(directory, "gone@2.0.0.txt"), "Source: https://example.invalid/LICENSE\n\ntext\n")
            stale = notices.stale_overrides(notices.load_overrides(directory), set())
        self.assertEqual(len(stale), 1)
        self.assertIn("gone@2.0.0.txt", stale[0])

    def test_malformed_overrides_are_refused(self) -> None:
        for name, text in {"noversion.txt": "Source: x\n\ntext\n", "a@1.txt": "no source line\n\ntext\n", "b@1.txt": "Source: x\n\n", "c@1.md": "Source: x\n\ntext\n"}.items():
            with self.subTest(name=name):
                with tempfile.TemporaryDirectory() as directory:
                    _write(os.path.join(directory, name), text)
                    with self.assertRaises(notices.NoticesError):
                        notices.load_overrides(directory)

    def test_a_crate_declaring_only_a_license_file_is_refused(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            _write(os.path.join(directory, "LICENSE"), "text")
            with self.assertRaises(notices.NoticesError) as raised:
                notices.crate_texts(_crate(directory, None), {}, set())
        self.assertIn("can't be identified", str(raised.exception))

    def test_workspace_crates_are_left_to_the_buckminster_component_and_must_be_mit(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            self.assertEqual(notices.crate_components([_crate(directory, "MIT", workspace=True)], {}, set()), [])
            with self.assertRaises(notices.NoticesError):
                notices.crate_components([_crate(directory, None, workspace=True)], {}, set())
        component = notices.buckminster_component("1.2.3")
        self.assertEqual(component.texts[0].body, notices.read_text(os.path.join(util.repo_root(), "LICENSE")))


class CargoListings(unittest.TestCase):
    def test_parse_tree_reads_each_package_once(self) -> None:
        output = "\n".join(
            [
                "buckminster-core v0.0.0-dev (/somewhere/src/core)",
                "bitflags v2.13.1",
                "dpi v0.1.1 (https://github.com/rust-windowing/winit?rev=5a82#5a827619)",
                "bitflags v2.13.1 (*)",
                "",
            ]
        )
        self.assertEqual(notices.parse_tree(output), [("bitflags", "2.13.1"), ("buckminster-core", "0.0.0-dev"), ("dpi", "0.1.1")])
        with self.assertRaises(notices.NoticesError):
            notices.parse_tree("not a package line")

    def test_metadata_names_git_revs_marks_the_workspace_members_and_refuses_ambiguity(self) -> None:
        def package(name: str, source: str | None) -> dict[str, object]:
            return {"id": f"id-{name}", "name": name, "version": "1.0.0", "source": source, "license": "MIT", "license_file": None, "manifest_path": f"/x/{name}/Cargo.toml"}

        # d is a path package outside the workspace, as a [patch] to a local tree makes one: no source, yet not the engine's.
        metadata: dict[str, object] = {"packages": [package("a", "registry+https://github.com/rust-lang/crates.io-index"), package("b", "git+https://github.com/o/r?rev=abc#0123456789abcdef"), package("c", None), package("d", None)], "workspace_members": ["id-c"]}
        crates = notices.crates_from_metadata(metadata, [("a", "1.0.0"), ("b", "1.0.0"), ("c", "1.0.0"), ("d", "1.0.0")])
        self.assertEqual([crate.label() for crate in crates], ["a 1.0.0", "b 1.0.0 (git 0123456789ab)", "c 1.0.0", "d 1.0.0"])
        self.assertEqual([crate.workspace for crate in crates], [False, False, True, False])
        self.assertEqual(crates[0].directory, "/x/a")
        doubled: dict[str, object] = {"packages": [package("a", None), package("a", "registry+x")], "workspace_members": []}
        with self.assertRaises(notices.NoticesError):
            notices.crates_from_metadata(doubled, [("a", "1.0.0")])
        with self.assertRaises(notices.NoticesError):
            notices.crates_from_metadata(metadata, [("missing", "1.0.0")])


class Rendering(unittest.TestCase):
    def test_texts_are_printed_once_under_every_carrier_sorted(self) -> None:
        apache = "Apache text\n  line two"
        components = [
            notices.Component(name="zeta 1", texts=(notices.Text("LICENSE-APACHE", apache), notices.Text("LICENSE-MIT", "Copyright Zeta"))),
            notices.Component(name="alpha 1", texts=(notices.Text("LICENSE", "Apache text line two"),)),
            notices.Component(name="Beta 1", texts=(notices.Text("COPYING", "Copyright Beta"),)),
        ]
        rendered = notices.render("Title", components)
        self.assertEqual(rendered, notices.render("Title", list(reversed(components))))
        self.assertEqual(rendered.count("Apache text"), 1)
        self.assertIn("alpha 1: LICENSE\nzeta 1: LICENSE-APACHE\n", rendered)
        self.assertLess(rendered.index("alpha 1: LICENSE"), rendered.index("Beta 1: COPYING"))
        self.assertLess(rendered.index("Beta 1: COPYING"), rendered.index("zeta 1: LICENSE-MIT"))
        self.assertTrue(rendered.startswith("Title\n"))

    def test_a_component_without_texts_is_refused(self) -> None:
        with self.assertRaises(notices.NoticesError):
            notices.render("Title", [notices.Component(name="bare", texts=())])

    def test_html_text_keeps_the_text_and_drops_the_markup(self) -> None:
        self.assertEqual(notices.html_text("<html><body><h1>Title</h1>\n\n\n<p>One &amp; two</p></body></html>"), "Title\n\nOne & two")


class DeclaredFiles(unittest.TestCase):
    def test_a_missing_declared_file_is_refused(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            _write(os.path.join(directory, "LICENSE"), "text")
            self.assertEqual(notices.files_component("thing", directory, ["LICENSE"]).texts[0].body, "text")
            with self.assertRaises(notices.NoticesError):
                notices.files_component("thing", directory, ["LICENSE", "NOTICE"])

    def test_the_in_tree_components_find_their_files(self) -> None:
        self.assertTrue(notices.inter_component().texts)
        self.assertGreaterEqual(len(notices.webgpu_headers_component().texts), 2)
        self.assertIn("Godot Engine contributors", notices.godot_component().texts[0].body)

    def test_inter_ships_with_the_text_crate_alone(self) -> None:
        def crate(name: str) -> notices.Crate:
            return notices.Crate(name=name, version="0.0.0", source_note="", license="MIT", license_file=None, directory="", workspace=True)
        self.assertEqual([component.name for component in notices.font_components([crate("buckminster-core"), crate("buckminster-text")])], [notices.INTER])
        self.assertEqual(notices.font_components([crate("buckminster-core")]), [])

    def test_rust_std_carries_the_license_texts_its_in_tree_section_names(self) -> None:
        with tempfile.TemporaryDirectory() as sysroot:
            doc = os.path.join(sysroot, "share", "doc", "rust")
            # Shaped as the toolchain's: a table of contents naming both sections first.
            _write(os.path.join(doc, "COPYRIGHT-library.html"), "<ul><li>In-tree files</li>\n<li>Out-of-tree dependencies</li></ul>\n<h2>In-tree files</h2>\n<p>License: Apache-2.0 OR MIT</p>\n<p>License: Unicode-3.0</p>\n<h2>Out-of-tree dependencies</h2>\n<p>License: Zlib</p>")
            for license in ["Apache-2.0", "MIT", "Unicode-3.0"]:
                _write(os.path.join(doc, "licenses", f"{license}.txt"), f"{license} text")
            component = notices.rust_std_component(sysroot, "1.0.0")
            self.assertEqual([text.name for text in component.texts], ["COPYRIGHT-library", "Apache-2.0.txt", "MIT.txt", "Unicode-3.0.txt"])
            os.remove(os.path.join(doc, "licenses", "Unicode-3.0.txt"))
            with self.assertRaises(notices.NoticesError):
                notices.rust_std_component(sysroot, "1.0.0")
            _write(os.path.join(doc, "COPYRIGHT-library.html"), "<h2>In-tree files</h2>\n<p>no licenses</p>\n<h2>Out-of-tree dependencies</h2>")
            with self.assertRaises(notices.NoticesError):
                notices.rust_std_component(sysroot, "1.0.0")


class WgpuNative(unittest.TestCase):
    def test_the_committed_notices_match_only_their_tag(self) -> None:
        with open(notices.wgpu_native_notices_path(notices.WGPU_NATIVE_TRIPLES[0]), "r", encoding="utf-8") as handle:
            tag = handle.readline().split()[1].rstrip(":")
        self.assertIsNone(notices.wgpu_native_stamp_problem(tag))
        self.assertIsNotNone(notices.wgpu_native_stamp_problem(tag + "-other"))

    def test_the_overrides_the_committed_notices_used_are_read_back(self) -> None:
        rendered = notices.render("t", [notices.Component(name="spirv 1.0.0+sdk", texts=(notices.Text(f"{notices.OVERRIDE_TEXT_NAME}, from https://x", "text"),)), notices.Component(name="dpi 0.1.1 (git 5a8276193638)", texts=(notices.Text(f"{notices.OVERRIDE_TEXT_NAME}, from https://y", "other"),)), notices.Component(name="plain 1.0.0", texts=(notices.Text("LICENSE", "third"),))])
        self.assertEqual({(match.group("name"), match.group("version")) for match in notices._OVERRIDE_CARRIER.finditer(rendered)}, {("spirv", "1.0.0+sdk"), ("dpi", "0.1.1")})  # pyright: ignore[reportPrivateUsage]


class DotnetHalf(unittest.TestCase):
    def test_only_packages_with_shipping_assets_count_for_the_rid_target(self) -> None:
        assets: dict[str, object] = {
            "targets": {
                "net11.0": {"Runtime/1.0.0": {"type": "package"}},
                "net11.0/browser-wasm": {
                    "Analyzer/1.0.0": {"type": "package", "build": {"build/a.props": {}}},
                    "Placeholder/1.0.0": {"type": "package", "runtime": {"lib/net11.0/_._": {}}},
                    "Runtime/1.0.0": {"type": "package", "runtime": {"lib/net11.0/Runtime.dll": {}}},
                    "Native/2.0.0": {"type": "package", "runtimeTargets": {"runtimes/linux-x64/native/x.so": {}}},
                    "Engine/0.0.0": {"type": "project"},
                },
            }
        }
        self.assertEqual(notices.shipped_packages(assets), [("Native", "2.0.0"), ("Runtime", "1.0.0")])

    def test_a_package_is_identified_by_its_spdx_expression_and_must_carry_its_files(self) -> None:
        with tempfile.TemporaryDirectory() as root:
            first = os.path.join(root, "first")
            fallback = os.path.join(root, "fallback")
            directory = os.path.join(fallback, "some.package", "1.0.0")

            def nuspec(license: str) -> None:
                _write(os.path.join(directory, "some.package.nuspec"), f'<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"><metadata><id>Some.Package</id>{license}</metadata></package>')

            nuspec('<license type="expression">MIT OR Apache-2.0</license>')
            with self.assertRaises(notices.NoticesError):
                notices.package_component([first, fallback], "Some.Package", "1.0.0", None)
            _write(os.path.join(directory, "LICENSE.txt"), "Copyright Some")
            self.assertEqual([text.body for text in notices.package_component([first, fallback], "Some.Package", "1.0.0", None)[0].texts], ["Copyright Some"])
            with self.assertRaises(notices.NoticesError):
                notices.package_component([first], "Some.Package", "1.0.0", None)
            for refused in ['<license type="file">LICENSE.txt</license>', "<licenseUrl>https://example.invalid</licenseUrl>", '<license type="expression">GPL-3.0-only</license>']:
                with self.subTest(refused=refused):
                    nuspec(refused)
                    with self.assertRaises(notices.NoticesError):
                        notices.package_component([first, fallback], "Some.Package", "1.0.0", None)

    def test_packs_take_their_own_notices_or_the_installs(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            dotnet = os.path.join(directory, "dotnet")
            _write(os.path.join(dotnet, "LICENSE.txt"), ".NET license")
            _write(os.path.join(dotnet, "ThirdPartyNotices.txt"), ".NET notices")
            bundled = os.path.join(dotnet, "packs", "Some.Host", "1.0.0")
            os.makedirs(bundled)
            downloaded = os.path.join(directory, "cache", "some.runtime", "1.0.0")
            _write(os.path.join(downloaded, "LICENSE.TXT"), "runtime license")
            _write(os.path.join(downloaded, "some.runtime.nuspec"), '<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"><metadata><id>Some.Runtime</id></metadata></package>')
            record = _write(os.path.join(directory, notices.RESOLVED_PACKS_FILE), f"root|{dotnet}/\npack|{bundled}\npack|{downloaded}\n")
            components = notices.pack_components(notices.read_resolved_packs(record))
            self.assertEqual([component.name for component in components], ["Some.Host 1.0.0 (part of .NET)", "Some.Runtime 1.0.0"])
            self.assertEqual([text.body for text in components[0].texts], [".NET license", ".NET notices"])
            stray = os.path.join(directory, "elsewhere", "Stray", "1.0.0")
            os.makedirs(stray)
            for pack in [stray, os.path.join(dotnet, "packs", "Gone", "1.0.0")]:
                with self.subTest(pack=pack):
                    _write(record, f"root|{dotnet}/\npack|{pack}\n")
                    with self.assertRaises(notices.NoticesError):
                        notices.pack_components(notices.read_resolved_packs(record))
            _write(record, "root|x\npack|a|b|c\n")
            with self.assertRaises(notices.NoticesError):
                notices.read_resolved_packs(record)


_MIT = "Permission is hereby granted, free of charge,\nto any person."


class StatedLicenses(unittest.TestCase):
    """A project's statement of a NuGet package's license, against what the package says of itself."""

    def _package(self, root: str, version: str, declared: str, files: dict[str, str], name: str = "Some.Package") -> None:
        directory = os.path.join(root, name.lower(), version)
        _write(os.path.join(directory, f"{name.lower()}.nuspec"), f'<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"><metadata><id>{name}</id>{declared}</metadata></package>')
        for path, text in files.items():
            _write(os.path.join(directory, *path.split("/")), text)

    def _stated(self, text: str = f"Copyright (c) 2019 Some One\n{_MIT}", license: str = "MIT", version: str | None = None, id: str = "Some.Package") -> notices.StatedLicense:
        return notices.StatedLicense(entry=notices.NugetLicense(id=id, license=license, version=version, file="licenses/some.txt"), text=text)

    def _component(self, declared: str, files: dict[str, str], stated: notices.StatedLicense, version: str = "1.0.0") -> tuple[notices.Component, list[str]]:
        with tempfile.TemporaryDirectory() as root:
            self._package(root, version, declared, files)
            return notices.package_component([root], "Some.Package", version, stated)

    def _refusal(self, declared: str, files: dict[str, str], stated: notices.StatedLicense, version: str = "1.0.0") -> str:
        with self.assertRaises(notices.NoticesError) as raised:
            self._component(declared, files, stated, version)
        self.assertIn("Some.Package", str(raised.exception))
        return str(raised.exception)

    _NAMED = '<license type="expression">MIT</license>'
    _FILE = '<license type="file">LICENSE.txt</license><licenseUrl>https://aka.ms/deprecateLicenseUrl</licenseUrl>'
    _LINK = "<licenseUrl>https://example.invalid/license</licenseUrl>"

    def test_a_package_that_only_names_its_license_must_name_the_stated_one(self) -> None:
        for version in ["1.0.0", "2.0.0"]:
            component, warnings = self._component(self._NAMED, {}, self._stated(license="mit"), version)
            self.assertEqual([text.body for text in component.texts], [self._stated().text])
            self.assertEqual(warnings, [])
        message = self._refusal('<license type="expression">Apache-2.0</license>', {}, self._stated())
        self.assertIn("Apache-2.0", message)
        self.assertIn("MIT", message)

    def test_a_package_that_includes_its_text_must_match_the_projects(self) -> None:
        theirs = f"Copyright (c) 2023 Some One\r\n\r\n{_MIT}\n"
        for declared in [self._FILE, self._LINK, ""]:
            with self.subTest(declared=declared):
                component, warnings = self._component(declared, {"LICENSE.txt": theirs}, self._stated(), "2.0.0")
                self.assertEqual([(text.name, text.body) for text in component.texts], [("LICENSE.txt", notices.normalise(theirs))])
                self.assertEqual(warnings, [])
                self.assertIn("LICENSE.txt", self._refusal(declared, {"LICENSE.txt": theirs.replace("Some One", "Another")}, self._stated()))
                self.assertIn("LICENSE.txt", self._refusal(declared, {"LICENSE.txt": theirs + "You must send us a postcard."}, self._stated()))

    def test_only_a_copyright_statements_years_may_differ(self) -> None:
        for theirs in ["Copyright 2019-2024 Some", "Copyright 2019-24 Some", "Copyright 2019+ Some", "Copyright 2019 to 2023 Some", "Copyright 2019, 2021 Some", "Copyright 2024 Some", "Copyright 2019 - present Some"]:
            with self.subTest(theirs=theirs):
                self._component(self._FILE, {"LICENSE.txt": f"{theirs}\n{_MIT}"}, self._stated(f"Copyright 2019 Some\n{_MIT}"))
        for term in ["Copyright Some\nFree until {}.", "Copyright 2020 Some. Free until {}.", "(c) You may use this until {}.", "Our copyright license lasts until {}."]:
            with self.subTest(term=term):
                self._refusal(self._FILE, {"LICENSE.txt": term.format(2024)}, self._stated(term.format(2030)))

    def test_a_named_license_the_engine_doesnt_take_must_match_in_name_and_text(self) -> None:
        declared = '<license type="expression">MS-RL</license>'
        component, warnings = self._component(declared, {"LICENSE": "Reciprocal"}, self._stated("Reciprocal", "MS-RL"))
        self.assertEqual([text.body for text in component.texts], ["Reciprocal"])
        self.assertEqual(warnings, [])
        self._refusal(declared, {"LICENSE": "Reciprocal"}, self._stated("Reciprocal", "MIT"))
        self._refusal(declared, {"LICENSE": "Reciprocal"}, self._stated("Something else", "MS-RL"))
        self.assertEqual([text.body for text in self._component(declared, {}, self._stated("Reciprocal", "MS-RL"))[0].texts], ["Reciprocal"])

    def test_a_package_that_says_nothing_needs_its_version_stated(self) -> None:
        for declared in [self._LINK, ""]:
            with self.subTest(declared=declared):
                self.assertIn("<version>1.0.0</version>", self._refusal(declared, {}, self._stated()))
                component, warnings = self._component(declared, {}, self._stated(version="1.0.0"))
                self.assertEqual([text.body for text in component.texts], [self._stated().text])
                self.assertEqual(warnings, [])
                self.assertIn("2.0.0", self._refusal(declared, {}, self._stated(version="1.0.0"), "2.0.0"))

    def test_a_version_left_from_when_the_package_said_nothing_only_warns(self) -> None:
        _, warnings = self._component(self._NAMED, {}, self._stated(version="1.0.0"), "2.0.0")
        self.assertEqual(len(warnings), 1)
        self.assertIn("<version>", warnings[0])

    def test_third_party_notices_are_never_the_license_but_still_ship(self) -> None:
        files = {"THIRD-PARTY-NOTICES.TXT": "Others' work", "NOTICE.txt": "A notice"}
        self._refusal(self._LINK, files, self._stated())
        for declared, stated in [(self._LINK, self._stated(version="1.0.0")), (self._NAMED, self._stated())]:
            with self.subTest(declared=declared):
                component, warnings = self._component(declared, files, stated)
                self.assertEqual(sorted(text.body for text in component.texts), sorted([*files.values(), stated.text]))
                self.assertEqual(warnings, [])

    def test_a_declared_file_is_the_license_wherever_it_is(self) -> None:
        declared = '<license type="file">docs\\Terms.txt</license>'
        component, _ = self._component(declared, {"docs/Terms.txt": "Terms", "NOTICE.txt": "A notice"}, self._stated("Terms"))
        self.assertEqual([(text.name, text.body) for text in component.texts], [("NOTICE.txt", "A notice"), ("docs/Terms.txt", "Terms")])

    def test_a_declared_file_is_found_however_its_name_is_written_and_ships_once(self) -> None:
        for declared in ["license.txt", "\\LICENSE.txt", "./LICENSE.txt", "/LICENSE.TXT"]:
            with self.subTest(declared=declared):
                component, _ = self._component(f'<license type="file">{declared}</license>', {"LICENSE.txt": "Terms"}, self._stated("Terms"))
                self.assertEqual([text.name for text in component.texts], ["LICENSE.txt"])

    def test_a_declared_file_that_isnt_there_can_still_be_stated(self) -> None:
        declared = '<license type="file">../Terms.txt</license>'
        self.assertIn("<version>1.0.0</version>", self._refusal(declared, {}, self._stated()))
        self.assertEqual([text.body for text in self._component(declared, {}, self._stated(version="1.0.0"))[0].texts], [self._stated().text])

    def test_a_license_is_found_by_the_names_packages_give_it(self) -> None:
        for file in ["dotnet_library_license.txt", "LICENSE/LICENSE", "LICENSE.txt/LICENSE", "Licence.rtf"]:
            with self.subTest(file=file):
                component, _ = self._component(self._LINK, {file: "Terms", "ThirdPartyLicense.txt": "Others' terms"}, self._stated("Terms"))
                self.assertEqual(sorted(text.name for text in component.texts), sorted([file, "ThirdPartyLicense.txt"]))
                self._refusal(self._LINK, {file: "Other terms"}, self._stated("Terms", version="1.0.0"))

    def test_every_license_a_package_includes_must_be_in_the_projects_file(self) -> None:
        files = {"LICENSE-APACHE": "Apache terms", "LICENSE-MIT": "MIT terms"}
        self._component(self._LINK, files, self._stated("Apache terms\n\nMIT terms"))
        message = self._refusal(self._LINK, files, self._stated("MIT terms"))
        for name in files:
            self.assertIn(name, message)

    def test_an_entry_the_package_doesnt_need_warns_and_changes_nothing(self) -> None:
        component, warnings = self._component(self._NAMED, {"LICENSE": "Their text"}, self._stated())
        self.assertEqual([text.body for text in component.texts], ["Their text"])
        self.assertEqual(len(warnings), 1)
        self.assertIn("Some.Package", warnings[0])

    def test_the_notices_name_the_stated_license(self) -> None:
        for declared, files in [(self._LINK, {}), (self._FILE, {"LICENSE.txt": self._stated().text})]:
            with self.subTest(declared=declared):
                component, _ = self._component(declared, files, self._stated(license="Some Commercial License", version="1.0.0"))
                self.assertIn("Some Commercial License", component.name)
                self.assertTrue(component.name.startswith("Some.Package 1.0.0"))

    def _extensions(self, directory: str, packages: list[str]) -> str:
        extensions = os.path.join(directory, "obj")
        shipped = ", ".join(f'"{package}/1.0.0": {{"type": "package", "runtime": {{"lib/a.dll": {{}}}}}}' for package in packages)
        _write(os.path.join(extensions, "project.assets.json"), f'{{"packageFolders": {{"{directory.replace(os.sep, "/")}/cache": {{}}}}, "targets": {{"net11.0": {{{shipped}}}}}}}')
        _write(os.path.join(extensions, notices.RESOLVED_PACKS_FILE), f"root|{directory}/\n")
        return extensions

    def test_every_refused_package_is_reported_with_the_entries_that_matched_nothing(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            for name in ["Some.Package", "Other.Package"]:
                self._package(os.path.join(directory, "cache"), "1.0.0", self._NAMED, {}, name)
            with self.assertRaises(notices.NoticesError) as raised:
                notices.dotnet_notices(self._extensions(directory, ["Some.Package", "Other.Package"]), "Title", (self._stated(id="Some.Pakcage"),))
            for part in ["Some.Package 1.0.0", "Other.Package 1.0.0", "Some.Pakcage", "<nugetLicenses>"]:
                self.assertIn(part, str(raised.exception))

    def test_a_refusal_suggests_an_entry_with_a_version_only_where_it_needs_one(self) -> None:
        for declared, files, pinned in [(self._LINK, {}, True), (self._LINK, {"LICENSE": "Terms"}, False), (self._NAMED, {}, False)]:
            with self.subTest(declared=declared, files=files), tempfile.TemporaryDirectory() as root:
                self._package(root, "1.0.0", declared, files)
                with self.assertRaises(notices.NoticesError) as raised:
                    notices.package_component([root], "Some.Package", "1.0.0", None)
                self.assertIn("<id>Some.Package</id>", str(raised.exception))
                self.assertEqual("<version>1.0.0</version>" in str(raised.exception), pinned)

    def test_an_entry_finds_its_package_in_any_case_and_one_for_another_build_is_ignored(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            self._package(os.path.join(directory, "cache"), "1.0.0", self._NAMED, {})
            text, warnings = notices.dotnet_notices(self._extensions(directory, ["Some.Package"]), "Title", (self._stated(id="some.package"), self._stated(id="Elsewhere")))
            self.assertIn("Copyright (c) 2019 Some One", text)
            self.assertNotIn("Elsewhere", text)
            self.assertEqual(warnings, [])

    def test_the_writer_prints_the_warnings(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            self._package(os.path.join(directory, "cache"), "1.0.0", self._NAMED, {"LICENSE": "Their text"})
            with contextlib.redirect_stdout(io.StringIO()) as printed:
                notices.write_output(os.path.join(directory, "out"), self._extensions(directory, ["Some.Package"]), "Title", None, notices.GameNotices(own=None, nuget=(self._stated(),)))
            self.assertIn("Some.Package", printed.getvalue())


class Texts(unittest.TestCase):
    def test_a_utf16_text_is_read(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            path = os.path.join(directory, "LICENSE.txt")
            with open(path, "wb") as handle:
                handle.write("Copyright \u00a9 Some\r\n".encode("utf-16"))
            self.assertEqual(notices.read_text(path), "Copyright \u00a9 Some")
            with open(path, "wb") as handle:
                handle.write(b"\xff\xfeC")
            with self.assertRaisesRegex(notices.NoticesError, "LICENSE.txt"):
                notices.read_text(path)


class Outputs(unittest.TestCase):
    def test_output_problems_name_missing_files_and_parts(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            _write(os.path.join(directory, notices.NOTICES_DIR, notices.ENGINE_NOTICES), "Title\n\n====\nwinit 1: LICENSE\n")
            problems = notices.output_problems(directory, {notices.ENGINE_NOTICES: ["winit ", "Inter "], notices.DOTNET_NOTICES: []}, notices.NO_GAME)
            self.assertEqual(len(problems), 3)
            self.assertIn("'Inter '", problems[0])
            self.assertIn("Rust standard library", problems[1])
            self.assertIn(notices.DOTNET_NOTICES, problems[2])
            _write(os.path.join(directory, notices.NOTICES_DIR, notices.ENGINE_NOTICES), f"Title\n\n====\nwinit 1: LICENSE\n{notices.RUST_STD} 1.0: Apache-2.0.txt\n")
            _write(os.path.join(directory, notices.NOTICES_DIR, notices.DOTNET_NOTICES), "Title\n\n====\nMicrosoft.NETCore.App.Runtime.Mono.browser-wasm 11.0.0: LICENSE.TXT\n")
            problems = notices.output_problems(directory, notices.WEB_EXPECTED, notices.NO_GAME)
            self.assertIn(".NET runtime pack's third-party notices", "\n".join(problems))

    def test_a_desktop_export_needs_the_runtime_packs_third_party_notices(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            pack_lines = "Microsoft.NETCore.App.Host.linux-x64 11.0.0 (part of .NET): LICENSE.txt\nMicrosoft.NETCore.App.Runtime.linux-x64 11.0.0: LICENSE.TXT\n"
            _write(os.path.join(directory, notices.NOTICES_DIR, notices.DOTNET_NOTICES), "Title\n\n====\n" + pack_lines)
            problems = notices.output_problems(directory, {notices.DOTNET_NOTICES: notices.DESKTOP_EXPORT_EXPECTED[notices.DOTNET_NOTICES]}, notices.NO_GAME)
            self.assertEqual(len(problems), 1)
            self.assertIn(".NET runtime pack's third-party notices", problems[0])
            _write(os.path.join(directory, notices.NOTICES_DIR, notices.DOTNET_NOTICES), "Title\n\n====\n" + pack_lines + "Microsoft.NETCore.App.Runtime.linux-x64 11.0.0: THIRD-PARTY-NOTICES.TXT\n")
            self.assertEqual(notices.output_problems(directory, {notices.DOTNET_NOTICES: notices.DESKTOP_EXPORT_EXPECTED[notices.DOTNET_NOTICES]}, notices.NO_GAME), [])


class GameNotices(unittest.TestCase):
    def test_license_files_are_known_by_their_whole_stem(self) -> None:
        for name in ["LICENSE", "License.txt", "LICENSE.Betsy.md", "LICENSE-MIT", "licence.md", "COPYING", "COPYING.LESSER", "NOTICES.txt", "THIRD-PARTY-NOTICES.TXT", "THIRD_PARTY_NOTICES.txt", "ThirdPartyNotices.txt", "CREDITS.md", "Attribution.txt", "UNLICENSE", "LICENSE_apache.txt", "LICENSE-CC-BY-4.0.txt", "OFL.txt", "AUTHORS", "license.html"]:
            with self.subTest(name=name):
                self.assertTrue(notices.is_game_license_file(name))
        for name in ["notice_board.png", "credits.png", "Licenses.cs", "LICENSE.txt.bak", "LICENSE (copy).txt", "license.png", "README.md", "MyLicense.txt"]:
            with self.subTest(name=name):
                self.assertFalse(notices.is_game_license_file(name))

    def test_text_files_named_almost_like_licenses_are_caught(self) -> None:
        for name in ["MyLicense.txt", "readme-license.txt", "LICENSE (copy).txt", "Copyright2024.txt"]:
            with self.subTest(name=name):
                self.assertTrue(notices.is_near_game_license_file(name))
        for name in ["LICENSE.txt", "Licenses.cs", "notice_board.txt", "credits.json", "license.png"]:
            with self.subTest(name=name):
                self.assertFalse(notices.is_near_game_license_file(name))

    def test_a_license_file_must_be_text(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            path = os.path.join(directory, "LICENSE.txt")
            for data, accepted in [("\ttabbed credits\r\n".encode("utf-8"), True), ("\ufeffcredits".encode("utf-8"), True), ("credits \u00e9".encode("utf-16"), True), (b"caf\xe9 credits", True), (b"\x89PNG\r\n\x1a\n\x00\x00", False), (b"credits\x00", False), (b"   \n", False)]:
                with self.subTest(data=data):
                    with open(path, "wb") as handle:
                        handle.write(data)
                    if accepted:
                        self.assertTrue(notices.read_game_license(path, "LICENSE.txt"))
                    else:
                        with self.assertRaises(notices.NoticesError):
                            notices.read_game_license(path, "LICENSE.txt")
            with open(path, "wb") as handle:
                handle.write("\tParticle Pack\r\n".encode("utf-8"))
            self.assertEqual(notices.read_game_license(path, "LICENSE.txt"), "\tParticle Pack")

    def test_the_game_notices_list_each_folders_files_once_per_text(self) -> None:
        self.assertIsNone(notices.game_notices("Game: notices", {}))
        text = notices.game_notices("Game: notices", {"content/art": {"LICENSE.txt": "Art by Someone, CC BY 4.0"}, "Fonts": {"OFL.txt": "Font license"}, "content/icons": {"License.txt": "Art by Someone, CC BY 4.0"}})
        assert text is not None
        self.assertTrue(text.startswith("Game: notices\n"))
        self.assertIn("\ncontent/art: LICENSE.txt\ncontent/icons: License.txt\n", text)
        self.assertEqual(text.count("Art by Someone, CC BY 4.0"), 1)
        self.assertIn("\nFonts: OFL.txt\n", text)

    def _extensions(self, directory: str) -> str:
        extensions = os.path.join(directory, "obj")
        _write(os.path.join(extensions, "project.assets.json"), '{"packageFolders": {"/nowhere/": {}}, "targets": {"net11.0": {}}}')
        _write(os.path.join(extensions, notices.RESOLVED_PACKS_FILE), f"root|{directory}/\n")
        return extensions

    def test_the_writer_keeps_the_game_notices_exactly_while_there_are_any(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            output = os.path.join(directory, "out")
            game = os.path.join(output, notices.NOTICES_DIR, notices.GAME_NOTICES)
            notices.write_output(output, self._extensions(directory), "Game (desktop build)", None, notices.GameNotices(own="Game: notices\n", nuget=()))
            with open(game, encoding="utf-8") as handle:
                self.assertEqual(handle.read(), "Game: notices\n")
            self.assertEqual(notices.output_problems(output, {}, notices.GameNotices(own="Game: notices\n", nuget=())), [])
            self.assertEqual(len(notices.output_problems(output, {}, notices.GameNotices(own="Game: other notices\n", nuget=()))), 1)
            self.assertEqual(len(notices.output_problems(output, {}, notices.NO_GAME)), 1)
            notices.write_output(output, self._extensions(directory), "Game (desktop build)", None, notices.NO_GAME)
            self.assertFalse(os.path.exists(game))
            self.assertEqual(notices.output_problems(output, {}, notices.NO_GAME), [])
            self.assertEqual(len(notices.output_problems(output, {}, notices.GameNotices(own="Game: notices\n", nuget=()))), 1)

if __name__ == "__main__":
    unittest.main()

