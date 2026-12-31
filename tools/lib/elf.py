"""What the tooling reads from a Linux shared library itself, with no binutils: the libraries it names as dependencies (DT_NEEDED). 64-bit little-endian ELF only, which is every Linux the tooling provisions for (x86_64, aarch64)."""

import struct

_PT_LOAD = 1
_PT_DYNAMIC = 2
_DT_NULL = 0
_DT_NEEDED = 1
_DT_STRTAB = 5

MAGIC = b"\x7fELF"


class ElfError(Exception):
    """The file isn't a library this module reads."""


class _Dynamic:
    """A file's dynamic section: its entries, and the bytes the addresses among them name."""

    def __init__(self, path: str) -> None:
        with open(path, "rb") as handle:
            self._data = handle.read()
        self._path = path
        if self._data[:6] != MAGIC + b"\x02\x01":
            raise ElfError(f"{path} isn't a 64-bit little-endian ELF file")
        phoff, = self.unpack("<Q", 0x20)
        phentsize, phnum = self.unpack("<HH", 0x36)
        self._loads: list[tuple[int, int, int]] = []
        dynamic: tuple[int, int] | None = None
        for index in range(phnum):
            kind, _, offset, vaddr, _, filesz = self.unpack("<IIQQQQ", phoff + index * phentsize)
            if kind == _PT_LOAD:
                self._loads.append((vaddr, offset, filesz))
            elif kind == _PT_DYNAMIC:
                dynamic = (offset, filesz)
        self.entries: list[tuple[int, int]] = []
        if dynamic is None:
            return
        for position in range(dynamic[0], dynamic[0] + dynamic[1], 16):
            tag, value = self.unpack("<qQ", position)
            if tag == _DT_NULL:
                break
            self.entries.append((tag, value))
        self._strings = self.offset(_DT_STRTAB, "string table")
        if self._strings is None:
            raise ElfError(f"{path} has a dynamic section without a string table")

    def unpack(self, fmt: str, position: int) -> tuple[int, ...]:
        try:
            return struct.unpack_from(fmt, self._data, position)
        except struct.error as error:
            raise ElfError(f"{self._path} is cut short: {error}") from error

    def value(self, tag: int) -> int | None:
        return next((value for found, value in self.entries if found == tag), None)

    def offset(self, tag: int, what: str) -> int | None:
        """Where in the file lies what `tag` gives the address of, by the segment that maps it; None without the entry."""
        address = self.value(tag)
        if address is None:
            return None
        found = next((offset + address - vaddr for vaddr, offset, size in self._loads if vaddr <= address < vaddr + size), None)
        if found is None:
            raise ElfError(f"{self._path}'s {what} lies outside its loaded segments")
        return found

    def string(self, index: int) -> str:
        assert self._strings is not None
        end = self._data.find(b"\x00", self._strings + index)
        if end < 0:
            raise ElfError(f"{self._path}'s string table has no end")
        try:
            return self._data[self._strings + index:end].decode("utf-8")
        except UnicodeDecodeError as error:
            raise ElfError(f"{self._path}'s string table holds no text at {index}: {error}") from error


def needed(path: str) -> list[str]:
    """The sonames `path` names as dependencies, in its own order."""
    dynamic = _Dynamic(path)
    return [dynamic.string(value) for tag, value in dynamic.entries if tag == _DT_NEEDED]
