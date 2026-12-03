"""`./tool.bat provision [local|user-wide]` -- where the tool installs toolchains it can't find: `local` (the default) into the main checkout's .tools/, `user-wide` into your user cache and the tools' standard user locations, shared by every checkout. The choice is remembered user-wide and only affects future installs; nothing already installed moves. With no argument, prints the current choice."""

import sys

from lib import provision
from lib import util


def run(args: list[str]) -> None:
    if args == ["local"]:
        provision.set_user_wide(False)
    elif args == ["user-wide"]:
        provision.set_user_wide(True)
    elif args:
        print(f"provision takes `local`, `user-wide`, or nothing (got: {' '.join(args)})")
        sys.exit(1)
    if provision.user_wide_selected():
        print(f"New toolchain installs go user-wide (remembered in {provision.user_wide_marker()}).")
    else:
        print(f"New toolchain installs go into {provision.local_root(util.repo_root())}.")


if __name__ == "__main__":
    run(sys.argv[1:])
