"""`./tool.bat test` -- build, run the Rust and C# test suites natively, then the static gates (`./tool.bat check`, `./tool.bat api --check`): the quick slice, and the one command a commit has to pass. The full multi-target matrix is `./tool.bat test-all`."""

import os
import sys

from lib import buildguard
from lib import projectgen
from lib import toolchains
from lib import util

# What this command resolves before it starts (toolchains.ensure_toolchains); `./tool.bat provision --resolve test` reads it too.
NEEDS = toolchains.TEST
# How much of this command holds the tree against killed builds (tools/lib/buildguard.py).
BUILD_GUARD = buildguard.Scope.WHOLE


def run(args: list[str]) -> None:
    if args:
        # cargo test and dotnet test share no argument vocabulary, so a blind pass-through to both can only break one of them.
        print(f"test takes no arguments (got: {' '.join(args)})")
        sys.exit(1)
    tc = toolchains.ensure_toolchains(NEEDS)
    with buildguard.guard(tc.cargo):
        # Inside the guard, so the children see its token (buildguard.ENV_TOKEN).
        env = toolchains.tool_env(tc)
        util.run(["scons"], cwd=util.repo_root(), env=env)
        # cwd src/ for workspace and rust-toolchain.toml discovery. Each non-default member tests in its own explicit -p invocation (reasons in src/Cargo.toml).
        util.run([tc.cargo, "test"], cwd=os.path.join(util.repo_root(), "src"))
        util.run([tc.cargo, "test", "-p", "buckminster-ffi-dump"], cwd=os.path.join(util.repo_root(), "src"))
        util.run([tc.cargo, "test", "-p", "buckminster-api-dump"], cwd=os.path.join(util.repo_root(), "src"))
        util.run([tc.cargo, "test", "-p", "buckminster-shader-compile"], cwd=os.path.join(util.repo_root(), "src"))
        util.run([tc.cargo, "test", "-p", "buckminster-host-desktop"], cwd=os.path.join(util.repo_root(), "src"))
        # webgpu-sys and rll tests load wgpu-native at run time; windows has no rpath, so the lib dir joins PATH. No BUCKMINSTER_WGPU_NATIVE export (a user-set override flows through os.environ regardless): the build scripts resolve the same default, and an env differing from bare cargo/rust-analyzer runs would rebuild the crates on every alternation.
        webgpu_env = dict(os.environ)
        webgpu_env["PATH"] = os.pathsep.join([os.path.join(tc.wgpu_native, "lib"), webgpu_env.get("PATH", "")])
        util.run([tc.cargo, "test", "-p", "buckminster-webgpu-sys"], cwd=os.path.join(util.repo_root(), "src"), env=webgpu_env)
        util.run([tc.cargo, "test", "-p", "buckminster-rll"], cwd=os.path.join(util.repo_root(), "src"), env=webgpu_env)
        util.run([tc.cargo, "test", "-p", "buckminster-host-web"], cwd=os.path.join(util.repo_root(), "src"), env=webgpu_env)
        # MTP mode (opted into via global.json "test.runner"; .NET 10 removed the per-project alternative) takes --solution, not a bare path. --no-build: scons just built this configuration, and rebuilding would re-run the wasm hosts' emcc link.
        util.run([tc.dotnet, "test", "--solution", "Buckminster.slnx", "--no-build"], cwd=util.repo_root())
        # The engine's projects (demo/*) carry their own tests, in their own generated solutions; the build generated and built them.
        for project_dir in projectgen.discover(util.repo_root()):
            layout = projectgen.plan(project_dir, util.repo_root())
            if layout.tests:
                util.run([tc.dotnet, "test", "--solution", layout.solution, "--no-build"], cwd=util.repo_root())
        # Neither gate is part of the test suites; without this tail, fmt/clippy-dirty commits and stale api dumps get through. They run last so a red test shows first, and check's never-mutate contract holds once the build's mutations are done. Subprocesses because both scripts sys.exit on failure.
        tools = os.path.join(util.repo_root(), "tools")
        util.run([sys.executable, "-u", os.path.join(tools, "check.py")], cwd=tools)
        util.run([sys.executable, "-u", os.path.join(tools, "api.py"), "--check"], cwd=tools)


if __name__ == "__main__":
    run(sys.argv[1:])
