"""Where the engine's cargo builds put their outputs: the workspace's target dir, a configured build dir (cargo's build.build-dir, which keeps intermediates out of target/), and the threaded wasm builds' dirs of their own (buildtargets.threads_cargo). The build reads these to place its builds."""

import json
import os
import subprocess

# Each kind of threaded wasm build, by the dir name its target and build dirs are named for: the staticlib the threaded web variants link, and test-all's Rust threads test cell.
THREADED = ("threads", "threads-tests")


def target_dir(repo_root: str) -> str:
    return os.path.join(repo_root, "src", "target")


def threaded_target_dir(repo_root: str, name: str) -> str:
    if name not in THREADED:
        raise ValueError(f"{name!r} isn't a threaded build cargodirs.THREADED declares")
    return os.path.join(target_dir(repo_root), name)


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


def threaded_build_dir(configured: str, name: str) -> str:
    """A threaded build's sibling of the configured build dir, suffixed with its name."""
    if name not in THREADED:
        raise ValueError(f"{name!r} isn't a threaded build cargodirs.THREADED declares")
    return configured + "-" + name
