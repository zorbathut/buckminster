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
    # The wgpu-native it's linked to, which ships beside it.
    wgpu_native: str
    debug_split: DebugSplit

    def executable(self, assembly: str) -> str:
        """What a self-contained publish names the executable of `assembly`."""
        return assembly + (".exe" if self.host.platform is matrix.Platform.WINDOWS else "")


PLATFORMS = (
    Platform(name="linux-x64", rid="linux-x64", triple="x86_64-unknown-linux-gnu", host=matrix.Host(matrix.Platform.LINUX, Arch.X64), library="libbuckminster.so", wgpu_native="libwgpu_native.so", debug_split=DebugSplit.GNU_DEBUGLINK),
    Platform(name="windows-x64", rid="win-x64", triple="x86_64-pc-windows-msvc", host=matrix.Host(matrix.Platform.WINDOWS, Arch.X64), library="buckminster.dll", wgpu_native="wgpu_native.dll", debug_split=DebugSplit.PDB),
    Platform(name="linux-arm64", rid="linux-arm64", triple="aarch64-unknown-linux-gnu", host=matrix.Host(matrix.Platform.LINUX, Arch.ARM64), library="libbuckminster.so", wgpu_native="libwgpu_native.so", debug_split=DebugSplit.GNU_DEBUGLINK),
    Platform(name="windows-arm64", rid="win-arm64", triple="aarch64-pc-windows-msvc", host=matrix.Host(matrix.Platform.WINDOWS, Arch.ARM64), library="buckminster.dll", wgpu_native="wgpu_native.dll", debug_split=DebugSplit.PDB),
)


def exported_by(host: matrix.Host) -> Platform | None:
    """The platform `host` builds a desktop export for: its own, or None when nothing exports for it."""
    return next((platform for platform in PLATFORMS if platform.host == host), None)
