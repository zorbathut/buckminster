"""DXC, the HLSL compiler of the shader build (tools/lib/shadergen.py): its pin, where each platform gets it, and how it's built where Microsoft publishes none."""

import os

from lib import provision
from lib.arch import Arch


# The HLSL compiler of the shader build (tools/lib/shadergen.py). Microsoft publishes prebuilts for x64 Linux and for Windows only; on ARM64 Linux and Apple silicon it is built from the tag's source (_source), and elsewhere the engine does not build (an accepted limitation, ARCHITECTURE.md "Shaders"). Asset names carry build dates and irregular spellings ("x86_x64"), so each is recorded verbatim rather than derived from the tag. Bumping: pick a release at least two weeks old, update the tag and both names, and rerun the full test suite (the triangle golden test pins the pipeline's output), the macOS and ARM64 Linux CI jobs included, which build the new tag.
TAG = "v1.9.2609"
_WINDOWS = f"https://github.com/microsoft/DirectXShaderCompiler/releases/download/{TAG}/dxc_2026_09_29.zip"


# What builds DXC, where the machine has none of its own: any CMake from 3.17.2 on does. Bumping: CMake's checksums are in its release's cmake-<version>-SHA-256.txt, Ninja's beside each file of its release.
_CMAKE_VERSION = "4.5.1"
_CMAKE_RELEASE = f"https://github.com/Kitware/CMake/releases/download/v{_CMAKE_VERSION}"
_NINJA_VERSION = "1.13.2"
_NINJA_RELEASE = f"https://github.com/ninja-build/ninja/releases/download/v{_NINJA_VERSION}"
_BUILD_TOOLS_SHA256 = {
    f"{_CMAKE_RELEASE}/cmake-{_CMAKE_VERSION}-linux-aarch64.tar.gz": "3bec208f11ed96c173032eeaf97937c54dd246acefee22acd7794a6b4e70d536",
    f"{_NINJA_RELEASE}/ninja-linux-aarch64.zip": "fd2cacc8050a7f12a16a2e48f9e06fca5c14fc4c2bee2babb67b58be17a607fc",
    f"{_CMAKE_RELEASE}/cmake-{_CMAKE_VERSION}-macos-universal.tar.gz": "e1fb288543e4eb2a410e385ecebc64323bda51f0205782f2b094ccd5d572ca2d",
    f"{_NINJA_RELEASE}/ninja-mac.zip": "c99048673aa765960a99cf10c6ddb9f1fad506099ff0a0e137ad8960a88f321b",
}
_NO_BUILD = "DXC is built from source only where Microsoft publishes none."
_CMAKE = provision.Artifact(
    name="cmake",
    version=_CMAKE_VERSION,
    assets={
        ("darwin", Arch.ARM64): provision.Asset(url=f"{_CMAKE_RELEASE}/cmake-{_CMAKE_VERSION}-macos-universal.tar.gz", probe=os.path.join(f"cmake-{_CMAKE_VERSION}-macos-universal", "CMake.app", "Contents", "bin", "cmake")),
        ("linux", Arch.ARM64): provision.Asset(url=f"{_CMAKE_RELEASE}/cmake-{_CMAKE_VERSION}-linux-aarch64.tar.gz", probe=os.path.join(f"cmake-{_CMAKE_VERSION}-linux-aarch64", "bin", "cmake")),
    },
    unsupported=_NO_BUILD,
    sha256=_BUILD_TOOLS_SHA256.__getitem__,
)
_NINJA = provision.Artifact(
    name="ninja",
    version=_NINJA_VERSION,
    assets={
        ("darwin", Arch.ARM64): provision.Asset(url=f"{_NINJA_RELEASE}/ninja-mac.zip", probe="ninja"),
        ("linux", Arch.ARM64): provision.Asset(url=f"{_NINJA_RELEASE}/ninja-linux-aarch64.zip", probe="ninja"),
    },
    unsupported=_NO_BUILD,
    sha256=_BUILD_TOOLS_SHA256.__getitem__,
)


def _build_commands(source: str, build: str) -> list[list[str]]:
    # DXC's own release configuration (its README's "Building"): the predefined cache, Ninja, and the dxc target alone, which brings libdxcompiler.
    return [
        ["cmake", "-S", source, "-B", build, "-G", "Ninja", "-C", os.path.join(source, "cmake", "caches", "PredefinedParams.cmake"), "-DCMAKE_BUILD_TYPE=Release"],
        ["ninja", "-C", build, "dxc"],
    ]


def _source(library: str) -> provision.SourceBuild:
    # What the install keeps of the build: bin/dxc, a link to the executable its build names after the DXIL version (dxc-3.7), and libdxcompiler, which dxc finds through its rpath, the lib dir beside its bin dir; none of the build's static LLVM archives. A tag whose build names them otherwise fails the install, naming what's missing. A change to the recipe at the same tag reaches machines that have built it only once their install is deleted (dxc/ in .tools/, or in the user cache); CI keys its cache by this file.
    return provision.SourceBuild(repository="https://github.com/microsoft/DirectXShaderCompiler", commands=_build_commands, tools=(provision.BuildTool("cmake", _CMAKE), provision.BuildTool("ninja", _NINJA)), keep=(os.path.join("bin", "dxc-3.7"), os.path.join("bin", "dxc"), os.path.join("lib", library)), probe=os.path.join("bin", "dxc"))


DXC = provision.Artifact(
    name="dxc",
    version=TAG,
    assets={
        ("linux", Arch.X64): provision.Asset(url=f"https://github.com/microsoft/DirectXShaderCompiler/releases/download/{TAG}/linux_dxc_2026_09_28.x86_x64.tar.gz", probe=os.path.join("bin", "dxc")),
        # One zip for every Windows architecture, each in a folder of its own.
        ("windows", Arch.X64): provision.Asset(url=_WINDOWS, probe=os.path.join("bin", "x64", "dxc.exe")),
        ("windows", Arch.ARM64): provision.Asset(url=_WINDOWS, probe=os.path.join("bin", "arm64", "dxc.exe")),
        # Apple silicon only: wgpu-native's notices are committed for aarch64-apple-darwin alone (notices.WGPU_NATIVE_TRIPLES).
        ("darwin", Arch.ARM64): _source("libdxcompiler.dylib"),
        # WAITING.md "DXC: no ARM64 Linux prebuilt".
        ("linux", Arch.ARM64): _source("libdxcompiler.so"),
    },
    unsupported=f"Microsoft publishes no DXC prebuilt for this platform, and the shader build needs DXC. Build DXC from https://github.com/microsoft/DirectXShaderCompiler (any release compatible with {TAG}) and point BUCKMINSTER_DXC at its dxc executable.",
)


def _override() -> str | None:
    return os.environ.get("BUCKMINSTER_DXC")


def builds_from_source(session: provision.Session) -> bool:
    """Whether resolving DXC means building it: no override, a platform with no prebuilt, and no build of the pinned tag yet. The C/C++ compiler is then resolved first (ensure_toolchains)."""
    if _override() is not None or not isinstance(provision.artifact_asset(DXC), provision.SourceBuild):
        return False
    return provision.find_artifact(DXC, [provision.local_root(session.repo), provision.user_cache_root()]) is None


def ensure(session: provision.Session) -> str:
    """Resolve the DXC executable. BUCKMINSTER_DXC overrides with a dxc executable of your own (and is what the tool entry points export to the build, so the build and the override share one meaning)."""
    override = _override()
    if override is not None:
        if not os.path.isfile(override):
            raise provision.Abort(f"BUCKMINSTER_DXC={override} is not a file; point it at a dxc executable.")
        return override
    return os.path.join(provision.resolve_artifact(session, DXC), provision.artifact_asset(DXC).probe)
