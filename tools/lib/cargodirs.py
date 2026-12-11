"""Where the engine's cargo builds put their outputs: the workspace's target dir, a configured build dir (cargo's build.build-dir, which keeps intermediates out of target/), and the dirs of their own that the builds with different flags get (SEPARATE). The build reads these to place its builds, and the build guard (buildguard.py) to clear them after a crash."""

import dataclasses
import json
import os
import subprocess

# Each kind of threaded wasm build, by the dir name its target and build dirs are named for: the staticlib the threaded web variants link, and test-all's Rust threads test cell (buildtargets.threads_cargo).
THREADED = ("threads", "threads-tests")
# Each kind of export build (buildtargets.export_cargo): the release-profile native libraries every export target builds, and the threaded web export's staticlib, whose std is rebuilt with atomics as THREADED's is.
EXPORT = ("export", "export-threads")
# The instrumented native build `./tool.bat coverage` measures (buildtargets.coverage_cargo).
COVERAGE = "coverage"
# Every build that gets target and build dirs of its own, because its flags (which cargo fingerprints) differ from the default build's, so sharing dirs would rebuild each from scratch whenever the other ran.
SEPARATE = THREADED + EXPORT + (COVERAGE,)


def target_dir(repo_root: str) -> str:
    return os.path.join(repo_root, "src", "target")


def dev_desktop_dir(repo_root: str) -> str:
    """The dev build's desktop native libraries: the cdylib cargo builds, and what build-rust stages beside it (wgpu-native, the license notices). src/NativeLibraries.props names the same dir as its default."""
    return os.path.join(target_dir(repo_root), "debug")


def dev_wasm_dir(repo_root: str) -> str:
    """The dev build's default web archive, and its license notices. src/WasmLink.props names the same dir as its default."""
    return os.path.join(target_dir(repo_root), "wasm32-unknown-emscripten", "debug")


def separate_target_dir(repo_root: str, name: str) -> str:
    if name not in SEPARATE:
        raise ValueError(f"{name!r} isn't a build cargodirs.SEPARATE declares")
    return os.path.join(target_dir(repo_root), name)


# The cargo profile an export builds with (src/Cargo.toml).
EXPORT_PROFILE = "export"


def export_dir(repo_root: str, triple: str, threads: bool) -> str:
    """Where an export build (buildtargets.export_cargo) puts a triple's native library and what is staged beside it (wgpu-native, the license notices), which an export's publish points src/NativeLibraries.props or src/WasmLink.props at."""
    return os.path.join(separate_target_dir(repo_root, "export-threads" if threads else "export"), triple, EXPORT_PROFILE)


def remap_flags(workspace: str, target_dir: str, build_dir: str | None, cargo_home: str, rust_src: str) -> list[str]:
    """rustc's path remaps for an export build (buildtargets.export_cargo), so no build-machine path reaches a shipped binary or its debug file.

    The workspace maps to nothing, so its crates' paths read as cargo already hands them to rustc, relative to it, and the debug info's compile dir is empty. Everything else maps to an absolute-shaped prefix: the export's target dir to /target and its build dir to /build (build scripts' generated sources), crates.io and git dependencies under cargo's home to /cargo/registry/... and /cargo/git/..., and a rebuilt std (rust-src, for the threaded web export) to /rust/.... Absolute-shaped on purpose: the engine's log records tell the engine's own files by their relative paths (src/core/rust/logging.rs), so anything else remapped to a relative path would read as the engine's. rustc applies the last remap that matches, so the target dir, which lies inside the workspace, comes after it. The prebuilt std already reads /rustc/<hash>/."""
    remaps = [(workspace, ""), (target_dir, "/target"), *([(build_dir, "/build")] if build_dir is not None else []), (cargo_home, "/cargo"), (rust_src, "/rust")]
    return [f"--remap-path-prefix={os.path.normpath(source)}={replacement}" for source, replacement in remaps]


def workspace_root(repo_root: str) -> str:
    """The cargo workspace's root, which cargo's {workspace-root} template names."""
    return os.path.join(repo_root, "src")


def configured_build_dir(repo_root: str, cargo: str, env: dict[str, str]) -> str | None:
    """The workspace's build.build-dir as its config writes it, templates unexpanded (cargo expands them itself, so a threaded build's sibling can be passed back as written), or None when none is configured (intermediates then stay in the target dir)."""
    env = dict(env)
    # `cargo config` is unstable; stable cargo takes -Z under RUSTC_BOOTSTRAP.
    env["RUSTC_BOOTSTRAP"] = "1"
    command = [cargo, "-Zunstable-options", "config", "get", "build.build-dir", "--format", "json-value"]
    result = subprocess.run(command, cwd=os.path.join(repo_root, "src"), env=env, capture_output=True, text=True)
    if result.returncode != 0:
        if "is not set" in result.stderr:
            return None
        raise RuntimeError(f"`{' '.join(command)}` failed (exit {result.returncode}): {result.stderr.strip()}")
    configured = json.loads(result.stdout)
    if not isinstance(configured, str):
        raise RuntimeError(f"cargo reported build.build-dir as {configured!r}, not a path")
    return configured.rstrip("/\\")


class TemplateError(Exception):
    """A configured build dir whose path this tooling can't work out."""


def cargo_home(env: dict[str, str]) -> str:
    """Where cargo keeps its registry, git checkouts and config under `env`, as cargo resolves it."""
    return env.get("CARGO_HOME") or os.path.join(os.path.expanduser("~"), ".cargo")


def expand_build_dir(repo_root: str, configured: str, env: dict[str, str]) -> str:
    """The path a configured build dir names, its templates expanded as cargo expands them. Raises TemplateError for a relative path (relative to a config file this can't name) or a template this doesn't compute ({workspace-path-hash})."""
    expanded = configured.replace("{workspace-root}", workspace_root(repo_root)).replace("{cargo-cache-home}", cargo_home(env))
    if "{" in expanded:
        raise TemplateError(f"cargo's build.build-dir, {configured}, uses a template the tooling can't expand")
    if not os.path.isabs(expanded):
        raise TemplateError(f"cargo's build.build-dir, {configured}, is relative to the config file that sets it, which the tooling can't tell")
    return expanded


def separate_build_dir(configured: str, name: str) -> str:
    """A separate build's sibling of the configured build dir, suffixed with its name."""
    if name not in SEPARATE:
        raise ValueError(f"{name!r} isn't a build cargodirs.SEPARATE declares")
    return configured + "-" + name


@dataclasses.dataclass(frozen=True)
class BuildDir:
    """A build dir as written for CARGO_BUILD_BUILD_DIR (templates unexpanded) and as the path it names."""

    written: str
    expanded: str


def export_build_dir(repo_root: str, configured: str, env: dict[str, str], threads: bool) -> BuildDir:
    """An export build's own build dir (buildtargets.export_cargo): the configured build dir's export sibling."""
    written = separate_build_dir(configured, "export-threads" if threads else "export")
    return BuildDir(written=written, expanded=expand_build_dir(repo_root, written, env))
