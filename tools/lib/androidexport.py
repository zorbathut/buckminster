"""An Android export's package: the app bundle Google Play takes, or an APK that installs directly. .NET's android workload builds it from the same generated project as a development app (androidapp.package), as a release: .NET's own libraries trimmed, all C# compiled ahead of time and compressed into one file, the assembly store. What reads loose files in another export, such as the check for paths of this machine, would pass over that without seeing anything, so unpack takes the package apart again."""

import enum
import glob
import os
import struct
import zipfile
from dataclasses import dataclass

from lib import androidapp
from lib import androidprocessor
from lib import androidsigning
from lib import appinfo
from lib import lanes
from lib import projectgen
from lib import provision
from lib import util

# What an exported app runs on: phones.
PROCESSOR = androidprocessor.PHONE
_STORE = "libassembly-store.so"
# The store's layout that read_store knows, in the low half of its version field; the rest names the processor.
_STORE_VERSION = 3
# Google Play takes about 200 MB for the part of a game that every player downloads.
_NEAR_PLAY_LIMIT = 150_000_000

INCOMPLETE = "Android exports are incomplete, and good for very early prototypes only: a game has no folder of its own to save in yet, Android backs up whatever it saves to the player's Google account, and where saves go will change, so don't publish a game that saves."


class Format(enum.Enum):
    """Each by its file's extension, which .NET's workload also calls it by."""

    BUNDLE = "aab"
    APK = "apk"

    @property
    def root(self) -> str:
        """The folder in the package that holds what an APK holds at its top."""
        return "base/" if self is Format.BUNDLE else ""


def missing(app: appinfo.App) -> list[str]:
    """The fields of project.xml's <app> that an export needs and it doesn't have."""
    values = {"id": app.id, "version": app.version, "build": app.build, "icon": app.icon}
    return [f"<{name}>" for name, value in values.items() if value is None]


def notes(package: str, format: Format, key: androidsigning.Key) -> list[str]:
    """What the developer should know of an export just made."""
    found = [INCOMPLETE]
    if format is Format.BUNDLE:
        found.append("Google Play signs what players get with the app's key, which it makes and keeps unless you give it one, and this bundle's key only proves that an upload is yours. A game installed from Google Play and an APK you signed can then never replace each other: a player who moves between them loses their saves.")
        if (size := os.path.getsize(package)) >= _NEAR_PLAY_LIMIT:
            found.append(f"The bundle is {size / 1e6:.0f} MB, and Google Play refuses a game of which players would download more than about 200 MB at once.")
    try:
        if androidsigning.kept_by_git(key.keystore):
            found.append(f"{key.keystore}, your key, is in a git repository that would keep it: whoever gets the repository gets the key. Keep it outside, or have git ignore it.")
    except util.GitError as error:
        found.append(f"{key.keystore}, your key, is in a git repository, and whether that would keep it can't be told: {error}")
    return found


@dataclass(frozen=True)
class Package:
    """A package as the workload built it, unsigned, and what it left beside it."""

    path: str
    # Every referenced project's assembly and PDB, before trimming.
    output_dir: str


def build(layout: projectgen.Layout, engine_root: str, tools: androidapp.Tools, format: Format, lane: str, native_dir: str, work: str, stamp: list[str]) -> Package:
    """Builds the package in `work`, a new dir, from the native libraries in `native_dir`. Raises projectgen.ProjectBuildError."""
    output_dir = os.path.join(work, "out")
    assets = os.path.join(work, "assets")
    os.makedirs(assets)
    properties = ["-p:Configuration=Release", "-p:BuckminsterAndroidExport=true", f"-p:AndroidPackageFormat={format.value}", *lanes.properties(layout.android_project, lane), *stamp]
    androidapp.package(layout, engine_root, tools, PROCESSOR, native_dir, assets, output_dir, properties, f"{layout.executable} (Android export)")
    return Package(os.path.join(output_dir, f"{layout.app.id}.{format.value}"), output_dir)


def workload_libraries(dotnet: str) -> list[str]:
    """The native libraries that .NET's android workload puts into every app as they are."""
    packs = os.path.join(os.path.dirname(os.path.realpath(dotnet)), "packs")
    runtime = PROCESSOR.runtime_identifier
    return sorted(glob.glob(os.path.join(packs, f"Microsoft.Android.Runtime.CoreCLR.*.{runtime}", "*", "runtimes", runtime, "native", "*.so")))


def _corrupt(message: str) -> RuntimeError:
    return RuntimeError(f"the app's assembly store isn't as this tool knows it, so its assemblies can't be checked: {message} (.NET's android workload changed it?)")


def read_store(data: bytes) -> dict[str, bytes]:
    """An assembly store's assemblies by file name, each as it is stored there: compressed, or plain."""
    start = data.find(b"XABA")
    if start < 0:
        raise _corrupt("it has no header")
    try:
        version, count, _, index_size = struct.unpack_from("<4I", data, start + 4)
        if version & 0xFFFF != _STORE_VERSION:
            raise _corrupt(f"its version is {version & 0xFFFF}, not {_STORE_VERSION}")
        descriptors = start + 20 + index_size
        names = descriptors + 28 * count
        found: dict[str, bytes] = {}
        for index in range(count):
            _, offset, size, _, _, _, _ = struct.unpack_from("<7I", data, descriptors + 28 * index)
            length, = struct.unpack_from("<I", data, names)
            name = data[names + 4:names + 4 + length].decode("utf-8")
            names += 4 + length
            stored = data[start + offset:start + offset + size]
            if len(stored) != size or stored[:2] != b"MZ" and stored[:4] != b"XAZS":
                raise _corrupt(f"{name} isn't where it says")
            found[name] = stored
    except (struct.error, UnicodeDecodeError) as error:
        raise _corrupt(str(error)) from error
    if not found:
        raise _corrupt("it holds nothing")
    return found


def _store_path(format: Format) -> str:
    return f"{format.root}lib/{PROCESSOR.abi}/{_STORE}"


def shipped_assemblies(package: str, format: Format) -> set[str]:
    """The names of the assemblies in a package, without their extension."""
    with zipfile.ZipFile(package) as archive:
        return {name[:-len(".dll")] for name in read_store(archive.read(_store_path(format))) if name.endswith(".dll")}


def unpack(package: str, format: Format, into: str) -> str:
    """Extracts the package into the new dir `into`, with the project's content loose, and each assembly of its store in plain form in the dir it returns. Raises RuntimeError when the store can't be read."""
    with zipfile.ZipFile(package) as archive:
        archive.extractall(into)
    with open(os.path.join(into, *_store_path(format).split("/")), "rb") as handle:
        stored = read_store(handle.read())
    assemblies = os.path.join(into, "assemblies")
    os.makedirs(assemblies)
    for name, data in stored.items():
        with open(os.path.join(assemblies, name), "wb") as handle:
            handle.write(_plain(name, data))
    # An archive in the archive, which would hide what the files in it hold.
    content = os.path.join(into, *format.root.split("/"), "assets", androidapp.CONTENT_ARCHIVE)
    if os.path.isfile(content):
        with zipfile.ZipFile(content) as archive:
            archive.extractall(os.path.join(os.path.dirname(content), projectgen.CONTENT_DIR))
    return assemblies


def _plain(name: str, stored: bytes) -> bytes:
    if stored[:2] == b"MZ":
        return stored
    # After the marker, the assembly's number and its size.
    size, = struct.unpack_from("<I", stored, 8)
    zstd = provision.zstd_module()
    try:
        plain: bytes = zstd.decompress(stored[12:])
    except zstd.ZstdError as error:
        raise _corrupt(f"{name} doesn't decompress ({error})") from error
    if len(plain) != size or plain[:2] != b"MZ":
        raise _corrupt(f"{name} decompresses to something else")
    return plain


def sign(tools: androidapp.Tools, key: androidsigning.Key, package: Package, format: Format, signed: str) -> None:
    if format is Format.BUNDLE:
        androidsigning.sign_bundle(tools.jdk, key, package.path, signed)
    else:
        androidsigning.sign_apk(tools.jdk, tools.build_tools, key, package.path, signed)
