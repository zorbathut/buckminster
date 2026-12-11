"""The build machine's paths: one derivation of the machine's roots (machine_roots) feeds an export build's rustc path remaps (remap_flags)."""

import dataclasses
import os

from lib import cargodirs


@dataclasses.dataclass(frozen=True)
class MachineRoots:
    """The folders of this machine whose paths must not reach an export."""

    checkout: str
    cargo_home: str
    # The pinned toolchain's sysroot.
    toolchain: str
    # The export's own build dir (cargodirs.export_build_dir), when a build dir is configured.
    build_dir: str | None


def machine_roots(checkout: str, toolchain: str, build_dir: str | None, env: dict[str, str]) -> MachineRoots:
    """This machine's roots: the checkout, cargo's home as `env` sets it (its default under home otherwise), the toolchain's sysroot and the export's build dir."""
    return MachineRoots(
        checkout=checkout,
        cargo_home=cargodirs.cargo_home(env),
        toolchain=toolchain,
        build_dir=build_dir,
    )


def remap_flags(roots: MachineRoots, target_dir: str) -> list[str]:
    """An export build's rustc path remaps (cargodirs.remap_flags) from the machine's roots: the workspace, the export's target dir and build dir, cargo's home and the toolchain's std sources."""
    rust_src = os.path.join(roots.toolchain, "lib", "rustlib", "src", "rust")
    return cargodirs.remap_flags(cargodirs.workspace_root(roots.checkout), target_dir, roots.build_dir, roots.cargo_home, rust_src)
