"""The processor architecture of the machine the tool runs on: half of what a host is (matrix.Host), and of what a platform's downloads are keyed by (provision.platform_key). A module of its own, on the standard library alone, since the bootstrap imports provision before there is a venv."""

import enum
import platform


class Arch(enum.Enum):
    # Spelled as .NET's runtime identifiers and the export targets' names spell them.
    X64 = "x64"
    ARM64 = "arm64"

    @staticmethod
    def current() -> "Arch":
        """This machine's."""
        machine = platform.machine()
        arch = _MACHINES.get(machine)
        if arch is None:
            raise RuntimeError(f"unrecognized machine architecture {machine!r}: the tools run on {', '.join(arch.value for arch in Arch)}")
        return arch


# platform.machine()'s spellings, which differ by OS: Linux's and macOS's are uname's, Windows' its own.
_MACHINES = {"x86_64": Arch.X64, "AMD64": Arch.X64, "aarch64": Arch.ARM64, "arm64": Arch.ARM64, "ARM64": Arch.ARM64}
