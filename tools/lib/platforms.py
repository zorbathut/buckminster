"""The desktop platforms a game exports to (tools/lib/export.py): one table, which the export's target names derive from. Nothing is cross-compiled, so each platform builds only on its own host."""

import dataclasses
import enum

from lib import matrix
from lib.arch import Arch


class DebugSplit(enum.Enum):
    """Where the engine's native library's debug info goes."""

    # Split out of the library into <library>.debug, which the library names in a gnu debuglink.
    GNU_DEBUGLINK = "gnu-debuglink"
    # The linker's own separate file, beside the library under the same stem.
    PDB = "pdb"


@dataclasses.dataclass(frozen=True)
class Platform:
    # The export target's name.
    name: str
    # The .NET runtime identifier a self-contained publish targets.
    rid: str
    # The Rust target triple the engine's native library is built for.
    triple: str
    # The only host that builds it.
    host: matrix.Host
    # The engine's native library, as cargo names the cdylib and src/NativeDesktop.props ships it (platforms_test pins the two).
    library: str
    debug_split: DebugSplit


PLATFORMS = (
    Platform(name="linux-x64", rid="linux-x64", triple="x86_64-unknown-linux-gnu", host=matrix.Host(matrix.Platform.LINUX, Arch.X64), library="libbuckminster.so", debug_split=DebugSplit.GNU_DEBUGLINK),
    Platform(name="windows-x64", rid="win-x64", triple="x86_64-pc-windows-msvc", host=matrix.Host(matrix.Platform.WINDOWS, Arch.X64), library="buckminster.dll", debug_split=DebugSplit.PDB),
)
