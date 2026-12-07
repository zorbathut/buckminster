"""Unit tests for shaderset: shadermodes.xml and .shaderset parsing with their refusals, and the document's checks against reflection (hand-built stand-ins for shader-compile's output, shaped as it reports them)."""

import json
import os
import re
import unittest
from typing import Any

from lib import shaderreflect
from lib import shaderset

_ROOT = os.path.abspath(os.path.join(os.sep, "tree"))
_QUAD = os.path.join(_ROOT, "quad.hlsl")
_OTHER = os.path.join(_ROOT, "sub", "other.hlsl")
_SOURCES = (_QUAD, _OTHER)
_SET = os.path.join(_ROOT, "test.shaderset")


def _shader(attributes: str) -> str:
    return f"<shader {attributes}/>"


def _set_xml(*shaders: str) -> str:
    return f'<shaderset format="1">{"".join(shaders)}</shaderset>'


_PLAIN = 'vertex="quad.hlsl:vs_main" fragment="quad.hlsl:fs_main" blend="premultiplied" depth="none"'


def _parse(text: str, modes: tuple[str, ...] = ("lowdetail", "shadow")) -> shaderset.ShaderSet:
    return shaderset.parse_shaderset(text, _SET, "test.shaderset", modes, _SOURCES)


def _member(name: str, offset: int, size: int, type_text: str) -> dict[str, object]:
    return {"name": name, "offset": offset, "size": size, "type": type_text, "members": []}


def _resource(name: str, group: int, binding: int, kind: str, **fields: object) -> shaderreflect.Resource:
    body = {"name": name, "group": group, "binding": binding, "kind": kind, **fields}
    return shaderreflect.Resource(name, group, binding, kind, json.dumps(body, sort_keys=True))


_MATERIAL = _resource("Material", 0, 0, "uniform", size=16, members=[_member("tint", 0, 16, "vec4<f32>")])
_DRAW = _resource("Draw", 1, 0, "uniform", size=64, members=[_member("transform", 0, 64, "mat4x4<f32>")])
_IMAGE = _resource("image", 0, 16, "texture", sample_type="float", view_dimension="2d", multisampled=False)
_SAMPLER = _resource("imageSampler", 0, 32, "sampler", comparison=False)
_POSITION = shaderreflect.VertexInput("POSITION", 0, 0, "vec3<f32>")


def _module(resources: tuple[shaderreflect.Resource, ...] = (_MATERIAL, _DRAW, _IMAGE, _SAMPLER), inputs: tuple[shaderreflect.VertexInput, ...] = (_POSITION,), wgsl: str = "wgsl") -> shaderreflect.Compiled:
    return shaderreflect.Compiled(
        wgsl=wgsl,
        # Both stages use every resource: what the document's per-stage visibility reads.
        entry_points=(shaderreflect.EntryPoint("vs_main", "vertex", inputs=inputs, resources=tuple(sorted(resource.name for resource in resources))), shaderreflect.EntryPoint("fs_main", "fragment", resources=tuple(sorted(resource.name for resource in resources)))),
        resources=resources,
    )


def _display(path: str) -> str:
    return os.path.relpath(path, _ROOT).replace(os.sep, "/")


def _document(text: str, compiled: dict[shaderset.Unit, shaderreflect.Compiled]) -> Any:
    return json.loads(shaderset.build_document(_parse(text), ("lowdetail", "shadow"), compiled, _display))


class ParseModes(unittest.TestCase):
    def test_modes_parse_sorted(self) -> None:
        self.assertEqual(shaderset.parse_modes('<shadermodes format="1"><mode name="shadow"/><mode name="lowdetail"/></shadermodes>', "shadermodes.xml"), ("lowdetail", "shadow"))

    def test_refusals_name_what_is_wrong(self) -> None:
        cases = {
            "unknown element": ('<shadermodes format="1"><flag name="a"/></shadermodes>', "<flag>"),
            "unknown attribute": ('<shadermodes format="1"><mode name="a" priority="1"/></shadermodes>', "priority"),
            "bad name": ('<shadermodes format="1"><mode name="Low Detail"/></shadermodes>', "lowercase"),
            "duplicate": ('<shadermodes format="1"><mode name="a"/><mode name="a"/></shadermodes>', "twice"),
            "missing format": ('<shadermodes><mode name="a"/></shadermodes>', "format"),
        }
        for case, (text, fragment) in cases.items():
            with self.subTest(case=case):
                with self.assertRaises(shaderset.ShaderSetError) as raised:
                    shaderset.parse_modes(text, "shadermodes.xml")
                self.assertIn(fragment, str(raised.exception))
                self.assertIn("shadermodes.xml", str(raised.exception))


class ParseShaderSet(unittest.TestCase):
    def test_a_full_set_parses_with_resolved_stages_and_sorted_defines(self) -> None:
        parsed = _parse(_set_xml(
            _shader(_PLAIN),
            _shader('modes="shadow lowdetail" vertex="sub/other.hlsl:vs_main" vertex-defines="SKIN B=2" fragment="quad.hlsl:fs_main" fragment-defines="LOW" blend="none" depth="test-write"'),
        ))
        self.assertEqual(len(parsed.shaders), 2)
        detailed = parsed.shaders[1]
        self.assertEqual(detailed.modes, ("lowdetail", "shadow"))
        self.assertEqual(detailed.vertex, shaderset.Stage(source=_OTHER, entry="vs_main", defines=("B=2", "SKIN")))
        self.assertEqual(detailed.fragment.defines, ("LOW",))
        self.assertEqual((detailed.blend, detailed.depth), ("none", "test-write"))

    def test_refusals_name_what_is_wrong(self) -> None:
        cases = {
            "undeclared mode": (_set_xml(_shader('modes="shiny" ' + _PLAIN)), "shiny"),
            "same modes twice": (_set_xml(_shader('modes="shadow" ' + _PLAIN), _shader('modes="shadow" ' + _PLAIN)), "same modes"),
            "no modes twice": (_set_xml(_shader(_PLAIN), _shader(_PLAIN)), "same modes"),
            "mode listed twice": (_set_xml(_shader('modes="shadow shadow" ' + _PLAIN)), "twice"),
            "unknown attribute": (_set_xml(_shader('cull="back" ' + _PLAIN)), "cull"),
            "unknown element": ('<shaderset format="1"><pass/></shaderset>', "<pass>"),
            "stage without entry": (_set_xml(_shader('vertex="quad.hlsl" fragment="quad.hlsl:fs_main" blend="premultiplied" depth="none"')), "file.hlsl:entry_point"),
            "backslash path": (_set_xml(_shader('vertex="sub\\other.hlsl:vs_main" fragment="quad.hlsl:fs_main" blend="premultiplied" depth="none"')), "forward slashes"),
            "absolute path": (_set_xml(_shader(f'vertex="{_QUAD}:vs_main" fragment="quad.hlsl:fs_main" blend="premultiplied" depth="none"')), "forward slashes"),
            "stage file outside the tree": (_set_xml(_shader('vertex="../elsewhere.hlsl:vs_main" fragment="quad.hlsl:fs_main" blend="premultiplied" depth="none"')), "not a .hlsl source"),
            "bad define": (_set_xml(_shader('vertex-defines="2FAST" ' + _PLAIN)), "2FAST"),
            "define twice": (_set_xml(_shader('vertex-defines="A A=1" ' + _PLAIN)), "'A' twice"),
            "unknown blend": (_set_xml(_shader('vertex="quad.hlsl:vs_main" fragment="quad.hlsl:fs_main" blend="additive" depth="none"')), "additive"),
            "unknown depth": (_set_xml(_shader('vertex="quad.hlsl:vs_main" fragment="quad.hlsl:fs_main" blend="premultiplied" depth="always"')), "always"),
            "retired blend alpha": (_set_xml(_shader('vertex="quad.hlsl:vs_main" fragment="quad.hlsl:fs_main" blend="alpha" depth="none"')), "none, premultiplied, straight"),
            "missing blend": (_set_xml(_shader('vertex="quad.hlsl:vs_main" fragment="quad.hlsl:fs_main" depth="none"')), "'blend'"),
            "no shaders": (_set_xml(), "no shaders"),
        }
        for case, (text, fragment) in cases.items():
            with self.subTest(case=case):
                with self.assertRaises(shaderset.ShaderSetError) as raised:
                    _parse(text)
                self.assertIn(fragment, str(raised.exception))
                self.assertIn("test.shaderset", str(raised.exception))


class Document(unittest.TestCase):
    def test_modules_are_shared_per_file_and_defines(self) -> None:
        text = _set_xml(_shader(_PLAIN), _shader('modes="lowdetail" fragment-defines="LOW" vertex="quad.hlsl:vs_main" fragment="quad.hlsl:fs_main" blend="premultiplied" depth="none"'))
        document = _document(text, {(_QUAD, ()): _module(wgsl="plain"), (_QUAD, ("LOW",)): _module(wgsl="low")})
        self.assertEqual(document["modules"], ["plain", "low"])
        self.assertEqual([(shader["vertex"]["module"], shader["fragment"]["module"]) for shader in document["shaders"]], [(0, 0), (0, 1)])

    def test_the_document_carries_resources_inputs_and_render_state(self) -> None:
        document = _document(_set_xml(_shader('modes="shadow" ' + _PLAIN)), {(_QUAD, ()): _module()})
        self.assertEqual([(resource["name"], resource["visibility"]) for resource in document["resources"]], [("Material", ["fragment", "vertex"]), ("image", ["fragment", "vertex"]), ("imageSampler", ["fragment", "vertex"]), ("Draw", ["fragment", "vertex"])])
        self.assertEqual((document["name"], document["vocabulary"]), ("test.shaderset", ["lowdetail", "shadow"]))
        self.assertEqual(document["shaders"], [{
            "modes": ["shadow"],
            "blend": "premultiplied",
            "depth": "none",
            "vertex": {"module": 0, "entry": "vs_main"},
            "fragment": {"module": 0, "entry": "fs_main"},
            "inputs": [{"semantic": "POSITION", "index": 0, "location": 0, "type": "vec3<f32>"}],
            "resources": ["Draw", "Material", "image", "imageSampler"],
        }])

    def test_refusals_name_the_set_shader_and_what_is_wrong(self) -> None:
        low = _set_xml(_shader(_PLAIN), _shader('modes="lowdetail" fragment-defines="LOW" vertex="quad.hlsl:vs_main" fragment="quad.hlsl:fs_main" blend="premultiplied" depth="none"'))
        low_vertex = _set_xml(_shader(_PLAIN), _shader('modes="lowdetail" vertex-defines="LOW" vertex="quad.hlsl:vs_main" fragment="quad.hlsl:fs_main" blend="premultiplied" depth="none"'))
        retyped = _resource("Material", 0, 0, "uniform", size=16, members=[_member("tint", 0, 12, "vec3<f32>")])
        cases: dict[str, tuple[str, dict[shaderset.Unit, shaderreflect.Compiled], str]] = {
            "missing entry point": (_set_xml(_shader('vertex="quad.hlsl:vs_other" fragment="quad.hlsl:fs_main" blend="premultiplied" depth="none"')), {(_QUAD, ()): _module()}, "vs_other"),
            "entry point of the wrong stage": (_set_xml(_shader('vertex="quad.hlsl:fs_main" fragment="quad.hlsl:fs_main" blend="premultiplied" depth="none"')), {(_QUAD, ()): _module()}, "fragment entry point"),
            "a parameter differing between variants": (low, {(_QUAD, ()): _module(), (_QUAD, ("LOW",)): _module(resources=(retyped, _DRAW))}, "declared differently"),
            "an input type differing between variants": (low_vertex, {(_QUAD, ()): _module(), (_QUAD, ("LOW",)): _module(inputs=(shaderreflect.VertexInput("POSITION", 0, 0, "vec2<f32>"),))}, "POSITION0"),
            "two names on one binding": (low, {(_QUAD, ()): _module(), (_QUAD, ("LOW",)): _module(resources=(_resource("Params", 0, 0, "uniform", size=16, members=[]),))}, "both bind"),
            "parameters outside a cbuffer": (_set_xml(_shader(_PLAIN)), {(_QUAD, ()): _module(resources=(_resource("$Globals", 0, 1, "uniform", size=16, members=[]),))}, "outside any cbuffer"),
            "a third space": (_set_xml(_shader(_PLAIN)), {(_QUAD, ()): _module(resources=(_resource("Pass", 2, 0, "uniform", size=16, members=[]),))}, "space2"),
            "a storage buffer": (_set_xml(_shader(_PLAIN)), {(_QUAD, ()): _module(resources=(_resource("items", 0, 18, "storage", read_only=True),))}, "storage"),
            "a register overflowing its class": (_set_xml(_shader(_PLAIN)), {(_QUAD, ()): _module(resources=(_resource("image16", 0, 32, "texture", sample_type="float", view_dimension="2d", multisampled=False),))}, "outside the t registers"),
            "a non-2D texture": (_set_xml(_shader(_PLAIN)), {(_QUAD, ()): _module(resources=(_resource("cube", 0, 17, "texture", sample_type="float", view_dimension="cube", multisampled=False),))}, "cube"),
            "a depth texture": (_set_xml(_shader(_PLAIN)), {(_QUAD, ()): _module(resources=(_resource("shadowMap", 0, 17, "texture", sample_type="depth", view_dimension="2d", multisampled=False),))}, "depth"),
            "a comparison sampler": (_set_xml(_shader(_PLAIN)), {(_QUAD, ()): _module(resources=(_resource("shadowSampler", 0, 33, "sampler", comparison=True),))}, "comparison"),
            "a texture per draw": (_set_xml(_shader(_PLAIN)), {(_QUAD, ()): _module(resources=(_resource("drawImage", 1, 16, "texture", sample_type="float", view_dimension="2d", multisampled=False),))}, "space1"),
        }
        for case, (text, compiled, fragment) in cases.items():
            with self.subTest(case=case):
                with self.assertRaises(shaderset.ShaderSetError) as raised:
                    _document(text, compiled)
                self.assertIn(fragment, str(raised.exception))
                self.assertIn("test.shaderset: shader", str(raised.exception))

    def test_a_space_holds_one_cbuffer_across_the_whole_set(self) -> None:
        low = _set_xml(_shader(_PLAIN), _shader('modes="lowdetail" fragment-defines="LOW" vertex="quad.hlsl:vs_main" fragment="quad.hlsl:fs_main" blend="premultiplied" depth="none"'))
        other = _resource("MaterialLow", 0, 1, "uniform", size=16, members=[])
        both = _module(resources=(_MATERIAL, other))
        cases: dict[str, dict[shaderset.Unit, shaderreflect.Compiled]] = {
            "in one module": {(_QUAD, ()): both, (_QUAD, ("LOW",)): both},
            "across variants": {(_QUAD, ()): _module(resources=(_MATERIAL,)), (_QUAD, ("LOW",)): _module(resources=(other,))},
        }
        for case, compiled in cases.items():
            with self.subTest(case=case):
                with self.assertRaises(shaderset.ShaderSetError) as raised:
                    _document(low, compiled)
                for fragment in ["test.shaderset", "Material", "MaterialLow", "space0"]:
                    self.assertIn(fragment, str(raised.exception))


if __name__ == "__main__":
    unittest.main()


class VocabularyAgreesWithTheLoader(unittest.TestCase):
    # The RHL checks documents against its own copy of the render-state vocabularies (src/rhl/cs/ShaderSetDocument.cs), since C# can't import this module; this pins the two together.
    def test_blends_and_depths_match_the_rhl(self) -> None:
        source_path = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "src", "rhl", "cs", "ShaderSetDocument.cs")
        with open(source_path, encoding="utf-8") as handle:
            source = handle.read()
        for name, expected in (("Blends", shaderset.BLENDS), ("Depths", shaderset.DEPTHS)):
            match = re.search(rf"string\[\] {name} = \[([^\]]*)\];", source)
            self.assertIsNotNone(match, f"ShaderSetDocument.{name} not found")
            assert match is not None
            self.assertEqual(tuple(re.findall(r'"([^"]*)"', match.group(1))), expected)
