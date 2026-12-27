"""Chooses where missing toolchains install, or installs what a command needs.

Where the tool installs what this machine lacks: `local` (the default) into the main checkout's .tools/; `user` into your user cache and the toolchains' standard per-user places, shared by every checkout; `system` through the system's package manager where it has the package (asking before anything that needs admin rights), and user-wide otherwise. Whatever is already installed, at any of them, is used as it is. The choice is remembered user-wide and only affects future installs; nothing already installed moves. With no argument, prints the current choice. Any command that installs takes --local, --user or --system to override it for one run.

`--github-cache-outputs` writes CI's caches (lib/cicaches.py) into a workflow step's outputs: each one's key, derived from the files that decide its content, and what it holds.

`--android-sdk` shows the license of Google's Android SDK and asks whether you accept it, which only you can, for your own account; then installs the packages of it the Android tests need, about 5 GB unpacked. Those tests don't run until you have. A build server names the hash of the license its owner accepted in BUCKMINSTER_ANDROID_SDK_LICENSE instead; BUCKMINSTER_PROVISION_YES accepts no license.

`--relock-lavapipe` solves the pinned lavapipe's packages afresh for every platform and rewrites its locks (tools/lib/locks/), for a bump (tools/lib/softvulkan.py).

`--resolve <command>` resolves and installs everything that command needs (its module's NEEDS), then stops: provisioning's failures told apart from the command's own, as the remote test worker needs (build/worker.py). That includes the pinned Rust toolchain, which rustup otherwise installs on first cargo use, inside the command."""

import os
import sys

from lib import androidsdk
from lib import buildguard
from lib import cicaches
from lib import cli
from lib import matrix
from lib import provision
from lib import softvulkan
from lib import toolchains
from lib import util
from lib import vocabulary

# How much of this command holds the tree against killed builds (tools/lib/buildguard.py): none, since installs take provision's own lock and rename into place.
BUILD_GUARD = buildguard.Scope.NONE


def _scope_entries(host: matrix.Host) -> list[vocabulary.Entry[provision.Scope]]:
    """Each install scope, nearest first."""
    return [vocabulary.Entry(scope.value, scope) for scope in provision.Scope]


def _command_entries(host: matrix.Host) -> list[vocabulary.Entry[str]]:
    """The commands that resolve toolchains, which --resolve takes."""
    return [vocabulary.Entry(name, name) for name in util.command_names() if toolchains.command_needs(name) is not None]


SCOPE = cli.OptionalPositional("where", "where future installs go; without it, prints the current choice", cli.Choices(_scope_entries))
RESOLVE = cli.Option("--resolve", "command", "resolve and install everything this command needs, then stop", cli.Choices(_command_entries))
GITHUB_CACHE_OUTPUTS = cli.Flag("--github-cache-outputs", "write CI's cache keys and paths into a GitHub Actions step's outputs")
ANDROID_SDK = cli.Flag("--android-sdk", "show the license of Google's Android SDK, ask whether you accept it, and install what the Android tests need of it")
RELOCK_LAVAPIPE = cli.Flag("--relock-lavapipe", "solve the pinned lavapipe's packages afresh and rewrite its locks, for a bump")
CLI = cli.Command(doc=__doc__, arguments=(SCOPE, RESOLVE, GITHUB_CACHE_OUTPUTS, ANDROID_SDK, RELOCK_LAVAPIPE), exclusive=((SCOPE, RESOLVE, GITHUB_CACHE_OUTPUTS, ANDROID_SDK, RELOCK_LAVAPIPE),), installs=True)


_DESCRIPTION = {
    provision.Scope.LOCAL: "into this checkout's .tools/",
    provision.Scope.USER: "user-wide",
    provision.Scope.SYSTEM: "through the system's package manager where it has the package, and user-wide otherwise",
}


def run(arguments: cli.Arguments) -> None:
    scope = arguments[SCOPE]
    resolve = arguments[RESOLVE]
    if arguments[GITHUB_CACHE_OUTPUTS]:
        output = os.environ.get("GITHUB_OUTPUT")
        if not output:
            print("provision --github-cache-outputs writes GitHub Actions step outputs, and GITHUB_OUTPUT isn't set: run it in a workflow step")
            sys.exit(1)
        with open(output, "a", encoding="utf-8") as handle:
            handle.write(cicaches.github_outputs(util.repo_root()))
        return
    if arguments[ANDROID_SDK]:
        try:
            session = provision.Session.from_environment(util.repo_root())
            androidsdk.accept(session)
        except provision.Abort as error:
            print(f"Error: {error}")
            sys.exit(1)
        toolchains.ensure_toolchains(toolchains.ANDROID_NEEDS)
        print("Everything the Android tests need is in place.")
        return
    if arguments[RELOCK_LAVAPIPE]:
        repo = util.repo_root()
        session = provision.Session.from_environment(repo)
        try:
            micromamba = os.path.join(provision.resolve_artifact(session, softvulkan.MICROMAMBA), softvulkan.MICROMAMBA_EXECUTABLE)
            softvulkan.relock(repo, micromamba)
        except provision.Abort as error:
            print(f"Error: {error}")
            sys.exit(1)
        return
    if resolve is not None:
        needs = toolchains.command_needs(resolve)
        assert needs is not None, "the vocabulary holds only commands with NEEDS"
        try:
            needs = toolchains.without_unusable_android(needs)
        except provision.Abort as error:
            print(f"Error: {error}")
            sys.exit(1)
        tc = toolchains.ensure_toolchains(needs)
        if tc.has(toolchains.Need.RUST):
            # From src/, where rust-toolchain.toml makes rustup install the pin.
            util.run([tc.cargo, "--version"], cwd=os.path.join(util.repo_root(), "src"))
        print(f"Everything `{resolve}` needs is in place.")
        return
    if scope is not None:
        provision.store_scope(scope)
    stored = provision.stored_scope()
    if stored is None:
        print(f"No install preference chosen yet: the next run that installs something asks, or installs into {provision.local_root(util.repo_root())} when it can't ask.")
    else:
        print(f"New installs go {_DESCRIPTION[stored]} (remembered in {provision.scope_file()}).")


if __name__ == "__main__":
    cli.main(CLI, run)
