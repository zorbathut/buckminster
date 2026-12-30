"""Exports a game: builds the Buckminster project as a release and writes it where you say.

It builds <project-dir> as a release for <target> and writes it to <out-dir>: `game/`, the folder you upload (web) or zip up (desktop), and `symbols/`, its debug files (with keep, the default) and `export.json`, the record that ties them to the binaries.

For Android, `game/` is one file: with android-bundle the app bundle that Google Play takes, with android-apk an APK that installs directly, for phones with Android 13 or later. Both need the project's `<app>` (its id, version, build and icon; ARCHITECTURE.md "Phone apps") and a key of your own, named by --keystore and --key-alias, whose password is asked for or comes from BUCKMINSTER_ANDROID_KEYSTORE_PASSWORD. Exporting for Android is incomplete, and good for very early prototypes only: a game's content is unpacked as it first starts, so it takes its space twice, and none has been published this way yet."""

import os
import sys
import time

from lib import androidapp
from lib import androidexport
from lib import androidsigning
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

# A desktop export builds only Rust and .NET, but a web one links the WebGPU provider too.
_NEEDS = toolchains.BUILD
_NEEDS_ANDROID = toolchains.RUN_ANDROID_DEVICE
# What this command resolves before it starts (toolchains.ensure_toolchains), of which an export takes its target's; `./tool.bat provision --resolve export` reads it too.
NEEDS = _NEEDS | _NEEDS_ANDROID
# How much of this command holds the tree against killed builds (tools/lib/buildguard.py): the export, not the summary after it.
BUILD_GUARD = buildguard.Scope.PHASES


def _target_needs(target: export.Target) -> frozenset[toolchains.Need]:
    return _NEEDS_ANDROID if isinstance(target, export.AndroidTarget) else _NEEDS


def _symbols_entries(host: matrix.Host) -> list[vocabulary.Entry[str]]:
    return [vocabulary.Entry(mode, mode) for mode in export.SYMBOLS]


PROJECT_DIR = cli.Positional("project-dir", "the directory holding the project's project.xml, relative to where you ran the tool", cli.text)
TARGET = cli.Positional("target", f"what to build it for: a release web variant, a desktop platform or Android (a development web variant, as {', '.join(export.development_target_names())}, is no export)", cli.Choices(export.target_entries, refuse_unavailable=True))
OUT_DIR = cli.Positional("out-dir", "where to write it, relative to where you ran the tool; it must not exist yet", cli.text)
SYMBOLS = cli.Option("--symbols", "where", f"where the debug files go: {export.SYMBOLS_KEEP} (the default) keeps them out of the game, in {export.SYMBOLS_DIR}/; {export.SYMBOLS_SHIP} ships them beside the binaries", cli.Choices(_symbols_entries))
KEYSTORE = cli.Option("--keystore", "file", "for Android, the keystore holding the key to sign with, relative to where you ran the tool", cli.text)
KEY_ALIAS = cli.Option("--key-alias", "name", "for Android, that key's alias in the keystore", cli.text)
ALLOW_PLACEHOLDERS = cli.Flag("--allow-placeholders", "export one of this repository's own projects though draft text is left in it or in the engine (`./tool.bat placeholders`); any other project exports whatever text there is")
ALLOW_UNSAFE_THREADS = cli.Flag("--allow-unsafe-threads", "export a web build with threads, which a bug in .NET can crash at random; for trying one out, never for players")
CLI = cli.Command(doc=__doc__, arguments=(PROJECT_DIR, TARGET, OUT_DIR, SYMBOLS, KEYSTORE, KEY_ALIAS, ALLOW_PLACEHOLDERS, ALLOW_UNSAFE_THREADS), runs_on=tuple(matrix.Platform), installs=True)


def run(arguments: cli.Arguments) -> None:
    started = time.monotonic()
    # Whatever the target, so that no build step inherits it.
    password = os.environ.pop(androidsigning.PASSWORD_ENV, None)
    target = arguments[TARGET]
    symbols = arguments[SYMBOLS] or export.SYMBOLS_KEEP
    invocation_dir = os.environ.get("BUCKMINSTER_INVOCATION_DIR")
    if invocation_dir is None:
        raise RuntimeError("BUCKMINSTER_INVOCATION_DIR is not set -- run this via ./tool.bat export, which records the directory it was invoked from")
    project_dir = os.path.abspath(os.path.join(invocation_dir, arguments[PROJECT_DIR]))
    out_dir = os.path.abspath(os.path.join(invocation_dir, arguments[OUT_DIR]))
    # Here rather than in export_project, which test-all's export rows call: those test exporting, whatever may be shipped.
    try:
        export.check_threads(target, allowed=arguments[ALLOW_UNSAFE_THREADS])
        export.check_placeholders(util.repo_root(), project_dir, allowed=arguments[ALLOW_PLACEHOLDERS])
        # Before the password is asked for.
        export.check_project(project_dir, target, symbols)
        key = key_asked_for(target, arguments[KEYSTORE], arguments[KEY_ALIAS], invocation_dir)
        password = androidsigning.password(password, terminal=sys.stdin.isatty()) if key is not None else None
    except (androidsigning.SigningError, export.ExportError, projectgen.ProjectError) as error:
        print(f"Error: {error}")
        sys.exit(1)
    tc = toolchains.ensure_toolchains(_target_needs(target))
    android = None
    if key is not None and password is not None:
        try:
            tools = androidapp.Tools(tc.dotnet, tc.android_build_sdk, tc.jdk)
            android = export.AndroidInputs(tools, androidsigning.open_key(tools.jdk, tools.build_tools, key, password))
        except androidsigning.SigningError as error:
            print(f"Error: {error}")
            sys.exit(1)
    with buildguard.guard(tc.cargo):
        try:
            # Inside the guard, so the children see its token (buildguard.ENV_TOKEN).
            finished = export.export_project(tc.dotnet, tc.cargo, tc.dxc, toolchains.tool_env(tc), project_dir, target, symbols, out_dir, android)
        except (androidsigning.SigningError, cargodirs.CargoDirsError, export.ExportError, export.BuildError, projectgen.ProjectBuildError, projectgen.ProjectError, shadergen.ShaderError, wasmnative.PublishError) as error:
            print(f"Error: {error}")
            sys.exit(1)
    game = os.path.join(finished, export.GAME_DIR)
    print(f"Exported {project_dir} as {target.name} to {finished} in {time.monotonic() - started:.0f}s: {export.GAME_DIR}/ is {export.size(game) / 1e6:.1f} MB, {export.SYMBOLS_DIR}/ {export.size(os.path.join(finished, export.SYMBOLS_DIR)) / 1e6:.1f} MB.")
    if isinstance(target, export.WebTarget) and target.variant.isolated:
        headers = "; ".join(f"{name}: {value}" for name, value in webvariant.ISOLATION_HEADERS)
        print(f"Serve {export.GAME_DIR}/ cross-origin isolated, which shared wasm memory needs: every response carries {headers}.")
    if isinstance(target, export.AndroidTarget) and android is not None:
        (package,) = os.listdir(game)
        print(f"Signed with '{android.key.alias}' from {android.key.keystore}, whose certificate has the SHA-256 fingerprint {android.key.certificate}.")
        for note in androidexport.notes(os.path.join(game, package), target.format, android.key):
            print(f"Note: {note}")


def key_asked_for(target: export.Target, keystore: str | None, alias: str | None, invocation_dir: str) -> androidsigning.Request | None:
    """The key to sign with, or None for a target that isn't signed. Raises ExportError when the target and the options don't go together."""
    if not isinstance(target, export.AndroidTarget):
        if keystore is not None or alias is not None:
            raise export.ExportError(f"--keystore and --key-alias are for Android; nothing signs a {target.name} export")
        return None
    if keystore is None or alias is None:
        raise export.ExportError("an Android export is signed with a key of your own: give its keystore with --keystore, and its name there with --key-alias")
    return androidsigning.Request(os.path.abspath(os.path.join(invocation_dir, keystore)), alias)


if __name__ == "__main__":
    cli.main(CLI, run)
