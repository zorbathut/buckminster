"""Unit tests for the binary identity readers, on hand-built ELF, PE and assembly files: each reads the identity laid out where its format puts it, reports a binary without one as None, and refuses a file of another kind."""

import struct
import unittest
import uuid
import zlib

from lib import binaryid
from lib.arch import Arch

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


_CODEVIEW = 2
EMBEDDED_PORTABLE_PDB = 17


def pe_fixture(debug: bytes | None, debug_type: int, clr: bytes | None) -> bytes:
    """A PE32+ file with one section at _SECTION_RVA, holding a debug directory over one record `debug` of type `debug_type` and the CLR header and metadata `clr` (laid out by the caller from the section's start, after the debug directory), either of which may be absent."""
    body = bytearray(0x800)
    directories = [(0, 0)] * 16
    cursor = 0
    if debug is not None:
        record_at = 28
        entry = struct.pack("<IIHHIIII", 0, 0, 0, 0, debug_type, len(debug), _SECTION_RVA + record_at, _SECTION_OFFSET + record_at)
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
    return pe_fixture(debug, _CODEVIEW, _clr_for(_SECTION_RVA + clr_at, wide_heaps))


def _compressed(value: int) -> bytes:
    if value < 0x80:
        return bytes([value])
    if value < 0x4000:
        return struct.pack(">H", 0x8000 | value)
    return struct.pack(">I", 0xC0000000 | value)


def _identified_pdb(guid: uuid.UUID) -> bytes:
    """A portable PDB that is nothing but its #Pdb stream."""
    version = b"PDB v1.0\0\0\0\0"
    root = struct.pack("<IHHII", 0x424A5342, 1, 1, 0, len(version)) + version + struct.pack("<HH", 0, 1)
    header = struct.pack("<II", len(root) + 16, 32) + b"#Pdb\0\0\0\0"
    return root + header + guid.bytes_le + bytes(16)


class PortablePdbGuid(unittest.TestCase):
    def test_it_is_the_one_the_assembly_names(self) -> None:
        named = binaryid.pe_pdb_id(_assembly(wide_heaps=False))
        assert named is not None
        self.assertEqual(binaryid.portable_pdb_guid(_identified_pdb(_PDB_GUID)), named.guid)

    def test_another_file_is_refused(self) -> None:
        for data in (b"", b"Microsoft C/C++ MSF 7.00", _identified_pdb(_PDB_GUID)[:-24], _assembly(wide_heaps=False)):
            with self.subTest(size=len(data)), self.assertRaises(binaryid.BinaryError):
                binaryid.portable_pdb_guid(data)


def portable_pdb_fixture(names: list[tuple[bytes, list[bytes]]], wide_heaps: bool) -> bytes:
    """A portable PDB whose Document table holds one row per (separator, parts) name, each part a #Blob entry, with narrow or wide heap indices."""
    blobs = bytearray(b"\0")
    def add(blob: bytes) -> int:
        index = len(blobs)
        blobs.extend(_compressed(len(blob)) + blob)
        return index
    index_format = "<I" if wide_heaps else "<H"
    rows = b""
    for separator, parts in names:
        name = separator + b"".join(_compressed(add(part)) if part else b"\0" for part in parts)
        rows += struct.pack(index_format, add(name)) + struct.pack(index_format, 0) * 3
    heap_sizes = 0x7 if wide_heaps else 0
    tables = struct.pack("<IBBBBQQ", 0, 2, 0, heap_sizes, 1, 1 << 0x30, 0) + struct.pack("<I", len(names)) + rows
    tables += bytes(-len(tables) % 4)
    blobs.extend(bytes(-len(blobs) % 4))
    version = b"PDB v1.0\0\0\0\0"
    pdb_stream = bytes(20) + struct.pack("<IQ", 0, 0)
    headers = [(b"#Pdb\0\0\0\0", pdb_stream), (b"#~\0\0", tables), (b"#Blob\0\0\0", bytes(blobs))]
    root_size = 16 + len(version) + 4 + sum(8 + len(name) for name, _ in headers)
    root = struct.pack("<IHHII", 0x424A5342, 1, 1, 0, len(version)) + version + struct.pack("<HH", 0, len(headers))
    body = b""
    for name, stream in headers:
        root += struct.pack("<II", root_size + len(body), len(stream)) + name
        body += stream
    return root + body


class ElfBuildId(unittest.TestCase):
    def test_the_gnu_build_id_note_is_read(self) -> None:
        self.assertEqual(binaryid.elf_build_id(_elf([(b"GNU\0", 3, _BUILD_ID)])), _BUILD_ID.hex())

    def test_other_notes_before_it_are_skipped(self) -> None:
        self.assertEqual(binaryid.elf_build_id(_elf([(b"GNU\0", 1, b"\0" * 16), (b"Go\0", 3, b"abc"), (b"GNU\0", 3, _BUILD_ID)])), _BUILD_ID.hex())

    def test_a_file_without_one_has_none(self) -> None:
        self.assertIsNone(binaryid.elf_build_id(_elf([(b"GNU\0", 1, b"\0" * 16)])))

    def test_a_non_elf_file_is_refused(self) -> None:
        with self.assertRaises(binaryid.BinaryError):
            binaryid.elf_build_id(pe_fixture(None, _CODEVIEW, None))


class Architecture(unittest.TestCase):
    def test_an_elf_and_a_pe_file_each_name_theirs(self) -> None:
        elf = bytearray(_elf([]))
        struct.pack_into("<H", elf, 0x12, 0xB7)
        self.assertEqual(binaryid.architecture(bytes(elf)), Arch.ARM64)
        pe = bytearray(pe_fixture(None, _CODEVIEW, None))
        self.assertEqual(binaryid.architecture(bytes(pe)), Arch.X64)
        struct.pack_into("<H", pe, 64 + 4, 0xAA64)
        self.assertEqual(binaryid.architecture(bytes(pe)), Arch.ARM64)

    def test_portable_il_another_architecture_and_another_kind_of_file_are_refused(self) -> None:
        portable = bytearray(pe_fixture(None, _CODEVIEW, None))
        struct.pack_into("<H", portable, 64 + 4, 0x14C)
        for data in (bytes(portable), _elf([]), b"#!/bin/sh"):
            with self.assertRaises(binaryid.BinaryError):
                binaryid.architecture(data)


class PeIdentity(unittest.TestCase):
    def test_the_codeview_record_names_the_pdb(self) -> None:
        identity = binaryid.pe_pdb_id(pe_fixture(_codeview(7), _CODEVIEW, None))
        self.assertEqual(identity, binaryid.PdbId(guid=str(_PDB_GUID), age=7))

    def test_a_pe_without_a_debug_directory_has_none(self) -> None:
        self.assertIsNone(binaryid.pe_pdb_id(pe_fixture(None, _CODEVIEW, None)))

    def test_a_native_pe_has_no_mvid(self) -> None:
        self.assertIsNone(binaryid.assembly_mvid(pe_fixture(_codeview(1), _CODEVIEW, None)))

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



def _native_pdb(guid: uuid.UUID, stream_zero: int) -> bytes:
    """An MSF file of 512-byte blocks: the superblock, the directory's block list, the directory, stream 0's blocks (`stream_zero` bytes, or none for a deleted one, size -1), then stream 1, the info stream, naming `guid`."""
    block = 512
    zero_blocks = 0 if stream_zero == 0xFFFFFFFF else (stream_zero + block - 1) // block
    directory = struct.pack("<3I", 2, stream_zero, 28) + struct.pack(f"<{zero_blocks + 1}I", *range(3, 4 + zero_blocks))
    superblock = b"Microsoft C/C++ MSF 7.00\r\n\x1aDS\0\0\0" + struct.pack("<6I", block, 1, 4 + zero_blocks, len(directory), 0, 1)
    info = struct.pack("<3I", 20000404, 0, 1) + guid.bytes_le
    return b"".join(part.ljust(block, b"\0") for part in (superblock, struct.pack("<I", 2), directory, *[b""] * zero_blocks, info))


class NativePdb(unittest.TestCase):
    def test_its_guid_is_read_from_the_info_stream_past_stream_zero(self) -> None:
        guid = uuid.UUID("11223344-5566-7788-99aa-bbccddeeff00")
        for stream_zero in (0, 100, 1500, 0xFFFFFFFF):
            with self.subTest(stream_zero=stream_zero):
                self.assertEqual(binaryid.native_pdb_guid(_native_pdb(guid, stream_zero)), str(guid))

    def test_another_kind_of_file_and_a_truncated_one_are_refused(self) -> None:
        whole = _native_pdb(uuid.uuid4(), 100)
        for data in (b"BSJB" + bytes(200), pe_fixture(None, _CODEVIEW, None), whole[:-512]):
            with self.assertRaises(binaryid.BinaryError):
                binaryid.native_pdb_guid(data)


def _attributed_assembly(attributes: list[tuple[int, int, bytes]], wide_heaps: bool) -> bytes:
    """An assembly whose metadata holds a Module row, TypeRefs to a decoy attribute (row 1) and System.Diagnostics.DebuggableAttribute (row 2), a TypeDef, MethodDef and Param row, a constructor MemberRef on each TypeRef (same rows), and a CustomAttribute row per (HasCustomAttribute parent, MemberRef row, value blob)."""
    width = "<I" if wide_heaps else "<H"
    strings = b"\0Test.Module\0TestDecoyAttribute\0DebuggableAttribute\0.ctor\0System.Diagnostics\0TestType\0TestMethod\0"
    module_name, decoy_name, debuggable_name, ctor_name, diagnostics, type_name, method_name = (strings.index(text) for text in (b"Test.Module", b"TestDecoyAttribute", b"DebuggableAttribute", b".ctor", b"System.Diagnostics", b"TestType", b"TestMethod"))
    blob = bytearray(b"\0")
    signature = len(blob)
    blob += b"\x03\x20\x01\x01\x08"
    values: list[int] = []
    for _, _, value in attributes:
        values.append(len(blob))
        blob += _compressed(len(value)) + value
    module_row = struct.pack("<H", 0) + struct.pack(width, module_name) + struct.pack(width, 1) + struct.pack(width, 0) * 2
    # ResolutionScope 0 (no scope), then name and namespace; the decoy shares DebuggableAttribute's namespace, so only the name tells them apart.
    type_refs = b"".join(struct.pack("<H", 0) + struct.pack(width, name) + struct.pack(width, diagnostics) for name in (decoy_name, debuggable_name))
    # One row each of TypeDef (flags, name, namespace, extends, field list, method list), MethodDef (RVA, impl flags, flags, name, signature, param list) and Param (flags, sequence, name), which lie between TypeRef and MemberRef, so the reader must size their rows to find the tables after them.
    type_def = struct.pack("<I", 0) + struct.pack(width, type_name) + struct.pack(width, 0) + struct.pack("<HHH", 0, 1, 1)
    method_def = struct.pack("<IHH", 0, 0, 0) + struct.pack(width, method_name) + struct.pack(width, signature) + struct.pack("<H", 1)
    param = struct.pack("<HH", 0, 1) + struct.pack(width, 0)
    # MemberRefParent tag 1 is TypeRef.
    member_refs = b"".join(struct.pack("<H", row << 3 | 1) + struct.pack(width, ctor_name) + struct.pack(width, signature) for row in (1, 2))
    # CustomAttributeType tag 3 is MemberRef.
    custom = b"".join(struct.pack("<HH", parent, member << 3 | 3) + struct.pack(width, values[index]) for index, (parent, member, _) in enumerate(attributes))
    valid = 1 << 0 | 1 << 1 | 1 << 2 | 1 << 6 | 1 << 8 | 1 << 10 | 1 << 12
    tables = struct.pack("<IBBBBQQ", 0, 2, 0, 0x7 if wide_heaps else 0, 1, valid, 0) + struct.pack("<7I", 1, 2, 1, 1, 1, 2, len(attributes)) + module_row + type_refs + type_def + method_def + param + member_refs + custom
    tables += bytes(-len(tables) % 4)
    strings += bytes(-len(strings) % 4)
    guids = _MVID.bytes_le
    blob += bytes(-len(blob) % 4)
    version = b"v4.0.30319\0\0"
    streams = [(b"#~\0\0", tables), (b"#Strings\0\0\0\0", strings), (b"#GUID\0\0\0", guids), (b"#Blob\0\0\0", bytes(blob))]
    offset = 16 + len(version) + 4 + sum(8 + len(name) for name, _ in streams)
    root = struct.pack("<IHHII", 0x424A5342, 1, 1, 0, len(version)) + version + struct.pack("<HH", 0, len(streams))
    for name, body in streams:
        root += struct.pack("<II", offset, len(body)) + name
        offset += len(body)
    metadata = root + b"".join(body for _, body in streams)
    clr = struct.pack("<IHHII", 72, 2, 5, _SECTION_RVA + 72, len(metadata)) + bytes(72 - 16) + metadata
    return pe_fixture(None, _CODEVIEW, clr)


# HasCustomAttribute parents: tag 14 is Assembly, tag 7 Module; row 1 either way.
_ON_ASSEMBLY = 1 << 5 | 14
_ON_MODULE = 1 << 5 | 7


class DebuggingModes(unittest.TestCase):
    def test_the_assemblys_own_debuggable_attribute_is_read_past_other_attributes(self) -> None:
        for wide in (False, True):
            with self.subTest(wide=wide):
                attributes = [(_ON_ASSEMBLY, 1, b"\x01\x00\x00\x00\x00\x00\x00\x00"), (_ON_MODULE, 2, b"\x01\x00\x02\x00\x00\x00\x00\x00"), (_ON_ASSEMBLY, 2, b"\x01\x00\x07\x01\x00\x00\x00\x00")]
                self.assertEqual(binaryid.assembly_debugging_modes(_attributed_assembly(attributes, wide)), 0x107)

    def test_an_assembly_without_one_has_none(self) -> None:
        self.assertIsNone(binaryid.assembly_debugging_modes(_attributed_assembly([(_ON_ASSEMBLY, 1, b"\x01\x00\x00\x00")], False)))

    def test_a_native_pe_is_refused(self) -> None:
        with self.assertRaises(binaryid.BinaryError):
            binaryid.assembly_debugging_modes(pe_fixture(_codeview(1), _CODEVIEW, None))


class PortablePdbDocuments(unittest.TestCase):
    def test_each_documents_name_is_joined_from_its_parts(self) -> None:
        names = [(b"/", [b"", b"home", b"someone", b"Game.cs"]), (b"\\", [b"C:", b"Users", b"Someone", b"x.cs"]), (b"\0", [b"whole/path.cs"])]
        for wide in (False, True):
            with self.subTest(wide_heaps=wide):
                self.assertEqual(binaryid.portable_pdb_documents(portable_pdb_fixture(names, wide)), ["/home/someone/Game.cs", "C:\\Users\\Someone\\x.cs", "whole/path.cs"])

    def test_a_long_part_list_reads_past_one_byte_indices(self) -> None:
        parts = [b"d%03d" % number for number in range(200)]
        self.assertEqual(binaryid.portable_pdb_documents(portable_pdb_fixture([(b"/", parts)], False)), ["/".join(part.decode() for part in parts)])

    def test_a_file_that_isnt_a_portable_pdb_has_none(self) -> None:
        self.assertIsNone(binaryid.portable_pdb_documents(b"Microsoft C/C++ MSF 7.00\r\n"))
        self.assertIsNone(binaryid.portable_pdb_documents(_assembly(False)))


class EmbeddedPortablePdb(unittest.TestCase):
    def test_an_embedded_pdb_is_inflated(self) -> None:
        pdb = portable_pdb_fixture([(b"/", [b"a", b"b.cs"])], False)
        deflate = zlib.compressobj(wbits=-15)
        record = b"MPDB" + struct.pack("<I", len(pdb)) + deflate.compress(pdb) + deflate.flush()
        self.assertEqual(binaryid.embedded_portable_pdb(pe_fixture(record, EMBEDDED_PORTABLE_PDB, None)), pdb)

    def test_a_pe_without_one_has_none_and_a_broken_one_is_refused(self) -> None:
        self.assertIsNone(binaryid.embedded_portable_pdb(pe_fixture(_codeview(1), _CODEVIEW, None)))
        with self.assertRaises(binaryid.BinaryError):
            binaryid.embedded_portable_pdb(pe_fixture(b"MPDB" + struct.pack("<I", 9) + b"not deflate", EMBEDDED_PORTABLE_PDB, None))


if __name__ == "__main__":
    unittest.main()
