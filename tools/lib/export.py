"""The release export (`./tool.bat export`, tools/export.py): a game built as it ships, written to a folder you upload (web) or zip (desktop), with its debug files kept apart or shipped beside the binaries. This module holds the export itself, which the command and test-all's export rows both run: the target vocabulary, the output folder's lifecycle, the commit stamp, the publish, where debug files go, and the export's record.

An export is a build flavour beside the web variant: release-profile Rust in target and build dirs of its own (cargodirs.EXPORT), Release C# on desktop, its own MSBuild lane per target, the commit stamp, compression on, and the debug files moved where `--symbols` says. ARCHITECTURE.md "Build tooling" has the layout of an export."""

import contextlib
import dataclasses
import hashlib
import json
import os
import re
import shutil
import subprocess
import urllib.parse
import zipfile
from collections.abc import Generator, Iterator

from lib import androidapp
from lib import androidexport
from lib import androidsdk
from lib import androidsigning
from lib import binaryid
from lib import buildguard
from lib import buildtargets
from lib import cargodirs
from lib import elf
from lib import lanes
from lib import linuxlibraries
from lib import linkset
from lib import matrix
from lib import notices
from lib import pathleaks
from lib import placeholders
from lib import platforms
from lib import projectgen
from lib import provision
from lib import rustc
from lib import shadergen
from lib import timing
from lib import toolchains
from lib import util
from lib import vocabulary
from lib import wasmnames
from lib import wasmnative
from lib import webthreads
from lib import webvariant
from lib.arch import Arch

SYMBOLS_KEEP = "keep"
SYMBOLS_SHIP = "ship"
SYMBOLS = (SYMBOLS_KEEP, SYMBOLS_SHIP)
GAME_DIR = "game"
SYMBOLS_DIR = "symbols"
RECORD_FILE = "export.json"
# export.json's format version.
RECORD_FORMAT = 1
_WEB_PREFIX = "web-"
_PARTIAL_SUFFIX = ".partial"
# The one kind of machine that Android's SDK is set up for (androidsdk.LINUX_ONLY).
_ANDROID_HOST = matrix.Host(matrix.Platform.LINUX, Arch.X64)


class ExportError(Exception):
    """A user mistake in how the export was asked for; the message is complete."""


@dataclasses.dataclass(frozen=True)
class WebTarget:
    variant: webvariant.WebVariant

    @property
    def name(self) -> str:
        return _WEB_PREFIX + self.variant.name

    @property
    def root(self) -> str:
        """The crate its native library is linked from (linkset.EXECUTOR_ROOTS)."""
        return notices.WEB_ROOT

    @property
    def triple(self) -> str:
        return notices.WEB_TRIPLE

    @property
    def threads(self) -> bool:
        """Whether its native library has Rust's standard library rebuilt for threads, in dirs of its own (cargodirs.export_dir)."""
        return self.variant.threads

    def scons_targets(self) -> list[str]:
        """What the export builds before its publish, and nothing else, so a broken demo or test host never fails a game's export. Its own native library isn't among them: the export builds that once it has read its project's packages (build_native)."""
        return buildtargets.executable_targets(self.variant, buildtargets.BuildKind.EXPORT)

    def build_native(self, features: list[str], env: dict[str, str]) -> int:
        return buildtargets.export_native_web(self.variant, features, env)

    def shipped_assemblies(self, game: str) -> set[str]:
        """The names of the assemblies game/ ships, without their extension: each carries its fingerprint."""
        return {name[:-len(".wasm")] for name in os.listdir(os.path.join(game, "_framework")) if name.endswith(".wasm")}


@dataclasses.dataclass(frozen=True)
class DesktopTarget:
    platform: platforms.Platform

    @property
    def name(self) -> str:
        return self.platform.name

    @property
    def root(self) -> str:
        return notices.DESKTOP_ROOT

    @property
    def triple(self) -> str:
        return self.platform.triple

    @property
    def threads(self) -> bool:
        # Its standard library has threads as it is.
        return False

    def scons_targets(self) -> list[str]:
        return buildtargets.executable_targets(None, buildtargets.BuildKind.EXPORT)

    def build_native(self, features: list[str], env: dict[str, str]) -> int:
        return buildtargets.export_native_desktop(features, env)

    def shipped_assemblies(self, game: str) -> set[str]:
        return {name[:-len(".dll")] for name in os.listdir(game) if name.endswith(".dll")}


@dataclasses.dataclass(frozen=True)
class AndroidTarget:
    format: androidexport.Format

    @property
    def name(self) -> str:
        return {androidexport.Format.BUNDLE: "android-bundle", androidexport.Format.APK: "android-apk"}[self.format]

    @property
    def root(self) -> str:
        return notices.ANDROID_ROOT

    @property
    def triple(self) -> str:
        return androidexport.PROCESSOR.triple

    @property
    def threads(self) -> bool:
        return False

    def scons_targets(self) -> list[str]:
        # Neither links anything of the web's, and each then builds its own library.
        return buildtargets.executable_targets(None, buildtargets.BuildKind.EXPORT)

    def build_native(self, features: list[str], env: dict[str, str]) -> int:
        return buildtargets.export_native_android(androidexport.PROCESSOR, features, env)

    def package(self, executable: str) -> str:
        """The one file in game/."""
        return f"{executable}.{self.format.value}"

    def shipped_assemblies(self, game: str) -> set[str]:
        (package,) = os.listdir(game)
        return androidexport.shipped_assemblies(os.path.join(game, package), self.format)


@dataclasses.dataclass(frozen=True)
class AndroidInputs:
    """What an export for Android takes beyond the rest."""

    tools: androidapp.Tools
    key: androidsigning.Key


Target = WebTarget | DesktopTarget | AndroidTarget


def all_targets() -> list[Target]:
    """Every export target: web- plus each release web variant's name, then each desktop platform, then Android's."""
    web: list[Target] = [WebTarget(variant) for variant in webvariant.ALL if variant.release]
    return web + [DesktopTarget(platform) for platform in platforms.PLATFORMS] + [AndroidTarget(format) for format in androidexport.Format]


def target_entries(host: matrix.Host) -> list[vocabulary.Entry[Target]]:
    """Every export target, with why `host` can't build it: a desktop platform builds only on its own host, and Android's where its SDK is set up."""
    entries: list[vocabulary.Entry[Target]] = []
    for target in all_targets():
        unavailable = None
        if isinstance(target, DesktopTarget) and target.platform.host != host:
            unavailable = f"it builds only on a {target.platform.host.name} machine, since nothing is cross-compiled yet"
        elif isinstance(target, AndroidTarget) and host != _ANDROID_HOST:
            unavailable = androidsdk.LINUX_ONLY
        entries.append(vocabulary.Entry(target.name, target, unavailable))
    return entries


def development_target_names() -> list[str]:
    """What an export target would be named for each development web variant, which an export never builds: the near miss its errors and help name."""
    return [WebTarget(variant).name for variant in webvariant.ALL if not variant.release]


def parse_target(text: str, host: matrix.Host) -> Target:
    """The target named `text`, buildable on `host`. Raises ExportError naming the targets when it's unknown, and saying why when `host` can't build it."""
    entries = target_entries(host)
    for entry in entries:
        if entry.name != text:
            continue
        if entry.unavailable is not None:
            raise ExportError(f"the {text} target can't be built on {host.name}: {entry.unavailable}")
        return entry.value
    names = ", ".join(entry.name for entry in entries)
    if text in development_target_names():
        raise ExportError(f"{text} is a development web variant; an export is a release build (targets: {names})")
    raise ExportError(f"unknown export target '{text}' (targets: {names})")


def strips_names(target: Target, symbols: str) -> bool:
    """Whether the export moves the wasm module's names out of it: a web export that keeps its symbols out of the game."""
    return isinstance(target, WebTarget) and symbols == SYMBOLS_KEEP


def lane_kind(target: Target, symbols: str) -> str:
    """The export's MSBuild lane (lanes.py): one per target, apart from every dev build's, so the stamp and the Release build never rebuild a dev lane or the other way round. An export that strips the module's names does so inside the link (wasmnames.py), so it gets a lane apart from one that ships them, or each would serve the other's module."""
    return f"export-{target.name}" + ("-names-stripped" if strips_names(target, symbols) else "")


def check_project(project_dir: str, target: Target, symbols: str) -> projectgen.Layout:
    """Refuses a project that can't be built, and what `target` can't do: for Android, a project whose <app> lacks what a store or a phone needs, all of it named, and debug files in the package."""
    source = os.path.join(project_dir, projectgen.PROJECT_FILE)
    if not os.path.isfile(source):
        raise ExportError(f"{project_dir} is not a Buckminster project: it has no {projectgen.PROJECT_FILE}")
    layout = projectgen.plan(project_dir, util.repo_root())
    if not isinstance(target, AndroidTarget):
        return layout
    if symbols == SYMBOLS_SHIP:
        raise ExportError(f"nothing puts debug files into an Android package yet; leave out --symbols {SYMBOLS_SHIP}, and they go to {SYMBOLS_DIR}/")
    if missing := androidexport.missing(layout.app):
        raise ExportError(f"{source}: an Android export needs {', '.join(missing)} in <app>, which holds what a phone or a store needs to know of the game (ARCHITECTURE.md \"Phone apps\")")
    return layout


def check_certificate(layout: projectgen.Layout, target: AndroidTarget, key: androidsigning.Key) -> None:
    """Refuses an APK signed with another key than project.xml pins, since players couldn't update to it. A bundle's own key is only for uploading."""
    if target.format is androidexport.Format.APK and layout.app.certificate not in (None, key.certificate):
        raise ExportError(f"project.xml's <certificate> says that players' copies of the game are signed with the key whose certificate is {layout.app.certificate}, but '{key.alias}' in {key.keystore} is {key.certificate}: players couldn't update to this export. Use that key, or change <certificate> if no player has the game yet")


def check_out_dir(out_dir: str, guarded: list[str]) -> None:
    """Refuses an output folder the export can't create: one that exists, one a killed export left as .partial, one whose parent isn't a folder, or one under `guarded`, the folders the build guard's crash recovery could delete (buildguard.roots_around). The tool never deletes a folder the user named."""
    out_dir = os.path.abspath(out_dir)
    partial = out_dir + _PARTIAL_SUFFIX
    if os.path.lexists(out_dir):
        raise ExportError(f"{out_dir} already exists; the export writes a new folder, so name one that doesn't exist yet or remove that one")
    if os.path.lexists(partial):
        raise ExportError(f"{partial} already exists: an export that was killed partway left it, and it can be deleted")
    parent = os.path.dirname(out_dir)
    if not os.path.isdir(parent):
        raise ExportError(f"{parent}, where the export would go, isn't a folder")
    for root in guarded:
        if util.is_under(out_dir, root):
            raise ExportError(f"{out_dir} lies in {root}, which the tool deletes to recover from a crashed build; export somewhere else")


def check_placeholders(engine_root: str, project_dir: str, allowed: bool) -> None:
    """Refuses to export one of the engine repository's own projects while it or the engine holds placeholder text (tools/lib/placeholders.py), or with `allowed` only lists it. Anyone else's project passes unsearched."""
    try:
        found = placeholders.find_for_project(engine_root, project_dir)
    except util.GitError as error:
        raise ExportError(f"can't check for placeholder text: {error}") from error
    if not found:
        return
    listed = "\n".join(str(placeholder) for placeholder in found)
    if not allowed:
        raise ExportError(f"{project_dir} is one of the engine repository's own projects, and placeholder text is left in the engine or in it:\n{listed}\nWrite its real words first, or export it as it is with --allow-placeholders.")
    print(f"Exporting with placeholder text left in the engine or this project:\n{listed}")


def check_threads(target: Target, allowed: bool) -> None:
    """Refuses to export a web build with threads, or with `allowed` only warns (tools/lib/webthreads.py)."""
    if not isinstance(target, WebTarget):
        return
    try:
        webthreads.check(target.variant, f"{target.name} isn't safe to ship yet", "Export web-release-aot instead", allowed)
    except webthreads.ThreadsError as error:
        raise ExportError(str(error)) from error


def begin(out_dir: str, guarded: list[str]) -> str:
    """Creates the export's working folder and returns it: `out_dir` plus .partial, renamed into place only once the export is complete (finish), so a killed export never leaves a folder that looks complete. Refuses what check_out_dir refuses."""
    check_out_dir(out_dir, guarded)
    partial = os.path.abspath(out_dir) + _PARTIAL_SUFFIX
    os.mkdir(partial)
    return partial


@contextlib.contextmanager
def working_folder(out_dir: str, guarded: list[str]) -> Generator[str]:
    """The export's .partial folder (begin) for the block. A failure in this process (an exception, a failed build) deletes it, since there is nothing torn to inspect; a kill (Ctrl-C, a signal, util.Terminated) leaves it, which the next export there refuses until it's removed."""
    partial = begin(out_dir, guarded)
    try:
        yield partial
    except (Exception, SystemExit) as error:
        if not isinstance(error, util.Terminated):
            try:
                shutil.rmtree(partial)
            except OSError as cleanup:
                print(f"Warning: the failed export's {partial} couldn't be removed ({cleanup}); delete it before exporting there again")
        raise


def finish(partial: str) -> str:
    """Renames a complete export into place and returns its folder."""
    out_dir = partial[:-len(_PARTIAL_SUFFIX)]
    os.rename(partial, out_dir)
    return out_dir


def revision(directory: str) -> str | None:
    """The commit of the git repository holding `directory`, with .dirty appended when the tree has uncommitted changes (untracked files included, since a source glob compiles them), or None when it isn't in a repository with a commit. Raises ExportError when git isn't installed."""
    try:
        inside = subprocess.run(["git", "rev-parse", "--is-inside-work-tree"], cwd=directory, capture_output=True, text=True)
        if inside.returncode != 0 or inside.stdout.strip() != "true":
            return None
        head = subprocess.run(["git", "rev-parse", "--verify", "--quiet", "HEAD"], cwd=directory, capture_output=True, text=True)
        if head.returncode != 0:
            # A repository without a commit yet has nothing to stamp.
            return None
        status = subprocess.run(["git", "status", "--porcelain"], cwd=directory, capture_output=True, text=True, check=True)
    except FileNotFoundError as error:
        raise ExportError("git isn't installed, and the export stamps each assembly with its repository's commit; install git") from error
    return head.stdout.strip() + (".dirty" if status.stdout.strip() else "")


def stamp_properties(engine: str | None, project: str | None) -> list[str]:
    """The -p arguments that stamp each assembly with its own repository's commit (src/Buckminster.Common.props): the engine's assemblies with the engine's, a game's own with its project's."""
    return [f"-p:BuckminsterEngineRevision={engine or ''}", f"-p:BuckminsterProjectRevision={project or ''}"]


def _files(root: str) -> list[str]:
    """Every file under `root`, relative to it with / separators, sorted."""
    found = [os.path.relpath(os.path.join(directory, name), root).replace(os.sep, "/") for directory, _, names in os.walk(root) for name in names]
    return sorted(found)


def move_symbols(game: str, symbols: str, paths: list[str]) -> None:
    """Moves debug files (relative to game/) into symbols/ at the same relative paths."""
    for path in paths:
        target = os.path.join(symbols, path)
        os.makedirs(os.path.dirname(target), exist_ok=True)
        shutil.move(os.path.join(game, path), target)


def managed_pdbs(game: str) -> list[str]:
    """The C# debug files in a desktop export's game/: each PDB beside its assembly."""
    return [path for path in _files(game) if path.endswith(".pdb") and os.path.isfile(os.path.join(game, path[:-len(".pdb")] + ".dll"))]


def split_elf_debug(objcopy: list[str], env: dict[str, str], library: str) -> str:
    """Splits a native library's debug info into `<library>.debug` beside it, leaves the library with only its symbol table and a gnu debuglink naming that file, and returns the file. Never strips the symbol table: Rust frames on Linux keep their names from it when the debug file is absent. Writes new files rather than editing in place, since the library may be a hard link into the build's own output."""
    debug = library + ".debug"
    stripped = library + ".stripped"
    directory = os.path.dirname(library)
    for command in ([*objcopy, "--only-keep-debug", os.path.basename(library), os.path.basename(debug)], [*objcopy, "--strip-debug", f"--add-gnu-debuglink={os.path.basename(debug)}", os.path.basename(library), os.path.basename(stripped)]):
        _run(command, directory, env)
    os.replace(stripped, library)
    return debug


def desktop_debug_files(game: str, platform: platforms.Platform, native_dir: str, cargo: str) -> tuple[str, list[str]]:
    """Puts the engine's native debug file beside its library in a published game/ (split out of it, or the linker's PDB copied from `native_dir`) and returns it with the C# debug files (managed_pdbs), all relative to game/. `cargo` finds rust-objcopy for the split."""
    # Before the native debug file lands: a native PDB beside the native library would read as an assembly's.
    pdbs = managed_pdbs(game)
    if platform.debug_split == platforms.DebugSplit.GNU_DEBUGLINK:
        objcopy, env = _objcopy(cargo)
        return os.path.basename(split_elf_debug(objcopy, env, os.path.join(game, platform.library))), pdbs
    debug = os.path.splitext(platform.library)[0] + ".pdb"
    shutil.copyfile(os.path.join(native_dir, debug), os.path.join(game, debug))
    return debug, pdbs


@dataclasses.dataclass(frozen=True)
class Binary:
    """A shipped binary and what identifies it to its debug files: its path under game/, and the debug files, under game/ or symbols/, that belong to it."""

    path: str
    identity: dict[str, object]
    debug_files: tuple[str, ...]
    # Linked by the engine's own build (the Rust library, the web runtime's module), so a machine path in it or its debug files is the engine's bug (check_leaks). Not recorded.
    engine: bool


def native_binary(game: str, platform: platforms.Platform, debug_file: str) -> Binary:
    """The engine's native library and its identity: the ELF build-id its .debug file shares, or the PDB id. Raises ExportError when the library carries none, since nothing could then match it to its debug file."""
    with open(os.path.join(game, platform.library), "rb") as handle:
        data = handle.read()
    identity: dict[str, object]
    if platform.debug_split == platforms.DebugSplit.GNU_DEBUGLINK:
        build_id = binaryid.elf_build_id(data)
        if build_id is None:
            raise ExportError(f"{platform.library} carries no GNU build-id, so its debug file can't be matched to it; the export links with -Wl,--build-id (buildtargets.export_cargo)")
        identity = {"elf_build_id": build_id}
    else:
        pdb = binaryid.pe_pdb_id(data)
        if pdb is None:
            raise ExportError(f"{platform.library} carries no CodeView record, so its PDB can't be matched to it")
        identity = {"pdb_guid": pdb.guid, "pdb_age": pdb.age}
    return Binary(path=platform.library, identity=identity, debug_files=(debug_file,), engine=True)


def managed_binaries(game: str, pdbs: list[str]) -> list[Binary]:
    """Each assembly an export carries a PDB for, with its MVID and PDB id."""
    binaries: list[Binary] = []
    for pdb in pdbs:
        assembly = pdb[:-len(".pdb")] + ".dll"
        with open(os.path.join(game, assembly), "rb") as handle:
            data = handle.read()
        mvid = binaryid.assembly_mvid(data)
        pdb_id = binaryid.pe_pdb_id(data)
        if mvid is None or pdb_id is None:
            raise RuntimeError(f"{assembly} has a PDB beside it but no {'MVID' if mvid is None else 'CodeView record'}")
        binaries.append(Binary(path=assembly, identity={"mvid": mvid, "pdb_guid": pdb_id.guid, "pdb_age": pdb_id.age}, debug_files=(pdb,), engine=False))
    return binaries


def wasm_binary(game: str, module: str, names_file: str | None) -> Binary:
    """The web runtime's native module and its SHA-256, which its names map records too when the export moved its names out."""
    with open(os.path.join(game, module), "rb") as handle:
        digest = hashlib.sha256(handle.read()).hexdigest()
    return Binary(path=module, identity={"sha256": digest}, debug_files=(names_file,) if names_file is not None else (), engine=True)


def names_map_path(module: str) -> str:
    """Where a web export keeps a module's names map, relative to symbols/: the module's path with .names for .wasm."""
    return module[:-len(".wasm")] + ".names"


def write_names_map(obj_names: str, game: str, module: str, symbols: str) -> str:
    """Copies the names map the publish wrote beside the linked module into symbols/, after checking it belongs to the served module, and returns its path relative to symbols/."""
    try:
        wasmnames.read_for(os.path.join(game, module), obj_names)
    except wasmnames.NamesError as error:
        raise RuntimeError(str(error)) from error
    relative = names_map_path(module)
    os.makedirs(os.path.dirname(os.path.join(symbols, relative)), exist_ok=True)
    shutil.copyfile(obj_names, os.path.join(symbols, relative))
    return relative


def record(target: Target, symbols: str, engine: str | None, project: str | None, binaries: list[Binary], app: dict[str, object] | None) -> str:
    """export.json: the export's stamp, target and binaries, diff-stable (sorted keys, binaries by path), and for an app what it says it is and is signed with."""
    content = {
        **({"app": app} if app is not None else {}),
        "format": RECORD_FORMAT,
        "target": target.name,
        "symbols": symbols,
        "engine_revision": engine,
        "project_revision": project,
        "binaries": [{"path": binary.path, **binary.identity, "debug_files": list(binary.debug_files)} for binary in sorted(binaries, key=lambda binary: binary.path)],
    }
    return json.dumps(content, indent=2, sort_keys=True) + "\n"


def size(directory: str) -> int:
    """The bytes under a folder, for the summary."""
    return sum(os.path.getsize(os.path.join(directory, path)) for path in _files(directory))


class BuildError(Exception):
    """A build step of the export failed; the tool it ran has already printed why."""


def _run(command: list[str], cwd: str, env: dict[str, str] | None = None) -> None:
    print("Executing: " + " ".join(command))
    code = subprocess.run(command, cwd=cwd, env=env).returncode
    if code < 0:
        # Killed by a signal, as util.run treats it: whatever it was writing may be torn.
        raise util.Terminated(128 - code)
    if code != 0:
        raise BuildError(f"`{' '.join(command[:3])} ...` failed (exit {code}; its errors are above)")


def _objcopy(cargo: str) -> tuple[list[str], dict[str, str]]:
    """The pinned toolchain's rust-objcopy (LLVM's objcopy, which rustc ships), with the sysroot's libraries on the loader path, where its libLLVM is."""
    sysroot = rustc.sysroot(cargo)
    tool = os.path.join(sysroot, "lib", "rustlib", rustc.host_triple(cargo), "bin", "rust-objcopy")
    if not os.path.isfile(tool):
        raise RuntimeError(f"the pinned Rust toolchain has no rust-objcopy at {tool}")
    env = dict(os.environ)
    env["LD_LIBRARY_PATH"] = os.pathsep.join([os.path.join(sysroot, "lib"), *([env["LD_LIBRARY_PATH"]] if env.get("LD_LIBRARY_PATH") else [])])
    return [tool], env


def _desktop(dotnet: str, cargo: str, layout: projectgen.Layout, target: DesktopTarget, symbols: str, stamp: list[str], partial: str) -> list[Binary]:
    platform = target.platform
    game = os.path.join(partial, GAME_DIR)
    lane = lane_kind(target, symbols)
    native_dir = cargodirs.export_dir(util.repo_root(), target.triple, target.threads)
    # Self-contained, so a player needs no .NET install; an apphost beside the assemblies rather than one file, so the native libraries and debug files sit beside it as they do in a dev build. The project's content ships beside them too (projectgen's BuckminsterExport).
    command = [dotnet, "publish", layout.desktop_project, "-c", "Release", "-r", platform.rid, "--self-contained", "true", *lanes.properties(layout.desktop_project, lane), f"-p:BuckminsterNativeDir={native_dir.replace(os.sep, '/')}/", *stamp, "-p:PublishDocumentationFiles=false", "-p:BuckminsterExport=true", "-o", game]
    _run(command, util.repo_root())
    try:
        notices.write_output(game, lanes.obj_root(layout.desktop_project, lane), f"{os.path.basename(layout.project_dir)} ({target.name} export)", engine=None, game=layout.notices)
    except notices.NoticesError as error:
        raise ExportError(str(error)) from error
    if problems := notices.output_problems(game, notices.DESKTOP_EXPORT_EXPECTED, layout.notices):
        raise RuntimeError("the export's license notices are incomplete: " + "; ".join(problems))
    debug, pdbs = desktop_debug_files(game, platform, native_dir, cargo)
    binaries = [native_binary(game, platform, debug), *managed_binaries(game, pdbs)]
    if symbols == SYMBOLS_KEEP:
        move_symbols(game, os.path.join(partial, SYMBOLS_DIR), [debug, *pdbs])
    return binaries


def _web(dotnet: str, layout: projectgen.Layout, target: WebTarget, symbols: str, stamp: list[str], partial: str) -> list[Binary]:
    variant = target.variant
    game = os.path.join(partial, GAME_DIR)
    lane = lane_kind(target, symbols)
    strips = strips_names(target, symbols)
    native_dir = cargodirs.export_dir(util.repo_root(), target.triple, target.threads)
    flavour = wasmnative.Flavour(lane=lane, properties=(f"-p:BuckminsterWasmNativeDir={native_dir.replace(os.sep, '/')}/", *stamp, "-p:BuckminsterExport=true"), engine_notices=notices.native_notices_path(native_dir), compress=True, strip_names=strips, map_paths=True)
    page = wasmnative.publish(dotnet, layout.web_project, projectgen.export_publish_dir(layout, lane), util.repo_root(), variant, flavour, game=layout.notices)
    shutil.copytree(page, game)
    modules = [path for path in _files(game) if os.path.basename(path).startswith("dotnet.native") and path.endswith(".wasm")]
    if len(modules) != 1:
        raise RuntimeError(f"expected one dotnet.native*.wasm in the exported page, found {modules}")
    names = write_names_map(wasmnative.names_map(wasmnative.publish_obj_root(layout.web_project, flavour)), game, modules[0], os.path.join(partial, SYMBOLS_DIR)) if strips else None
    return [wasm_binary(game, modules[0], names)]


def _android(cargo: str, layout: projectgen.Layout, target: AndroidTarget, inputs: AndroidInputs, symbols: str, stamp: list[str], partial: str, needles: pathleaks.Needles) -> list[Binary]:
    symbols_dir = os.path.join(partial, SYMBOLS_DIR)
    lane = lane_kind(target, symbols)
    abi = androidexport.PROCESSOR.abi
    # Beside the generated project, whose own dir the workload looks through for native libraries.
    work = os.path.join(layout.project_dir, projectgen.GENERATED_DIR, "android-export", target.name)
    if os.path.lexists(work):
        shutil.rmtree(work)
    # A copy, since it loses its debug info.
    native_dir = os.path.join(work, "native")
    shutil.copytree(cargodirs.android_export_dir(util.repo_root(), target.triple), native_dir)
    objcopy, env = _objcopy(cargo)
    debug = f"{abi}/libbuckminster.so.debug"
    os.makedirs(os.path.join(symbols_dir, abi))
    shutil.move(split_elf_debug(objcopy, env, os.path.join(native_dir, "libbuckminster.so")), os.path.join(symbols_dir, debug))
    package = androidexport.build(layout, util.repo_root(), inputs.tools, target.format, lane, native_dir, work, stamp)
    # The package's own files are checked here, and the signed copy, which has them unchanged, is one file to every later check.
    unpacked = os.path.join(work, "unpacked")
    assemblies = androidexport.unpack(package.path, target.format, unpacked)
    check_storage_id(unpacked, layout)
    if problems := notices.output_problems(os.path.join(unpacked, *target.format.root.split("/"), "assets"), notices.ANDROID_EXPORT_EXPECTED, layout.notices):
        raise RuntimeError("the export's license notices are incomplete: " + "; ".join(problems))
    library = f"{target.format.root}lib/{abi}/libbuckminster.so"
    # Microsoft's own libraries name the paths they were built under, by a user who can have this one's name.
    check_leaks(unpacked, needles, prebuilt_exemptions(toolchains.wgpu_native_android_artifact(androidexport.PROCESSOR)) | pathleaks.exemptions(androidexport.workload_libraries(inputs.tools.dotnet)), extensions_dir(layout, target, symbols), {library})
    with open(os.path.join(unpacked, *library.split("/")), "rb") as handle:
        build_id = binaryid.elf_build_id(handle.read())
    if build_id is None:
        raise ExportError("libbuckminster.so carries no GNU build-id, so its debug file can't be matched to it; the export links with -Wl,--build-id (buildtargets.export_cargo)")
    pdbs = [name for name in sorted(os.listdir(package.output_dir)) if name.endswith(".pdb") and os.path.isfile(os.path.join(assemblies, name[:-len(".pdb")] + ".dll"))]
    managed = managed_binaries(assemblies, pdbs)
    for binary, pdb in zip(managed, pdbs, strict=True):
        with open(os.path.join(package.output_dir, pdb), "rb") as handle:
            if binaryid.portable_pdb_guid(handle.read()) != binary.identity["pdb_guid"]:
                raise RuntimeError(f"{pdb}, which the build left, isn't the packaged {binary.path}'s")
        shutil.copyfile(os.path.join(package.output_dir, pdb), os.path.join(symbols_dir, pdb))
    game = os.path.join(partial, GAME_DIR)
    os.mkdir(game)
    name = target.package(layout.executable)
    androidexport.sign(inputs.tools, inputs.key, package, target.format, os.path.join(game, name))
    shutil.rmtree(work)
    native = Binary(path=f"{name}/{library}", identity={"elf_build_id": build_id}, debug_files=(debug,), engine=True)
    return [native, *(dataclasses.replace(binary, path=f"{name}/{binary.path}") for binary in managed)]


def _app_record(layout: projectgen.Layout, inputs: AndroidInputs) -> dict[str, object]:
    return {"id": layout.app.id, "version": layout.app.version, "build": layout.app.build, "certificate": inputs.key.certificate}


def _build(dotnet: str, cargo: str, layout: projectgen.Layout, target: Target, symbols: str, stamp: list[str], partial: str, needles: pathleaks.Needles, android: AndroidInputs | None) -> list[Binary]:
    if isinstance(target, WebTarget):
        return _web(dotnet, layout, target, symbols, stamp, partial)
    if isinstance(target, DesktopTarget):
        return _desktop(dotnet, cargo, layout, target, symbols, stamp, partial)
    assert android is not None
    return _android(cargo, layout, target, android, symbols, stamp, partial, needles)


def check_storage_id(built: str, layout: projectgen.Layout) -> None:
    """Refuses an export whose storage isn't the game's own. One under the development id would work, and lose every player's saves the day it was put right. `built` holds every file of the build, a package's unpacked."""
    if layout.app.id is None:
        return
    # In the file that holds the runtime's options, whose form differs: text on desktop and web, and on Android strings in a native library, where a value needn't follow its option.
    own = re.compile(re.escape(layout.app.id.encode()) + rb"(?![A-Za-z0-9.-])")
    development = projectgen.development_storage_id(layout.app.id).encode()
    named = False
    for name in _files(built):
        with open(os.path.join(built, *name.split("/")), "rb") as handle:
            data = handle.read()
        if development in data:
            raise RuntimeError(f"the export's {name} names the storage of the game's development runs, {development.decode()}: it was built without BuckminsterExport (tools/lib/projectgen.py)")
        named = named or (projectgen.STORAGE_OPTION.encode() in data and own.search(data) is not None)
    if not named:
        raise RuntimeError(f"no file of the export says that the game's storage goes by its id, {layout.app.id} ({projectgen.STORAGE_OPTION}, tools/lib/projectgen.py)")


def check_link_set(cargo: str, packages: dict[str, projectgen.Package], game: str, target: Target, features: list[str]) -> None:
    """Refuses an export that ships an engine package's assembly though it didn't link the package's Rust (linkset.unlinked_packages): one reached around project.xml, whose calls into its native code would fail in the player's hands."""
    try:
        linked = set(features) | linkset.floor_packages(cargo, util.repo_root(), target.root, target.triple)
    except linkset.LinkSetError as error:
        raise RuntimeError(f"can't check what the export linked: {error}") from error
    unlinked = linkset.unlinked_packages(packages, target.shipped_assemblies(game), linked)
    if unlinked:
        listing = "".join(f"<li>{name}</li>" for name in unlinked)
        raise ExportError(f"the export ships the assemblies of packages its project.xml doesn't list, so their native code isn't linked: the project reaches them some other way (a ProjectReference, a Directory.Build.props, an import); list them in project.xml's <packages>: {listing}")


def engine_built(binaries: list[Binary]) -> set[str]:
    """The files the engine's own build links (Binary.engine), relative to the export folder, with their debug files wherever `symbols` put them. A machine path in one of them is the engine's bug, not the game's."""
    found: set[str] = set()
    for binary in binaries:
        if not binary.engine:
            continue
        found.add(f"{GAME_DIR}/{binary.path}")
        found.update(f"{directory}/{debug}" for debug in binary.debug_files for directory in (GAME_DIR, SYMBOLS_DIR))
    return found


def check_leaks(partial: str, needles: pathleaks.Needles, exempt: frozenset[tuple[int, str]], extensions_dir: str, engine_files: set[str]) -> None:
    """Refuses an export any file of which names a path of this machine (pathleaks.scan), naming every hit, since the failed export's folder is then deleted. A path that a published NuGet package the game ships already names isn't one (published_files, from the publish's restore in `extensions_dir`; read only when there is something to match, since it takes a while). Raises RuntimeError when an engine-built file leaks (engine_built), a bug in the engine's own path remapping, and ExportError otherwise, which the game's own files or a wgpu-native of the user's own (BUCKMINSTER_WGPU_NATIVE) can cause."""
    problems = pathleaks.scan(partial, needles, exempt)
    if problems:
        problems = pathleaks.without_published(problems, published_files(extensions_dir), needles)
    if not problems:
        return
    message = "the export names paths of this machine, which would reach players:\n  " + "\n  ".join(pathleaks.describe(problems))
    if any(problem.path in engine_files for problem in problems):
        raise RuntimeError(message)
    raise ExportError(message)


def _shipped_by_the_engine(game: str, executable: str, platform: platforms.Platform) -> set[str]:
    """The native files at the top of game/ that every export for `platform` ships, whatever the game: the engine's library, wgpu-native, and .NET's, which are the program itself (`executable`, the assembly it runs) and what the publish's own list says came with the runtime. A library that an engine package brought through NuGet would count as the game's; none does."""
    with open(os.path.join(game, f"{executable}.deps.json"), encoding="utf-8") as handle:
        described = json.load(handle)
    runtime = {library for library, facts in described["libraries"].items() if facts["type"] == "runtimepack"}
    files = {file for libraries in described["targets"].values() for library, facts in libraries.items() if library in runtime for file in facts.get("native", {})}
    return {platform.library, platform.wgpu_native, platform.executable(executable), *files}


@dataclasses.dataclass(frozen=True)
class SystemNeeds:
    """What a native file of an export's game needs of the player's system beyond the engine's minimum (linuxlibraries.GLIBC), or why that isn't known."""

    # Relative to game/, '/'-separated.
    file: str
    # glibc's versions, or empty when the file can't be read.
    glibc: tuple[str, ...]
    unreadable: str | None

    def __str__(self) -> str:
        if self.unreadable is not None:
            return f"what {self.file} needs of a system can't be read: {self.unreadable}"
        return f"{self.file} needs a newer glibc than the {linuxlibraries.release()} that exported games run on: {', '.join(self.glibc)}"


def beyond_minimum(game: str, platform: platforms.Platform) -> list[SystemNeeds]:
    """The native files under game/ that need more than the engine's minimum, or can't be read. None on a platform without glibc."""
    if platform.host.platform is not matrix.Platform.LINUX:
        return []
    found: list[SystemNeeds] = []
    for relative in _files(game):
        path = os.path.join(game, *relative.split("/"))
        with open(path, "rb") as handle:
            native = handle.read(len(elf.MAGIC)) == elf.MAGIC
        # A debug file repeats its library's headers over sections it left out.
        if not native or relative.endswith(".debug"):
            continue
        try:
            glibc = elf.glibc_beyond(path, linuxlibraries.GLIBC)
        except elf.ElfError as error:
            found.append(SystemNeeds(relative, (), str(error)))
            continue
        if glibc:
            found.append(SystemNeeds(relative, tuple(glibc), None))
    return found


def check_system_needs(game: str, executable: str, platform: platforms.Platform) -> None:
    """Refuses a Linux export in which a file that every game ships needs a newer glibc than the engine's minimum, or the engine's library another library than those it is known to (linuxlibraries.NEEDED), as it would after finding one of this machine's. A file of the game's own is left to the game, and told of once the export is done (system_notes). Raises ExportError for a wgpu-native of the user's own (BUCKMINSTER_WGPU_NATIVE), and RuntimeError for the rest, which the engine builds or pins."""
    if platform.host.platform is not matrix.Platform.LINUX:
        return
    unknown = sorted(set(elf.needed(os.path.join(game, platform.library))) - linuxlibraries.NEEDED)
    if unknown:
        raise RuntimeError(f"{platform.library} needs {', '.join(unknown)} of the player's system, which no pinned library stands for; pin it in tools/lib/linuxlibraries.py, and name it in docs/supported-versions.md \"Linux\"")
    engine_files = _shipped_by_the_engine(game, executable, platform)
    for needs in beyond_minimum(game, platform):
        if needs.file not in engine_files:
            continue
        if needs.file == platform.wgpu_native and os.environ.get(toolchains.WGPU_NATIVE_OVERRIDE):
            raise ExportError(f"{needs}. It is the build {toolchains.WGPU_NATIVE_OVERRIDE} names")
        raise RuntimeError(f"{needs} (docs/supported-versions.md \"Linux\")")


def system_notes(game: str, target: Target) -> list[str]:
    """What a finished export's user should know of the native libraries the game brings itself: those that need more of a player's system than the engine does."""
    return [f"{needs}. The game brings it, so the game needs that too" if needs.unreadable is None else str(needs) for needs in beyond_minimum(game, target.platform)] if isinstance(target, DesktopTarget) else []


def extensions_dir(layout: projectgen.Layout, target: Target, symbols: str) -> str:
    """Where the export's publish restored, in its lane."""
    if isinstance(target, WebTarget):
        project = layout.web_project
    elif isinstance(target, DesktopTarget):
        project = layout.desktop_project
    else:
        project = layout.android_project
    return lanes.obj_root(project, lane_kind(target, symbols))


def published_files(extensions_dir: str) -> Iterator[bytes]:
    """The files of the NuGet packages that the publish restored in `extensions_dir` ships and nuget.org delivered, so everyone can read them. They come from each package as it was downloaded, not from the cache's unpacked copy, which someone here may have changed. No other source's: a package from a local folder or a private feed may have been built on this machine, and name its folders to nobody but the players."""
    folders, shipped = notices.restored_packages(extensions_dir)
    for name, version in shipped:
        directory = notices.package_directory(folders, name, version)
        # NuGet's own record of where it got the package; a fallback folder's packages have none.
        record = os.path.join(directory, ".nupkg.metadata")
        package = os.path.join(directory, f"{name.lower()}.{version.lower()}.nupkg")
        if not os.path.isfile(record) or not os.path.isfile(package):
            continue
        with open(record, encoding="utf-8-sig") as handle:
            source = json.load(handle).get("source")
        host = urllib.parse.urlsplit(source).hostname if isinstance(source, str) else None
        if host == "nuget.org" or (host or "").endswith(".nuget.org"):
            with zipfile.ZipFile(package) as archive:
                for entry in archive.namelist():
                    yield archive.read(entry)


def prebuilt_exemptions(wgpu_native: provision.Artifact) -> frozenset[tuple[int, str]]:
    """The files of the provisioned `wgpu_native` that an export ships, whose byte-identical copies there are upstream's (its CI's paths can coincide with this machine's). The pinned artifact only: a BUCKMINSTER_WGPU_NATIVE build is the user's own and is scanned."""
    found = provision.find_artifact(wgpu_native, [provision.local_root(util.repo_root()), provision.user_cache_root()])
    if found is None:
        # Not provisioned, so no export carries it.
        return frozenset()
    return pathleaks.exemptions([os.path.join(directory, name) for directory, _, names in os.walk(found) for name in names])


def _complete(partial: str, target: Target, symbols: str, engine: str | None, project: str | None, binaries: list[Binary], app: dict[str, object] | None, needles: pathleaks.Needles, extensions: str) -> str:
    symbols_dir = os.path.join(partial, SYMBOLS_DIR)
    os.makedirs(symbols_dir, exist_ok=True)
    with open(os.path.join(symbols_dir, RECORD_FILE), "w", encoding="utf-8", newline="\n") as handle:
        handle.write(record(target, symbols, engine, project, binaries, app))
    check_leaks(partial, needles, prebuilt_exemptions(toolchains.wgpu_native_artifact()), extensions, engine_built(binaries))
    return finish(partial)


@timing.timed("export")
def export_project(dotnet: str, cargo: str, dxc: str, env: dict[str, str], project_dir: str, target: Target, symbols: str, out_dir: str, android: AndroidInputs | None = None) -> str:
    """The export: checks the project and the output folder, builds what the target needs (its scons_targets) and its native library, linking the Rust of the project's packages alone (tools/lib/linkset.py), publishes the project into out_dir/game/, puts its debug files where `symbols` says, writes the record, refuses the export if any file names a path of this machine (check_leaks) and renames the export into place, returning its folder. Runs inside a build guard (buildguard.guard), whose token `env` carries to scons. An export for Android takes `android`, and no other does.

    Raises ExportError for a user's mistake, cargodirs.CargoDirsError when cargo's dirs can't be used, BuildError when a build step failed (it printed why), and projectgen.ProjectError, shadergen.ShaderError and wasmnative.PublishError as those modules do. Any failure inside this process deletes the .partial folder it created; only a killed run leaves one."""
    if isinstance(target, AndroidTarget) != (android is not None):
        raise ValueError("an export for Android, and no other, takes the inputs for one")
    checked = check_project(project_dir, target, symbols)
    build_dir = cargodirs.resolve_build_dir(util.repo_root(), cargo, env)
    guarded = [root.path for root in buildguard.roots_around(util.repo_root(), project_dir, out_dir, build_dir, cargo, env)]
    export_build_dir = cargodirs.export_build_dir(build_dir, target.threads) if build_dir is not None else None
    roots = pathleaks.machine_roots(util.repo_root(), provision.main_checkout(util.repo_root()), rustc.sysroot(cargo), export_build_dir, env)
    needles, notes = pathleaks.needles(roots, case_insensitive=matrix.Platform.current() in (matrix.Platform.WINDOWS, matrix.Platform.MACOS))
    for note in notes:
        print(f"Leak scan: {note}")
    # Before any build, so a mistyped folder costs nothing; begin checks again when it creates the folder.
    check_out_dir(out_dir, guarded)
    engine = revision(util.repo_root())
    project = revision(project_dir)
    stamp = stamp_properties(engine, project)
    if isinstance(target, AndroidTarget) and android is not None:
        check_certificate(checked, target, android.key)
    _run(["scons", *target.scons_targets()], util.repo_root(), env)
    buildguard.record_project(project_dir)
    layout = projectgen.prepare(project_dir, util.repo_root(), shadergen.ShaderTools(cargo=cargo, dxc=dxc, engine_root=util.repo_root()))
    packages = projectgen.load_packages(util.repo_root())
    features = linkset.link_features(packages, list(layout.closure))
    code = target.build_native(features, env)
    if code != 0:
        raise BuildError(f"building the export's native library failed (exit {code}; its errors are above)")
    with working_folder(out_dir, guarded) as partial:
        binaries = _build(dotnet, cargo, layout, target, symbols, stamp, partial, needles, android)
        check_link_set(cargo, packages, os.path.join(partial, GAME_DIR), target, features)
        if isinstance(target, DesktopTarget):
            check_system_needs(os.path.join(partial, GAME_DIR), layout.executable, target.platform)
        if not isinstance(target, AndroidTarget):
            check_storage_id(os.path.join(partial, GAME_DIR), layout)
        return _complete(partial, target, symbols, engine, project, binaries, _app_record(layout, android) if android is not None else None, needles, extensions_dir(layout, target, symbols))
