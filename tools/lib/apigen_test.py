"""Unit tests for apigen's text layout."""

# pyright: reportPrivateUsage=false

import json
import os
import tempfile
import unittest

from lib import apigen
from lib import dumpjson


class JoinMembers(unittest.TestCase):
    def test_a_documented_member_after_the_first_gets_a_blank_line_ahead(self) -> None:
        members = ["    /// First.\n    public int A { get; }", "    /// Second.\n    public int B { get; }"]
        self.assertEqual(apigen._join_members(members), "    /// First.\n    public int A { get; }\n\n    /// Second.\n    public int B { get; }")

    def test_undocumented_members_stay_adjacent(self) -> None:
        self.assertEqual(apigen._join_members(["    A = 0,", "    B = 1,"]), "    A = 0,\n    B = 1,")


def _assembly(name: str, *namespaces: tuple[str, str | None]) -> apigen._CsAssembly:
    return apigen._CsAssembly(name=name, namespaces=tuple(apigen._CsNamespace(name=namespace, audience=audience, types=(apigen._CsType(declaration=f"public sealed class In{namespace.replace('.', '')}", members=()),)) for namespace, audience in namespaces))


class AudienceSections(unittest.TestCase):
    def test_a_modules_audiences_render_as_sections_after_its_game_facing_api(self) -> None:
        assembly = _assembly("Buckminster.Windowing", ("Buckminster", None), ("Buckminster.Host", "host"), ("Buckminster.Os.Ffi", "binding"))
        page = apigen._render_module("windowing", apigen._ModuleInfo(crate=None, assemblies=("Buckminster.Windowing",)), {}, {"Buckminster.Windowing": assembly})
        game = page.index("InBuckminster\n")
        binding = page.index("## Binding-facing API")
        hosting = page.index("## Host-facing API")
        self.assertLess(game, binding)
        self.assertLess(binding, page.index("InBuckminsterOsFfi"))
        self.assertLess(page.index("InBuckminsterOsFfi"), hosting)
        self.assertLess(hosting, page.index("InBuckminsterHost"))
        self.assertIn("### C# -- assembly `Buckminster.Windowing`", page[binding:])

    def test_a_module_with_nothing_for_an_audience_has_no_section_for_it(self) -> None:
        page = apigen._render_module("general", apigen._ModuleInfo(crate=None, assemblies=("Buckminster.General",)), {}, {"Buckminster.General": _assembly("Buckminster.General", ("Buckminster", None))})
        self.assertNotIn("facing API", page)

    def test_an_unknown_audience_is_refused_at_parse(self) -> None:
        dump: dict[str, object] = {"assemblies": [{"assembly": "Buckminster.Core", "namespaces": [{"namespace": "Buckminster.Odd", "audience": "odd", "types": []}]}]}
        with tempfile.TemporaryDirectory() as directory:
            path = os.path.join(directory, "api-cs.json")
            with open(path, "w", encoding="utf-8") as handle:
                json.dump(dump, handle)
            with self.assertRaisesRegex(apigen.ApiError, "audience 'odd'"):
                apigen._parse_cs(path)

    def test_skipped_namespaces_are_read_and_listed_in_coverage(self) -> None:
        dump: dict[str, object] = {"assemblies": [], "skippedNamespaces": [{"assembly": "Buckminster.Compat.Godot", "namespace": "Godot", "reason": "vendored"}]}
        with tempfile.TemporaryDirectory() as directory:
            path = os.path.join(directory, "api-cs.json")
            with open(path, "w", encoding="utf-8") as handle:
                json.dump(dump, handle)
            _, skipped = apigen._parse_cs(path)
        self.assertIn("- `Godot` in `Buckminster.Compat.Godot` -- vendored", apigen._render_coverage([], skipped, ["Buckminster.Tests.Core"]))

    def test_a_dump_without_skipped_namespaces_is_refused_at_parse(self) -> None:
        dump: dict[str, object] = {"assemblies": []}
        with tempfile.TemporaryDirectory() as directory:
            path = os.path.join(directory, "api-cs.json")
            with open(path, "w", encoding="utf-8") as handle:
                json.dump(dump, handle)
            with self.assertRaises(dumpjson.SchemaError):
                apigen._parse_cs(path)

    def test_a_namespace_without_an_audience_is_refused_at_parse(self) -> None:
        dump: dict[str, object] = {"assemblies": [{"assembly": "Buckminster.Core", "namespaces": [{"namespace": "Buckminster.Ffi", "types": []}]}]}
        with tempfile.TemporaryDirectory() as directory:
            path = os.path.join(directory, "api-cs.json")
            with open(path, "w", encoding="utf-8") as handle:
                json.dump(dump, handle)
            with self.assertRaisesRegex(dumpjson.SchemaError, "no 'audience'"):
                apigen._parse_cs(path)
