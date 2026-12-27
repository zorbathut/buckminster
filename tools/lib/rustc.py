"""Questions for the pinned Rust toolchain's rustc: its sysroot and its host triple, which the license notices, the export's path remap and its debug-info split all need."""

import os
import subprocess

from lib import util


class RustcError(Exception):
    """The pinned rustc failed to answer; the message has what it printed."""


def run(cargo: str, args: list[str]) -> str:
    """The output of the rustc that `cargo` builds the engine with: its sibling, run where the workspace's rust-toolchain.toml pins it."""
    rustc = os.path.join(os.path.dirname(cargo), "rustc" + (".exe" if cargo.lower().endswith(".exe") else ""))
    result = subprocess.run([rustc, *args], cwd=os.path.join(util.repo_root(), "src"), capture_output=True, text=True)
    if result.returncode != 0:
        raise RustcError(f"`{rustc} {' '.join(args)}` failed:\n{result.stderr}")
    return result.stdout


def sysroot(cargo: str) -> str:
    return run(cargo, ["--print", "sysroot"]).strip()


def host_triple(cargo: str) -> str:
    """The triple a desktop build targets: the pinned toolchain's host."""
    output = run(cargo, ["-vV"])
    for line in output.splitlines():
        if line.startswith("host: "):
            return line.removeprefix("host: ").strip()
    raise RustcError(f"rustc -vV named no host triple:\n{output}")


def pinned_channel(repo: str) -> str:
    """src/rust-toolchain.toml's pinned channel, which rustup names the toolchain's directory after."""
    path = os.path.join(repo, "src", "rust-toolchain.toml")
    with open(path, encoding="utf-8") as handle:
        for line in handle:
            key, _, value = line.partition("=")
            if key.strip() == "channel":
                return value.strip().strip('"')
    raise RuntimeError(f"{path} names no channel")
