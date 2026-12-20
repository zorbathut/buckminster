"""What the tooling reads from a Linux shared library itself, with no binutils: the libraries it names as dependencies (DT_NEEDED). 64-bit little-endian ELF only, which is every Linux the tooling provisions for (x86_64, aarch64)."""

import struct

_PT_LOAD = 1
_PT_DYNAMIC = 2
_DT_NULL = 0
_DT_NEEDED = 1
_DT_STRTAB = 5


class ElfError(Exception):
    """The file isn't a library this module reads."""


def needed(path: str) -> list[str]:
    """The sonames `path` names as dependencies, in its own order."""
    with open(path, "rb") as handle:
        data = handle.read()
    if data[:4] != b"\x7fELF" or data[4] != 2 or data[5] != 1:
        raise ElfError(f"{path} isn't a 64-bit little-endian ELF file")
    phoff, = struct.unpack_from("<Q", data, 0x20)
    phentsize, phnum = struct.unpack_from("<HH", data, 0x36)
    loads: list[tuple[int, int, int]] = []
    dynamic: tuple[int, int] | None = None
    for index in range(phnum):
        kind, _, offset, vaddr, _, filesz = struct.unpack_from("<IIQQQQ", data, phoff + index * phentsize)
        if kind == _PT_LOAD:
            loads.append((vaddr, offset, filesz))
        elif kind == _PT_DYNAMIC:
            dynamic = (offset, filesz)
    if dynamic is None:
        return []
    entries: list[tuple[int, int]] = []
    for position in range(dynamic[0], dynamic[0] + dynamic[1], 16):
        tag, value = struct.unpack_from("<qQ", data, position)
        if tag == _DT_NULL:
            break
        entries.append((tag, value))
    strtab = next((value for tag, value in entries if tag == _DT_STRTAB), None)
    if strtab is None:
        raise ElfError(f"{path} has a dynamic section without a string table")
    # DT_STRTAB is an address; the segment that maps it says where it lies in the file.
    base = next((offset + strtab - vaddr for vaddr, offset, size in loads if vaddr <= strtab < vaddr + size), None)
    if base is None:
        raise ElfError(f"{path}'s string table lies outside its loaded segments")
    return [data[base + value:data.index(b"\x00", base + value)].decode("utf-8") for tag, value in entries if tag == _DT_NEEDED]

