"""The build machine's paths, and the scan that keeps them out of an export (tools/lib/export.py): one derivation of the machine's roots (machine_roots) feeds rustc's path remaps (remap_flags), the Windows export's linker stage (src/export-link, link_env) and the needles the scan looks for, so the three agree by construction.

The scan reads every file of an export's game/ and symbols/ for a root of this machine or the user's name as a path component, as UTF-8 and as UTF-16LE (the encoding Windows debug files keep paths in), with / and \\ separators and JSON's escaped \\\\, case-insensitively on Windows. A portable PDB's document names are decoded first, since the format stores each one in separate parts. A file byte-identical to a provisioned prebuilt is upstream's and exempt: its own build paths can coincide with ours (a container's /root/.cargo). So can those in a published NuGet package (without_published)."""

import dataclasses
import gzip
import hashlib
import os
import re
import sys
import tempfile
from collections.abc import Iterable

from lib import binaryid
from lib import cargodirs
from lib import patchedcrates
from lib import provision

# How many hits a file reports before the rest are counted, so one leaking PDB doesn't bury the others.
_HITS_PER_FILE = 5
_CONTEXT_BYTES = 40
_ENCODINGS = ("utf-8", "utf-16-le")
_SUPERUSER = "root"


@dataclasses.dataclass(frozen=True)
class MachineRoots:
    """The folders of this machine whose paths must not reach an export, and the user's name."""

    checkout: str
    # The checkout a worktree belongs to, whose .tools/ a worktree's links lead into.
    main_checkout: str
    home: str
    cargo_home: str
    rustup_home: str
    # The pinned toolchain's sysroot, under rustup_home when rustup installed it.
    toolchain: str
    # The export's own build dir (cargodirs.export_build_dir), when a build dir is configured.
    build_dir: str | None
    # The tool's user-wide cache, where a user-wide install puts prebuilts (wgpu-native) the link names.
    user_cache: str
    # None when the OS has no name for this user (a container's bare uid).
    username: str | None

    def link_roots(self) -> list[tuple[str, str]]:
        """The roots the Windows export's linker stages (src/export-link): each folder rustc hands the linker inputs from, under a name of its own."""
        roots = [("checkout", self.checkout), ("cargo", self.cargo_home), ("toolchain", self.toolchain), ("cache", self.user_cache)]
        return roots + ([("build", self.build_dir)] if self.build_dir is not None else [])

    def needle_roots(self) -> list[str]:
        """The roots the scan looks for: the link roots' folders, which rustc's remaps and the linker stage map out, and the folders above them that name the user."""
        roots = [self.checkout, self.main_checkout, self.home, self.cargo_home, self.rustup_home, self.toolchain, self.user_cache]
        return roots + ([self.build_dir] if self.build_dir is not None else [])


def username() -> str | None:
    """This user's name as the OS knows it, or None for a POSIX uid with no account name (a container run as a bare uid), which names nobody."""
    if sys.platform == "win32":
        return os.getlogin()
    import pwd

    try:
        return pwd.getpwuid(os.getuid()).pw_name
    except KeyError:
        return None


def machine_roots(checkout: str, main_checkout: str, toolchain: str, build_dir: str | None, env: dict[str, str]) -> MachineRoots:
    """This machine's roots: the checkout and its main checkout, home, cargo's and rustup's homes as `env` sets them (their defaults under home otherwise), the toolchain's sysroot, the export's build dir, the tool's user cache and the user's name."""
    home = os.path.expanduser("~")
    return MachineRoots(
        checkout=checkout,
        main_checkout=main_checkout,
        home=home,
        cargo_home=cargodirs.cargo_home(env),
        rustup_home=env.get("RUSTUP_HOME") or os.path.join(home, ".rustup"),
        toolchain=toolchain,
        build_dir=build_dir,
        user_cache=provision.user_cache_root(),
        username=username(),
    )


def remap_flags(roots: MachineRoots, target_dir: str) -> list[str]:
    """An export build's rustc path remaps (cargodirs.remap_flags) from the machine's roots: the workspace, the export's target dir and build dir, cargo's home, the toolchain's std sources and the patched crates' trees in either install root."""
    rust_src = os.path.join(roots.toolchain, "lib", "rustlib", "src", "rust")
    return cargodirs.remap_flags(cargodirs.workspace_root(roots.checkout), target_dir, roots.build_dir, roots.cargo_home, rust_src, patchedcrates.trees_dirs(roots.main_checkout, roots.user_cache))


def link_stages_dir() -> str:
    return os.path.join(tempfile.gettempdir(), "buckminster-export-link-stages")


LINK_ROOTS_VAR = "BUCKMINSTER_EXPORT_LINK_ROOTS"
LINK_LLD_VAR = "BUCKMINSTER_EXPORT_LINK_LLD"
LINK_STAGES_VAR = "BUCKMINSTER_EXPORT_LINK_STAGES"


def link_env(roots: MachineRoots, host: str) -> dict[str, str]:
    """The Windows export linker's environment (src/export-link): the roots it stages, the toolchain's rust-lld for `host`, and where it makes its staging folders: the temp folder, outside every root it stages, so no link leads back into a stage."""
    lld = os.path.join(roots.toolchain, "lib", "rustlib", host, "bin", "rust-lld" + (".exe" if "-windows-" in host else ""))
    return {
        LINK_ROOTS_VAR: "\x1f".join(f"{name}={os.path.normpath(path)}" for name, path in roots.link_roots()),
        LINK_LLD_VAR: lld,
        LINK_STAGES_VAR: link_stages_dir(),
    }


@dataclasses.dataclass(frozen=True)
class Needles:
    """What the scan looks for: absolute roots (each spelling a path can take on this machine) and the user's name as a path component."""

    roots: tuple[str, ...]
    username: str | None
    # Windows paths match whatever their case.
    case_insensitive: bool


def _short_path(path: str) -> str | None:
    """A Windows path's 8.3 short form, which %TEMP% and old tools write; None for a folder that doesn't exist (yet), which has none."""
    if sys.platform != "win32":
        raise RuntimeError("8.3 short names are Windows-only")
    import ctypes

    if not os.path.exists(path):
        return None
    buffer = ctypes.create_unicode_buffer(32768)
    length = ctypes.windll.kernel32.GetShortPathNameW(path, buffer, len(buffer))
    if length == 0 or length >= len(buffer):
        raise ctypes.WinError()
    return buffer.value


def needles(roots: MachineRoots, case_insensitive: bool) -> tuple[Needles, list[str]]:
    """The needles for `roots`, with each root's real path (and on Windows its 8.3 short form) where that differs, and notes on what names no user and so isn't looked for: a root that is a filesystem root or the temp folder (a container's HOME=/tmp), a user the OS has no name for, and the superuser's name."""
    def key(path: str) -> str:
        return os.path.normcase(path) if case_insensitive else path

    shared = {key(os.path.normpath(tempfile.gettempdir()))}
    notes: list[str] = []
    found: dict[str, str] = {}
    for root in roots.needle_roots():
        root = os.path.normpath(os.path.abspath(root))
        variants = [root, os.path.realpath(root)]
        if sys.platform == "win32":
            variants += [short for short in [_short_path(root)] if short is not None]
        for variant in variants:
            variant = os.path.normpath(variant)
            if os.path.dirname(variant) == variant or key(variant) in shared:
                notes.append(f"{variant} isn't looked for: a shared folder names no user")
                continue
            found.setdefault(key(variant), variant)
    username = roots.username
    if username is None:
        notes.append("the user's name isn't looked for: the OS has no name for this user")
    elif username == _SUPERUSER:
        # root is a component of ordinary non-path strings (D-Bus object paths such as /org/a11y/atspi/accessible/root/ in the engine's own library), and names no person; its home, /root, stays a needle.
        notes.append(f"the user's name {username} isn't looked for: the superuser names no person")
        username = None
    return Needles(roots=tuple(sorted(found.values())), username=username, case_insensitive=case_insensitive), sorted(set(notes))


@dataclasses.dataclass(frozen=True)
class Surroundings:
    """The bytes a hit is in, enough to hold its whole path (_whole_path), where in them it starts, and their encoding."""

    data: bytes
    start: int
    encoding: str


@dataclasses.dataclass(frozen=True)
class Leak:
    """One hit: the file (relative to the scanned folder, / separated), what was found in it, how it was read, where, and the bytes around it, for a person to read and for finding its whole path."""

    path: str
    needle: str
    encoding: str
    offset: int
    context: str
    surroundings: Surroundings

    def __str__(self) -> str:
        return f"{self.path} names {self.needle} ({self.encoding}, at byte {self.offset}: {self.context})"


@dataclasses.dataclass(frozen=True)
class Unscannable:
    """A file the scan can't read for paths, which is refused rather than passed."""

    path: str
    reason: str

    def __str__(self) -> str:
        return f"{self.path} can't be scanned: {self.reason}"


Problem = Leak | Unscannable

_NAME_BYTE = rb"A-Za-z0-9._\-"


def _char(char: str, encoding: str, case_insensitive: bool) -> bytes:
    variants = sorted({char, char.lower(), char.upper()} if case_insensitive else {char})
    encoded = [re.escape(variant.encode(encoding)) for variant in variants if len(variant) == 1]
    return encoded[0] if len(encoded) == 1 else b"(?:" + b"|".join(encoded) + b")"


def _separator(encoding: str) -> bytes:
    """/, \\, or JSON's escaped \\\\."""
    slash = re.escape("/".encode(encoding))
    backslash = re.escape("\\".encode(encoding))
    return b"(?:" + slash + b"|" + backslash + b"(?:" + backslash + b")?)"


def _component(text: str, encoding: str, case_insensitive: bool) -> bytes:
    return b"".join(_char(char, encoding, case_insensitive) for char in text)


def _not_name_char(encoding: str) -> bytes:
    """What may follow a root: anything that can't continue its last name (so /home/ben doesn't match /home/benjamin)."""
    if encoding == "utf-8":
        return b"(?![" + _NAME_BYTE + rb"\x80-\xff])"
    return b"(?![" + _NAME_BYTE + rb"]\x00|[\x00-\xff][\x01-\xff])"


def _root_pattern(root: str, encoding: str, case_insensitive: bool) -> bytes:
    parts = [part for part in re.split(r"[\\/]", root)]
    return _separator(encoding).join(_component(part, encoding, case_insensitive) for part in parts) + _not_name_char(encoding)


def _patterns(needles: Needles, encoding: str) -> list[tuple[str, re.Pattern[bytes]]]:
    found = [(root, re.compile(_root_pattern(root, encoding, needles.case_insensitive))) for root in needles.roots]
    if needles.username is not None:
        separator = _separator(encoding)
        name = separator + _component(needles.username, encoding, needles.case_insensitive) + separator
        found.append((f"the user's name {needles.username} as a path component", re.compile(name)))
    return found


# How far each way from a hit its path is read, beyond what a path can be.
_PATH_BYTES = 4096
# A run of a path's characters, forwards and with its bytes reversed. What ends one is a control character (a string's NUL terminator) or a quote (JSON), and in UTF-16 also a character whose low byte is 0 or 1, since .NET ends each string literal with such a byte and starts the next at any offset. The rare name holding one is read as ending there, so two paths that differ only past it count as one.
_PATH_RUNS = {
    "utf-8": (re.compile(rb"[^\x00-\x1f\x7f\"]*"), re.compile(rb"[^\x00-\x1f\x7f\"]*")),
    "utf-16-le": (re.compile(rb"(?s:(?![\x02-\x1f\x7f\"]\x00)[^\x00\x01].)*"), re.compile(rb"(?s:(?!\x00[\x02-\x1f\x7f\"]).[^\x00\x01])*")),
}


def _whole_path(around: Surroundings) -> bytes | None:
    """The path that a hit is in, from its start to its end, as bytes; None when it's longer than a path can be."""
    forwards, backwards = _PATH_RUNS[around.encoding]
    after = forwards.match(around.data, around.start)
    before = backwards.match(around.data[:around.start][::-1])
    assert after is not None and before is not None
    path = before[0][::-1] + after[0]
    return path if len(path) < _PATH_BYTES else None


def _hits(path: str, data: bytes, needles: Needles, encoding_label: str | None) -> list[Leak]:
    hits: list[Leak] = []
    for encoding in _ENCODINGS:
        for needle, pattern in _patterns(needles, encoding):
            for match in pattern.finditer(data):
                start = max(0, match.start() - _CONTEXT_BYTES)
                before = max(0, match.start() - _PATH_BYTES)
                context = data[start:match.end() + _CONTEXT_BYTES].decode(encoding, errors="replace")
                hits.append(Leak(path=path, needle=needle, encoding=encoding_label or encoding, offset=match.start(), context=repr(context), surroundings=Surroundings(data=data[before:match.start() + _PATH_BYTES], start=match.start() - before, encoding=encoding)))
    return hits


def file_identity(path: str) -> tuple[int, str]:
    """A file's size and SHA-256, what an exemption matches on."""
    with open(path, "rb") as handle:
        data = handle.read()
    return len(data), hashlib.sha256(data).hexdigest()


def exemptions(paths: list[str]) -> frozenset[tuple[int, str]]:
    """The identities of the prebuilt files whose byte-identical copies are upstream's and exempt."""
    return frozenset(file_identity(path) for path in paths)


def _pdb_document_hits(relative: str, pdb: bytes, needles: Needles, where: str) -> list[Problem]:
    try:
        documents = binaryid.portable_pdb_documents(pdb)
    except binaryid.BinaryError as error:
        return [Unscannable(path=relative, reason=f"its {where} document names can't be read ({error})")]
    return [hit for document in documents or [] for hit in _hits(relative, document.encode("utf-8"), needles, f"{where} document name")]


def scan_file(relative: str, data: bytes, needles: Needles) -> list[Problem]:
    """Every hit in one file's bytes; in a portable PDB's document names, which it stores in parts; and in a PE file's embedded portable PDB, which it stores deflated."""
    problems: list[Problem] = list(_hits(relative, data, needles, None))
    problems += _pdb_document_hits(relative, data, needles, "portable PDB")
    if data[:2] != b"MZ":
        return problems
    try:
        embedded = binaryid.embedded_portable_pdb(data)
    except binaryid.BinaryError as error:
        if b"MPDB" in data:
            return problems + [Unscannable(path=relative, reason=f"its embedded portable PDB can't be read ({error})")]
        # Without an MPDB record anywhere in it, a file that merely starts like a PE image (a DOS executable, data that happens to start with MZ) embeds nothing.
        return problems
    if embedded is not None:
        problems += _hits(relative, embedded, needles, "embedded portable PDB")
        problems += _pdb_document_hits(relative, embedded, needles, "embedded portable PDB")
    return problems


def scan(root: str, needles: Needles, exempt: frozenset[tuple[int, str]]) -> list[Problem]:
    """Every file under `root` that names a needle, sorted by path. A file byte-identical to an exempt one is skipped. A compressed web sibling (.br, .gz) beside its plain file is covered by it; a .gz alone is decompressed and read, and a .br alone is refused, since nothing here decodes brotli."""
    exempt_sizes = {size for size, _ in exempt}
    problems: list[Problem] = []
    for directory, subdirectories, names in os.walk(root):
        subdirectories.sort()
        for name in sorted(names):
            path = os.path.join(directory, name)
            relative = os.path.relpath(path, root).replace(os.sep, "/")
            stem, extension = os.path.splitext(path)
            if extension in (".br", ".gz") and os.path.isfile(stem):
                continue
            with open(path, "rb") as handle:
                data = handle.read()
            if len(data) in exempt_sizes and (len(data), hashlib.sha256(data).hexdigest()) in exempt:
                continue
            if extension == ".br":
                problems.append(Unscannable(path=relative, reason="it is brotli-compressed with no plain copy beside it"))
                continue
            if extension == ".gz":
                try:
                    data = gzip.decompress(data)
                except (OSError, EOFError) as error:
                    problems.append(Unscannable(path=relative, reason=f"it doesn't decompress ({error})"))
                    continue
            problems += scan_file(relative, data, needles)
    return problems


def without_published(problems: list[Problem], published: Iterable[bytes], needles: Needles) -> list[Problem]:
    """The problems that aren't paths which the `published` files, those of packages that everyone can download, already name whole: shipping one tells nobody anything new. Such a path comes from the machine that built the package, whose folders can be named as this one's are (every GitHub runner's home is /home/runner). The path is matched rather than the file, as a prebuilt's is, because a build rewrites a package's assemblies (trimming, ReadyToRun, the web's modules), and so that any other path in them is still found."""
    known = {_whole_path(hit.surroundings) for data in published for hit in scan_file("", data, needles) if isinstance(hit, Leak)} - {None}
    return [problem for problem in problems if not (isinstance(problem, Leak) and _whole_path(problem.surroundings) in known)]


def describe(problems: list[Problem]) -> list[str]:
    """One line per problem, at most a few per file with a count of the rest, so one leaking debug file doesn't bury the others."""
    lines: list[str] = []
    by_path: dict[str, list[Problem]] = {}
    for problem in problems:
        by_path.setdefault(problem.path, []).append(problem)
    for path in sorted(by_path):
        found = by_path[path]
        lines += [str(problem) for problem in found[:_HITS_PER_FILE]]
        if len(found) > _HITS_PER_FILE:
            lines.append(f"{path}: {len(found) - _HITS_PER_FILE} more hits")
    return lines
