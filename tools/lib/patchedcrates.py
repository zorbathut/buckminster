"""Patched crates: published crates built with upstream fixes they don't have yet, as the released .crate plus a committed series of patch files (ARCHITECTURE.md "Patched crates" has the model; this module is its one home).

Each series is a directory src/patches/<name>+<version>/ holding `sha256` (the published .crate's, one line) and NNNN-slug.patch files, applied in name order. Provisioning (ensure, part of resolving toolchains.Need.RUST) downloads the .crate once into an install root, verifies it, unpacks it, applies the series with `git apply` and renames the result into place as a tree keyed by everything that went into it, so a tree is never edited and never reused for other inputs. Then it writes src/.cargo/patched-crates.toml, which src/.cargo/config.toml includes, pointing cargo's [patch] at the trees. src/Cargo.toml's own [patch] entries point at src/patches/Cargo.toml, which is deliberately unparseable, so a cargo run before any provisioning fails with that file's line, which names the fix."""

import dataclasses
import hashlib
import json
import os
import re
import stat
import subprocess
import tarfile
import tempfile

from lib import provision
from lib import util

# Bumped whenever how a tree is made changes (the unpack, the apply, what is kept beside it), so every tree's key moves and none made the old way is reused.
_FORMAT = "1"
# The series' directory and, in it, the placeholder src/Cargo.toml's [patch] entries point at.
SERIES_DIRNAME = "patches"
PLACEHOLDER = "Cargo.toml"
# Where provisioning writes this checkout's [patch] to the trees, which src/.cargo/config.toml includes.
CONFIG_RELATIVE = ("src", ".cargo", "patched-crates.toml")
# The trees, one per line, for the stale-tree tripwire in src/host-desktop/build.rs, which reads each tree's copy of its series.
ENV_VAR = "BUCKMINSTER_PATCHED_CRATES"
# Under an install root: the kept .crate downloads, and the trees.
CRATES_DIRNAME = "crates-io"
TREES_DIRNAME = "patched-crates"
# In a tree, beside the crate's own files: the series it was made from (series/<name>+<version>/) and the digest of every file as made.
TREE_STATE_DIRNAME = ".buckminster"
_DIGEST_FILENAME = "digest"
_SERIES_COPY_DIRNAME = "series"
_CHECKSUM_FILENAME = "sha256"
_SERIES_NAME = re.compile(r"^(?P<name>[A-Za-z0-9_-]+)\+(?P<version>[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?)$")
_PATCH_NAME = re.compile(r"^(?P<number>[0-9]{4})-[a-z0-9][a-z0-9-]*\.patch$")
_CHECKSUM = re.compile(r"^[0-9a-f]{64}$")
_CRATES_IO_DOWNLOAD = "https://static.crates.io/crates/{name}/{name}-{version}.crate"


class SeriesError(Exception):
    """The committed series, src/Cargo.toml or src/Cargo.lock disagree, or a series is malformed: the message says what to fix."""


@dataclasses.dataclass(frozen=True)
class Patch:
    name: str
    # Read once, so the key, the apply and the tree's copy all see the same bytes even if the file changes meanwhile.
    data: bytes


@dataclasses.dataclass(frozen=True)
class Series:
    name: str
    version: str
    # The published .crate's sha256, as the crates.io index lists it.
    checksum: str
    # The series' directory, src/patches/<name>+<version>.
    directory: str
    # In apply order.
    patches: tuple[Patch, ...]
    # The checksum file as committed, which the tree's copy of the series repeats byte for byte for the tripwire.
    checksum_file: bytes

    @property
    def dirname(self) -> str:
        return f"{self.name}+{self.version}"

    def key(self) -> str:
        """What the tree is made from: the format, the crate and its checksum, and each patch's name and bytes in order."""
        digest = hashlib.sha256()
        for part in (_FORMAT, self.name, self.version, self.checksum):
            digest.update(part.encode("utf-8") + b"\0")
        for patch in self.patches:
            digest.update(patch.name.encode("utf-8") + b"\0")
            digest.update(hashlib.sha256(patch.data).digest())
        return digest.hexdigest()[:16]

    def patch_names(self) -> list[str]:
        return [patch.name for patch in self.patches]

    def tree_dirname(self) -> str:
        return f"{self.name}-{self.version}-{self.key()}"


def series_root(repo: str) -> str:
    return os.path.join(repo, "src", SERIES_DIRNAME)


def read_series(repo: str) -> list[Series]:
    """Every committed series, sorted by name. Raises SeriesError on anything in src/patches/ that isn't the placeholder or a well-formed series."""
    root = series_root(repo)
    found: list[Series] = []
    for entry in sorted(os.listdir(root)):
        path = os.path.join(root, entry)
        if entry == PLACEHOLDER:
            continue
        match = _SERIES_NAME.match(entry)
        if match is None or not os.path.isdir(path):
            raise SeriesError(f"{path} isn't a patch series: src/{SERIES_DIRNAME}/ holds only {PLACEHOLDER} and directories named <crate>+<version> (ARCHITECTURE.md \"Patched crates\")")
        found.append(_read_one(path, match.group("name"), match.group("version")))
    names = [series.name for series in found]
    doubled = sorted({name for name in names if names.count(name) > 1})
    if doubled:
        raise SeriesError(f"src/{SERIES_DIRNAME}/ holds more than one series for {', '.join(doubled)}; cargo can patch a crate to only one version")
    return found


def _read_one(directory: str, name: str, version: str) -> Series:
    checksum: str | None = None
    checksum_file = b""
    patches: list[Patch] = []
    numbers: dict[str, str] = {}
    for entry in sorted(os.listdir(directory)):
        path = os.path.join(directory, entry)
        if entry == _CHECKSUM_FILENAME and os.path.isfile(path):
            with open(path, "rb") as handle:
                checksum_file = handle.read()
            checksum = checksum_file.decode("utf-8", errors="replace").strip()
            if _CHECKSUM.match(checksum) is None:
                raise SeriesError(f"{path} must hold the published .crate's sha256 as 64 lowercase hex digits, the crates.io index's `cksum` for {name} {version}")
            continue
        match = _PATCH_NAME.match(entry)
        if match is None or not os.path.isfile(path):
            raise SeriesError(f"{path} doesn't belong in a patch series, which holds `{_CHECKSUM_FILENAME}` and patch files named NNNN-slug.patch (four digits, then lowercase words joined by '-')")
        number = match.group("number")
        if number in numbers:
            raise SeriesError(f"{directory} has two patches numbered {number} ({numbers[number]} and {entry}); the number is the apply order, so each needs its own")
        numbers[number] = entry
        with open(path, "rb") as handle:
            patches.append(Patch(name=entry, data=handle.read()))
    if checksum is None:
        raise SeriesError(f"{directory} has no `{_CHECKSUM_FILENAME}` file; add the published .crate's sha256 (the crates.io index's `cksum` for {name} {version})")
    if not patches:
        raise SeriesError(f"{directory} has no patches; delete the series, and its [patch.crates-io] entry in src/Cargo.toml, once a release carries the fixes")
    return Series(name=name, version=version, checksum=checksum, directory=directory, patches=tuple(patches), checksum_file=checksum_file)


# --- src/Cargo.toml and src/Cargo.lock: read by line, as they're written, since the tools' Python floor (3.10) has no TOML reader ---

_PATCH_ENTRY = re.compile(r'^(?P<name>[A-Za-z0-9_-]+)\s*=\s*\{\s*path\s*=\s*"(?P<path>[^"]*)"\s*\}\s*(?:#.*)?$')


def placeholder_entries(manifest_text: str) -> list[str]:
    """The crates src/Cargo.toml's [patch.crates-io] points at the placeholder, sorted. Other entries are left to cargo."""
    names: list[str] = []
    section = None
    for raw in manifest_text.splitlines():
        line = raw.strip()
        if line.startswith("["):
            section = line
            continue
        if section != "[patch.crates-io]":
            continue
        match = _PATCH_ENTRY.match(line)
        if match is not None and match.group("path").rstrip("/") == SERIES_DIRNAME:
            names.append(match.group("name"))
    return sorted(names)


def check_manifest(manifest_text: str, series: list[Series]) -> None:
    """Refuses a src/Cargo.toml whose placeholder [patch] entries aren't exactly the series: an entry without a series would fail on the placeholder with advice that can't help, and a series without an entry would build crates.io's crate."""
    entries = placeholder_entries(manifest_text)
    names = sorted(one.name for one in series)
    if entries != names:
        missing = sorted(set(names) - set(entries))
        extra = sorted(set(entries) - set(names))
        wanted = ", ".join(f'{name} = {{ path = "{SERIES_DIRNAME}" }}' for name in missing)
        parts = [f"src/Cargo.toml's [patch.crates-io] lacks {wanted} for the series in src/{SERIES_DIRNAME}/"] if missing else []
        parts += [f"src/Cargo.toml's [patch.crates-io] points {', '.join(extra)} at src/{SERIES_DIRNAME}/, which holds no series for it"] if extra else []
        raise SeriesError("; ".join(parts))


def lock_entries(lock_text: str) -> tuple[list[dict[str, str]], list[dict[str, str]]]:
    """src/Cargo.lock's [[package]] entries and its [[patch.unused]] ones, each as its string keys (name, version, and source when it has one)."""
    packages: list[dict[str, str]] = []
    unused: list[dict[str, str]] = []
    current: dict[str, str] | None = None
    for raw in lock_text.splitlines():
        line = raw.strip()
        if line.startswith("["):
            current = {}
            if line == "[[package]]":
                packages.append(current)
            elif line == "[[patch.unused]]":
                unused.append(current)
            else:
                current = None
            continue
        key, sep, value = line.partition("=")
        value = value.strip()
        if current is not None and sep and value.startswith('"'):
            current[key.strip()] = value.strip('"')
    return packages, unused


def check_lock(lock_text: str, series: list[Series]) -> None:
    """Refuses a src/Cargo.lock that doesn't build each series' tree: cargo only warns when a patch stops matching the dependents' requirement (a series bumped without them, or the reverse) and builds crates.io's crate instead."""
    packages, unused_entries = lock_entries(lock_text)
    unused = {entry.get("name") for entry in unused_entries}
    problems: list[str] = []
    for one in series:
        locked = [package for package in packages if package.get("name") == one.name]
        patched = [package for package in locked if "source" not in package and package.get("version") == one.version]
        if one.name in unused or len(patched) != 1 or len(locked) != 1:
            found = ", ".join(f"{package.get('version')} from {package.get('source', 'a path')}" for package in locked) or "nothing"
            problems.append(f"{one.name} {one.version} (the lock has {found}{', and lists the patch as unused' if one.name in unused else ''})")
    if problems:
        names = " ".join(f"-p {one.name}" for one in series)
        raise SeriesError(f"src/Cargo.lock doesn't build the patched crates in src/{SERIES_DIRNAME}/: {'; '.join(problems)}. Every dependent must require exactly the series' version (as src/host-desktop/Cargo.toml pins winit); then run `cargo update {names}` in src/ and commit the lock")


# --- The download and the tree ---


def _crate_path(root: str, series: Series) -> str:
    return os.path.join(root, CRATES_DIRNAME, series.name, series.version, f"{series.name}-{series.version}.crate")


def trees_dirs(main_checkout: str, user_cache: str) -> list[str]:
    """Where trees live, in either install root (provision.local_root's and the user cache's), as real paths: what the export's path remap and coverage's third-party roots map out."""
    return [os.path.realpath(os.path.join(main_checkout, provision.LOCAL_DIRNAME, TREES_DIRNAME)), os.path.realpath(os.path.join(user_cache, TREES_DIRNAME))]


def _roots(repo: str) -> list[str]:
    return [provision.local_root(repo), provision.user_cache_root()]


def _fetch_crate(session: provision.Session, series: Series, root: str) -> str:
    """The verified .crate, from either root or downloaded into `root`, whose lock the caller holds. A kept download that doesn't match is passed over, and replaced when it's in `root`; a fresh one that doesn't is refused."""
    for candidate in _roots(session.repo):
        path = _crate_path(candidate, series)
        if os.path.isfile(path):
            if provision.sha256_of(path) == series.checksum:
                return path
            print(f"{path} doesn't match {series.directory}/{_CHECKSUM_FILENAME}; passing it over.")
    path = _crate_path(root, series)
    os.makedirs(os.path.dirname(path), exist_ok=True)
    handle, temporary = tempfile.mkstemp(prefix=".download-", dir=os.path.dirname(path))
    os.close(handle)
    try:
        provision.download(_CRATES_IO_DOWNLOAD.format(name=series.name, version=series.version), temporary)
        actual = provision.sha256_of(temporary)
        if actual != series.checksum:
            raise provision.Abort(f"crates.io's {series.name} {series.version} has sha256 {actual}, but {series.directory}/{_CHECKSUM_FILENAME} pins {series.checksum}; refusing it. If the pin is new, take the value from the crates.io index's `cksum` for that version, never from the download")
        os.replace(temporary, path)
    finally:
        if os.path.exists(temporary):
            os.remove(temporary)
    return path


def _apply_env() -> dict[str, str]:
    """`git apply`'s environment: no system or global config (a user's apply.whitespace=fix would rewrite the patched lines), and nothing that names another repository."""
    env = {key: value for key, value in os.environ.items() if not key.startswith("GIT_")}
    env["GIT_CONFIG_NOSYSTEM"] = "1"
    env["GIT_CONFIG_GLOBAL"] = os.devnull
    return env


def apply_patch(tree: str, patch: str, label: str) -> None:
    """Applies the patch file `patch` (named `label` in errors) to `tree` exactly (no fuzz, whitespace as written), outside any repository: the install roots sit inside the main checkout, and git apply in a repository's subdirectory takes paths from the repository's root and silently skips the rest. Needs no git identity, since nothing is committed."""
    env = _apply_env()
    # git looks for a repository from the tree upward and stops below this, so the tree, which has none, is outside every repository.
    env["GIT_CEILING_DIRECTORIES"] = os.path.dirname(os.path.abspath(tree))
    # core.longpaths: Git for Windows writes no path past 260 characters without it, even where Windows allows them (provision.check_windows_path_room), and the user's config that might set it is shut out above.
    command = ["git", "-c", "core.autocrlf=false", "-c", "core.longpaths=true", "-c", "apply.whitespace=nowarn", "apply", "--whitespace=nowarn", os.path.abspath(patch)]
    completed = subprocess.run(command, cwd=tree, env=env, capture_output=True, text=True)
    if completed.returncode != 0:
        raise provision.Abort(f"{label} doesn't apply to the published crate: {completed.stderr.strip()}")


def _tree_files(tree: str) -> list[str]:
    """Every file in the tree but the digest, '/'-separated and sorted."""
    files: list[str] = []
    for directory, subdirs, names in os.walk(tree):
        subdirs.sort()
        for name in names:
            relative = os.path.relpath(os.path.join(directory, name), tree).replace(os.sep, "/")
            if relative != f"{TREE_STATE_DIRNAME}/{_DIGEST_FILENAME}":
                files.append(relative)
    return sorted(files)


def _digest_lines(tree: str) -> list[str]:
    lines: list[str] = []
    for relative in _tree_files(tree):
        with open(os.path.join(tree, *relative.split("/")), "rb") as handle:
            lines.append(f"{hashlib.sha256(handle.read()).hexdigest()} {relative}")
    return lines


def tree_changes(tree: str) -> list[str] | None:
    """The files the tree was made with that have since changed or gone, sorted (empty for an intact tree), or None for a tree without its digest, which never finished being made or was partly deleted. Files added since don't count: an editor's swap file or Finder's .DS_Store changes no build unless a file the tree was made with changed to use it."""
    digest = os.path.join(tree, TREE_STATE_DIRNAME, _DIGEST_FILENAME)
    if not os.path.isfile(digest):
        return None
    with open(digest, encoding="utf-8") as handle:
        recorded = set(handle.read().splitlines())
    return sorted({line.split(" ", 1)[1] for line in recorded - set(_digest_lines(tree))})


def _make_read_only(tree: str) -> None:
    for directory, _subdirs, names in os.walk(tree):
        for name in names:
            path = os.path.join(directory, name)
            os.chmod(path, stat.S_IMODE(os.stat(path).st_mode) & ~(stat.S_IWUSR | stat.S_IWGRP | stat.S_IWOTH))


def build_tree(crate: str, series: Series, dest: str) -> None:
    """Makes `dest` from the verified .crate and the series, in a staging dir beside it renamed into place, so an interrupted build never half-exists. Its files are read-only: rust-analyzer's go-to-definition opens them, and an edit saved there would be built without being in any patch."""
    parent = os.path.dirname(dest)
    os.makedirs(parent, exist_ok=True)
    staging = tempfile.mkdtemp(prefix=".staging-", dir=parent)
    try:
        provision.extract(crate, staging)
        tree = os.path.join(staging, f"{series.name}-{series.version}")
        if not os.path.isfile(os.path.join(tree, "Cargo.toml")):
            raise provision.Abort(f"{crate} unpacked without {series.name}-{series.version}/Cargo.toml; it isn't the published crate")
        for patch in series.patches:
            # Beside the tree, never in it.
            written = os.path.join(staging, patch.name)
            with open(written, "wb") as handle:
                handle.write(patch.data)
            apply_patch(tree, written, os.path.join(series.directory, patch.name))
        copy = os.path.join(tree, TREE_STATE_DIRNAME, _SERIES_COPY_DIRNAME, series.dirname)
        os.makedirs(copy)
        for name, data in ((_CHECKSUM_FILENAME, series.checksum_file), *((patch.name, patch.data) for patch in series.patches)):
            with open(os.path.join(copy, name), "wb") as target:
                target.write(data)
        with open(os.path.join(tree, TREE_STATE_DIRNAME, _DIGEST_FILENAME), "w", encoding="utf-8", newline="\n") as handle:
            handle.write("\n".join(_digest_lines(tree)) + "\n")
        _make_read_only(tree)
        os.rename(tree, dest)
    finally:
        provision.remove_tree(staging)


def _deepest_relative(crate: str, series: Series) -> int:
    """The longest path a tree of `series` holds, relative to the trees' dir: the crate's deepest member or the series' copy."""
    with tarfile.open(crate) as bundle:
        deepest = max(len(member.name) for member in bundle.getmembers())
    copy = len(f"{TREE_STATE_DIRNAME}/{_SERIES_COPY_DIRNAME}/{series.dirname}/") + max(len(patch.name) for patch in series.patches)
    # The archive's members start with the crate's own dir, which the tree's name extends by its key.
    return len(series.tree_dirname()) + 1 + max(deepest - len(f"{series.name}-{series.version}/"), copy)


def _usable(session: provision.Session, root: str, tree: str) -> bool:
    """Whether `tree` exists whole: an incomplete one is cleared under its root's lock, so the caller makes it again, and an edited one is refused."""
    if not os.path.isdir(tree):
        return False
    changes = tree_changes(tree)
    if changes is None:
        with session.lock(root):
            if os.path.isdir(tree) and tree_changes(tree) is None:
                print(f"{tree} is incomplete; replacing it.")
                provision.remove_tree(tree)
        return os.path.isdir(tree)
    if changes:
        listed = ", ".join(changes[:5]) + (" and more" if len(changes) > 5 else "")
        raise provision.Abort(f"the patched crate {tree} has changed since it was made ({listed}); builds since then may have used changes no patch in src/{SERIES_DIRNAME}/ records. Every checkout sharing this install root uses it, so it is refused rather than made again over the changes: save what you want as a patch, then delete the directory (its files are read-only; on Windows clear that first, with `attrib -r /s`), and the next tool run makes it again")
    return True


def ensure_tree(session: provision.Session, series: Series) -> str:
    """The tree for `series` as it stands, as a real path: found whole in either root, or made where new installs go, under that root's lock."""
    for root in _roots(session.repo):
        tree = os.path.join(root, TREES_DIRNAME, series.tree_dirname())
        if _usable(session, root, tree):
            return os.path.realpath(tree)
    root = provision.user_cache_root() if session.installs_user_wide() else provision.local_root(session.repo)
    tree = os.path.join(root, TREES_DIRNAME, series.tree_dirname())
    with session.lock(root):
        # Another run may have made it while this one waited on the lock.
        if _usable(session, root, tree):
            return os.path.realpath(tree)
        crate = _fetch_crate(session, series, root)
        if util.platformswitch(linux=False, windows=True, mac=False):
            provision.check_windows_path_room(os.path.dirname(tree), _deepest_relative(crate, series))
        print(f"Making the patched crate {series.name} {series.version} ({', '.join(series.patch_names())}) in {tree}.")
        build_tree(crate, series, tree)
    return os.path.realpath(tree)


# --- The generated cargo config ---


def _toml_string(value: str) -> str:
    # A JSON string with non-ASCII kept raw is a TOML basic string: TOML takes JSON's escapes, but not the surrogate pairs ensure_ascii writes.
    return json.dumps(value, ensure_ascii=False)


def config_text(trees: list[tuple[Series, str]]) -> str:
    """src/.cargo/patched-crates.toml for `trees` (each series and its tree), with '/' paths, which cargo takes on every platform."""
    lines = ["# Written by ./tool.bat on every run (tools/lib/patchedcrates.py): where this checkout's patched crates are. Not tracked; delete it and the next tool run writes it again.", ""]
    if trees:
        lines.append("[patch.crates-io]")
        lines += [f"{series.name} = {{ path = {_toml_string(tree.replace(os.sep, '/'))} }}" for series, tree in trees]
        lines += ["", "[env]", f"{ENV_VAR} = {_toml_string(chr(10).join(tree.replace(os.sep, '/') for _series, tree in trees))}"]
    return "\n".join(lines) + "\n"


def config_path(repo: str) -> str:
    return os.path.join(repo, *CONFIG_RELATIVE)


def write_config(repo: str, text: str) -> None:
    """Writes the config when its text changed, by rename, so a cargo or rust-analyzer reading it never sees half of it, and an unchanged one isn't touched (rust-analyzer reloads the workspace on a change)."""
    path = config_path(repo)
    if os.path.isfile(path):
        with open(path, encoding="utf-8") as handle:
            if handle.read() == text:
                return
    handle, temporary = tempfile.mkstemp(prefix=".patched-crates-", dir=os.path.dirname(path))
    try:
        with os.fdopen(handle, "w", encoding="utf-8", newline="\n") as out:
            out.write(text)
        try:
            os.replace(temporary, path)
        except PermissionError as error:
            raise provision.Abort(f"couldn't replace {path} ({error}); close whatever holds it open (an IDE's cargo, say) and rerun") from error
    finally:
        if os.path.exists(temporary):
            os.remove(temporary)


def ensure(session: provision.Session) -> list[tuple[Series, str]]:
    """Makes every series' tree and points this checkout's cargo at them, then checks src/Cargo.toml and src/Cargo.lock agree. The lock is checked after the config is written, so the `cargo update` its refusal asks for resolves against the new trees. Raises provision.Abort with the fix."""
    repo = session.repo
    try:
        series = read_series(repo)
        with open(os.path.join(repo, "src", "Cargo.toml"), encoding="utf-8") as handle:
            check_manifest(handle.read(), series)
        trees = [(one, ensure_tree(session, one)) for one in series]
        write_config(repo, config_text(trees))
        with open(os.path.join(repo, "src", "Cargo.lock"), encoding="utf-8") as handle:
            check_lock(handle.read(), series)
    except SeriesError as error:
        raise provision.Abort(str(error)) from error
    return trees


def patch_note(directory: str) -> str | None:
    """For a crate the notices list from `directory`: the patches its tree was made with, as "(patched: 0001-…, …)", or None when it isn't a patched crate's tree."""
    copies = os.path.join(directory, TREE_STATE_DIRNAME, _SERIES_COPY_DIRNAME)
    if not os.path.isdir(copies):
        return None
    patches = [os.path.splitext(name)[0] for series in sorted(os.listdir(copies)) for name in sorted(os.listdir(os.path.join(copies, series))) if name.endswith(".patch")]
    return f" (patched: {', '.join(patches)})"
