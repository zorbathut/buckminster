"""Runs the static gates, which never modify anything.

The gates: the tooling's unit tests (tools/lib/*_test.py, and build/*_test.py for the remote test runner), pyright strict over the tooling (config: [tool.pyright] in tools/lib/pyproject.toml), rustfmt, clippy, the license gate (tools/lib/notices.py), and the executor roots' per-package features (tools/lib/linkset.py). CI-enforced."""

import faulthandler
import os
import sys
import unittest

from lib import androidprocessor
from lib import buildguard
from lib import cli
from lib import linkset
from lib import notices
from lib import timing
from lib import toolchains
from lib import util
from lib import webgpubindings

# What this command resolves before it starts (toolchains.ensure_toolchains); `./tool.bat provision --resolve check` reads it too.
NEEDS = toolchains.CHECK
# How much of this command holds the tree against killed builds (tools/lib/buildguard.py).
BUILD_GUARD = buildguard.Scope.WHOLE
# The unit tests take about a minute on the slowest host (GitHub's macOS runner); past this they are taken to hang.
_UNIT_TEST_LIMIT_SECONDS = 600


CLI = cli.Command(doc=__doc__, installs=True)


def run(arguments: cli.Arguments) -> None:
    # Before any gate: pyright needs Node, and clippy runs webgpu-sys's build script, which needs the wgpu-native artifact, so a fresh machine fails (or is offered installs) here rather than inside a gate.
    tc = toolchains.ensure_toolchains(NEEDS)
    # The repository-location overrides git exports to what it runs (`git rebase -x`, hooks): the unit tests build throwaway repositories with git, and under these their writes land in this repository instead (its config made bare, its user replaced). The same set build/test_remote.py's GIT_LOCATION_VARS keeps out of its own git calls.
    for name in ("GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_OBJECT_DIRECTORY", "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_COMMON_DIR", "GIT_PREFIX"):
        os.environ.pop(name, None)
    # And the timing sink a test-all row runs this under (lib/timing.py): the unit tests open spans of their own, which aren't the row's.
    for name in (timing.SINK_ENV, timing.RECORD_ENV):
        os.environ.pop(name, None)
    with buildguard.guard(tc.cargo):
        # The tooling's unit tests: generator fences and table invariants that only a hand-built registry or the tree's own project files reach, and the source conventions over the tree (conventions.py). In-process, so the environment is this script's (tools/ on sys.path, as `from lib import ...` needs); discovery, so a new *_test.py cannot silently not run.
        suite = unittest.TestLoader().discover(start_dir=os.path.join(util.repo_root(), "tools", "lib"), pattern="*_test.py")
        # build/ is the remote test runner's own stdlib-only home (build/README.md), run outside tool.bat; its modules import each other as top-level modules, which discovery from its own directory provides.
        suite.addTests(unittest.TestLoader().discover(start_dir=os.path.join(util.repo_root(), "build"), pattern="*_test.py"))
        # A hung test fails the run with every thread's stack, naming the test, rather than holding it until something outside kills it with no trace.
        faulthandler.dump_traceback_later(_UNIT_TEST_LIMIT_SECONDS, exit=True)
        passed = unittest.TextTestRunner(verbosity=2).run(suite).wasSuccessful()
        faulthandler.cancel_dump_traceback_later()
        if not passed:
            sys.exit(1)
        # -I: build.py/test.py shadow packages other tooling imports (same hazard bootstrap.py documents for poetry). pyright runs on the Node resolved above, the first one on PATH; its own npm package lands in PYRIGHT_PYTHON_CACHE_DIR (bootstrap.py).
        # Once for each host test-all runs on, whatever the host: pyright evaluates sys.platform checks statically and skips the branches that can't run there, so one pass leaves the other platforms' code unchecked.
        for platform_name in ("Linux", "Windows", "Darwin"):
            util.run([sys.executable, "-X", "utf8", "-I", "-m", "pyright", "--project", os.path.join(util.repo_root(), "tools", "lib"), "--pythonplatform", platform_name])
        # Never auto-regenerate here: check is the gate CI trusts, and healing in place would let a stale commit pass green. Mutation belongs to the build and ./tool.bat webgpu-bindgen.
        if not webgpubindings.stamp_current():
            print("Error: the committed webgpu-sys bindings are stale (vendored headers, generation flags, or generated files changed -- tools/lib/webgpubindings.py); run ./tool.bat webgpu-bindgen and commit the diff.")
            sys.exit(1)
        # Through the pin, never PATH; cwd src/ for rust-toolchain.toml discovery.
        cargo = tc.cargo
        # The license gate (tools/lib/notices.py): every supported target's crates have identifiable licenses and notice texts.
        if problems := notices.gate(cargo, toolchains.wgpu_native_artifact().version):
            for problem in problems:
                print(f"Error: {problem}")
            sys.exit(1)
        # The executor roots' per-package features, which an export's link set depends on (tools/lib/linkset.py).
        try:
            problems = linkset.gate(cargo, util.repo_root())
        except linkset.LinkSetError as error:
            problems = [str(error)]
        if problems:
            for problem in problems:
                print(f"Error: {problem}")
            sys.exit(1)
        src = os.path.join(util.repo_root(), "src")
        util.run([cargo, "fmt", "--check"], cwd=src)
        util.run([cargo, "clippy", "--workspace", "--all-targets", "--", "-D", "warnings"], cwd=src)
        # The code only iOS compiles, which no host's own lint sees: the app's two crates, and with them every engine crate they link.
        util.run([cargo, "clippy", "-p", notices.IOS_ROOT, "-p", notices.IOS_LAUNCHER, "--all-targets", "--target", notices.IOS_SIMULATOR_TRIPLE, "--", "-D", "warnings"], cwd=src)
        # And only Android. The allowed lint asks for a const thread_local! where one is already const, which it takes for a fault only on Android, whose std gives the macro another shape.
        util.run([cargo, "clippy", "-p", notices.ANDROID_ROOT, "--all-targets", "--target", androidprocessor.EMULATOR.triple, "--", "-D", "warnings", "-A", "clippy::missing-const-for-thread-local"], cwd=src)


if __name__ == "__main__":
    cli.main(CLI, run)
