"""Regenerates the public-API dump under docs/api.

It regenerates the public-API dump under docs/api, one markdown file per module; `--check` is the CI staleness gate."""

import os
import sys

from lib import buildguard
from lib import buildtargets
from lib import apigen
from lib import cli
from lib import toolchains
from lib import util

# What this command resolves before it starts (toolchains.ensure_toolchains); `./tool.bat provision --resolve api` reads it too.
NEEDS = toolchains.BUILD
# How much of this command holds the tree against killed builds (tools/lib/buildguard.py).
BUILD_GUARD = buildguard.Scope.WHOLE


CHECK = cli.Flag("--check", "fail if the committed dump is stale, and write nothing")
CLI = cli.Command(doc=__doc__, arguments=(CHECK,), installs=True)


def run(arguments: cli.Arguments) -> None:
    check = arguments[CHECK]
    tc = toolchains.ensure_toolchains(NEEDS)
    with buildguard.guard(tc.cargo):
        root = util.repo_root()
        src = os.path.join(root, "src")
        env = toolchains.tool_env(tc)
        # The dumped C# assemblies need what every build of the engine's assemblies does: the Generated/ bindings and the engine libraries' shaders. Not the native library (src/NativeDesktop.props): the dump only reflects over the assemblies. A cold run can auto-heal stale webgpu bindings, which is no gate hazard: CI's check step hard-errors on that staleness first.
        util.run(["scons", *buildtargets.ENGINE_LIBRARY_TARGETS], cwd=root, env=env)
        # Absolute because the cargo run has cwd=src and the dotnet run has cwd=root.
        rust_json = os.path.join(src, "target", "api-rust.json")
        cs_json = os.path.join(src, "target", "api-cs.json")
        util.run([tc.cargo, "run", "-p", "buckminster-api-dump", "--", rust_json], cwd=src)
        dump_csproj = os.path.join(src, "api-dump", "cs", "Buckminster.ApiDump.csproj")
        util.run([tc.dotnet, "build", dump_csproj], cwd=root)
        util.run([tc.dotnet, "run", "--project", dump_csproj, "--no-build", "--", cs_json], cwd=root)
        sys.exit(apigen.generate(rust_json, cs_json, root, check=check))


if __name__ == "__main__":
    cli.main(CLI, run)
