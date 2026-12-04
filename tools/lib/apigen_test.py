"""Unit tests for apigen's text layout."""

# pyright: reportPrivateUsage=false

import unittest

from lib import apigen


class JoinMembers(unittest.TestCase):
    def test_a_documented_member_after_the_first_gets_a_blank_line_ahead(self) -> None:
        members = ["    /// First.\n    public int A { get; }", "    /// Second.\n    public int B { get; }"]
        self.assertEqual(apigen._join_members(members), "    /// First.\n    public int A { get; }\n\n    /// Second.\n    public int B { get; }")

    def test_undocumented_members_stay_adjacent(self) -> None:
        self.assertEqual(apigen._join_members(["    A = 0,", "    B = 1,"]), "    A = 0,\n    B = 1,")


def _assembly(name: str, *namespaces: str) -> apigen._CsAssembly:
    return apigen._CsAssembly(name=name, namespaces=tuple(apigen._CsNamespace(name=namespace, types=(apigen._CsType(declaration=f"public sealed class In{namespace.replace('.', '')}", members=()),)) for namespace in namespaces))


class AudiencePages(unittest.TestCase):
    def test_namespaces_map_to_their_audiences(self) -> None:
        self.assertEqual(apigen._audience_of("Buckminster.Ffi"), "ffi")
        self.assertEqual(apigen._audience_of("Buckminster.Rll.Ffi"), "ffi")
        self.assertEqual(apigen._audience_of("Buckminster.Hosting"), "hosting")
        self.assertIsNone(apigen._audience_of("Buckminster"))
        self.assertIsNone(apigen._audience_of("Buckminster.Render"))
        self.assertIsNone(apigen._audience_of("Buckminster.FfiLike"))

    def test_an_audience_namespace_renders_on_its_audience_page_and_not_the_module_page(self) -> None:
        assembly = _assembly("Buckminster.Windowing", "Buckminster", "Buckminster.Hosting", "Buckminster.Windowing.Ffi")
        module = "\n".join(apigen._render_cs_section(assembly, None))
        hosting = "\n".join(apigen._render_cs_section(assembly, "hosting"))
        ffi = "\n".join(apigen._render_cs_section(assembly, "ffi"))
        self.assertIn("InBuckminster\n", module)
        self.assertNotIn("InBuckminsterHosting", module)
        self.assertNotIn("InBuckminsterWindowingFfi", module)
        self.assertIn("InBuckminsterHosting", hosting)
        self.assertNotIn("InBuckminsterWindowingFfi", hosting)
        self.assertIn("InBuckminsterWindowingFfi", ffi)

    def test_an_assembly_with_nothing_for_an_audience_renders_no_section_there(self) -> None:
        self.assertEqual(apigen._render_cs_section(_assembly("Buckminster.General", "Buckminster"), "ffi"), [])
