"""The system libraries a Linux export links the engine's native library against (toolchains.Need.LINUX_SYSROOT and LINUX_PKGCONFIG): glibc of the oldest release a game runs on, and what else the engine links, pinned, in place of the exporting machine's. A program needs a glibc at least as new as the one it was linked against, so with the machine's own a game would run only on systems as new as that machine. Only an export uses them: dev builds and tests run where they are built.

They are linked against and never shipped: a game finds the player's own at run time. From conda-forge, whose glibc is Red Hat's for its release 8, and only the files a link reads. Whatever the engine comes to link besides belongs here too, since a folder of the machine's own libraries on the linker's path brings the machine's glibc with it."""

import dataclasses
import hashlib
import os
from collections.abc import Mapping

from lib import provision
from lib.arch import Arch

# The oldest glibc an exported game runs on, as (major, minor). Why this one, and what keeps it from going lower: docs/supported-versions.md "Linux".
GLIBC = (2, 28)


def release() -> str:
    """GLIBC as glibc's releases are named."""
    return ".".join(str(part) for part in GLIBC)


_GLIBC = release()

_CONDA_FORGE = "https://conda.anaconda.org/conda-forge"
# Raised when what _finish_glibc or _finish_udev makes of a package changes (_version).
_FINISH = "1"


@dataclasses.dataclass(frozen=True)
class _Machine:
    # conda's name for the platform's packages.
    subdir: str
    # The name its loader goes by, which programs carry.
    loader: str
    glibc_build: str
    glibc_sha256: str
    udev_build: str
    udev_sha256: str
    # Whether its libm has a vector half, libmvec, which libm.so then names.
    vector_math: bool

    @property
    def glibc_url(self) -> str:
        return f"{_CONDA_FORGE}/noarch/sysroot_{self.subdir}-{_GLIBC}-{self.glibc_build}.conda"

    @property
    def udev_url(self) -> str:
        return f"{_CONDA_FORGE}/{self.subdir}/libudev1-{_UDEV_VERSION}-{self.udev_build}.conda"

    @property
    def sysroot(self) -> str:
        """The root of the system the glibc package holds, in its install dir."""
        return f"{'x86_64' if self.subdir == 'linux-64' else 'aarch64'}-conda-linux-gnu/sysroot"


_UDEV_VERSION = "263"
_UDEV_LIBRARY = "lib/libudev.so.1.7.16"
_MACHINES = {
    Arch.X64: _Machine(subdir="linux-64", loader="ld-linux-x86-64.so.2", glibc_build="he3f20f0_9", glibc_sha256="e2c4c08188bc543756ce2cf596b9547a241398b0ddce1cef77aa93847f22a97e", udev_build="h26e0ef7_0", udev_sha256="27bf2f36a8a2cd59ca7ef82f1dd20af68d8bf8beb7409ffc6fb84c61f9d8e00d", vector_math=True),
    Arch.ARM64: _Machine(subdir="linux-aarch64", loader="ld-linux-aarch64.so.1", glibc_build="h585391f_9", glibc_sha256="1bd2db6b2e451247bab103e4a0128cf6c7595dd72cb26d70f7fadd9edd1d1bc3", udev_build="hd1ea486_0", udev_sha256="65e6493bb7a0f9c07994798e4bc9c73e4a360256ad84d9d99f7b7ef5d7332b06", vector_math=False),
}
_SHA256 = {url: digest for machine in _MACHINES.values() for url, digest in ((machine.glibc_url, machine.glibc_sha256), (machine.udev_url, machine.udev_sha256))}

# glibc's libraries, by the number their name at run time ends in.
_GLIBC_LIBRARIES = {"c": 6, "m": 6, "dl": 2, "pthread": 0, "rt": 1, "util": 1}
_VECTOR_MATH = {"mvec": 1}


def _libraries(machine: _Machine) -> dict[str, int]:
    return {**_GLIBC_LIBRARIES, **_VECTOR_MATH} if machine.vector_math else _GLIBC_LIBRARIES


def _glibc_files(machine: _Machine) -> tuple[str, ...]:
    """The regular files a link reads. The names they go by are links, made in _finish_glibc, since a conda package's own aren't unpacked."""
    shared = [f"lib64/lib{name}-{_GLIBC}.so" for name in _libraries(machine)] + [f"lib64/ld-{_GLIBC}.so"]
    # libc.so is a linker script naming the others; so is x86-64's libm.so.
    link_time = ["libc.so", "libc_nonshared.a", "crti.o", "crtn.o"] + (["libm.so", "libmvec_nonshared.a"] if machine.vector_math else [])
    return tuple(f"{machine.sysroot}/{file}" for file in [*shared, *(f"usr/lib64/{name}" for name in link_time)])


def _finish_glibc(install: str, machine: _Machine) -> None:
    root = os.path.join(install, *machine.sysroot.split("/"))
    for name, number in _libraries(machine).items():
        os.symlink(f"lib{name}-{_GLIBC}.so", os.path.join(root, "lib64", f"lib{name}.so.{number}"))
        development = os.path.join(root, "usr", "lib64", f"lib{name}.so")
        if not os.path.exists(development):
            os.symlink(f"../../lib64/lib{name}.so.{number}", development)
    os.symlink(f"ld-{_GLIBC}.so", os.path.join(root, "lib64", machine.loader))
    # Where ARM64's libc.so looks for its loader.
    os.symlink("lib64", os.path.join(root, "lib"))


def _finish_udev(install: str) -> None:
    os.symlink(os.path.basename(_UDEV_LIBRARY), os.path.join(install, "lib", "libudev.so"))
    os.makedirs(os.path.join(install, "lib", "pkgconfig"))
    # Our own: the package's development half, which has one, names the folder conda built it in.
    with open(os.path.join(install, "lib", "pkgconfig", "libudev.pc"), "w", encoding="utf-8", newline="\n") as handle:
        handle.write("libdir=${pcfiledir}/..\n\nName: libudev\nDescription: What a Linux export links gamepads against\n" + f"Version: {_UDEV_VERSION}\n" + "Libs: -L${libdir} -ludev\n")


def _glibc_asset(machine: _Machine) -> provision.Asset:
    return provision.Asset(url=machine.glibc_url, probe=os.path.join(*machine.sysroot.split("/"), "usr", "lib64", "libc.so"), keep=_glibc_files(machine), finish=lambda install: _finish_glibc(install, machine))


def _version(release: str, assets: dict[tuple[str, Arch], provision.Asset]) -> str:
    """An install's version, which names its folder and so is in the linker's flags: the library's, and a hash of all else that decides what the install holds, so that a change of any of it isn't taken for an install made before, and cargo links anew."""
    recipe = [_FINISH, *(part for asset in assets.values() for part in (asset.url, _SHA256[asset.url], *asset.keep))]
    return f"{release}-{hashlib.sha256(chr(0).join(recipe).encode('utf-8')).hexdigest()[:12]}"


_UNSUPPORTED = "Linux exports are built on Linux, x64 or ARM64."
_SYSROOT_ASSETS = {("linux", arch): _glibc_asset(machine) for arch, machine in _MACHINES.items()}
SYSROOT = provision.Artifact(
    name="linux-sysroot",
    version=_version(_GLIBC, _SYSROOT_ASSETS),
    assets={**_SYSROOT_ASSETS},
    unsupported=_UNSUPPORTED,
    sha256=_SHA256.__getitem__,
)
_UDEV_ASSETS = {("linux", arch): provision.Asset(url=machine.udev_url, probe=os.path.join(*_UDEV_LIBRARY.split("/")), keep=(_UDEV_LIBRARY,), finish=_finish_udev) for arch, machine in _MACHINES.items()}
UDEV = provision.Artifact(
    name="linux-libudev",
    version=_version(_UDEV_VERSION, _UDEV_ASSETS),
    assets={**_UDEV_ASSETS},
    unsupported=_UNSUPPORTED,
    sha256=_SHA256.__getitem__,
)


# What the engine's library may name as dependencies: glibc's libraries and its loader, the compiler's own, the other pinned ones, and wgpu-native, which ships beside it.
NEEDED = frozenset({*(f"lib{name}.so.{number}" for machine in _MACHINES.values() for name, number in _libraries(machine).items()), *(machine.loader for machine in _MACHINES.values()), "libgcc_s.so.1", "libudev.so.1", "libwgpu_native.so"})


def ensure_sysroot(session: provision.Session) -> str:
    """The root of the pinned glibc's system."""
    return os.path.join(provision.resolve_artifact(session, SYSROOT), *_MACHINES[Arch.current()].sysroot.split("/"))


def ensure_pkgconfig(session: provision.Session) -> str:
    """The folder in which pkg-config finds the other pinned libraries."""
    return os.path.join(provision.resolve_artifact(session, UDEV), "lib", "pkgconfig")


def rustflags(sysroot: str) -> list[str]:
    """What rustc passes the C compiler that links: the sysroot in place of this machine's root, and its two library folders ahead of any the compiler knows by itself, some of which --sysroot doesn't move. And that a symbol no library has is an error, which it isn't in a shared library otherwise: one this glibc lacks would link, need no version, and keep the game from loading."""
    folders = [f"{sysroot}/usr/lib64", f"{sysroot}/lib64"]
    arguments = [f"--sysroot={sysroot}", *(f"-B{folder}/" for folder in folders), *(f"-L{folder}" for folder in folders), "-Wl,-z,defs"]
    return [flag for argument in arguments for flag in ("-C", f"link-arg={argument}")]


def cargo_env(env: Mapping[str, str], pkgconfig: str) -> dict[str, str]:
    """`env` with pkg-config, which the crates that link system libraries ask where they are, knowing only the pinned ones: for one of the machine's own it would name their folder, and the machine's glibc is in there too. Those crates also read each variable under HOST_ and TARGET_ names and with the triple after it, so none is left."""
    return {**{name: value for name, value in env.items() if "PKG_CONFIG_" not in name}, "PKG_CONFIG_LIBDIR": pkgconfig}
