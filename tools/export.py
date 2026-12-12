"""`./tool.bat export <project-dir> <target> <out-dir> [--symbols keep|ship]` -- build the Buckminster project in <project-dir> (relative to where you ran the tool) as a release for <target> and write it to <out-dir>, which must not exist: `game/`, the folder you upload (web) or zip up (desktop), and `symbols/`, its debug files (with keep, the default) and `export.json`, the record that ties them to the binaries. Targets: web-<release web variant> and the desktop platforms (tools/lib/export.py); a desktop target builds only on its own OS."""

import os
import sys
import time

from lib import buildguard
from lib import cargodirs
from lib import export
from lib import matrix
from lib import projectgen
from lib import shadergen
from lib import toolchains
from lib import wasmnative
from lib import webvariant

# What this command resolves before it starts (toolchains.ensure_toolchains); `./tool.bat provision --resolve export` reads it too. Every target's: a desktop export builds only Rust and .NET, but a web one links the WebGPU provider too.
NEEDS = toolchains.BUILD
# How much of this command holds the tree against killed builds (tools/lib/buildguard.py): the export, not the summary after it.
BUILD_GUARD = buildguard.Scope.PHASES

_USAGE = f"usage: ./tool.bat export <project-dir> <target> <out-dir> [--symbols {'|'.join(export.SYMBOLS)}]"


def _parse(args: list[str]) -> tuple[list[str], str]:
    positional: list[str] = []
    symbols: str | None = None
    index = 0
    while index < len(args):
        arg = args[index]
        if arg == "--symbols":
            if symbols is not None or index + 1 >= len(args) or args[index + 1] not in export.SYMBOLS:
                raise export.ExportError(f"--symbols takes one of {', '.join(export.SYMBOLS)}, once")
            symbols = args[index + 1]
            index += 2
            continue
        if arg.startswith("--"):
            raise export.ExportError(f"unknown option {arg}")
        positional.append(arg)
        index += 1
    if len(positional) != 3:
        raise export.ExportError("expected a project dir, a target and an output dir")
    return positional, symbols or export.SYMBOLS_KEEP


def run(args: list[str]) -> None:
    started = time.monotonic()
    try:
        (project_arg, target_arg, out_arg), symbols = _parse(args)
        target = export.parse_target(target_arg, matrix.Platform.current())
    except matrix.SelectionError:
        print(f"Error: the export runs on Linux and Windows, not {sys.platform}")
        sys.exit(1)
    except export.ExportError as error:
        print(f"Error: {error}\n{_USAGE}")
        sys.exit(1)
    invocation_dir = os.environ.get("BUCKMINSTER_INVOCATION_DIR")
    if invocation_dir is None:
        raise RuntimeError("BUCKMINSTER_INVOCATION_DIR is not set -- run this via ./tool.bat export, which records the directory it was invoked from")
    project_dir = os.path.abspath(os.path.join(invocation_dir, project_arg))
    out_dir = os.path.abspath(os.path.join(invocation_dir, out_arg))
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
    run(sys.argv[1:])
