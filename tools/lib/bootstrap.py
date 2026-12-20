"""Tool-environment bootstrap: verifies and self-heals the tools venv, then dispatches to a command script. Runs under the system python; everything past this file runs inside the poetry-managed venv."""

import os
import sys

# Gate before importing anything of ours: lib modules use 3.10+ syntax that fails with a bewildering TypeError on older interpreters. (X | Y annotations parse on old pythons and only fail when evaluated, so this check is reachable.)
if sys.version_info < (3, 10):
    print("--------")
    print(f"Error: Python 3.10+ is required; this is {sys.version.split()[0]}.")
    print("Please install a newer Python from https://www.python.org/downloads/ or your package manager.")
    sys.exit(1)

# Running as a script puts tools/lib/ on sys.path, but imports are `from lib import x`, so add tools/ too. append, not insert(0), as in SConstruct.
sys.path.append(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))

import shutil
import subprocess

from lib import provision
from lib import util


HELP = ("-h", "--help")


def print_usage() -> None:
    print("Usage: ./tool.bat <command> [args...]")
    print("Commands: " + ", ".join(util.command_names()))
    print("`./tool.bat --help` says what each does, and `./tool.bat <command> --help` what it takes.")


def verify_venv(venv_python: str) -> bool:
    """Check that the venv python runs and poetry works inside it."""
    if not os.path.exists(venv_python):
        return False
    try:
        result = subprocess.run([venv_python, "--version"], capture_output=True, timeout=10)
        if result.returncode != 0:
            return False
        result = subprocess.run([venv_python, "-X", "utf8", "-I", "-m", "poetry", "--version"], capture_output=True, timeout=30)
        return result.returncode == 0
    except (subprocess.TimeoutExpired, FileNotFoundError):
        return False


def execute(token: str | None, args: list[str]) -> None:
    # The tools run in Python's UTF-8 mode on every OS, so text from git, cargo and files decodes as UTF-8 rather than in Windows' ANSI code page (ARCHITECTURE.md "Build tooling"). tool.bat starts this file with -X utf8; without it, the first git output read here (provision.main_checkout) would decode in the wrong encoding.
    if not sys.flags.utf8_mode:
        print("--------")
        print("Error: the tool's bootstrap runs in Python's UTF-8 mode; start it through ./tool.bat (or with `python3 -X utf8`).")
        sys.exit(1)
    # Without -u our prints get block-buffered on a pipe while children write straight through, so output arrives out of order. (Dispatched scripts run under `python -u`.)
    sys.stdout.reconfigure(line_buffering=True)  # type: ignore[union-attr]

    # Every Python this launches inherits UTF-8 mode; one started with -I ignores this, so those calls pass -X utf8 themselves.
    os.environ["PYTHONUTF8"] = "1"

    # Commands that take a path from the user (run's project directory) resolve it against where they were invoked, which the chdir below discards.
    os.environ["BUCKMINSTER_INVOCATION_DIR"] = os.getcwd()
    # Paths below are repo-root-relative; keyed off __file__ so invocation cwd doesn't matter.
    os.chdir(os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__)))))

    if token not in HELP and (token is None or token not in util.command_names()):
        if token is not None:
            print(f"Unknown command: {token}")
        print_usage()
        sys.exit(1)

    # What the bootstrap and its tools download for themselves (pip and poetry packages, pyright's npm package) caches in the install root like any other install: the local .tools/ under a local preference, else each tool's own default cache, the user-wide place. A cache dir the user set explicitly wins. Read before the command parses its flags, so a one-run --user or --system doesn't move these caches (SCOPE_ENV does).
    try:
        scope = provision.bootstrap_scope()
    except provision.Abort as error:
        # Only these caches' place hangs on it here, so the run goes on (`provision <scope>`, which repairs it, included), and whatever installs refuses it properly.
        print(f"Warning: {error}; the tools' own download caches go into the checkout for this run.")
        scope = provision.Scope.LOCAL
    if scope is provision.Scope.LOCAL:
        cache = os.path.join(provision.local_root(os.getcwd()), "cache")
        for variable, name in (("PIP_CACHE_DIR", "pip"), ("POETRY_CACHE_DIR", "poetry"), ("PYRIGHT_PYTHON_CACHE_DIR", "pyright")):
            os.environ.setdefault(variable, os.path.join(cache, name))

    venv_path = os.path.abspath(os.path.join("tools", "lib", ".venv"))
    venv_python = util.platformswitch(
        linux=os.path.join(venv_path, "bin", "python"),
        windows=os.path.join(venv_path, "Scripts", "python.exe"),
        mac=os.path.join(venv_path, "bin", "python"),
    )

    if os.path.exists(venv_path) and not verify_venv(venv_python):
        print("Tools venv appears corrupted, rebuilding...")
        shutil.rmtree(venv_path)

    if not os.path.exists(venv_path):
        print("Creating tools venv...")
        util.run([sys.executable, "-m", "venv", venv_path])
        print("Installing poetry into the tools venv...")
        util.run([venv_python, "-X", "utf8", "-I", "-m", "pip", "install", "--quiet", "poetry"])

    # Poetry runs under -I: otherwise python puts the cwd on sys.path, where our modules shadow packages poetry imports (PyPA `build`, stdlib `test`). The dispatched script below keeps the normal path, since it needs `from lib import ...`.
    # poetry.toml makes this install into tools/lib/.venv. If Windows hits python-poetry issue #10219 here, the known workaround is `poetry config virtualenvs.use-poetry-python true --local`.
    util.run([venv_python, "-X", "utf8", "-I", "-m", "poetry", "install", "--no-root", "--quiet"], cwd=os.path.join("tools", "lib"))

    if token in HELP:
        # The listing imports every command (lib/cli.py), so it runs in the venv like one; tools/ as the cwd puts `lib` on sys.path, as a command's own directory does.
        util.run([venv_python, "-u", "-c", "from lib import cli; cli.print_commands()"], cwd="tools")
        return
    # python puts the script's directory (tools/) on sys.path, which makes `from lib import ...` work. -u keeps child output interleaved under CI log capture.
    util.run([venv_python, "-X", "utf8", "-I", "-m", "poetry", "run", "python", "-u", os.path.join("..", f"{token}.py")] + args, cwd=os.path.join("tools", "lib"))


if __name__ == "__main__":
    execute(sys.argv[1] if len(sys.argv) > 1 else None, sys.argv[2:])
