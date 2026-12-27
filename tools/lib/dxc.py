"""DXC, the HLSL compiler of the shader build (tools/lib/shadergen.py): its pin, where each platform gets it, and how it's built where Microsoft publishes none."""

import os
import shutil

from lib import provision
from lib.arch import Arch


# The HLSL compiler of the shader build (tools/lib/shadergen.py). Microsoft publishes prebuilts for Linux and Windows only; on macOS it is built from the tag's source (_SOURCE), and elsewhere the engine does not build (an accepted limitation, ARCHITECTURE.md "Shaders"). Asset names carry build dates and irregular spellings ("x86_x64"), so each is recorded verbatim rather than derived from the tag. Bumping: pick a release at least two weeks old, update the tag and both names, and rerun the full test suite (the triangle golden test pins the pipeline's output), the macOS CI jobs included, which build the new tag.
TAG = "v1.9.2609"
_WINDOWS = f"https://github.com/microsoft/DirectXShaderCompiler/releases/download/{TAG}/dxc_2026_09_29.zip"


def _build_commands(source: str, build: str) -> list[list[str]]:
    # DXC's own release configuration (its README's "Building"): the predefined cache, Ninja, and the dxc target alone, which brings libdxcompiler.
    return [
        ["cmake", "-S", source, "-B", build, "-G", "Ninja", "-C", os.path.join(source, "cmake", "caches", "PredefinedParams.cmake"), "-DCMAKE_BUILD_TYPE=Release"],
        ["ninja", "-C", build, "dxc"],
    ]


# What the install keeps of the build: bin/dxc, a link to the executable its build names after the DXIL version (dxc-3.7), and libdxcompiler, which dxc finds through its rpath, the lib dir beside its bin dir; none of the build's static LLVM archives. A tag whose build names them otherwise fails the install, naming the recipe.
_SOURCE = provision.SourceBuild(repository="https://github.com/microsoft/DirectXShaderCompiler", commands=_build_commands, keep=(os.path.join("bin", "dxc-3.7"), os.path.join("bin", "dxc"), os.path.join("lib", "libdxcompiler.dylib")), probe=os.path.join("bin", "dxc"))
DXC = provision.Artifact(
    name="dxc",
    version=TAG,
    assets={
        ("linux", Arch.X64): provision.Asset(url=f"https://github.com/microsoft/DirectXShaderCompiler/releases/download/{TAG}/linux_dxc_2026_09_28.x86_x64.tar.gz", probe=os.path.join("bin", "dxc")),
        # One zip for every Windows architecture, each in a folder of its own.
        ("windows", Arch.X64): provision.Asset(url=_WINDOWS, probe=os.path.join("bin", "x64", "dxc.exe")),
        ("windows", Arch.ARM64): provision.Asset(url=_WINDOWS, probe=os.path.join("bin", "arm64", "dxc.exe")),
        # Apple silicon only: wgpu-native's notices are committed for aarch64-apple-darwin alone (notices.WGPU_NATIVE_TRIPLES).
        ("darwin", Arch.ARM64): _SOURCE,
    },
    unsupported=f"Microsoft publishes no DXC prebuilt for this platform, and the shader build needs DXC. Build DXC from https://github.com/microsoft/DirectXShaderCompiler (any release compatible with {TAG}) and point BUCKMINSTER_DXC at its dxc executable.",
)


# What building DXC from source needs beyond the C/C++ compiler.
BUILD_TOOLS = provision.Prerequisite(
    name="CMake and Ninja",
    purpose="building DXC from source, since Microsoft publishes no DXC for this platform",
    present=lambda: shutil.which("cmake") is not None and shutil.which("ninja") is not None,
    packages={"brew": ("cmake", "ninja")},
    manual="install cmake and ninja",
)


def _override() -> str | None:
    return os.environ.get("BUCKMINSTER_DXC")


def builds_from_source(session: provision.Session) -> bool:
    """Whether resolving DXC means building it: no override, a platform with no prebuilt, and no build of the pinned tag yet. Its prerequisites are then resolved first (ensure_toolchains)."""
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
