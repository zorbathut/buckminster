"""Provisioning machinery: where installs go, how a run asks before installing, the downloaded-artifact installer, and the system-prerequisite prompt. The rule (PLAN.md "Install-requirement policy"): probe for what is already present and use it; install only what is missing, at the user's preferred scope (Scope: local, user or system) or the nearest one the item can install at (resolve); anything that needs admin rights is offered as an exact command behind an install/abort/install-all prompt, never run unasked. toolchains.py holds the concrete toolchains built on this."""

import contextlib
import ctypes
import dataclasses
import enum
import functools
import hashlib
import http.client
import os
import shutil
import ssl
import stat
import subprocess
import sys
import tarfile
import tempfile
import time
import urllib.request
import zipfile
from collections.abc import Callable, Generator

from lib import filelock
from lib import util
from lib.arch import Arch

# The local install root's directory name, at the main checkout. src/webgpu-sys/build.rs repeats it (provision_test pins the two together).
LOCAL_DIRNAME = ".tools"
# The stored install preference (Scope), a file holding its value in the user cache.
_SCOPE_FILE = "install-scope"
# Older tools read only this marker, present for user-wide installs: kept present exactly when the stored preference puts installs user-wide (user, and system, whose nearest scope it is), since older checkouts and remote snapshots share the user cache. A marker an older tool writes alone (`provision user-wide` there) isn't seen once the scope file exists.
_USER_WIDE_MARKER = "provision-user-wide"
# Non-interactive install-all, for CI: a run without a terminal otherwise fails with instructions rather than installing unasked.
YES_ENV = "BUCKMINSTER_PROVISION_YES"
# One run's install preference, over the stored one: what --local, --user and --system set (cli.Command.installs), and what a script sets for every command it runs.
SCOPE_ENV = "BUCKMINSTER_INSTALL_SCOPE"


class Scope(enum.Enum):
    """Where the user prefers what the tool installs to go (PLAN.md "Install-requirement policy"), ordered nearest-first: an item that can't install at the preferred scope installs at the nearest one it can (resolve)."""
    # The main checkout's .tools/.
    LOCAL = "local"
    # The user's account: the user cache for the tool's own installs, the toolchains' standard per-user places (~/.cargo, ~/.dotnet) for theirs.
    USER = "user"
    # The system's package manager (sudo for apt, pacman and dnf; brew is the user's own; winget and the Visual Studio installer elevate).
    SYSTEM = "system"


def user_cache_root() -> str:
    """The user-wide cache dir: also where version-keyed artifacts land under a user or system preference, and where the stored preference lives. src/webgpu-sys/build.rs computes the same path for bare cargo runs."""
    return util.platformswitch(
        linux=os.path.join(os.environ.get("XDG_CACHE_HOME", os.path.join(os.path.expanduser("~"), ".cache")), "buckminster"),
        windows=os.path.join(os.environ.get("LOCALAPPDATA", os.path.join(os.path.expanduser("~"), "AppData", "Local")), "buckminster"),
        mac=os.path.join(os.path.expanduser("~"), "Library", "Caches", "buckminster"),
    )


# Cached: the answer is fully determined by the path, and every root lookup in a run asks it.
@functools.cache
def main_checkout(repo: str) -> str:
    """The main checkout of `repo`: itself, or the checkout a worktree belongs to. A tree without git metadata (an extracted archive) is its own main checkout."""
    if not os.path.exists(os.path.join(repo, ".git")):
        return repo
    result = subprocess.run(["git", "rev-parse", "--path-format=absolute", "--git-common-dir"], cwd=repo, capture_output=True, text=True, timeout=60)
    if result.returncode != 0:
        raise RuntimeError(f"`git rev-parse --git-common-dir` failed in {repo}: {result.stderr.strip()}")
    # normpath: git prints / even on Windows, where a / path breaks the commands it reaches (mklink reads /Users as a switch).
    return os.path.normpath(os.path.dirname(result.stdout.strip()))


def local_root(repo: str) -> str:
    """The local install root: `.tools/` at the main checkout, so worktrees share one set of toolchains instead of gigabytes each."""
    return os.path.join(main_checkout(repo), LOCAL_DIRNAME)


def ensure_worktree_link(repo: str) -> None:
    """In a worktree, `.tools` is a link to the main checkout's, so paths written relative to the checkout (global.json's sdk.paths) reach the shared root. Checked every run: the invariant, not a hook on worktree creation."""
    shared = local_root(repo)
    os.makedirs(shared, exist_ok=True)
    own = os.path.join(repo, LOCAL_DIRNAME)
    if os.path.normcase(os.path.realpath(own)) == os.path.normcase(os.path.realpath(shared)):
        return
    if os.path.lexists(own):
        raise Abort(f"{own} exists but is not a link to the main checkout's {shared}; delete it (a worktree shares the main checkout's toolchains) and re-run")
    link_dir(own, shared)


def link_dir(link: str, target: str) -> None:
    """A directory link: a symlink on POSIX, a junction on Windows (no admin rights or developer mode needed). A concurrent run having made the same link first is success; a link pointing elsewhere is not."""
    try:
        if util.platformswitch(linux=False, windows=True, mac=False):
            result = util.run_console_text(["cmd", "/c", "mklink", "/J", link, target])
            if result.returncode != 0 and not os.path.lexists(link):
                raise Abort(f"could not create the junction {link} -> {target}: {result.stdout.strip()} {result.stderr.strip()}")
        else:
            os.symlink(target, link, target_is_directory=True)
    except FileExistsError:
        pass
    if os.path.normcase(os.path.realpath(link)) != os.path.normcase(os.path.realpath(target)):
        raise Abort(f"{link} exists but doesn't lead to {target}; delete it and re-run")


def writable_dir(directory: str) -> bool:
    """Whether this user can create files in `directory`, by trying: os.access is no test on Windows, where it reports only the read-only attribute (so Program Files would pass)."""
    try:
        with tempfile.TemporaryFile(dir=directory):
            return True
    except PermissionError:
        return False


def scope_file() -> str:
    return os.path.join(user_cache_root(), _SCOPE_FILE)


def stored_scope() -> Scope | None:
    """The remembered install preference: the scope file's, else user for a marker an older tool left, else None (never chosen)."""
    try:
        with open(scope_file(), encoding="utf-8") as handle:
            value = handle.read().strip()
    except FileNotFoundError:
        return Scope.USER if os.path.exists(os.path.join(user_cache_root(), _USER_WIDE_MARKER)) else None
    try:
        return Scope(value)
    except ValueError:
        raise Abort(f"{scope_file()} holds {value!r}, which isn't an install scope ({', '.join(scope.value for scope in Scope)}); run `./tool.bat provision <scope>` to choose one")


def store_scope(scope: Scope) -> None:
    os.makedirs(user_cache_root(), exist_ok=True)
    # Written aside and renamed over: another tool run may be reading it right now.
    with tempfile.NamedTemporaryFile("w", encoding="utf-8", dir=user_cache_root(), delete=False) as handle:
        handle.write(scope.value + "\n")
    os.replace(handle.name, scope_file())
    marker = os.path.join(user_cache_root(), _USER_WIDE_MARKER)
    if scope is not Scope.LOCAL:
        with open(marker, "w", encoding="utf-8") as handle:
            handle.write(f"Read by older checkouts of the tool; {_SCOPE_FILE} beside it holds the install preference. Change it with `./tool.bat provision local|user|system`.\n")
    elif os.path.exists(marker):
        os.remove(marker)


def scope_override() -> Scope | None:
    """This run's install preference from SCOPE_ENV, or None when it's unset."""
    value = os.environ.get(SCOPE_ENV, "")
    if value == "":
        return None
    try:
        return Scope(value)
    except ValueError:
        raise Abort(f"{SCOPE_ENV}={value!r} isn't an install scope; set it to {', '.join(scope.value for scope in Scope)}, or leave it unset")


def bootstrap_scope() -> Scope:
    """The install preference as the bootstrap sees it, before any command parses its flags: SCOPE_ENV, else the stored one, else local."""
    return scope_override() or stored_scope() or Scope.LOCAL


def platform_key() -> tuple[str, Arch]:
    """The key the per-platform tables use: this machine's OS and architecture."""
    return (util.platformswitch(linux="linux", windows="windows", mac="darwin"), Arch.current())


def platform_name() -> str:
    """This machine's platform_key as messages and cache keys spell it."""
    os_name, arch = platform_key()
    return f"{os_name}-{arch.value}"


# CI's caches (.github/workflows/ci.yml), defined here once: what each holds (cache_paths) and what its key hashes (cache_sources), so a key changes exactly when a restored cache could be stale. The install root and rustup's pinned toolchain are keyed by the pins and the code that provisions them, cargo's registry by the lockfile, NuGet's package cache by the MSBuild files that reference packages; every key also carries the runner image's version, since a hosted runner's preinstalled SDK decides some of what lands in them (on Windows the wasm workload installs into it).
CACHE_NAMES = ("tools", "cargo", "nuget")


def cache_sources(name: str, repo: str) -> list[str]:
    """The repo-relative files cache `name`'s key hashes."""
    if name == "tools":
        return ["global.json", "src/rust-toolchain.toml", "src/webgpu-sys/wgpu-native-version", "tools/lib/emdawnwebgpu.py", "tools/lib/poetry.lock", "tools/lib/provision.py", "tools/lib/softvulkan.py", "tools/lib/toolchains.py", *_lock_sources(repo)]
    if name == "cargo":
        return ["src/Cargo.lock", "src/rust-toolchain.toml"]
    if name == "nuget":
        # Tracked files only: build outputs under obj/ carry generated .props of their own.
        return sorted(util.git_ls_files(repo, ["--", "*.csproj", "*.props", "*.targets", "global.json"]))
    raise ValueError(f"unknown cache {name!r} (caches: {', '.join(CACHE_NAMES)})")


def _lock_sources(repo: str) -> list[str]:
    # Imported here: softvulkan builds on this module.
    from lib import softvulkan

    return [f"{softvulkan.LOCK_DIR.replace(os.sep, '/')}/{lock}" for lock in sorted(os.listdir(os.path.join(repo, softvulkan.LOCK_DIR)))]


def cache_paths(name: str, repo: str) -> list[str]:
    """What cache `name` holds, as actions/cache paths (globs, ~, and ! exclusions)."""
    if name == "tools":
        # Not the tools' own pip/poetry download caches under .tools/cache: the bootstrap fills those before any restore, so they'd only bloat the cache. Not the patched crates' trees, which provisioning makes from the kept .crate in a moment and which are keyed by their inputs anyway; the .crate stays, though nothing in the key follows it, since a kept one for another version is passed over harmlessly. Only the pinned Rust toolchain, not the runner image's own.
        return [LOCAL_DIRNAME, f"!{LOCAL_DIRNAME}/cache", f"!{LOCAL_DIRNAME}/patched-crates", f"~/.rustup/toolchains/{rust_channel(repo)}-*"]
    if name == "cargo":
        return ["~/.cargo/registry/index", "~/.cargo/registry/cache", "~/.cargo/git/db"]
    if name == "nuget":
        return ["~/.nuget/packages"]
    raise ValueError(f"unknown cache {name!r} (caches: {', '.join(CACHE_NAMES)})")


def rust_channel(repo: str) -> str:
    """src/rust-toolchain.toml's pinned channel, which rustup names the toolchain's directory after."""
    path = os.path.join(repo, "src", "rust-toolchain.toml")
    with open(path, encoding="utf-8") as handle:
        for line in handle:
            key, _, value = line.partition("=")
            if key.strip() == "channel":
                return value.strip().strip('"')
    raise RuntimeError(f"{path} names no channel")


def github_cache_outputs(repo: str) -> str:
    """Every cache's key and paths as GitHub step outputs (<name>_key, and <name>_paths as a multi-line value), for the workflow to plumb into actions/cache without naming a file of its own."""
    lines: list[str] = []
    for name in CACHE_NAMES:
        lines.append(f"{name}_key={cache_key(name, repo, cache_sources(name, repo))}")
        lines.append(f"{name}_paths<<BUCKMINSTER_CACHE_PATHS")
        lines.extend(cache_paths(name, repo))
        lines.append("BUCKMINSTER_CACHE_PATHS")
    return "\n".join(lines) + "\n"


def cache_key(name: str, repo: str, sources: list[str]) -> str:
    """`name`'s key on this platform and runner image: a digest of each source's path and content, so renaming, adding or editing one changes it."""
    digest = hashlib.sha256()
    for relative in sorted(sources):
        digest.update(relative.encode("utf-8") + b"\0")
        with open(os.path.join(repo, *relative.split("/")), "rb") as handle:
            digest.update(hashlib.sha256(handle.read()).digest())
    # GitHub's hosted runners name their image in the environment; elsewhere there is no image to track.
    image = os.environ.get("ImageVersion", "")
    digest.update(image.encode("utf-8"))
    return f"{name}-{platform_name()}-{digest.hexdigest()[:24]}"


def _run_echoed(command: list[str]) -> int:
    print("Executing: " + " ".join(command))
    return subprocess.run(command).returncode


class Abort(Exception):
    """Provisioning cannot continue; the message says what to do. Entry points print it and exit nonzero."""


class Session:
    """One tool run's provisioning state: the install-root answer and the install-all latch, asked at most once per run. `ask` and `run` are injectable so tests drive the prompts without a terminal or a package manager."""

    def __init__(self, repo: str, interactive: bool, assume_yes: bool, ask: Callable[[str], str] = input, run: Callable[[list[str]], int] = _run_echoed) -> None:
        self.repo = repo
        self.interactive = interactive
        self.assume_yes = assume_yes
        self._ask = ask
        self._run = run
        self._scope: Scope | None = None
        self._install_all = False
        # Install roots this session holds the lock of, with nesting depth: an install inside an install (the wasm workload right after its SDK) must not wait on its own lock.
        self._held: dict[str, int] = {}

    @staticmethod
    def from_environment(repo: str) -> "Session":
        interactive = sys.stdin.isatty() and sys.stdout.isatty()
        yes = os.environ.get(YES_ENV, "")
        if yes not in ("", "1"):
            raise Abort(f"{YES_ENV}={yes!r} isn't understood; set it to 1 (install system prerequisites without asking) or leave it unset")
        return Session(repo, interactive=interactive, assume_yes=yes == "1")

    def preference(self) -> Scope:
        """Where new installs go: this run's override, else the stored preference; without either, an interactive run asks once and stores the answer, and a non-interactive one installs locally."""
        if self._scope is None:
            self._scope = scope_override() or stored_scope()
            if self._scope is None:
                self._scope = self._ask_scope() if self.interactive and not self.assume_yes else Scope.LOCAL
        return self._scope

    def installs_user_wide(self) -> bool:
        """Whether an install that can go local or user goes user-wide: under a user preference, and under a system one, whose nearest scope it is."""
        return self.preference() is not Scope.LOCAL

    def install_root(self) -> str:
        """The root a new install goes into: the user-wide cache or the local root, as installs_user_wide says."""
        return user_cache_root() if self.installs_user_wide() else local_root(self.repo)

    def _ask_scope(self) -> Scope:
        print("Something needs installing. Where should the tool install what this machine lacks?")
        print(f"  local:  this checkout's {LOCAL_DIRNAME}/ (the default)")
        print("  user:   your user account, shared by every checkout")
        print("  system: the system's package manager, where it has the package (may ask for admin rights); your user account otherwise")
        print("What's already installed anywhere is used as it is. The answer is remembered; `./tool.bat provision local|user|system` changes it, and --local, --user or --system overrides it for one run.")
        while True:
            answer = self._ask("[l]ocal / [u]ser / [s]ystem: ").strip().lower()
            for scope in Scope:
                if answer in (scope.value, scope.value[0]) or (answer == "" and scope is Scope.LOCAL):
                    store_scope(scope)
                    return scope
            print("Answer l, u or s.")

    def confirm_system_install(self, what: str, command: list[str]) -> bool:
        """Whether to run `command`, which installs `what` system-wide: install-all and the YES env answer without asking, a terminal asks install/abort/install-all, and anything else declines (the caller then fails with the command as instructions)."""
        if self.assume_yes or self._install_all:
            return True
        if not self.interactive:
            return False
        print(f"{what} is missing and has to be installed system-wide:")
        print("    " + " ".join(command))
        # Without asking the preference question for it: a run that hasn't asked yet installs locally.
        preference = self._scope or scope_override() or stored_scope() or Scope.LOCAL
        if preference is not Scope.SYSTEM:
            print(f"Your install preference is {preference.value}, but there's currently no alternative to the system package for this.")
        while True:
            answer = self._ask("[i]nstall / [a]bort / install a[l]l: ").strip()
            if answer in ("i", "I"):
                return True
            if answer in ("a", "A"):
                raise Abort(f"aborted; {what} is still missing (install it with: {' '.join(command)})")
            if answer in ("l", "L"):
                self._install_all = True
                return True
            print("Answer i, a or l.")

    def run(self, command: list[str]) -> int:
        return self._run(command)

    @contextlib.contextmanager
    def lock(self, root: str) -> Generator[None]:
        """Serializes installs into an install root (local_root or user_cache_root, never anywhere else, so no lock file lands in a directory that isn't ours) across concurrent tool runs: the archive installs rename into place atomically, but rustup-init, dotnet-install and workload installs don't. Re-entrant within the session."""
        key = os.path.normcase(os.path.realpath(root))
        if key in self._held:
            self._held[key] += 1
            try:
                yield
            finally:
                self._held[key] -= 1
            return
        os.makedirs(root, exist_ok=True)
        with open(os.path.join(root, ".provision.lock"), "a+b") as handle:
            filelock.acquire(handle, wait=True)
            self._held[key] = 1
            try:
                yield
            finally:
                del self._held[key]


# --- Routes: how one item is had at each scope it supports, and the one rule that picks among them ---


@dataclasses.dataclass(frozen=True)
class Route:
    """One way to have an item: at `scope`, found by `find` (its path, or None when it isn't there) or installed by `install` (its path); `install` is None for a route this machine can only find by, such as a system package with no package manager here to install it."""
    scope: Scope
    find: Callable[[], str | None]
    install: Callable[[Session], str] | None


def resolve(session: Session, name: str, routes: list[Route]) -> str:
    """The item `routes` provide: what the first route to find it finds, in the item's own order (an item names the copy it prefers first; nothing installs over a copy found anywhere), else installed by the installing route nearest the session's preference."""
    for route in routes:
        found = route.find()
        if found is not None:
            return found
    route = nearest_route(routes, session.preference())
    if route is None or route.install is None:
        raise Abort(f"{name} isn't installed, and none of its routes ({', '.join(route.scope.value for route in routes)}) can install it on this machine")
    return route.install(session)


def nearest_route(routes: list[Route], preference: Scope) -> Route | None:
    """The installing route at `preference`, else at the nearest scope in Scope's order; between two equally near, the more local, which asks for fewer rights. None when no route installs."""
    order = list(Scope)
    installing = [route for route in routes if route.install is not None]
    if not installing:
        return None
    return min(installing, key=lambda route: (abs(order.index(route.scope) - order.index(preference)), order.index(route.scope)))


# --- Downloaded artifacts: a pinned archive per platform, version-keyed in either root ---


@dataclasses.dataclass(frozen=True)
class Asset:
    url: str
    # Relative to the install dir; its existence is what "installed" means, so an interrupted or pruned install is never mistaken for a good one.
    probe: str
    # The archive's members the install keeps, '/'-separated as the archive names them, or every member when empty: for an archive holding far more than the artifact (an SDK of which one library is wanted), only these are unpacked.
    keep: tuple[str, ...] = ()


@dataclasses.dataclass(frozen=True)
class SourceBuild:
    """An artifact built from its source on a platform its publisher ships no prebuilt for: a shallow clone of `repository` at the artifact's version (a tag, submodules included), built by `commands`, of which the install keeps `keep`. Slow (DXC takes most of half an hour), so it happens once per version, as a download does."""
    repository: str
    # The build's commands, given the checkout and a build dir beside it, each run in order with the checkout as its cwd.
    commands: Callable[[str, str], list[list[str]]]
    # What the install keeps of the build dir, under the same relative paths.
    keep: tuple[str, ...]
    # Relative to the install dir, as Asset's.
    probe: str


@dataclasses.dataclass(frozen=True)
class Installer:
    """An artifact its publisher ships only as an installer program: downloaded, run unattended into a staging dir by `arguments`, of which the install keeps `keep`."""
    url: str
    # The installer's arguments, given the dir to install into.
    arguments: Callable[[str], list[str]]
    # What the install keeps of the installed tree, under the same relative paths.
    keep: tuple[str, ...]
    # Relative to the install dir, as Asset's.
    probe: str


@dataclasses.dataclass(frozen=True)
class CondaLock:
    """An artifact made of conda packages: every package `lock` lists (conda's explicit format, each URL with its sha256, solved when the pin is bumped), downloaded and checked here, then linked by `installer` (micromamba) offline into a staging dir, finished by `finish`, and renamed into place like any other install. conda rewrites the build prefix some files carry to the path they're linked at, so those name the staging dir: the artifact must keep nothing that matters there (lavapipe's is a drirc lookup, which then finds nothing, as it would after any move)."""
    # The committed lock file's path.
    lock: str
    installer: "Artifact"
    # The installer's executable, relative to its install dir.
    installer_executable: str
    # Checks the linked install (its dir, still staged) and writes the probe; raises Abort when the install can't serve.
    finish: Callable[[str], None]
    probe: str


@dataclasses.dataclass(frozen=True)
class LockedPackage:
    url: str
    sha256: str


def read_conda_lock(path: str) -> list[LockedPackage]:
    """The packages of a conda explicit lock file: every line but `@EXPLICIT`, blanks and `#` comments is `<url>#sha256:<hex>`. A package without its checksum is refused: the lock is what pins it."""
    packages: list[LockedPackage] = []
    with open(path, encoding="utf-8") as handle:
        for number, line in enumerate(handle, 1):
            line = line.strip()
            if not line or line.startswith("#") or line == "@EXPLICIT":
                continue
            url, _, digest = line.partition("#sha256:")
            if not digest or "#" in url or len(digest) != 64:
                raise Abort(f"{path}:{number} isn't `<url>#sha256:<hex>`; a locked package needs its checksum (regenerate the lock rather than editing it)")
            packages.append(LockedPackage(url, digest))
    return packages


@dataclasses.dataclass(frozen=True)
class Artifact:
    name: str
    version: str
    assets: dict[tuple[str, Arch], Asset | SourceBuild | Installer | CondaLock]
    # What to do on a platform the table doesn't cover.
    unsupported: str
    # The expected sha256 hex digest of a download, given its URL, for artifacts whose publisher lists them.
    sha256: Callable[[str], str] | None = None


def artifact_asset(artifact: Artifact) -> Asset | SourceBuild | Installer | CondaLock:
    asset = artifact.assets.get(platform_key())
    if asset is None:
        raise Abort(f"no {artifact.name} {artifact.version} download is known for {platform_name()}. {artifact.unsupported}")
    return asset


def find_artifact(artifact: Artifact, roots: list[str]) -> str | None:
    """The first existing install of `artifact` among `roots`, as its install dir."""
    asset = artifact_asset(artifact)
    for root in roots:
        candidate = os.path.join(root, artifact.name, artifact.version)
        if os.path.exists(os.path.join(candidate, asset.probe)):
            return candidate
    return None


def resolve_artifact(session: Session, artifact: Artifact) -> str:
    """The install dir of `artifact`: an existing install in the local or the user-wide root, else a fresh one where the session's preference says (resolve)."""
    return resolve(session, f"{artifact.name} {artifact.version}", artifact_routes(session.repo, artifact))


def artifact_routes(repo: str, artifact: Artifact) -> list[Route]:
    """`artifact`'s routes: installed into the local root, or the user cache, local first."""
    return [Route(scope, functools.partial(find_artifact, artifact, [root]), functools.partial(_install_into, artifact=artifact, root=root)) for scope, root in ((Scope.LOCAL, local_root(repo)), (Scope.USER, user_cache_root()))]


def _install_into(session: Session, artifact: Artifact, root: str) -> str:
    with session.lock(root):
        # Another run may have installed it while this one waited on the lock.
        found = find_artifact(artifact, [root])
        if found is not None:
            return found
        dest = os.path.join(root, artifact.name, artifact.version)
        if os.path.lexists(dest):
            # Without its probe: an interrupted, pruned or differently laid out install. Cleared so the rename can land instead of failing on every run.
            print(f"{dest} is incomplete; replacing it.")
            shutil.rmtree(dest)
        print(f"{artifact.name} {artifact.version} not found; installing it into {dest}.")
        asset = artifact_asset(artifact)
        if isinstance(asset, CondaLock):
            _install_conda(session, asset, dest)
        else:
            _install_artifact(artifact, asset, dest)
    return dest


def check_windows_path_room(root: str, deepest_relative: int) -> None:
    """Refuse an install whose deepest file would pass MAX_PATH while Windows long paths are off: the failure would otherwise surface much later, as a missing file deep inside the build."""
    if len(root) + deepest_relative < 260:
        return
    import winreg
    try:
        key = winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, r"SYSTEM\CurrentControlSet\Control\FileSystem")  # pyright: ignore[reportAttributeAccessIssue, reportUnknownMemberType, reportUnknownVariableType]
        enabled, _ = winreg.QueryValueEx(key, "LongPathsEnabled")  # pyright: ignore[reportAttributeAccessIssue, reportUnknownMemberType, reportUnknownVariableType]
    except FileNotFoundError:
        # No value is Windows' default: long paths off.
        enabled = 0
    except OSError as error:
        raise Abort(f"cannot read the LongPathsEnabled registry value ({error}), needed to check that {root} leaves room for the deepest paths installed into it")
    if enabled != 1:
        raise Abort(f"installing into {root} would create paths longer than Windows' 260-character limit, and long paths are disabled. Clone the repo to a shorter path, run `./tool.bat provision user` to install under your profile instead, or enable long paths (needs admin).")


@functools.cache
def _tls_context() -> ssl.SSLContext:
    # Verifies through the OS (CryptoAPI on Windows) rather than OpenSSL over a snapshot of its trust store: Windows installs most roots lazily, the first time CryptoAPI meets them, so python's own snapshot can lack a root every browser trusts (github.com's Sectigo E46 on a fresh install). pip verifies the same way.
    # Imported here because bootstrap.py imports this module under the system python, before the venv that holds truststore exists.
    import truststore

    return truststore.SSLContext(ssl.PROTOCOL_TLS_CLIENT)


def open_url(url: str, timeout: float) -> http.client.HTTPResponse:
    """urlopen for every fetch under tools/, verifying TLS through the OS trust store, under a User-Agent of its own: LunarG's SDK downloads refuse urllib's default with a 403. build/test_remote.py is stdlib-only by design and fetches with plain urlopen."""
    return urllib.request.urlopen(urllib.request.Request(url, headers={"User-Agent": "buckminster-tools"}), timeout=timeout, context=_tls_context())


def download(url: str, dest: str) -> None:
    print(f"Downloading {url}")
    with open_url(url, timeout=300) as response, open(dest, "wb") as out:
        shutil.copyfileobj(response, out)


def sha256_of(path: str) -> str:
    digest = hashlib.sha256()
    with open(path, "rb") as handle:
        for block in iter(lambda: handle.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest()


# How long something outside a program's own process tree may hold the program open after it ran, before deleting it fails: a guess, as the one hold seen was not timed.
_RAN_PROGRAM_HOLD_SECONDS = 60.0
_ERROR_SHARING_VIOLATION = 32


def remove_ran_program(path: str) -> None:
    """Deletes a downloaded program that has just run. On Windows a process outside the program's own tree can still hold it open for a moment after it and everything it started have exited (seen: GitHub's Windows runner's provjobd.exe, on the LunarG SDK installer). Nothing can wait on such a holder, so a sharing violation is retried for a while, then refused naming the holders."""
    started = time.monotonic()
    held = False
    while True:
        try:
            os.remove(path)
            if held:
                print(f"Deleted {path} after {time.monotonic() - started:.1f}s.")
            return
        except PermissionError as error:
            if getattr(error, "winerror", None) != _ERROR_SHARING_VIOLATION:
                raise
            if not held:
                held = True
                print(f"{path} is held open by {_file_holders(path)}; retrying its deletion for up to {_RAN_PROGRAM_HOLD_SECONDS:.0f}s.")
            if time.monotonic() - started > _RAN_PROGRAM_HOLD_SECONDS:
                raise Abort(f"{path} is still held open by {_file_holders(path)} {_RAN_PROGRAM_HOLD_SECONDS:.0f}s after it ran, so it can't be deleted; retry, and report it if it persists") from error
            time.sleep(0.5)


class _RmUniqueProcess(ctypes.Structure):
    _fields_ = [("dwProcessId", ctypes.c_uint32), ("ProcessStartTimeLow", ctypes.c_uint32), ("ProcessStartTimeHigh", ctypes.c_uint32)]


class _RmProcessInfo(ctypes.Structure):
    _fields_ = [("Process", _RmUniqueProcess), ("strAppName", ctypes.c_wchar * 256), ("strServiceShortName", ctypes.c_wchar * 64), ("ApplicationType", ctypes.c_int), ("AppStatus", ctypes.c_uint32), ("TSSessionId", ctypes.c_uint32), ("bRestartable", ctypes.c_int)]


def _file_holders(path: str) -> str:
    """The processes holding `path` open, as Windows' Restart Manager names them."""
    if sys.platform != "win32":
        raise RuntimeError("the Restart Manager is Windows-only")
    manager = ctypes.WinDLL("rstrtmgr")
    session = ctypes.c_uint32()
    key = ctypes.create_unicode_buffer(64)
    started = manager.RmStartSession(ctypes.byref(session), 0, key)
    if started != 0:
        return f"an unknown process (the Restart Manager would not start: error {started})"
    try:
        files = (ctypes.c_wchar_p * 1)(path)
        needed, count, reasons = ctypes.c_uint32(), ctypes.c_uint32(16), ctypes.c_uint32()
        infos = (_RmProcessInfo * 16)()
        listed = manager.RmRegisterResources(session, 1, files, 0, None, 0, None) or manager.RmGetList(session, ctypes.byref(needed), ctypes.byref(count), infos, ctypes.byref(reasons))
        if listed != 0:
            return f"an unknown process (the Restart Manager could not list the holders: error {listed})"
        return ", ".join(f"{info.strAppName} (pid {info.Process.dwProcessId})" for info in infos[:count.value]) or "no process the Restart Manager knows of"
    finally:
        manager.RmEndSession(session)


def _install_conda(session: Session, lock: CondaLock, dest: str) -> None:
    installer = os.path.join(resolve_artifact(session, lock.installer), lock.installer_executable)
    os.makedirs(os.path.dirname(dest), exist_ok=True)
    scratch = tempfile.mkdtemp(prefix=".staging-", dir=os.path.dirname(dest))
    try:
        # The installer's root prefix (its package cache) and its home are the scratch dir's, so neither the user's conda config nor their environment list (~/.conda/environments.txt, which micromamba appends to whatever --no-env says) sees this install.
        packages = os.path.join(scratch, "root", "pkgs")
        os.makedirs(packages)
        os.makedirs(os.path.join(scratch, "home"))
        for package in read_conda_lock(lock.lock):
            archive = os.path.join(packages, package.url.rsplit("/", 1)[-1])
            download(package.url, archive)
            actual = sha256_of(archive)
            if actual != package.sha256:
                raise Abort(f"{package.url} has sha256 {actual}, but {lock.lock} pins {package.sha256}; refusing to install it (retry, and report it if it persists)")
        staged = os.path.join(scratch, "install")
        env = dict(os.environ)
        env["HOME"] = os.path.join(scratch, "home")
        command = [installer, "create", "--yes", "--no-rc", "--no-env", "--offline", "--skip-run-link-scripts", "--root-prefix", os.path.join(scratch, "root"), "--prefix", staged, "--file", lock.lock]
        print("Executing: " + " ".join(command))
        # Its output only on failure: on success it's a table of what the lock already says, and advice on activating an environment nobody activates.
        completed = subprocess.run(command, env=env, capture_output=True, text=True)
        if completed.returncode != 0:
            raise Abort(f"micromamba couldn't link the packages of {lock.lock}:\n{completed.stdout}{completed.stderr}")
        lock.finish(staged)
        if not os.path.exists(os.path.join(staged, lock.probe)):
            raise Abort(f"installing {lock.lock} made no {lock.probe}; its finish step in the tooling is out of date")
        os.rename(staged, dest)
    finally:
        remove_tree(scratch)


def _install_artifact(artifact: Artifact, asset: Asset | SourceBuild | Installer, dest: str) -> None:
    # Stage beside dest: the rename that keeps an interrupted install from half-existing must stay on one filesystem.
    os.makedirs(os.path.dirname(dest), exist_ok=True)
    staging = tempfile.mkdtemp(prefix=".staging-", dir=os.path.dirname(dest))
    if isinstance(asset, SourceBuild):
        _build_artifact(artifact, asset, staging, dest)
        return
    try:
        archive = os.path.join(staging, os.path.basename(asset.url))
        download(asset.url, archive)
        if artifact.sha256 is not None:
            expected = artifact.sha256(asset.url)
            actual = sha256_of(archive)
            if actual != expected:
                raise Abort(f"{asset.url} has sha256 {actual}, but its publisher lists {expected}; refusing to install it (retry, and report it if it persists)")
        if isinstance(asset, Installer):
            _run_installer(artifact, asset, archive, staging)
        else:
            extract(archive, staging, asset.keep)
            missing = [member for member in asset.keep if not os.path.exists(os.path.join(staging, member))]
            if missing:
                raise Abort(f"{asset.url} unpacked without {', '.join(missing)}; the asset table in tools/lib/toolchains.py is out of date for {artifact.name} {artifact.version}")
        if isinstance(asset, Installer):
            remove_ran_program(archive)
        else:
            os.remove(archive)
        if not os.path.exists(os.path.join(staging, asset.probe)):
            raise Abort(f"{asset.url} unpacked without {asset.probe}; the asset table in tools/lib/toolchains.py is out of date for {artifact.name} {artifact.version}")
        os.rename(staging, dest)
    except BaseException:
        shutil.rmtree(staging, ignore_errors=True)
        raise


def _run_installer(artifact: Artifact, installer: Installer, program: str, staging: str) -> None:
    """Runs `program` into a dir of its own inside `staging` and moves what the install keeps up into `staging`; the installed tree goes either way."""
    tree = os.path.join(staging, "installed")
    try:
        print(f"Running the {artifact.name} {artifact.version} installer into {tree}.")
        # A download has no executable bit, which only POSIX asks for.
        os.chmod(program, 0o755)
        command = [program, *installer.arguments(tree)]
        code = util.run(command, check=False, cwd=staging)
        if code != 0:
            raise Abort(f"the {artifact.name} {artifact.version} installer failed: `{' '.join(command)}` exited {code}")
        for path in installer.keep:
            if not os.path.exists(os.path.join(tree, path)):
                raise Abort(f"the {artifact.name} {artifact.version} installer installed no {path}; its entry in tools/lib/toolchains.py is out of date")
            os.makedirs(os.path.dirname(os.path.join(staging, path)), exist_ok=True)
            os.rename(os.path.join(tree, path), os.path.join(staging, path))
    finally:
        # A failed installer may never have made it.
        if os.path.lexists(tree):
            remove_tree(tree)


def _build_artifact(artifact: Artifact, build: SourceBuild, staging: str, dest: str) -> None:
    """Builds `artifact` in `staging` and moves what the install keeps to `dest`; the checkout and the build dir go either way."""
    try:
        source = os.path.join(staging, "source")
        tree = os.path.join(staging, "build")
        kept = os.path.join(staging, "install")
        print(f"No {artifact.name} prebuilt exists for this platform; building {artifact.name} {artifact.version} from its source, once (it can take half an hour).")
        for command in [["git", "clone", "--quiet", "--depth", "1", "--branch", artifact.version, "--recurse-submodules", "--shallow-submodules", build.repository, source], *build.commands(source, tree)]:
            code = util.run(command, check=False, cwd=source if os.path.isdir(source) else staging)
            if code != 0:
                raise Abort(f"building {artifact.name} {artifact.version} from {build.repository} failed: `{' '.join(command)}` exited {code}")
        for path in build.keep:
            os.makedirs(os.path.dirname(os.path.join(kept, path)), exist_ok=True)
            os.rename(os.path.join(tree, path), os.path.join(kept, path))
        if not os.path.exists(os.path.join(kept, build.probe)):
            raise Abort(f"building {artifact.name} {artifact.version} produced no {build.probe}; its build recipe in tools/lib/toolchains.py is out of date")
        os.rename(kept, dest)
    finally:
        remove_tree(staging)


def remove_tree(path: str) -> None:
    """Removes a tree holding read-only files (a git checkout's objects, a patched crate's sources), which Windows otherwise refuses to delete."""
    def writable_then_again(function: Callable[[str], object], failed: str, _error: object) -> None:
        os.chmod(failed, stat.S_IWRITE)
        function(failed)

    # onerror, deprecated for onexc, which needs Python 3.12 where the floor is 3.10.
    shutil.rmtree(path, onerror=writable_then_again)  # pyright: ignore[reportDeprecated]


def _extract_conda(archive: str, into: str, keep: tuple[str, ...]) -> None:
    """Unpacks a .conda package's own files: a zip whose pkg- member is a tarball compressed with zstd, which Python reads only from 3.14 on and a current Windows 11's own tar reads. Elsewhere such a package takes a CondaLock, whose installer reads them itself."""
    if not sys.platform.startswith("win"):
        raise Abort(f"unpacking {os.path.basename(archive)} is only implemented on Windows, through its own tar")
    with zipfile.ZipFile(archive) as bundle:
        (inner,) = [name for name in bundle.namelist() if name.startswith("pkg-") and name.endswith(".tar.zst")]
        tarball = bundle.extract(inner, into)
    command = [os.path.join(os.environ["SystemRoot"], "System32", "tar.exe"), "-xf", tarball, "-C", into, *keep]
    completed = subprocess.run(command, capture_output=True, text=True, errors="replace")
    if completed.returncode != 0:
        raise Abort(f"unpacking {os.path.basename(archive)} failed: `{' '.join(command)}` exited {completed.returncode}: {completed.stderr.strip()}\nIts contents are compressed with zstd, which the tar of an early Windows 11 may not read; update Windows.")
    os.remove(tarball)


def extract(archive: str, into: str, keep: tuple[str, ...] = ()) -> None:
    """Unpacks a .zip, a tarball or a conda package, only the members `keep` names when it names any, keeping POSIX permission bits from zips (zipfile drops them, and Chrome's helpers must stay executable)."""
    wanted = set(keep)
    if archive.endswith(".zip"):
        with zipfile.ZipFile(archive) as bundle:
            for info in bundle.infolist():
                if wanted and info.filename not in wanted:
                    continue
                unix_mode = info.external_attr >> 16
                if stat.S_ISLNK(unix_mode):
                    # zipfile writes a symlink entry out as a file holding its target; macOS app bundles (Chrome's frameworks) need the link itself.
                    path = os.path.join(into, info.filename)
                    os.makedirs(os.path.dirname(path), exist_ok=True)
                    os.symlink(bundle.read(info).decode("utf-8"), path)
                    continue
                path = bundle.extract(info, into)
                mode = unix_mode & 0o777
                if mode and not info.is_dir():
                    os.chmod(path, mode | stat.S_IRUSR | stat.S_IWUSR)
    elif archive.endswith(".conda"):
        _extract_conda(archive, into, keep)
    else:
        if not hasattr(tarfile, "data_filter"):
            raise Abort(f"unpacking {os.path.basename(archive)} safely needs Python 3.10.12+, 3.11.4+ or 3.12+ (tarfile's data filter); this is {sys.version.split()[0]}")
        with tarfile.open(archive) as bundle:
            if wanted:
                bundle.extractall(into, members=(member for member in bundle if member.name in wanted), filter="data")
            else:
                bundle.extractall(into, filter="data")


# --- System prerequisites: what only a package manager with admin rights can install ---


@dataclasses.dataclass(frozen=True)
class Prerequisite:
    name: str
    # Why the engine needs it, for the prompt and the failure text.
    purpose: str
    present: Callable[[], bool]
    # Package names per package manager; a manager missing from the table falls back to instructions.
    packages: dict[str, tuple[str, ...]] = dataclasses.field(default_factory=lambda: {})
    # A whole install command, for prerequisites no package list expresses (MSVC through winget or the Visual Studio installer). None when the manager has no way.
    command: Callable[[str | None], list[str] | None] | None = None
    # Shown when nothing can install it automatically.
    manual: str = ""


def package_manager() -> str | None:
    if util.platformswitch(linux=False, windows=True, mac=False):
        return "winget" if shutil.which("winget") is not None else None
    if util.platformswitch(linux=False, windows=False, mac=True):
        return "brew" if shutil.which("brew") is not None else None
    for manager in ("pacman", "apt-get", "dnf"):
        if shutil.which(manager) is not None:
            return manager
    return None


def privileged(command: list[str]) -> list[str]:
    if hasattr(os, "geteuid") and os.geteuid() == 0:  # pyright: ignore[reportAttributeAccessIssue, reportUnknownMemberType]
        return command
    return ["sudo"] + command


def install_command(prerequisite: Prerequisite, manager: str | None) -> list[str] | None:
    if prerequisite.command is not None:
        return prerequisite.command(manager)
    if manager is None:
        return None
    packages = list(prerequisite.packages.get(manager, ()))
    if not packages:
        return None
    if manager == "pacman":
        return privileged(["pacman", "-S", "--needed", "--noconfirm"] + packages)
    if manager == "apt-get":
        # No Recommends: a library's recommended packages (libvulkan1 recommends mesa-vulkan-drivers) are more system installs nobody asked for.
        return privileged(["apt-get", "install", "-y", "--no-install-recommends"] + packages)
    if manager == "dnf":
        return privileged(["dnf", "install", "-y"] + packages)
    if manager == "brew":
        # Homebrew refuses to run as root, and installs into a prefix the user owns.
        return ["brew", "install"] + packages
    return None


def require(session: Session, prerequisites: list[Prerequisite], manager: str | None) -> None:
    """Every missing prerequisite in one pass, before any work starts: each is offered as its install command through `manager` (package_manager()'s answer) or, without a way to install it, explained; the run fails unless all end up present."""
    unresolved: list[str] = []
    for prerequisite in prerequisites:
        if prerequisite.present():
            continue
        command = install_command(prerequisite, manager)
        if command is None:
            unresolved.append(f"{prerequisite.name} ({prerequisite.purpose}): {prerequisite.manual or 'install it with your package manager'}")
            continue
        if not session.confirm_system_install(f"{prerequisite.name} ({prerequisite.purpose})", command):
            unresolved.append(f"{prerequisite.name} ({prerequisite.purpose}): install it with `{' '.join(command)}` (or re-run in a terminal to be asked, or set {YES_ENV}=1 to install without asking)")
            continue
        if session.run(command) != 0 or not prerequisite.present():
            unresolved.append(f"{prerequisite.name} ({prerequisite.purpose}): `{' '.join(command)}` did not make it available; install it by hand")
    if unresolved:
        raise Abort("missing system prerequisites:\n  " + "\n  ".join(unresolved))
