"""Force-regenerates the committed webgpu-sys bindings, for header and pin bumps.

It regenerates them from the vendored headers. Normal builds regenerate only when the staleness stamp trips (policy in tools/lib/webgpubindings.py)."""

import sys

from lib import buildguard
from lib import cli
from lib import toolchains
from lib import webgpubindings

# What this command resolves before it starts (toolchains.ensure_toolchains); `./tool.bat provision --resolve webgpu-bindgen` reads it too.
NEEDS = frozenset({toolchains.Need.RUST})
# How much of this command holds the tree against killed builds (tools/lib/buildguard.py): none, since it writes only committed files, whose stamp reads a torn write as stale.
BUILD_GUARD = buildguard.Scope.NONE


CLI = cli.Command(doc=__doc__, installs=True)


def run(arguments: cli.Arguments) -> None:
    bindgen = webgpubindings.bindgen_path()
    if bindgen is None:
        print(webgpubindings.missing_bindgen_message())
        sys.exit(1)
    cargo = toolchains.ensure_toolchains(NEEDS).cargo
    sys.exit(webgpubindings.regenerate(bindgen, cargo))


if __name__ == "__main__":
    cli.main(CLI, run)
