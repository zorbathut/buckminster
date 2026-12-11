"""The engine's native test suites, as data: what `./tool.bat test` and test-all's native rows run, so they agree by construction."""

import os
from dataclasses import dataclass


@dataclass(frozen=True)
class CargoTest:
    """One `cargo test` invocation, run with cwd src/ (workspace and rust-toolchain.toml discovery)."""

    # None runs the workspace's default-members; each excluded crate runs in its own explicit -p invocation (reasons in src/Cargo.toml).
    package: str | None
    # The crate's tests load wgpu-native at run time; windows has no rpath, so its lib dir joins PATH (wgpu_native_env).
    wgpu_native_on_path: bool

    def args(self) -> list[str]:
        return ["test"] if self.package is None else ["test", "-p", self.package]


RUST_NATIVE = (
    CargoTest(None, False),
    CargoTest("buckminster-ffi-dump", False),
    CargoTest("buckminster-api-dump", False),
    CargoTest("buckminster-shader-compile", False),
    CargoTest("buckminster-host-desktop", False),
    CargoTest("buckminster-webgpu-sys", True),
    CargoTest("buckminster-rll", True),
    CargoTest("buckminster-host-web", True),
)


def wgpu_native_env(env: dict[str, str], wgpu_native: str) -> dict[str, str]:
    """`env` with the provisioned wgpu-native's lib dir prepended to PATH. No BUCKMINSTER_WGPU_NATIVE export (a user-set override flows through the environment regardless): the build scripts resolve the same default, and an env differing from bare cargo/rust-analyzer runs would rebuild the crates on every alternation."""
    env = dict(env)
    env["PATH"] = os.pathsep.join([os.path.join(wgpu_native, "lib"), env.get("PATH", "")])
    return env


# The engine's solution, which `dotnet test --solution` runs whole.
SOLUTION = "Buckminster.slnx"
