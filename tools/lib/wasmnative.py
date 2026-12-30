"""The m2n staleness checker (docs/wasm-toolchain.md glossary: "same abort, but ... a NEW signature shape"), and the wasm publish that runs it and checks the served module keeps its function names.

The .NET wasm build precompiles one interp-to-native trampoline per pinvoke signature shape ("cookie" strings like ILDI = i32(u64, f64, ptr)) into dotnet.native.wasm, generated via wasm_m2n_invoke.g.h. The SDK's incremental pipeline doesn't track that file, so a new shape can update the table while the shipped binary keeps the old one, and mono aborts at the first call with no error text. find_problems checks TWO invariants:

1. Content: every cookie in a for-* dir's wasm_m2n_invoke.g.h must appear in the sibling dotnet.native.wasm, as the substring cookie + b"\\0". Not NUL-delimited on both sides, because linker string pooling stores short cookies as tails of longer strings. Residual: short cookies (~3 chars or fewer) can be masked by unrelated strings' tails (observed: ILD via "...BUILD\\0").

2. Chain mtimes, closing that residual: the table compiles into driver.o, which links into dotnet.native.wasm, so an input strictly newer than its output means the SDK skipped that stage. Sound because table generation is write-if-changed (verified 2026-07-19: a no-op build and a managed-source rebuild both leave the header's mtime and hash untouched), so a fresher header means fresher content.

Three assumptions; re-verify each at its trigger: (1) the cookie rule needs each cookie's trailing NUL to survive the link's wasm-opt run (memory packing could strip it); verified for Debug builds and publishes with the .NET 11 link, which runs wasm-opt for the exnref translation (src/WasmHost.props); a Release publish's heavier wasm-opt passes are unverified -- re-verify before checking one, or if the link's optimization level or passes change. (2) The obj-pair binary is hash-identical to the one that runs (the published, fingerprinted wwwroot copy); if the SDK ever transforms it in between, check the served copy instead. (3) Invariant 2's write-if-changed premise; re-verify on a .NET SDK or wasm-tools workload bump, since a regression would make the chain check a permanent (loud, self-healing, bump-blocking) false alarm."""

import dataclasses
import glob
import os
import re
import shutil
import subprocess
import sys

from lib import lanes
from lib import notices
from lib import timing
from lib import util
from lib import wasmnames
from lib import webvariant

_TABLE_FILE = "wasm_m2n_invoke.g.h"
_DRIVER_FILE = "driver.o"
_BINARY_FILE = "dotnet.native.wasm"
# Anchor on the surrounding text: a letter class like [IVLFD]+ would silently exempt any cookie letter mono adds later, exactly the newest and likeliest-stale shapes.
_COOKIE_PATTERN = re.compile(r'\{"(\w+)", wasm_invoke_')


def find_checkable_pairs(obj_root: str, kind: str) -> list[str]:
    """Dirs under one build tree's intermediates (webvariant.WebVariant.obj_root for a build, publish_obj_root for a publish) holding both the m2n table and the linked binary, for kind "build" or "publish". Scoped to one variant, so a heal never touches another's; globbed below that rather than hardcoding the TFM segment, so a TFM bump shows up as different paths, never as zero-checked-and-green."""
    pairs: list[str] = []
    for candidate in sorted(glob.glob(os.path.join(obj_root, "**", "wasm", f"for-{kind}"), recursive=True)):
        if os.path.isfile(os.path.join(candidate, _TABLE_FILE)) and os.path.isfile(os.path.join(candidate, _BINARY_FILE)):
            pairs.append(candidate)
    return pairs


def find_missing_function_names(module: bytes) -> str | None:
    """Why a wasm module carries no function names (a names section with a non-empty function-names subsection), or None when it does. Without them a browser's wasm stack frames read `$func<N>`."""
    try:
        names = wasmnames.function_names(module)
    except wasmnames.NamesError as error:
        return str(error)
    return None if names else "it has no function names"


_SECTION_IMPORT = 2
_SECTION_MEMORY = 5
_IMPORT_FUNCTION, _IMPORT_TABLE, _IMPORT_MEMORY, _IMPORT_GLOBAL, _IMPORT_TAG = range(5)
# The prefixes of a typed reference type (ref null ht, ref ht), whose heap type follows as a further LEB128.
_TYPED_REFERENCE = (0x63, 0x64)
_LIMITS_HAS_MAXIMUM = 0x01
_LIMITS_KNOWN_FLAGS = 0x07  # has-maximum, shared, memory64
_WASM_PAGE_BYTES = 65536


def _read_limits(data: bytes, offset: int) -> tuple[int | None, int]:
    """A limits entry's maximum in pages (None when it declares none), and the offset past it."""
    flags = data[offset]
    if flags & ~_LIMITS_KNOWN_FLAGS:
        raise ValueError(f"limits flags {flags:#x} carry bits this reader doesn't know")
    _, offset = wasmnames.read_leb128(data, offset + 1)
    if not flags & _LIMITS_HAS_MAXIMUM:
        return None, offset
    return wasmnames.read_leb128(data, offset)


def read_memory_maximum(module: bytes) -> int | None:
    """The maximum size in bytes a wasm module declares for its memory, whether it defines the memory (a single-threaded link) or imports it (a threaded one, whose shared memory the JS glue creates), or None when it declares no maximum. Raises ValueError when the module is unreadable or has no memory. Reads only the import and memory sections, so a module whose names were moved out reads the same."""
    try:
        return _read_memory_maximum(module)
    except IndexError as error:
        raise ValueError("truncated") from error
    except wasmnames.NamesError as error:
        raise ValueError(str(error)) from error


def _read_memory_maximum(module: bytes) -> int | None:
    for section_id, _, body, _ in wasmnames.sections(module):
        if section_id == _SECTION_IMPORT:
            count, cursor = wasmnames.read_leb128(module, body)
            for _ in range(count):
                for _name in range(2):  # module name, then field name
                    length, cursor = wasmnames.read_leb128(module, cursor)
                    cursor += length
                kind = module[cursor]
                cursor += 1
                if kind == _IMPORT_MEMORY:
                    pages, _ = _read_limits(module, cursor)
                    return None if pages is None else pages * _WASM_PAGE_BYTES
                if kind in (_IMPORT_TABLE, _IMPORT_GLOBAL) and module[cursor] in _TYPED_REFERENCE:
                    raise ValueError("an imported table or global has a typed reference type this reader doesn't parse")
                if kind == _IMPORT_FUNCTION:
                    _, cursor = wasmnames.read_leb128(module, cursor)
                elif kind == _IMPORT_TABLE:
                    _, cursor = _read_limits(module, cursor + 1)  # past the element reftype
                elif kind == _IMPORT_GLOBAL:
                    cursor += 2  # valtype, mutability
                elif kind == _IMPORT_TAG:
                    _, cursor = wasmnames.read_leb128(module, cursor + 1)  # past the attribute
                else:
                    raise ValueError(f"an import of unknown kind {kind}")
        elif section_id == _SECTION_MEMORY:
            count, cursor = wasmnames.read_leb128(module, body)
            if count != 1:
                raise ValueError(f"it defines {count} memories, not one")
            pages, _ = _read_limits(module, cursor)
            return None if pages is None else pages * _WASM_PAGE_BYTES
    raise ValueError("it has no memory")


# The wasm heap caps src/WasmLink.props gives web builds by default: all a wasm32 memory can address, and emcc's own 2 GB for a threaded build (docs/wasm-toolchain.md "The heap's cap"). Kept here too because the check below pins the two together.
ENGINE_HEAP_MAXIMUM = 4 * 1024**3
ENGINE_HEAP_MAXIMUM_THREADED = 2 * 1024**3


def engine_heap_maximum(variant: webvariant.WebVariant) -> int:
    return ENGINE_HEAP_MAXIMUM_THREADED if variant.threads else ENGINE_HEAP_MAXIMUM


def find_heap_maximum_mismatch(wwwroot: str, variant: webvariant.WebVariant) -> str | None:
    """Why a publish's served module doesn't cap its memory at the variant's engine_heap_maximum, or None when it does. For the engine's own publishes, not a game's, which may lower the cap."""
    try:
        module = served_module(wwwroot)
    except PublishError as error:
        return str(error)
    with open(module, "rb") as module_file:
        try:
            maximum = read_memory_maximum(module_file.read())
        except ValueError as error:
            return f"{module}'s memory limits are unreadable: {error}"
    expected = engine_heap_maximum(variant)
    if maximum != expected:
        return f"{module} caps its memory at {'nothing' if maximum is None else f'{maximum} bytes'}, not the {expected} src/WasmLink.props sets for the {variant.name} variant (EmccMaximumHeapSize); the WebAssembly SDK may no longer pass it to emcc as MAXIMUM_MEMORY (docs/wasm-toolchain.md)"
    return None


def find_stale_cookies(pair_dir: str) -> list[str]:
    """Cookies in the pair's table but missing from its binary (invariant 1). Empty means the check passes."""
    with open(os.path.join(pair_dir, _TABLE_FILE), encoding="utf-8") as table_file:
        cookies = _COOKIE_PATTERN.findall(table_file.read())
    with open(os.path.join(pair_dir, _BINARY_FILE), "rb") as binary_file:
        binary = binary_file.read()
    return [cookie for cookie in cookies if cookie.encode() + b"\0" not in binary]


def find_stale_chain(pair_dir: str) -> str | None:
    """The first chain violation along table -> driver.o -> binary (invariant 2), or None. Float mtimes, so a skipped stage written in the same second as its input is still caught. Equality passes: a write-if-changed skip preserves the old stamp."""
    try:
        table = os.path.getmtime(os.path.join(pair_dir, _TABLE_FILE))
        driver = os.path.getmtime(os.path.join(pair_dir, _DRIVER_FILE))
        binary = os.path.getmtime(os.path.join(pair_dir, _BINARY_FILE))
    except FileNotFoundError as missing:
        # driver.o vanishing means the obj layout drifted; reported as a problem (a heal either restores it or escalates to the hard error), never silent-green.
        return f"chain file missing ({missing.filename}); the SDK obj layout has drifted"
    if table > driver:
        return "the m2n table is newer than driver.o (the table regenerated but the SDK skipped the recompile)"
    if driver > binary:
        return "driver.o is newer than the linked binary (the recompile ran but the SDK skipped the relink)"
    return None


def find_problems(pair_dir: str) -> list[str]:
    """Every staleness detected in one pair, human-described: cookie gaps plus chain violations. Empty means the pair is consistent."""
    problems: list[str] = []
    stale = find_stale_cookies(pair_dir)
    if stale:
        problems.append(f"trampoline table has {', '.join(stale)} but the linked binary lacks them")
    chain = find_stale_chain(pair_dir)
    if chain is not None:
        problems.append(chain)
    return problems


def delete_wasm_obj_dirs(obj_roots: list[str]) -> None:
    """Removes the wasm trees under each variant's intermediates entirely, forcing the next build/publish to regenerate and relink from scratch: the glossary's manual fix, mechanized."""
    for obj_root in obj_roots:
        for wasm_dir in sorted(glob.glob(os.path.join(obj_root, "**", "wasm"), recursive=True)):
            print(f"m2n heal: deleting {wasm_dir}")
            shutil.rmtree(wasm_dir)


def describe_stale(pair_dir: str, problems: list[str]) -> str:
    # Each problem string carries its own diagnosis (skipped stage vs layout drift); the shared suffix is only the pointer.
    return f"{pair_dir}: {'; '.join(problems)} (docs/wasm-toolchain.md glossary)"


class PublishError(Exception):
    pass


# What tells a publish's variant apart in what it serves: the threaded runtime's loader says so (it refuses non-browser hosts with this text), and an AOT publish carries the engine's own methods compiled to wasm, named in the module's names section (src/WasmLink.props), or in the names map an export that keeps its symbols out moved them to (tools/lib/wasmnames.py). One exact method's symbol, not a prefix: an interpreted module has native-to-interp stubs named after managed callbacks (wasm_native_to_interp_Buckminster_Core_...), which a prefix could match.
_THREADED_LOADER_TEXT = b"This build of dotnet is multi-threaded"
_AOT_ENGINE_SYMBOL = re.compile(rb"(?<!to_interp_)Buckminster_Core_Buckminster_Engine_Initialize_")


def find_variant_mismatches(wwwroot: str, variant: webvariant.WebVariant, names_map: str | None) -> list[str]:
    """Where a publish's served files contradict the variant it was asked for, human-described; empty when they agree. So a cell can't pass while testing some other variant than its name says. `names_map` is where the served module's names went when the publish moved them out of it, None when it kept them."""
    framework = os.path.join(wwwroot, "_framework")
    loaders = [path for path in glob.glob(os.path.join(framework, "dotnet.*.js")) if re.fullmatch(r"dotnet\.[a-z0-9]+\.js", os.path.basename(path))]
    modules = glob.glob(os.path.join(framework, "dotnet.native*.wasm"))
    if len(loaders) != 1 or len(modules) != 1:
        return [f"expected one fingerprinted dotnet.js and one dotnet.native*.wasm in {framework}, found {len(loaders)} and {len(modules)}; the publish layout has drifted (tools/lib/wasmnative.py)"]
    with open(loaders[0], "rb") as handle:
        threaded = _THREADED_LOADER_TEXT in handle.read()
    with open(names_map if names_map is not None else modules[0], "rb") as handle:
        aot = _AOT_ENGINE_SYMBOL.search(handle.read()) is not None
    problems: list[str] = []
    if threaded != variant.threads:
        problems.append(f"the runtime is {'multi' if threaded else 'single'}-threaded, but the {variant.name} variant is {'' if variant.threads else 'not '}threaded")
    if aot != variant.aot:
        problems.append(f"the engine's code is {'' if aot else 'not '}AOT-compiled, but the {variant.name} variant {'is' if variant.aot else 'is not'} AOT")
    return problems


def served_dir(out: str) -> str:
    """The servable root of a publish into `out`, which publish returns: readers that run in another process than the publish find it here."""
    return os.path.join(out, "wwwroot")


def served_module(wwwroot: str) -> str:
    """The native module a publish serves from `wwwroot`. Raises PublishError when there isn't exactly one."""
    served = sorted(glob.glob(os.path.join(wwwroot, "_framework", "dotnet.native*.wasm")))
    if len(served) != 1:
        raise PublishError(f"expected one dotnet.native*.wasm in {wwwroot}, found {len(served)}; the publish layout has drifted (tools/lib/wasmnative.py)")
    return served[0]


def tool_publish_root(repo_root: str) -> str:
    """Where the tool's own publishes of the engine's wasm executables (the test host's, per web build variant) land."""
    return os.path.join(repo_root, "src", "target", "wasm-publish")


@dataclasses.dataclass(frozen=True)
class Flavour:
    """How a publish builds beyond its web variant: a dev publish's (dev_flavour, behind serve and test-all) or an export's (tools/export.py)."""

    # Its MSBuild lane's kind (lanes.py).
    lane: str
    # The -p arguments beyond the variant's and the lane's.
    properties: tuple[str, ...]
    # The engine's native license notices it serves, which the Rust archive's build wrote beside it.
    engine_notices: str
    # Whether the SDK writes precompressed .br and .gz siblings.
    compress: bool
    # Whether the link moves the module's function names into a names map (src/WasmLink.props BuckminsterStripWasmNames), which the publish's names checks then read.
    strip_names: bool
    # Whether the native compile maps the build machine's paths out of the module (src/WasmLink.props BuckminsterWasmMapPaths).
    map_paths: bool


def dev_flavour(variant: webvariant.WebVariant) -> Flavour:
    """A dev publish: in its variant's own lane, linking the variant's dev archive (webvariant.WebVariant.native_dir: the release profile's for a release variant) and serving that build's notices; uncompressed, because every dev caller serves the publish from a server that ignores the precompressed siblings, and Brotli at the SDK's maximum quality takes about a minute over an AOT build's 40 MB module; and keeping its names, which an AOT build's managed stacks come from (src/core/cs/ManagedStackTrace.cs)."""
    native_dir = variant.native_dir(util.repo_root())
    return Flavour(lane=variant.name, properties=(f"-p:BuckminsterWasmNativeDir={native_dir.replace(os.sep, '/')}/",), engine_notices=notices.native_notices_path(native_dir), compress=False, strip_names=False, map_paths=False)


NAMES_MAP_FILE = "dotnet.native.names"


def names_map(obj_root: str) -> str:
    """The names map a publish that strips names wrote beside its linked module, in its one for-publish pair (src/WasmLink.props BuckminsterStripWasmNames)."""
    pairs = find_checkable_pairs(obj_root, "publish")
    if len(pairs) != 1:
        raise PublishError(f"expected one for-publish pair under {obj_root}, found {len(pairs)}; the obj layout has drifted (tools/lib/wasmnative.py)")
    return os.path.join(pairs[0], NAMES_MAP_FILE)


def find_names_problem(served: str, names_map_path: str | None) -> str | None:
    """Why a publish's served module doesn't carry function names where its flavour says, or None. A publish that keeps them must have them in the module; one that moves them out must have none left there, and a names map, belonging to that module by its hash, that names functions."""
    with open(served, "rb") as handle:
        module = handle.read()
    if names_map_path is None:
        if problem := find_missing_function_names(module):
            return f"{served} lacks function names ({problem}), so browser stack frames would read `$func<N>`; a publish keeps them unless the project sets WasmNativeStrip=true or the runtime pack changed (src/WasmLink.props, docs/wasm-toolchain.md)"
        return None
    if find_missing_function_names(module) is None:
        return f"{served} still carries its names section, though this publish moves them into a names map: src/WasmLink.props's BuckminsterStripWasmNames didn't run after the link"
    try:
        names = wasmnames.read_for(served, names_map_path)
    except wasmnames.NamesError as error:
        return str(error)
    return None if names else f"the names map {names_map_path} names no function"


def publish_obj_root(csproj: str, flavour: Flavour) -> str:
    """The executable's intermediates in a publish's lane, where the publish's m2n pairs live."""
    return lanes.obj_root(csproj, flavour.lane)


# The desktop native libraries, which only desktop executables carry (src/NativeDesktop.props): matched by name, platform prefixes and suffixes aside.
DESKTOP_NATIVE = re.compile(r"^(lib)?(buckminster|wgpu_native)\.(so|dll|dylib)$")


def find_desktop_natives(out: str) -> list[str]:
    """The desktop native libraries, and the desktop license notices, in a wasm publish, which should hold none: only desktop executables carry them (src/NativeDesktop.props), so finding one means that file's items reached a wasm build, through an import or a reference to a desktop executable. Checked before the publish writes its own notices."""
    return sorted(os.path.join(root, name) for root, _, names in os.walk(out) for name in names if DESKTOP_NATIVE.match(name) or (name == notices.ENGINE_NOTICES and os.path.basename(root) == notices.NOTICES_DIR))


@timing.timed("publish")
def publish(dotnet: str, csproj: str, out: str, cwd: str, variant: webvariant.WebVariant, flavour: Flavour, game: notices.GameNotices) -> str:
    """Publishes a wasm executable as one web build variant into `out` and returns its servable wwwroot. Wasm cells and pages run the publish output because the WebAssembly SDK's build output isn't a runnable bundle (its assets resolve through the dev server). Publishing relinks the native runtime, so the variant's for-publish m2n pairs are checked and healed here, as the build heals its for-build ones. Raises PublishError, after dotnet has printed its errors, when the publish fails or staleness survives a forced relink, when the served module lacks function names where the flavour keeps them, when it carries the desktop native libraries, when what was published isn't the variant asked for, or when its license notices can't be written. `game` is what the project brings to the notices (projectgen.Layout.notices), notices.NO_GAME for an executable of the engine's own."""
    obj_root = publish_obj_root(csproj, flavour)
    # A fresh dir: publish adds files without removing a previous publish's, and fingerprinted names don't overwrite, so stale assets (two dotnet.<hash>.js) would accumulate.
    shutil.rmtree(out, ignore_errors=True)
    command = [dotnet, "publish", csproj, "-c", variant.configuration, *variant.msbuild_properties(), *lanes.properties(csproj, flavour.lane), *flavour.properties, f"-p:CompressionEnabled={str(flavour.compress).lower()}"]
    if flavour.strip_names:
        # The tool's own Python runs the strip (tools/lib/wasmnames.py).
        command += ["-p:BuckminsterWasmStripNames=true", f"-p:BuckminsterPython={sys.executable}"]
    if flavour.map_paths:
        command.append("-p:BuckminsterWasmMapPaths=true")
    command += ["-o", out]

    def run() -> None:
        print("Executing: " + " ".join(command))
        if subprocess.run(command, cwd=cwd).returncode != 0:
            raise PublishError(f"publishing {csproj} as the {variant.name} web variant failed (its errors are above)")

    run()
    pairs = find_checkable_pairs(obj_root, "publish")
    if not pairs:
        # Same floor as the build-side check: zero pairs after a successful publish means the obj layout drifted, never green.
        raise PublishError(f"the m2n staleness check found no checkable for-publish pairs under {obj_root} after a successful publish; the obj layout has drifted (tools/lib/wasmnative.py)")
    stale_pairs = [(pair, problems) for pair in pairs if (problems := find_problems(pair))]
    if stale_pairs:
        for pair, problems in stale_pairs:
            print(f"m2n staleness detected -- {describe_stale(pair, problems)}")
        delete_wasm_obj_dirs([obj_root])
        shutil.rmtree(out, ignore_errors=True)
        run()
        pairs = find_checkable_pairs(obj_root, "publish")
        if not pairs or any(find_problems(pair) for pair in pairs):
            raise PublishError("m2n staleness survived a forced full re-publish; this is a real bug, not incremental staleness")
    wwwroot = served_dir(out)
    # The served copy, which is what a browser's stack frames come from; src/WasmLink.props keeps its names in every variant, unless the flavour moves them out.
    served = served_module(wwwroot)
    names = names_map(obj_root) if flavour.strip_names else None
    if problem := find_names_problem(served, names):
        raise PublishError(problem)
    if natives := find_desktop_natives(out):
        raise PublishError(f"the publish of {csproj} carries the desktop native libraries ({', '.join(natives)}), which only desktop executables carry: src/NativeDesktop.props reached this wasm build, through an import or a reference to a desktop executable")
    mismatches = find_variant_mismatches(wwwroot, variant, names)
    if mismatches:
        raise PublishError(f"the publish of {csproj} isn't the {variant.name} web variant it was asked for: {'; '.join(mismatches)} (src/WasmLink.props, tools/lib/webvariant.py)")
    write_notices(wwwroot, obj_root, flavour.engine_notices, f"{os.path.splitext(os.path.basename(csproj))[0]} ({variant.name} web build)", game)
    return wwwroot


def write_notices(wwwroot: str, obj_root: str, native: str, title: str, game: notices.GameNotices) -> None:
    """The page's license notices (tools/lib/notices.py), served beside it: the engine's native half the build wrote at `native`, what this publish's .NET build resolved, from its restore in `obj_root`, and what the game brings, `game`."""
    if not os.path.isfile(native):
        raise PublishError(f"the engine's web license notices are not at {native}; run ./tool.bat build (its build-rust-wasm step writes them, or an export's own native build, buildtargets.export_native_web)")
    try:
        notices.write_output(wwwroot, obj_root, title, engine=native, game=game)
    except notices.NoticesError as error:
        raise PublishError(str(error)) from error
