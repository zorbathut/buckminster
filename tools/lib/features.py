"""Experimental features: what a package declares in its package.xml (the current features, and the graduated and removed ones with the engine version that changed them), the C# diagnostic IDs derived from them, and the grace window a project's stale opt-in gets, measured against the engine's version. The one home of these rules: projectgen, the generated engine-side files and the meta-tests all derive from here (ARCHITECTURE.md "Experimental features")."""

import os
import re
import xml.etree.ElementTree as ElementTree
from dataclasses import dataclass
from typing import Callable

from lib import strictxml

# A feature's name: PascalCase, so it is a C# identifier (its constant in <Package>Features) and an XML name (its key in <graduated> and <removed>).
_FEATURE_NAME = re.compile(r"[A-Z][A-Za-z0-9]*")
_VERSION = re.compile(r"(\d+)\.(\d+)\.(\d+)(-[0-9A-Za-z.-]+)?")
# The workspace version in src/Cargo.toml, matched as src/Directory.Build.props matches it for the C# assemblies (features_test pins the two together).
_CARGO_VERSION = re.compile(r'\[workspace\.package\]\s+version = "([^"]+)"')
# The diagnostic ID's prefix; the rest is the package's PascalCased name and the feature's.
ID_PREFIX = "BUCKX_"


@dataclass(frozen=True, order=True)
class Version:
    """An engine version's numbers. A prerelease suffix (0.0.1-dev) is dropped: a development build counts as the release it leads to."""

    major: int
    minor: int
    patch: int

    def __str__(self) -> str:
        return f"{self.major}.{self.minor}.{self.patch}"


def parse_version(text: str) -> Version | None:
    """`text` as a version, or None when it isn't one (X.Y.Z, optionally with a prerelease suffix)."""
    match = _VERSION.fullmatch(text)
    if match is None:
        return None
    return Version(int(match.group(1)), int(match.group(2)), int(match.group(3)))


def engine_version(engine_root: str) -> Version:
    """The engine's version, from src/Cargo.toml's [workspace.package], the one both languages read."""
    path = os.path.join(engine_root, "src", "Cargo.toml")
    with open(path, encoding="utf-8") as handle:
        match = _CARGO_VERSION.search(handle.read())
    if match is None:
        raise ValueError(f"{path}: no version = \"...\" right after [workspace.package]")
    version = parse_version(match.group(1))
    if version is None:
        raise ValueError(f"{path}: the workspace version '{match.group(1)}' isn't X.Y.Z")
    return version


def _release_unit(version: Version) -> tuple[int, int]:
    # What a release can break in: the minor version while in v0, the major from 1.0 on.
    return (0, version.minor) if version.major == 0 else (version.major, 0)


def in_grace(changed: Version, engine: Version) -> bool:
    """Whether a project's opt-in for a feature graduated or removed in `changed` still only warns under `engine`: through the release unit after the one it changed in (owner rule, 2026-12-18).

    1.0 follows every 0.x, since which 0.x is the last isn't known ahead: a record from the last 0.x warns through 1.x as it should, and one from the 0.x before it does too, a unit longer than the rule, where it would have been refused already had the engine released the 0.x between."""
    unit = _release_unit(changed)
    if unit[0] == 0 and _release_unit(engine) == (1, 0):
        return True
    following = (unit[0], unit[1] + 1) if unit[0] == 0 else (unit[0] + 1, 0)
    return _release_unit(engine) <= following


def pascal_package(package: str) -> str:
    """A package's name as it appears in C#: `ui-reactive` is UiReactive."""
    return "".join(part[:1].upper() + part[1:] for part in package.split("-"))


def diagnostic_id(package: str, feature: str) -> str:
    """The C# diagnostic ID of a package's feature, the ID its items' [Experimental] carry and a project's opt-in suppresses."""
    return f"{ID_PREFIX}{pascal_package(package)}_{feature}"


def constants_class(package: str) -> str:
    """The generated class holding a package's feature IDs as constants, which its items' [Experimental] name."""
    return f"{pascal_package(package)}Features"


@dataclass(frozen=True)
class Features:
    """A package's declared features. Graduated and removed ones keep the engine version that changed them, until their grace window closes."""

    current: tuple[str, ...]
    graduated: tuple[tuple[str, Version], ...]
    removed: tuple[tuple[str, Version], ...]


NONE = Features(current=(), graduated=(), removed=())

FIELDS = {"experimental", "graduated", "removed"}


def parse(reader: strictxml.Reader, fields: dict[str, ElementTree.Element], engine: Version, fail: Callable[[str], Exception]) -> Features:
    """The features a package.xml's fields declare (FIELDS, each optional), refusing a malformed name or version, a name declared twice, a version later than the engine's, and a record whose grace window under `engine` has closed, which is to be deleted."""
    seen: set[str] = set()

    def name(feature: str, where: str) -> str:
        if not _FEATURE_NAME.fullmatch(feature):
            raise fail(f"{where}: feature '{feature}' must be PascalCase, like TimestampQueries")
        if feature in seen:
            raise fail(f"{where}: feature '{feature}' is declared twice; a feature is current, graduated or removed, once")
        seen.add(feature)
        return feature

    def records(tag: str) -> tuple[tuple[str, Version], ...]:
        if tag not in fields:
            return ()
        result: list[tuple[str, Version]] = []
        for feature, text in reader.mapping(fields[tag], "").items():
            name(feature, f"<{tag}>")
            version = parse_version(text)
            if version is None:
                raise fail(f"<{tag}>: <{feature}>{text}</{feature}> must be the engine version it {tag} in, like 0.1.0")
            if version > engine:
                raise fail(f"<{tag}>: <{feature}>{text}</{feature}> is later than the engine's version, {engine}")
            if not in_grace(version, engine):
                raise fail(f"<{tag}>: feature '{feature}' {tag} in {version}, and its grace window closed under {engine}; delete the record, since projects naming it are refused either way")
            result.append((feature, version))
        return tuple(result)

    current = tuple(name(feature, "<experimental>") for feature in reader.items(fields["experimental"], "")) if "experimental" in fields else ()
    return Features(current=current, graduated=records("graduated"), removed=records("removed"))
