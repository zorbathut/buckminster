"""Unit tests for shadergen: tree discovery, naming and its refusals, the emitted C#, the stamp's invalidation, failure attribution (with DXC and naga faked; the real pipeline is covered end to end by the rll triangle golden test), and the naga lockstep against the wgpu-native pin."""

import contextlib
import io
import json
import os
import re
import tempfile
import unittest
from unittest import mock

from lib import dumpjson
from lib import shadergen
from lib import shaderreflect
from lib import util

_TRIANGLE = shaderreflect.Compiled(wgsl="@vertex fn vs_main() {}\n", entry_points=(shaderreflect.EntryPoint("vs_main", "vertex"), shaderreflect.EntryPoint("ps_main", "fragment")))


def _write(path: str, content: str) -> None:
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8") as handle:
        handle.write(content)


class _Fakes:
    """Fake DXC and naga runners recording their calls. DXC 'compiles' by writing the source's display name (plus `|` and its defines, when it has some) into the .spv, and naga answers per file from `outcomes` keyed by that text."""

    def __init__(self, outcomes: dict[str, shaderreflect.Compiled | str] | None = None, dxc_failures: dict[str, str] | None = None) -> None:
        self.outcomes = outcomes or {}
        self.dxc_failures = dxc_failures or {}
        self.dxc_calls: list[str] = []
        self.dxc_defines: list[tuple[str, tuple[str, ...]]] = []
        self.naga_calls = 0

    def dxc(self, tools: shadergen.ShaderTools, display_root: str, source_display: str, defines: tuple[str, ...], spv_path: str) -> tuple[int, str]:
        self.dxc_calls.append(source_display)
        self.dxc_defines.append((source_display, defines))
        if source_display in self.dxc_failures:
            return (1, self.dxc_failures[source_display])
        _write(spv_path, source_display + ("|" + " ".join(defines) if defines else ""))
        return (0, "")

    def naga(self, tools: shadergen.ShaderTools, spv_paths: list[str]) -> list[shaderreflect.Compiled | str]:
        self.naga_calls += 1
        results: list[shaderreflect.Compiled | str] = []
        for path in spv_paths:
            with open(path, encoding="utf-8") as handle:
                results.append(self.outcomes.get(handle.read(), _TRIANGLE))
        return results


class _Fixture:
    def __init__(self, directory: str) -> None:
        self.engine = os.path.join(directory, "engine")
        _write(os.path.join(self.engine, "src", "shader-compile", "Cargo.toml"), "[package]\n")
        _write(os.path.join(self.engine, "src", "shader-compile", "rust", "main.rs"), "fn main() {}\n")
        self.dxc = os.path.join(directory, "dxc")
        _write(self.dxc, "fake dxc")
        self.tools = shadergen.ShaderTools(cargo="cargo", dxc=self.dxc, engine_root=self.engine)
        self.project = os.path.join(directory, "game")

    def tree(self) -> shadergen.ShaderTree:
        return shadergen.project_tree(self.project, ".buckminster", "content", "Test.Game")

    def build(self, fakes: _Fakes) -> bool:
        return shadergen.build_tree(self.tree(), self.tools, fakes.dxc, fakes.naga)


class DiscoveryTests(unittest.TestCase):
    def test_engine_trees_are_module_tests_hlsl_dirs_feeding_tests_cs(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            _write(os.path.join(directory, "src", "testrender", "tests", "hlsl", "sub", "test-tri.hlsl"), "")
            _write(os.path.join(directory, "src", "testrender", "tests", "hlsl", "common.hlsli"), "")
            trees = shadergen.discover_engine(directory)
            self.assertEqual(len(trees), 1)
            tree = trees[0]
            self.assertEqual([os.path.basename(path) for path in tree.sources], ["test-tri.hlsl"])
            self.assertEqual([os.path.basename(path) for path in tree.includes], ["common.hlsli"])
            self.assertEqual(tree.out_dir, os.path.join(directory, "src", "testrender", "tests", "cs", "Generated.Shaders"))
            self.assertEqual(tree.namespace, "Buckminster.Tests")

    def test_module_hlsl_dir_feeds_its_library_in_the_library_namespace(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            _write(os.path.join(directory, "src", "testrender", "hlsl", "lib.hlsl"), "")
            _write(os.path.join(directory, "src", "testrender", "cs", "Buckminster.TestRender.csproj"), "")
            _write(os.path.join(directory, "src", "testrender", "tests", "hlsl", "t.hlsl"), "")
            trees = shadergen.discover_engine(directory)
            self.assertEqual([tree.out_dir for tree in trees], [os.path.join(directory, "src", "testrender", "cs", "Generated.Shaders"), os.path.join(directory, "src", "testrender", "tests", "cs", "Generated.Shaders")])
            self.assertEqual([os.path.basename(path) for path in trees[0].sources], ["lib.hlsl"])
            self.assertEqual(trees[0].namespace, "Buckminster.TestRender")
            self.assertNotEqual(trees[0].work_dir, trees[1].work_dir)

    def test_library_and_test_trees_are_discovered_apart(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            _write(os.path.join(directory, "src", "testrender", "hlsl", "lib.hlsl"), "")
            _write(os.path.join(directory, "src", "testrender", "cs", "Buckminster.TestRender.csproj"), "")
            _write(os.path.join(directory, "src", "testrender", "tests", "hlsl", "t.hlsl"), "")
            self.assertEqual([tree.out_dir for tree in shadergen.discover_engine_libraries(directory)], [os.path.join(directory, "src", "testrender", "cs", "Generated.Shaders")])
            self.assertEqual([tree.out_dir for tree in shadergen.discover_engine_tests(directory)], [os.path.join(directory, "src", "testrender", "tests", "cs", "Generated.Shaders")])

    def test_module_hlsl_dir_without_a_single_library_is_refused(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            _write(os.path.join(directory, "src", "testrender", "hlsl", "lib.hlsl"), "")
            with self.assertRaisesRegex(shadergen.ShaderError, "exactly one .csproj"):
                shadergen.discover_engine(directory)

    def test_project_tree_skips_tests_generated_content_and_build_dirs(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            for relative in ["a.hlsl", "shaders/b.hlsl", "tests/Unit/c.hlsl", ".buckminster/d.hlsl", "bin/e.hlsl", "shaders/obj/f.hlsl", "shaders/g.hlsli", "content/h.hlsl", "content/i.shaderset"]:
                _write(os.path.join(directory, relative), "")
            tree = shadergen.project_tree(directory, ".buckminster", "content", "Test.Game")
            self.assertEqual([os.path.relpath(path, directory) for path in tree.sources], ["a.hlsl", os.path.join("shaders", "b.hlsl")])
            self.assertEqual([os.path.relpath(path, directory) for path in tree.includes], [os.path.join("shaders", "g.hlsli")])
            self.assertEqual(tree.out_dir, os.path.join(directory, ".buckminster", "shaders"))


class NamingTests(unittest.TestCase):
    def test_class_names_are_category_first_pascal_case(self) -> None:
        self.assertEqual(shadergen.class_name("/x/test-triangle.hlsl"), "ShaderTestTriangle")
        self.assertEqual(shadergen.class_name("/x/blur_h.hlsl"), "ShaderBlurH")

    def test_stem_starting_with_a_digit_is_refused(self) -> None:
        with self.assertRaisesRegex(shadergen.ShaderError, "must start with a letter"):
            shadergen.class_name("/x/2d.hlsl")

    def test_sources_colliding_on_a_class_name_are_refused_naming_both(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            _write(os.path.join(directory, "a-b.hlsl"), "")
            _write(os.path.join(directory, "sub", "a_b.hlsl"), "")
            tree = shadergen.project_tree(directory, ".buckminster", "content", "Test.Game")
            with self.assertRaises(shadergen.ShaderError) as raised:
                shadergen.class_names(tree, tree.sources)
            for part in ["sub/a_b.hlsl", "a-b.hlsl", "ShaderAB"]:
                self.assertIn(part, str(raised.exception))


class EmitTests(unittest.TestCase):
    def test_class_holds_the_wgsl_and_one_sorted_constant_per_entry_point(self) -> None:
        text = shadergen.emit_class("Test.Game", "ShaderTri", "tri.hlsl", shaderreflect.Compiled(wgsl='say "hi"\n', entry_points=_TRIANGLE.entry_points))
        self.assertIn("namespace Test.Game;", text)
        self.assertIn("internal static class ShaderTri", text)
        # Verbatim string with doubled quotes round-trips WGSL text exactly.
        self.assertIn('public const string Wgsl = @"say ""hi""\n";', text)
        self.assertLess(text.index('PsMain = "ps_main"'), text.index('VsMain = "vs_main"'))

    def test_entry_point_colliding_with_wgsl_is_refused(self) -> None:
        compiled = shaderreflect.Compiled(wgsl="", entry_points=(shaderreflect.EntryPoint("wgsl", "vertex"),))
        with self.assertRaisesRegex(shadergen.ShaderError, "collides with the Wgsl constant"):
            shadergen.emit_class("Test.Game", "ShaderTri", "tri.hlsl", compiled)

    def test_entry_points_colliding_with_each_other_are_refused(self) -> None:
        compiled = shaderreflect.Compiled(wgsl="", entry_points=(shaderreflect.EntryPoint("vs_main", "vertex"), shaderreflect.EntryPoint("vsMain", "vertex")))
        with self.assertRaisesRegex(shadergen.ShaderError, "collides with entry point 'vs_main'"):
            shadergen.emit_class("Test.Game", "ShaderTri", "tri.hlsl", compiled)


class BuildTests(unittest.TestCase):
    def test_build_writes_classes_and_stamp_then_skips_until_an_input_changes(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            fixture = _Fixture(directory)
            _write(os.path.join(fixture.project, "tri.hlsl"), "v1")
            _write(os.path.join(fixture.project, "common.hlsli"), "i1")
            fakes = _Fakes()
            self.assertTrue(fixture.build(fakes))
            out = os.path.join(fixture.project, ".buckminster", "shaders")
            self.assertEqual(sorted(os.listdir(out)), ["ShaderTri.g.cs", shadergen.STAMP_FILE])
            self.assertFalse(fixture.build(fakes), "an unchanged tree must not rebuild")
            self.assertEqual(fakes.dxc_calls, ["tri.hlsl"])
            changes = [
                ("a source", lambda: _write(os.path.join(fixture.project, "tri.hlsl"), "v2")),
                ("an include", lambda: _write(os.path.join(fixture.project, "common.hlsli"), "i2")),
                ("the naga tool's source", lambda: _write(os.path.join(fixture.engine, "src", "shader-compile", "rust", "main.rs"), "fn main() { }\n")),
                ("a deleted output", lambda: os.remove(os.path.join(out, "ShaderTri.g.cs"))),
            ]
            for what, change in changes:
                change()
                self.assertTrue(fixture.build(fakes), f"changing {what} must rebuild")
            with mock.patch.object(shadergen, "DXC_FLAGS", [*shadergen.DXC_FLAGS, "-O0"]):
                self.assertTrue(fixture.build(fakes), "changing the DXC flags must rebuild")

    def test_a_removed_source_drops_its_class(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            fixture = _Fixture(directory)
            _write(os.path.join(fixture.project, "a.hlsl"), "")
            _write(os.path.join(fixture.project, "b.hlsl"), "")
            fixture.build(_Fakes())
            os.remove(os.path.join(fixture.project, "b.hlsl"))
            fixture.build(_Fakes())
            self.assertEqual(sorted(os.listdir(os.path.join(fixture.project, ".buckminster", "shaders"))), ["ShaderA.g.cs", shadergen.STAMP_FILE])

    def test_dxc_failures_pass_through_verbatim_for_every_failing_file(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            fixture = _Fixture(directory)
            _write(os.path.join(fixture.project, "a.hlsl"), "")
            _write(os.path.join(fixture.project, "b.hlsl"), "")
            fakes = _Fakes(dxc_failures={"a.hlsl": "a.hlsl:2:5: error: one", "b.hlsl": "b.hlsl:7:1: error: two"})
            with self.assertRaises(shadergen.ShaderError) as raised:
                fixture.build(fakes)
            self.assertIn("a.hlsl:2:5: error: one", str(raised.exception))
            self.assertIn("b.hlsl:7:1: error: two", str(raised.exception))
            self.assertEqual(fakes.naga_calls, 0)
            self.assertFalse(os.path.exists(os.path.join(fixture.project, ".buckminster", "shaders", shadergen.STAMP_FILE)), "a failed build must not stamp")

    def test_naga_failure_names_the_hlsl_file_as_a_toolchain_gap(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            fixture = _Fixture(directory)
            _write(os.path.join(fixture.project, "shaders", "tri.hlsl"), "")
            with self.assertRaisesRegex(shadergen.ShaderError, r"shaders/tri\.hlsl: DXC compiled this file.*toolchain gap.*unsupported thing"):
                fixture.build(_Fakes(outcomes={"shaders/tri.hlsl": "unsupported thing"}))

    def test_a_file_without_entry_points_is_refused(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            fixture = _Fixture(directory)
            _write(os.path.join(fixture.project, "tri.hlsl"), "")
            with self.assertRaisesRegex(shadergen.ShaderError, r"tri\.hlsl: declares no entry points"):
                fixture.build(_Fakes(outcomes={"tri.hlsl": shaderreflect.Compiled(wgsl="", entry_points=())}))

    def test_a_warning_names_its_file_and_leaves_the_build_standing(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            fixture = _Fixture(directory)
            _write(os.path.join(fixture.project, "shaders", "tri.hlsl"), "")
            warned = shaderreflect.Compiled(wgsl=_TRIANGLE.wgsl, entry_points=_TRIANGLE.entry_points, warnings=("a probe warning",))
            with contextlib.redirect_stdout(io.StringIO()) as out:
                self.assertTrue(fixture.build(_Fakes(outcomes={"shaders/tri.hlsl": warned})))
            self.assertIn("warning: shaders/tri.hlsl: a probe warning", out.getvalue())
            self.assertTrue(os.path.isfile(os.path.join(fixture.project, ".buckminster", "shaders", "ShaderTri.g.cs")))

    def test_entry_point_constants_come_from_nagas_output(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            fixture = _Fixture(directory)
            _write(os.path.join(fixture.project, "tri.hlsl"), "")
            renamed = shaderreflect.Compiled(wgsl="", entry_points=(shaderreflect.EntryPoint("main_1", "vertex"),))
            fixture.build(_Fakes(outcomes={"tri.hlsl": renamed}))
            with open(os.path.join(fixture.project, ".buckminster", "shaders", "ShaderTri.g.cs"), encoding="utf-8") as handle:
                self.assertIn('Main1 = "main_1"', handle.read())


_SET = '<shaderset format="2"><shader><vertex><file>tri.hlsl</file><entry>vs_main</entry></vertex><fragment><file>tri.hlsl</file><entry>ps_main</entry></fragment><blend>none</blend><depth>none</depth></shader><shader><modes><li>low</li></modes><vertex><file>tri.hlsl</file><entry>vs_main</entry></vertex><fragment><file>tri.hlsl</file><entry>ps_main</entry><defines><LOW/></defines></fragment><blend>none</blend><depth>none</depth></shader></shaderset>'
_MODES = '<shadermodes format="2"><li>low</li></shadermodes>'


class StampTests(unittest.TestCase):
    def test_tool_input_labels_never_climb_out_of_their_root(self) -> None:
        # The emitter's own modules don't live under a fake engine root, which may even sit on another drive (a CI runner's checkout on D:, temp on C:), so no label may be a path out of one.
        with tempfile.TemporaryDirectory() as directory:
            fixture = _Fixture(directory)
            labels = [label for label, _ in shadergen.tool_inputs(fixture.tools.engine_root)]
        self.assertIn(os.path.join("src", "shader-compile", "Cargo.toml"), labels)
        self.assertIn("shadergen.py", labels)
        for label in labels:
            self.assertFalse(label.startswith(".."), label)
            self.assertFalse(os.path.isabs(label), label)


class ShaderSetBuildTests(unittest.TestCase):
    def _fixture(self, directory: str) -> _Fixture:
        fixture = _Fixture(directory)
        _write(os.path.join(fixture.project, "tri.hlsl"), "")
        _write(os.path.join(fixture.project, "plain.hlsl"), "")
        _write(os.path.join(fixture.project, "tri.shaderset"), _SET)
        _write(os.path.join(fixture.project, "shadermodes.xml"), _MODES)
        return fixture

    def test_a_set_compiles_each_file_and_defines_once_and_replaces_the_files_own_class(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            fixture = self._fixture(directory)
            fakes = _Fakes()
            fixture.build(fakes)
            self.assertEqual(sorted(fakes.dxc_defines), [("plain.hlsl", ()), ("tri.hlsl", ()), ("tri.hlsl", ("LOW",))])
            out = os.path.join(fixture.project, ".buckminster", "shaders")
            self.assertEqual(sorted(os.listdir(out)), ["ShaderModes.g.cs", "ShaderPlain.g.cs", "ShaderSetTri.g.cs", shadergen.STAMP_FILE])
            with open(os.path.join(out, "ShaderSetTri.g.cs"), encoding="utf-8") as handle:
                text = handle.read()
            self.assertIn("internal static class ShaderSetTri", text)
            self.assertIn("public const string Document = @\"", text)

    def test_editing_a_set_or_the_modes_rebuilds(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            fixture = self._fixture(directory)
            fakes = _Fakes()
            fixture.build(fakes)
            self.assertFalse(fixture.build(fakes))
            _write(os.path.join(fixture.project, "tri.shaderset"), _SET.replace("<blend>none</blend><depth>none</depth></shader></shaderset>", "<blend>straight</blend><depth>none</depth></shader></shaderset>"))
            self.assertTrue(fixture.build(fakes), "editing a shader set must rebuild")
            _write(os.path.join(fixture.project, "shadermodes.xml"), _MODES.replace("</shadermodes>", "<li>shadow</li></shadermodes>"))
            self.assertTrue(fixture.build(fakes), "editing shadermodes.xml must rebuild")

    def test_set_errors_are_shader_errors_naming_the_set(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            fixture = self._fixture(directory)
            os.remove(os.path.join(fixture.project, "shadermodes.xml"))
            with self.assertRaisesRegex(shadergen.ShaderError, r"tri\.shaderset: shader 2 uses mode 'low'"):
                fixture.build(_Fakes())

    def test_a_nested_modes_file_is_refused(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            fixture = self._fixture(directory)
            _write(os.path.join(fixture.project, "sub", "shadermodes.xml"), _MODES)
            with self.assertRaisesRegex(shadergen.ShaderError, "lives at its root"):
                fixture.tree()

    def test_a_naga_failure_names_the_defines(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            fixture = self._fixture(directory)
            with self.assertRaisesRegex(shadergen.ShaderError, r"tri\.hlsl \(with LOW\): DXC compiled this file"):
                fixture.build(_Fakes(outcomes={"tri.hlsl|LOW": "unsupported thing"}))


_DOCUMENT = json.dumps({
    "name": "quad.shaderset",
    "vocabulary": [],
    "modules": ["wgsl"],
    "resources": [
        {"name": "Material", "group": 0, "binding": 0, "kind": "uniform", "size": 32, "visibility": ["fragment"], "members": [
            {"name": "tint", "offset": 0, "size": 16, "type": "vec4<f32>", "members": []},
            {"name": "weights", "offset": 16, "size": 16, "type": "vec4<i32>", "members": []},
        ]},
        {"name": "image", "group": 0, "binding": 16, "kind": "texture", "sample_type": "float", "view_dimension": "2d", "multisampled": False, "visibility": ["fragment"]},
        {"name": "Draw", "group": 1, "binding": 0, "kind": "uniform", "size": 80, "visibility": ["vertex"], "members": [
            {"name": "transform", "offset": 0, "size": 64, "type": "mat4x4<f32>", "members": []},
            {"name": "drawTint", "offset": 64, "size": 16, "type": "vec4<f32>", "members": []},
        ]},
    ],
    "shaders": [],
})


class SetEmitTests(unittest.TestCase):
    def test_typed_setters_and_the_draw_struct_follow_the_reflection(self) -> None:
        text = shadergen.emit_set_class("Test.Game", "ShaderSetQuad", "quad.shaderset", _DOCUMENT)
        self.assertIn('public void SetTint(global::System.Numerics.Vector4 value)', text)
        self.assertIn('Untyped.Set("tint", value);', text)
        self.assertIn('public void SetImage(global::Buckminster.Rhl.Texture value)', text)
        self.assertNotIn("SetWeights", text, "a material member type without a C# counterpart gets no typed setter")
        self.assertIn("weights", text, "the class says which members have no typed setter")
        self.assertIn("LayoutKind.Explicit, Size = 80", text)
        self.assertLess(text.index("FieldOffset(0)"), text.index("public global::System.Numerics.Matrix4x4 Transform;"))
        self.assertLess(text.index("FieldOffset(64)"), text.index("public global::System.Numerics.Vector4 DrawTint;"))

    def test_a_per_draw_member_without_a_csharp_type_is_refused(self) -> None:
        document = json.loads(_DOCUMENT)
        document["resources"][2]["members"].append({"name": "flags", "offset": 80, "size": 16, "type": "vec4<u32>", "members": []})
        with self.assertRaisesRegex(shadergen.ShaderError, "flags"):
            shadergen.emit_set_class("Test.Game", "ShaderSetQuad", "quad.shaderset", json.dumps(document))

    def test_a_member_named_like_a_generated_or_inherited_member_is_refused(self) -> None:
        for name in ["untyped", "toString"]:
            with self.subTest(name=name):
                document = json.loads(_DOCUMENT)
                document["resources"][1]["name"] = name
                with self.assertRaisesRegex(shadergen.ShaderError, name):
                    shadergen.emit_set_class("Test.Game", "ShaderSetQuad", "quad.shaderset", json.dumps(document))

    def test_members_colliding_on_a_csharp_name_are_refused(self) -> None:
        document = json.loads(_DOCUMENT)
        document["resources"][0]["members"].append({"name": "Tint", "offset": 32, "size": 16, "type": "vec4<f32>", "members": []})
        with self.assertRaisesRegex(shadergen.ShaderError, "Tint"):
            shadergen.emit_set_class("Test.Game", "ShaderSetQuad", "quad.shaderset", json.dumps(document))

    def test_modes_become_constants(self) -> None:
        text = shadergen.emit_modes_class("Test.Game", "shadermodes.xml", ("low_detail", "shadow"))
        self.assertIn('public const string LowDetail = "low_detail";', text)
        self.assertIn('public const string Shadow = "shadow";', text)
        with self.assertRaisesRegex(shadergen.ShaderError, "x1"):
            shadergen.emit_modes_class("Test.Game", "shadermodes.xml", ("x1", "x_1"))

    def test_a_source_named_like_the_modes_class_is_refused(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            _write(os.path.join(directory, "modes.hlsl"), "")
            _write(os.path.join(directory, "shadermodes.xml"), _MODES)
            tree = shadergen.project_tree(directory, ".buckminster", "content", "Test.Game")
            with self.assertRaisesRegex(shadergen.ShaderError, "ShaderModes"):
                shadergen.class_names(tree, tree.sources)


class NagaOutputTests(unittest.TestCase):
    def test_outcomes_parse_in_order(self) -> None:
        outcomes = shaderreflect.parse_naga_output('{"outcomes": [{"wgsl": "w", "entry_points": [{"name": "vs", "stage": "vertex", "inputs": [{"semantic": "POSITION", "index": 0, "location": 0, "type": "vec3<f32>"}], "resources": ["Draw"]}], "resources": [{"name": "Draw", "group": 1, "binding": 0, "kind": "uniform", "size": 16, "members": []}], "warnings": ["careful"]}, {"error": "bad"}]}', 2)
        entry = shaderreflect.EntryPoint("vs", "vertex", inputs=(shaderreflect.VertexInput("POSITION", 0, 0, "vec3<f32>"),), resources=("Draw",))
        resource = shaderreflect.Resource("Draw", 1, 0, "uniform", '{"binding": 0, "group": 1, "kind": "uniform", "members": [], "name": "Draw", "size": 16}')
        self.assertEqual(outcomes, [shaderreflect.Compiled(wgsl="w", entry_points=(entry,), resources=(resource,), warnings=("careful",)), "bad"])

    def test_a_count_mismatch_is_loud(self) -> None:
        with self.assertRaisesRegex(dumpjson.SchemaError, "1 outcomes for 2 inputs"):
            shaderreflect.parse_naga_output('{"outcomes": [{"error": "x"}]}', 2)


class NagaLockstepTests(unittest.TestCase):
    """The shader build's naga must be the one inside the wgpu-native pin, so the WGSL it writes parses in the provider (src/webgpu-sys/vendor/VERSION.txt has the bump steps)."""

    def test_shader_compile_pins_the_naga_the_wgpu_native_pin_embeds(self) -> None:
        src = os.path.join(util.repo_root(), "src")
        with open(os.path.join(src, "webgpu-sys", "wgpu-native-naga-version"), encoding="utf-8") as handle:
            expected = handle.read().strip()
        with open(os.path.join(src, "shader-compile", "Cargo.toml"), encoding="utf-8") as handle:
            pinned = re.search(r'^naga = \{ version = "=([^"]+)"', handle.read(), re.MULTILINE)
        self.assertIsNotNone(pinned, "src/shader-compile/Cargo.toml must pin naga exactly (version = \"=x.y.z\")")
        assert pinned is not None
        self.assertEqual(pinned.group(1), expected, "src/shader-compile's naga pin disagrees with src/webgpu-sys/wgpu-native-naga-version")
        with open(os.path.join(src, "Cargo.lock"), encoding="utf-8") as handle:
            locked = re.findall(r'^name = "naga"\nversion = "([^"]+)"', handle.read(), re.MULTILINE)
        self.assertEqual(locked, [expected], "Cargo.lock must resolve exactly one naga, the wgpu-native pin's")


if __name__ == "__main__":
    unittest.main()
