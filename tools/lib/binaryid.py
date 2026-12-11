"""The identities that tie a shipped binary to its debug files, read from the binary itself, so an export's record (tools/lib/export.py) names what a reported trace has to be matched against: an ELF file's GNU build-id, a PE file's CodeView record (the GUID and age its PDB carries), and a .NET assembly's module version id (MVID). It also reads a portable PDB's document names, which the export's leak scan checks (tools/lib/pathleaks.py)."""

import dataclasses
import struct
import uuid
import zlib

_ELF_MAGIC = b"\x7fELF"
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


def _read_pe(data: bytes) -> _Pe:
    if data[:2] != b"MZ":
        raise BinaryError("not a PE file")
    (pe_offset,) = _unpack("<I", data, 0x3C)
    if data[pe_offset:pe_offset + 4] != b"PE\0\0":
        raise BinaryError("not a PE file: no PE signature")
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
