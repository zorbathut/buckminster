"""The identities that tie a shipped binary to its debug files, read from the binary itself, so an export's record (tools/lib/export.py) names what a reported trace has to be matched against: an ELF file's GNU build-id, a PE file's CodeView record (the GUID and age its PDB carries), and a .NET assembly's module version id (MVID). It also reads a portable PDB's document names, which the export's leak scan checks (tools/lib/pathleaks.py)."""

import dataclasses
import struct
import uuid
import zlib

from lib.arch import Arch
from lib.arch import PE_MACHINES

_ELF_MAGIC = b"\x7fELF"
_ELF_MACHINES = {0x3E: Arch.X64, 0xB7: Arch.ARM64}
_SHT_NOTE = 7
_NT_GNU_BUILD_ID = 3
_PE_DEBUG_DIRECTORY = 6
_PE_CLR_DIRECTORY = 14
_IMAGE_DEBUG_TYPE_CODEVIEW = 2
_IMAGE_DEBUG_TYPE_EMBEDDED_PORTABLE_PDB = 17
_METADATA_SIGNATURE = 0x424A5342
_PDB_DOCUMENT_TABLE = 0x30


class BinaryError(Exception):
    """A file that isn't the kind of binary its reader expects, or one whose structure runs past its end."""


def _unpack(fmt: str, data: bytes, offset: int) -> tuple[int, ...]:
    try:
        return struct.unpack_from(fmt, data, offset)
    except struct.error as error:
        raise BinaryError(f"truncated binary: {error}") from error


def architecture(data: bytes) -> Arch:
    """What an ELF or PE file's header says its code runs on. Raises BinaryError for any other file, one for another architecture, and an assembly of portable IL, whose header names x86 since it runs on any."""
    if data[:4] == _ELF_MAGIC:
        machine = _unpack("<H", data, 0x12)[0]
        arch = _ELF_MACHINES.get(machine)
    else:
        machine = _unpack("<H", data, _pe_offset(data) + 4)[0]
        arch = PE_MACHINES.get(machine)
    if arch is None:
        raise BinaryError(f"built for machine {machine:#x}, which isn't {' or '.join(arch.value for arch in Arch)}")
    return arch


def elf_build_id(data: bytes) -> str | None:
    """A 64-bit little-endian ELF file's GNU build-id, as lowercase hex, from its note sections; None when it has none. Raises BinaryError for anything but such a file."""
    if data[:4] != _ELF_MAGIC:
        raise BinaryError("not an ELF file")
    if data[4] != 2 or data[5] != 1:
        raise BinaryError("not a 64-bit little-endian ELF file")
    (section_offset,) = _unpack("<Q", data, 0x28)
    entry_size, count = _unpack("<HH", data, 0x3A)
    for index in range(count):
        header = section_offset + index * entry_size
        (kind,) = _unpack("<I", data, header + 4)
        if kind != _SHT_NOTE:
            continue
        offset, size = _unpack("<QQ", data, header + 0x18)
        cursor, end = offset, offset + size
        while cursor + 12 <= end:
            name_size, desc_size, note_type = _unpack("<III", data, cursor)
            name_start = cursor + 12
            desc_start = name_start + (name_size + 3) // 4 * 4
            if note_type == _NT_GNU_BUILD_ID and data[name_start:name_start + name_size] == b"GNU\0":
                if desc_start + desc_size > len(data):
                    raise BinaryError("truncated build-id note")
                return data[desc_start:desc_start + desc_size].hex()
            cursor = desc_start + (desc_size + 3) // 4 * 4
    return None


@dataclasses.dataclass(frozen=True)
class _Pe:
    data: bytes
    directories: list[tuple[int, int]]
    # (virtual address, virtual size, raw size, raw offset) per section.
    sections: list[tuple[int, int, int, int]]

    def offset(self, rva: int) -> int:
        for address, virtual_size, raw_size, raw_offset in self.sections:
            if address <= rva < address + max(virtual_size, raw_size):
                return raw_offset + rva - address
        raise BinaryError(f"RVA {rva:#x} lies in no section")

    def directory(self, index: int) -> tuple[int, int] | None:
        if index >= len(self.directories) or self.directories[index] == (0, 0):
            return None
        return self.directories[index]


def _pe_offset(data: bytes) -> int:
    if data[:2] != b"MZ":
        raise BinaryError("not a PE file")
    (pe_offset,) = _unpack("<I", data, 0x3C)
    if data[pe_offset:pe_offset + 4] != b"PE\0\0":
        raise BinaryError("not a PE file: no PE signature")
    return pe_offset


def _read_pe(data: bytes) -> _Pe:
    pe_offset = _pe_offset(data)
    section_count, optional_size = _unpack("<H12xH", data, pe_offset + 6)
    optional = pe_offset + 24
    (magic,) = _unpack("<H", data, optional)
    if magic == 0x10B:
        directory_count_at = 92
    elif magic == 0x20B:
        directory_count_at = 108
    else:
        raise BinaryError(f"unknown PE optional header magic {magic:#x}")
    (directory_count,) = _unpack("<I", data, optional + directory_count_at)
    directories = [_unpack("<II", data, optional + directory_count_at + 4 + 8 * index) for index in range(directory_count)]
    sections: list[tuple[int, int, int, int]] = []
    for index in range(section_count):
        virtual_size, address, raw_size, raw_offset = _unpack("<IIII", data, optional + optional_size + 40 * index + 8)
        sections.append((address, virtual_size, raw_size, raw_offset))
    return _Pe(data=data, directories=[(rva, size) for rva, size in directories], sections=sections)


@dataclasses.dataclass(frozen=True)
class PdbId:
    """What a PDB must carry to belong to a PE file: the CodeView GUID and age."""

    guid: str
    age: int


def _debug_entries(data: bytes) -> list[tuple[int, bytes]]:
    """A PE file's debug directory entries, each its type and its data. Raises BinaryError for anything but a PE file."""
    pe = _read_pe(data)
    directory = pe.directory(_PE_DEBUG_DIRECTORY)
    if directory is None:
        return []
    rva, size = directory
    start = pe.offset(rva)
    entries: list[tuple[int, bytes]] = []
    for entry in range(size // 28):
        entry_type, data_size, _, raw_offset = _unpack("<IIII", data, start + 28 * entry + 12)
        entries.append((entry_type, data[raw_offset:raw_offset + data_size]))
    return entries


def embedded_portable_pdb(data: bytes) -> bytes | None:
    """The portable PDB a PE file carries inside it (DebugType embedded: an MPDB record holding the PDB deflated), decompressed; None when it carries none. Raises BinaryError for anything but a PE file, or a record this can't inflate."""
    for entry_type, record in _debug_entries(data):
        if entry_type != _IMAGE_DEBUG_TYPE_EMBEDDED_PORTABLE_PDB:
            continue
        if record[:4] != b"MPDB" or len(record) < 8:
            raise BinaryError("an embedded portable PDB record without its MPDB header")
        (size,) = _unpack("<I", record, 4)
        try:
            pdb = zlib.decompress(record[8:], -15)
        except zlib.error as error:
            raise BinaryError(f"an embedded portable PDB that doesn't inflate: {error}") from error
        if len(pdb) != size:
            raise BinaryError(f"an embedded portable PDB of {len(pdb)} bytes where its header says {size}")
        return pdb
    return None


def pe_pdb_id(data: bytes) -> PdbId | None:
    """A PE file's CodeView (RSDS) record; None when its debug directory has none. Raises BinaryError for anything but a PE file."""
    for entry_type, record in _debug_entries(data):
        if entry_type != _IMAGE_DEBUG_TYPE_CODEVIEW or record[:4] != b"RSDS":
            continue
        if len(record) < 24:
            raise BinaryError("truncated CodeView record")
        (age,) = _unpack("<I", record, 20)
        return PdbId(guid=str(uuid.UUID(bytes_le=record[4:20])), age=age)
    return None


_MSF_MAGIC = b"Microsoft C/C++ MSF 7.00\r\n\x1aDS\0\0\0"


def native_pdb_guid(data: bytes) -> str:
    """The GUID of a native PDB, which the CodeView record of the PE file it belongs to names (PdbId.guid). An MSF file: blocks, whose directory lists each stream's size and then its blocks; the GUID is in stream 1, after its version, signature and age. Raises BinaryError for any other file, a portable PDB included."""
    if data[:len(_MSF_MAGIC)] != _MSF_MAGIC:
        raise BinaryError("not a native PDB")
    block_size, _, _, directory_size, _, map_block = _unpack("<6I", data, len(_MSF_MAGIC))
    directory_blocks = _unpack(f"<{(directory_size + block_size - 1) // block_size}I", data, map_block * block_size)
    directory = b"".join(data[block * block_size:(block + 1) * block_size] for block in directory_blocks)
    (stream_count,) = _unpack("<I", directory, 0)
    sizes = _unpack(f"<{stream_count}I", directory, 4)
    if stream_count < 2 or sizes[1] < 28:
        raise BinaryError("a native PDB without its info stream")
    # A stream that was deleted has size -1 and no blocks.
    before = 0 if sizes[0] == 0xFFFFFFFF else (sizes[0] + block_size - 1) // block_size
    (info_block,) = _unpack("<I", directory, 4 + 4 * stream_count + 4 * before)
    guid = data[info_block * block_size + 12:info_block * block_size + 28]
    if len(guid) != 16:
        raise BinaryError("truncated native PDB")
    return str(uuid.UUID(bytes_le=guid))


def portable_pdb_guid(data: bytes) -> str:
    """The GUID of a portable PDB, which the CodeView record of the assembly it belongs to names (PdbId.guid). Raises BinaryError for any other file."""
    streams = _metadata_streams(data, 0)
    if b"#Pdb" not in streams:
        raise BinaryError("metadata without a #Pdb stream")
    offset, _ = streams[b"#Pdb"]
    if len(data) < offset + 16:
        raise BinaryError("truncated portable PDB")
    return str(uuid.UUID(bytes_le=data[offset:offset + 16]))


def _metadata_streams(data: bytes, root: int) -> dict[bytes, tuple[int, int]]:
    """The streams of the ECMA-335 metadata whose root (its BSJB signature) is at `root`: each name with its absolute offset and size."""
    signature, version_length = _unpack("<I8xI", data, root)
    if signature != _METADATA_SIGNATURE:
        raise BinaryError("no metadata signature where the metadata should start")
    cursor = root + 16 + version_length
    (stream_count,) = _unpack("<2xH", data, cursor)
    cursor += 4
    streams: dict[bytes, tuple[int, int]] = {}
    for _ in range(stream_count):
        offset, size = _unpack("<II", data, cursor)
        try:
            name_end = data.index(b"\0", cursor + 8)
        except ValueError as error:
            raise BinaryError("truncated metadata stream header") from error
        streams[data[cursor + 8:name_end]] = (root + offset, size)
        cursor = cursor + 8 + (name_end - cursor - 8 + 4) // 4 * 4
    return streams


def assembly_mvid(data: bytes) -> str | None:
    """A .NET assembly's MVID, from its metadata's Module table; None for a PE file that isn't managed. Raises BinaryError for anything but a PE file, or metadata this can't read."""
    pe = _read_pe(data)
    clr = pe.directory(_PE_CLR_DIRECTORY)
    if clr is None:
        return None
    metadata_rva, _ = _unpack("<II", data, pe.offset(clr[0]) + 8)
    streams = _metadata_streams(data, pe.offset(metadata_rva))
    if b"#~" not in streams or b"#GUID" not in streams:
        raise BinaryError("metadata without a compressed tables stream (#~) and a #GUID heap")
    tables = streams[b"#~"][0]
    (heap_sizes,) = _unpack("<B", data, tables + 6)
    (valid,) = _unpack("<Q", data, tables + 8)
    if not valid & 1:
        raise BinaryError("metadata without a Module table")
    row_counts = bin(valid).count("1")
    module_row = tables + 24 + 4 * row_counts
    # The Module row: Generation (2 bytes), Name (a #Strings index), Mvid (a #GUID index, 1-based).
    string_size = 4 if heap_sizes & 1 else 2
    guid_format = "<I" if heap_sizes & 2 else "<H"
    (mvid_index,) = _unpack(guid_format, data, module_row + 2 + string_size)
    if mvid_index == 0:
        return None
    guid_start = streams[b"#GUID"][0] + 16 * (mvid_index - 1)
    return str(uuid.UUID(bytes_le=data[guid_start:guid_start + 16]))


# ECMA-335 II.22 table numbers this reads, and the tables each coded index the rows before CustomAttribute use can point into (II.24.2.6), in tag order; None for a tag no table has.
_MODULE, _TYPE_REF, _TYPE_DEF, _FIELD_PTR, _FIELD, _METHOD_PTR, _METHOD_DEF, _PARAM_PTR, _PARAM, _INTERFACE_IMPL, _MEMBER_REF, _CONSTANT, _CUSTOM_ATTRIBUTE = range(13)
_ASSEMBLY = 0x20
_RESOLUTION_SCOPE = (_MODULE, 0x1A, 0x23, _TYPE_REF)
_TYPE_DEF_OR_REF = (_TYPE_DEF, _TYPE_REF, 0x1B)
_MEMBER_REF_PARENT = (_TYPE_DEF, _TYPE_REF, 0x1A, _METHOD_DEF, 0x1B)
_HAS_CONSTANT = (_FIELD, _PARAM, 0x17)
_HAS_CUSTOM_ATTRIBUTE = (_METHOD_DEF, _FIELD, _TYPE_REF, _TYPE_DEF, _PARAM, _INTERFACE_IMPL, _MEMBER_REF, _MODULE, 0x0E, 0x17, 0x14, 0x11, 0x1A, 0x1B, _ASSEMBLY, 0x23, 0x26, 0x27, 0x28, 0x2A, 0x2C, 0x2B)
_CUSTOM_ATTRIBUTE_TYPE: tuple[int | None, ...] = (None, None, _METHOD_DEF, _MEMBER_REF, None)


def assembly_debugging_modes(data: bytes) -> int | None:
    """The DebuggingModes a .NET assembly's own [assembly: DebuggableAttribute] carries, which the compiler sets from whether it optimized (DisableOptimizations, 0x100, only when it didn't); None for an assembly without one. Raises BinaryError for anything but a managed PE file, or metadata this can't read."""
    pe = _read_pe(data)
    clr = pe.directory(_PE_CLR_DIRECTORY)
    if clr is None:
        raise BinaryError("not a .NET assembly: no CLR header")
    metadata_rva, _ = _unpack("<II", data, pe.offset(clr[0]) + 8)
    streams = _metadata_streams(data, pe.offset(metadata_rva))
    if any(name not in streams for name in (b"#~", b"#Strings", b"#Blob")):
        raise BinaryError("metadata without its tables stream (#~), #Strings heap or #Blob heap")
    tables = streams[b"#~"][0]
    (heap_sizes,) = _unpack("<B", data, tables + 6)
    (valid,) = _unpack("<Q", data, tables + 8)
    rows = [0] * 64
    cursor = tables + 24
    for table in range(64):
        if valid >> table & 1:
            (rows[table],) = _unpack("<I", data, cursor)
            cursor += 4
    if heap_sizes & 0x40:
        # The undocumented extra-data flag: four more bytes before the rows.
        cursor += 4
    string, guid, blob = (4 if heap_sizes & bit else 2 for bit in (1, 2, 4))

    def index(table: int) -> int:
        return 2 if rows[table] < 1 << 16 else 4

    def coded(targets: tuple[int | None, ...]) -> int:
        bits = (len(targets) - 1).bit_length()
        return 2 if max(rows[table] for table in targets if table is not None) < 1 << (16 - bits) else 4

    # Each table's row size up to CustomAttribute (II.22), which is all that lies before it.
    sizes = {
        _MODULE: 2 + string + 3 * guid,
        _TYPE_REF: coded(_RESOLUTION_SCOPE) + 2 * string,
        _TYPE_DEF: 4 + 2 * string + coded(_TYPE_DEF_OR_REF) + index(_FIELD) + index(_METHOD_DEF),
        _FIELD_PTR: index(_FIELD),
        _FIELD: 2 + string + blob,
        _METHOD_PTR: index(_METHOD_DEF),
        _METHOD_DEF: 8 + string + blob + index(_PARAM),
        _PARAM_PTR: index(_PARAM),
        _PARAM: 4 + string,
        _INTERFACE_IMPL: index(_TYPE_DEF) + coded(_TYPE_DEF_OR_REF),
        _MEMBER_REF: coded(_MEMBER_REF_PARENT) + string + blob,
        _CONSTANT: 2 + coded(_HAS_CONSTANT) + blob,
    }
    starts: dict[int, int] = {}
    for table in range(_CUSTOM_ATTRIBUTE):
        starts[table] = cursor
        cursor += rows[table] * sizes[table]

    def read(offset: int, size: int) -> int:
        return _unpack("<H" if size == 2 else "<I", data, offset)[0]

    def name(string_index: int) -> bytes:
        start = streams[b"#Strings"][0] + string_index
        return data[start:data.index(b"\0", start)]

    def type_ref_name(row: int) -> tuple[bytes, bytes]:
        """A TypeRef's namespace and name."""
        at = starts[_TYPE_REF] + (row - 1) * sizes[_TYPE_REF] + coded(_RESOLUTION_SCOPE)
        return name(read(at + string, string)), name(read(at, string))

    parent_size, type_size = coded(_HAS_CUSTOM_ATTRIBUTE), coded(_CUSTOM_ATTRIBUTE_TYPE)
    for row in range(rows[_CUSTOM_ATTRIBUTE]):
        at = cursor + row * (parent_size + type_size + blob)
        parent = read(at, parent_size)
        if parent & 0x1F != _HAS_CUSTOM_ATTRIBUTE.index(_ASSEMBLY):
            continue
        constructor = read(at + parent_size, type_size)
        # The compiler's DebuggableAttribute is always the framework's, so its constructor is a MemberRef on a TypeRef.
        if _CUSTOM_ATTRIBUTE_TYPE[constructor & 0x7] != _MEMBER_REF:
            continue
        member_parent = read(starts[_MEMBER_REF] + ((constructor >> 3) - 1) * sizes[_MEMBER_REF], coded(_MEMBER_REF_PARENT))
        if _MEMBER_REF_PARENT[member_parent & 0x7] != _TYPE_REF or type_ref_name(member_parent >> 3) != (b"System.Diagnostics", b"DebuggableAttribute"):
            continue
        value = _blob(data, streams[b"#Blob"][0], read(at + parent_size + type_size, blob))
        # The prolog, then the DebuggingModes constructor's one int32 (the bool, bool constructor's older form isn't what compilers emit).
        if len(value) < 6 or value[:2] != b"\x01\x00":
            raise BinaryError("a DebuggableAttribute whose value isn't the DebuggingModes constructor's")
        return _unpack("<i", value, 2)[0]
    return None


def _compressed_uint(data: bytes, offset: int) -> tuple[int, int]:
    """An ECMA-335 compressed unsigned integer at `offset` (II.23.2): its value and the offset just past it."""
    (first,) = _unpack("<B", data, offset)
    if first & 0x80 == 0:
        return first, offset + 1
    if first & 0xC0 == 0x80:
        (second,) = _unpack("<B", data, offset + 1)
        return (first & 0x3F) << 8 | second, offset + 2
    if first & 0xE0 == 0xC0:
        rest = _unpack(">I", data, offset)[0] & 0x1FFFFFFF
        return rest, offset + 4
    raise BinaryError(f"malformed compressed integer at {offset}")


def _blob(data: bytes, heap: int, index: int) -> bytes:
    length, start = _compressed_uint(data, heap + index)
    if start + length > len(data):
        raise BinaryError("a blob runs past the end of the file")
    return data[start:start + length]


def portable_pdb_documents(data: bytes) -> list[str] | None:
    """A portable PDB's document names, from its Document table (the Portable PDB format's table 0x30), each joined from the separator and parts its blob stores; None for a file that isn't a portable PDB. Raises BinaryError for a portable PDB this can't read."""
    if data[:4] != struct.pack("<I", _METADATA_SIGNATURE):
        return None
    streams = _metadata_streams(data, 0)
    if b"#Pdb" not in streams:
        return None
    if b"#~" not in streams:
        raise BinaryError("a portable PDB without a compressed tables stream (#~)")
    tables = streams[b"#~"][0]
    (heap_sizes,) = _unpack("<B", data, tables + 6)
    (valid,) = _unpack("<Q", data, tables + 8)
    if not valid & (1 << _PDB_DOCUMENT_TABLE):
        return []
    if valid & ((1 << _PDB_DOCUMENT_TABLE) - 1):
        raise BinaryError("a portable PDB whose tables stream holds type-system tables before its Document table")
    (document_count,) = _unpack("<I", data, tables + 24)
    rows = tables + 24 + 4 * bin(valid).count("1")
    # The Document row: Name (a #Blob index), HashAlgorithm (a #GUID index), Hash (a #Blob index), Language (a #GUID index).
    blob_format = "<I" if heap_sizes & 4 else "<H"
    guid_size = 4 if heap_sizes & 2 else 2
    blob_size = struct.calcsize(blob_format)
    row_size = 2 * blob_size + 2 * guid_size
    if document_count and b"#Blob" not in streams:
        raise BinaryError("a portable PDB with documents but no #Blob heap")
    blobs = streams[b"#Blob"][0] if b"#Blob" in streams else 0
    names: list[str] = []
    for row in range(document_count):
        (name_index,) = _unpack(blob_format, data, rows + row * row_size)
        name = _blob(data, blobs, name_index)
        if not name:
            names.append("")
            continue
        separator = name[:1] if name[0] != 0 else b""
        parts: list[bytes] = []
        cursor = 1
        while cursor < len(name):
            part_index, cursor = _compressed_uint(name, cursor)
            parts.append(_blob(data, blobs, part_index) if part_index else b"")
        try:
            names.append(separator.join(parts).decode("utf-8"))
        except UnicodeDecodeError as error:
            raise BinaryError(f"a document name that isn't UTF-8: {error}") from error
    return names
