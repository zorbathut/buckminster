"""Chooses where missing toolchains install, or installs what a command needs.

Where the tool installs toolchains it can't find: `local` (the default) into the main checkout's .tools/, `user-wide` into your user cache and the tools' standard user locations, shared by every checkout. The choice is remembered user-wide and only affects future installs; nothing already installed moves. With no argument, prints the current choice.

`--github-cache-outputs` writes CI's caches (lib/provision.py CACHE_NAMES) into a workflow step's outputs: each one's key, derived from the files that decide its content, and what it holds.

`--resolve <command>` resolves and installs everything that command needs (its module's NEEDS), then stops: provisioning's failures told apart from the command's own, as the remote test worker needs (build/worker.py). That includes the pinned Rust toolchain, which rustup otherwise installs on first cargo use, inside the command."""

import os
import sys

from lib import buildguard
from lib import cli
from lib import matrix
from lib import provision
from lib import toolchains
from lib import util
from lib import vocabulary

# How much of this command holds the tree against killed builds (tools/lib/buildguard.py): none, since installs take provision's own lock and rename into place.
BUILD_GUARD = buildguard.Scope.NONE


_LOCAL = "local"
_USER_WIDE = "user-wide"


def _mode_entries(host: matrix.Platform) -> list[vocabulary.Entry[bool]]:
    """Each install location, by whether it's user-wide."""
    return [vocabulary.Entry(_LOCAL, False), vocabulary.Entry(_USER_WIDE, True)]


def _command_entries(host: matrix.Platform) -> list[vocabulary.Entry[str]]:
    """The commands that resolve toolchains, which --resolve takes."""
    return [vocabulary.Entry(name, name) for name in util.command_names() if toolchains.command_needs(name) is not None]


USER_WIDE = cli.OptionalPositional("where", "where future installs go; without it, prints the current choice", cli.Choices(_mode_entries))
RESOLVE = cli.Option("--resolve", "command", "resolve and install everything this command needs, then stop", cli.Choices(_command_entries))
GITHUB_CACHE_OUTPUTS = cli.Flag("--github-cache-outputs", "write CI's cache keys and paths into a GitHub Actions step's outputs")
CLI = cli.Command(doc=__doc__, arguments=(USER_WIDE, RESOLVE, GITHUB_CACHE_OUTPUTS), exclusive=((USER_WIDE, RESOLVE, GITHUB_CACHE_OUTPUTS),))


def run(arguments: cli.Arguments) -> None:
    user_wide = arguments[USER_WIDE]
    resolve = arguments[RESOLVE]
    if arguments[GITHUB_CACHE_OUTPUTS]:
        output = os.environ.get("GITHUB_OUTPUT")
        if not output:
            print("provision --github-cache-outputs writes GitHub Actions step outputs, and GITHUB_OUTPUT isn't set: run it in a workflow step")
            sys.exit(1)
        with open(output, "a", encoding="utf-8") as handle:
            handle.write(provision.github_cache_outputs(util.repo_root()))
        return
    if resolve is not None:
        needs = toolchains.command_needs(resolve)
        assert needs is not None, "the vocabulary holds only commands with NEEDS"
        tc = toolchains.ensure_toolchains(needs)
        if tc.has(toolchains.Need.RUST):
            # From src/, where rust-toolchain.toml makes rustup install the pin.
            util.run([tc.cargo, "--version"], cwd=os.path.join(util.repo_root(), "src"))
        print(f"Everything `{resolve}` needs is in place.")
        return
    if user_wide is not None:
        provision.set_user_wide(user_wide)
    if provision.user_wide_selected():
        print(f"New toolchain installs go user-wide (remembered in {provision.user_wide_marker()}).")
    else:
        print(f"New toolchain installs go into {provision.local_root(util.repo_root())}.")


if __name__ == "__main__":
    cli.main(CLI, run)
