"""The m2n staleness checker (docs/wasm-toolchain.md glossary: "same abort, but ... a NEW signature shape"), and the wasm publish that runs it and checks the served module keeps its function names.

The .NET wasm build precompiles one interp-to-native trampoline per pinvoke signature shape ("cookie" strings like ILDI = i32(u64, f64, ptr)) into dotnet.native.wasm, generated via wasm_m2n_invoke.g.h. The SDK's incremental pipeline doesn't track that file, so a new shape can update the table while the shipped binary keeps the old one, and mono aborts at the first call with no error text. find_problems checks TWO invariants:

1. Content: every cookie in a for-* dir's wasm_m2n_invoke.g.h must appear in the sibling dotnet.native.wasm, as the substring cookie + b"\\0". Not NUL-delimited on both sides, because linker string pooling stores short cookies as tails of longer strings. Residual: short cookies (~3 chars or fewer) can be masked by unrelated strings' tails (observed: ILD via "...BUILD\\0").

2. Chain mtimes, closing that residual: the table compiles into driver.o, which links into dotnet.native.wasm, so an input strictly newer than its output means the SDK skipped that stage. Sound because table generation is write-if-changed (verified 2026-07-19: a no-op build and a managed-source rebuild both leave the header's mtime and hash untouched), so a fresher header means fresher content.

Three assumptions; re-verify each at its trigger: (1) the cookie rule needs each cookie's trailing NUL to survive the link's wasm-opt run (memory packing could strip it); verified for Debug builds and publishes with the .NET 11 link, which runs wasm-opt for the exnref translation (src/WasmHost.props); a Release publish's heavier wasm-opt passes are unverified -- re-verify before checking one, or if the link's optimization level or passes change. (2) The obj-pair binary is hash-identical to the one that runs (the published, fingerprinted wwwroot copy); if the SDK ever transforms it in between, check the served copy instead. (3) Invariant 2's write-if-changed premise; re-verify on a .NET SDK or wasm-tools workload bump, since a regression would make the chain check a permanent (loud, self-healing, bump-blocking) false alarm."""

import glob
import hashlib
import os
import re
import shutil
import subprocess

from lib import notices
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


def _read_leb128(data: bytes, offset: int) -> tuple[int, int]:
    value = shift = 0
    while True:
        if offset >= len(data):
            raise ValueError("truncated LEB128")
        byte = data[offset]
        offset += 1
        value |= (byte & 0x7F) << shift
        shift += 7
        if not byte & 0x80:
            return value, offset


_WASM_MAGIC = b"\0asm"
_NAME_SUBSECTION_FUNCTIONS = 1


def find_missing_function_names(module: bytes) -> str | None:
    """Why a wasm module carries no function names (a names section with a non-empty function-names subsection), or None when it does. Without them a browser's wasm stack frames read `$func<N>`."""
    if module[:4] != _WASM_MAGIC:
        return "not a wasm module"
    try:
        offset = 8  # past the magic and version
        while offset < len(module):
            section_id = module[offset]
            size, body = _read_leb128(module, offset + 1)
            end = body + size
            if end > len(module):
                return "a section runs past the end of the file"
            if section_id == 0:
                title_length, title_start = _read_leb128(module, body)
                cursor = title_start + title_length
                if module[title_start:cursor] == b"name":
                    while cursor < end:
                        subsection_id = module[cursor]
                        subsection_size, subsection_body = _read_leb128(module, cursor + 1)
                        if subsection_id == _NAME_SUBSECTION_FUNCTIONS:
                            count, _ = _read_leb128(module, subsection_body)
                            return None if count > 0 else "its function-names list is empty"
                        cursor = subsection_body + subsection_size
                    return "its names section has no function names"
            offset = end
    except ValueError as error:
        return f"unreadable: {error}"
    return "it has no names section"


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


# What tells a publish's variant apart in what it serves: the threaded runtime's loader says so (it refuses non-browser hosts with this text), and an AOT publish carries the engine's own methods compiled to wasm, named in the names section every variant keeps (src/WasmLink.props). One exact method's symbol, not a prefix: an interpreted module has native-to-interp stubs named after managed callbacks (wasm_native_to_interp_Buckminster_Core_...), which a prefix could match.
_THREADED_LOADER_TEXT = b"This build of dotnet is multi-threaded"
_AOT_ENGINE_SYMBOL = re.compile(rb"(?<!to_interp_)Buckminster_Core_Buckminster_Engine_Initialize_")


def find_variant_mismatches(wwwroot: str, variant: webvariant.WebVariant) -> list[str]:
    """Where a publish's served files contradict the variant it was asked for, human-described; empty when they agree. So a cell can't pass while testing some other variant than its name says."""
    framework = os.path.join(wwwroot, "_framework")
    loaders = [path for path in glob.glob(os.path.join(framework, "dotnet.*.js")) if re.fullmatch(r"dotnet\.[a-z0-9]+\.js", os.path.basename(path))]
    modules = glob.glob(os.path.join(framework, "dotnet.native*.wasm"))
    if len(loaders) != 1 or len(modules) != 1:
        return [f"expected one fingerprinted dotnet.js and one dotnet.native*.wasm in {framework}, found {len(loaders)} and {len(modules)}; the publish layout has drifted (tools/lib/wasmnative.py)"]
    with open(loaders[0], "rb") as handle:
        threaded = _THREADED_LOADER_TEXT in handle.read()
    with open(modules[0], "rb") as handle:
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


def publish_lane(csproj: str, variant: webvariant.WebVariant) -> str:
    """The build tree's directory name, under obj/ and bin/ of every project a publish of this executable as this variant touches, the engine's libraries and a game's own project included. One per executable project and variant, so publishes of different executables or variants (test-all's concurrent cells) never share a library's build, restore included; the path's hash tells apart two projects' identically named executables (every game's is Web.csproj). Two publishes of the same executable as the same variant (serve beside test-all's page cell) share the lane, as they share the output dir, and must not run at once."""
    digest = hashlib.sha256(os.path.abspath(csproj).encode()).hexdigest()[:8]
    return f"lane-{os.path.splitext(os.path.basename(csproj))[0]}-{digest}-{variant.name}"


def tool_publish_root(repo_root: str) -> str:
    """Where the tool's own publishes of the engine's wasm executables (the test host's, per web build variant) land."""
    return os.path.join(repo_root, "src", "target", "wasm-publish")


def publish_obj_root(csproj: str, variant: webvariant.WebVariant) -> str:
    """The executable's intermediates in its publish lane, where the publish's m2n pairs live. Known by construction: the lane's paths are global properties (publish_lane_properties), which no project file can override."""
    return os.path.join(os.path.dirname(csproj), "obj", publish_lane(csproj, variant))


def publish_lane_properties(csproj: str, variant: webvariant.WebVariant) -> list[str]:
    """The publish's -p arguments that put it in its lane: relative paths, so each project resolves them under its own dir, and hard links for copy-to-output files, or every library in every lane would hold its own copies of whatever its references ship."""
    lane = publish_lane(csproj, variant)
    return [f"-p:BaseIntermediateOutputPath=obj/{lane}/", f"-p:BaseOutputPath=bin/{lane}/", "-p:CreateHardLinksForAdditionalFilesIfPossible=true"]


# The desktop host's native libraries, which Buckminster.Core ships to everything that references it and src/WasmLink.props keeps out of wasm executables: matched by name, platform prefixes and suffixes aside.
_DESKTOP_NATIVE = re.compile(r"^(lib)?(buckminster|wgpu_native)\.(so|dll|dylib)$")


def find_desktop_natives(out: str) -> list[str]:
    """The desktop native libraries, and the desktop license notices, in a wasm publish, which should hold none: src/WasmLink.props removes them from the SDK's private copy lists, and an SDK that renamed those would bring them back without a word. Checked before the publish writes its own notices."""
    return sorted(os.path.join(root, name) for root, _, names in os.walk(out) for name in names if _DESKTOP_NATIVE.match(name) or (name == notices.ENGINE_NOTICES and os.path.basename(root) == notices.NOTICES_DIR))


def publish(dotnet: str, csproj: str, out: str, cwd: str, variant: webvariant.WebVariant) -> str:
    """Publishes a wasm executable as one web build variant into `out` and returns its servable wwwroot. Wasm cells and pages run the publish output because the WebAssembly SDK's build output isn't a runnable bundle (its assets resolve through the dev server). Publishing relinks the native runtime, so the variant's for-publish m2n pairs are checked and healed here, as the build heals its for-build ones. Raises PublishError, after dotnet has printed its errors, when the publish fails or staleness survives a forced relink, when the served module lacks function names, when it carries the desktop native libraries, when what was published isn't the variant asked for, or when its license notices can't be written."""
    obj_root = publish_obj_root(csproj, variant)
    # A fresh dir: publish adds files without removing a previous publish's, and fingerprinted names don't overwrite, so stale assets (two dotnet.<hash>.js) would accumulate.
    shutil.rmtree(out, ignore_errors=True)
    # No precompressed .br/.gz siblings: every caller serves the publish from a server that ignores them, and Brotli at the SDK's maximum quality takes about a minute over an AOT build's 40 MB module. A deploy publish would want them back (PLAN.md "Release builds").
    command = [dotnet, "publish", csproj, "-c", variant.configuration, *variant.msbuild_properties(), *publish_lane_properties(csproj, variant), "-p:CompressionEnabled=false", "-o", out]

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
    # The served copy, which is what a browser's stack frames come from; src/WasmLink.props keeps its names in every variant.
    served = sorted(glob.glob(os.path.join(wwwroot, "_framework", "dotnet.native*.wasm")))
    if len(served) != 1:
        raise PublishError(f"expected one dotnet.native*.wasm in the publish of {csproj}, found {len(served)}; the publish layout has drifted (tools/lib/wasmnative.py)")
    with open(served[0], "rb") as module_file:
        if problem := find_missing_function_names(module_file.read()):
            raise PublishError(f"{served[0]} lacks function names ({problem}), so browser stack frames would read `$func<N>`; a publish keeps them unless the project sets WasmNativeStrip=true or the runtime pack changed (src/WasmLink.props, docs/wasm-toolchain.md)")
    if natives := find_desktop_natives(out):
        raise PublishError(f"the publish of {csproj} carries the desktop native libraries ({', '.join(natives)}); src/WasmLink.props's BuckminsterDropDesktopNative targets no longer reach the SDK's copy lists, which an SDK bump may have renamed")
    mismatches = find_variant_mismatches(wwwroot, variant)
    if mismatches:
        raise PublishError(f"the publish of {csproj} isn't the {variant.name} web variant it was asked for: {'; '.join(mismatches)} (src/WasmLink.props, tools/lib/webvariant.py)")
    write_notices(wwwroot, obj_root, f"{os.path.splitext(os.path.basename(csproj))[0]} ({variant.name} web build)")
    return wwwroot


def write_notices(wwwroot: str, obj_root: str, title: str) -> None:
    """The page's license notices (tools/lib/notices.py), served beside it: the engine's native half the build wrote, and what this publish's .NET build resolved, from its restore in `obj_root`."""
    native = notices.web_native_notices_path()
    if not os.path.isfile(native):
        raise PublishError(f"the engine's web license notices are not at {native}; run ./tool.bat build (its build-rust-wasm step writes them)")
    try:
        dotnet_text = notices.dotnet_notices(obj_root, f"{title}: .NET notices")
    except notices.NoticesError as error:
        raise PublishError(str(error)) from error
    target = os.path.join(wwwroot, notices.NOTICES_DIR)
    os.makedirs(target, exist_ok=True)
    shutil.copyfile(native, os.path.join(target, notices.ENGINE_NOTICES))
    notices.write_if_changed(os.path.join(target, notices.DOTNET_NOTICES), dotnet_text)
