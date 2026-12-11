"""`./tool.bat build` -- audit/provision toolchains, then run the SCons build. Extra args pass through to scons (e.g. `./tool.bat build build-rust`)."""

import sys

from lib import buildguard
from lib import toolchains
from lib import util

# What this command resolves before it starts (toolchains.ensure_toolchains); `./tool.bat provision --resolve build` reads it too.
NEEDS = toolchains.BUILD
# How much of this command holds the tree against killed builds (tools/lib/buildguard.py).
BUILD_GUARD = buildguard.Scope.WHOLE


def run(args: list[str]) -> None:
    tc = toolchains.ensure_toolchains(NEEDS)
    with buildguard.guard(tc.cargo):
        # Inside the guard, so the children see its token (buildguard.ENV_TOKEN).
        env = toolchains.tool_env(tc)
        util.run(["scons"] + args, cwd=util.repo_root(), env=env)


if __name__ == "__main__":
    run(sys.argv[1:])
