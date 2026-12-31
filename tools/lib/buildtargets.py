"""SCons target definitions, invoked from the SConstruct shim; all build logic lives here, typed. cargo and MSBuild remain the fine-grained inner build systems; SCons owns the coarse meta-DAG."""

import dataclasses
import enum
import hashlib
import os
import shutil
import subprocess
from typing import Callable
from typing import Mapping

from lib import androidprocessor
from lib import buildtype
from lib import cargodirs
from lib import emdawnwebgpu
from lib import featuregen
from lib import ffigen
from lib import linuxlibraries
from lib import matrix
from lib import notices
from lib import pathleaks
from lib import projectgen
from lib import provision
from lib import rustc
from lib import sconsfacade
from lib import shadergen
from lib import timing
from lib import toolchains
from lib import util
from lib import vocabulary
from lib import wasmnative
from lib import webgpubindings
from lib import webvariant


def _tool_env(var: str) -> str:
    return _tool_env_in(os.environ, var)


# _tool_env for a build run outside scons, in the environment the tool hands scons (toolchains.tool_env).
def _tool_env_in(env: Mapping[str, str], var: str) -> str:
    value = env.get(var)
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


def cargo_desktop_cdylib(cargo: str, args: list[str]) -> list[str]:
    """The cargo command that builds the desktop executor's cdylib, the native library C# loads, with cargo's `args` (a profile, a target, a target dir). A per-invocation crate-type override, as build-rust-wasm's staticlib is, because host-desktop's Cargo.toml lists only rlib: buckminster-ffi-dump links the crate with its ffi-dump feature on, and a cdylib listed there would be built for it too, under the same unhashed file name as this one, relinking the library on every tool run."""
    return [cargo, "rustc", "-p", "buckminster-host-desktop", "--lib", "--crate-type", "cdylib", *args]


# The desktop native library for one build type (buildtype.BuildType.native_target), in its cargo profile and dir.
def _build_rust(build_type: buildtype.BuildType) -> int:
    # cwd src/: walk-up discovery of the workspace, Cargo.lock and rust-toolchain.toml starts at the cwd.
    #
    # Not --workspace: default-members excludes ffi-dump to keep its feature out of the shipped cdylib (src/Cargo.toml). host-desktop is the explicit -p because it is the desktop executor (host-as-executor): its cdylib, lib name "buckminster", is what C# loads.
    code = _run_in(os.path.join(util.repo_root(), "src"), cargo_desktop_cdylib(_tool_env("BUCKMINSTER_CARGO"), ["--profile", build_type.cargo_profile]))
    if code != 0:
        return code
    out_dir = build_type.native_dir(util.repo_root())
    _stage_wgpu_native(out_dir)
    return _write_native_notices((notices.DESKTOP_ROOT,), None, None, notices.native_notices_path(out_dir), os.environ)


# The native half of an iOS Simulator app (tools/lib/iosapp.py assembles the app): the library C# loads, under the name it loads it by, the launcher, and wgpu-native.
def _build_rust_ios_simulator() -> int:
    if matrix.Platform.current() is not matrix.Platform.MACOS:
        print("Error: only a Mac links for the iOS Simulator")
        return 1
    cargo = _tool_env("BUCKMINSTER_CARGO")
    src = os.path.join(util.repo_root(), "src")
    target = ["--target", notices.IOS_SIMULATOR_TRIPLE]
    for command in ([cargo, "rustc", "-p", notices.IOS_ROOT, "--lib", "--crate-type", "cdylib", *target], [cargo, "build", "-p", notices.IOS_LAUNCHER, *target]):
        code = _run_in(src, command)
        if code != 0:
            return code
    out_dir = cargodirs.ios_simulator_dir(util.repo_root())
    shutil.copy2(os.path.join(out_dir, "libbuckminster_host_ios.dylib"), os.path.join(out_dir, "libbuckminster.dylib"))
    shutil.copy2(os.path.join(toolchains.find_wgpu_native_ios_simulator(), "lib", "libwgpu_native.dylib"), out_dir)
    return _write_native_notices((notices.IOS_ROOT, notices.IOS_LAUNCHER), notices.IOS_SIMULATOR_TRIPLE, None, notices.native_notices_path(out_dir), os.environ)


# The native half of an Android app (tools/lib/androidapp.py packages it), in a dir of its own that the app takes whole.
def _build_rust_android(processor: androidprocessor.Processor) -> int:
    env = {**os.environ, **processor.cargo_env(_tool_env("BUCKMINSTER_ANDROID_NDK"))}
    command = [_tool_env("BUCKMINSTER_CARGO"), "rustc", *_ANDROID_CDYLIB, "--target", processor.triple]
    print("Executing: " + " ".join(command))
    code = subprocess.run(command, cwd=os.path.join(util.repo_root(), "src"), env=env).returncode
    if code != 0:
        return code
    return _stage_android(processor, os.path.join(cargodirs.target_dir(util.repo_root()), processor.triple, "debug"), cargodirs.android_dir(util.repo_root(), processor.triple), None, os.environ)


_ANDROID_CDYLIB = ["-p", notices.ANDROID_ROOT, "--lib", "--crate-type", "cdylib"]


# Puts what an Android app takes of the native half into `out_dir`: the library cargo left in `built`, under the name C# loads it by, wgpu-native, and the license notices for the packages `features` names (None: every one).
def _stage_android(processor: androidprocessor.Processor, built: str, out_dir: str, features: list[str] | None, env: Mapping[str, str]) -> int:
    os.makedirs(out_dir, exist_ok=True)
    shutil.copy2(os.path.join(built, "libbuckminster_host_android.so"), os.path.join(out_dir, "libbuckminster.so"))
    shutil.copy2(os.path.join(toolchains.find_wgpu_native_android(processor), "lib", "libwgpu_native.so"), out_dir)
    return _write_native_notices((notices.ANDROID_ROOT,), processor.triple, features, notices.native_notices_path(out_dir), env)


# Links the webgpu-sys and rll test binaries without running them: linking against wgpu-native's import library is what a Windows build alone has to catch, before any test runs. In the full build only, since no executable needs the test binaries.
def _link_rust_tests() -> int:
    code = _run_in(os.path.join(util.repo_root(), "src"), [_tool_env("BUCKMINSTER_CARGO"), "test", "--no-run", "-p", "buckminster-webgpu-sys"])
    if code != 0:
        return code
    return _run_in(os.path.join(util.repo_root(), "src"), [_tool_env("BUCKMINSTER_CARGO"), "test", "--no-run", "-p", "buckminster-rll"])


# Copies the provisioned wgpu-native shared library beside the cdylib in `dest_dir`, where every desktop executable picks the pair up (src/NativeDesktop.props). Here rather than in webgpu-sys's build script, which can't name target/: cargo gives build scripts only OUT_DIR, and under a configured build.build-dir that lives outside the target dir entirely.
def _stage_wgpu_native(dest_dir: str) -> None:
    lib_dir = os.path.join(toolchains.find_wgpu_native(), "lib")
    os.makedirs(dest_dir, exist_ok=True)
    file = util.platformswitch(linux="libwgpu_native.so", windows="wgpu_native.dll", mac="libwgpu_native.dylib")
    source = os.path.join(lib_dir, file)
    dest = os.path.join(dest_dir, file)
    with open(source, "rb") as handle:
        source_bytes = handle.read()
    # A no-op rerun must not rewrite a library a running process has loaded (a sharing violation on windows), nor churn downstream timestamps.
    if os.path.exists(dest):
        with open(dest, "rb") as handle:
            if handle.read() == source_bytes:
                return
    shutil.copy2(source, dest)


# The web archive in the dev profile (the default web variant and the wasm test host) or the release profile (the release variants).
def _build_rust_wasm(release: bool) -> int:
    # A per-invocation crate-type override: listing staticlib in wasm-root's Cargo.toml would make native builds attempt it too (an archive needs no linker). The wasm hosts link this archive via NativeFileReference (src/WasmHost.props).
    code = _run_in(os.path.join(util.repo_root(), "src"), [_tool_env("BUCKMINSTER_CARGO"), "rustc", "-p", "buckminster-wasm-root", "--target", "wasm32-unknown-emscripten", "--crate-type", "staticlib", *(["--profile", "release"] if release else [])])
    if code != 0:
        return code
    # Copy to the DllImport-matching name; the lib prefix is not stripped in that match (docs/wasm-toolchain.md). The rename also hides the root-crate difference: on wasm the archive is built from wasm-root, on desktop the cdylib from host-desktop, and C# sees one library name either way.
    out_dir = cargodirs.release_wasm_dir(util.repo_root()) if release else cargodirs.dev_wasm_dir(util.repo_root())
    shutil.copy2(os.path.join(out_dir, "libbuckminster_wasm_root.a"), os.path.join(out_dir, "buckminster.a"))
    return _write_native_notices((notices.WEB_ROOT,), notices.WEB_TRIPLE, None, notices.native_notices_path(out_dir), os.environ)


# The engine's native half of the license notices (tools/lib/notices.py), written beside the library it describes once that library built: the desktop one for the host triple, with the wgpu-native beside it, the iOS Simulator's alike, the web one with what Emscripten and emdawnwebgpu compile in. A dependency whose license can't be identified fails the build here.
def _write_native_notices(roots: tuple[str, ...], triple: str | None, features: list[str] | None, path: str, env: Mapping[str, str]) -> int:
    cargo = _tool_env_in(env, "BUCKMINSTER_CARGO")
    try:
        if triple is None:
            triple = rustc.host_triple(cargo)
            artifacts = [toolchains.wgpu_native_notices(triple)]
        elif triple == notices.IOS_SIMULATOR_TRIPLE or triple in notices.ANDROID_TRIPLES:
            artifacts = [notices.wgpu_native_component(toolchains.wgpu_native_artifact().version, triple)]
        elif triple == notices.WEB_TRIPLE:
            artifacts = [toolchains.emscripten_notices(_tool_env_in(env, "BUCKMINSTER_DOTNET")), toolchains.emdawnwebgpu_notices(_tool_env_in(env, "BUCKMINSTER_EMDAWNWEBGPU"))]
        else:
            raise RuntimeError(f"no prebuilt artifacts are declared for {triple}")
        notices.write_if_changed(path, notices.native_notices(cargo, roots, triple, features, artifacts).text)
    except (notices.NoticesError, rustc.RustcError) as error:
        print(f"Error: {error}")
        return 1
    return 0


# The threaded web variants' Rust staticlib (tools/lib/webvariant.py): the same crate built for shared memory, whose archive keeps the DllImport-matching name in a dir of its own, where src/WasmLink.props links it for a threaded build.
def _build_rust_wasm_threads_release() -> int:
    try:
        env, args = threads_cargo(dict(os.environ), _tool_env("BUCKMINSTER_CARGO"), "threads", [])
    except cargodirs.CargoDirsError as error:
        print(f"Error: {error}")
        return 1
    command = [_tool_env("BUCKMINSTER_CARGO"), "rustc", "-p", "buckminster-wasm-root", "--target", "wasm32-unknown-emscripten", "--crate-type", "staticlib", "--profile", "release", *args]
    print("Executing: RUSTC_BOOTSTRAP=1 RUSTFLAGS='" + env["RUSTFLAGS"] + "' " + " ".join(command))
    code = subprocess.run(command, cwd=os.path.join(util.repo_root(), "src"), env=env).returncode
    if code != 0:
        return code
    out_dir = cargodirs.threads_wasm_dir(util.repo_root())
    shutil.copy2(os.path.join(out_dir, "libbuckminster_wasm_root.a"), os.path.join(out_dir, "buckminster.a"))
    return _write_native_notices((notices.WEB_ROOT,), notices.WEB_TRIPLE, None, notices.native_notices_path(out_dir), os.environ)


# The cargo setup of a threaded wasm build: Rust ships only a prebuilt std without atomics, so std is rebuilt (-Zbuild-std, which stable rustc allows under RUSTC_BOOTSTRAP; WAITING.md) with the shared-memory features. Each kind of build (cargodirs.THREADED) gets target and build dirs named for it, since a std built with atomics can't mix with the default build's artifacts, and the Rust threads test cell (tools/test-all.py) links with flags of its own, which cargo fingerprints, so sharing dirs with the staticlib would rebuild each from scratch whenever the other ran. Returns the environment and the extra cargo arguments.
def threads_cargo(env: dict[str, str], cargo: str, dir_name: str, link_args: list[str]) -> tuple[dict[str, str], list[str]]:
    env = dict(env)
    env["RUSTC_BOOTSTRAP"] = "1"
    # A build dir (build.build-dir) would be shared with the default build, and the threaded build's flags invalidate the host artifacts there, so each build recompiled the other's proc-macros. A threaded build gets a sibling of it instead; with none configured, its own target dir already holds its intermediates apart.
    build_dir = cargodirs.resolve_build_dir(util.repo_root(), cargo, env)
    if build_dir is not None:
        env["CARGO_BUILD_BUILD_DIR"] = cargodirs.separate_build_dir(build_dir, dir_name)
    # Replaces any configured rustflags for these builds; the workspace configures none.
    env["RUSTFLAGS"] = " ".join([*_THREADS_RUSTFLAGS, *(f"-C link-arg={arg}" for arg in link_args)])
    return env, [_THREADS_BUILD_STD, "--target-dir", cargodirs.separate_target_dir(util.repo_root(), dir_name)]


_THREADS_RUSTFLAGS = ("-C", "target-feature=+atomics,+bulk-memory,+mutable-globals")
_THREADS_BUILD_STD = "-Zbuild-std=std,panic_unwind"
# The cargo setup of an export build (tools/lib/export.py) for `triple`: the export profile, in target and build dirs of its own (cargodirs.EXPORT), since the path remap is a rustflag and cargo refingerprints every crate on it; the remap itself (pathleaks.remap_flags); on Linux the GNU build-id the export's record and debug file pair the library by; on Windows `linker`, buckminster-export-link (src/export-link), which links with lld-link so the PDB names no machine path, and its environment; `link_flags`, what else the target's link takes (desktop_link); on wasm no debug info, which the link drops anyway; no build-machine rpath (BUCKMINSTER_EXPORT); and for the threaded web export a std rebuilt with atomics, as threads_cargo's. The flags go in CARGO_ENCODED_RUSTFLAGS, which splits on a separator no path holds, so a home with a space in it remaps whole. Returns the environment, the extra cargo arguments, and the directory cargo writes the outputs to.
def export_cargo(env: dict[str, str], cargo: str, triple: str, threads: bool, linker: str | None, link_flags: list[str]) -> tuple[dict[str, str], list[str], str]:
    env = dict(env)
    dir_name = "export-threads" if threads else "export"
    target_dir = cargodirs.separate_target_dir(util.repo_root(), dir_name)
    build_dir = cargodirs.resolve_build_dir(util.repo_root(), cargo, env)
    if build_dir is not None:
        build_dir = cargodirs.export_build_dir(build_dir, threads)
        env["CARGO_BUILD_BUILD_DIR"] = build_dir
    sysroot = rustc.sysroot(cargo)
    roots = pathleaks.machine_roots(util.repo_root(), provision.main_checkout(util.repo_root()), sysroot, build_dir, env)
    flags = pathleaks.remap_flags(roots, target_dir)
    args = ["--profile", cargodirs.EXPORT_PROFILE, "--target", triple, "--target-dir", target_dir]
    if threads:
        env["RUSTC_BOOTSTRAP"] = "1"
        flags += _THREADS_RUSTFLAGS
        args.append(_THREADS_BUILD_STD)
    if "-linux-" in triple:
        flags += ["-C", "link-arg=-Wl,--build-id"]
    flags += link_flags
    if linker is not None:
        flags += ["-C", f"linker={linker}", "-C", "linker-flavor=lld-link"]
        env.update(pathleaks.link_env(roots, rustc.host_triple(cargo)))
    if triple == notices.WEB_TRIPLE:
        env["CARGO_PROFILE_EXPORT_DEBUG"] = "false"
    # The build scripts' switch for what only a shipped library must leave out (src/host-desktop/build.rs).
    env["BUCKMINSTER_EXPORT"] = "1"
    # Replaces any configured rustflags for these builds; the workspace configures none.
    env.pop("RUSTFLAGS", None)
    env["CARGO_ENCODED_RUSTFLAGS"] = "\x1f".join(flags)
    return env, args, cargodirs.export_dir(util.repo_root(), triple, threads)


# The Windows export's linker (src/export-link), once built for the host (`cargo build --release -p buckminster-export-link`), copied into the export's target dir under its content's hash, so a changed linker changes the rustflags naming it and relinks: cargo doesn't fingerprint a linker's bytes. Returns the copy.
def _stage_export_linker() -> str:
    name = "buckminster-export-link" + util.platformswitch(linux="", windows=".exe", mac="")
    built = os.path.join(cargodirs.target_dir(util.repo_root()), "release", name)
    with open(built, "rb") as handle:
        digest = hashlib.sha256(handle.read()).hexdigest()[:16]
    stem, extension = os.path.splitext(name)
    copy = os.path.join(cargodirs.separate_target_dir(util.repo_root(), "export"), "export-link", f"{stem}-{digest}{extension}")
    if not os.path.isfile(copy):
        os.makedirs(os.path.dirname(copy), exist_ok=True)
        shutil.copy2(built, copy + ".partial")
        os.replace(copy + ".partial", copy)
    return copy


def desktop_link(triple: str, tool_env: Mapping[str, str]) -> tuple[dict[str, str], list[str]]:
    """What the link of a desktop export's native library for `triple` takes besides what every export's does: cargo's environment, and rustflags. On Linux they point it at the pinned system libraries (tools/lib/linuxlibraries.py), so that a game runs on systems older than this machine."""
    if not triple.endswith("-unknown-linux-gnu"):
        return dict(tool_env), []
    return linuxlibraries.cargo_env(tool_env, _tool_env_in(tool_env, "BUCKMINSTER_LINUX_PKGCONFIG")), linuxlibraries.rustflags(_tool_env_in(tool_env, "BUCKMINSTER_LINUX_SYSROOT"))


def _run_encoded_cargo(command: list[str], env: dict[str, str]) -> int:
    print("Executing: CARGO_ENCODED_RUSTFLAGS='" + env["CARGO_ENCODED_RUSTFLAGS"].replace("\x1f", " ") + "' " + " ".join(command))
    return subprocess.run(command, cwd=os.path.join(util.repo_root(), "src"), env=env).returncode


# An export's desktop native libraries, for the host's triple (nothing is cross-compiled): the cdylib in the export profile, linking the Rust of the packages `features` names (tools/lib/linkset.py), with wgpu-native and the license notices for that link staged beside it as build-rust stages the dev build's, where an export's publish points src/NativeDesktop.props. Another link set's earlier build in the same dirs is no hazard: cargo relinks the library whenever the features change.
def _build_rust_export(features: list[str], tool_env: Mapping[str, str]) -> int:
    cargo = _tool_env_in(tool_env, "BUCKMINSTER_CARGO")
    try:
        triple = rustc.host_triple(cargo)
    except rustc.RustcError as error:
        print(f"Error: {error}")
        return 1
    linker = None
    if triple.endswith("-windows-msvc"):
        code = _run_in(os.path.join(util.repo_root(), "src"), [cargo, "build", "--release", "-p", "buckminster-export-link"])
        if code != 0:
            return code
        linker = _stage_export_linker()
    try:
        linking_env, link_flags = desktop_link(triple, tool_env)
        env, args, out_dir = export_cargo(linking_env, cargo, triple, threads=False, linker=linker, link_flags=link_flags)
    except cargodirs.CargoDirsError as error:
        print(f"Error: {error}")
        return 1
    code = _run_encoded_cargo(cargo_desktop_cdylib(cargo, [*args, *_link_set_args(features)]), env)
    if code != 0:
        return code
    _stage_wgpu_native(out_dir)
    return _write_native_notices((notices.DESKTOP_ROOT,), None, features, notices.native_notices_path(out_dir), tool_env)


# The cargo arguments that link only the Rust of the packages `features` names, in place of the executor roots' default, every package (tools/lib/linkset.py).
def _link_set_args(features: list[str]) -> list[str]:
    return ["--no-default-features", "--features", ",".join(features)]


# An export's web archive, plain or threaded: build-rust-wasm's and build-rust-wasm-threads-release's in the export profile, linking the Rust of the packages `features` names, with the license notices for that link beside it.
def _build_rust_wasm_export(threads: bool, features: list[str], tool_env: Mapping[str, str]) -> int:
    cargo = _tool_env_in(tool_env, "BUCKMINSTER_CARGO")
    try:
        env, args, out_dir = export_cargo(dict(tool_env), cargo, notices.WEB_TRIPLE, threads, linker=None, link_flags=[])
    except cargodirs.CargoDirsError as error:
        print(f"Error: {error}")
        return 1
    code = _run_encoded_cargo([cargo, "rustc", "-p", "buckminster-wasm-root", "--crate-type", "staticlib", *args, *_link_set_args(features)], env)
    if code != 0:
        return code
    shutil.copy2(os.path.join(out_dir, "libbuckminster_wasm_root.a"), os.path.join(out_dir, "buckminster.a"))
    return _write_native_notices((notices.WEB_ROOT,), notices.WEB_TRIPLE, features, notices.native_notices_path(out_dir), tool_env)


# An export's native half of an Android app, build-rust-android's in the export profile, linking the Rust of the packages `features` names.
def _build_rust_android_export(processor: androidprocessor.Processor, features: list[str], tool_env: Mapping[str, str]) -> int:
    cargo = _tool_env_in(tool_env, "BUCKMINSTER_CARGO")
    try:
        env, args, built = export_cargo({**tool_env, **processor.cargo_env(_tool_env_in(tool_env, "BUCKMINSTER_ANDROID_NDK"))}, cargo, processor.triple, threads=False, linker=None, link_flags=[])
    except cargodirs.CargoDirsError as error:
        print(f"Error: {error}")
        return 1
    code = _run_encoded_cargo([cargo, "rustc", *_ANDROID_CDYLIB, *args, *_link_set_args(features)], env)
    if code != 0:
        return code
    return _stage_android(processor, built, cargodirs.android_export_dir(util.repo_root(), processor.triple), features, tool_env)


# An export's own native library, one function for each kind of target, linking the Rust of the packages `features` names, built in `tool_env`, the environment the tool hands scons (toolchains.tool_env): built by the export itself once it knows its project's packages, rather than as a scons target, which takes no project. Run after executable_targets with BuildKind.EXPORT, whose bindings gate it consumes. Each build is a span (lib/timing.py), as a scons target's is.
def export_native_desktop(features: list[str], tool_env: Mapping[str, str]) -> int:
    with timing.span("build-rust-export") as timed:
        code = _build_rust_export(features, tool_env)
        timed.ok = code == 0
    return code


def export_native_web(variant: webvariant.WebVariant, features: list[str], tool_env: Mapping[str, str]) -> int:
    with timing.span("build-rust-wasm-export-threads" if variant.threads else "build-rust-wasm-export") as timed:
        code = _build_rust_wasm_export(variant.threads, features, tool_env)
        timed.ok = code == 0
    return code


def export_native_android(processor: androidprocessor.Processor, features: list[str], tool_env: Mapping[str, str]) -> int:
    with timing.span(f"build-rust-android-export-{processor.arch}") as timed:
        code = _build_rust_android_export(processor, features, tool_env)
        timed.ok = code == 0
    return code


# The cargo setup of the coverage build (tools/lib/coverage.py) for the host's `triple`: instrumented for LLVM's source-based coverage, in target and build dirs of its own (cargodirs.COVERAGE), since the flag is a rustflag cargo fingerprints. The explicit --target keeps the rustflags off build scripts and proc-macros, which would otherwise be instrumented and drop profiles into crate dirs at build time. Returns the environment, the extra cargo arguments, and the directory cargo writes the outputs to.
def coverage_cargo(env: dict[str, str], cargo: str, triple: str) -> tuple[dict[str, str], list[str], str]:
    env = dict(env)
    target_dir = cargodirs.separate_target_dir(util.repo_root(), cargodirs.COVERAGE)
    build_dir = cargodirs.resolve_build_dir(util.repo_root(), cargo, env)
    if build_dir is not None:
        env["CARGO_BUILD_BUILD_DIR"] = cargodirs.separate_build_dir(build_dir, cargodirs.COVERAGE)
    # Replaces any configured rustflags for these builds; the workspace configures none.
    env.pop("RUSTFLAGS", None)
    env["CARGO_ENCODED_RUSTFLAGS"] = "\x1f".join(["-C", "instrument-coverage"])
    return env, ["--target", triple, "--target-dir", target_dir], os.path.join(target_dir, triple, "debug")


# The coverage build's desktop native libraries: build-rust's cdylib, instrumented, with wgpu-native and the license notices staged beside it as build-rust stages the dev build's, where the coverage lane points src/NativeDesktop.props.
def _build_rust_coverage() -> int:
    cargo = _tool_env("BUCKMINSTER_CARGO")
    try:
        triple = rustc.host_triple(cargo)
        env, args, out_dir = coverage_cargo(dict(os.environ), cargo, triple)
    except (rustc.RustcError, cargodirs.CargoDirsError) as error:
        print(f"Error: {error}")
        return 1
    code = _run_encoded_cargo(cargo_desktop_cdylib(cargo, args), env)
    if code != 0:
        return code
    _stage_wgpu_native(out_dir)
    return _write_native_notices((notices.DESKTOP_ROOT,), None, None, notices.native_notices_path(out_dir), os.environ)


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


# FFI codegen: dump the macro-registered metadata (the dump bin enables the ffi-dump feature in its own resolution universe), then emit C# into the gitignored Generated/ dirs ffigen owns, regenerated every build. The experimental features' constants and NoWarn glue (tools/lib/featuregen.py) come first, since the bindings name the constants.
def _build_codegen() -> int:
    src = os.path.join(util.repo_root(), "src")
    # A package.xml the declarations refuse (a feature record past its grace window, say) is the author's to fix: its message, not a traceback.
    try:
        declared = {name: package.features for name, package in projectgen.load_packages(util.repo_root()).items()}
    except projectgen.ProjectError as error:
        print(f"Error: {error}")
        return 1
    featuregen.generate(util.repo_root())
    # The dump binary loads wgpu-native, which Windows finds only beside the executable (src/ffi-dump/build.rs): the dev build's output dir, where build-rust stages it too.
    _stage_wgpu_native(cargodirs.dev_desktop_dir(util.repo_root()))
    dump_path = os.path.join(src, "target", "ffi-dump.json")
    code = _run_in(src, [_tool_env("BUCKMINSTER_CARGO"), "run", "-p", "buckminster-ffi-dump", "--", dump_path])
    if code != 0:
        return code
    return ffigen.generate(dump_path, util.repo_root(), declared)


# The build-time tool every Buckminster project's build runs to hide the experimental API it didn't opt into (src/RefFilter.targets), by a path the generated glue names, so it's built ahead of any project build rather than referenced by one.
def _build_ref_filter() -> int:
    return _run_in(util.repo_root(), [_tool_env("BUCKMINSTER_DOTNET"), "build", os.path.join("src", "ref-filter", "cs", "Buckminster.RefFilter.csproj"), "-p:BuckminsterRefFilterTool=true"])


def _build_dotnet() -> int:
    code = _run_in(util.repo_root(), [_tool_env("BUCKMINSTER_DOTNET"), "build", "Buckminster.slnx"])
    if code != 0:
        return code
    return _check_and_heal_m2n()


def _shader_tools() -> shadergen.ShaderTools:
    return shadergen.ShaderTools(cargo=_tool_env("BUCKMINSTER_CARGO"), dxc=_tool_env("BUCKMINSTER_DXC"), engine_root=util.repo_root())


# Shader trees, each compiled into its C# project's Generated.Shaders/ before dotnet builds it. Phony, and fast when nothing changed: each tree's stamp decides.
def _build_shader_trees(trees: list[shadergen.ShaderTree]) -> int:
    tools = _shader_tools()
    for tree in trees:
        try:
            shadergen.build_tree(tree, tools)
        except shadergen.ShaderError as error:
            print(f"Error: {error}")
            return 1
    return 0


# The engine libraries' shader trees (src/*/hlsl), which every build of those libraries needs, an executable's included.
def _build_shaders_engine() -> int:
    try:
        trees = shadergen.discover_engine_libraries(util.repo_root())
    except shadergen.ShaderError as error:
        print(f"Error: {error}")
        return 1
    return _build_shader_trees(trees)


# The engine tests' shader trees (src/*/tests/hlsl).
def _build_shaders() -> int:
    return _build_shader_trees(shadergen.discover_engine_tests(util.repo_root()))


# The engine's own projects (demo/*, src/test-projects/*): generate each one's glue and build its solution, which builds its library, tests and executor against the engine projects build-dotnet just built.
def _build_projects() -> int:
    for project_dir in projectgen.discover(util.repo_root()):
        try:
            projectgen.build(project_dir, util.repo_root(), _tool_env("BUCKMINSTER_DOTNET"), _shader_tools())
        except (projectgen.ProjectError, projectgen.ProjectBuildError, shadergen.ShaderError) as error:
            print(f"Error: {error}")
            return 1
    return 0


class BuildKind(enum.Enum):
    """Which build of an executable: the dev build that run, serve and the tests use (whatever its web variant), or a release export."""

    DEV = "dev"
    EXPORT = "export"


_BINDINGS_GATE = "check-webgpu-bindings"


# What every build of the engine's assemblies needs, an executable's or not: the FFI bindings and the engine libraries' shader classes they compile.
ENGINE_LIBRARY_TARGETS = ["build-codegen", "build-shaders-engine"]

# What every build of a Buckminster project needs beyond ENGINE_LIBRARY_TARGETS: the reference filter its glue runs.
_PROJECT_TARGETS = ["build-ref-filter"]


def desktop_targets(build_type: buildtype.BuildType) -> list[str]:
    """Every scons target a dev desktop executable of `build_type` needs: ENGINE_LIBRARY_TARGETS, the project build's own (the reference filter) and its native library."""
    return [*ENGINE_LIBRARY_TARGETS, *_PROJECT_TARGETS, build_type.native_target]


# Every scons target an iOS Simulator app needs.
IOS_SIMULATOR_TARGETS = [*ENGINE_LIBRARY_TARGETS, *_PROJECT_TARGETS, "build-rust-ios-simulator"]
# And what the engine's C# suite there (src/test-ios) does, which compiles the test shaders' classes too.
IOS_TEST_HOST_TARGETS = [*IOS_SIMULATOR_TARGETS, "build-shaders"]


def android_targets(processor: androidprocessor.Processor) -> list[str]:
    """Every scons target an Android app for `processor` needs."""
    return [*ENGINE_LIBRARY_TARGETS, *_PROJECT_TARGETS, processor.native_target]


def executable_targets(variant: webvariant.WebVariant | None, kind: BuildKind) -> list[str]:
    """Every scons target one engine executable's build needs, for the web `variant` or (None) the desktop: what a command building one asks scons for, in place of the full build.
    - ENGINE_LIBRARY_TARGETS, and the project build's own (the reference filter), since the engine's executables are projects' (the wasm test host aside, which builds the tool for nothing).
    - The native code the executable links or ships: in a dev build, the variant's for the web; in an export, only the bindings gate and the web WebGPU provider, since the export builds its own library afterwards for its project's packages (export_native_desktop, export_native_web, export_native_android)."""
    if variant is None:
        return desktop_targets(buildtype.DEFAULT) if kind is BuildKind.DEV else [*ENGINE_LIBRARY_TARGETS, *_PROJECT_TARGETS, _BINDINGS_GATE]
    return [*ENGINE_LIBRARY_TARGETS, *_PROJECT_TARGETS, *(variant.native_targets if kind is BuildKind.DEV else [_BINDINGS_GATE, *variant.export_provider_targets])]


# The full build's targets no project's executable needs (executable_targets): the engine's test binaries, its whole solution with its tests, the test shaders, and every engine project. buildtargets_test holds every target of the full build to being needed by an executable or listed here.
WHOLE_TREE_ONLY = frozenset({"link-rust-tests", "build-shaders", "build-dotnet", "build-projects"})


@dataclasses.dataclass(frozen=True)
class BuildTarget:
    name: str
    # What it builds, as `./tool.bat build --help` lists it.
    description: str
    action: Callable[[], int]
    # Whether its cargo run compiles webgpu-sys, and so consumes the bindings gate's output, the sources it regenerates.
    compiles_webgpu_sys: bool


def _native_build_types() -> list[list[buildtype.BuildType]]:
    """The build types other than the default, grouped by the native library they share (one per cargo profile), in the vocabulary's order."""
    groups: dict[str, list[buildtype.BuildType]] = {}
    for build_type in buildtype.BuildType:
        if build_type is not buildtype.DEFAULT:
            groups.setdefault(build_type.native_target, []).append(build_type)
    return list(groups.values())


# Every scons target but the default group (BUILD_GROUP); define() makes each one, and `./tool.bat build --help` lists them.
TARGETS = (
    BuildTarget(_BINDINGS_GATE, "regenerate the webgpu-sys bindings when their inputs changed", _check_webgpu_bindings, compiles_webgpu_sys=False),
    BuildTarget("build-rust", "the engine's native library", lambda: _build_rust(buildtype.DEFAULT), compiles_webgpu_sys=True),
    # The other build types' native libraries (`./tool.bat run --configuration`), outside the default build.
    *(BuildTarget(types[0].native_target, f"the engine's native library in the {types[0].cargo_profile} profile, for --configuration {' and '.join(build_type.value for build_type in types)}", lambda build_type=types[0]: _build_rust(build_type), compiles_webgpu_sys=True) for types in _native_build_types()),
    BuildTarget("link-rust-tests", "the engine's Rust test binaries", _link_rust_tests, compiles_webgpu_sys=True),
    BuildTarget("build-rust-wasm", "the engine's wasm static library", lambda: _build_rust_wasm(release=False), compiles_webgpu_sys=True),
    # The release web variants' archives, outside the default build: only a release publish links them (webvariant.WebVariant.native_targets).
    BuildTarget("build-rust-wasm-release", "the engine's wasm static library in the release profile, which the release web variants link", lambda: _build_rust_wasm(release=True), compiles_webgpu_sys=True),
    BuildTarget("build-emdawnwebgpu", "the web WebGPU provider", _build_emdawnwebgpu, compiles_webgpu_sys=False),
    BuildTarget("build-rust-wasm-threads-release", "the wasm static library for shared memory in the release profile, which the threaded web variants link", _build_rust_wasm_threads_release, compiles_webgpu_sys=True),
    BuildTarget("build-emdawnwebgpu-threads", "the web WebGPU provider for shared memory", _build_emdawnwebgpu_threads, compiles_webgpu_sys=False),
    # Outside the default build, since only a Mac builds it.
    BuildTarget("build-rust-ios-simulator", "the engine's native library and the launcher of an iOS Simulator app", _build_rust_ios_simulator, compiles_webgpu_sys=True),
    # Outside the default build, since only a machine with the Android tools builds them.
    *(BuildTarget(processor.native_target, f"the engine's native library of an Android app on {processor.abi}", lambda processor=processor: _build_rust_android(processor), compiles_webgpu_sys=True) for processor in androidprocessor.ALL),
    # The coverage build's instrumented native library (tools/lib/coverage.py), outside the default build: only `./tool.bat coverage` asks for it.
    BuildTarget("build-rust-coverage", "the instrumented native library coverage measures", _build_rust_coverage, compiles_webgpu_sys=True),
    BuildTarget("build-codegen", "the generated C# bindings", _build_codegen, compiles_webgpu_sys=True),
    BuildTarget("build-shaders-engine", "the engine libraries' shader classes", _build_shaders_engine, compiles_webgpu_sys=False),
    BuildTarget("build-shaders", "the engine tests' shader classes", _build_shaders, compiles_webgpu_sys=False),
    BuildTarget("build-ref-filter", "the reference filter a project's build runs", _build_ref_filter, compiles_webgpu_sys=False),
    BuildTarget("build-dotnet", "the engine's C# solution", _build_dotnet, compiles_webgpu_sys=False),
    BuildTarget("build-projects", "the engine's projects (demo/*, src/test-projects/*)", _build_projects, compiles_webgpu_sys=False),
)
# What a bare scons builds: the whole tree, but none of the targets only a variant, an export or coverage asks for.
BUILD_GROUP = "build"


def target_entries(host: matrix.Host) -> list[vocabulary.Entry[str]]:
    """The scons targets, the default group first; every one builds on every host."""
    return [vocabulary.Entry(BUILD_GROUP, BUILD_GROUP)] + [vocabulary.Entry(target.name, target.name) for target in TARGETS]


def define() -> None:
    nodes = {target.name: sconsfacade.phony(target.name, target.action) for target in TARGETS}
    # Edges here mean "consumes the output of": scons runs one target at a time and cargo waits on its own lock, so targets that merely share cargo need no edge.
    for target in TARGETS:
        if target.compiles_webgpu_sys:
            sconsfacade.depends(nodes[target.name], nodes[_BINDINGS_GATE])
    # dotnet consumes the native library, the wasm staticlib, the web provider, the codegen output and the shader classes, so all must run first (alias-member order is no ordering contract).
    for prerequisite in ["build-rust", "build-rust-wasm", "build-emdawnwebgpu", "build-codegen", "build-shaders-engine", "build-shaders"]:
        sconsfacade.depends(nodes["build-dotnet"], nodes[prerequisite])
    # Projects build against the engine's built assemblies and native library; their own dotnet build re-evaluates the engine projects, which are then up to date.
    sconsfacade.depends(nodes["build-projects"], nodes["build-dotnet"])
    # The tool builds under src/Directory.Build.targets, which imports the codegen's NoWarn glue; projects run it.
    sconsfacade.depends(nodes["build-ref-filter"], nodes["build-codegen"])
    sconsfacade.depends(nodes["build-projects"], nodes["build-ref-filter"])
    sconsfacade.default(sconsfacade.group(BUILD_GROUP, [nodes[name] for name in (_BINDINGS_GATE, "build-rust", "link-rust-tests", "build-rust-wasm", "build-emdawnwebgpu", "build-codegen", "build-shaders-engine", "build-shaders", "build-ref-filter", "build-dotnet", "build-projects")]))
