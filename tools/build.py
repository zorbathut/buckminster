"""`./tool.bat build` -- audit/provision toolchains, then run the SCons build. Extra args pass through to scons (e.g. `./tool.bat build build-rust`)."""

import sys

from lib import toolchains
from lib import util


def run(args: list[str]) -> None:
    tc = toolchains.ensure_toolchains(toolchains.BUILD)
    env = toolchains.tool_env(tc)
    util.run(["scons"] + args, cwd=util.repo_root(), env=env)


if __name__ == "__main__":
    run(sys.argv[1:])
