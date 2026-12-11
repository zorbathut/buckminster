"""A wasm module's function names, moved out of it: an export that keeps its symbols out of the game (tools/lib/export.py, `--symbols keep`) reads the module's `name` custom section into a names map and deletes the section, so the page ships without it and a reported `wasm-function[N]` frame is resolved from the map later.

Run as a script by src/WasmLink.props's BuckminsterStripWasmNames target, inside the publish right after the SDK's link, so the SDK hashes, fingerprints and compresses the stripped module: the loader fetches the module under its hash (SRI), so a strip after the publish breaks the page. Only the standard library, and run with -I, so MSBuild can run it without the tool's import path.

The map is text: a header line naming the format and the SHA-256 of the stripped module it belongs to, then one `index:name` line per named function, by index. The hash is what lets a later run tell its own stripped module from one that lost its names some other way, since MSBuild skips an up-to-date link and leaves the module this step already stripped."""

import hashlib
import os
import sys

_MAGIC = b"\0asm"
_NAME_SECTION = b"name"
_SUBSECTION_FUNCTIONS = 1
# The map's header: its format, version 1, then the stripped module's hash.
_HEADER = "wasm-names 1 sha256="


class NamesError(Exception):
    """A module or names map this can't read, or one that doesn't belong to its module."""


def read_leb128(data: bytes, offset: int) -> tuple[int, int]:
    """An unsigned LEB128 at `offset`: its value and the offset past it. Raises ValueError when it runs past the end."""
    value = shift = 0
    while True:
        if offset >= len(data):
            raise ValueError("truncated LEB128")
        byte = data[offset]
        offset += 1
        value |= (byte & 0x7F) << shift
        shift += 7
        if not byte & 0x80:
            return value, offset


def _sections(module: bytes) -> list[tuple[int, int, int, int]]:
    """Each section as (id, start, body, end): where its header starts, where its body starts and where it ends. Raises NamesError on a module this can't walk."""
    if module[:4] != _MAGIC:
        raise NamesError("not a wasm module")
    sections: list[tuple[int, int, int, int]] = []
    offset = 8
    try:
        while offset < len(module):
            size, body = read_leb128(module, offset + 1)
            end = body + size
            if end > len(module):
                raise NamesError("a section runs past the end of the module")
            sections.append((module[offset], offset, body, end))
            offset = end
    except ValueError as error:
        raise NamesError(f"unreadable module: {error}") from error
    return sections


def _is_name_section(module: bytes, section_id: int, body: int) -> bool:
    if section_id != 0:
        return False
    title_length, title_start = read_leb128(module, body)
    return module[title_start:title_start + title_length] == _NAME_SECTION


def function_names(module: bytes) -> dict[int, str]:
    """The module's function names by function index, from its names section's function-names subsection; empty when it has none."""
    names: dict[int, str] = {}
    try:
        for section_id, _, body, end in _sections(module):
            if not _is_name_section(module, section_id, body):
                continue
            title_length, title_start = read_leb128(module, body)
            cursor = title_start + title_length
            while cursor < end:
                subsection_id = module[cursor]
                subsection_size, subsection_body = read_leb128(module, cursor + 1)
                if subsection_id == _SUBSECTION_FUNCTIONS:
                    count, position = read_leb128(module, subsection_body)
                    for _ in range(count):
                        index, position = read_leb128(module, position)
                        length, position = read_leb128(module, position)
                        names[index] = module[position:position + length].decode("utf-8")
                        position += length
                cursor = subsection_body + subsection_size
    except (ValueError, UnicodeDecodeError) as error:
        raise NamesError(f"unreadable names section: {error}") from error
    return names


def without_names(module: bytes) -> bytes:
    """The module with its names section deleted and every other byte as it was. A custom section, so no index or offset elsewhere in the module moves."""
    return b"".join([module[:8], *(module[start:end] for section_id, start, body, end in _sections(module) if not _is_name_section(module, section_id, body))])


def render(names: dict[int, str], stripped: bytes) -> str:
    """The names map of a module stripped to `stripped`."""
    lines = [_HEADER + hashlib.sha256(stripped).hexdigest()]
    for index in sorted(names):
        if "\n" in names[index] or "\r" in names[index]:
            raise NamesError(f"function {index}'s name holds a line break, which the names map can't carry")
        lines.append(f"{index}:{names[index]}")
    return "\n".join(lines) + "\n"


def parse(text: str) -> tuple[str, dict[int, str]]:
    """A names map's module hash and names. Raises NamesError on anything else."""
    lines = text.splitlines()
    if not lines or not lines[0].startswith(_HEADER):
        raise NamesError(f"not a names map: its first line isn't '{_HEADER}<hash>'")
    names: dict[int, str] = {}
    for line in lines[1:]:
        index, separator, name = line.partition(":")
        if not separator or not index.isdigit():
            raise NamesError(f"not a names map line: {line!r}")
        names[int(index)] = name
    return lines[0][len(_HEADER):], names


def read_for(module_path: str, names_path: str) -> dict[int, str]:
    """The names a stripped module had, from its map, checked to belong to it by hash. Raises NamesError when the map is missing or another module's."""
    if not os.path.isfile(names_path):
        raise NamesError(f"{module_path} has no names section and no names map at {names_path}")
    with open(names_path, "r", encoding="utf-8") as handle:
        digest, names = parse(handle.read())
    with open(module_path, "rb") as handle:
        actual = hashlib.sha256(handle.read()).hexdigest()
    if digest != actual:
        raise NamesError(f"the names map {names_path} belongs to another module than {module_path} (hash {digest}, the module's {actual})")
    return names


def strip(module_path: str, names_path: str) -> None:
    """Moves a linked module's names into a map beside it, in place. A module already without names is this step's own output when MSBuild skipped the link, and passes when its map matches it; otherwise it lost its names some other way, and that raises NamesError. The map is written before the module, so a run killed between the two leaves a module with names, which the next run strips again."""
    with open(module_path, "rb") as handle:
        module = handle.read()
    names = function_names(module)
    if not names:
        if not read_for(module_path, names_path):
            raise NamesError(f"the names map {names_path} names no function")
        return
    stripped = without_names(module)
    for path, content in ((names_path, render(names, stripped).encode("utf-8")), (module_path, stripped)):
        partial = path + ".partial"
        with open(partial, "wb") as handle:
            handle.write(content)
        os.replace(partial, path)


def main(args: list[str]) -> int:
    if len(args) != 3 or args[0] != "strip":
        print("usage: wasmnames.py strip <module.wasm> <names map>", file=sys.stderr)
        return 2
    try:
        strip(args[1], args[2])
    except NamesError as error:
        # MSBuild's Exec reports a line starting "error" as a build error.
        print(f"error BUCKMINSTERWEB002: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
