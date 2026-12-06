"""The web WebGPU provider's build step: check Dawn's webgpu.h against the vendored wgpu-native one, precompile emdawnwebgpu's webgpu.cpp with the workload's em++, and stage the archive plus its four JS libraries at src/target/emdawnwebgpu/, where src/WasmLink.props links them into every wasm executable.

Why precompiled rather than Emscripten's port mechanism (`--use-port`): the port builds into Emscripten's cache, and the workload's cache is frozen (EM_FROZEN_CACHE). Why the header check: the Rust bindings (webgpu-sys) are generated from wgpu-native's webgpu.h, and the browser build links them against Dawn's implementation, so any shared enum value, struct layout or define the two headers disagree on would be a silent ABI mismatch. Items only one side has are fine (desktop surface sources on one, the canvas source on the other), except the canvas source items webgpu-sys hand-declares, which must be present exactly as declared."""

import dataclasses
import hashlib
import os
import re
import shutil
import subprocess

# The JS libraries, in link order: library_webgpu.js must follow the generated files it reads (emdawnwebgpu.port.py).
JS_LIBRARIES = ("library_webgpu_enum_tables.js", "library_webgpu_generated_struct_info.js", "library_webgpu_generated_sig_info.js", "library_webgpu.js")
ARCHIVE = "libemdawnwebgpu.a"

# What webgpu-sys hand-declares for the browser (src/webgpu-sys/rust/emscripten.rs); the check holds Dawn's header to it.
CANVAS_STRUCT = "WGPUEmscriptenSurfaceSourceCanvasHTMLSelector"
CANVAS_FIELDS = ("WGPUChainedStruct chain", "WGPUStringView selector")
CANVAS_STYPE = ("WGPUSType", "WGPUSType_EmscriptenSurfaceSourceCanvasHTMLSelector", 0x00040000)

# Same flags as the port's release build (emdawnwebgpu.port.py: -O2 -DNDEBUG, C++20, no exceptions), plus -g so wasm stack traces name its frames.
_COMPILE_FLAGS = ["-std=c++20", "-fno-exceptions", "-O2", "-DNDEBUG", "-g"]
# A threaded link's objects must all be built for shared memory: wasm-ld refuses one compiled without atomics and bulk memory.
_THREADS_FLAGS = ["-pthread"]


def _compile_flags(threads: bool) -> list[str]:
    return _COMPILE_FLAGS + (_THREADS_FLAGS if threads else [])


class StageError(Exception):
    pass


@dataclasses.dataclass
class Header:
    enums: dict[str, dict[str, int]]
    structs: dict[str, tuple[str, ...]]
    defines: dict[str, str]
    flags: dict[str, int]
    # Function prototypes and callback typedefs by name, as "return(parameter types)": the ABI, without the parameter names and nullability annotations, which aren't.
    functions: dict[str, str]
    callbacks: dict[str, str]


def _int(text: str, where: str) -> int:
    try:
        return int(text.rstrip("uUlL"), 0)
    except ValueError:
        raise StageError(f"webgpu.h: {where} has the value {text!r}, which the lockstep check can't read; teach tools/lib/emdawnwebgpu.py its form") from None


def _signature(returns: str, parameters: str) -> str:
    def clean(text: str) -> str:
        text = re.sub(r"\bWGPU_(NULLABLE|NONNULL)\b|\bstruct\b", " ", text)
        return " ".join(text.split())
    types: list[str] = []
    for parameter in parameters.split(","):
        parameter = clean(parameter)
        # Drop the parameter's name, the trailing identifier after a type; "void" alone has none.
        types.append(parameter if parameter == "void" else re.sub(r"\s*\b\w+$", "", parameter))
    return f"{clean(returns)}({', '.join(types)})"


def parse_header(text: str) -> Header:
    """The items the lockstep check compares, from a webgpu.h. Whitespace inside declarations is normalized so formatting differences don't read as disagreements."""
    # Comments carry no ABI and would otherwise confuse the field split.
    text = re.sub(r"/\*.*?\*/", "", text, flags=re.S)
    text = re.sub(r"//[^\n]*", "", text)
    enums: dict[str, dict[str, int]] = {}
    for match in re.finditer(r"typedef\s+enum\s+(\w+)\s*\{(.*?)\}\s*\w+", text, flags=re.S):
        values: dict[str, int] = {}
        for entry in match.group(2).split(","):
            entry = entry.strip()
            if not entry:
                continue
            name, _, value = entry.partition("=")
            values[name.strip()] = _int(value.strip(), f"{match.group(1)}.{name.strip()}")
        enums[match.group(1)] = values
    structs: dict[str, tuple[str, ...]] = {}
    for match in re.finditer(r"typedef\s+struct\s+(\w+)\s*\{(.*?)\}\s*\w+", text, flags=re.S):
        fields = tuple(" ".join(field.split()) for field in match.group(2).split(";") if field.strip())
        structs[match.group(1)] = fields
    defines: dict[str, str] = {}
    for match in re.finditer(r"^#define\s+(WGPU_\w+)[ \t]+([^\n]+)$", text, flags=re.M):
        # Export, attribute and nullability macros expand per compiler and platform; only value defines are ABI.
        name = match.group(1)
        if name.endswith(("_EXPORT", "_ATTRIBUTE", "_NULLABLE", "_NONNULL", "_FUNCTION_ATTRIBUTE")) or name.startswith(("WGPU_COMMA", "WGPU_SHARED_LIBRARY", "WGPU_IMPLEMENTATION")):
            continue
        defines[name] = " ".join(match.group(2).split())
    flags: dict[str, int] = {}
    for match in re.finditer(r"static\s+const\s+\w+\s+(\w+)\s*=\s*(0x[0-9A-Fa-f]+|\d+)", text):
        flags[match.group(1)] = _int(match.group(2), match.group(1))
    functions: dict[str, str] = {}
    for match in re.finditer(r"^WGPU_EXPORT\s+(.+?)\b(wgpu\w+)\s*\(([^)]*)\)", text, flags=re.M):
        functions[match.group(2)] = _signature(match.group(1), match.group(3))
    callbacks: dict[str, str] = {}
    for match in re.finditer(r"typedef\s+([^;()]+?)\s*\(\s*\*\s*(WGPU\w+)\s*\)\s*\(([^)]*)\)", text):
        callbacks[match.group(2)] = _signature(match.group(1), match.group(3))
    return Header(enums=enums, structs=structs, defines=defines, flags=flags, functions=functions, callbacks=callbacks)


def disagreements(vendored: Header, dawn: Header) -> list[str]:
    """Every shared item the two headers disagree on (enum values, struct fields, value defines, flag values, function prototypes, callback signatures), plus any canvas-source item webgpu-sys hand-declares that Dawn's header lacks or declares differently; sorted, one line each."""
    problems: list[str] = []
    for name in sorted(vendored.enums.keys() & dawn.enums.keys()):
        theirs = dawn.enums[name]
        for value_name, value in sorted(vendored.enums[name].items()):
            if value_name in theirs and theirs[value_name] != value:
                problems.append(f"enum {name}: {value_name} is {value:#x} in wgpu-native's header but {theirs[value_name]:#x} in Dawn's")
    for name in sorted(vendored.structs.keys() & dawn.structs.keys()):
        if vendored.structs[name] != dawn.structs[name]:
            problems.append(f"struct {name}: fields differ (wgpu-native: {'; '.join(vendored.structs[name])} / Dawn: {'; '.join(dawn.structs[name])})")
    for name in sorted(vendored.defines.keys() & dawn.defines.keys()):
        if vendored.defines[name] != dawn.defines[name]:
            problems.append(f"define {name}: {vendored.defines[name]!r} in wgpu-native's header but {dawn.defines[name]!r} in Dawn's")
    for name in sorted(vendored.flags.keys() & dawn.flags.keys()):
        if vendored.flags[name] != dawn.flags[name]:
            problems.append(f"flag {name}: {vendored.flags[name]:#x} in wgpu-native's header but {dawn.flags[name]:#x} in Dawn's")
    for kind, ours, theirs in (("function", vendored.functions, dawn.functions), ("callback", vendored.callbacks, dawn.callbacks)):
        for name in sorted(ours.keys() & theirs.keys()):
            if ours[name] != theirs[name]:
                problems.append(f"{kind} {name}: {ours[name]} in wgpu-native's header but {theirs[name]} in Dawn's")
    if dawn.structs.get(CANVAS_STRUCT) != CANVAS_FIELDS:
        problems.append(f"struct {CANVAS_STRUCT}: webgpu-sys declares it as {'; '.join(CANVAS_FIELDS)}, but Dawn's header has {'; '.join(dawn.structs[CANVAS_STRUCT]) if CANVAS_STRUCT in dawn.structs else 'no such struct'}")
    enum_name, value_name, value = CANVAS_STYPE
    if dawn.enums.get(enum_name, {}).get(value_name) != value:
        problems.append(f"enum {enum_name}: webgpu-sys declares {value_name} = {value:#x}, which Dawn's header doesn't")
    return problems


def _stamp_text(package: str, compiler_version: str, threads: bool) -> str:
    """What the staged output was built from: the package's own files (so a re-provisioned or edited package rebuilds), the compiler (so a workload bump's new Emscripten recompiles) and the compile flags."""
    digest = hashlib.sha256()
    digest.update(compiler_version.encode())
    for relative in [os.path.join("webgpu", "src", "webgpu.cpp"), os.path.join("webgpu", "include", "webgpu", "webgpu.h")] + [os.path.join("webgpu", "src", name) for name in JS_LIBRARIES]:
        with open(os.path.join(package, relative), "rb") as handle:
            digest.update(relative.encode() + b"\0" + handle.read())
    digest.update(" ".join(_compile_flags(threads)).encode())
    return digest.hexdigest()


def stage(package: str, vendored_header: str, out_dir: str, em_env: dict[str, str], threads: bool) -> None:
    """Check the headers, then compile and stage into out_dir unless its stamp says the staged output came from this exact package. With threads, compiled for a threaded (shared-memory) link. Raises StageError with the reason."""
    dawn_header = os.path.join(package, "webgpu", "include", "webgpu", "webgpu.h")
    with open(vendored_header, encoding="utf-8") as handle:
        vendored = parse_header(handle.read())
    with open(dawn_header, encoding="utf-8") as handle:
        dawn = parse_header(handle.read())
    problems = disagreements(vendored, dawn)
    if problems:
        raise StageError("Dawn's webgpu.h (emdawnwebgpu) disagrees with the vendored wgpu-native header on items the Rust bindings share between them; the browser build would link mismatched ABI. Pin an emdawnwebgpu release that agrees, or give the web its own bindings:\n  " + "\n  ".join(problems))
    em_cxx = shutil.which("em++", path=em_env["PATH"])
    em_ar = shutil.which("emar", path=em_env["PATH"])
    if em_cxx is None or em_ar is None:
        raise StageError("the workload's em++/emar were not found on the emsdk PATH; the wasm-tools workload install looks incomplete (tools/lib/toolchains.py emsdk_env)")
    # Our compile, not a link: the emsdk env's link-time EMCC_CFLAGS don't belong here.
    env = {key: value for key, value in em_env.items() if key != "EMCC_CFLAGS"}
    version = subprocess.run([em_cxx, "--version"], env=env, capture_output=True, text=True)
    if version.returncode != 0:
        raise StageError(f"`em++ --version` failed (exit {version.returncode}): {version.stderr.strip()}")
    stamp_path = os.path.join(out_dir, "stamp")
    stamp = _stamp_text(package, version.stdout, threads)
    if os.path.exists(stamp_path) and all(os.path.exists(os.path.join(out_dir, name)) for name in (ARCHIVE, *JS_LIBRARIES)):
        with open(stamp_path, encoding="utf-8") as handle:
            if handle.read() == stamp:
                return
    os.makedirs(out_dir, exist_ok=True)
    source = os.path.join(package, "webgpu", "src")
    obj = os.path.join(out_dir, "webgpu.o")
    archive = os.path.join(out_dir, ARCHIVE)
    for command in ([em_cxx, *_compile_flags(threads), "-isystem", os.path.join(package, "webgpu", "include"), "-c", os.path.join(source, "webgpu.cpp"), "-o", obj], [em_ar, "rcs", archive + ".partial", obj]):
        print("Executing: " + " ".join(command))
        if subprocess.run(command, env=env).returncode != 0:
            raise StageError(f"{os.path.basename(command[0])} failed staging emdawnwebgpu (output above)")
    os.replace(archive + ".partial", archive)
    os.remove(obj)
    for name in JS_LIBRARIES:
        shutil.copy2(os.path.join(source, name), os.path.join(out_dir, name))
    with open(stamp_path, "w", encoding="utf-8") as handle:
        handle.write(stamp)
