"""Unit tests for ffigen's tables and fences: invariants the tree's project files must agree with, and shapes no linked crate produces yet, which only a hand-built registry reaches."""

# pyright: reportPrivateUsage=false

import dataclasses
import glob
import json
import os
import re
import tempfile
import unittest
import xml.etree.ElementTree as ElementTree

from lib import features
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
    def test_every_edge_has_its_project_reference(self) -> None:
        # Each _ASSEMBLY_REFS edge promises the referencing assembly sees the owner's binding-facing types; a missing reference fails the C# build only once generated code first crosses that edge.
        for crate, owners in ffigen._ASSEMBLY_REFS.items():
            csproj = _csproj_of(crate)
            references = {os.path.basename(include) for include in _items(csproj, "ProjectReference")}
            for owner in owners:
                with self.subTest(edge=f"{crate} -> {owner}"):
                    self.assertIn(os.path.basename(_csproj_of(owner)), references, f"{csproj} lacks the ProjectReference")


def _bool_holder(crate: str) -> ffigen.Struct:
    return ffigen.Struct(name="Holder", crate=crate, docs=(), audience="binding", type_id=None, fields=(ffigen.Field(name="on", ty=ffigen.TypeRef(kind="scalar", scalar="bool"), docs=()),), extended=False, closed=False, tail=False)


def _event_nesting(crate: str) -> ffigen.Struct:
    return ffigen.Struct(name="EventOuter", crate=crate, docs=(), audience="binding", type_id="0x1", fields=(ffigen.Field(name="holder", ty=ffigen.TypeRef(kind="mirror", mirror_name="Holder"), docs=()),), extended=False, closed=False, tail=False)


class MirrorNesting(unittest.TestCase):
    def test_nesting_in_the_same_crate_validates_the_nested_bool(self) -> None:
        outer = _event_nesting("buckminster-windowing")
        mirrors = ffigen._Mirrors(structs={"Holder": _bool_holder("buckminster-windowing"), "EventOuter": outer}, enums={}, descriptors={})
        emitted = ffigen._emit_struct(outer, mirrors)
        self.assertIn("Holder.onRaw > 1", emitted)

    def test_nesting_another_assemblys_bool_is_a_gen_error(self) -> None:
        # windowing -> core is an _ASSEMBLY_REFS edge, but the backing byte is internal to core's assembly, so the validator couldn't read it.
        outer = _event_nesting("buckminster-windowing")
        mirrors = ffigen._Mirrors(structs={"Holder": _bool_holder("buckminster-core"), "EventOuter": outer}, enums={}, descriptors={})
        with self.assertRaises(ffigen.GenError) as caught:
            ffigen._emit_struct(outer, mirrors)
        self.assertIn("Holder.on", str(caught.exception))

    def test_a_non_public_mirror_is_public_in_its_ffi_namespace(self) -> None:
        holder = _bool_holder("buckminster-windowing")
        emitted = ffigen._emit_struct(holder, ffigen._Mirrors(structs={"Holder": holder}, enums={}, descriptors={}))
        self.assertIn("namespace Buckminster.Os.Ffi;", emitted)
        self.assertIn("public struct Holder", emitted)
        self.assertIn("internal byte onRaw;", emitted)

    def test_nesting_without_an_assembly_edge_is_a_gen_error(self) -> None:
        # core references no other assembly. The holder carries no bool, which would be refused first.
        outer = _event_nesting("buckminster-core")
        holder = ffigen.Struct(name="Holder", crate="buckminster-windowing", docs=(), audience="binding", type_id=None, fields=(ffigen.Field(name="count", ty=ffigen.TypeRef(kind="scalar", scalar="u32"), docs=()),), extended=False, closed=False, tail=False)
        mirrors = ffigen._Mirrors(structs={"Holder": holder, "EventOuter": outer}, enums={}, descriptors={})
        with self.assertRaises(ffigen.GenError) as caught:
            ffigen._emit_struct(outer, mirrors)
        self.assertIn("EventOuter.holder", str(caught.exception))
        self.assertIn("_ASSEMBLY_REFS", str(caught.exception))


def _enum_in(crate: str, name: str) -> ffigen.Enum:
    return ffigen.Enum(name=name, crate=crate, docs=(), audience="game", repr_scalar="u32", flags=False, variants=(ffigen.Variant(name="A", value=0, docs=()),))


def _struct_naming(crate: str, public: bool, enum_name: str) -> ffigen.Struct:
    return ffigen.Struct(name="Holder", crate=crate, docs=(), audience="game" if public else "binding", type_id=None, fields=(ffigen.Field(name="kind", ty=ffigen.TypeRef(kind="mirror", mirror_name=enum_name), docs=()),), extended=False, closed=False, tail=False)


def _usings_of(emitted: str) -> list[str]:
    return re.findall(r"^using ([\w.]+);$", emitted, re.M)


class CrateNamespaces(unittest.TestCase):
    def test_a_public_mirror_lands_in_its_crates_namespace_and_a_non_public_one_in_its_ffi_namespace(self) -> None:
        enum = _enum_in("buckminster-windowing", "Kind")
        self.assertIn("namespace Buckminster.Os;", ffigen._emit_enum(enum))
        self.assertIn("namespace Buckminster.Os.Ffi;", ffigen._emit_enum(dataclasses.replace(enum, audience="binding")))

    # The tag is what the reference filter hides by (ARCHITECTURE.md "API audiences").
    def test_a_binding_facing_mirror_carries_its_audience_tag_and_a_game_facing_one_none(self) -> None:
        enum = _enum_in("buckminster-windowing", "Kind")
        self.assertNotIn("ApiAudience", ffigen._emit_enum(enum))
        self.assertIn("[global::Buckminster.Ffi.ApiAudience(global::Buckminster.Ffi.ApiAudiences.Binding)]", ffigen._emit_enum(dataclasses.replace(enum, audience="binding")))

    def test_naming_another_crates_public_mirror_imports_its_namespace(self) -> None:
        holder = _struct_naming("buckminster-windowing", False, "Kind")
        emitted = ffigen._emit_struct(holder, ffigen._Mirrors(structs={"Holder": holder}, enums={"Kind": _enum_in("buckminster-input", "Kind")}, descriptors={}))
        self.assertEqual(_usings_of(emitted), ["System.Runtime.InteropServices", "Buckminster.Input"])

    def test_naming_a_namespace_seen_by_nesting_imports_nothing(self) -> None:
        # The crate's own public namespace encloses its ffi namespace, and core's root namespace encloses every crate's.
        for owner in ("buckminster-windowing", "buckminster-core"):
            with self.subTest(owner=owner):
                holder = _struct_naming("buckminster-windowing", False, "Kind")
                emitted = ffigen._emit_struct(holder, ffigen._Mirrors(structs={"Holder": holder}, enums={"Kind": _enum_in(owner, "Kind")}, descriptors={}))
                self.assertEqual(_usings_of(emitted), ["System.Runtime.InteropServices"])


class TraitPlacement(unittest.TestCase):
    def _trait(self, crate: str, public: bool) -> ffigen.Trait:
        method = ffigen.Method(name="invoke", docs=(), params=(), returns=(ffigen.Ret(name="value", ty=_i32()),), raw_params=(ffigen.RawParam(name="out_value", kind="mut_ptr_scalar", scalar="i32"),))
        return ffigen.Trait(name="Probe", crate=crate, docs=(), audience="game" if public else None, vtable="ProbeVtable", methods=(method,))

    def test_a_modules_trait_lands_in_its_own_namespaces_and_reaches_cores_plumbing_by_using(self) -> None:
        mirrors = ffigen._Mirrors(structs={}, enums={}, descriptors={})
        for public, interface_namespace in ((False, "Buckminster.Host.Web.Ffi"), (True, "Buckminster.Host.Web")):
            with self.subTest(public=public):
                trait = self._trait("buckminster-host-web", public)
                self.assertIn(f"namespace {interface_namespace};", ffigen._emit_trait_interface(trait, mirrors))
                thunks = ffigen._emit_trait_thunks(trait, mirrors)
                self.assertIn("namespace Buckminster.Host.Web.Ffi;", thunks)
                self.assertIn("Buckminster.Ffi", _usings_of(thunks))

    def test_a_bool_return_crosses_as_one_byte(self) -> None:
        method = ffigen.Method(name="frame", docs=(), params=(), returns=(ffigen.Ret(name="value", ty=ffigen.TypeRef(kind="scalar", scalar="bool")),), raw_params=(ffigen.RawParam(name="out_value", kind="mut_ptr_scalar", scalar="u8"),))
        trait = ffigen.Trait(name="Probe", crate="buckminster-core", docs=(), audience=None, vtable="ProbeVtable", methods=(method,))
        mirrors = ffigen._Mirrors(structs={}, enums={}, descriptors={})
        self.assertIn("bool Frame();", ffigen._emit_trait_interface(trait, mirrors))
        thunks = ffigen._emit_trait_thunks(trait, mirrors)
        self.assertIn("byte* out_value", thunks)
        self.assertIn("*out_value = __target.Frame() ? (byte)1 : (byte)0;", thunks)

    def test_cores_trait_needs_no_using_for_its_own_plumbing(self) -> None:
        thunks = ffigen._emit_trait_thunks(self._trait("buckminster-core", False), ffigen._Mirrors(structs={}, enums={}, descriptors={}))
        self.assertIn("namespace Buckminster.Ffi;", thunks)
        self.assertNotIn("Buckminster.Ffi", _usings_of(thunks))


def _handle_holder(crate: str, handle_crate: str, public: bool) -> ffigen.Struct:
    window = ffigen.TypeRef(kind="rid", handle_crate=handle_crate, handle_name="Window")
    return ffigen.Struct(name="EventHolder", crate=crate, docs=(), audience="game" if public else "binding", type_id="0x1", fields=(ffigen.Field(name="window", ty=window, docs=()),), extended=False, closed=False, tail=False)


class RidFields(unittest.TestCase):
    def test_a_rid_field_is_typed_and_its_handle_is_generated_in_the_marker_crate(self) -> None:
        # windowing -> input is an _ASSEMBLY_REFS edge, so the field may name input's handle.
        holder = _handle_holder("buckminster-windowing", "buckminster-input", public=False)
        handles = ffigen._collect_handles([], [holder])
        self.assertEqual([handle.handle_name for handle in handles["buckminster-input"]], ["Window"])
        emitted = ffigen._emit_struct(holder, ffigen._Mirrors(structs={"EventHolder": holder}, enums={}, descriptors={}))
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
        self.assertIn("binding-facing API", str(caught.exception))

    def test_a_handle_is_public_in_its_ffi_namespace(self) -> None:
        emitted = ffigen._emit_handle(ffigen.TypeRef(kind="rid", handle_crate="buckminster-windowing", handle_name="Window"), "Buckminster.Os.Ffi")
        self.assertIn("namespace Buckminster.Os.Ffi;", emitted)
        self.assertIn("public readonly record struct RidWindow(ulong Raw);", emitted)
        self.assertIn("ApiAudiences.Binding", emitted)


def _enum_returning(flags: bool) -> tuple[ffigen.Export, ffigen._Mirrors]:
    status = ffigen.Enum(name="Status", crate="buckminster-core", docs=(), audience="binding", repr_scalar="u32", flags=flags, variants=(ffigen.Variant(name="A", value=1, docs=()),))
    export = ffigen.Export(
        name="status_get",
        symbol="buckminster_status_get",
        crate="buckminster-core",
        docs=(),
        audience=None,
        params=(),
        returns=(ffigen.Ret(name="status", ty=ffigen.TypeRef(kind="mirror", mirror_name="Status")),),
        raw_params=(ffigen.RawParam(name="out_status", kind="mut_ptr_mirror", mirror_name="Status"),),
    )
    return export, ffigen._Mirrors(structs={}, enums={"Status": status}, descriptors={})


class EnumReturns(unittest.TestCase):
    def test_a_plain_enum_returns_by_value_through_its_out_param(self) -> None:
        export, mirrors = _enum_returning(flags=False)
        self.assertEqual(ffigen._import_params(export, mirrors), ["out Status out_status"])
        wrapper = "\n".join(ffigen._wrapper(export, mirrors))
        self.assertIn("internal static Status StatusGet()", wrapper)
        self.assertIn("NativeMethods.buckminster_status_get(out Status out_status)", wrapper)
        self.assertIn("return out_status;", wrapper)

    def test_an_enum_returns_inside_a_tuple(self) -> None:
        export, mirrors = _enum_returning(flags=False)
        count = ffigen.Ret(name="count", ty=ffigen.TypeRef(kind="scalar", scalar="u32"))
        export = dataclasses.replace(export, returns=export.returns + (count,), raw_params=export.raw_params + (ffigen.RawParam(name="out_count", kind="mut_ptr_scalar", scalar="u32"),))
        self.assertEqual(ffigen._import_params(export, mirrors), ["out Status out_status", "out uint out_count"])
        wrapper = "\n".join(ffigen._wrapper(export, mirrors))
        self.assertIn("internal static (Status Status, uint Count) StatusGet()", wrapper)
        self.assertIn("return (out_status, out_count);", wrapper)

    def test_a_flag_set_returns_like_a_plain_enum(self) -> None:
        export, mirrors = _enum_returning(flags=True)
        self.assertEqual(ffigen._import_params(export, mirrors), ["out Status out_status"])
        wrapper = "\n".join(ffigen._wrapper(export, mirrors))
        self.assertIn("internal static Status StatusGet()", wrapper)
        self.assertIn("return out_status;", wrapper)


def _i32() -> ffigen.TypeRef:
    return ffigen.TypeRef(kind="scalar", scalar="i32")


def _u8() -> ffigen.TypeRef:
    return ffigen.TypeRef(kind="scalar", scalar="u8")


def _declared(declaration: str) -> str:
    return declaration.split(" ")[-1]


def _wrapper_scope(export: ffigen.Export) -> tuple[list[str], list[str]]:
    """The wrapper's parameter names, then every local it declares: out arguments, string byte arrays, and fixed-block pointers."""
    text = "\n".join(ffigen._wrapper(export, ffigen._Mirrors(structs={}, enums={}, descriptors={})))
    signature = re.search(r"\w+\((.*)\)\n", text)
    assert signature is not None
    params = [_declared(declaration) for declaration in signature.group(1).split(", ") if declaration]
    locals_ = re.findall(r"\bout \w+ (\w+)", text) + re.findall(r"byte\[\] (\w+) =", text) + re.findall(r"fixed \(\S+ (\w+) =", text)
    return params, locals_


class GeneratedNamesNeverClashWithUserNames(unittest.TestCase):
    def assert_export_names_distinct(self, export: ffigen.Export) -> None:
        raw = [_declared(declaration) for declaration in ffigen._import_params(export, ffigen._Mirrors(structs={}, enums={}, descriptors={}))]
        self.assertEqual(len(raw), len(set(raw)), f"raw import parameters: {raw}")
        params, locals_ = _wrapper_scope(export)
        # Guards the regexes: one wrapper parameter per semantic parameter, and one local per return plus two per string (byte array, pinned pointer).
        self.assertEqual(len(params), len(export.params))
        self.assertEqual(len(locals_), len(export.returns) + 2 * sum(param.ty.kind == "str" for param in export.params))
        names = params + locals_
        self.assertEqual(len(names), len(set(names)), f"wrapper parameters {params}, locals {locals_}")

    def test_a_param_named_like_the_default_return(self) -> None:
        # An unnamed single return is named `value` by the export macro.
        export = ffigen.Export(name="echo", symbol="buckminster_echo", crate="buckminster-core", docs=(), audience=None, params=(ffigen.Param(name="value", ty=_i32()),), returns=(ffigen.Ret(name="value", ty=_i32()),), raw_params=(ffigen.RawParam(name="value", kind="scalar", scalar="i32"), ffigen.RawParam(name="out_value", kind="mut_ptr_scalar", scalar="i32")))
        self.assert_export_names_distinct(export)

    def test_a_param_named_like_an_explicit_return(self) -> None:
        bool_ty = ffigen.TypeRef(kind="scalar", scalar="bool")
        export = ffigen.Export(name="pair", symbol="buckminster_pair", crate="buckminster-core", docs=(), audience=None, params=(ffigen.Param(name="sum", ty=_i32()), ffigen.Param(name="ok", ty=bool_ty)), returns=(ffigen.Ret(name="sum", ty=_i32()), ffigen.Ret(name="ok", ty=bool_ty)), raw_params=(ffigen.RawParam(name="sum", kind="scalar", scalar="i32"), ffigen.RawParam(name="ok", kind="scalar", scalar="u8"), ffigen.RawParam(name="out_sum", kind="mut_ptr_scalar", scalar="i32"), ffigen.RawParam(name="out_ok", kind="mut_ptr_scalar", scalar="u8")))
        self.assert_export_names_distinct(export)

    def test_a_param_named_like_a_string_params_byte_array(self) -> None:
        export = ffigen.Export(name="named", symbol="buckminster_named", crate="buckminster-core", docs=(), audience=None, params=(ffigen.Param(name="name", ty=ffigen.TypeRef(kind="str")), ffigen.Param(name="name_bytes", ty=_i32())), returns=(), raw_params=(ffigen.RawParam(name="name_ptr", kind="const_ptr_scalar", scalar="u8"), ffigen.RawParam(name="name_len", kind="scalar", scalar="usize"), ffigen.RawParam(name="name_bytes", kind="scalar", scalar="i32")))
        self.assert_export_names_distinct(export)

    def test_a_string_param_whose_byte_array_matches_a_return(self) -> None:
        # Raw names out_name_ptr, out_name_len and out_name_bytes are distinct, so rustc accepts this; only the C#-only byte array could clash.
        export = ffigen.Export(name="named", symbol="buckminster_named", crate="buckminster-core", docs=(), audience=None, params=(ffigen.Param(name="out_name", ty=ffigen.TypeRef(kind="str")),), returns=(ffigen.Ret(name="name_bytes", ty=_i32()),), raw_params=(ffigen.RawParam(name="out_name_ptr", kind="const_ptr_scalar", scalar="u8"), ffigen.RawParam(name="out_name_len", kind="scalar", scalar="usize"), ffigen.RawParam(name="out_name_bytes", kind="mut_ptr_scalar", scalar="i32")))
        self.assert_export_names_distinct(export)

    def test_trait_method_params_named_like_the_thunks_own_names(self) -> None:
        # Rust accepts duplicate parameter names in the vtable's fn-pointer type, so only the emitter stands between these and a C# compile error.
        params = tuple(ffigen.Param(name=name, ty=_i32()) for name in ("userdata", "target", "exception", "out_value"))
        raw = tuple(ffigen.RawParam(name=param.name, kind="scalar", scalar="i32") for param in params) + (ffigen.RawParam(name="out_value", kind="mut_ptr_scalar", scalar="i32"),)
        method = ffigen.Method(name="invoke", docs=(), params=params, returns=(ffigen.Ret(name="value", ty=_i32()),), raw_params=raw)
        trait = ffigen.Trait(name="Clash", crate="buckminster-core", docs=(), audience=None, vtable="ClashVtable", methods=(method,))
        mirrors = ffigen._Mirrors(structs={}, enums={}, descriptors={})
        thunk_params, _, _, _, _ = ffigen._thunk_pieces(trait, method, mirrors)
        names = [_declared(declaration) for declaration in thunk_params]
        self.assertEqual(len(names), len(set(names)), f"thunk parameters: {names}")
        text = ffigen._emit_trait_thunks(trait, mirrors)
        locals_ = set(re.findall(r"IClash (\w+) =", text) + re.findall(r"catch \(Exception (\w+)\)", text))
        self.assertEqual(len(locals_), 2, text)
        self.assertFalse(set(locals_) & set(names), f"thunk locals {locals_} clash with parameters {names}")

    def test_object_method_params_named_like_the_class_fields(self) -> None:
        def rid(name: str) -> ffigen.TypeRef:
            return ffigen.TypeRef(kind="rid", handle_crate="buckminster-core", handle_name=name)

        params = (ffigen.Param(name="demesne", ty=rid("Demesne")), ffigen.Param(name="surface", ty=rid("Surface")), ffigen.Param(name="handle", ty=_i32()))
        export = ffigen.Export(name="surface_poke", symbol="buckminster_surface_poke", crate="buckminster-core", docs=(), audience=None, params=params, returns=(), raw_params=())
        binding = ffigen.ObjectBinding(crate="buckminster-core", name="Surface", docs=(), cs_class="SurfaceThing", audience="game", parent_crate="buckminster-core", parent_name="Demesne", methods=(ffigen.ObjectMethod(name="poke", kind="method", export="surface_poke", internal=False),))
        text = ffigen._emit_object_class(binding, {("buckminster-core", "surface_poke"): export}, {}, ffigen._Mirrors(structs={}, enums={}, descriptors={}), [])
        trampoline = re.search(r"public void Poke\((.*)\)\n(?:.*\n)*?.*Native\.SurfacePoke\((.*)\);", text)
        assert trampoline is not None, text
        declared = {_declared(declaration) for declaration in trampoline.group(1).split(", ")}
        class_args = trampoline.group(2).split(", ")[:2]
        self.assertFalse(declared & set(class_args), f"the class's own handles {class_args} are shadowed by parameters {sorted(declared)}")


def _by_pointer(export_crate: str, struct: ffigen.Struct, as_return: bool) -> ffigen.Export:
    ty = ffigen.TypeRef(kind="mirror", mirror_name=struct.name)
    if as_return:
        return ffigen.Export(name="take", symbol="buckminster_take", crate=export_crate, docs=(), audience=None, params=(), returns=(ffigen.Ret(name="value", ty=ty),), raw_params=(ffigen.RawParam(name="out_value", kind="mut_ptr_mirror", mirror_name=struct.name),))
    return ffigen.Export(name="take", symbol="buckminster_take", crate=export_crate, docs=(), audience=None, params=(ffigen.Param(name="holder", ty=ty),), returns=(), raw_params=(ffigen.RawParam(name="holder", kind="const_ptr_mirror", mirror_name=struct.name),))


class ByPointerStructsStayInTheExportsAssembly(unittest.TestCase):
    def assert_fenced(self, export: ffigen.Export, mirrors: ffigen._Mirrors, culprit: str) -> None:
        with self.assertRaises(ffigen.GenError) as caught:
            ffigen._import_params(export, mirrors)
        for named in (export.symbol, culprit, "SYSLIB1051"):
            self.assertIn(named, str(caught.exception))

    def test_a_foreign_handle_field_is_a_gen_error(self) -> None:
        holder = _handle_holder("buckminster-windowing", "buckminster-input", public=False)
        self.assert_fenced(_by_pointer("buckminster-windowing", holder, as_return=False), ffigen._Mirrors(structs={"EventHolder": holder}, enums={}, descriptors={}), "EventHolder.window")

    def test_a_struct_another_crate_owns_is_a_gen_error_even_without_handles(self) -> None:
        holder = _bool_holder("buckminster-core")
        self.assert_fenced(_by_pointer("buckminster-windowing", holder, as_return=True), ffigen._Mirrors(structs={"Holder": holder}, enums={}, descriptors={}), "Holder")

    def test_a_foreign_enum_field_is_a_gen_error(self) -> None:
        status = ffigen.Enum(name="Status", crate="buckminster-core", docs=(), audience="binding", repr_scalar="u32", flags=False, variants=(ffigen.Variant(name="A", value=1, docs=()),))
        holder = ffigen.Struct(name="Holder", crate="buckminster-windowing", docs=(), audience="binding", type_id=None, fields=(ffigen.Field(name="status", ty=ffigen.TypeRef(kind="mirror", mirror_name="Status"), docs=()),), extended=False, closed=False, tail=False)
        self.assert_fenced(_by_pointer("buckminster-windowing", holder, as_return=False), ffigen._Mirrors(structs={"Holder": holder}, enums={"Status": status}, descriptors={}), "Holder.status")

    def test_a_foreign_handle_nested_at_depth_is_a_gen_error(self) -> None:
        inner = _handle_holder("buckminster-windowing", "buckminster-input", public=False)
        outer = ffigen.Struct(name="Outer", crate="buckminster-windowing", docs=(), audience="binding", type_id=None, fields=(ffigen.Field(name="inner", ty=ffigen.TypeRef(kind="mirror", mirror_name="EventHolder"), docs=()),), extended=False, closed=False, tail=False)
        self.assert_fenced(_by_pointer("buckminster-windowing", outer, as_return=False), ffigen._Mirrors(structs={"Outer": outer, "EventHolder": inner}, enums={}, descriptors={}), "Outer.inner.window")

    def test_a_foreign_struct_nested_at_depth_is_a_gen_error(self) -> None:
        inner = _bool_holder("buckminster-core")
        outer = ffigen.Struct(name="Outer", crate="buckminster-windowing", docs=(), audience="binding", type_id=None, fields=(ffigen.Field(name="inner", ty=ffigen.TypeRef(kind="mirror", mirror_name="Holder"), docs=()),), extended=False, closed=False, tail=False)
        self.assert_fenced(_by_pointer("buckminster-windowing", outer, as_return=True), ffigen._Mirrors(structs={"Outer": outer, "Holder": inner}, enums={}, descriptors={}), "Outer.inner")

    def test_a_same_assembly_handle_field_crosses(self) -> None:
        holder = _handle_holder("buckminster-windowing", "buckminster-windowing", public=False)
        mirrors = ffigen._Mirrors(structs={"EventHolder": holder}, enums={}, descriptors={})
        self.assertEqual(ffigen._import_params(_by_pointer("buckminster-windowing", holder, as_return=False), mirrors), ["in EventHolder holder"])
        self.assertEqual(ffigen._import_params(_by_pointer("buckminster-windowing", holder, as_return=True), mirrors), ["out EventHolder out_value"])

    def test_an_enum_another_crate_owns_still_crosses_by_value(self) -> None:
        status = ffigen.Enum(name="Status", crate="buckminster-core", docs=(), audience="binding", repr_scalar="u32", flags=True, variants=(ffigen.Variant(name="A", value=1, docs=()),))
        export = ffigen.Export(name="take", symbol="buckminster_take", crate="buckminster-windowing", docs=(), audience=None, params=(ffigen.Param(name="status", ty=ffigen.TypeRef(kind="mirror", mirror_name="Status")),), returns=(), raw_params=(ffigen.RawParam(name="status", kind="enum_repr", mirror_name="Status"),))
        self.assertEqual(ffigen._import_params(export, ffigen._Mirrors(structs={}, enums={"Status": status}, descriptors={})), ["Status status"])

    def test_an_enum_another_crate_owns_still_returns(self) -> None:
        export, mirrors = _enum_returning(flags=False)
        export = dataclasses.replace(export, crate="buckminster-windowing")
        self.assertEqual(ffigen._import_params(export, mirrors), ["out Status out_status"])



def _object_rid(name: str) -> ffigen.TypeRef:
    return ffigen.TypeRef(kind="rid", handle_crate="buckminster-core", handle_name=name)


def _object_method(params: tuple[ffigen.Param, ...]) -> tuple[ffigen.ObjectBinding, dict[tuple[str, str], ffigen.Export]]:
    """A public object class Widget with one method, poke, over the given extra parameters."""
    export = ffigen.Export(name="widget_poke", symbol="buckminster_widget_poke", crate="buckminster-core", docs=(), audience=None, params=(ffigen.Param(name="demesne", ty=_object_rid("Demesne")), ffigen.Param(name="widget", ty=_object_rid("Widget")), *params), returns=(), raw_params=())
    binding = ffigen.ObjectBinding(crate="buckminster-core", name="Widget", docs=(), cs_class="Widget", audience="game", parent_crate="buckminster-core", parent_name="Demesne", methods=(ffigen.ObjectMethod(name="poke", kind="method", export="widget_poke", internal=False),))
    return binding, {("buckminster-core", "widget_poke"): export}


class ObjectClassFences(unittest.TestCase):
    def test_a_handle_without_an_object_class_is_a_gen_error(self) -> None:
        binding, exports = _object_method((ffigen.Param(name="other", ty=_object_rid("Gadget")),))
        with self.assertRaisesRegex(ffigen.GenError, "no object class"):
            ffigen._emit_object_class(binding, exports, {}, ffigen._Mirrors(structs={}, enums={}, descriptors={}), [])

    def test_a_public_class_taking_an_internal_one_is_a_gen_error(self) -> None:
        binding, exports = _object_method((ffigen.Param(name="other", ty=_object_rid("Gadget")),))
        classes = {("buckminster-core", "Gadget"): ffigen._ObjectClass(name="Gadget", audience=None, namespace="Buckminster.Ffi")}
        with self.assertRaisesRegex(ffigen.GenError, "cannot take the internal class Gadget"):
            ffigen._emit_object_class(binding, exports, classes, ffigen._Mirrors(structs={}, enums={}, descriptors={}), [])

    def test_a_consumed_argument_retires_unless_refused_before_removal(self) -> None:
        binding, exports = _object_method((ffigen.Param(name="part", ty=_object_rid("Gadget"), consumes=True),))
        classes = {("buckminster-core", "Gadget"): ffigen._ObjectClass(name="Gadget", audience="game", namespace="Buckminster")}
        text = ffigen._emit_object_class(binding, exports, classes, ffigen._Mirrors(structs={}, enums={}, descriptors={}), [])
        retire = 'part.Retire("consumed by Poke");'
        self.assertEqual(text.count(retire), 2, text)
        self.assertIn("catch (Exception __error) when (__error is not InvalidOperationException || __error is EngineValidationException)", text)
        # The catch rethrows after retiring.
        self.assertEqual(text.count("catch"), 1, text)
        self.assertLess(text.index("catch ("), text.index("throw;"))

    def test_a_call_that_consumes_nothing_has_no_catch(self) -> None:
        binding, exports = _object_method((ffigen.Param(name="part", ty=_object_rid("Gadget")),))
        classes = {("buckminster-core", "Gadget"): ffigen._ObjectClass(name="Gadget", audience="game", namespace="Buckminster")}
        text = ffigen._emit_object_class(binding, exports, classes, ffigen._Mirrors(structs={}, enums={}, descriptors={}), [])
        self.assertNotIn("catch", text)

    def test_a_bytes_of_parameter_makes_the_member_generic_over_unmanaged_spans(self) -> None:
        bytes_of = ffigen.Param(name="data", ty=ffigen.TypeRef(kind="slice_in", elem=_u8()), bytes_of=True)
        binding, exports = _object_method((bytes_of,))
        text = ffigen._emit_object_class(binding, exports, {}, ffigen._Mirrors(structs={}, enums={}, descriptors={}), [])
        self.assertIn("public void Poke<T>(ReadOnlySpan<T> data) where T : unmanaged", text)
        self.assertIn("MemoryMarshal.AsBytes(data)", text)
        self.assertIn("using System.Runtime.InteropServices;", text)

    def test_bytes_of_on_a_non_byte_slice_is_a_gen_error(self) -> None:
        bytes_of = ffigen.Param(name="data", ty=ffigen.TypeRef(kind="slice_in", elem=_i32()), bytes_of=True)
        binding, exports = _object_method((bytes_of,))
        with self.assertRaisesRegex(ffigen.GenError, "marks a u8 slice only"):
            ffigen._emit_object_class(binding, exports, {}, ffigen._Mirrors(structs={}, enums={}, descriptors={}), [])

    def test_a_class_with_a_destroy_is_disposable_and_dispose_destroys(self) -> None:
        binding, exports = _object_method(())
        exports[("buckminster-core", "widget_destroy")] = ffigen.Export(name="widget_destroy", symbol="buckminster_widget_destroy", crate="buckminster-core", docs=(), audience=None, params=(ffigen.Param(name="demesne", ty=_object_rid("Demesne")), ffigen.Param(name="widget", ty=_object_rid("Widget"))), returns=(), raw_params=())
        destroyable = dataclasses.replace(binding, methods=(*binding.methods, ffigen.ObjectMethod(name="destroy", kind="destroy", export="widget_destroy", internal=False)))
        text = ffigen._emit_object_class(destroyable, exports, {}, ffigen._Mirrors(structs={}, enums={}, descriptors={}), [])
        self.assertIn("public sealed class Widget : IDisposable", text)
        dispose = text[text.index("public void Dispose()"):]
        self.assertIn("Destroy();", dispose[:dispose.index("}")])

    def test_a_class_without_a_destroy_is_not_disposable(self) -> None:
        binding, exports = _object_method(())
        text = ffigen._emit_object_class(binding, exports, {}, ffigen._Mirrors(structs={}, enums={}, descriptors={}), [])
        self.assertNotIn("IDisposable", text)
        self.assertNotIn("Dispose", text)

    def test_a_mandatory_parameter_after_a_defaulted_one_is_a_gen_error(self) -> None:
        defaulted = ffigen.Param(name="times", ty=_i32(), default=ffigen.Default(kind="integer", value="2"))
        binding, exports = _object_method((defaulted, ffigen.Param(name="amount", ty=_i32())))
        with self.assertRaisesRegex(ffigen.GenError, "must trail"):
            ffigen._emit_object_class(binding, exports, {}, ffigen._Mirrors(structs={}, enums={}, descriptors={}), [])

    def test_an_empty_default_lets_a_span_be_omitted(self) -> None:
        offsets = ffigen.Param(name="offsets", ty=ffigen.TypeRef(kind="slice_in", elem=_i32()), default=ffigen.Default(kind="empty", value=""))
        binding, exports = _object_method((offsets,))
        text = ffigen._emit_object_class(binding, exports, {}, ffigen._Mirrors(structs={}, enums={}, descriptors={}), [])
        self.assertIn("ReadOnlySpan<int> offsets = default", text)

    def test_an_empty_default_on_a_non_span_is_a_gen_error(self) -> None:
        binding, exports = _object_method((ffigen.Param(name="count", ty=_i32(), default=ffigen.Default(kind="empty", value="")),))
        with self.assertRaisesRegex(ffigen.GenError, "needs a span"):
            ffigen._emit_object_class(binding, exports, {}, ffigen._Mirrors(structs={}, enums={}, descriptors={}), [])

    def test_a_class_with_no_way_to_end_is_a_gen_error(self) -> None:
        binding, exports = _object_method(())
        with self.assertRaisesRegex(ffigen.GenError, "destroy or a consume"):
            ffigen._validate_objects([binding], exports)

    def test_a_class_another_call_consumes_has_a_way_to_end(self) -> None:
        binding, exports = _object_method(())
        submit = ffigen.Export(name="queue_submit", symbol="buckminster_queue_submit", crate="buckminster-core", docs=(), audience=None, params=(ffigen.Param(name="demesne", ty=_object_rid("Demesne")), ffigen.Param(name="widgets", ty=ffigen.TypeRef(kind="slice_in", elem=_object_rid("Widget")), consumes=True)), returns=(), raw_params=())
        ffigen._validate_objects([binding], {**exports, ("buckminster-core", "queue_submit"): submit})


class PlacementFences(unittest.TestCase):
    def _placed_create(self, placement: ffigen.Placement, params: tuple[ffigen.Param, ...]) -> tuple[list[ffigen.ObjectBinding], dict[tuple[str, str], ffigen.Export]]:
        export = ffigen.Export(name="widget_create", symbol="buckminster_widget_create", crate="buckminster-core", docs=(), audience=None, params=(ffigen.Param(name="demesne", ty=_object_rid("Demesne")), *params), returns=(ffigen.Ret(name="widget", ty=_object_rid("Widget")),), raw_params=())
        binding = ffigen.ObjectBinding(crate="buckminster-core", name="Widget", docs=(), cs_class="Widget", audience="game", parent_crate="buckminster-core", parent_name="Demesne", methods=(ffigen.ObjectMethod(name="create", kind="create", export="widget_create", internal=False, placement=placement),))
        return [binding], {("buckminster-core", "widget_create"): export}

    def test_a_create_placed_on_an_unknown_root_is_a_gen_error(self) -> None:
        objects, exports = self._placed_create(ffigen.Placement(member="create_widget", on_param=None, on_root=("buckminster-core", "Nowhere"), optional=False), ())
        with self.assertRaisesRegex(ffigen.GenError, "unknown root Nowhere"):
            ffigen._placements(objects, [], exports, [])

    def test_a_create_placed_on_a_scalar_parameter_is_a_gen_error(self) -> None:
        objects, exports = self._placed_create(ffigen.Placement(member="make", on_param="count", on_root=None, optional=False), (ffigen.Param(name="count", ty=_i32()),))
        with self.assertRaisesRegex(ffigen.GenError, "not one of its object parameters"):
            ffigen._placements(objects, [], exports, [])


class MemberCollisions(unittest.TestCase):
    def test_a_method_named_like_the_generated_handle_is_a_gen_error(self) -> None:
        export = ffigen.Export(name="widget_handle", symbol="buckminster_widget_handle", crate="buckminster-core", docs=(), audience=None, params=(ffigen.Param(name="demesne", ty=_object_rid("Demesne")), ffigen.Param(name="widget", ty=_object_rid("Widget"))), returns=(), raw_params=())
        binding = ffigen.ObjectBinding(crate="buckminster-core", name="Widget", docs=(), cs_class="Widget", audience="game", parent_crate="buckminster-core", parent_name="Demesne", methods=(ffigen.ObjectMethod(name="handle", kind="method", export="widget_handle", internal=False),))
        with self.assertRaisesRegex(ffigen.GenError, "collides with the generated handle accessor"):
            ffigen._emit_object_class(binding, {("buckminster-core", "widget_handle"): export}, {}, ffigen._Mirrors(structs={}, enums={}, descriptors={}), [])


def _tint(extended: bool, public: bool, type_id: str | None, bool_field: bool, closed: bool = False) -> dict[str, object]:
    fields: list[dict[str, object]] = [{"name": "r", "ty": {"kind": "scalar", "scalar": "f32"}, "docs": []}]
    if bool_field:
        fields.append({"name": "visible", "ty": {"kind": "scalar", "scalar": "bool"}, "docs": []})
    return {"crate_name": "buckminster-core", "name": "Tint", "docs": [], "audience": "game" if public else "binding", "extended": extended, "closed": closed, "type_id": type_id, "tail": False, "fields": fields}


class StructOutBuffers(unittest.TestCase):
    # An &mut [T] of a mirrored struct: Rust fills it, so it crosses as a pointer and capacity, and the wrapper takes a Span<T>.
    def _export(self, crate: str) -> tuple[ffigen.Export, ffigen._Mirrors]:
        glyph = ffigen.Struct(name="Glyph", crate=crate, docs=(), audience="binding", type_id=None, fields=(ffigen.Field(name="id", ty=ffigen.TypeRef(kind="scalar", scalar="u32"), docs=()),), extended=False, closed=False, tail=False)
        out = ffigen.TypeRef(kind="slice_out", elem=ffigen.TypeRef(kind="mirror", mirror_name="Glyph"))
        export = ffigen.Export(name="fill", symbol="buckminster_fill", crate="buckminster-core", docs=(), audience=None, params=(ffigen.Param(name="glyphs", ty=out),), returns=(), raw_params=(ffigen.RawParam(name="glyphs_ptr", kind="mut_ptr_mirror", mirror_name="Glyph"), ffigen.RawParam(name="glyphs_cap", kind="scalar", scalar="usize")))
        return export, ffigen._Mirrors(structs={"Glyph": glyph}, enums={}, descriptors={})

    def test_a_struct_out_buffer_is_a_pointer_and_capacity_and_a_span(self) -> None:
        export, mirrors = self._export("buckminster-core")
        self.assertEqual(ffigen._import_params(export, mirrors), ["Glyph* glyphs_ptr", "nuint glyphs_cap"])
        wrappers = ffigen._emit_native_wrappers("buckminster-core", [export], mirrors)
        self.assertIn("Span<Glyph> glyphs", wrappers)
        self.assertIn("fixed (Glyph* glyphs_ptr = glyphs)", wrappers)

    def test_a_struct_out_buffer_holding_anything_but_numbers_is_refused(self) -> None:
        # Rust gets the caller's memory unvalidated, so a bool (or enum, or handle) field could hold an invalid value.
        export, mirrors = self._export("buckminster-core")
        flagged = dataclasses.replace(mirrors.struct("Glyph", "test"), fields=(ffigen.Field(name="visible", ty=ffigen.TypeRef(kind="scalar", scalar="bool"), docs=()),))
        with self.assertRaisesRegex(ffigen.GenError, "field glyphs\\[\\]\\.visible"):
            ffigen._import_params(export, ffigen._Mirrors(structs={"Glyph": flagged}, enums={}, descriptors={}))

    def test_a_struct_out_buffer_of_another_assemblys_struct_is_refused(self) -> None:
        export, mirrors = self._export("buckminster-input")
        with self.assertRaisesRegex(ffigen.GenError, "crosses by pointer as Glyph"):
            ffigen._import_params(export, mirrors)


class ExtendedStructs(unittest.TestCase):
    def test_an_extended_struct_is_an_immutable_partial_record_with_a_constructor_private_only_when_closed(self) -> None:
        tint = ffigen.Struct(name="Tint", crate="buckminster-core", docs=(), audience="game", type_id=None, fields=(ffigen.Field(name="r", ty=ffigen.TypeRef(kind="scalar", scalar="f32"), docs=()), ffigen.Field(name="green_level", ty=ffigen.TypeRef(kind="scalar", scalar="f32"), docs=())), extended=True, closed=True, tail=False)
        emitted = ffigen._emit_struct(tint, ffigen._Mirrors(structs={"Tint": tint}, enums={}, descriptors={}))
        self.assertIn("public readonly partial record struct Tint", emitted)
        self.assertIn("public readonly float R;", emitted)
        self.assertIn("public readonly float GreenLevel;", emitted)
        self.assertIn("private Tint(float r, float greenLevel)", emitted)
        self.assertNotIn("public Tint(", emitted)
        opened = ffigen._emit_struct(dataclasses.replace(tint, closed=False, tail=False), ffigen._Mirrors(structs={"Tint": tint}, enums={}, descriptors={}))
        self.assertIn("public readonly partial record struct Tint", opened)
        self.assertIn("public Tint(float r, float greenLevel)", opened)

    def test_a_plain_struct_stays_open(self) -> None:
        tint = ffigen.Struct(name="Tint", crate="buckminster-core", docs=(), audience="game", type_id=None, fields=(ffigen.Field(name="r", ty=ffigen.TypeRef(kind="scalar", scalar="f32"), docs=()),), extended=False, closed=False, tail=False)
        emitted = ffigen._emit_struct(tint, ffigen._Mirrors(structs={"Tint": tint}, enums={}, descriptors={}))
        self.assertIn("public struct Tint", emitted)
        self.assertIn("public float R;", emitted)

    # The macro refuses these shapes; the generator refuses them again in a dump that didn't come from it.
    def test_extended_shapes_the_macro_refuses_are_refused_in_a_dump(self) -> None:
        cases = {
            "internal": _tint(True, False, None, False),
            "event": _tint(True, True, "0x0000000000000001", False),
            "bool field": _tint(True, True, None, True),
        }
        for label, struct in cases.items():
            with self.subTest(label), tempfile.TemporaryDirectory() as directory:
                path = os.path.join(directory, "dump.json")
                with open(path, "w", encoding="utf-8") as handle:
                    json.dump({"exports": [], "structs": [struct], "enums": [], "traits": [], "objects": [], "roots": [], "descriptors": []}, handle)
                with self.assertRaisesRegex(ffigen.GenError, "an extended struct must be game-facing"):
                    ffigen._parse_dump(path)

    def test_closed_without_extended_is_refused_in_a_dump(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            path = os.path.join(directory, "dump.json")
            with open(path, "w", encoding="utf-8") as handle:
                json.dump({"exports": [], "structs": [_tint(False, True, None, False, closed=True)], "enums": [], "traits": [], "objects": [], "roots": [], "descriptors": []}, handle)
            with self.assertRaisesRegex(ffigen.GenError, "a closed struct must be extended"):
                ffigen._parse_dump(path)



class DumpAudiences(unittest.TestCase):
    def _parse_struct(self, audience: str | None) -> None:
        struct = {**_tint(False, False, None, False), "audience": audience}
        with tempfile.TemporaryDirectory() as directory:
            path = os.path.join(directory, "dump.json")
            with open(path, "w", encoding="utf-8") as handle:
                json.dump({"exports": [], "structs": [struct], "enums": [], "traits": [], "objects": [], "roots": [], "descriptors": []}, handle)
            ffigen._parse_dump(path)

    def test_game_and_binding_parse(self) -> None:
        for audience in ["game", "binding"]:
            with self.subTest(audience=audience):
                self._parse_struct(audience)

    # Host-facing API is hand-written C#, so the macros have no use for it yet; an unknown name never came from them.
    def test_other_names_are_refused(self) -> None:
        for audience in ["host", "hots"]:
            with self.subTest(audience=audience), self.assertRaises(ffigen.GenError) as raised:
                self._parse_struct(audience)
            self.assertIn(audience, str(raised.exception))

    # The macros record a mirrored type's default, so one without an audience didn't come from them.
    def test_a_type_without_one_is_refused(self) -> None:
        with self.assertRaises(ffigen.GenError):
            self._parse_struct(None)

    def test_an_audience_sees_game_itself_and_what_it_implies(self) -> None:
        cases = [
            ("game", "game", True),
            ("game", "binding", False),
            ("binding", "game", True),
            ("binding", "host", False),
            ("host", "binding", True),
            ("binding", None, False),
            (None, "host", True),
        ]
        for holder, target, sees in cases:
            with self.subTest(holder=holder, target=target):
                self.assertEqual(ffigen._sees(holder, target), sees)


class BindingFacingNamespacesAreDistinct(unittest.TestCase):
    # The wasm test host sees every assembly's internals, so two crates' internal plumbing in one namespace would be ambiguous there.
    def test_every_crate_has_its_own_ffi_namespace(self) -> None:
        namespaces = [info.ffi_namespace for info in ffigen._CRATES.values()]
        self.assertEqual(len(namespaces), len(set(namespaces)), namespaces)


class WasmCallSlots(unittest.TestCase):
    def _export(self, raw: tuple[ffigen.RawParam, ...]) -> ffigen.Export:
        return ffigen.Export(name="wide", symbol="buckminster_wide", crate="buckminster-core", docs=(), audience=None, params=(), returns=(), raw_params=raw)

    def _scalars(self, scalars: list[str]) -> tuple[ffigen.RawParam, ...]:
        return tuple(ffigen.RawParam(name=f"p{index}", kind="scalar", scalar=scalar) for index, scalar in enumerate(scalars))

    def _check(self, raw: tuple[ffigen.RawParam, ...], enums: dict[str, ffigen.Enum] | None = None) -> None:
        ffigen._check_wasm_call_slots(self._export(raw), ffigen._Mirrors(structs={}, enums=enums or {}, descriptors={}))

    def test_twelve_of_each_pass(self) -> None:
        self._check(self._scalars(["u64"] * 6 + ["f32"] * 6 + ["f64"] * 6))

    def test_a_thirteenth_integer_slot_is_refused(self) -> None:
        with self.assertRaisesRegex(ffigen.GenError, "buckminster_wide: .*13 integer and 0 float"):
            self._check(self._scalars(["u64"] * 6 + ["u8"]))

    def test_a_thirteenth_float_slot_is_refused(self) -> None:
        with self.assertRaisesRegex(ffigen.GenError, "0 integer and 13 float"):
            self._check(self._scalars(["f32"] * 13))

    def test_pointers_and_lengths_take_one_integer_slot_each(self) -> None:
        # A str or slice parameter crosses as a pointer and a usize.
        spans = tuple(param for index in range(6) for param in (ffigen.RawParam(name=f"s{index}_ptr", kind="const_ptr_scalar", scalar="u8"), ffigen.RawParam(name=f"s{index}_len", kind="scalar", scalar="usize")))
        self._check(spans)
        with self.assertRaisesRegex(ffigen.GenError, "13 integer"):
            self._check(spans + (ffigen.RawParam(name="out_value", kind="mut_ptr_scalar", scalar="u32"),))

    def test_a_64_bit_enum_takes_two_integer_slots(self) -> None:
        wide = ffigen.Enum(name="Wide", crate="buckminster-core", docs=(), audience="binding", repr_scalar="u64", flags=True, variants=())
        with self.assertRaisesRegex(ffigen.GenError, "13 integer"):
            self._check(self._scalars(["u64"] * 5 + ["u8"]) + (ffigen.RawParam(name="mode", kind="enum_repr", mirror_name="Wide"),), {"Wide": wide})

    def test_an_unknown_scalar_is_refused(self) -> None:
        with self.assertRaisesRegex(ffigen.GenError, "doesn't know"):
            self._check(self._scalars(["u128"]))


class ForeignDescriptors(unittest.TestCase):
    # An export may take a descriptor another crate declares when its assembly references that crate's: the class and the wire encoder are both public.
    def _export(self, crate: str) -> tuple[ffigen.Export, ffigen._Mirrors]:
        update = ffigen.Descriptor(name="Update", crate="buckminster-input", docs=(), audience="binding", fields=(ffigen.DescField(name="count", ty=ffigen.TypeRef(kind="scalar", scalar="u32"), docs=(), default=None),))
        param = ffigen.Param(name="update", ty=ffigen.TypeRef(kind="descriptor", mirror_name="Update"))
        raw = (ffigen.RawParam(name="update_ptr", kind="const_ptr_scalar", scalar="u8"), ffigen.RawParam(name="update_len", kind="scalar", scalar="usize"))
        export = ffigen.Export(name="push", symbol="buckminster_push", crate=crate, docs=(), audience=None, params=(param,), returns=(), raw_params=raw)
        return export, ffigen._Mirrors(structs={}, enums={}, descriptors={"Update": update})

    def test_a_referencing_crate_takes_it(self) -> None:
        export, mirrors = self._export("buckminster-windowing")
        wrappers = ffigen._emit_native_wrappers("buckminster-windowing", [export], mirrors)
        self.assertIn("UpdateWire.Encode(update,", wrappers)
        self.assertIn("using Buckminster.Input.Ffi;", wrappers)

    def test_a_crate_without_the_reference_is_refused(self) -> None:
        export, mirrors = self._export("buckminster-text")
        with self.assertRaisesRegex(ffigen.GenError, "buckminster_push: cannot name the descriptor 'Update'.*_ASSEMBLY_REFS"):
            ffigen._emit_native_wrappers("buckminster-text", [export], mirrors)

    def test_one_reaching_an_internal_object_class_stays_in_its_crate(self) -> None:
        export, mirrors = self._export("buckminster-windowing")
        with self.assertRaisesRegex(ffigen.GenError, "buckminster_push: cannot take the descriptor 'Update'.*internal object class"):
            ffigen._emit_native_wrappers("buckminster-windowing", [export], dataclasses.replace(mirrors, internal_descriptors=frozenset({"Update"})))

    def test_internal_descriptors_are_found_through_nesting(self) -> None:
        handle = ffigen.TypeRef(kind="rid", handle_crate="buckminster-input", handle_name="Secret")
        inner = ffigen.Descriptor(name="Inner", crate="buckminster-input", docs=(), audience="binding", fields=(ffigen.DescField(name="secret", ty=handle, docs=(), default=None),))
        outer = ffigen.Descriptor(name="Outer", crate="buckminster-input", docs=(), audience="binding", fields=(ffigen.DescField(name="items", ty=ffigen.TypeRef(kind="list", elem=ffigen.TypeRef(kind="mirror", mirror_name="Inner")), docs=(), default=None),))
        plain = ffigen.Descriptor(name="Plain", crate="buckminster-input", docs=(), audience="binding", fields=())
        classes = {("buckminster-input", "Secret"): ffigen._ObjectClass(name="Secret", audience=None, namespace="Buckminster.Input.Ffi")}
        self.assertEqual(ffigen._internal_descriptors([outer, inner, plain], classes), frozenset({"Inner", "Outer"}))

    def test_the_wire_node_is_public_and_binding_facing(self) -> None:
        _, mirrors = self._export("buckminster-input")
        class_file, wire_file = ffigen._emit_descriptor(mirrors.descriptor("Update", "test"), {}, mirrors)
        self.assertIn("public sealed class Update", class_file)
        self.assertIn("namespace Buckminster.Input.Ffi;", wire_file)
        self.assertIn("public struct UpdateWire", wire_file)
        self.assertIn("public static UpdateWire Encode(", wire_file)


def _experimental_next(feature: str, placed: bool) -> ffigen.Export:
    """An export of core's that returns a u32, placed (or not) on the root Gizmo and tagged with `feature`."""
    placement = ffigen.Placement(member="next", on_param=None, on_root=("buckminster-core", "Gizmo"), optional=False) if placed else None
    return ffigen.Export(name="gizmo_next", symbol="buckminster_gizmo_next", crate="buckminster-core", docs=(), audience=None, params=(ffigen.Param(name="demesne", ty=_object_rid("Demesne")),), returns=(ffigen.Ret(name="value", ty=ffigen.TypeRef(kind="scalar", scalar="u32")),), raw_params=(), placement=placement, experimental=feature)


class ExperimentalExports(unittest.TestCase):
    _DECLARED = {"core": features.Features(current=("Probe",), graduated=(("Old", features.Version(0, 0, 1)),), removed=())}

    def test_a_placed_experimental_export_tags_its_member_with_the_packages_constant(self) -> None:
        root = ffigen.Root(crate="buckminster-core", name="Gizmo", docs=(), audience="game", children=())
        export = _experimental_next("Probe", placed=True)
        ffigen._validate_experimental([export], self._DECLARED)
        text = ffigen._emit_root_class(root, {("buckminster-core", "Gizmo"): root}, [], [export], {}, ffigen._Mirrors(structs={}, enums={}, descriptors={}))
        self.assertIn("    [global::System.Diagnostics.CodeAnalysis.Experimental(global::Buckminster.CoreFeatures.Probe)]\n    public uint Next()", text)

    def test_a_settled_export_carries_no_tag(self) -> None:
        root = ffigen.Root(crate="buckminster-core", name="Gizmo", docs=(), audience="game", children=())
        export = dataclasses.replace(_experimental_next("Probe", placed=True), experimental=None)
        text = ffigen._emit_root_class(root, {("buckminster-core", "Gizmo"): root}, [], [export], {}, ffigen._Mirrors(structs={}, enums={}, descriptors={}))
        self.assertNotIn("Experimental", text)

    # A binding-facing export placed on a game-facing root is a member carved out of the root's audience, so the member carries the tag the reference filter hides it by.
    def test_a_placed_export_of_another_audience_tags_its_member(self) -> None:
        root = ffigen.Root(crate="buckminster-core", name="Gizmo", docs=(), audience="game", children=())
        export = dataclasses.replace(_experimental_next("Probe", placed=True), experimental=None, audience="binding")
        text = ffigen._emit_root_class(root, {("buckminster-core", "Gizmo"): root}, [], [export], {}, ffigen._Mirrors(structs={}, enums={}, descriptors={}))
        self.assertIn("    [global::Buckminster.Ffi.ApiAudience(global::Buckminster.Ffi.ApiAudiences.Binding)]\n    public uint Next()", text)
        self.assertNotIn("ApiAudience", ffigen._emit_root_class(root, {("buckminster-core", "Gizmo"): root}, [], [dataclasses.replace(export, audience="game")], {}, ffigen._Mirrors(structs={}, enums={}, descriptors={})))

    def test_a_feature_the_package_doesnt_declare_as_current_is_refused(self) -> None:
        for feature in ("Missing", "Old"):
            with self.subTest(feature=feature):
                with self.assertRaisesRegex(ffigen.GenError, f"experimental feature '{feature}' isn't one src/core/package.xml declares"):
                    ffigen._validate_experimental([_experimental_next(feature, placed=True)], self._DECLARED)

    def test_an_unplaced_experimental_export_is_refused(self) -> None:
        with self.assertRaisesRegex(ffigen.GenError, "placed on no root"):
            ffigen._validate_experimental([_experimental_next("Probe", placed=False)], self._DECLARED)


if __name__ == "__main__":
    unittest.main()

