"""Builds and runs the quick native test slice, the one a commit has to pass.

It builds, runs the Rust and C# test suites natively, then the static gates (`./tool.bat check`, `./tool.bat api --check`), then that no placeholder text is left (`./tool.bat placeholders`): the quick slice, and the one command a commit has to pass. The suites run under GPU validation (ARCHITECTURE.md "GPU validation") unless --gpu-validation says otherwise. The full multi-target matrix is `./tool.bat test-all`."""

import os
import sys

from lib import buildguard
from lib import cli
from lib import gpuvalidation
from lib import projectgen
from lib import softvulkan
from lib import suites
from lib import toolchains
from lib import util

# What this command resolves before it starts (toolchains.ensure_toolchains); `./tool.bat provision --resolve test` reads it too.
NEEDS = toolchains.TEST
# How much of this command holds the tree against killed builds (tools/lib/buildguard.py).
BUILD_GUARD = buildguard.Scope.WHOLE


# No pass-through arguments: cargo test and dotnet test share no argument vocabulary, so a blind pass-through to both could only break one of them.
GPU_VALIDATION = cli.Option("--gpu-validation", "level", f"how much the graphics backend checks the suites' GPU use (default {gpuvalidation.TEST_DEFAULT.value})", cli.Choices(gpuvalidation.entries))
CLI = cli.Command(doc=__doc__, arguments=(GPU_VALIDATION,), installs=True)


def run(arguments: cli.Arguments) -> None:
    validation = arguments[GPU_VALIDATION] or gpuvalidation.TEST_DEFAULT
    tc = toolchains.ensure_toolchains(gpuvalidation.needs(NEEDS, validation))
    gpuvalidation.apply(validation, tc)
    with buildguard.guard(tc.cargo):
        # Inside the guard, so the children see its token (buildguard.ENV_TOKEN).
        env = toolchains.tool_env(tc)
        util.run(["scons"], cwd=util.repo_root(), env=env)
        # cwd src/ for workspace and rust-toolchain.toml discovery.
        # The GPU tests find a GPU where the machine has one, and the software Vulkan driver where it hasn't.
        native_env = softvulkan.native_suite_env(dict(os.environ))
        for suite in suites.RUST_NATIVE:
            suite_env = suites.wgpu_native_env(native_env, tc.wgpu_native) if suite.wgpu_native_on_path else native_env
            util.run([tc.cargo, *suite.args()], cwd=os.path.join(util.repo_root(), "src"), env=suite_env)
        # MTP mode (opted into via global.json "test.runner"; .NET 10 removed the per-project alternative) takes --solution, not a bare path. --no-build: scons just built this configuration, and rebuilding would re-run the wasm hosts' emcc link.
        util.run([tc.dotnet, "test", "--solution", suites.SOLUTION, "--no-build"], cwd=util.repo_root(), env=native_env)
        # The engine's projects (demo/*, src/test-projects/*) carry their own tests, in their own generated solutions; the build generated and built them.
        for project_dir in projectgen.discover(util.repo_root()):
            layout = projectgen.plan(project_dir, util.repo_root())
            if layout.tests:
                util.run([tc.dotnet, "test", "--solution", layout.solution, "--no-build"], cwd=util.repo_root(), env=native_env)
        # Neither gate is part of the test suites; without this tail, fmt/clippy-dirty commits and stale api dumps get through. They run last so a red test shows first, and check's never-mutate contract holds once the build's mutations are done. Subprocesses because both scripts sys.exit on failure.
        tools = os.path.join(util.repo_root(), "tools")
        util.run([sys.executable, "-u", os.path.join(tools, "check.py")], cwd=tools)
        util.run([sys.executable, "-u", os.path.join(tools, "api.py"), "--check"], cwd=tools)
        # The very last, since a draft waiting for the owner's words is no fault in the code: failing only here says everything else passed.
        util.run([sys.executable, "-u", os.path.join(tools, "placeholders.py")], cwd=tools)


if __name__ == "__main__":
    cli.main(CLI, run)
