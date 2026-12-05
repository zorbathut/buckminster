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


class AudiencePages(unittest.TestCase):
    def test_an_audience_namespace_renders_on_its_audience_page_and_not_the_module_page(self) -> None:
        assembly = _assembly("Buckminster.Windowing", ("Buckminster", None), ("Buckminster.Host", "host"), ("Buckminster.Windowing.Ffi", "ffi"))
        module = "\n".join(apigen._render_cs_section(assembly, None))
        hosting = "\n".join(apigen._render_cs_section(assembly, "host"))
        ffi = "\n".join(apigen._render_cs_section(assembly, "ffi"))
        self.assertIn("InBuckminster\n", module)
        self.assertNotIn("InBuckminsterHost", module)
        self.assertNotIn("InBuckminsterWindowingFfi", module)
        self.assertIn("InBuckminsterHost", hosting)
        self.assertNotIn("InBuckminsterWindowingFfi", hosting)
        self.assertIn("InBuckminsterWindowingFfi", ffi)

    def test_an_assembly_with_nothing_for_an_audience_renders_no_section_there(self) -> None:
        self.assertEqual(apigen._render_cs_section(_assembly("Buckminster.General", ("Buckminster", None)), "ffi"), [])

    def test_an_audience_with_no_page_is_refused_at_parse(self) -> None:
        dump: dict[str, object] = {"assemblies": [{"assembly": "Buckminster.Core", "namespaces": [{"namespace": "Buckminster.Odd", "audience": "odd", "types": []}]}]}
        with tempfile.TemporaryDirectory() as directory:
            path = os.path.join(directory, "api-cs.json")
            with open(path, "w", encoding="utf-8") as handle:
                json.dump(dump, handle)
            with self.assertRaisesRegex(apigen.ApiError, "audience 'odd'"):
                apigen._parse_cs(path)

    def test_a_namespace_without_an_audience_is_refused_at_parse(self) -> None:
        dump: dict[str, object] = {"assemblies": [{"assembly": "Buckminster.Core", "namespaces": [{"namespace": "Buckminster.Ffi", "types": []}]}]}
        with tempfile.TemporaryDirectory() as directory:
            path = os.path.join(directory, "api-cs.json")
            with open(path, "w", encoding="utf-8") as handle:
                json.dump(dump, handle)
            with self.assertRaisesRegex(dumpjson.SchemaError, "no 'audience'"):
                apigen._parse_cs(path)
