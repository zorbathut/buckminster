"""What src/shader-compile reports for each SPIR-V module, parsed from its JSON: the WGSL and the reflection shadergen builds on."""

import json
from dataclasses import dataclass

from lib import dumpjson

# The binding each register class's register 0 lands on within its space, which shadergen's DXC flags set, so a register past the class's 16 overflows into the next class's range.
REGISTER_SHIFTS = {"b": 0, "t": 16, "s": 32, "u": 48}
REGISTERS_PER_CLASS = 16


@dataclass(frozen=True)
class VertexInput:
    # HLSL's reading of the semantic: uppercased, with the index split off (TEXCOORD, 1).
    semantic: str
    index: int
    location: int
    type: str


@dataclass(frozen=True)
class EntryPoint:
    name: str
    stage: str
    # Vertex entry points only, by location.
    inputs: tuple[VertexInput, ...] = ()
    # Names of the module's resources this entry point uses, sorted.
    resources: tuple[str, ...] = ()


@dataclass(frozen=True)
class Resource:
    name: str
    group: int
    binding: int
    # uniform, storage, texture, storage_texture or sampler.
    kind: str
    # The whole reflected object as canonical JSON (sorted keys): what two declarations of one resource must agree on, and what the shader-set document carries.
    body: str


@dataclass(frozen=True)
class Compiled:
    wgsl: str
    entry_points: tuple[EntryPoint, ...]
    resources: tuple[Resource, ...] = ()
    # What the build tells the author without failing (shader-compile's vulkan_layout_warnings).
    warnings: tuple[str, ...] = ()


def parse_naga_output(stdout: str, expected: int) -> list[Compiled | str]:
    where = "buckminster-shader-compile output"
    data = json.loads(stdout)
    if not isinstance(data, dict):
        raise dumpjson.SchemaError(f"{where}: expected an object, got {type(data).__name__}")
    items = dumpjson.expect_list({str(key): value for key, value in data.items()}, "outcomes", where)  # pyright: ignore[reportUnknownVariableType, reportUnknownArgumentType]
    if len(items) != expected:
        raise dumpjson.SchemaError(f"{where}: {len(items)} outcomes for {expected} inputs")
    outcomes: list[Compiled | str] = []
    for index, item in enumerate(items):
        item_where = f"{where}: outcome {index}"
        if "error" in item:
            outcomes.append(dumpjson.expect_str(item, "error", item_where))
            continue
        outcomes.append(Compiled(
            wgsl=dumpjson.expect_str(item, "wgsl", item_where),
            entry_points=tuple(_entry_point(entry, item_where) for entry in dumpjson.expect_list(item, "entry_points", item_where)),
            resources=tuple(_resource(resource, item_where) for resource in dumpjson.expect_list(item, "resources", item_where)),
            warnings=dumpjson.expect_str_list(item, "warnings", item_where),
        ))
    return outcomes


def _entry_point(entry: dict[str, object], where: str) -> EntryPoint:
    name = dumpjson.expect_str(entry, "name", where)
    entry_where = f"{where}: entry point {name}"
    inputs = tuple(VertexInput(
        semantic=dumpjson.expect_str(item, "semantic", entry_where),
        index=dumpjson.expect_int(item, "index", entry_where),
        location=dumpjson.expect_int(item, "location", entry_where),
        type=dumpjson.expect_str(item, "type", entry_where),
    ) for item in dumpjson.expect_list(entry, "inputs", entry_where))
    return EntryPoint(name=name, stage=dumpjson.expect_str(entry, "stage", entry_where), inputs=inputs, resources=dumpjson.expect_str_list(entry, "resources", entry_where))


def _resource(resource: dict[str, object], where: str) -> Resource:
    name = dumpjson.expect_str(resource, "name", where)
    resource_where = f"{where}: resource {name}"
    return Resource(
        name=name,
        group=dumpjson.expect_int(resource, "group", resource_where),
        binding=dumpjson.expect_int(resource, "binding", resource_where),
        kind=dumpjson.expect_str(resource, "kind", resource_where),
        body=json.dumps(resource, sort_keys=True),
    )
