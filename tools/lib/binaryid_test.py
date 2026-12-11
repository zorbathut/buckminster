"""Unit tests for the binary identity readers, on hand-built ELF, PE and assembly files: each reads the identity laid out where its format puts it, reports a binary without one as None, and refuses a file of another kind."""

import struct
import unittest
import uuid

from lib import binaryid

_BUILD_ID = bytes(range(20))


def _elf(notes: list[tuple[bytes, int, bytes]]) -> bytes:
    """A 64-bit little-endian ELF file: a null section and one note section holding `notes` as (name, type, desc)."""
    note = b""
    for name, note_type, desc in notes:
        padded_name = name + bytes(-len(name) % 4)
        note += struct.pack("<III", len(name), len(desc), note_type) + padded_name + desc + bytes(-len(desc) % 4)
    note_offset = 64
    section_offset = note_offset + len(note)
    header = bytearray(64)
    header[0:6] = b"\x7fELF\x02\x01"
    struct.pack_into("<Q", header, 0x28, section_offset)
    struct.pack_into("<HH", header, 0x3A, 64, 2)
    null_section = bytes(64)
    note_section = bytearray(64)
    struct.pack_into("<I", note_section, 4, 7)
    struct.pack_into("<QQ", note_section, 0x18, note_offset, len(note))
    return bytes(header) + note + null_section + bytes(note_section)


_SECTION_RVA = 0x1000
_SECTION_OFFSET = 0x200


def _pe(debug: bytes | None, clr: bytes | None) -> bytes:
    """A PE32+ file with one section at _SECTION_RVA, holding a debug directory over the CodeView record `debug` and the CLR header and metadata `clr` (laid out by the caller from the section's start, after the debug directory), either of which may be absent."""
    body = bytearray(0x800)
    directories = [(0, 0)] * 16
    cursor = 0
    if debug is not None:
        record_at = 28
        entry = struct.pack("<IIHHIIII", 0, 0, 0, 0, 2, len(debug), _SECTION_RVA + record_at, _SECTION_OFFSET + record_at)
        body[0:28] = entry
        body[record_at:record_at + len(debug)] = debug
        directories[6] = (_SECTION_RVA, 28)
        cursor = record_at + len(debug)
    if clr is not None:
        clr_at = (cursor + 3) // 4 * 4
        body[clr_at:clr_at + len(clr)] = clr
        directories[14] = (_SECTION_RVA + clr_at, 72)
    dos = bytearray(64)
    dos[0:2] = b"MZ"
    struct.pack_into("<I", dos, 0x3C, 64)
    coff = struct.pack("<HHIIIHH", 0x8664, 1, 0, 0, 0, 240, 0)
    optional = bytearray(240)
    struct.pack_into("<H", optional, 0, 0x20B)
    struct.pack_into("<I", optional, 108, 16)
    for index, (rva, size) in enumerate(directories):
        struct.pack_into("<II", optional, 112 + 8 * index, rva, size)
    section = b".text\0\0\0" + struct.pack("<IIII", len(body), _SECTION_RVA, len(body), _SECTION_OFFSET) + bytes(16)
    headers = bytes(dos) + b"PE\0\0" + coff + bytes(optional) + section
    return headers + bytes(_SECTION_OFFSET - len(headers)) + bytes(body)


_PDB_GUID = uuid.UUID("a838adb5-795e-45b1-b3ad-661b59b04872")
_MVID = uuid.UUID("09646a7e-e521-4035-8a9c-d493a060410d")


def _codeview(age: int) -> bytes:
    return b"RSDS" + _PDB_GUID.bytes_le + struct.pack("<I", age) + b"./src/x/Thing.pdb\0"


def _clr_for(clr_rva: int, wide_heaps: bool) -> bytes:
    """A CLR header followed by metadata whose Module table's MVID is _MVID, stored second in the #GUID heap so the 1-based index is exercised."""
    metadata_at = 72
    version = b"v4.0.30319\0\0"
    heap_sizes = 0x3 if wide_heaps else 0
    index_format = "<I" if wide_heaps else "<H"
    module_row = struct.pack("<H", 0) + struct.pack(index_format, 1) + struct.pack(index_format, 2) + struct.pack(index_format, 0) * 2
    tables = struct.pack("<IBBBBQQ", 0, 2, 0, heap_sizes, 1, 1, 0) + struct.pack("<I", 1) + module_row
    tables += bytes(-len(tables) % 4)
    guids = bytes(16) + _MVID.bytes_le
    stream_headers_size = (8 + 4) + (8 + 8)
    root_size = 16 + len(version) + 4 + stream_headers_size
    tables_offset = root_size
    guid_offset = tables_offset + len(tables)
    root = struct.pack("<IHHII", 0x424A5342, 1, 1, 0, len(version)) + version + struct.pack("<HH", 0, 2)
    root += struct.pack("<II", tables_offset, len(tables)) + b"#~\0\0"
    root += struct.pack("<II", guid_offset, len(guids)) + b"#GUID\0\0\0"
    metadata = root + tables + guids
    header = struct.pack("<IHHII", 72, 2, 5, clr_rva + metadata_at, len(metadata)) + bytes(72 - 16)
    return header + metadata


def _assembly(wide_heaps: bool) -> bytes:
    debug = _codeview(1)
    clr_at = (28 + len(debug) + 3) // 4 * 4
    return _pe(debug, _clr_for(_SECTION_RVA + clr_at, wide_heaps))


class ElfBuildId(unittest.TestCase):
    def test_the_gnu_build_id_note_is_read(self) -> None:
        self.assertEqual(binaryid.elf_build_id(_elf([(b"GNU\0", 3, _BUILD_ID)])), _BUILD_ID.hex())

    def test_other_notes_before_it_are_skipped(self) -> None:
        self.assertEqual(binaryid.elf_build_id(_elf([(b"GNU\0", 1, b"\0" * 16), (b"Go\0", 3, b"abc"), (b"GNU\0", 3, _BUILD_ID)])), _BUILD_ID.hex())

    def test_a_file_without_one_has_none(self) -> None:
        self.assertIsNone(binaryid.elf_build_id(_elf([(b"GNU\0", 1, b"\0" * 16)])))

    def test_a_non_elf_file_is_refused(self) -> None:
        with self.assertRaises(binaryid.BinaryError):
            binaryid.elf_build_id(_pe(None, None))


class PeIdentity(unittest.TestCase):
    def test_the_codeview_record_names_the_pdb(self) -> None:
        identity = binaryid.pe_pdb_id(_pe(_codeview(7), None))
        self.assertEqual(identity, binaryid.PdbId(guid=str(_PDB_GUID), age=7))

    def test_a_pe_without_a_debug_directory_has_none(self) -> None:
        self.assertIsNone(binaryid.pe_pdb_id(_pe(None, None)))

    def test_a_native_pe_has_no_mvid(self) -> None:
        self.assertIsNone(binaryid.assembly_mvid(_pe(_codeview(1), None)))

    def test_an_assemblys_mvid_is_read_with_narrow_and_wide_heap_indices(self) -> None:
        for wide in (False, True):
            with self.subTest(wide=wide):
                assembly = _assembly(wide)
                self.assertEqual(binaryid.assembly_mvid(assembly), str(_MVID))
                self.assertEqual(binaryid.pe_pdb_id(assembly), binaryid.PdbId(guid=str(_PDB_GUID), age=1))

    def test_a_non_pe_file_is_refused(self) -> None:
        for reader in (binaryid.pe_pdb_id, binaryid.assembly_mvid):
            with self.subTest(reader=reader.__name__), self.assertRaises(binaryid.BinaryError):
                reader(_elf([]))


if __name__ == "__main__":
    unittest.main()
