"""Regenerates the committed license notices of the pinned wgpu-native.

They live in src/webgpu-sys/wgpu-native-notices/, and change with a pin bump. It fetches wgpu-native's source at the tag and its crates (the network, once), then runs the notices collector (tools/lib/notices.py) over its lockfile for each release triple. Builds write every other notices file themselves."""

import os
import subprocess
import sys

from lib import buildguard
from lib import cli
from lib import notices
from lib import provision
from lib import rustc
from lib import toolchains
from lib import util

# What this command resolves before it starts (toolchains.ensure_toolchains); `./tool.bat provision --resolve notices` reads it too.
NEEDS = frozenset({toolchains.Need.RUST})
# How much of this command holds the tree against killed builds (tools/lib/buildguard.py): none, since it writes only the committed notices and a checkout outside the tree.
BUILD_GUARD = buildguard.Scope.NONE


WGPU_NATIVE = cli.Flag("--wgpu-native", "regenerate src/webgpu-sys/wgpu-native-notices/ for the pinned wgpu-native, the only notices this command writes", required=True)
CLI = cli.Command(doc=__doc__, arguments=(WGPU_NATIVE,), installs=True)


def run(arguments: cli.Arguments) -> None:
    cargo = toolchains.ensure_toolchains(NEEDS).cargo
    tag = toolchains.wgpu_native_artifact().version
    source = os.path.join(provision.user_cache_root(), "wgpu-native-src", tag)
    if not os.path.isdir(source):
        util.run(["git", "clone", "--depth", "1", "--branch", tag, "https://github.com/gfx-rs/wgpu-native.git", source])
    # The engine's toolchain's own cargo, not the rustup proxy: wgpu-native's rust-toolchain.toml would otherwise have rustup install the toolchain it names, and resolving its lockfile needs no particular one.
    pinned_cargo = os.path.join(rustc.sysroot(cargo), "bin", os.path.basename(cargo))
    util.run([pinned_cargo, "fetch", "--locked"], cwd=source)
    try:
        for triple in notices.WGPU_NATIVE_TRIPLES:
            path = notices.wgpu_native_notices_path(triple)
            notices.write_if_changed(path, notices.wgpu_native_notices(pinned_cargo, source, tag, triple))
            print(f"Wrote {path}")
    except notices.NoticesError as error:
        print(f"Error: {error}")
        sys.exit(1)
    if subprocess.run(["git", "diff", "--quiet", "--", os.path.dirname(notices.wgpu_native_notices_path(notices.WGPU_NATIVE_TRIPLES[0]))], cwd=util.repo_root()).returncode != 0:
        print("The wgpu-native notices changed; commit them with the pin bump.")


if __name__ == "__main__":
    cli.main(CLI, run)
