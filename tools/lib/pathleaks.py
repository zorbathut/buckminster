"""The build machine's paths: one derivation of the machine's roots (machine_roots) feeds an export build's rustc path remaps (remap_flags) and the Windows export's linker stage (src/export-link, link_env), so the two agree by construction."""

import dataclasses
import os
import tempfile

from lib import cargodirs
from lib import provision


@dataclasses.dataclass(frozen=True)
class MachineRoots:
    """The folders of this machine whose paths must not reach an export."""

    checkout: str
    cargo_home: str
    # The pinned toolchain's sysroot.
    toolchain: str
    # The export's own build dir (cargodirs.export_build_dir), when a build dir is configured.
    build_dir: str | None
    # The tool's user-wide cache, where a user-wide install puts prebuilts (wgpu-native) the link names.
    user_cache: str

    def link_roots(self) -> list[tuple[str, str]]:
        """The roots the Windows export's linker stages (src/export-link): each folder rustc hands the linker inputs from, under a name of its own."""
        roots = [("checkout", self.checkout), ("cargo", self.cargo_home), ("toolchain", self.toolchain), ("cache", self.user_cache)]
        return roots + ([("build", self.build_dir)] if self.build_dir is not None else [])


def machine_roots(checkout: str, toolchain: str, build_dir: str | None, env: dict[str, str]) -> MachineRoots:
    """This machine's roots: the checkout, cargo's home as `env` sets it (its default under home otherwise), the toolchain's sysroot, the export's build dir and the tool's user cache."""
    return MachineRoots(
        checkout=checkout,
        cargo_home=cargodirs.cargo_home(env),
        toolchain=toolchain,
        build_dir=build_dir,
        user_cache=provision.user_cache_root(),
    )


def remap_flags(roots: MachineRoots, target_dir: str) -> list[str]:
    """An export build's rustc path remaps (cargodirs.remap_flags) from the machine's roots: the workspace, the export's target dir and build dir, cargo's home and the toolchain's std sources."""
    rust_src = os.path.join(roots.toolchain, "lib", "rustlib", "src", "rust")
    return cargodirs.remap_flags(cargodirs.workspace_root(roots.checkout), target_dir, roots.build_dir, roots.cargo_home, rust_src)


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
