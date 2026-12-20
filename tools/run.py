"""Builds a project and runs its desktop executable.

It builds what the project's desktop executable needs (not its tests), generates and builds the Buckminster project in <project-dir>, and runs its desktop executable with the remaining arguments. --configuration picks how much of it is debuggable (ARCHITECTURE.md "Build types") and --gpu-validation whether the graphics backend checks it (ARCHITECTURE.md "GPU validation"); both go before <project-dir>, since everything after that goes to the game."""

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
from lib import toolchains
from lib import util

# What this command resolves before it starts (toolchains.ensure_toolchains); `./tool.bat provision --resolve run` reads it too.
NEEDS = toolchains.RUN_DESKTOP | {toolchains.Need.GPU_VALIDATION}
# How much of this command holds the tree against killed builds (tools/lib/buildguard.py): the build, not the game.
BUILD_GUARD = buildguard.Scope.PHASES


PROJECT_DIR = cli.Positional("project-dir", "the directory holding the project's project.xml, relative to where you ran the tool", cli.text)
CONFIGURATION = cli.Option("--configuration", "type", f"how far down the game, the engine and third-party code the build is debuggable (default {buildtype.DEFAULT.value})", cli.Choices(buildtype.entries))
GPU_VALIDATION = cli.Option("--gpu-validation", "level", f"how much the graphics backend checks the game's GPU use (default {gpuvalidation.Level.OFF.value})", cli.Choices(gpuvalidation.entries))
GAME_ARGS = cli.Tail("game-args", "passed to the game's executable (--headless, for one)")
CLI = cli.Command(doc=__doc__, arguments=(PROJECT_DIR, CONFIGURATION, GPU_VALIDATION, GAME_ARGS), installs=True)


def run(arguments: cli.Arguments) -> None:
    invocation_dir = os.environ.get("BUCKMINSTER_INVOCATION_DIR")
    if invocation_dir is None:
        raise RuntimeError("BUCKMINSTER_INVOCATION_DIR is not set -- run this via ./tool.bat run, which records the directory it was invoked from")
    project_dir = os.path.abspath(os.path.join(invocation_dir, arguments[PROJECT_DIR]))
    build_type = arguments[CONFIGURATION] or buildtype.DEFAULT
    validation = arguments[GPU_VALIDATION] or gpuvalidation.Level.OFF
    tc = toolchains.ensure_toolchains(gpuvalidation.needs(NEEDS, validation))
    gpuvalidation.apply(validation, tc)
    # What the desktop executable needs from scons (buildtargets.desktop_targets); its own dotnet build then builds the engine assemblies it references, and nothing a desktop run doesn't use (the project's tests, the wasm hosts).
    with buildguard.guard(tc.cargo):
        # Inside the guard, so the children see its token (buildguard.ENV_TOKEN).
        env = toolchains.tool_env(tc)
        util.run(["scons", *buildtargets.desktop_targets(build_type)], cwd=util.repo_root(), env=env)
        buildguard.record_project(project_dir)
        try:
            properties = build_type.msbuild_properties(projectgen.plan(project_dir, util.repo_root()).desktop_project, util.repo_root())
            layout = projectgen.build_desktop(project_dir, util.repo_root(), tc.dotnet, shadergen.ShaderTools(cargo=tc.cargo, dxc=tc.dxc, engine_root=util.repo_root()), properties)
            dll = projectgen.executable(layout, util.repo_root(), tc.dotnet, properties)
        except (projectgen.ProjectError, projectgen.ProjectBuildError, shadergen.ShaderError) as error:
            print(f"Error: {error}")
            sys.exit(1)
    command = [tc.dotnet, dll, *arguments[GAME_ARGS]]
    print("Executing: " + " ".join(command))
    # The project's own directory as cwd: that's where a project's relative paths (future assets) are rooted.
    sys.exit(subprocess.run(command, cwd=project_dir).returncode)


if __name__ == "__main__":
    cli.main(CLI, run)
