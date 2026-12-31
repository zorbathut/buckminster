"""CI's caches (.github/workflows/ci.yml), defined here once: what each holds (paths_of) and what its key hashes (sources_of), so a key changes exactly when a restored cache could be stale. The install root and rustup's pinned toolchain are keyed by the pins and the code that provisions them, cargo's registry by the lockfile, NuGet's package cache by the MSBuild files that reference packages; every key but DXC's also carries the runner image's version, since a hosted runner's preinstalled SDK decides some of what lands in them (on Windows the wasm workload installs into it)."""

import hashlib
import os

from lib import androidsdk
from lib import dxc
from lib import provision
from lib import rustc
from lib import softvulkan
from lib import util

NAMES = ("tools", "dxc", "cargo", "nuget")
_DXC_SOURCES = ["tools/lib/dxc.py"]


def _builds_dxc() -> bool:
    """Whether this platform builds DXC from source: it is then a cache of its own, keyed by its pin and recipe alone, so an edit to another tool's pin, or a new runner image, doesn't cost the build again; a downloaded one is part of the install root's."""
    return isinstance(dxc.DXC.assets.get(provision.platform_key()), provision.SourceBuild)


def sources_of(name: str, repo: str) -> list[str]:
    """The repo-relative files cache `name`'s key hashes."""
    if name == "tools":
        return ["global.json", "src/rust-toolchain.toml", "src/webgpu-sys/wgpu-native-version", *([] if _builds_dxc() else _DXC_SOURCES), "tools/lib/emdawnwebgpu.py", "tools/lib/linuxlibraries.py", "tools/lib/poetry.lock", "tools/lib/provision.py", "tools/lib/softvulkan.py", "tools/lib/toolchains.py", *_lock_sources(repo)]
    if name == "dxc":
        return _DXC_SOURCES
    if name == "cargo":
        return ["src/Cargo.lock", "src/rust-toolchain.toml"]
    if name == "nuget":
        # Tracked files only: build outputs under obj/ carry generated .props of their own.
        return sorted(util.git_ls_files(repo, ["--", "*.csproj", "*.props", "*.targets", "global.json"]))
    raise ValueError(f"unknown cache {name!r} (caches: {', '.join(NAMES)})")


def _lock_sources(repo: str) -> list[str]:
    return [f"{softvulkan.LOCK_DIR.replace(os.sep, '/')}/{lock}" for lock in sorted(os.listdir(os.path.join(repo, softvulkan.LOCK_DIR)))]


def paths_of(name: str, repo: str) -> list[str]:
    """What cache `name` holds, as actions/cache paths (globs, ~, and ! exclusions)."""
    if name == "tools":
        # The install root's entries, never the root itself: actions/cache hands tar each path that matched, and tar takes a directory whole, whatever a ! pattern says of what's inside.
        #
        # Not the tools' own pip/poetry download caches under .tools/cache: the bootstrap fills those before any restore, so they'd only bloat the cache. Not the patched crates' trees, which provisioning makes from the kept .crate in a moment and which are keyed by their inputs anyway; the .crate stays, though nothing in the key follows it, since a kept one for another version is passed over harmlessly. Not the Android downloads: 5 GB unpacked, half of what GitHub keeps for the whole repository. Only the pinned Rust toolchain, not the runner image's own.
        return [f"{provision.LOCAL_DIRNAME}/*", f"!{provision.LOCAL_DIRNAME}/cache", f"!{provision.LOCAL_DIRNAME}/patched-crates", f"!{provision.LOCAL_DIRNAME}/{androidsdk.INSTALL_PREFIX}*", *([f"!{provision.LOCAL_DIRNAME}/dxc"] if _builds_dxc() else []), f"~/.rustup/toolchains/{rustc.pinned_channel(repo)}-*"]
    if name == "dxc":
        return [f"{provision.LOCAL_DIRNAME}/dxc"]
    if name == "cargo":
        return ["~/.cargo/registry/index", "~/.cargo/registry/cache", "~/.cargo/git/db"]
    if name == "nuget":
        return ["~/.nuget/packages"]
    raise ValueError(f"unknown cache {name!r} (caches: {', '.join(NAMES)})")


def github_outputs(repo: str) -> str:
    """Every cache's key and paths as GitHub step outputs (<name>_key, and <name>_paths as a multi-line value), for the workflow to plumb into actions/cache without naming a file of its own."""
    lines: list[str] = []
    for name in NAMES:
        lines.append(f"{name}_key={key_of(name, repo, sources_of(name, repo))}")
        lines.append(f"{name}_paths<<BUCKMINSTER_CACHE_PATHS")
        lines.extend(paths_of(name, repo))
        lines.append("BUCKMINSTER_CACHE_PATHS")
    return "\n".join(lines) + "\n"


def key_of(name: str, repo: str, sources: list[str]) -> str:
    """`name`'s key on this platform, and runner image but for DXC's: a digest of each source's path and content, so renaming, adding or editing one changes it."""
    digest = hashlib.sha256()
    for relative in sorted(sources):
        digest.update(relative.encode("utf-8") + b"\0")
        with open(os.path.join(repo, *relative.split("/")), "rb") as handle:
            digest.update(hashlib.sha256(handle.read()).digest())
    # GitHub's hosted runners name their image in the environment; elsewhere there is no image to track.
    if name != "dxc":
        digest.update(os.environ.get("ImageVersion", "").encode("utf-8"))
    return f"{name}-{provision.platform_name()}-{digest.hexdigest()[:24]}"
