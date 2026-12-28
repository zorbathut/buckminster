"""Exports a game: builds the Buckminster project as a release and writes it where you say.

It builds <project-dir> as a release for <target> and writes it to <out-dir>: `game/`, the folder you upload (web) or zip up (desktop), and `symbols/`, its debug files (with keep, the default) and `export.json`, the record that ties them to the binaries."""

import os
import sys
import time

from lib import buildguard
from lib import cargodirs
from lib import cli
from lib import export
from lib import matrix
from lib import projectgen
from lib import shadergen
from lib import toolchains
from lib import util
from lib import vocabulary
from lib import wasmnative
from lib import webvariant

# What this command resolves before it starts (toolchains.ensure_toolchains); `./tool.bat provision --resolve export` reads it too. Every target's: a desktop export builds only Rust and .NET, but a web one links the WebGPU provider too.
NEEDS = toolchains.BUILD
# How much of this command holds the tree against killed builds (tools/lib/buildguard.py): the export, not the summary after it.
BUILD_GUARD = buildguard.Scope.PHASES


def _symbols_entries(host: matrix.Host) -> list[vocabulary.Entry[str]]:
    return [vocabulary.Entry(mode, mode) for mode in export.SYMBOLS]


PROJECT_DIR = cli.Positional("project-dir", "the directory holding the project's project.xml, relative to where you ran the tool", cli.text)
TARGET = cli.Positional("target", f"what to build it for: a release web variant or a desktop platform (a development web variant, as {', '.join(export.development_target_names())}, is no export)", cli.Choices(export.target_entries, refuse_unavailable=True))
OUT_DIR = cli.Positional("out-dir", "where to write it, relative to where you ran the tool; it must not exist yet", cli.text)
SYMBOLS = cli.Option("--symbols", "where", f"where the debug files go: {export.SYMBOLS_KEEP} (the default) keeps them out of the game, in {export.SYMBOLS_DIR}/; {export.SYMBOLS_SHIP} ships them beside the binaries", cli.Choices(_symbols_entries))
ALLOW_PLACEHOLDERS = cli.Flag("--allow-placeholders", "export one of this repository's own projects though draft text is left in it or in the engine (`./tool.bat placeholders`); any other project exports whatever text there is")
CLI = cli.Command(doc=__doc__, arguments=(PROJECT_DIR, TARGET, OUT_DIR, SYMBOLS, ALLOW_PLACEHOLDERS), runs_on=tuple(matrix.Platform), installs=True)


def run(arguments: cli.Arguments) -> None:
    started = time.monotonic()
    target = arguments[TARGET]
    symbols = arguments[SYMBOLS] or export.SYMBOLS_KEEP
    invocation_dir = os.environ.get("BUCKMINSTER_INVOCATION_DIR")
    if invocation_dir is None:
        raise RuntimeError("BUCKMINSTER_INVOCATION_DIR is not set -- run this via ./tool.bat export, which records the directory it was invoked from")
    project_dir = os.path.abspath(os.path.join(invocation_dir, arguments[PROJECT_DIR]))
    out_dir = os.path.abspath(os.path.join(invocation_dir, arguments[OUT_DIR]))
    # Here rather than in export_project, which test-all's export rows call: those test exporting, whatever text there is.
    try:
        export.check_placeholders(util.repo_root(), project_dir, allowed=arguments[ALLOW_PLACEHOLDERS])
    except export.ExportError as error:
        print(f"Error: {error}")
        sys.exit(1)
    tc = toolchains.ensure_toolchains(NEEDS)
    with buildguard.guard(tc.cargo):
        try:
            # Inside the guard, so the children see its token (buildguard.ENV_TOKEN).
            finished = export.export_project(tc.dotnet, tc.cargo, tc.dxc, toolchains.tool_env(tc), project_dir, target, symbols, out_dir)
        except (cargodirs.CargoDirsError, export.ExportError, export.BuildError, projectgen.ProjectError, shadergen.ShaderError, wasmnative.PublishError) as error:
            print(f"Error: {error}")
            sys.exit(1)
    game = os.path.join(finished, export.GAME_DIR)
    print(f"Exported {project_dir} as {target.name} to {finished} in {time.monotonic() - started:.0f}s: {export.GAME_DIR}/ is {export.size(game) / 1e6:.1f} MB, {export.SYMBOLS_DIR}/ {export.size(os.path.join(finished, export.SYMBOLS_DIR)) / 1e6:.1f} MB.")
    if isinstance(target, export.WebTarget) and target.variant.isolated:
        headers = "; ".join(f"{name}: {value}" for name, value in webvariant.ISOLATION_HEADERS)
        print(f"Serve {export.GAME_DIR}/ cross-origin isolated, which shared wasm memory needs: every response carries {headers}.")


if __name__ == "__main__":
    cli.main(CLI, run)
