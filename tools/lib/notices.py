"""License notices: what a build output must carry for everything the engine compiles in or ships beside a game, gathered from the real build and refused when a license can't be identified.

An output carries up to three files under notices/: buckminster.txt, the engine's own notices (its native half: Buckminster, the Rust crates and std its native library links, Inter, the vendored WebGPU headers and per platform wgpu-native's or Emscripten's and emdawnwebgpu's notices; Godot, whose code core ports and compat-godot vendors as C#; and Dec, which the dec package vendors as C#), built per target; and dotnet.txt, what the game's .NET build resolved (the runtime or apphost packs, and every NuGet package that ships assets), written when the tool builds or publishes the game; and game.txt, the game's own license files, found by name across its tree (projectgen.game_notices), when it has any. ARCHITECTURE.md "License notices" has the rules; the identification rules are here.

A component's license is identified by its declared SPDX expression, checked against a closed allow-list, and every license-like file it carries ships verbatim: crates often carry notices beside their license (a LICENSE-UNICODE for embedded data, a LICENSE-THIRD-PARTY for vendored code), which choosing one license's file would drop. A crate with no such file is refused unless an override in tools/lib/licenses/overrides/ supplies its notices, and a NuGet package with none, or whose license isn't identified, unless the project states its license (StatedLicense)."""

import codecs
import html.parser
import json
import os
import re
import shutil
import subprocess
import xml.etree.ElementTree as ElementTree
from collections.abc import Iterable
from dataclasses import dataclass
from typing import cast

from lib import androidprocessor
from lib import patchedcrates
from lib import rustc
from lib import util


class NoticesError(Exception):
    """A dependency whose license can't be identified or whose notices can't be found; the message is complete and names it."""


# The licenses a component the engine ships may carry, whatever reaches a game without the game's say-so. Closed: a new id is a decision about what every game ships, made here. A game's own license files (game_notices) and the licenses it states for NuGet packages (StatedLicense) aren't held to it: putting one in its tree is the game's say-so.
ALLOWED = frozenset({"0BSD", "MIT", "Apache-2.0", "Apache-2.0 WITH LLVM-exception", "BSD-2-Clause", "BSD-3-Clause", "ISC", "Zlib", "BSL-1.0", "Unicode-3.0", "OFL-1.1", "CC0-1.0", "Unlicense"})

# A crate's license-like files, at its root: its licenses and the notices it carries beside them.
_LICENSE_FILE = re.compile(r"^(LICEN[CS]E|COPYING|COPYRIGHT|NOTICE|UNLICENSE|THIRD[-_]?PARTY)", re.IGNORECASE)

_RULE = "=" * 80
_SUBRULE = "-" * 80


def _json_object(value: object, what: str) -> dict[str, object]:
    """A JSON object the build tools wrote, narrowed for reading; any other shape means their format changed, which is refused rather than read as empty."""
    if not isinstance(value, dict):
        raise NoticesError(f"{what} isn't a JSON object; the tool that wrote it changed format (tools/lib/notices.py)")
    return cast(dict[str, object], value)


def _json_list(value: object, what: str) -> list[object]:
    if not isinstance(value, list):
        raise NoticesError(f"{what} isn't a JSON list; the tool that wrote it changed format (tools/lib/notices.py)")
    return cast(list[object], value)


# --- SPDX expressions ---


@dataclass(frozen=True)
class License:
    """One license id, with its exception (`Apache-2.0 WITH LLVM-exception`) folded in."""

    id: str


@dataclass(frozen=True)
class AnyOf:
    alternatives: tuple["Expression", ...]


@dataclass(frozen=True)
class AllOf:
    parts: tuple["Expression", ...]


Expression = License | AnyOf | AllOf

_TOKEN = re.compile(r"\s*(\(|\)|[A-Za-z0-9.+-]+)")


def parse_expression(text: str, owner: str) -> Expression:
    """An SPDX license expression: ids joined by AND, OR, WITH and parentheses, AND binding tighter than OR. Cargo's legacy `MIT/Apache-2.0` slash form reads as OR, as cargo documents it. Raises NoticesError naming `owner` for anything else."""
    tokens: list[str] = []
    position = 0
    source = text.replace("/", " OR ")
    while position < len(source):
        if not source[position:].strip():
            break
        match = _TOKEN.match(source, position)
        if match is None:
            raise NoticesError(f"{owner}: can't read the license expression {text!r}")
        tokens.append(match.group(1))
        position = match.end()
    index = 0

    def peek() -> str | None:
        return tokens[index] if index < len(tokens) else None

    def take() -> str:
        nonlocal index
        token = peek()
        if token is None:
            raise NoticesError(f"{owner}: the license expression {text!r} ends early")
        index += 1
        return token

    def parse_or() -> Expression:
        alternatives = [parse_and()]
        while peek() == "OR":
            take()
            alternatives.append(parse_and())
        return alternatives[0] if len(alternatives) == 1 else AnyOf(tuple(alternatives))

    def parse_and() -> Expression:
        parts = [parse_atom()]
        while peek() == "AND":
            take()
            parts.append(parse_atom())
        return parts[0] if len(parts) == 1 else AllOf(tuple(parts))

    def parse_atom() -> Expression:
        token = take()
        if token == "(":
            inner = parse_or()
            if take() != ")":
                raise NoticesError(f"{owner}: unbalanced parentheses in the license expression {text!r}")
            return inner
        if token in ("AND", "OR", "WITH", ")"):
            raise NoticesError(f"{owner}: unexpected {token!r} in the license expression {text!r}")
        if peek() == "WITH":
            take()
            return License(f"{token} WITH {take()}")
        return License(token)

    expression = parse_or()
    if peek() is not None:
        raise NoticesError(f"{owner}: unexpected {peek()!r} in the license expression {text!r}")
    return expression


def license_ids(expression: Expression) -> list[str]:
    """Every id in the expression, in order."""
    if isinstance(expression, License):
        return [expression.id]
    children = expression.alternatives if isinstance(expression, AnyOf) else expression.parts
    return [license for child in children for license in license_ids(child)]


def check_allowed(expression: Expression, owner: str) -> None:
    """Refuses an expression naming a license off the allow-list, even as one alternative: the expression is what the component declares, and an unknown id means it wasn't read."""
    unknown = sorted({license for license in license_ids(expression) if license not in ALLOWED})
    if unknown:
        raise NoticesError(f"{owner}: license {', '.join(unknown)} is not one the engine may ship (tools/lib/notices.py ALLOWED)")


# --- Texts and rendering ---


@dataclass(frozen=True)
class Text:
    """One notice text: `name` says where it came from (a file name), `body` is the text, normalised to LF line ends without trailing whitespace."""

    name: str
    body: str


@dataclass(frozen=True)
class Component:
    """One thing a build output carries, by the name and version it's listed under, with every notice text it ships."""

    name: str
    texts: tuple[Text, ...]


def normalise(text: str) -> str:
    return "\n".join(line.rstrip() for line in text.replace("\r\n", "\n").replace("\r", "\n").strip("\n").split("\n"))


def _decode(data: bytes) -> str:
    """A text file's text: UTF-16 with a byte-order mark (what Windows Notepad's "Unicode" saves), else UTF-8 (a byte-order mark allowed), else Latin-1, which old license files use and which can't fail. Raises UnicodeDecodeError for broken UTF-16."""
    if data.startswith((codecs.BOM_UTF16_LE, codecs.BOM_UTF16_BE)):
        return data.decode("utf-16")
    try:
        return data.decode("utf-8-sig")
    except UnicodeDecodeError:
        return data.decode("latin-1")


def read_text(path: str) -> str:
    """A notice file's text (_decode). Raises NoticesError for broken UTF-16."""
    with open(path, "rb") as handle:
        data = handle.read()
    try:
        return normalise(_decode(data))
    except UnicodeDecodeError as error:
        raise NoticesError(f"{path} isn't text: {error}") from error


def license_files(directory: str) -> list[str]:
    """A directory's license-like files, at its top level, sorted."""
    return sorted(name for name in os.listdir(directory) if _LICENSE_FILE.match(name) and os.path.isfile(os.path.join(directory, name)))


def render(title: str, components: Iterable[Component]) -> str:
    """The notices file: a header, then each distinct text once, under every component (and its file name) that carries it, sorted so the file diffs by what changed. Texts that differ only in whitespace (the many reflowed copies of the Apache license) count as one, printed as its first carrier has it."""
    carriers: dict[str, dict[str, str]] = {}
    for component in components:
        if not component.texts:
            raise NoticesError(f"{component.name} has no notice text")
        for text in component.texts:
            carriers.setdefault(" ".join(text.body.split()), {})[f"{component.name}: {text.name}"] = text.body
    sections: list[tuple[list[str], str]] = []
    for bodies in carriers.values():
        names = sorted(bodies, key=lambda name: (name.lower(), name))
        sections.append((names, bodies[names[0]]))
    sections.sort(key=lambda section: ([name.lower() for name in section[0]], section))
    out = [title, "", "The notices of the software this program includes, as each part's license requires. A text several parts carry is printed once, under all of them."]
    for names, body in sections:
        out += ["", _RULE, *names, _SUBRULE, body]
    return "\n".join(out) + "\n"


def write_if_changed(path: str, content: str) -> None:
    """Writes the file unless it already holds exactly this, so a no-op build leaves timestamps (and MSBuild's copy) alone."""
    if os.path.exists(path):
        with open(path, "r", encoding="utf-8", newline="") as handle:
            if handle.read() == content:
                return
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8", newline="\n") as handle:
        handle.write(content)


# --- Overrides ---


@dataclass(frozen=True)
class Override:
    """A notice text for one exact crate version that ships none of its own, from tools/lib/licenses/overrides/<name>@<version>.txt: a `Source: <url>` line saying where the text came from, a blank line, then the text."""

    name: str
    version: str
    source: str
    text: str


# How a rendered notices file names an override's text, which check.py's stale-override gate reads back from the committed wgpu-native notices.
OVERRIDE_TEXT_NAME = "notices supplied by the engine"


def overrides_dir() -> str:
    return os.path.join(util.repo_root(), "tools", "lib", "licenses", "overrides")


def load_overrides(directory: str) -> dict[tuple[str, str], Override]:
    """Every override in `directory`, keyed by (crate, version). Refuses a file that isn't one."""
    result: dict[tuple[str, str], Override] = {}
    for file_name in sorted(os.listdir(directory)):
        path = os.path.join(directory, file_name)
        stem, extension = os.path.splitext(file_name)
        if extension != ".txt" or stem.count("@") != 1:
            raise NoticesError(f"{path}: an override is named <crate>@<version>.txt")
        name, version = stem.split("@")
        header, _, text = read_text(path).partition("\n\n")
        if not header.startswith("Source: ") or not text.strip():
            raise NoticesError(f"{path}: an override starts with a 'Source: <url>' line and a blank line, then the text")
        result[(name, version)] = Override(name=name, version=version, source=header.removeprefix("Source: "), text=text)
    return result


def stale_overrides(overrides: dict[tuple[str, str], Override], used: set[tuple[str, str]]) -> list[str]:
    """An override no shipped crate used, which a version bump leaves behind: refused, as config nothing reads is."""
    return [f"tools/lib/licenses/overrides/{name}@{version}.txt: no shipped crate is {name} {version}; delete it (or rename it for the version that ships, if that one still has no license file)" for name, version in sorted(set(overrides) - used)]


# --- Rust crates ---


@dataclass(frozen=True)
class Crate:
    name: str
    version: str
    # Shown after the version: a git dependency's rev, so the notice names the code that shipped; empty for a registry crate.
    source_note: str
    license: str | None
    license_file: str | None
    directory: str
    workspace: bool

    def label(self) -> str:
        return f"{self.name} {self.version}{self.source_note}"


_TREE_LINE = re.compile(r"^(?P<name>\S+) v(?P<version>\S+)(?: \((?P<source>[^)]*)\))?(?: \(\*\))?$")


def parse_tree(output: str) -> list[tuple[str, str]]:
    """(name, version) of each distinct package in `cargo tree --prefix none --format {p}` output."""
    seen: set[tuple[str, str]] = set()
    for line in output.splitlines():
        line = line.strip()
        if not line:
            continue
        match = _TREE_LINE.match(line)
        if match is None:
            raise NoticesError(f"can't read cargo tree's line {line!r}")
        seen.add((match.group("name"), match.group("version")))
    return sorted(seen)


def crates_from_metadata(metadata: dict[str, object], wanted: list[tuple[str, str]]) -> list[Crate]:
    """The `wanted` packages as `cargo metadata` describes them. Refuses one it lacks or names twice (two sources of one version), since either means the listing isn't the build's."""
    by_key: dict[tuple[str, str], list[dict[str, object]]] = {}
    for entry in _json_list(metadata["packages"], "cargo metadata's packages"):
        package = _json_object(entry, "a cargo metadata package")
        by_key.setdefault((str(package["name"]), str(package["version"])), []).append(package)
    members = {str(member) for member in _json_list(metadata["workspace_members"], "cargo metadata's workspace members")}
    crates: list[Crate] = []
    for name, version in wanted:
        found = by_key.get((name, version), [])
        if len(found) != 1:
            raise NoticesError(f"cargo metadata describes {len(found)} packages named {name} {version}; expected exactly one")
        package = found[0]
        source = package.get("source")
        note = ""
        if isinstance(source, str) and source.startswith("git+"):
            note = f" (git {source.rpartition('#')[2][:12]})"
        patched = patchedcrates.patch_note(os.path.dirname(str(package["manifest_path"])))
        if patched is not None:
            note = patched
        license = package.get("license")
        license_file = package.get("license_file")
        crates.append(
            Crate(
                name=name,
                version=version,
                source_note=note,
                license=license if isinstance(license, str) else None,
                license_file=license_file if isinstance(license_file, str) else None,
                directory=os.path.dirname(str(package["manifest_path"])),
                # Membership, not a missing source: a path package outside the workspace (a [patch] to a local tree) is someone else's crate.
                workspace=str(package["id"]) in members,
            )
        )
    return crates


def cargo_metadata(cargo: str, workspace: str, triple: str) -> dict[str, object]:
    """cargo metadata for the packages `triple` builds with, filtered to it so it fetches no other platform's crates. Online, as cargo build is: describing a package needs it downloaded, and a build fetches only what it compiles (the wasm build never fetches host-web's dependencies)."""
    metadata = subprocess.run([cargo, "metadata", "--format-version", "1", "--locked", "--filter-platform", triple], cwd=workspace, capture_output=True, text=True)
    if metadata.returncode != 0:
        raise NoticesError(f"cargo metadata in {workspace} failed:\n{metadata.stderr}")
    return _json_object(json.loads(metadata.stdout), "cargo metadata's output")


def shipped_crates(cargo: str, workspace: str, root: str, triple: str, features: list[str] | None, metadata: dict[str, object]) -> list[Crate]:
    """The crates the build of `root` (a package of the workspace at `workspace`) for `triple` links: cargo's own feature resolution for that package, with its default features as the build uses them (so a feature only another workspace member enables stays out), or with only `features` when the build names them (an export's link set, tools/lib/linkset.py), over normal edges, not into proc-macros, whose code runs at build time and doesn't ship. Fetches what it describes, as the build does."""
    selection = [] if features is None else ["--no-default-features", "--features", ",".join(features)]
    tree = subprocess.run([cargo, "tree", "-e", "normal,no-proc-macro", "-p", root, "--target", triple, *selection, "--prefix", "none", "--format", "{p}", "--locked"], cwd=workspace, capture_output=True, text=True)
    if tree.returncode != 0:
        raise NoticesError(f"cargo tree for {root} on {triple} failed:\n{tree.stderr}")
    return crates_from_metadata(metadata, parse_tree(tree.stdout))


def crate_texts(crate: Crate, overrides: dict[tuple[str, str], Override], used: set[tuple[str, str]]) -> tuple[Text, ...]:
    """A non-workspace crate's notice texts: every license-like file it carries, else an override's text, refusing a license off the allow-list. A crate with no file of its own always needs an override, even under a license whose standard text would do, since a crate that ships no file can still carry third-party code whose notice only its repository has (accesskit's Chromium-derived files). Records an override it uses in `used`."""
    owner = f"crate {crate.label()}"
    key = (crate.name, crate.version)
    override = f"tools/lib/licenses/overrides/{crate.name}@{crate.version}.txt"
    if crate.license is None:
        raise NoticesError(f"{owner} declares no SPDX license expression (only a license file), so its license can't be identified; reading one needs support in tools/lib/notices.py")
    check_allowed(parse_expression(crate.license, owner), owner)
    names = license_files(crate.directory)
    if crate.license_file is not None and os.path.basename(crate.license_file) not in names:
        names.append(crate.license_file)
    if names:
        if key in overrides:
            raise NoticesError(f"{owner} carries license files of its own, so {override} isn't needed; delete it")
        return tuple(Text(name=os.path.basename(name), body=read_text(os.path.join(crate.directory, name))) for name in names)
    if key not in overrides:
        raise NoticesError(f"{owner} ({crate.license}) carries no license file; add its notices, from its repository at the published version, as {override}")
    used.add(key)
    return (Text(name=f"{OVERRIDE_TEXT_NAME}, from {overrides[key].source}", body=overrides[key].text),)


def crate_components(crates: list[Crate], overrides: dict[tuple[str, str], Override], used: set[tuple[str, str]]) -> list[Component]:
    """The crates as components: every third-party crate by itself, the workspace's own crates as the one Buckminster component, which each must declare MIT, the repo's license."""
    components: list[Component] = []
    for crate in crates:
        if crate.workspace:
            if crate.license != "MIT":
                raise NoticesError(f"workspace crate {crate.name} declares {crate.license!r}; the engine's crates are MIT, the repo's LICENSE (add `license = \"MIT\"` to its Cargo.toml, as every other engine crate has)")
            continue
        components.append(Component(name=crate.label(), texts=crate_texts(crate, overrides, used)))
    return components


def buckminster_component(version: str) -> Component:
    return Component(name=f"Buckminster {version}", texts=(Text(name="LICENSE", body=read_text(os.path.join(util.repo_root(), "LICENSE"))),))


class _TextOfHtml(html.parser.HTMLParser):
    def __init__(self) -> None:
        super().__init__()
        self.parts: list[str] = []

    def handle_data(self, data: str) -> None:
        self.parts.append(data)


def html_text(markup: str) -> str:
    parser = _TextOfHtml()
    parser.feed(markup)
    parser.close()
    return normalise(re.sub(r"\n[ \t]*\n(?:[ \t]*\n)+", "\n\n", "".join(parser.parts)))


_IN_TREE_LICENSE = re.compile(r"^\s*License: (.+)$", re.MULTILINE)


def rust_std_component(sysroot: str, version: str) -> Component:
    """Rust's standard library, which every Rust binary links (prebuilt, or rebuilt under -Zbuild-std from the same sources): the toolchain's own notices file, and the texts of the licenses its in-tree files name, which the file names without including."""
    doc = os.path.join(sysroot, "share", "doc", "rust")
    path = os.path.join(doc, "COPYRIGHT-library.html")
    if not os.path.isfile(path):
        raise NoticesError(f"the Rust toolchain's standard library notices are missing ({path})")
    with open(path, "r", encoding="utf-8") as handle:
        body = html_text(handle.read())
    # The section itself, not the table of contents above it, which names both headings first. Only the in-tree files' licenses need attaching: each out-of-tree dependency's entry carries its own notice texts, and lists every target's dependencies (an MPL-2.0 one is SGX-only), so its ids aren't checked against ALLOWED.
    in_tree = body.rpartition("In-tree files")[2].partition("Out-of-tree dependencies")[0]
    named = sorted({license for match in _IN_TREE_LICENSE.finditer(in_tree) for license in license_ids(parse_expression(match.group(1), path))})
    if not named:
        raise NoticesError(f"{path}'s 'In-tree files' section names no license; the toolchain's notices layout changed (tools/lib/notices.py)")
    texts = [Text(name="COPYRIGHT-library", body=body)]
    for license in named:
        license_path = os.path.join(doc, "licenses", f"{license}.txt")
        if not os.path.isfile(license_path):
            raise NoticesError(f"{path} names {license}, whose text {license_path} the toolchain doesn't carry")
        texts.append(Text(name=f"{license}.txt", body=read_text(license_path)))
    return Component(name=f"{RUST_STD} {version}", texts=tuple(texts))


def files_component(name: str, directory: str, files: list[str]) -> Component:
    """A component whose notices are named files under `directory`; a missing one is refused, since the declaration and the artifact disagree."""
    texts: list[Text] = []
    for file in files:
        path = os.path.join(directory, file)
        if not os.path.isfile(path):
            raise NoticesError(f"{name}'s notice file {path} is missing")
        texts.append(Text(name=file.replace(os.sep, "/"), body=read_text(path)))
    return Component(name=name, texts=tuple(texts))


def tree_license_files(directory: str) -> list[str]:
    """Every license-like file anywhere under `directory`, relative to it and sorted: for a prebuilt artifact that bundles many projects' sources, where shipping all of them is the safe superset."""
    found: list[str] = []
    for root, dirs, names in os.walk(directory):
        dirs.sort()
        found += [os.path.relpath(os.path.join(root, name), directory) for name in names if _LICENSE_FILE.match(name)]
    return sorted(found)


# The names the native half's fixed components go by, which the smokes look for.
INTER = "Inter (the default font)"
WEBGPU_HEADERS = "WebGPU C headers (webgpu.h, wgpu.h)"
GODOT = "Godot Engine (code ported or vendored from it)"
DEC = "Dec (vendored)"
RUST_STD = "Rust standard library"


_TEXT_CRATE = "buckminster-text"


def inter_component() -> Component:
    return files_component(INTER, os.path.join(util.repo_root(), "src", "text", "fonts"), ["Inter-OFL.txt"])


def font_components(crates: list[Crate]) -> list[Component]:
    """The fonts a build ships, which come with the crates that embed them: the text crate's default font, Inter (src/text/rust/library.rs)."""
    return [inter_component()] if any(crate.name == _TEXT_CRATE for crate in crates) else []


def webgpu_headers_component() -> Component:
    vendor = os.path.join(util.repo_root(), "src", "webgpu-sys", "vendor")
    return files_component(WEBGPU_HEADERS, vendor, license_files(vendor))


@dataclass(frozen=True)
class NativeNotices:
    """The engine's native half for one target, and the overrides it used (which check.py needs, to refuse one nothing uses)."""

    text: str
    used_overrides: frozenset[tuple[str, str]]


def godot_component() -> Component:
    """Godot's MIT license, for the code taken from it: buckminster-core's RID allocator (src/core/rust/rid.rs, ported from rid_owner.h), linked into every native library, and compat-godot's vendored C# value types, which a game may ship without the engine's .NET notices knowing them. One copy of the license, kept with the vendored sources."""
    return files_component(GODOT, os.path.join(util.repo_root(), "src", "compat-godot", "vendor"), ["LICENSE.txt"])


def dec_component() -> Component:
    """Dec's MIT license (it's dual MIT/Unlicense; the engine takes MIT), for the dec package's vendored C# sources, which a game may ship without the engine's .NET notices knowing them."""
    return files_component(DEC, os.path.join(util.repo_root(), "src", "dec", "vendor"), ["LICENSE-MIT"])


def native_notices(cargo: str, roots: tuple[str, ...], triple: str, features: list[str] | None, artifacts: list[Component]) -> NativeNotices:
    """The engine's own notices for one target: its native half (Buckminster, the crates `roots`, the native binaries an output ships, link on `triple`, the first, which holds the engine, with `features` as shipped_crates takes them, Rust std, Inter where the text crate is linked, the WebGPU headers, and the target's prebuilt `artifacts`), Godot, for the code taken from it, and Dec, vendored."""
    overrides = load_overrides(overrides_dir())
    used: set[tuple[str, str]] = set()
    src = os.path.join(util.repo_root(), "src")
    metadata = cargo_metadata(cargo, src, triple)
    crates = shipped_crates(cargo, src, roots[0], triple, features, metadata)
    version = next((crate.version for crate in crates if crate.name == roots[0]), None)
    if version is None:
        raise NoticesError(f"cargo tree for {roots[0]} on {triple} doesn't list {roots[0]} itself")
    for root in roots[1:]:
        crates += [crate for crate in shipped_crates(cargo, src, root, triple, None, metadata) if crate not in crates]
    try:
        std = rust_std_component(rustc.sysroot(cargo), rustc.run(cargo, ["--version"]).split()[1])
    except rustc.RustcError as error:
        raise NoticesError(str(error)) from error
    components = [buckminster_component(version), *crate_components(crates, overrides, used), std, *font_components(crates), webgpu_headers_component(), godot_component(), dec_component(), *artifacts]
    return NativeNotices(text=render(f"Buckminster {version}: third-party notices ({triple})", components), used_overrides=frozenset(used))


# --- wgpu-native ---

# The triple of a simulator on Apple silicon, the only Macs the engine builds the simulator's half on.
IOS_SIMULATOR_TRIPLE = "aarch64-apple-ios-sim"
# The desktop triples the engine supports.
DESKTOP_TRIPLES = ("x86_64-unknown-linux-gnu", "aarch64-unknown-linux-gnu", "x86_64-pc-windows-msvc", "aarch64-pc-windows-msvc", "aarch64-apple-darwin")
# An Android phone's, and the emulator's.
ANDROID_TRIPLES = tuple(processor.triple for processor in androidprocessor.ALL)
# The release triples whose wgpu-native notices are committed (one file each), for each target that ships wgpu-native. The release CI builds each with `cargo build --release --target <triple>` and default features (wgpu-native's Makefile and .github/workflows/cd.yml), which is the resolution shipped_crates reproduces.
WGPU_NATIVE_TRIPLES = (*DESKTOP_TRIPLES, IOS_SIMULATOR_TRIPLE, *ANDROID_TRIPLES)
_WGPU_NATIVE_HEADER = re.compile(r"^wgpu-native (?P<tag>\S+): third-party notices \((?P<triple>[^)]+)\)$")


def wgpu_native_notices_path(triple: str) -> str:
    return os.path.join(util.repo_root(), "src", "webgpu-sys", "wgpu-native-notices", f"{triple}.txt")


def wgpu_native_notices(cargo: str, source: str, tag: str, triple: str) -> str:
    """The notices of the wgpu-native release binary for `triple`, from its source at `tag` (checked out at `source`, crates fetched): wgpu-native itself and every crate it links. Its Rust standard library is the toolchain its rust-toolchain.toml names, whose notices the engine's own Rust standard library entry stands in for."""
    overrides = load_overrides(overrides_dir())
    crates = shipped_crates(cargo, source, "wgpu-native", triple, None, cargo_metadata(cargo, source, triple))
    components = [Component(name=f"wgpu-native {tag}", texts=tuple(Text(name=name, body=read_text(os.path.join(source, name))) for name in license_files(source)))]
    components += [Component(name=crate.label(), texts=crate_texts(crate, overrides, set())) for crate in crates if not crate.workspace]
    return render(f"wgpu-native {tag}: third-party notices ({triple})", components)


def wgpu_native_stamp_problem(tag: str) -> str | None:
    """Why the committed wgpu-native notices don't match the pinned tag, or None when every release triple's file names it."""
    for triple in WGPU_NATIVE_TRIPLES:
        path = wgpu_native_notices_path(triple)
        if not os.path.isfile(path):
            return f"{path} is missing"
        with open(path, "r", encoding="utf-8") as handle:
            match = _WGPU_NATIVE_HEADER.match(handle.readline().rstrip("\n"))
        if match is None or match.group("tag") != tag or match.group("triple") != triple:
            return f"{path} isn't the notices of wgpu-native {tag} for {triple}"
    return None


_OVERRIDE_CARRIER = re.compile(rf"^(?P<name>\S+) (?P<version>\S+)(?: \(git [^)]*\))?: {re.escape(OVERRIDE_TEXT_NAME)}, from ", re.MULTILINE)


def wgpu_native_used_overrides() -> set[tuple[str, str]]:
    """The overrides the committed wgpu-native notices used, read back from their carrier lines: the gate can't rebuild those notices (wgpu-native's source is fetched only at a pin bump), and an override only they use isn't stale."""
    used: set[tuple[str, str]] = set()
    for triple in WGPU_NATIVE_TRIPLES:
        path = wgpu_native_notices_path(triple)
        if os.path.isfile(path):
            with open(path, "r", encoding="utf-8") as handle:
                used |= {(match.group("name"), match.group("version")) for match in _OVERRIDE_CARRIER.finditer(handle.read())}
    return used


def wgpu_native_component(tag: str, triple: str) -> Component:
    """The committed notices of the wgpu-native binary a desktop build copies beside the game, as one component."""
    if (problem := wgpu_native_stamp_problem(tag)) is not None:
        raise NoticesError(f"{problem}; run ./tool.bat notices --wgpu-native and commit the result")
    path = wgpu_native_notices_path(triple)
    if not os.path.isfile(path):
        raise NoticesError(f"no committed wgpu-native notices for {triple} ({path}); add the triple to tools/lib/notices.py WGPU_NATIVE_TRIPLES and run ./tool.bat notices --wgpu-native")
    return Component(name=f"wgpu-native {tag} (the WebGPU implementation, a library beside the game)", texts=(Text(name=os.path.basename(path), body=read_text(path)),))


# --- The .NET half ---


@dataclass(frozen=True)
class ResolvedPacks:
    """What src/Buckminster.Common.props's BuckminsterRecordResolvedPacks target wrote for one executable build: the .NET install's root and each runtime or apphost pack it resolved, as (id, version, directory), the version read from the pack's <id>/<version>/ directory and the id from its .nuspec where it has one."""

    dotnet_root: str
    packs: tuple[tuple[str, str, str], ...]


RESOLVED_PACKS_FILE = "buckminster-resolved-packs.txt"


def read_resolved_packs(path: str) -> ResolvedPacks:
    if not os.path.isfile(path):
        raise NoticesError(f"{path} is missing: the executable's build didn't run src/Buckminster.Common.props's BuckminsterRecordResolvedPacks target")
    dotnet_root = ""
    packs: list[tuple[str, str, str]] = []
    with open(path, "r", encoding="utf-8") as handle:
        for line in handle.read().splitlines():
            fields = line.split("|")
            if fields[0] == "root" and len(fields) == 2:
                dotnet_root = fields[1]
            elif fields[0] == "pack" and len(fields) == 2:
                directory = os.path.normpath(fields[1])
                packs.append((_pack_id(directory), os.path.basename(directory), directory))
            elif line.strip():
                raise NoticesError(f"{path}: can't read the line {line!r}")
    if not dotnet_root:
        raise NoticesError(f"{path} names no .NET root")
    return ResolvedPacks(dotnet_root=dotnet_root, packs=tuple(sorted(set(packs))))


def _pack_id(directory: str) -> str:
    """A pack's id: its .nuspec's, where it has one (the package cache lowercases the directory), else its <id>/ directory's name."""
    nuspecs = sorted(name for name in os.listdir(directory) if name.endswith(".nuspec")) if os.path.isdir(directory) else []
    if nuspecs:
        for element in ElementTree.parse(os.path.join(directory, nuspecs[0])).getroot().iter():
            if element.tag.rpartition("}")[2] == "id" and (element.text or "").strip():
                return (element.text or "").strip()
    return os.path.basename(os.path.dirname(directory))


def pack_components(resolved: ResolvedPacks) -> list[Component]:
    """The runtime and apphost packs as components. A pack downloaded as a package carries its notices; a pack bundled in the .NET install carries none, and the install's own notices cover it."""
    components: list[Component] = []
    root = os.path.abspath(resolved.dotnet_root)
    for pack_id, version, directory in resolved.packs:
        if not os.path.isdir(directory):
            raise NoticesError(f".NET pack {pack_id} {version} isn't at {directory}, where the build resolved it")
        files = license_files(directory)
        if files:
            components.append(files_component(f"{pack_id} {version}", directory, files))
            continue
        if not os.path.abspath(directory).startswith(root.rstrip(os.sep) + os.sep):
            raise NoticesError(f".NET pack {pack_id} {version} at {directory} carries no license file and isn't part of the .NET install at {resolved.dotnet_root}")
        components.append(files_component(f"{pack_id} {version} (part of .NET)", resolved.dotnet_root, dotnet_install_notice_files(resolved.dotnet_root)))
    return components


def dotnet_install_notice_files(dotnet_root: str) -> list[str]:
    files = license_files(dotnet_root)
    if not files:
        raise NoticesError(f"the .NET install at {dotnet_root} carries no LICENSE.txt or ThirdPartyNotices.txt")
    return sorted(files)


_SHIPPING_ASSETS = ("runtime", "native", "resource", "runtimeTargets", "contentFiles")


def shipped_packages(assets: dict[str, object]) -> list[tuple[str, str]]:
    """(id, version) of each package in a project.assets.json whose assets reach the output: runtime, native, resource or content files for the build's target (its RID-specific one when there is one). Build-only packages (analyzers, MSBuild tasks, SDK packs) don't ship, as proc-macros don't."""
    targets = _json_object(assets["targets"], "project.assets.json's targets")
    keys = sorted(targets)
    target = _json_object(targets[next((key for key in keys if "/" in key), keys[0])], "a project.assets.json target")
    shipped: list[tuple[str, str]] = []
    for key, value in sorted(target.items()):
        entry = _json_object(value, f"project.assets.json's {key}")
        if entry.get("type") != "package":
            continue
        if any(not path.endswith("_._") for kind in _SHIPPING_ASSETS if kind in entry for path in _json_object(entry[kind], f"{key}'s {kind}")):
            name, _, version = key.partition("/")
            shipped.append((name, version))
    return shipped


def restored_packages(extensions_dir: str) -> tuple[list[str], list[tuple[str, str]]]:
    """What the restore in `extensions_dir` (an executable's MSBuildProjectExtensionsPath) recorded in its project.assets.json: the package folders, in the order NuGet searched them, and the packages that ship (shipped_packages)."""
    with open(os.path.join(extensions_dir, "project.assets.json"), "r", encoding="utf-8") as handle:
        assets = _json_object(json.load(handle), "project.assets.json")
    folders = _json_object(assets.get("packageFolders", {}), "project.assets.json's packageFolders")
    if not folders:
        raise NoticesError(f"{extensions_dir}/project.assets.json names no package folder")
    return list(folders), shipped_packages(assets)


def package_directory(package_folders: list[str], name: str, version: str) -> str:
    """Where a restored package is: the first of `package_folders` holding it."""
    candidates = [os.path.join(folder, name.lower(), version.lower()) for folder in package_folders]
    directory = next((candidate for candidate in candidates if os.path.isfile(os.path.join(candidate, f"{name.lower()}.nuspec"))), None)
    if directory is None:
        raise NoticesError(f"NuGet package {name} {version}: no {name.lower()}.nuspec in any package folder the restore used ({', '.join(package_folders)})")
    return directory


@dataclass(frozen=True)
class NugetLicense:
    """A project's statement of the license of a NuGet package it ships, one entry of project.xml's <nugetLicenses>, for a package whose own say isn't enough for package_component."""

    id: str
    # An SPDX id where there is one, else any name; not held to ALLOWED.
    license: str
    # The version it was written for: needed only for a package that says nothing about its license, which is then all there is to notice a change by.
    version: str | None
    # The license text's file, relative to the project's folder.
    file: str


@dataclass(frozen=True)
class StatedLicense:
    """A project's NugetLicense with its file read, which the build checks against the package (package_component)."""

    entry: NugetLicense
    # The entry's file's text, normalised.
    text: str


@dataclass(frozen=True)
class _PackageLicense:
    """What a NuGet package says about its license."""

    directory: str
    # Its .nuspec's `<license type="expression">`; a license URL counts as saying nothing, since the page behind it can change while it doesn't.
    expression: str | None
    # The file its .nuspec names as its license (`<license type="file">`), as written there.
    declared: str | None
    # The files holding its license's text, relative to `directory` with /: `declared` when it's there, else those named like a license (_nuget_license_files). Empty when it includes none.
    texts: tuple[str, ...]
    # Every notice file it carries, which all ship.
    files: tuple[str, ...]


# A NuGet package's license files, whose names vary more than a crate's: `license` anywhere in a text file's name (dotnet_library_license.txt), or what a crate's are called.
_NUGET_LICENSE_FILE = re.compile(r"LICEN[CS]E.*|COPYING.*|COPYRIGHT.*|UNLICENSE.*|.*LICEN[CS]E[^.]*(\.(txt|md|html?|rtf))?", re.IGNORECASE)
# Notices about what a package includes, whose names can hold the word too.
_NUGET_NOTICE_FILE = re.compile(r"NOTICE.*|.*(THIRD|3RD)[-_. ]?PARTY.*", re.IGNORECASE)
# A folder some packages hold their license in, a slip in packing it (LICENSE.txt/LICENSE).
_NUGET_LICENSE_FOLDER = re.compile(r"LICEN[CS]E(\.(txt|md))?", re.IGNORECASE)


def _nuget_license_files(directory: str) -> list[str]:
    folders = ["", *(f"{name}/" for name in sorted(os.listdir(directory)) if _NUGET_LICENSE_FOLDER.fullmatch(name) and os.path.isdir(os.path.join(directory, name)))]
    found = [folder + name for folder in folders for name in sorted(os.listdir(os.path.join(directory, folder))) if _NUGET_LICENSE_FILE.fullmatch(name) and not _NUGET_NOTICE_FILE.fullmatch(name)]
    return [file for file in found if os.path.isfile(os.path.join(directory, *file.split("/")))]


def _find_declared(directory: str, declared: str) -> str | None:
    """The package's file that its .nuspec calls `declared`, by the name it has on disk, or None when there is none. Written with either separator, and matched in any case, since most packages are made on Windows and this must come out the same everywhere."""
    found: list[str] = []
    for part in declared.replace("\\", "/").split("/"):
        if part in ("", "."):
            continue
        here = os.path.join(directory, *found)
        names = sorted(os.listdir(here)) if os.path.isdir(here) else []
        match = next((name for name in names if name == part), next((name for name in names if name.casefold() == part.casefold()), None))
        if match is None:
            return None
        found.append(match)
    return "/".join(found) if os.path.isfile(os.path.join(directory, *found)) else None


def _read_package_license(package_folders: list[str], name: str, version: str, owner: str) -> _PackageLicense:
    directory = package_directory(package_folders, name, version)
    expression: str | None = None
    declared: str | None = None
    for element in ElementTree.parse(os.path.join(directory, f"{name.lower()}.nuspec")).getroot().iter():
        if element.tag.rpartition("}")[2] == "license":
            value = (element.text or "").strip()
            if element.get("type") == "expression":
                expression = value or None
            elif element.get("type") == "file":
                declared = value or None
            else:
                raise NoticesError(f"{owner} declares its license as a {element.get('type')!r}, which isn't a kind NuGet has")
    named = _find_declared(directory, declared) if declared is not None else None
    texts = [named] if named is not None else _nuget_license_files(directory)
    return _PackageLicense(directory=directory, expression=expression, declared=declared, texts=tuple(texts), files=tuple(sorted({*license_files(directory), *_nuget_license_files(directory), *texts})))


def _identification_problem(package: _PackageLicense, owner: str) -> str | None:
    """Why a package doesn't say enough by itself, or None when it does: it names a license the engine takes and carries a license or notice file."""
    if package.expression is None:
        if package.texts:
            said = "only includes its text"
        elif package.declared is not None:
            said = f"points at {package.declared}, which it doesn't include"
        else:
            said = "links to it at most"
        return f"{owner} doesn't name its license as an SPDX expression ({said}), so it can't be identified"
    try:
        check_allowed(parse_expression(package.expression, owner), owner)
    except NoticesError as error:
        return str(error)
    if not package.files:
        return f"{owner} ({package.expression}) carries no license file, so its notices can't be shipped"
    return None


# A copyright statement's marker and the year, range or list of years right after it. No other year goes, not even on the same line: a license can expire, and one saved without line breaks is all one line.
_COPYRIGHT_YEARS = re.compile(r"(copyright(?:\s*(?:\(c\)|\u00a9))?|\(c\)|\u00a9)[\s:,]*(?:19|20)\d\d\b(?:\s*(?:[-\u2013]|to)\s*(?:(?:19|20)?\d\d|present)\b|\s*,\s*(?:19|20)\d\d\b)*\+?", re.IGNORECASE)


def _license_words(text: str) -> str:
    """A license text as two copies of it are compared: without spacing, line breaks, or its copyright statements' years, which change with releases while the license doesn't."""
    return " ".join(_COPYRIGHT_YEARS.sub(r"\1 ", " ".join(text.split())).split())


def _paths(package: _PackageLicense) -> str:
    return " and ".join(os.path.join(package.directory, *file.split("/")) for file in package.texts)


def _suggested_entry(package: _PackageLicense, name: str, version: str) -> str:
    """How to state the license of a package that the project doesn't yet."""
    pinned = f"<version>{version}</version>" if package.expression is None and not package.texts else ""
    text = f"a copy of {_paths(package)}" if package.texts else "the license's text, from where the package is developed"
    return f"<li><id>{name}</id>{pinned}<license>{package.expression or 'its name'}</license><file>licenses/{name}.txt</file></li>, with that file holding {text}"


def _check_stated(package: _PackageLicense, stated: StatedLicense, version: str, owner: str) -> None:
    """Refuses a statement that what the package itself says no longer matches."""
    entry = stated.entry
    if package.expression is not None and " ".join(package.expression.split()).casefold() != " ".join(entry.license.split()).casefold():
        raise NoticesError(f"{owner} says its license is {package.expression}, but project.xml says {entry.license}: read its license, then correct the entry's <license> and {entry.file}")
    if package.texts and " ".join(_license_words(read_text(os.path.join(package.directory, *file.split("/")))) for file in package.texts) != _license_words(stated.text):
        raise NoticesError(f"{owner} includes a license that isn't the one in {entry.file}: read {_paths(package)}, then copy {'it' if len(package.texts) == 1 else 'them, in that order,'} into {entry.file} and check the entry's <license> ({entry.license})")
    if package.expression is None and not package.texts and (entry.version is None or entry.version.casefold() != version.casefold()):
        was = "needs" if entry.version is None else f"was for {entry.version}, and needs"
        raise NoticesError(f"{owner} neither names its license nor includes its text, so nothing would show if it changed: its entry in project.xml {was} the version you looked the license up for, <version>{version}</version>")


def package_component(package_folders: list[str], name: str, version: str, stated: StatedLicense | None) -> tuple[Component, list[str]]:
    """A NuGet package's notices, and warnings about the project's entry for it. The package is identified by its .nuspec's SPDX `<license type="expression">` and must carry a license-like file; where it falls short, the project's statement of its license, `stated`, stands in, as long as it matches whatever the package does say. Every notice file of the package's ships, and the project's text beside them when none of them is its license."""
    owner = f"NuGet package {name} {version}"
    package = _read_package_license(package_folders, name, version, owner)
    component = files_component(f"{name} {version}", package.directory, list(package.files))
    problem = _identification_problem(package, owner)
    if stated is None:
        if problem is not None:
            raise NoticesError(f"{problem}. To state it: {_suggested_entry(package, name, version)}")
        return component, []
    entry = stated.entry
    # A package identified by its name alone still lacks its license's text, which the entry then adds.
    if problem is None and package.texts:
        return component, [f"project.xml's <nugetLicenses> has an entry for {entry.id}, which {owner} doesn't need: it names its license, {package.expression}, and includes the text. Delete the entry, and {entry.file} if no other entry names it."]
    _check_stated(package, stated, version, owner)
    warnings: list[str] = []
    if entry.version is not None and (package.expression is not None or package.texts):
        warnings.append(f"project.xml's <nugetLicenses> gives a <version> for {entry.id}, which it doesn't need: {owner} says enough about its license to notice a change by. Delete the <version>.")
    texts = component.texts if package.texts else (*component.texts, Text(name=entry.file, body=stated.text))
    return Component(name=f"{name} {version} ({entry.license}, as the game's project states)", texts=texts), warnings


def _nuget_components(package_folders: list[str], packages: list[tuple[str, str]], licenses: tuple[StatedLicense, ...]) -> tuple[list[Component], list[str]]:
    """Every shipped NuGet package's notices, and the warnings about the project's entries. Refuses all the packages it must at once, so they can be fixed together. An entry for a package that isn't among them is passed over, though config nothing reads is refused elsewhere: another platform's build may ship it, and one build can't tell. Only a refusal lists those, since one may be a misspelling of what it refuses."""
    by_id = {stated.entry.id.casefold(): stated for stated in licenses}
    components: list[Component] = []
    warnings: list[str] = []
    refusals: list[str] = []
    for name, version in packages:
        try:
            component, found = package_component(package_folders, name, version, by_id.get(name.casefold()))
        except NoticesError as error:
            refusals.append(str(error))
            continue
        components.append(component)
        warnings += found
    if refusals:
        shipped = {name.casefold() for name, _ in packages}
        unmatched = [stated.entry.id for stated in licenses if stated.entry.id.casefold() not in shipped]
        lines = ["the game ships NuGet packages whose licenses need a look:", *(f"  - {refusal}" for refusal in refusals), "A project states a package's license in project.xml's <nugetLicenses> (ARCHITECTURE.md \"Projects\")."]
        if unmatched:
            lines.append(f"Its entries for packages this build doesn't ship, in case one is misspelled: {', '.join(unmatched)}.")
        raise NoticesError("\n".join(lines))
    return components, warnings


@dataclass(frozen=True)
class GameNotices:
    """What a game brings to its outputs' notices, from its project."""

    # Its notices file (game_notices), or None when it has no license files.
    own: str | None
    # What it states of its NuGet packages' licenses.
    nuget: tuple[StatedLicense, ...]


# For an executable of the engine's own.
NO_GAME = GameNotices(own=None, nuget=())


def dotnet_notices(extensions_dir: str, title: str, licenses: tuple[StatedLicense, ...]) -> tuple[str, list[str]]:
    """The .NET half for one executable build, from its restore's project.assets.json and the packs record beside it in `extensions_dir` (its MSBuildProjectExtensionsPath), and the warnings about `licenses`, what the project states of its NuGet packages' licenses."""
    package_folders, shipped = restored_packages(extensions_dir)
    components = pack_components(read_resolved_packs(os.path.join(extensions_dir, RESOLVED_PACKS_FILE)))
    packages, warnings = _nuget_components(package_folders, shipped, licenses)
    return render(title, [*components, *packages]), warnings


# Where an output carries its notices: one file per producer, the engine's native half, the .NET build's and the game's own license files, so none collides with another.
NOTICES_DIR = "notices"
ENGINE_NOTICES = "buckminster.txt"
DOTNET_NOTICES = "dotnet.txt"
GAME_NOTICES = "game.txt"


def write_output(output_dir: str, extensions_dir: str, title: str, engine: str | None, game: GameNotices) -> None:
    """Writes an output's notices under `output_dir`/NOTICES_DIR, the one place every output (a desktop build, a web publish, an export) gets them from: what its .NET build resolved, from the restore in `extensions_dir` (dotnet_notices); when `engine` names the engine's native half, a copy of it (a desktop output passes None: src/NativeDesktop.props copies that half into it); and the game's own notices, `game`'s, or none, when a stale file from an earlier build goes, since outputs are built incrementally. An entry of the project's that a NuGet package doesn't need prints a warning. `title` names the output. Raises NoticesError."""
    dotnet_text, warnings = dotnet_notices(extensions_dir, f"{title}: .NET notices", game.nuget)
    for warning in warnings:
        print(f"Warning: {warning}")
    target = os.path.join(output_dir, NOTICES_DIR)
    if engine is not None:
        os.makedirs(target, exist_ok=True)
        shutil.copyfile(engine, os.path.join(target, ENGINE_NOTICES))
    write_if_changed(os.path.join(target, DOTNET_NOTICES), dotnet_text)
    game_path = os.path.join(target, GAME_NOTICES)
    if game.own is not None:
        write_if_changed(game_path, game.own)
    elif os.path.exists(game_path):
        os.remove(game_path)


# --- A game's own license files ---


# A game's license files, by name, in any case: the whole stem one of these words, then a .txt, .md, .html or .rtf extension, with at most one qualifier before it (License.txt, LICENSE.Betsy.md, LICENSE-CC-BY-4.0.txt), or no extension, with at most one qualifier that holds no dot (LICENSE, LICENSE-MIT) or an upper-case one after a dot (COPYING.LESSER). Its own pattern rather than _LICENSE_FILE's prefix match, which is written for a crate's top level and in a game's tree would take assets (notice_board.png, credits.png) and leftovers (LICENSE.txt.bak).
_GAME_LICENSE_STEM = r"(?i:LICEN[CS]E|COPYING|COPYRIGHT|NOTICES?|UNLICENSE|THIRD[-_ ]?PARTY[-_ ]?NOTICES|CREDITS|ATTRIBUTIONS?|AUTHORS|OFL)"
_GAME_LICENSE_FILE = re.compile(rf"^{_GAME_LICENSE_STEM}(?:(?i:[-_. ][A-Z0-9][A-Z0-9. -]*)?(?i:\.(?:txt|md|html?|rtf))|(?i:[-_][A-Z0-9-]+)?|\.[A-Z][A-Z0-9-]*)$")
# A text file named like a license that the pattern doesn't take, which would otherwise not ship without a word. Not "notice" or "credit", which name game data as often (notice_board.txt).
_GAME_LICENSE_WORD = re.compile(r"licen[cs]e|copying|copyright|attribution|third.?party", re.IGNORECASE)
_TEXT_EXTENSIONS = ("", ".txt", ".md", ".html", ".htm", ".rtf")


def is_game_license_file(name: str) -> bool:
    return _GAME_LICENSE_FILE.match(name) is not None


def is_near_game_license_file(name: str) -> bool:
    """Whether a file isn't a game license file by name (is_game_license_file) but reads like one: a text file with a license word in its name (MyLicense.txt, readme-license.txt), which a game's tooling refuses rather than leave unshipped."""
    return not is_game_license_file(name) and os.path.splitext(name)[1].lower() in _TEXT_EXTENSIONS and _GAME_LICENSE_WORD.search(name) is not None


def read_game_license(path: str, shown: str) -> str:
    """A game's license file's text, as its author wrote it (_decode). Unlike read_text it refuses a file holding control characters, an asset whose name matched by accident (LICENSE.PNG), and an empty one, naming the file as `shown`, since a game's are matched by name across its whole tree."""
    with open(path, "rb") as handle:
        data = handle.read()
    try:
        text = _decode(data)
    except UnicodeDecodeError:
        raise NoticesError(f"{shown} isn't text: a license file must be plain text, saved as UTF-8") from None
    if any(ord(character) < 32 and character not in "\t\n\r\f" for character in text):
        raise NoticesError(f"{shown} isn't text: a license file must be plain text, saved as UTF-8; if it's an asset, rename it, since its name is a license file's")
    if not normalise(text).strip():
        raise NoticesError(f"{shown} is empty: write the credits for the files beside it, or delete it")
    return normalise(text)


def game_notices(title: str, files: dict[str, dict[str, str]]) -> str | None:
    """The game's notices file, from its license files' texts by folder (`files`: a folder's project-relative path, with / on every host, to its license files' names and texts), or None when it has none."""
    if not files:
        return None
    return render(title, [Component(folder, tuple(Text(name, body) for name, body in sorted(texts.items()))) for folder, texts in sorted(files.items())])


def native_notices_path(native_dir: str) -> str:
    """Beside a native library in `native_dir`: the desktop one, where src/NativeDesktop.props names it for every desktop executable to carry, or the web archive, whose publishes copy it. The dev web build writes it beside the default variant's archive; the threaded build links the same crates and std sources, so every dev web variant's publish copies that one."""
    return os.path.join(native_dir, NOTICES_DIR, ENGINE_NOTICES)


DESKTOP_ROOT = "buckminster-host-desktop"
WEB_ROOT = "buckminster-wasm-root"
WEB_TRIPLE = "wasm32-unknown-emscripten"
IOS_ROOT = "buckminster-host-ios"
# The iOS app's executable, which starts .NET.
IOS_LAUNCHER = "buckminster-launcher-ios"
ANDROID_ROOT = "buckminster-host-android"


def gate(cargo: str, wgpu_native_tag: str) -> list[str]:
    """check.py's license gate, for every supported target whatever the host, so a crate whose license can't be identified fails on the commit that adds it rather than on the first build for that platform: each target's crates resolve to notices, every override is used by one, and the committed wgpu-native notices match the pin. Returns the problems. Fetches each target's crates, as a build for it would."""
    src = os.path.join(util.repo_root(), "src")
    overrides = load_overrides(overrides_dir())
    used = wgpu_native_used_overrides()
    problems: list[str] = []
    for root, triple in [*[(DESKTOP_ROOT, triple) for triple in DESKTOP_TRIPLES], (WEB_ROOT, WEB_TRIPLE), (IOS_ROOT, IOS_SIMULATOR_TRIPLE), (IOS_LAUNCHER, IOS_SIMULATOR_TRIPLE), *[(ANDROID_ROOT, triple) for triple in ANDROID_TRIPLES]]:
        try:
            crates = shipped_crates(cargo, src, root, triple, None, cargo_metadata(cargo, src, triple))
        except NoticesError as error:
            problems.append(f"{triple}: {error}")
            continue
        # One crate at a time, so the gate reports every crate it refuses rather than the first.
        for crate in crates:
            try:
                crate_components([crate], overrides, used)
            except NoticesError as error:
                problems.append(f"{triple}: {error}")
    problems += stale_overrides(overrides, used)
    if (problem := wgpu_native_stamp_problem(wgpu_native_tag)) is not None:
        problems.append(f"{problem}; run ./tool.bat notices --wgpu-native and commit the result")
    return problems


# What a smoke expects each output's notices to carry, beyond the files existing, as the starts of carrier lines (`<component>: <text>`): the parts every output carries with the texts that are easiest to lose, and per platform the prebuilt ones and the .NET pack it ships.
_NATIVE_EXPECTED = ["Buckminster ", f"{RUST_STD} ", f"{WEBGPU_HEADERS}: LICENSE-webgpu-headers", f"{GODOT}: LICENSE.txt", f"{DEC}: LICENSE-MIT"]
# Inter's carrier, which ships with the text crate (font_components): in every dev output, which links every package; an export carries it only when its project's packages include text.
INTER_EXPECTED = f"{INTER}: Inter-OFL.txt"
DESKTOP_EXPECTED = {ENGINE_NOTICES: [*_NATIVE_EXPECTED, INTER_EXPECTED, "wgpu-native "], DOTNET_NOTICES: ["Microsoft.NETCore.App.Host."]}
WEB_EXPORT_EXPECTED = {ENGINE_NOTICES: [*_NATIVE_EXPECTED, "Emscripten ", "emdawnwebgpu "], DOTNET_NOTICES: ["Microsoft.NETCore.App.Runtime."]}
WEB_EXPECTED = {ENGINE_NOTICES: [*WEB_EXPORT_EXPECTED[ENGINE_NOTICES], INTER_EXPECTED], DOTNET_NOTICES: WEB_EXPORT_EXPECTED[DOTNET_NOTICES]}
# A desktop export is self-contained: it ships the .NET runtime pack, whose notices no .NET install of the player's covers, beside the apphost.
DESKTOP_EXPORT_EXPECTED = {ENGINE_NOTICES: [*_NATIVE_EXPECTED, "wgpu-native "], DOTNET_NOTICES: ["Microsoft.NETCore.App.Host.", "Microsoft.NETCore.App.Runtime."]}
IOS_EXPECTED = {ENGINE_NOTICES: [*_NATIVE_EXPECTED, INTER_EXPECTED, "wgpu-native "], DOTNET_NOTICES: ["Microsoft.NETCore.App.Runtime."]}
ANDROID_EXPORT_EXPECTED = {ENGINE_NOTICES: [*_NATIVE_EXPECTED, "wgpu-native "], DOTNET_NOTICES: ["Microsoft.NETCore.App.Runtime.", "Microsoft.Android.Runtime."]}
ANDROID_EXPECTED = {ENGINE_NOTICES: [*ANDROID_EXPORT_EXPECTED[ENGINE_NOTICES], INTER_EXPECTED], DOTNET_NOTICES: ANDROID_EXPORT_EXPECTED[DOTNET_NOTICES]}
# Texts a carrier must have, by a regex over its whole line: std's license texts (named, not included, by its notices file) and the runtime pack's third-party notices.
_STD_TEXT = re.compile(rf"^{RUST_STD} \S+: Apache-2\.0\.txt$", re.MULTILINE)
_RUNTIME_THIRD_PARTY = re.compile(r"^Microsoft\.NETCore\.App\.Runtime\.\S+ \S+: THIRD-PARTY-NOTICES\.TXT$", re.MULTILINE | re.IGNORECASE)


def output_problems(directory: str, expected: dict[str, list[str]], game: GameNotices) -> list[str]:
    """Why an output's notices/ (under `directory`) isn't what the smokes expect: a file missing, a part it should name absent, or the game's own notices not `game`'s."""
    problems: list[str] = []
    game_path = os.path.join(directory, NOTICES_DIR, GAME_NOTICES)
    if game.own is None and os.path.exists(game_path):
        problems.append(f"{game_path} is there, though the project has no license files")
    elif game.own is not None:
        if not os.path.isfile(game_path):
            problems.append(f"{game_path} is missing")
        else:
            with open(game_path, "r", encoding="utf-8", newline="") as handle:
                if handle.read() != game.own:
                    problems.append(f"{game_path} isn't the project's license files as they are now")
    for file, parts in expected.items():
        path = os.path.join(directory, NOTICES_DIR, file)
        if not os.path.isfile(path):
            problems.append(f"{path} is missing")
            continue
        with open(path, "r", encoding="utf-8") as handle:
            text = handle.read()
        problems += [f"{path} doesn't name {part!r}" for part in parts if f"\n{part}" not in text]
        if file == ENGINE_NOTICES and not _STD_TEXT.search(text):
            problems.append(f"{path} lacks the Rust standard library's license texts")
        if file == DOTNET_NOTICES and "Microsoft.NETCore.App.Runtime." in parts and not _RUNTIME_THIRD_PARTY.search(text):
            problems.append(f"{path} lacks the .NET runtime pack's third-party notices")
    return problems
