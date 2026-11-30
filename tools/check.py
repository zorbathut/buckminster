"""`./tool.bat check` -- static gates: the build tooling's unit tests (tools/lib/*_test.py), pyright strict over the build tooling (config: [tool.pyright] in tools/lib/pyproject.toml), rustfmt, and clippy. CI-enforced."""

import os
import sys
import unittest

from lib import toolchains
from lib import util
from lib import webgpubindings


def run(args: list[str]) -> None:
    if args:
        print(f"check takes no arguments (got: {' '.join(args)})")
        sys.exit(1)
    # The tooling's unit tests: generator fences and table invariants that only a hand-built registry or the tree's own project files reach, and the source conventions over the tree (conventions.py). In-process, so the environment is this script's (tools/ on sys.path, as `from lib import ...` needs); discovery, so a new *_test.py cannot silently not run.
    suite = unittest.TestLoader().discover(start_dir=os.path.join(util.repo_root(), "tools", "lib"), pattern="*_test.py")
    if not unittest.TextTestRunner(verbosity=2).run(suite).wasSuccessful():
        sys.exit(1)
    # -I: build.py/test.py shadow packages other tooling imports (same hazard bootstrap.py documents for poetry). First run downloads a pinned node runtime user-local (the pip pyright package's mechanism).
    util.run([sys.executable, "-I", "-m", "pyright", "--project", os.path.join(util.repo_root(), "tools", "lib")])
    # Never auto-regenerate here: check is the gate CI trusts, and healing in place would let a stale commit pass green. Mutation belongs to the build and ./tool.bat webgpu-bindgen.
    if not webgpubindings.stamp_current():
        print("Error: the committed webgpu-sys bindings are stale (vendored headers, generation flags, or generated files changed -- tools/lib/webgpubindings.py); run ./tool.bat webgpu-bindgen and commit the diff.")
        sys.exit(1)
    # clippy runs build scripts, and webgpu-sys's build.rs needs the wgpu-native artifact; provision it here so a fresh machine fails in a provisioning step with real instructions, not inside cargo.
    toolchains.ensure_wgpu_native()
    # Through the pin, never PATH; cwd src/ for rust-toolchain.toml discovery.
    cargo = toolchains.ensure_cargo()
    src = os.path.join(util.repo_root(), "src")
    util.run([cargo, "fmt", "--check"], cwd=src)
    util.run([cargo, "clippy", "--workspace", "--all-targets", "--", "-D", "warnings"], cwd=src)


if __name__ == "__main__":
    run(sys.argv[1:])
