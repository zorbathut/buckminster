"""`./tool.bat run <project-dir> [args...]` -- build the engine, generate and build the Buckminster project in <project-dir> (the directory holding its project.xml, relative to where you ran the tool), and run its desktop executable with the remaining arguments (--headless, for one)."""

import os
import subprocess
import sys

from lib import projectgen
from lib import shadergen
from lib import toolchains
from lib import util

# What this command resolves before it starts (toolchains.ensure_toolchains); `./tool.bat provision --resolve run` reads it too.
NEEDS = toolchains.RUN_DESKTOP


def run(args: list[str]) -> None:
    if not args:
        print("usage: ./tool.bat run <project-dir> [args for the executable...]")
        sys.exit(1)
    invocation_dir = os.environ.get("BUCKMINSTER_INVOCATION_DIR")
    if invocation_dir is None:
        raise RuntimeError("BUCKMINSTER_INVOCATION_DIR is not set -- run this via ./tool.bat run, which records the directory it was invoked from")
    project_dir = os.path.abspath(os.path.join(invocation_dir, args[0]))
    tc = toolchains.ensure_toolchains(NEEDS)
    env = toolchains.tool_env(tc)
    # The engine's native half and generated bindings first, through scons's ordering; the project's own dotnet build then builds the engine assemblies it references, and nothing a desktop run doesn't use (the wasm hosts).
    util.run(["scons", "build-rust", "build-codegen"], cwd=util.repo_root(), env=env)
    try:
        layout = projectgen.build(project_dir, util.repo_root(), tc.dotnet, shadergen.ShaderTools(cargo=tc.cargo, dxc=tc.dxc, engine_root=util.repo_root()))
        dll = projectgen.executable(layout, util.repo_root(), tc.dotnet)
    except (projectgen.ProjectError, projectgen.ProjectBuildError, shadergen.ShaderError) as error:
        print(f"Error: {error}")
        sys.exit(1)
    command = [tc.dotnet, dll] + args[1:]
    print("Executing: " + " ".join(command))
    # The project's own directory as cwd: that's where a project's relative paths (future assets) are rooted.
    sys.exit(subprocess.run(command, cwd=project_dir).returncode)


if __name__ == "__main__":
    run(sys.argv[1:])
