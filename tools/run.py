"""Builds a project and runs its desktop executable.

It builds what the project's desktop executable needs (not its tests), generates and builds the Buckminster project in <project-dir>, and runs its desktop executable with the remaining arguments."""

import os
import subprocess
import sys

from lib import buildguard
from lib import buildtargets
from lib import cli
from lib import projectgen
from lib import shadergen
from lib import toolchains
from lib import util

# What this command resolves before it starts (toolchains.ensure_toolchains); `./tool.bat provision --resolve run` reads it too.
NEEDS = toolchains.RUN_DESKTOP
# How much of this command holds the tree against killed builds (tools/lib/buildguard.py): the build, not the game.
BUILD_GUARD = buildguard.Scope.PHASES


PROJECT_DIR = cli.Positional("project-dir", "the directory holding the project's project.xml, relative to where you ran the tool", cli.text)
GAME_ARGS = cli.Tail("game-args", "passed to the game's executable (--headless, for one)")
CLI = cli.Command(doc=__doc__, arguments=(PROJECT_DIR, GAME_ARGS))


def run(arguments: cli.Arguments) -> None:
    invocation_dir = os.environ.get("BUCKMINSTER_INVOCATION_DIR")
    if invocation_dir is None:
        raise RuntimeError("BUCKMINSTER_INVOCATION_DIR is not set -- run this via ./tool.bat run, which records the directory it was invoked from")
    project_dir = os.path.abspath(os.path.join(invocation_dir, arguments[PROJECT_DIR]))
    tc = toolchains.ensure_toolchains(NEEDS)
    # What the desktop executable needs from scons (buildtargets.executable_targets); its own dotnet build then builds the engine assemblies it references, and nothing a desktop run doesn't use (the project's tests, the wasm hosts).
    with buildguard.guard(tc.cargo):
        # Inside the guard, so the children see its token (buildguard.ENV_TOKEN).
        env = toolchains.tool_env(tc)
        util.run(["scons", *buildtargets.executable_targets(None, buildtargets.BuildKind.DEV)], cwd=util.repo_root(), env=env)
        buildguard.record_project(project_dir)
        try:
            layout = projectgen.build_desktop(project_dir, util.repo_root(), tc.dotnet, shadergen.ShaderTools(cargo=tc.cargo, dxc=tc.dxc, engine_root=util.repo_root()), [])
            dll = projectgen.executable(layout, util.repo_root(), tc.dotnet, [])
        except (projectgen.ProjectError, projectgen.ProjectBuildError, shadergen.ShaderError) as error:
            print(f"Error: {error}")
            sys.exit(1)
    command = [tc.dotnet, dll, *arguments[GAME_ARGS]]
    print("Executing: " + " ".join(command))
    # The project's own directory as cwd: that's where a project's relative paths (future assets) are rooted.
    sys.exit(subprocess.run(command, cwd=project_dir).returncode)


if __name__ == "__main__":
    cli.main(CLI, run)
