"""What src/shader-compile reports for each SPIR-V module, parsed from its JSON: the WGSL and the reflection shadergen builds on."""

import json
from dataclasses import dataclass

from lib import dumpjson


@dataclass(frozen=True)
class EntryPoint:
    name: str
    stage: str


@dataclass(frozen=True)
class Compiled:
    wgsl: str
    entry_points: tuple[EntryPoint, ...]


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
        entries = dumpjson.expect_list(item, "entry_points", item_where)
        outcomes.append(Compiled(
            wgsl=dumpjson.expect_str(item, "wgsl", item_where),
            entry_points=tuple(EntryPoint(name=dumpjson.expect_str(entry, "name", item_where), stage=dumpjson.expect_str(entry, "stage", item_where)) for entry in entries),
        ))
    return outcomes
