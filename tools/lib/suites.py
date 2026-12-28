"""The engine's native test suites, as data: what `./tool.bat test`, test-all's native, iOS Simulator and Android emulator rows and `./tool.bat coverage` run, so they agree by construction."""

import os
import xml.etree.ElementTree as ElementTree
from dataclasses import dataclass


@dataclass(frozen=True)
class CargoTest:
    """One `cargo test` invocation, run with cwd src/ (workspace and rust-toolchain.toml discovery)."""

    # None runs the workspace's default-members; each excluded crate runs in its own explicit -p invocation (reasons in src/Cargo.toml).
    package: str | None
    # The crate's tests load wgpu-native at run time; windows has no rpath, so its lib dir joins PATH (wgpu_native_env).
    wgpu_native_on_path: bool
    # Whether it runs in the iOS Simulator too: the crates a game links there, and the test support beside them in the default members. Not the other platforms' hosts, nor the tools of the machine that builds.
    ios_simulator: bool
    # And on the Android emulator, likewise.
    android_emulator: bool
    # Features the crate's own tests need beyond its defaults: an optional package a host's feature links, which only the executor roots turn on.
    features: tuple[str, ...] = ()

    def args(self) -> list[str]:
        args = ["test"] if self.package is None else ["test", "-p", self.package]
        if self.features:
            args += ["--features", ",".join(self.features)]
        return args


RUST_NATIVE = (
    CargoTest(None, False, True, True),
    CargoTest("buckminster-ffi-dump", False, False, False),
    CargoTest("buckminster-api-dump", False, False, False),
    CargoTest("buckminster-shader-compile", False, False, False),
    CargoTest("buckminster-export-link", False, False, False),
    CargoTest("buckminster-host-desktop", False, False, False),
    CargoTest("buckminster-host-ios", True, True, False),
    CargoTest("buckminster-host-android", True, False, True),
    CargoTest("buckminster-launcher-ios", False, True, False),
    CargoTest("buckminster-webgpu-sys", True, True, True),
    CargoTest("buckminster-rll", True, True, True),
    CargoTest("buckminster-host-web", True, False, False, ("gamepad",)),
    # Again without: a web export of a project without the gamepad package links host-web so, and its refusals are tested only here.
    CargoTest("buckminster-host-web", True, False, False),
)


RUST_IOS_SIMULATOR = tuple(suite for suite in RUST_NATIVE if suite.ios_simulator)
RUST_ANDROID_EMULATOR = tuple(suite for suite in RUST_NATIVE if suite.android_emulator)


def wgpu_native_env(env: dict[str, str], wgpu_native: str) -> dict[str, str]:
    """`env` with the provisioned wgpu-native's lib dir prepended to PATH. No BUCKMINSTER_WGPU_NATIVE export (a user-set override flows through the environment regardless): the build scripts resolve the same default, and an env differing from bare cargo/rust-analyzer runs would rebuild the crates on every alternation."""
    env = dict(env)
    env["PATH"] = os.pathsep.join([os.path.join(wgpu_native, "lib"), env.get("PATH", "")])
    return env


# The engine's solution, which `dotnet test --solution` runs whole and cs_test_projects reads.
SOLUTION = "Buckminster.slnx"


def solution_projects(repo_root: str) -> list[str]:
    """Every project in the engine's solution, absolute, in the solution's order."""
    root = ElementTree.parse(os.path.join(repo_root, SOLUTION)).getroot()
    return [os.path.join(repo_root, *element.attrib["Path"].split("/")) for element in root.iter("Project")]


def cs_test_projects(repo_root: str) -> list[str]:
    """The engine's C# test projects: the solution's projects under a module's tests/cs/, the set `dotnet test --solution` runs (the runners of test-wasm and test-ios live in their own cs/ and aren't test platform ones)."""
    return [project for project in solution_projects(repo_root) if os.path.relpath(project, repo_root).replace(os.sep, "/").split("/")[2:4] == ["tests", "cs"]]
