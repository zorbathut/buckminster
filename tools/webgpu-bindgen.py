"""`./tool.bat webgpu-bindgen` -- force-regenerate the committed webgpu-sys bindings from the vendored headers. The maintainer path for header/pin bumps; normal builds regenerate automatically only when the staleness stamp trips (tools/lib/webgpubindings.py has the policy)."""

import sys

from lib import toolchains
from lib import webgpubindings


def run(args: list[str]) -> None:
    if args:
        print(f"webgpu-bindgen takes no arguments (got: {' '.join(args)})")
        sys.exit(1)
    bindgen = webgpubindings.bindgen_path()
    if bindgen is None:
        print(webgpubindings.missing_bindgen_message())
        sys.exit(1)
    cargo = toolchains.ensure_cargo()
    sys.exit(webgpubindings.regenerate(bindgen, cargo))


if __name__ == "__main__":
    run(sys.argv[1:])
