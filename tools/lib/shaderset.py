"""Shader sets: a `.shaderset` file lists the shaders one kind of material chooses among by render mode, each a vertex and a fragment stage (an HLSL file's entry point, compiled with that stage's defines) plus the modes it serves and its render state. A tree's `shadermodes.xml` declares the modes its sets may use, so a misspelled mode fails the build. shadergen compiles every (file, defines) pair a tree's sets name once, and this module checks the set against what shader-compile reflected and writes its document: the WGSL modules, the resources with their layout and the stages that use them, and each shader's stages, inputs, modes and render state, which the RHL reads at runtime (ARCHITECTURE.md "Shaders")."""

import json
import os
import re
from collections.abc import Callable
from dataclasses import dataclass

from lib import shaderreflect
from lib import strictxml

SHADERSET_FORMAT = "1"
MODES_FORMAT = "1"
MODES_FILE = "shadermodes.xml"
SHADERSET_SUFFIX = ".shaderset"
BLENDS = ("none", "premultiplied", "straight")
DEPTHS = ("none", "test", "test-write")

_MODE_NAME = re.compile(r"[a-z][a-z0-9_]*")
_DEFINE = re.compile(r"([A-Za-z_][A-Za-z0-9_]*)(=\S+)?")
_STAGE = re.compile(r"(.+):([A-Za-z_][A-Za-z0-9_]*)")

# The RHL's binding convention: a register space is a parameter frequency, and a set takes these kinds of resource, each in its register class's range of bindings (shaderreflect.REGISTER_SHIFTS).
_GROUP_MATERIAL = 0
_GROUP_DRAW = 1
_KIND_REGISTER = {"uniform": "b", "texture": "t", "sampler": "s"}


# A DXC compilation: an HLSL source (absolute) and the defines it is compiled with.
Unit = tuple[str, tuple[str, ...]]


class ShaderSetError(Exception):
    """A shader set or modes file that is malformed or disagrees with its shaders; the message is complete and names the file."""


@dataclass(frozen=True)
class Stage:
    # Absolute path of the .hlsl source.
    source: str
    entry: str
    # NAME or NAME=VALUE, sorted by name.
    defines: tuple[str, ...]

    def unit(self) -> Unit:
        """The DXC compilation this stage comes from, shared by every stage naming the same file and defines."""
        return (self.source, self.defines)


@dataclass(frozen=True)
class Shader:
    # Sorted.
    modes: tuple[str, ...]
    vertex: Stage
    fragment: Stage
    blend: str
    depth: str

    def stages(self) -> tuple[tuple[str, Stage], ...]:
        """Each stage with the naga stage name its entry point must have."""
        return (("vertex", self.vertex), ("fragment", self.fragment))

    def label(self, position: int) -> str:
        return f"shader {position} (modes: {' '.join(self.modes) or 'none'})"


@dataclass(frozen=True)
class ShaderSet:
    path: str
    shaders: tuple[Shader, ...]

    def units(self) -> set[Unit]:
        """The DXC compilations the set's stages come from."""
        return {stage.unit() for shader in self.shaders for _, stage in shader.stages()}


def parse_modes(text: str, source: str) -> tuple[str, ...]:
    """The modes a shadermodes.xml declares, sorted."""
    reader = strictxml.Reader(source, ShaderSetError)
    root = reader.parse(text, "shadermodes")
    reader.refuse_unknown_attributes(root, {"format"})
    reader.refuse_text(root)
    reader.require_format(root, MODES_FORMAT)
    modes: list[str] = []
    for child in root:
        if child.tag != "mode":
            raise reader.fail(f"unknown element <{child.tag}> (known: <mode>)")
        reader.refuse_unknown_attributes(child, {"name"})
        reader.refuse_text(child)
        reader.refuse_children(child)
        name = reader.required_attribute(child, "name")
        if not _MODE_NAME.fullmatch(name):
            raise reader.fail(f"mode '{name}' must be lowercase letters, digits and underscores, starting with a letter")
        if name in modes:
            raise reader.fail(f"mode '{name}' is declared twice")
        modes.append(name)
    return tuple(sorted(modes))


def _defines(reader: strictxml.Reader, text: str | None, what: str) -> tuple[str, ...]:
    defines: dict[str, str] = {}
    for define in (text or "").split():
        match = _DEFINE.fullmatch(define)
        if match is None:
            raise reader.fail(f"{what} '{define}' must be NAME or NAME=VALUE")
        if match.group(1) in defines:
            raise reader.fail(f"{what} defines '{match.group(1)}' twice")
        defines[match.group(1)] = define
    return tuple(defines[name] for name in sorted(defines))


def _stage(reader: strictxml.Reader, element_text: str, defines_text: str | None, attribute: str, set_dir: str, sources: tuple[str, ...]) -> Stage:
    match = _STAGE.fullmatch(element_text)
    if match is None:
        raise reader.fail(f"{attribute}=\"{element_text}\" must be file.hlsl:entry_point")
    # One spelling on every OS: a backslash is a separator only on Windows, and an absolute path ties the file to one machine.
    relative = match.group(1)
    if "\\" in relative or os.path.isabs(relative) or relative.startswith("/"):
        raise reader.fail(f"{attribute}=\"{element_text}\": write the file as a path relative to the shader set, with forward slashes")
    source = os.path.normpath(os.path.join(set_dir, relative))
    if source not in sources:
        raise reader.fail(f"{attribute}=\"{element_text}\" names {relative}, which is not a .hlsl source of this shader tree (paths are case-sensitive)")
    return Stage(source=source, entry=match.group(2), defines=_defines(reader, defines_text, f"{attribute}-defines"))


def parse_shaderset(text: str, path: str, source_display: str, modes: tuple[str, ...], sources: tuple[str, ...]) -> ShaderSet:
    """The shaders of the .shaderset at `path` (absolute), with stage files resolved against its directory and checked against `sources` (absolute, normalized), and modes against `modes`."""
    reader = strictxml.Reader(source_display, ShaderSetError)
    root = reader.parse(text, "shaderset")
    reader.refuse_unknown_attributes(root, {"format"})
    reader.refuse_text(root)
    reader.require_format(root, SHADERSET_FORMAT)
    set_dir = os.path.dirname(path)
    shaders: list[Shader] = []
    for position, child in enumerate(root, start=1):
        if child.tag != "shader":
            raise reader.fail(f"unknown element <{child.tag}> (known: <shader>)")
        reader.refuse_unknown_attributes(child, {"modes", "vertex", "vertex-defines", "fragment", "fragment-defines", "blend", "depth"})
        reader.refuse_text(child)
        reader.refuse_children(child)
        shader_modes = (child.get("modes") or "").split()
        for mode in shader_modes:
            if mode not in modes:
                raise reader.fail(f"shader {position} uses mode '{mode}', which {MODES_FILE} doesn't declare (declared: {', '.join(modes) or 'none'})")
        if len(set(shader_modes)) != len(shader_modes):
            raise reader.fail(f"shader {position} lists a mode twice")
        blend = reader.required_attribute(child, "blend")
        if blend not in BLENDS:
            raise reader.fail(f"shader {position}: blend \"{blend}\" is not one of {', '.join(BLENDS)}")
        depth = reader.required_attribute(child, "depth")
        if depth not in DEPTHS:
            raise reader.fail(f"shader {position}: depth \"{depth}\" is not one of {', '.join(DEPTHS)}")
        shader = Shader(
            modes=tuple(sorted(shader_modes)),
            vertex=_stage(reader, reader.required_attribute(child, "vertex"), child.get("vertex-defines"), "vertex", set_dir, sources),
            fragment=_stage(reader, reader.required_attribute(child, "fragment"), child.get("fragment-defines"), "fragment", set_dir, sources),
            blend=blend,
            depth=depth,
        )
        # Selection picks the shader whose modes best fit a request, so two with the same modes could never be told apart.
        for other_position, other in enumerate(shaders, start=1):
            if other.modes == shader.modes:
                raise reader.fail(f"shaders {other_position} and {position} have the same modes ({' '.join(shader.modes) or 'none'}), so mode selection could never choose between them")
        shaders.append(shader)
    if not shaders:
        raise reader.fail("declares no shaders")
    return ShaderSet(path=path, shaders=tuple(shaders))


def _check_resource(fail: Callable[[str], Exception], resource: shaderreflect.Resource, where: str) -> None:
    """The RHL's binding convention, which plain shaders (and the RLL) don't follow."""
    if resource.name == "$Globals":
        raise fail(f"{where} declares parameters outside any cbuffer; put them in a cbuffer with a register, register(b0, space0) for material parameters")
    if resource.group not in (_GROUP_MATERIAL, _GROUP_DRAW):
        raise fail(f"'{resource.name}' ({where}) is in space{resource.group}; shader sets use space0 (material) and space1 (per-draw)")
    if resource.kind not in _KIND_REGISTER:
        raise fail(f"'{resource.name}' ({where}) is a {resource.kind}; shader sets take cbuffers, textures and samplers")
    register = _KIND_REGISTER[resource.kind]
    base = shaderreflect.REGISTER_SHIFTS[register]
    if not base <= resource.binding < base + shaderreflect.REGISTERS_PER_CLASS:
        last = shaderreflect.REGISTERS_PER_CLASS - 1
        raise fail(f"'{resource.name}' ({where}) is a {resource.kind} at binding {resource.binding}, outside the {register} registers' bindings ({base}-{base + last}); a register past {register}{last} overflows into the next class")
    if resource.group == _GROUP_DRAW and resource.kind != "uniform":
        raise fail(f"'{resource.name}' ({where}) is a {resource.kind} in space1, which holds per-draw parameters, a cbuffer only; textures and samplers belong to the material, in space0")
    # What the RHL can bind so far; the RHL refuses the rest at load too, but the build says so first.
    body = json.loads(resource.body)
    if resource.kind == "texture" and (body.get("view_dimension") != "2d" or body.get("multisampled") or body.get("sample_type") != "float"):
        raise fail(f"'{resource.name}' ({where}) is a {body.get('view_dimension')} {'multisampled ' if body.get('multisampled') else ''}texture of {body.get('sample_type')} samples; shader sets take single-sampled 2D textures of float samples so far")
    if resource.kind == "sampler" and body.get("comparison"):
        raise fail(f"'{resource.name}' ({where}) is a comparison sampler, which shader sets don't take yet")


def build_document(shader_set: ShaderSet, modes: tuple[str, ...], compiled: dict[Unit, shaderreflect.Compiled], display: Callable[[str], str]) -> str:
    """The set's document as JSON, after checking the set against its compiled stages: entry points exist with the right stage, resources follow the RHL's binding convention and agree wherever they are declared, each space holds one cbuffer across the set, and a vertex input semantic has one type across the set.

    The document names the set (its display path, for the RHL's messages) and carries the tree's mode vocabulary, so the RHL can refuse a request naming a mode the tree never declared. The resources are every one the set's modules declare (the material layout is the set's, whichever shader is chosen), each with the stages that use it; a shader's own `resources` are those its two entry points use."""
    set_display = display(shader_set.path)
    units = sorted(shader_set.units(), key=lambda unit: (display(unit[0]), unit[1]))
    module_index = {unit: index for index, unit in enumerate(units)}
    resources: dict[str, tuple[shaderreflect.Resource, str]] = {}
    visibility: dict[str, set[str]] = {}
    inputs_seen: dict[tuple[str, int], tuple[str, str]] = {}
    shaders: list[dict[str, object]] = []

    def stage_display(stage: Stage) -> str:
        defines = f" with {' '.join(stage.defines)}" if stage.defines else ""
        return f"{display(stage.source)}:{stage.entry}{defines}"

    for position, shader in enumerate(shader_set.shaders, start=1):
        label = shader.label(position)

        def fail(message: str) -> Exception:
            return ShaderSetError(f"{set_display}: {label}: {message}")

        used: set[str] = set()
        entries: dict[str, shaderreflect.EntryPoint] = {}
        for wanted, stage in shader.stages():
            module = compiled[stage.unit()]
            found = [entry for entry in module.entry_points if entry.name == stage.entry]
            if not found:
                raise fail(f"{stage_display(stage)} has no entry point '{stage.entry}' (it has: {', '.join(sorted(entry.name for entry in module.entry_points)) or 'none'})")
            if found[0].stage != wanted:
                raise fail(f"{stage_display(stage)} is a {found[0].stage} entry point, named as the {wanted} stage")
            entries[wanted] = found[0]
            for resource in module.resources:
                _check_resource(fail, resource, stage_display(stage))
                first = resources.get(resource.name)
                if first is None:
                    for other, other_where in resources.values():
                        if (other.group, other.binding) == (resource.group, resource.binding):
                            raise fail(f"'{resource.name}' ({stage_display(stage)}) and '{other.name}' ({other_where}) both bind to space{resource.group} binding {resource.binding}")
                    resources[resource.name] = (resource, stage_display(stage))
                    visibility[resource.name] = set()
                elif first[0].body != resource.body:
                    raise fail(f"'{resource.name}' is declared differently in {stage_display(stage)} and {first[1]}; a set's shaders share one material layout, so a parameter must have one register, kind and layout everywhere: {resource.body} vs {first[0].body}")
            for name in found[0].resources:
                visibility[name].add(wanted)
                used.add(name)
        inputs: list[dict[str, object]] = []
        for vertex_input in entries["vertex"].inputs:
            key = (vertex_input.semantic, vertex_input.index)
            where = stage_display(shader.vertex)
            seen = inputs_seen.setdefault(key, (vertex_input.type, where))
            if seen[0] != vertex_input.type:
                raise fail(f"input {vertex_input.semantic}{vertex_input.index} is {vertex_input.type} in {where} but {seen[0]} in {seen[1]}; a mesh feeds every shader of the set, so a semantic has one type")
            inputs.append({"semantic": vertex_input.semantic, "index": vertex_input.index, "location": vertex_input.location, "type": vertex_input.type})
        shaders.append({
            "modes": list(shader.modes),
            "blend": shader.blend,
            "depth": shader.depth,
            "vertex": {"module": module_index[shader.vertex.unit()], "entry": shader.vertex.entry},
            "fragment": {"module": module_index[shader.fragment.unit()], "entry": shader.fragment.entry},
            "inputs": inputs,
            "resources": sorted(used),
        })
    # The material and per-draw blocks are one buffer each, whichever shader draws, so the rule is over the whole set.
    cbuffers: dict[int, list[str]] = {}
    for resource, where in resources.values():
        if resource.kind == "uniform":
            cbuffers.setdefault(resource.group, []).append(f"'{resource.name}' ({where})")
    for group, names in sorted(cbuffers.items()):
        if len(names) > 1:
            raise ShaderSetError(f"{set_display}: declares cbuffers {', '.join(sorted(names))} in space{group}; a shader set has one cbuffer per space")
    ordered = sorted(resources.values(), key=lambda pair: (pair[0].group, pair[0].binding))
    document = {
        "name": set_display,
        "vocabulary": list(modes),
        "modules": [compiled[unit].wgsl for unit in units],
        "resources": [{**json.loads(resource.body), "visibility": sorted(visibility[resource.name])} for resource, _ in ordered],
        "shaders": shaders,
    }
    return json.dumps(document, sort_keys=True, indent=1)
