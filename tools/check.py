"""`./tool.bat check` -- static gates: pyright strict over the build tooling (config: [tool.pyright] in tools/lib/pyproject.toml), rustfmt, and clippy. CI-enforced."""

import os
import sys

from lib import toolchains
from lib import util
from lib import webgpubindings


def run(args: list[str]) -> None:
    if args:
        print(f"check takes no arguments (got: {' '.join(args)})")
        sys.exit(1)
    # The pyright config lives in tools/lib/pyproject.toml ([tool.pyright]). -I: build.py/test.py shadow packages other tooling imports (same hazard bootstrap.py documents for poetry). First run downloads a pinned node runtime user-local (the pip pyright package's mechanism) -- consistent with the provisioning policy.
    util.run([sys.executable, "-I", "-m", "pyright", "--project", os.path.join(util.repo_root(), "tools", "lib")])
    # Never auto-regenerate here: check is the gate CI trusts, and healing a stale commit in place would let it ride through green while the repo's bindings stay wrong. Mutation belongs to the build entry points and ./tool.bat webgpu-bindgen.
    if not webgpubindings.stamp_current():
        print("Error: the committed webgpu-sys bindings are stale (vendored headers, generation flags, or generated files changed -- tools/lib/webgpubindings.py); run ./tool.bat webgpu-bindgen and commit the diff.")
        sys.exit(1)
    # clippy runs build scripts, and webgpu-sys's build.rs resolves the wgpu-native artifact -- provision it here so a fresh machine's check doesn't die inside cargo instead of in a provisioning step with real instructions.
    toolchains.ensure_wgpu_native()
    # cargo through the pin (never PATH), cwd src/ for rust-toolchain.toml discovery -- same rules as every cargo invocation in this tree.
    cargo = toolchains.ensure_cargo()
    src = os.path.join(util.repo_root(), "src")
    util.run([cargo, "fmt", "--check"], cwd=src)
    util.run([cargo, "clippy", "--workspace", "--all-targets", "--", "-D", "warnings"], cwd=src)


if __name__ == "__main__":
    run(sys.argv[1:])
