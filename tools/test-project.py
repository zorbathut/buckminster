"""Builds a project's tests and runs them.

It builds <project-dir>'s library and test programs (tests/<name>/*.csproj), with what they need of the engine, and runs every one of them on this desktop, under GPU validation (ARCHITECTURE.md "GPU validation") unless --gpu-validation says otherwise. It passes when tests ran and none failed: a project without tests fails, and so does a test program that ran none (skipped tests don't count). The engine's own tests and checks are `./tool.bat test`.

Everything after <project-dir> goes to every one of the test programs: --filter "Name~Inventory" runs the tests with Inventory in their names. With any such argument, one program running a test is enough. The programs run in their own folders, so give paths in full. They can't list their tests this way (--list-tests), and the files they write as results always land in the project's .buckminster/TestResults. Options of the tool's own go before <project-dir>."""

import os
import subprocess
import sys

from lib import buildguard
from lib import buildtargets
from lib import buildtype
from lib import cli
from lib import gpuvalidation
from lib import projectgen
from lib import shadergen
from lib import softvulkan
from lib import toolchains
from lib import util

# What this command resolves before it starts (toolchains.ensure_toolchains); `./tool.bat provision --resolve test-project` reads it too.
NEEDS = toolchains.RUN_DESKTOP | {toolchains.Need.GPU_VALIDATION, toolchains.Need.SOFTWARE_VULKAN}
# How much of this command holds the tree against killed builds (tools/lib/buildguard.py): the build, not the tests, so stopping a hung test tears nothing.
BUILD_GUARD = buildguard.Scope.PHASES


PROJECT_DIR = cli.Positional("project-dir", "the directory holding the project's project.xml, relative to where you ran the tool", cli.text)
GPU_VALIDATION = cli.Option("--gpu-validation", "level", f"how much the graphics backend checks the tests' GPU use (default {gpuvalidation.TEST_DEFAULT.value})", cli.Choices(gpuvalidation.entries))
TEST_ARGS = cli.Tail("test-args", "passed to each of the project's test programs (--filter, for one)")
CLI = cli.Command(doc=__doc__, arguments=(PROJECT_DIR, GPU_VALIDATION, TEST_ARGS), installs=True)


def run(arguments: cli.Arguments) -> None:
    project_dir = projectgen.project_dir_given(arguments[PROJECT_DIR])
    # Before anything installs or builds.
    try:
        tests = projectgen.plan(project_dir, util.repo_root()).tests
    except projectgen.ProjectError as error:
        print(f"Error: {error}")
        sys.exit(1)
    if not tests:
        print(f"Error: {project_dir} has no tests: a project's test programs are its tests/<name>/*.csproj")
        sys.exit(1)
    validation = arguments[GPU_VALIDATION] or gpuvalidation.TEST_DEFAULT
    tc = toolchains.ensure_toolchains(gpuvalidation.needs(NEEDS, validation))
    gpuvalidation.apply(validation, tc)
    # A test program needs of scons what the desktop executable does (buildtargets.desktop_targets), the engine's native library included; its own dotnet build then builds the engine assemblies it references.
    with buildguard.guard(tc.cargo):
        # Inside the guard, so the children see its token (buildguard.ENV_TOKEN).
        env = toolchains.tool_env(tc)
        util.run(["scons", *buildtargets.desktop_targets(buildtype.DEFAULT)], cwd=util.repo_root(), env=env)
        buildguard.record_project(project_dir)
        try:
            layout = projectgen.build_tests(project_dir, util.repo_root(), tc.dotnet, shadergen.ShaderTools(cargo=tc.cargo, dxc=tc.dxc, engine_root=util.repo_root()))
        except (projectgen.ProjectError, projectgen.ProjectBuildError, shadergen.ShaderError) as error:
            print(f"Error: {error}")
            sys.exit(1)
    command = projectgen.tests_command(layout, tc.dotnet, arguments[TEST_ARGS])
    print("Executing: " + " ".join(command))
    sys.exit(subprocess.run(command, cwd=util.repo_root(), env=softvulkan.native_suite_env(dict(os.environ))).returncode)


if __name__ == "__main__":
    cli.main(CLI, run)
