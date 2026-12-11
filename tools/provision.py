"""`./tool.bat provision [local|user-wide]` -- where the tool installs toolchains it can't find: `local` (the default) into the main checkout's .tools/, `user-wide` into your user cache and the tools' standard user locations, shared by every checkout. The choice is remembered user-wide and only affects future installs; nothing already installed moves. With no argument, prints the current choice.

`./tool.bat provision --github-cache-outputs` writes CI's caches (lib/provision.py CACHE_NAMES) into a workflow step's outputs: each one's key, derived from the files that decide its content, and what it holds.

`./tool.bat provision --resolve <command>` resolves and installs everything that command needs (its module's NEEDS), then stops: provisioning's failures told apart from the command's own, as the remote test worker needs (build/worker.py). That includes the pinned Rust toolchain, which rustup otherwise installs on first cargo use, inside the command."""

import os
import sys

from lib import buildguard
from lib import provision
from lib import toolchains
from lib import util

# How much of this command holds the tree against killed builds (tools/lib/buildguard.py): none, since installs take provision's own lock and rename into place.
BUILD_GUARD = buildguard.Scope.NONE


def run(args: list[str]) -> None:
    if args == ["--github-cache-outputs"]:
        output = os.environ.get("GITHUB_OUTPUT")
        if not output:
            print("provision --github-cache-outputs writes GitHub Actions step outputs, and GITHUB_OUTPUT isn't set: run it in a workflow step")
            sys.exit(1)
        with open(output, "a", encoding="utf-8") as handle:
            handle.write(provision.github_cache_outputs(util.repo_root()))
        return
    if args[:1] == ["--resolve"]:
        needs = toolchains.command_needs(args[1]) if len(args) == 2 else None
        if needs is None:
            print(f"provision --resolve takes one tool.bat command that provisions toolchains (got: {' '.join(args[1:]) or 'nothing'})")
            sys.exit(1)
        tc = toolchains.ensure_toolchains(needs)
        if tc.has(toolchains.Need.RUST):
            # From src/, where rust-toolchain.toml makes rustup install the pin.
            util.run([tc.cargo, "--version"], cwd=os.path.join(util.repo_root(), "src"))
        print(f"Everything `{args[1]}` needs is in place.")
        return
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
