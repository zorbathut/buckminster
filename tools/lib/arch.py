"""The processor architecture of the machine the tool runs on: half of what a host is (matrix.Host), and of what a platform's downloads are keyed by (provision.platform_key). A module of its own, on the standard library alone, since the bootstrap imports provision before there is a venv."""

import ctypes
import enum
import platform
import sys


class Arch(enum.Enum):
    # Spelled as .NET's runtime identifiers and the export targets' names spell them.
    X64 = "x64"
    ARM64 = "arm64"

    @staticmethod
    def current() -> "Arch":
        """This machine's, whatever the Python running the tool was built for: an x64 Python emulated on ARM64 Windows is on an ARM64 machine, and what the tool installs and builds there is ARM64."""
        # Windows is asked itself, since what platform.machine() says of an emulated Python depends on the Python (AMD64 before 3.12, ARM64 since).
        if sys.platform == "win32":
            number = _windows_machine()
            name, arch = f"{number:#x}", PE_MACHINES.get(number)
        else:
            name = platform.machine()
            arch = _UNAMES.get(name)
        if arch is None:
            raise RuntimeError(f"unrecognized machine architecture {name}: the tools run on {', '.join(arch.value for arch in Arch)}")
        return arch


# uname's spellings, which differ by OS for ARM64.
_UNAMES = {"x86_64": Arch.X64, "aarch64": Arch.ARM64, "arm64": Arch.ARM64}
# Windows' numbers (IMAGE_FILE_MACHINE_*), as IsWow64Process2 and a PE file's header give them.
PE_MACHINES = {0x8664: Arch.X64, 0xAA64: Arch.ARM64}


def _windows_machine() -> int:
    if sys.platform != "win32":
        raise RuntimeError("only Windows has an IsWow64Process2 to ask")
    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel32.GetCurrentProcess.restype = ctypes.c_void_p
    kernel32.IsWow64Process2.argtypes = [ctypes.c_void_p, ctypes.POINTER(ctypes.c_ushort), ctypes.POINTER(ctypes.c_ushort)]
    process, native = ctypes.c_ushort(), ctypes.c_ushort()
    if not kernel32.IsWow64Process2(kernel32.GetCurrentProcess(), ctypes.byref(process), ctypes.byref(native)):
        raise ctypes.WinError(ctypes.get_last_error())
    return native.value
