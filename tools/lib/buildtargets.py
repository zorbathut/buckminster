"""SCons target definitions, invoked from the SConstruct shim; all build logic lives here, typed. cargo and MSBuild remain the fine-grained inner build systems; SCons owns the coarse meta-DAG."""

import json
import os
import shutil
import subprocess

from lib import emdawnwebgpu
from lib import ffigen
from lib import notices
from lib import projectgen
from lib import sconsfacade
from lib import shadergen
from lib import toolchains
from lib import util
from lib import wasmnative
from lib import webgpubindings
from lib import webvariant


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
    code = _write_native_notices(notices.DESKTOP_ROOT, None, notices.desktop_native_notices_path())
    if code != 0:
        return code
    # Link the webgpu-sys and rll test binaries without running them: linking against wgpu-native's import library is what a Windows build alone has to catch, before any test runs.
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
    return _write_native_notices(notices.WEB_ROOT, notices.WEB_TRIPLE, notices.web_native_notices_path())


# The engine's native half of the license notices (tools/lib/notices.py), written beside the library it describes once that library built: the desktop one for the host triple, with the wgpu-native beside it, the web one with what Emscripten and emdawnwebgpu compile in. A dependency whose license can't be identified fails the build here.
def _write_native_notices(root: str, triple: str | None, path: str) -> int:
    cargo = _tool_env("BUCKMINSTER_CARGO")
    try:
        if triple is None:
            triple = notices.host_triple(cargo)
            artifacts = [toolchains.wgpu_native_notices(triple)]
        else:
            artifacts = [toolchains.emscripten_notices(_tool_env("BUCKMINSTER_DOTNET")), toolchains.emdawnwebgpu_notices(_tool_env("BUCKMINSTER_EMDAWNWEBGPU"))]
        notices.write_if_changed(path, notices.native_notices(cargo, root, triple, artifacts).text)
    except notices.NoticesError as error:
        print(f"Error: {error}")
        return 1
    return 0


# The threaded web variants' Rust staticlib (tools/lib/webvariant.py): the same crate built for shared memory, whose archive keeps the DllImport-matching name in a dir of its own, where src/WasmLink.props links it for a threaded build.
def _build_rust_wasm_threads() -> int:
    env, args = threads_cargo(dict(os.environ), _tool_env("BUCKMINSTER_CARGO"), "threads", [])
    command = [_tool_env("BUCKMINSTER_CARGO"), "rustc", "-p", "buckminster-wasm-root", "--target", "wasm32-unknown-emscripten", "--crate-type", "staticlib", *args]
    print("Executing: RUSTC_BOOTSTRAP=1 RUSTFLAGS='" + env["RUSTFLAGS"] + "' " + " ".join(command))
    code = subprocess.run(command, cwd=os.path.join(util.repo_root(), "src"), env=env).returncode
    if code != 0:
        return code
    out_dir = os.path.join(threads_target_dir("threads"), "wasm32-unknown-emscripten", "debug")
    shutil.copy2(os.path.join(out_dir, "libbuckminster_wasm_root.a"), os.path.join(out_dir, "buckminster.a"))
    return 0


# The cargo setup of a threaded wasm build: Rust ships only a prebuilt std without atomics, so std is rebuilt (-Zbuild-std, which stable rustc allows under RUSTC_BOOTSTRAP; WAITING.md) with the shared-memory features. Each kind of build gets target and build dirs named for it, since a std built with atomics can't mix with the default build's artifacts, and the Rust threads test cell (tools/test-all.py) links with flags of its own, which cargo fingerprints, so sharing dirs with the staticlib would rebuild each from scratch whenever the other ran. Returns the environment and the extra cargo arguments.
def threads_cargo(env: dict[str, str], cargo: str, dir_name: str, link_args: list[str]) -> tuple[dict[str, str], list[str]]:
    env = dict(env)
    env["RUSTC_BOOTSTRAP"] = "1"
    build_dir = _threads_build_dir(env, cargo, dir_name)
    if build_dir is not None:
        env["CARGO_BUILD_BUILD_DIR"] = build_dir
    # Replaces any configured rustflags for these builds; the workspace configures none.
    env["RUSTFLAGS"] = " ".join(["-C target-feature=+atomics,+bulk-memory,+mutable-globals", *(f"-C link-arg={arg}" for arg in link_args)])
    return env, ["-Zbuild-std=std,panic_unwind", "--target-dir", threads_target_dir(dir_name)]


def threads_target_dir(dir_name: str) -> str:
    return os.path.join(util.repo_root(), "src", "target", dir_name)


# A configured cargo build dir (build.build-dir, which keeps intermediates out of target/) would be shared with the default build, and the threaded build's flags invalidate the host artifacts there, so each build recompiled the other's proc-macros. A threaded build gets a sibling of it instead, suffixed with its dir name; with none configured, its own target dir already holds its intermediates apart.
def _threads_build_dir(env: dict[str, str], cargo: str, dir_name: str) -> str | None:
    command = [cargo, "-Zunstable-options", "config", "get", "build.build-dir", "--format", "json-value"]
    result = subprocess.run(command, cwd=os.path.join(util.repo_root(), "src"), env=env, capture_output=True, text=True)
    if result.returncode != 0:
        if "is not set" in result.stderr:
            return None
        raise RuntimeError(f"`{' '.join(command)}` failed (exit {result.returncode}): {result.stderr.strip()}")
    configured = json.loads(result.stdout)
    if not isinstance(configured, str):
        raise RuntimeError(f"cargo reported build.build-dir as {configured!r}, not a path")
    return configured.rstrip("/\\") + "-" + dir_name


# The web WebGPU provider, staged where src/WasmLink.props links it (module doc in emdawnwebgpu.py), plain for the default build and compiled for shared memory for the threaded variants. Fast when nothing changed: the stamp decides.
def _stage_emdawnwebgpu(dir_name: str, threads: bool) -> int:
    try:
        emdawnwebgpu.stage(
            _tool_env("BUCKMINSTER_EMDAWNWEBGPU"),
            os.path.join(util.repo_root(), "src", "webgpu-sys", "vendor", "webgpu.h"),
            os.path.join(util.repo_root(), "src", "target", dir_name),
            toolchains.emsdk_env(_tool_env("BUCKMINSTER_DOTNET")),
            threads,
        )
    except emdawnwebgpu.StageError as error:
        print(f"Error: {error}")
        return 1
    return 0


def _build_emdawnwebgpu() -> int:
    return _stage_emdawnwebgpu("emdawnwebgpu", threads=False)


def _build_emdawnwebgpu_threads() -> int:
    return _stage_emdawnwebgpu("emdawnwebgpu-threads", threads=True)


_WASM_HOST_DIRS = [os.path.join("src", "test-wasm", "cs")]


# The m2n staleness check, self-healing (module doc in wasmnative.py). for-build pairs only: `dotnet build` cannot refresh a for-publish binary, so those would false-alarm; test-all's publish step owns them.
def _check_and_heal_m2n() -> int:
    # The build links only the default web variant; the others link at publish, where wasmnative.publish checks them.
    obj_roots = [webvariant.DEFAULT.obj_root(os.path.join(util.repo_root(), host)) for host in _WASM_HOST_DIRS]
    for attempt in range(2):
        pairs = [pair for obj_root in obj_roots for pair in wasmnative.find_checkable_pairs(obj_root, "build")]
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
        wasmnative.delete_wasm_obj_dirs([obj_root for obj_root in obj_roots if any(pair.startswith(obj_root) for pair, _ in stale)])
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
    # The threaded web variants' archives, outside the default build: only a threaded publish links them, and webvariant.WebVariant.scons_targets is how the tools that publish one ask for them.
    rust_wasm_threads = sconsfacade.phony("build-rust-wasm-threads", _build_rust_wasm_threads)
    sconsfacade.phony("build-emdawnwebgpu-threads", _build_emdawnwebgpu_threads)
    codegen = sconsfacade.phony("build-codegen", _build_codegen)
    shaders = sconsfacade.phony("build-shaders", _build_shaders)
    dotnet = sconsfacade.phony("build-dotnet", _build_dotnet)
    projects = sconsfacade.phony("build-projects", _build_projects)
    # dotnet consumes the native library, the wasm staticlib and the codegen output, so all three must run first (alias-member order is no ordering contract, especially under -j). codegen-after-rust only keeps the dump's cargo run off build-rust's target-dir lock. The bindings gate runs before rust so cargo compiles the regenerated bindings.
    sconsfacade.depends(rust, webgpu_bindings)
    sconsfacade.depends(codegen, rust)
    # Both cargo runs of the Rust staticlibs lock the same workspace (Cargo.lock), so one after the other.
    sconsfacade.depends(rust_wasm_threads, rust_wasm)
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
