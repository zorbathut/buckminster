"""Unit tests for ffigen's tables and fences: invariants the tree's project files must agree with, and shapes no linked crate produces yet, which only a hand-built registry reaches."""

# pyright: reportPrivateUsage=false

import dataclasses
import glob
import os
import unittest
import xml.etree.ElementTree as ElementTree

from lib import ffigen
from lib import util


def _csproj_of(crate: str) -> str:
    # A crate's generated code lands under its assembly's project directory: src/<module>/cs/Ffi/Generated.
    project_dir = os.path.join(util.repo_root(), *ffigen._CRATES[crate].out_dir[:-2])
    found = glob.glob(os.path.join(project_dir, "*.csproj"))
    if len(found) != 1:
        raise AssertionError(f"{crate}: expected exactly one csproj in {project_dir}, found {found}")
    return found[0]


def _items(csproj: str, tag: str) -> set[str]:
    return {item.attrib["Include"] for item in ElementTree.parse(csproj).getroot().iter(tag)}


class AssemblyRefsMatchTheProjects(unittest.TestCase):
    def test_every_edge_has_its_project_reference_and_internals_visible_to(self) -> None:
        # Each _ASSEMBLY_REFS edge promises the referencing assembly sees the owner's internal generated types; a missing half fails the C# build only once generated code first crosses that edge.
        for crate, owners in ffigen._ASSEMBLY_REFS.items():
            csproj = _csproj_of(crate)
            assembly = os.path.splitext(os.path.basename(csproj))[0]
            references = {os.path.basename(include) for include in _items(csproj, "ProjectReference")}
            for owner in owners:
                owner_csproj = _csproj_of(owner)
                with self.subTest(edge=f"{crate} -> {owner}"):
                    self.assertIn(os.path.basename(owner_csproj), references, f"{csproj} lacks the ProjectReference")
                    self.assertIn(assembly, _items(owner_csproj, "InternalsVisibleTo"), f"{owner_csproj} lacks InternalsVisibleTo {assembly}")


def _bool_holder(crate: str) -> ffigen.Struct:
    return ffigen.Struct(name="Holder", crate=crate, docs=(), public=False, type_id=None, fields=(ffigen.Field(name="on", ty=ffigen.TypeRef(kind="scalar", scalar="bool"), docs=()),))


def _event_nesting(crate: str) -> ffigen.Struct:
    return ffigen.Struct(name="EventOuter", crate=crate, docs=(), public=False, type_id="0x1", fields=(ffigen.Field(name="holder", ty=ffigen.TypeRef(kind="mirror", mirror_name="Holder"), docs=()),))


class MirrorNesting(unittest.TestCase):
    def test_nesting_across_an_assembly_edge_validates_the_nested_bool(self) -> None:
        # windowing -> core is an _ASSEMBLY_REFS edge, so the internal backing byte is visible.
        outer = _event_nesting("buckminster-windowing")
        mirrors = ffigen._Mirrors(structs={"Holder": _bool_holder("buckminster-core"), "EventOuter": outer}, enums={})
        emitted = ffigen._emit_struct(outer, mirrors)
        self.assertIn("Holder.onRaw > 1", emitted)

    def test_nesting_without_an_assembly_edge_is_a_gen_error(self) -> None:
        # core references no other assembly.
        outer = _event_nesting("buckminster-core")
        mirrors = ffigen._Mirrors(structs={"Holder": _bool_holder("buckminster-windowing"), "EventOuter": outer}, enums={})
        with self.assertRaises(ffigen.GenError) as caught:
            ffigen._emit_struct(outer, mirrors)
        self.assertIn("EventOuter.holder", str(caught.exception))
        self.assertIn("_ASSEMBLY_REFS", str(caught.exception))


def _handle_holder(crate: str, handle_crate: str, public: bool) -> ffigen.Struct:
    window = ffigen.TypeRef(kind="rid", handle_crate=handle_crate, handle_name="Window")
    return ffigen.Struct(name="EventHolder", crate=crate, docs=(), public=public, type_id="0x1", fields=(ffigen.Field(name="window", ty=window, docs=()),))


class RidFields(unittest.TestCase):
    def test_a_rid_field_is_typed_and_its_handle_is_generated_in_the_marker_crate(self) -> None:
        # windowing -> input is an _ASSEMBLY_REFS edge, so the field may name input's handle.
        holder = _handle_holder("buckminster-windowing", "buckminster-input", public=False)
        handles = ffigen._collect_handles([], [holder])
        self.assertEqual([handle.handle_name for handle in handles["buckminster-input"]], ["Window"])
        emitted = ffigen._emit_struct(holder, ffigen._Mirrors(structs={"EventHolder": holder}, enums={}))
        self.assertIn("public RidWindow Window;", emitted)
        self.assertIn("using Buckminster.Input.Ffi;", emitted)

    def test_a_rid_field_without_an_assembly_edge_is_a_gen_error(self) -> None:
        # core references no other assembly.
        with self.assertRaises(ffigen.GenError) as caught:
            ffigen._collect_handles([], [_handle_holder("buckminster-core", "buckminster-windowing", public=False)])
        self.assertIn("EventHolder.window", str(caught.exception))
        self.assertIn("_ASSEMBLY_REFS", str(caught.exception))

    def test_a_rid_field_in_a_public_struct_is_a_gen_error(self) -> None:
        with self.assertRaises(ffigen.GenError) as caught:
            ffigen._collect_handles([], [_handle_holder("buckminster-windowing", "buckminster-windowing", public=True)])
        self.assertIn("EventHolder.window", str(caught.exception))
        self.assertIn("CS0052", str(caught.exception))


def _enum_returning(flags: bool) -> tuple[ffigen.Export, ffigen._Mirrors]:
    status = ffigen.Enum(name="Status", crate="buckminster-core", docs=(), public=False, repr_scalar="u32", flags=flags, variants=(ffigen.Variant(name="A", value=1, docs=()),))
    export = ffigen.Export(
        name="status_get",
        symbol="buckminster_status_get",
        crate="buckminster-core",
        docs=(),
        public=False,
        params=(),
        returns=(ffigen.Ret(name="status", ty=ffigen.TypeRef(kind="mirror", mirror_name="Status")),),
        raw_params=(ffigen.RawParam(name="out_status", kind="mut_ptr_mirror", mirror_name="Status"),),
    )
    return export, ffigen._Mirrors(structs={}, enums={"Status": status})


class EnumReturns(unittest.TestCase):
    def test_a_plain_enum_returns_by_value_through_its_out_param(self) -> None:
        export, mirrors = _enum_returning(flags=False)
        self.assertEqual(ffigen._import_params(export, mirrors), ["out Status status"])
        wrapper = "\n".join(ffigen._wrapper(export, mirrors))
        self.assertIn("internal static Status StatusGet()", wrapper)
        self.assertIn("NativeMethods.buckminster_status_get(out Status status)", wrapper)
        self.assertIn("return status;", wrapper)

    def test_an_enum_returns_inside_a_tuple(self) -> None:
        export, mirrors = _enum_returning(flags=False)
        count = ffigen.Ret(name="count", ty=ffigen.TypeRef(kind="scalar", scalar="u32"))
        export = dataclasses.replace(export, returns=export.returns + (count,), raw_params=export.raw_params + (ffigen.RawParam(name="out_count", kind="mut_ptr_scalar", scalar="u32"),))
        self.assertEqual(ffigen._import_params(export, mirrors), ["out Status status", "out uint count"])
        wrapper = "\n".join(ffigen._wrapper(export, mirrors))
        self.assertIn("internal static (Status Status, uint Count) StatusGet()", wrapper)
        self.assertIn("return (status, count);", wrapper)

    def test_a_flag_set_returns_like_a_plain_enum(self) -> None:
        export, mirrors = _enum_returning(flags=True)
        self.assertEqual(ffigen._import_params(export, mirrors), ["out Status status"])
        wrapper = "\n".join(ffigen._wrapper(export, mirrors))
        self.assertIn("internal static Status StatusGet()", wrapper)
        self.assertIn("return status;", wrapper)


if __name__ == "__main__":
    unittest.main()
