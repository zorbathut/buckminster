"""Provisioning machinery: where installs go, how a run asks where to install, and the downloaded-artifact installer. The rule (PLAN.md "Install-requirement policy"): probe for what is already present and use it; install only what is missing, into the main checkout's `.tools/` unless the user opted into user-wide installs. toolchains.py holds the concrete toolchains built on this."""

import contextlib
import dataclasses
import errno
import functools
import hashlib
import os
import platform
import shutil
import stat
import subprocess
import sys
import tarfile
import tempfile
import urllib.request
import zipfile
from collections.abc import Callable, Generator

from lib import util

# The local install root's directory name, at the main checkout. src/webgpu-sys/build.rs repeats it (provision_test pins the two together).
LOCAL_DIRNAME = ".tools"
# Present only when the user chose user-wide installs; its absence is the local default.
_USER_WIDE_MARKER = "provision-user-wide"


def user_cache_root() -> str:
    """The user-wide cache dir: also where version-keyed artifacts land under a user-wide opt-in, and where the opt-in marker lives. src/webgpu-sys/build.rs computes the same path for bare cargo runs."""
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
    return os.path.dirname(result.stdout.strip())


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
            result = subprocess.run(["cmd", "/c", "mklink", "/J", link, target], capture_output=True, text=True)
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


def user_wide_marker() -> str:
    return os.path.join(user_cache_root(), _USER_WIDE_MARKER)


def user_wide_selected() -> bool:
    return os.path.exists(user_wide_marker())


def platform_key() -> tuple[str, str]:
    """The key the per-platform tables use: (os, machine) with platform.machine()'s own spelling, which differs by OS ("AMD64" on Windows)."""
    return (util.platformswitch(linux="linux", windows="windows", mac="darwin"), platform.machine())


class Abort(Exception):
    """Provisioning cannot continue; the message says what to do. Entry points print it and exit nonzero."""


class Session:
    """One tool run's provisioning state: the install-root answer, asked at most once per run. `ask` is injectable so tests drive the prompt without a terminal."""

    def __init__(self, repo: str, interactive: bool, ask: Callable[[str], str] = input) -> None:
        self.repo = repo
        self.interactive = interactive
        self._ask = ask
        self._user_wide: bool | None = None
        # Install roots this session holds the lock of, with nesting depth: an install inside an install (the wasm workload right after its SDK) must not wait on its own lock.
        self._held: dict[str, int] = {}

    @staticmethod
    def from_environment(repo: str) -> "Session":
        return Session(repo, interactive=sys.stdin.isatty() and sys.stdout.isatty())

    def installs_user_wide(self) -> bool:
        """Where a new install goes. The stored opt-in decides; without one, an interactive run asks once and remembers only a user-wide answer; a non-interactive run installs locally."""
        if self._user_wide is None:
            if user_wide_selected():
                self._user_wide = True
            elif self.interactive:
                self._user_wide = self._ask_install_root()
            else:
                self._user_wide = False
        return self._user_wide

    def _ask_install_root(self) -> bool:
        print(f"Something needs installing. Install into this checkout's {LOCAL_DIRNAME}/ (the default), or user-wide, shared by every checkout and remembered for future installs?")
        while True:
            answer = self._ask("[l]ocal / [u]ser-wide: ").strip().lower()
            if answer in ("", "l", "local"):
                return False
            if answer in ("u", "user-wide"):
                set_user_wide(True)
                return True
            print("Answer l or u.")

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
            if util.platformswitch(linux=False, windows=True, mac=False):
                import msvcrt
                # LK_LOCK gives up after ~10s of contention with EDEADLOCK; retry only that, so a long install elsewhere is waited out and any other failure still raises.
                while True:
                    try:
                        msvcrt.locking(handle.fileno(), msvcrt.LK_LOCK, 1)  # pyright: ignore[reportAttributeAccessIssue, reportUnknownMemberType]
                        break
                    except OSError as error:
                        if error.errno != errno.EDEADLOCK:
                            raise
            else:
                import fcntl
                fcntl.flock(handle.fileno(), fcntl.LOCK_EX)  # pyright: ignore[reportAttributeAccessIssue, reportUnknownMemberType]
            self._held[key] = 1
            try:
                yield
            finally:
                del self._held[key]


def set_user_wide(enabled: bool) -> None:
    marker = user_wide_marker()
    if enabled:
        os.makedirs(os.path.dirname(marker), exist_ok=True)
        with open(marker, "w", encoding="utf-8") as handle:
            handle.write("New toolchain installs go user-wide. Delete this file, or run `./tool.bat provision local`, to install into each checkout's .tools/ instead; existing installs stay where they are.\n")
    elif os.path.exists(marker):
        os.remove(marker)


# --- Downloaded artifacts: a pinned archive per platform, version-keyed in either root ---


@dataclasses.dataclass(frozen=True)
class Asset:
    url: str
    # Relative to the install dir; its existence is what "installed" means, so an interrupted or pruned install is never mistaken for a good one.
    probe: str


@dataclasses.dataclass(frozen=True)
class Artifact:
    name: str
    version: str
    assets: dict[tuple[str, str], Asset]
    # What to do on a platform the table doesn't cover.
    unsupported: str
    # The expected sha256 hex digest of an asset's download, for artifacts whose publisher lists them.
    sha256: Callable[[Asset], str] | None = None


def artifact_asset(artifact: Artifact) -> Asset:
    asset = artifact.assets.get(platform_key())
    if asset is None:
        raise Abort(f"no {artifact.name} {artifact.version} download is known for platform {platform_key()}. {artifact.unsupported}")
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
    """The install dir of `artifact`: an existing install in the local or the user-wide root, else a fresh one where the session says new installs go."""
    roots = [local_root(session.repo), user_cache_root()]
    found = find_artifact(artifact, roots)
    if found is not None:
        return found
    root = user_cache_root() if session.installs_user_wide() else local_root(session.repo)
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
        _install_artifact(artifact, artifact_asset(artifact), dest)
    return dest


def _download(url: str, dest: str) -> None:
    print(f"Downloading {url}")
    with urllib.request.urlopen(url, timeout=300) as response, open(dest, "wb") as out:
        shutil.copyfileobj(response, out)


def sha256_of(path: str) -> str:
    digest = hashlib.sha256()
    with open(path, "rb") as handle:
        for block in iter(lambda: handle.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest()


def _install_artifact(artifact: Artifact, asset: Asset, dest: str) -> None:
    # Stage beside dest: the rename that keeps an interrupted install from half-existing must stay on one filesystem.
    os.makedirs(os.path.dirname(dest), exist_ok=True)
    staging = tempfile.mkdtemp(prefix=".staging-", dir=os.path.dirname(dest))
    try:
        archive = os.path.join(staging, os.path.basename(asset.url))
        _download(asset.url, archive)
        if artifact.sha256 is not None:
            expected = artifact.sha256(asset)
            actual = sha256_of(archive)
            if actual != expected:
                raise Abort(f"{asset.url} has sha256 {actual}, but its publisher lists {expected}; refusing to install it (retry, and report it if it persists)")
        extract(archive, staging)
        os.remove(archive)
        if not os.path.exists(os.path.join(staging, asset.probe)):
            raise Abort(f"{asset.url} unpacked without {asset.probe}; the asset table in tools/lib/toolchains.py is out of date for {artifact.name} {artifact.version}")
        os.rename(staging, dest)
    except BaseException:
        shutil.rmtree(staging, ignore_errors=True)
        raise


def extract(archive: str, into: str) -> None:
    """Unpacks a .zip or tarball, keeping POSIX permission bits from zips (zipfile drops them, and Chrome's helpers must stay executable)."""
    if archive.endswith(".zip"):
        with zipfile.ZipFile(archive) as bundle:
            for info in bundle.infolist():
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
    else:
        if not hasattr(tarfile, "data_filter"):
            raise Abort(f"unpacking {os.path.basename(archive)} safely needs Python 3.10.12+, 3.11.4+ or 3.12+ (tarfile's data filter); this is {sys.version.split()[0]}")
        with tarfile.open(archive) as bundle:
            bundle.extractall(into, filter="data")
