"""Builds the engine, or the scons targets you name.

It audits and provisions the toolchains, then runs the SCons build. Its arguments pass through to scons: the targets to build (all of `build` by default), and scons's own options (`-H` lists them)."""

from lib import buildguard
from lib import buildtargets
from lib import cli
from lib import toolchains
from lib import util

# What this command resolves before it starts (toolchains.ensure_toolchains); `./tool.bat provision --resolve build` reads it too.
NEEDS = toolchains.BUILD
# How much of this command holds the tree against killed builds (tools/lib/buildguard.py).
BUILD_GUARD = buildguard.Scope.WHOLE


SCONS_ARGS = cli.Tail("scons-args", "targets to build, and scons options", lists=buildtargets.target_entries)
CLI = cli.Command(doc=__doc__, arguments=(SCONS_ARGS,), installs=True)


def run(arguments: cli.Arguments) -> None:
    tc = toolchains.ensure_toolchains(NEEDS)
    with buildguard.guard(tc.cargo):
        # Inside the guard, so the children see its token (buildguard.ENV_TOKEN).
        env = toolchains.tool_env(tc)
        util.run(["scons", *arguments[SCONS_ARGS]], cwd=util.repo_root(), env=env)


if __name__ == "__main__":
    cli.main(CLI, run)
