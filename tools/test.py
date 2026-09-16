"""`./tool.bat test` -- build, run the Rust and C# test suites natively, then the static gates (`./tool.bat check`, `./tool.bat api --check`): the quick slice, and the one command a commit has to pass. The full multi-target matrix is `./tool.bat test-all`."""

import os
import sys

from lib import toolchains
from lib import util


def run(args: list[str]) -> None:
    if args:
        # cargo test and dotnet test share no argument vocabulary, so a blind pass-through to both can only break one of them.
        print(f"test takes no arguments (got: {' '.join(args)})")
        sys.exit(1)
    tc = toolchains.ensure_toolchains()
    env = dict(os.environ)
    env["BUCKMINSTER_CARGO"] = tc.cargo
    env["BUCKMINSTER_DOTNET"] = tc.dotnet
    util.run(["scons"], cwd=util.repo_root(), env=env)
    # cwd src/: cargo workspace + rust-toolchain.toml discovery, same as the build target. Separate invocations: default-members exclude buckminster-ffi-dump (feature-unification isolation, src/Cargo.toml), the host-native buckminster-api-dump tooling, the native-only buckminster-host-desktop, and the native-until-M7 buckminster-webgpu-sys and buckminster-rll, so each tests explicitly.
    util.run([tc.cargo, "test"], cwd=os.path.join(util.repo_root(), "src"))
    util.run([tc.cargo, "test", "-p", "buckminster-ffi-dump"], cwd=os.path.join(util.repo_root(), "src"))
    util.run([tc.cargo, "test", "-p", "buckminster-api-dump"], cwd=os.path.join(util.repo_root(), "src"))
    util.run([tc.cargo, "test", "-p", "buckminster-host-desktop"], cwd=os.path.join(util.repo_root(), "src"))
    # webgpu-sys and rll tests load the provisioned wgpu-native shared library at run time: linux/mac test binaries carry an rpath from their build scripts, windows has no rpath so the lib dir joins PATH here. No BUCKMINSTER_WGPU_NATIVE export: the build scripts resolve the same default cache path themselves, and exporting it redundantly would make the env differ from bare cargo/rust-analyzer runs and rebuild the crates on every alternation (a user-set override flows through os.environ regardless).
    webgpu_env = dict(os.environ)
    webgpu_env["PATH"] = os.pathsep.join([os.path.join(tc.wgpu_native, "lib"), webgpu_env.get("PATH", "")])
    util.run([tc.cargo, "test", "-p", "buckminster-webgpu-sys"], cwd=os.path.join(util.repo_root(), "src"), env=webgpu_env)
    util.run([tc.cargo, "test", "-p", "buckminster-rll"], cwd=os.path.join(util.repo_root(), "src"), env=webgpu_env)
    # Microsoft.Testing.Platform mode (opted into via global.json "test.runner" -- the .NET 10 SDK offers no per-project alternative); its CLI takes --solution, not a bare path. --no-build: scons just built this exact configuration, and rebuilding would also re-run the wasm hosts' emcc link.
    util.run([tc.dotnet, "test", "--solution", "Buckminster.slnx", "--no-build"], cwd=util.repo_root())
    # The static gates run LAST: a red test is the thing to see first, and check's never-mutate contract holds because the build's own mutations (bindings, m2n healing) are already done. Subprocesses rather than imports: both scripts sys.exit on failure. Neither gate is part of the test suites, and forgetting them is exactly how fmt/clippy-dirty commits and stale api dumps landed before this tail existed.
    tools = os.path.join(util.repo_root(), "tools")
    util.run([sys.executable, "-u", os.path.join(tools, "check.py")], cwd=tools)
    util.run([sys.executable, "-u", os.path.join(tools, "api.py"), "--check"], cwd=tools)


if __name__ == "__main__":
    run(sys.argv[1:])
