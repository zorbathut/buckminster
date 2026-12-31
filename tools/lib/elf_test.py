"""Unit tests for reading Linux binaries (lib/elf.py), on files built here byte by byte."""

import os
import struct
import tempfile
import unittest

from lib import elf

# Where the made file's one loaded segment is mapped, so that an address read as an offset fails.
_BASE = 0x400000


def library(needed: list[str], versions: dict[str, list[str]]) -> bytes:
    """A 64-bit ELF file holding only its headers, its dynamic section and what that points at: the libraries it needs, and the symbol versions it needs of them."""
    strings = bytearray(b"\x00")

    def string(text: str) -> int:
        strings.extend(text.encode("utf-8") + b"\x00")
        return len(strings) - len(text.encode("utf-8")) - 1

    table = b""
    for index, (soname, names) in enumerate(versions.items()):
        size = 16 + 16 * len(names)
        table += struct.pack("<HHIII", 1, len(names), string(soname), 16, 0 if index == len(versions) - 1 else size)
        for place, name in enumerate(names):
            table += struct.pack("<IHHII", 0, 0, 2 + place, string(name), 0 if place == len(names) - 1 else 16)
    entries = [(1, string(soname)) for soname in needed]
    # The dynamic section's length, which the addresses of what follows it depend on: these, the string table, the versions' two and the end.
    dynamic_at = 64 + 2 * 56
    strings_at = dynamic_at + 16 * (len(entries) + 1 + (2 if versions else 0) + 1)
    table_at = strings_at + len(strings)
    entries.append((5, _BASE + strings_at))
    if versions:
        entries += [(0x6FFFFFFE, _BASE + table_at), (0x6FFFFFFF, len(versions))]
    dynamic = b"".join(struct.pack("<qQ", tag, value) for tag, value in [*entries, (0, 0)])
    size = table_at + len(table)
    header = b"\x7fELF" + bytes([2, 1, 1]) + bytes(9) + struct.pack("<HHIQQQIHHHHHH", 3, 0x3E, 1, 0, 64, 0, 0, 64, 56, 2, 0, 0, 0)
    segments = struct.pack("<IIQQQQQQ", 1, 4, 0, _BASE, _BASE, size, size, 0x1000) + struct.pack("<IIQQQQQQ", 2, 4, dynamic_at, _BASE + dynamic_at, _BASE + dynamic_at, len(dynamic), len(dynamic), 8)
    return header + segments + dynamic + bytes(strings) + table


class Versions(unittest.TestCase):
    def setUp(self) -> None:
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.path = os.path.join(directory.name, "libtest.so")

    def _write(self, data: bytes) -> str:
        with open(self.path, "wb") as handle:
            handle.write(data)
        return self.path

    def _beyond(self, *names: str) -> list[str]:
        return elf.glibc_beyond(self._write(library(["libc.so.6"], {"libc.so.6": list(names)})), (2, 28))

    def test_libraries_and_their_versions_are_read(self) -> None:
        versions = {"libm.so.6": ["GLIBC_2.27"], "libc.so.6": ["GLIBC_2.2.5", "GLIBC_2.28"]}
        path = self._write(library(["libudev.so.1", "libc.so.6"], versions))
        self.assertEqual(elf.needed(path), ["libudev.so.1", "libc.so.6"])
        self.assertEqual(elf.needed_versions(path), versions)

    def test_the_minimum_and_older_are_within_it(self) -> None:
        self.assertEqual(self._beyond("GLIBC_2.28", "GLIBC_2.5", "GLIBC_2.2.5", "GLIBC_2.17"), [])

    def test_newer_is_beyond_it(self) -> None:
        self.assertEqual(self._beyond("GLIBC_2.29", "GLIBC_2.5", "GLIBC_2.43"), ["GLIBC_2.29", "GLIBC_2.43"])
        self.assertEqual(self._beyond("GLIBC_3.0"), ["GLIBC_3.0"])

    def test_a_name_that_is_no_release_is_beyond_any(self) -> None:
        self.assertEqual(self._beyond("GLIBC_PRIVATE", "GLIBC_ABI_DT_RELR", "GLIBC_2.2.5"), ["GLIBC_ABI_DT_RELR", "GLIBC_PRIVATE"])

    def test_other_libraries_versions_are_not_glibcs(self) -> None:
        path = self._write(library([], {"libgcc_s.so.1": ["GCC_99.0.0"], "libstdc++.so.6": ["GLIBCXX_3.4.99"]}))
        self.assertEqual(elf.glibc_beyond(path, (2, 28)), [])

    def test_a_file_that_needs_no_versions_is_within_any_minimum(self) -> None:
        self.assertEqual(elf.glibc_beyond(self._write(library(["libc.so.6"], {})), (2, 28)), [])

    def test_what_is_no_such_file_or_is_cut_short_is_refused(self) -> None:
        whole = library(["libc.so.6"], {"libc.so.6": ["GLIBC_2.28"]})
        garbled = whole.replace(b"GLIBC_2.28", b"GLIBC_\xff.28")
        for data in (garbled, b"MZ" + bytes(100), whole[:4] + b"\x01" + whole[5:], whole[:100], whole[:-8]):
            with self.assertRaises(elf.ElfError):
                elf.needed_versions(self._write(data))


if __name__ == "__main__":
    unittest.main()
