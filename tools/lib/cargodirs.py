"""Where the engine's cargo builds put their outputs: the workspace's target dir, a build dir (cargo's build.build-dir, which keeps intermediates out of target/, as cargo resolves it), and the dirs of their own that the builds with different flags get (SEPARATE). The build reads these to place its builds, and the build guard (buildguard.py) to clear them after a crash."""

import json
import os
import subprocess
import tempfile
from typing import Any

from lib import util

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


def profile_dir(repo_root: str, profile: str) -> str:
    """A cargo profile's outputs for the host: cargo names the dev profile's dir "debug", and every other profile's after the profile."""
    return os.path.join(target_dir(repo_root), "debug" if profile == "dev" else profile)


def dev_desktop_dir(repo_root: str) -> str:
    """The dev build's desktop native libraries: the cdylib cargo builds, and what build-rust stages beside it (wgpu-native, the license notices). src/NativeDesktop.props names the same dir as its default."""
    return profile_dir(repo_root, "dev")


def dev_wasm_dir(repo_root: str) -> str:
    """The dev build's default web archive, and its license notices. src/WasmLink.props names the same dir as its default."""
    return os.path.join(target_dir(repo_root), "wasm32-unknown-emscripten", "debug")


def release_wasm_dir(repo_root: str) -> str:
    """The release web variants' archive, the same crates in the release profile, and its license notices."""
    return os.path.join(target_dir(repo_root), "wasm32-unknown-emscripten", "release")


def threads_wasm_dir(repo_root: str) -> str:
    """The threaded web variants' archive, release only since threads need AOT and AOT needs release, and its license notices. src/WasmLink.props names the same dir as a threaded build's default."""
    return os.path.join(separate_target_dir(repo_root, "threads"), "wasm32-unknown-emscripten", "release")


def ios_simulator_dir(repo_root: str) -> str:
    """The dev build's native half of an iOS Simulator app: the library C# loads, the launcher, and what is staged beside them (wgpu-native, the license notices)."""
    return os.path.join(target_dir(repo_root), "aarch64-apple-ios-sim", "debug")


def android_dir(repo_root: str, triple: str) -> str:
    """The dev build's native half of an Android app for `triple`, in a dir of its own, since the app takes every library in it: the library C# loads, and what is staged beside it (wgpu-native, the license notices)."""
    return os.path.join(target_dir(repo_root), triple, "android-app")


def separate_target_dir(repo_root: str, name: str) -> str:
    if name not in SEPARATE:
        raise ValueError(f"{name!r} isn't a build cargodirs.SEPARATE declares")
    return os.path.join(target_dir(repo_root), name)


# The cargo profile an export builds with (src/Cargo.toml).
EXPORT_PROFILE = "export"


def export_dir(repo_root: str, triple: str, threads: bool) -> str:
    """Where an export build (buildtargets.export_cargo) puts a triple's native library and what is staged beside it (wgpu-native, the license notices), which an export's publish points src/NativeDesktop.props or src/WasmLink.props at."""
    return os.path.join(separate_target_dir(repo_root, "export-threads" if threads else "export"), triple, EXPORT_PROFILE)


def android_export_dir(repo_root: str, triple: str) -> str:
    """An export's native half of an Android app for `triple`, in a dir of its own as android_dir's is."""
    return os.path.join(export_dir(repo_root, triple, threads=False), "android-app")


def remap_flags(workspace: str, target_dir: str, build_dir: str | None, cargo_home: str, rust_src: str, patched_trees: list[str]) -> list[str]:
    """rustc's path remaps for an export build (buildtargets.export_cargo), so no build-machine path reaches a shipped binary or its debug file.

    The workspace maps to nothing, so its crates' paths read as cargo already hands them to rustc, relative to it, and the debug info's compile dir is empty. Everything else maps to an absolute-shaped prefix: the export's target dir to /target and its build dir to /build (build scripts' generated sources), crates.io and git dependencies under cargo's home to /cargo/registry/... and /cargo/git/..., the patched crates' trees (patched_trees, the dirs holding them, patchedcrates.trees_dirs) to /cargo/patched/..., and a rebuilt std (rust-src, for the threaded web export) to /rust/.... Absolute-shaped on purpose: the engine's log records tell the engine's own files by their relative paths (src/core/rust/logging.rs), so anything else remapped to a relative path would read as the engine's. rustc applies the last remap that matches, so the target dir, which lies inside the workspace, comes after it. The prebuilt std already reads /rustc/<hash>/."""
    remaps = [(workspace, ""), (target_dir, "/target"), *([(build_dir, "/build")] if build_dir is not None else []), (cargo_home, "/cargo"), (rust_src, "/rust"), *[(trees, "/cargo/patched") for trees in patched_trees]]
    return [f"--remap-path-prefix={os.path.normpath(source)}={replacement}" for source, replacement in remaps]


def workspace_root(repo_root: str) -> str:
    """The cargo workspace's root, which cargo's {workspace-root} template names."""
    return os.path.join(repo_root, "src")


class CargoDirsError(Exception):
    """cargo's dirs for the workspace can't be used: the message says why."""


class MetadataError(CargoDirsError):
    """cargo couldn't report the workspace's dirs (a broken or half-edited Cargo.toml, a bad build.build-dir): its own message."""


class TargetDirError(CargoDirsError):
    """cargo puts the workspace's outputs somewhere other than src/target, where the tooling stages, publishes and recovers them."""


def cargo_home(env: dict[str, str]) -> str:
    """Where cargo keeps its registry, git checkouts and config under `env`, as cargo resolves it."""
    return env.get("CARGO_HOME") or os.path.join(os.path.expanduser("~"), ".cargo")


def _metadata(repo_root: str, cargo: str, env: dict[str, str], manifest: str | None) -> dict[str, Any]:
    """`cargo metadata`'s report for the workspace at `manifest` or, when None, the engine's: its packages, and its target and build dirs (target_directory, build_directory, every build.build-dir template expanded). Always run from the engine's workspace root, since cargo reads its config from its working dir; --no-deps --offline, so nothing is resolved or fetched. Kept apart from notices.cargo_metadata, which resolves the dependency graph online on purpose."""
    command = [cargo, "metadata", "--format-version", "1", "--no-deps", "--offline", *(["--manifest-path", manifest] if manifest is not None else [])]
    result = subprocess.run(command, cwd=workspace_root(repo_root), env=env, capture_output=True, text=True)
    if result.returncode != 0:
        raise MetadataError(f"`{' '.join(command)}` failed (exit {result.returncode}): {result.stderr.strip()}")
    return json.loads(result.stdout)


def _dirs(report: dict[str, Any]) -> tuple[str, str]:
    """A metadata report's target and build dirs, normalized ({workspace-root} gives a doubled separator)."""
    return os.path.normpath(report["target_directory"]), os.path.normpath(report["build_directory"])


def resolve_build_dir(repo_root: str, cargo: str, env: dict[str, str]) -> str | None:
    """The workspace's cargo build dir as cargo resolves it under `env`, or None when it is the target dir (no build.build-dir configured). Raises MetadataError when cargo can't say, and TargetDirError when cargo's target dir isn't src/target."""
    target, built = _dirs(_metadata(repo_root, cargo, env, None))
    # Real paths: cargo reports the physical one, and the checkout may be reached through a symlink.
    if os.path.normcase(os.path.realpath(target)) != os.path.normcase(os.path.realpath(target_dir(repo_root))):
        raise TargetDirError(f"cargo puts this workspace's outputs in {target} (CARGO_TARGET_DIR or build.target-dir), but the tooling builds, stages and recovers them in {target_dir(repo_root)}; unset it for this workspace")
    return None if os.path.normcase(built) == os.path.normcase(target) else built


def probe_build_dirs(repo_root: str, cargo: str, env: dict[str, str]) -> tuple[str, str]:
    """The build dirs cargo's config for this workspace (`env`, and the config files cargo finds from src/) gives two throwaway workspaces whose paths differ only in their last component. Equal means the config doesn't give each workspace a dir of its own: a literal path, or a template that climbs out of the workspace. Raises MetadataError when cargo can't say.

    The throwaway workspaces live inside the engine's (in src/target), so they see the same config files whether cargo looks for them from its working dir, as it does, or from the manifest's."""
    os.makedirs(target_dir(repo_root), exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="build-dir-probe-", dir=target_dir(repo_root)) as scratch:
        dirs: list[str] = []
        for name in ("ws1", "ws2"):
            manifest = os.path.join(scratch, "a", name, "Cargo.toml")
            os.makedirs(os.path.dirname(manifest))
            with open(manifest, "w", encoding="utf-8") as handle:
                handle.write("[workspace]\n")
            dirs.append(_dirs(_metadata(repo_root, cargo, env, manifest))[1])
    return dirs[0], dirs[1]


# Where trybuild (the compile tests of the crates that dev-depend on it) builds each such crate's test cases, as a cargo workspace of its own: <the engine's target dir>/tests/trybuild/<package name>/.
TRYBUILD_DIR = ("tests", "trybuild")


def trybuild_build_dirs(repo_root: str, cargo: str, env: dict[str, str]) -> list[str]:
    """The build dirs cargo gives trybuild's workspaces under `env` that lie outside the engine's target dir (under {workspace-path-hash}, each its own; with no build dir configured, none), sorted. Cargo names a build dir by the manifest's path alone, so each is asked of the manifest trybuild left there, or, where there is none that cargo can read (a crash may have zeroed it), of a bare `[workspace]` one written in its place: never over a good one, which a test run may be using. Raises MetadataError when cargo can't say."""
    report = _metadata(repo_root, cargo, env, None)
    names = sorted(package["name"] for package in report["packages"] if any(dependency["name"] == "trybuild" for dependency in package["dependencies"]))
    dirs: list[str] = []
    for name in names:
        workspace = os.path.join(target_dir(repo_root), *TRYBUILD_DIR, name)
        os.makedirs(workspace, exist_ok=True)
        manifest = os.path.join(workspace, "Cargo.toml")
        try:
            report = _metadata(repo_root, cargo, env, manifest)
        except MetadataError:
            with open(manifest, "w", encoding="utf-8") as handle:
                handle.write("[workspace]\n")
            report = _metadata(repo_root, cargo, env, manifest)
        built = _dirs(report)[1]
        if not util.is_under(built, target_dir(repo_root)):
            dirs.append(built)
    return sorted(set(dirs))


def separate_build_dir(build_dir: str, name: str) -> str:
    """A separate build's sibling of the workspace's build dir (build_dir()), suffixed with its name, which the build hands cargo as its build dir."""
    if name not in SEPARATE:
        raise ValueError(f"{name!r} isn't a build cargodirs.SEPARATE declares")
    return build_dir + "-" + name


def export_build_dir(build_dir: str, threads: bool) -> str:
    """An export build's own build dir (buildtargets.export_cargo): the workspace's build dir's (resolve_build_dir) export sibling."""
    return separate_build_dir(build_dir, "export-threads" if threads else "export")
