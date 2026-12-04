"""The shader build: HLSL -> DXC -> SPIR-V -> naga -> WGSL, emitted as C# constants. Each `.hlsl` file is one WGSL module whose entry points are its `[shader("...")]` functions (DXC's library profile compiles them all into one SPIR-V module); `.hlsli` files are includes, never compiled on their own. Every compiled file becomes one `internal static class Shader<Stem>` holding `Wgsl` and one constant per entry point, named from naga's output module so the constants match what the provider sees. A `.shaderset` file (tools/lib/shaderset.py) instead becomes an `internal static class ShaderSet<Stem>` holding its document, and the sources it names are emitted only as part of it.

A shader tree is a set of sources plus the owned directory its C# lands in: an engine module's tests/hlsl/ (feeding tests/cs/, ARCHITECTURE.md "Shaders"), or a project's sources outside tests/ and .buckminster/ (feeding the project's library, via projectgen). Trees are rebuilt whole when their stamp -- a hash over every input that can change the output -- differs, and skipped otherwise."""

import glob
import hashlib
import json
import os
import re
import shutil
import subprocess
from collections.abc import Callable
from dataclasses import dataclass

from lib import dumpjson
from lib import owneddir
from lib import shaderreflect
from lib import shaderset
from lib import strictxml

# The DXC invocation every shader gets; the stamp covers it. -spirv with a library profile (lib_6_6) compiles every [shader("...")] function of a file into one SPIR-V module. No -fvk-invert-y: HLSL is authored in WebGPU clip space, and naga's SPIR-V frontend runs with its own flip off (src/shader-compile). HLSL 2021 is DXC's default language version, pinned so a DXC bump can't move it silently. -WX: a warning is a build error, as in the engine's C# and Rust. -fvk-use-gl-layout lays cbuffers out by strict std140 and structured buffers by std430, which WGSL's layout rules require; DXC's default relaxed layout (a float3 straight after a float) is refused by naga. The shifts (shaderreflect.REGISTER_SHIFTS) give each register class its own range of bindings within a space, b at 0, t at 16, s at 32 and u at 48, so registers alone place resources; shader-compile refuses two resources on one binding, which is what a register past 15 usually causes, but a lone overflow (t16 sitting at s0's binding) is only caught by a consumer that knows each resource's class. -fspv-preserve-bindings and -fspv-preserve-interface keep resources and vertex inputs no entry point uses, so reflection describes the declared interface and a material parameter doesn't vanish when the code reading it is commented out.
DXC_FLAGS = ["-spirv", "-T", "lib_6_6", "-fspv-target-env=vulkan1.1", "-HV", "2021", "-WX", "-fvk-use-gl-layout", *[flag for register, shift in sorted(shaderreflect.REGISTER_SHIFTS.items()) for flag in (f"-fvk-{register}-shift", str(shift), "all")], "-fspv-preserve-bindings", "-fspv-preserve-interface"]

STAMP_FILE = "shaders.stamp"
_ENGINE_TESTS_NAMESPACE = "Buckminster.Tests"
_IDENTIFIER_PART = re.compile(r"[A-Za-z0-9]+")


class ShaderError(Exception):
    """A shader that failed to build, or a tree that can't be built; the message is complete and names the file."""


@dataclass(frozen=True)
class ShaderTree:
    # Absolute paths, sorted.
    sources: tuple[str, ...]
    includes: tuple[str, ...]
    # The .shaderset files (absolute, sorted), and the tree's shadermodes.xml if it has one.
    shadersets: tuple[str, ...]
    modes: str | None
    # The owned directory the C# classes and the stamp land in.
    out_dir: str
    # Scratch for DXC's SPIR-V; never inside out_dir, which owneddir keeps exact.
    work_dir: str
    namespace: str
    # Diagnostics and DXC's command line name sources relative to this, so errors read as repo- or project-relative paths.
    display_root: str


@dataclass(frozen=True)
class ShaderTools:
    cargo: str
    dxc: str
    # The engine checkout, whose src/ holds the shader-compile crate.
    engine_root: str


@dataclass(frozen=True)
class _Inputs:
    sources: tuple[str, ...]
    includes: tuple[str, ...]
    shadersets: tuple[str, ...]
    modes: str | None


def _inputs_under(root: str, skip_dirs: set[str]) -> _Inputs:
    sources: list[str] = []
    includes: list[str] = []
    shadersets: list[str] = []
    modes: str | None = None
    for directory, subdirs, files in os.walk(root):
        # Pruned in place, so os.walk never descends into them.
        subdirs[:] = [name for name in subdirs if not (directory == root and name in skip_dirs) and name not in ("bin", "obj")]
        for name in files:
            path = os.path.join(directory, name)
            if name.endswith(".hlsl"):
                sources.append(path)
            elif name.endswith(".hlsli"):
                includes.append(path)
            elif name.endswith(shaderset.SHADERSET_SUFFIX):
                shadersets.append(path)
            elif name == shaderset.MODES_FILE:
                # One vocabulary per tree: a nested shadermodes.xml would read as a second one that nothing honors.
                if directory != root:
                    raise ShaderError(f"{path}: a shader tree's {shaderset.MODES_FILE} lives at its root, {root}")
                modes = path
    return _Inputs(sources=tuple(sorted(sources)), includes=tuple(sorted(includes)), shadersets=tuple(sorted(shadersets)), modes=modes)


def discover_engine(repo_root: str) -> list[ShaderTree]:
    """The engine's shader trees: each src/<module>/tests/hlsl/ dir, compiled into its tests/cs/ project under Generated.Shaders/."""
    trees: list[ShaderTree] = []
    for hlsl_dir in sorted(glob.glob(os.path.join(repo_root, "src", "*", "tests", "hlsl"))):
        module_tests = os.path.dirname(hlsl_dir)
        inputs = _inputs_under(hlsl_dir, set())
        module = os.path.basename(os.path.dirname(module_tests))
        trees.append(ShaderTree(
            sources=inputs.sources,
            includes=inputs.includes,
            shadersets=inputs.shadersets,
            modes=inputs.modes,
            out_dir=os.path.join(module_tests, "cs", "Generated.Shaders"),
            work_dir=os.path.join(repo_root, "src", "target", "shader-work", module, "tests"),
            namespace=_ENGINE_TESTS_NAMESPACE,
            display_root=repo_root,
        ))
    return trees


def project_tree(project_dir: str, generated_dir: str, namespace: str) -> ShaderTree:
    """A project's shader tree: every .hlsl under the project outside tests/ and the generated dir, compiled into the project's library."""
    inputs = _inputs_under(project_dir, {"tests", generated_dir})
    return ShaderTree(
        sources=inputs.sources,
        includes=inputs.includes,
        shadersets=inputs.shadersets,
        modes=inputs.modes,
        out_dir=os.path.join(project_dir, generated_dir, "shaders"),
        work_dir=os.path.join(project_dir, generated_dir, "shader-work"),
        namespace=namespace,
        display_root=project_dir,
    )


def _pascal(text: str, what: str) -> str:
    parts = _IDENTIFIER_PART.findall(text)
    if not parts or not parts[0][0].isalpha():
        raise ShaderError(f"{what} '{text}' doesn't make a C# identifier: it must start with a letter")
    return "".join(part[0].upper() + part[1:] for part in parts)


def class_name(source: str) -> str:
    stem = os.path.splitext(os.path.basename(source))[0]
    return "Shader" + _pascal(stem, f"shader file name '{os.path.basename(source)}': the stem")


def _display(tree: ShaderTree, path: str) -> str:
    return os.path.relpath(path, tree.display_root).replace(os.sep, "/")


def set_class_name(path: str) -> str:
    stem = os.path.basename(path)[: -len(shaderset.SHADERSET_SUFFIX)]
    return "ShaderSet" + _pascal(stem, f"shader set file name '{os.path.basename(path)}': the stem")


def class_names(tree: ShaderTree, standalone: tuple[str, ...]) -> dict[str, str]:
    """Path -> generated class name for the standalone sources and the shader sets, refusing two that would emit the same class."""
    names: dict[str, str] = {}
    claimed: dict[str, str] = {}
    for source in [*standalone, *tree.shadersets]:
        name = class_name(source) if source in standalone else set_class_name(source)
        if name in claimed:
            raise ShaderError(f"{_display(tree, source)} and {_display(tree, claimed[name])} both compile to class {name}; rename one")
        claimed[name] = source
        names[source] = name
    return names


def _tool_inputs(engine_root: str) -> list[str]:
    crate = os.path.join(engine_root, "src", "shader-compile")
    files = [os.path.join(crate, "Cargo.toml")]
    files.extend(sorted(glob.glob(os.path.join(crate, "rust", "**", "*.rs"), recursive=True)))
    files.extend(os.path.abspath(path) for path in (__file__, shaderreflect.__file__, shaderset.__file__, strictxml.__file__, dumpjson.__file__))
    return files


def stamp(tree: ShaderTree, tools: ShaderTools) -> str:
    """A hash over everything that can change the tree's output: sources and includes (names and bytes), the DXC flags and executable, the shader sets and shadermodes.xml, the naga tool's source, this emitter and the modules it reads the tool's output and the set files with, and the namespace."""
    digest = hashlib.sha256()

    def feed(label: str, data: bytes) -> None:
        digest.update(label.encode("utf-8") + b"\0" + str(len(data)).encode("ascii") + b"\0" + data)

    feed("flags", json.dumps(DXC_FLAGS).encode("utf-8"))
    feed("namespace", tree.namespace.encode("utf-8"))
    feed("dxc", f"{tools.dxc}:{os.path.getsize(tools.dxc)}".encode("utf-8"))
    for path in [*tree.sources, *tree.includes, *tree.shadersets, *([tree.modes] if tree.modes else [])]:
        with open(path, "rb") as handle:
            feed("input:" + _display(tree, path), handle.read())
    for path in _tool_inputs(tools.engine_root):
        with open(path, "rb") as handle:
            feed("tool:" + os.path.relpath(path, tools.engine_root), handle.read())
    return digest.hexdigest()


def _csharp_verbatim(text: str) -> str:
    return '@"' + text.replace('"', '""') + '"'


def emit_class(namespace: str, name: str, source_display: str, compiled: shaderreflect.Compiled) -> str:
    members: dict[str, shaderreflect.EntryPoint] = {}
    for entry in compiled.entry_points:
        member = _pascal(entry.name, f"{source_display}: entry point")
        if member == "Wgsl" or member in members:
            other = "the Wgsl constant" if member == "Wgsl" else f"entry point '{members[member].name}'"
            raise ShaderError(f"{source_display}: entry point '{entry.name}' becomes C# member {member}, which collides with {other}; rename it")
        members[member] = entry
    lines = [
        f"// Generated by tools/lib/shadergen.py from {source_display}; edit the HLSL, not this file.",
        f"namespace {namespace};",
        "",
        f"/// <summary>The shader compiled from {source_display}: its WGSL module and its entry-point names.</summary>",
        f"internal static class {name}",
        "{",
        "    /// <summary>The WGSL module, for a RenderShaderModuleDescriptor's Code.</summary>",
        f"    public const string Wgsl = {_csharp_verbatim(compiled.wgsl)};",
    ]
    for member in sorted(members):
        entry = members[member]
        lines.append("")
        lines.append(f"    /// <summary>The {entry.stage} entry point.</summary>")
        lines.append(f'    public const string {member} = "{entry.name}";')
    lines.append("}")
    return "\n".join(lines) + "\n"


def emit_set_class(namespace: str, name: str, set_display: str, document: str) -> str:
    lines = [
        f"// Generated by tools/lib/shadergen.py from {set_display}; edit the shader set and its HLSL, not this file.",
        f"namespace {namespace};",
        "",
        f"/// <summary>The shader set compiled from {set_display}.</summary>",
        f"internal static class {name}",
        "{",
        "    /// <summary>The set's document, which the RHL reads: its WGSL modules, its resources with their layout, and each shader's stages, vertex inputs, mode flags and render state, as JSON.</summary>",
        f"    public const string Document = {_csharp_verbatim(document)};",
        "}",
    ]
    return "\n".join(lines) + "\n"


# Runs DXC on one source with its defines, returning its exit code and combined output. Injectable so the flow tests run without DXC.
DxcRunner = Callable[[ShaderTools, str, str, tuple[str, ...], str], tuple[int, str]]
# Runs the naga tool over SPIR-V files, returning one outcome per file. Injectable likewise.
NagaRunner = Callable[[ShaderTools, list[str]], list[shaderreflect.Compiled | str]]


def run_dxc(tools: ShaderTools, display_root: str, source_display: str, defines: tuple[str, ...], spv_path: str) -> tuple[int, str]:
    # cwd display_root with a relative source path, so DXC's own file:line diagnostics read as repo- or project-relative.
    define_flags = [flag for define in defines for flag in ("-D", define)]
    result = subprocess.run([tools.dxc, *DXC_FLAGS, *define_flags, source_display, "-Fo", spv_path], cwd=display_root, capture_output=True, text=True)
    return (result.returncode, result.stdout + result.stderr)


def run_naga(tools: ShaderTools, spv_paths: list[str]) -> list[shaderreflect.Compiled | str]:
    result = subprocess.run([tools.cargo, "run", "-q", "-p", "buckminster-shader-compile", "--", *spv_paths], cwd=os.path.join(tools.engine_root, "src"), capture_output=True, text=True)
    if result.returncode != 0:
        raise RuntimeError(f"buckminster-shader-compile failed (exit {result.returncode}):\n{result.stderr}")
    return shaderreflect.parse_naga_output(result.stdout, len(spv_paths))


def _read_sets(tree: ShaderTree) -> tuple[tuple[str, ...], list[shaderset.ShaderSet]]:
    def read(path: str) -> str:
        with open(path, encoding="utf-8") as handle:
            return handle.read()

    try:
        modes = shaderset.parse_modes(read(tree.modes), _display(tree, tree.modes)) if tree.modes else ()
        return (modes, [shaderset.parse_shaderset(read(path), path, _display(tree, path), modes, tree.sources) for path in tree.shadersets])
    except shaderset.ShaderSetError as error:
        raise ShaderError(str(error)) from error



def build_tree(tree: ShaderTree, tools: ShaderTools, dxc_runner: DxcRunner = run_dxc, naga_runner: NagaRunner = run_naga) -> bool:
    """Builds one tree into its owned directory; returns False when the stamp showed it current and nothing ran. Raises ShaderError on any shader failure, after reporting every DXC failure in the tree.

    A source a shader set names is compiled once per set of defines its stages give it, and emitted only as part of its sets; every other source is compiled as is and emitted as its own Shader<Stem> class."""
    modes, sets = _read_sets(tree)
    set_units = {unit for shader_set in sets for unit in shader_set.units()}
    consumed = {source for source, _ in set_units}
    standalone = tuple(source for source in tree.sources if source not in consumed)
    names = class_names(tree, standalone)
    current = stamp(tree, tools)
    stamp_path = os.path.join(tree.out_dir, STAMP_FILE)
    expected_files = [f"{name}.g.cs" for name in names.values()]
    if os.path.isfile(stamp_path) and all(os.path.isfile(os.path.join(tree.out_dir, name)) for name in expected_files):
        with open(stamp_path, encoding="utf-8") as handle:
            if handle.read().strip() == current:
                return False
    # A fresh work dir, so a deleted source's stale SPIR-V can't linger and confuse a reader.
    shutil.rmtree(tree.work_dir, ignore_errors=True)
    os.makedirs(tree.work_dir, exist_ok=True)
    units: list[shaderset.Unit] = [(source, ()) for source in standalone] + sorted(set_units, key=lambda unit: (_display(tree, unit[0]), unit[1]))

    def unit_display(unit: shaderset.Unit) -> str:
        return _display(tree, unit[0]) + (f" (with {' '.join(unit[1])})" if unit[1] else (" (with no defines)" if unit[0] in consumed else ""))

    failures: list[str] = []
    spv_paths: list[str] = []
    for index, (source, defines) in enumerate(units):
        spv_path = os.path.join(tree.work_dir, f"{index}-{os.path.splitext(os.path.basename(source))[0]}.spv")
        code, output = dxc_runner(tools, tree.display_root, _display(tree, source), defines, spv_path)
        if code != 0:
            # DXC's own file:line diagnostics don't say which defines they were compiled under, or that a set's stage compiles the whole file.
            header = f"{unit_display((source, defines))}, compiled whole for a shader set's stage: DXC failed:\n" if source in consumed else ""
            failures.append(header + (output.rstrip() or f"{unit_display((source, defines))}: DXC exited {code} with no output"))
        spv_paths.append(spv_path)
    if failures:
        raise ShaderError("\n".join(failures))
    compiled: dict[shaderset.Unit, shaderreflect.Compiled] = {}
    outcomes = naga_runner(tools, spv_paths) if spv_paths else []
    for unit, outcome in zip(units, outcomes):
        display = unit_display(unit)
        if isinstance(outcome, str):
            # DXC accepted the HLSL, so this is a gap in the DXC -> naga path rather than a plain mistake in the shader; naga sees SPIR-V, so there is no HLSL line to point at.
            failures.append(f"{display}: DXC compiled this file, but the SPIR-V -> WGSL step failed (a toolchain gap: try rephrasing the construct it names): {outcome}")
            continue
        if not outcome.entry_points:
            failures.append(f'{display}: declares no entry points; mark each one with [shader("vertex")], [shader("pixel")] or [shader("compute")]')
            continue
        compiled[unit] = outcome
    if failures:
        raise ShaderError("\n".join(failures))
    files: dict[str, str] = {}
    for source in standalone:
        files[f"{names[source]}.g.cs"] = emit_class(tree.namespace, names[source], _display(tree, source), compiled[(source, ())])
    for shader_set in sets:
        try:
            document = shaderset.build_document(shader_set, modes, compiled, lambda path: _display(tree, path))
        except shaderset.ShaderSetError as error:
            raise ShaderError(str(error)) from error
        files[f"{names[shader_set.path]}.g.cs"] = emit_set_class(tree.namespace, names[shader_set.path], _display(tree, shader_set.path), document)
    files[STAMP_FILE] = current + "\n"
    owneddir.write(tree.out_dir, files, "shadergen")
    return True
