"""SCons target definitions, invoked from the SConstruct shim; all build logic lives here, typed. cargo and MSBuild remain the fine-grained inner build systems; SCons owns the coarse meta-DAG."""

import os
import shutil
import subprocess

from lib import emdawnwebgpu
from lib import ffigen
from lib import projectgen
from lib import sconsfacade
from lib import shadergen
from lib import toolchains
from lib import util
from lib import wasmnative
from lib import webgpubindings


def _tool_env(var: str) -> str:
    value = os.environ.get(var)
    if value is None:
        # No fallback to PATH cargo/dotnet: that would silently bypass the rustup/global.json pins.
        raise RuntimeError(f"{var} is not set -- run builds via ./tool.bat build, which resolves and pins the toolchains")
    return value


def _run_in(cwd: str, command: list[str]) -> int:
    print("Executing: " + " ".join(command))
    return subprocess.run(command, cwd=cwd).returncode


# The bindings staleness gate, auto-healing where check.py's twin errors: build is where mutation is expected, so a stale stamp regenerates in place when bindgen is available (the diff wants committing) and prints instructions otherwise.
def _check_webgpu_bindings() -> int:
    if webgpubindings.stamp_current():
        return 0
    print("webgpu-sys bindings are stale (vendored headers, generation flags, or generated files changed); regenerating.")
    bindgen = webgpubindings.bindgen_path()
    if bindgen is None:
        print(webgpubindings.missing_bindgen_message())
        return 1
    return webgpubindings.regenerate(bindgen, _tool_env("BUCKMINSTER_CARGO"))


def _build_rust() -> int:
    # cwd src/: walk-up discovery of the workspace, Cargo.lock and rust-toolchain.toml starts at the cwd.
    #
    # Not --workspace: default-members excludes ffi-dump to keep its feature out of the shipped cdylib (src/Cargo.toml). host-desktop is the explicit -p because it is the desktop executor (host-as-executor): its cdylib, lib name "buckminster", is what C# loads.
    code = _run_in(os.path.join(util.repo_root(), "src"), [_tool_env("BUCKMINSTER_CARGO"), "build", "-p", "buckminster-host-desktop"])
    if code != 0:
        return code
    _stage_wgpu_native()
    # Link the webgpu-sys and rll test binaries without running them: linking against wgpu-native's import library is exactly what the build-only Windows CI job exists to catch.
    code = _run_in(os.path.join(util.repo_root(), "src"), [_tool_env("BUCKMINSTER_CARGO"), "test", "--no-run", "-p", "buckminster-webgpu-sys"])
    if code != 0:
        return code
    return _run_in(os.path.join(util.repo_root(), "src"), [_tool_env("BUCKMINSTER_CARGO"), "test", "--no-run", "-p", "buckminster-rll"])


# Copies the provisioned wgpu-native shared library beside the cdylib in target/debug, where Buckminster.Core.csproj picks the pair up. Here rather than in webgpu-sys's build script, which can't name target/: cargo gives build scripts only OUT_DIR, and under a configured build.build-dir that lives outside the target dir entirely.
def _stage_wgpu_native() -> None:
    lib_dir = os.path.join(toolchains.find_wgpu_native(), "lib")
    file = util.platformswitch(linux="libwgpu_native.so", windows="wgpu_native.dll", mac="libwgpu_native.dylib")
    source = os.path.join(lib_dir, file)
    dest = os.path.join(util.repo_root(), "src", "target", "debug", file)
    with open(source, "rb") as handle:
        source_bytes = handle.read()
    # A no-op rerun must not rewrite a library a running process has loaded (a sharing violation on windows), nor churn downstream timestamps.
    if os.path.exists(dest):
        with open(dest, "rb") as handle:
            if handle.read() == source_bytes:
                return
    shutil.copy2(source, dest)


def _build_rust_wasm() -> int:
    # A per-invocation crate-type override: listing staticlib in wasm-root's Cargo.toml would make native builds attempt it too (an archive needs no linker). The wasm hosts link this archive via NativeFileReference (src/WasmHost.props).
    code = _run_in(os.path.join(util.repo_root(), "src"), [_tool_env("BUCKMINSTER_CARGO"), "rustc", "-p", "buckminster-wasm-root", "--target", "wasm32-unknown-emscripten", "--crate-type", "staticlib"])
    if code != 0:
        return code
    # Copy to the DllImport-matching name; the lib prefix is not stripped in that match (docs/wasm-toolchain.md). The rename also hides the root-crate difference: on wasm the archive is built from wasm-root (core, input and windowing; the wasm hosts have no Rust half), on desktop the cdylib from host-desktop, and C# sees one library name either way.
    out_dir = os.path.join(util.repo_root(), "src", "target", "wasm32-unknown-emscripten", "debug")
    shutil.copy2(os.path.join(out_dir, "libbuckminster_wasm_root.a"), os.path.join(out_dir, "buckminster.a"))
    return 0


# The web WebGPU provider, staged where src/WasmLink.props links it (module doc in emdawnwebgpu.py). Fast when nothing changed: the stamp decides.
def _build_emdawnwebgpu() -> int:
    try:
        emdawnwebgpu.stage(
            _tool_env("BUCKMINSTER_EMDAWNWEBGPU"),
            os.path.join(util.repo_root(), "src", "webgpu-sys", "vendor", "webgpu.h"),
            os.path.join(util.repo_root(), "src", "target", "emdawnwebgpu"),
            toolchains.emsdk_env(_tool_env("BUCKMINSTER_DOTNET")),
        )
    except emdawnwebgpu.StageError as error:
        print(f"Error: {error}")
        return 1
    return 0


_WASM_HOST_DIRS = [os.path.join("src", "test-wasm", "cs")]


# The m2n staleness check, self-healing (module doc in wasmnative.py). for-build pairs only: `dotnet build` cannot refresh a for-publish binary, so those would false-alarm; test-all's publish step owns them.
def _check_and_heal_m2n() -> int:
    hosts = [os.path.join(util.repo_root(), host) for host in _WASM_HOST_DIRS]
    for attempt in range(2):
        pairs = [pair for host in hosts for pair in wasmnative.find_checkable_pairs(host, "build")]
        if not pairs:
            # Zero pairs means the paths drifted (TFM bump, config change), not that all is fine; silent-green is exactly the rot this check exists to prevent. the test host links at build (WasmBuildNative), so it has a for-build pair after every build.
            print("Error: the m2n staleness check found no checkable for-build pairs under the wasm hosts; the obj layout has drifted and the check needs updating (tools/lib/wasmnative.py)")
            return 1
        stale = [(pair, problems) for pair in pairs if (problems := wasmnative.find_problems(pair))]
        if not stale:
            return 0
        for pair, problems in stale:
            print(f"m2n staleness detected -- {wasmnative.describe_stale(pair, problems)}")
        if attempt == 1:
            print("Error: m2n staleness survived a forced full relink; this is not incremental staleness, it is a real bug")
            return 1
        wasmnative.delete_wasm_obj_dirs([host for host in hosts if any(pair.startswith(host) for pair, _ in stale)])
        code = _run_in(util.repo_root(), [_tool_env("BUCKMINSTER_DOTNET"), "build", "Buckminster.slnx"])
        if code != 0:
            return code
    return 1


# FFI codegen: dump the macro-registered metadata (the dump bin enables the ffi-dump feature in its own resolution universe), then emit C# into the gitignored Generated/ dirs ffigen owns, regenerated every build.
def _build_codegen() -> int:
    src = os.path.join(util.repo_root(), "src")
    dump_path = os.path.join(src, "target", "ffi-dump.json")
    code = _run_in(src, [_tool_env("BUCKMINSTER_CARGO"), "run", "-p", "buckminster-ffi-dump", "--", dump_path])
    if code != 0:
        return code
    return ffigen.generate(dump_path, util.repo_root())


def _build_dotnet() -> int:
    code = _run_in(util.repo_root(), [_tool_env("BUCKMINSTER_DOTNET"), "build", "Buckminster.slnx"])
    if code != 0:
        return code
    return _check_and_heal_m2n()


def _shader_tools() -> shadergen.ShaderTools:
    return shadergen.ShaderTools(cargo=_tool_env("BUCKMINSTER_CARGO"), dxc=_tool_env("BUCKMINSTER_DXC"), engine_root=util.repo_root())


# The engine's shader trees (src/*/tests/hlsl), each compiled into its C# project's Generated.Shaders/ before dotnet builds it. Phony, and fast when nothing changed: each tree's stamp decides.
def _build_shaders() -> int:
    tools = _shader_tools()
    for tree in shadergen.discover_engine(util.repo_root()):
        try:
            shadergen.build_tree(tree, tools)
        except shadergen.ShaderError as error:
            print(f"Error: {error}")
            return 1
    return 0


# The engine's own projects (demo/*): generate each one's glue and build its solution, which builds its library, tests and executor against the engine projects build-dotnet just built.
def _build_projects() -> int:
    for project_dir in projectgen.discover(util.repo_root()):
        try:
            projectgen.build(project_dir, util.repo_root(), _tool_env("BUCKMINSTER_DOTNET"), _shader_tools())
        except (projectgen.ProjectError, projectgen.ProjectBuildError, shadergen.ShaderError) as error:
            print(f"Error: {error}")
            return 1
    return 0


def define() -> None:
    webgpu_bindings = sconsfacade.phony("check-webgpu-bindings", _check_webgpu_bindings)
    rust = sconsfacade.phony("build-rust", _build_rust)
    rust_wasm = sconsfacade.phony("build-rust-wasm", _build_rust_wasm)
    web_provider = sconsfacade.phony("build-emdawnwebgpu", _build_emdawnwebgpu)
    codegen = sconsfacade.phony("build-codegen", _build_codegen)
    shaders = sconsfacade.phony("build-shaders", _build_shaders)
    dotnet = sconsfacade.phony("build-dotnet", _build_dotnet)
    projects = sconsfacade.phony("build-projects", _build_projects)
    # dotnet consumes the native library, the wasm staticlib and the codegen output, so all three must run first (alias-member order is no ordering contract, especially under -j). codegen-after-rust only keeps the dump's cargo run off build-rust's target-dir lock. The bindings gate runs before rust so cargo compiles the regenerated bindings.
    sconsfacade.depends(rust, webgpu_bindings)
    sconsfacade.depends(codegen, rust)
    sconsfacade.depends(dotnet, rust)
    sconsfacade.depends(dotnet, rust_wasm)
    sconsfacade.depends(dotnet, web_provider)
    sconsfacade.depends(dotnet, codegen)
    # The shader classes are C# the dotnet build compiles. After rust only to keep the naga tool's cargo run off build-rust's target-dir lock, as codegen does.
    sconsfacade.depends(shaders, rust)
    sconsfacade.depends(dotnet, shaders)
    # Projects build against the engine's built assemblies and native library; their own dotnet build re-evaluates the engine projects, which are then up to date.
    sconsfacade.depends(projects, dotnet)
    sconsfacade.default(sconsfacade.group("build", [webgpu_bindings, rust, rust_wasm, web_provider, codegen, shaders, dotnet, projects]))
