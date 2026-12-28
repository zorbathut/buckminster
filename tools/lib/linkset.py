"""Which engine Rust crates a native build links. A package's Rust half is the crate beside its cs/ project (src/<module>/Cargo.toml, the convention src/Directory.Build.props detects as BuckminsterHasRustHalf), and each executor root (EXECUTOR_ROOTS) has one cargo feature per such package, named as the package, which links that crate. An export asks for the Rust halves of its project's package closure (link_features); every other build takes the roots' default, every package. A package the root links whatever the features say, its floor (its plain dependencies and what they pull in, which should be what its own code uses), has an empty feature.

`./tool.bat check` holds each root's features to that shape (gate), since nothing else would notice a package added without its feature, which every export would then silently leave out. It can't tell a floor package the root's code needs from one made a plain dependency needlessly, which links more than it must and is otherwise harmless. After its publish, an export checks that no engine assembly ships whose package's Rust it left out (unlinked_packages): an assembly reached around project.xml (a Directory.Build.props, an import) would otherwise ship calling exports its library lacks."""

import dataclasses
import json
import os
import subprocess
from typing import cast

from lib import notices
from lib import projectgen
from lib import rustc

# The crates the tool builds native libraries from, each with the triple it builds for (None: the host's).
EXECUTOR_ROOTS: tuple[tuple[str, str | None], ...] = ((notices.DESKTOP_ROOT, None), (notices.WEB_ROOT, notices.WEB_TRIPLE), (notices.IOS_ROOT, notices.IOS_SIMULATOR_TRIPLE), *((notices.ANDROID_ROOT, triple) for triple in notices.ANDROID_TRIPLES))
# A root's features that aren't packages: its own switches, which no default may turn on.
_OWN_FEATURES = frozenset({"default", "ffi-dump"})


class LinkSetError(Exception):
    """cargo couldn't describe the roots; the message says why."""


def rust_half(package: projectgen.Package) -> str:
    """Where the package's Rust half would be: the Cargo.toml beside its cs/ project."""
    return os.path.join(os.path.dirname(os.path.dirname(package.project)), "Cargo.toml")


def has_rust_half(package: projectgen.Package) -> bool:
    return os.path.isfile(rust_half(package))


def package_assembly(package: projectgen.Package) -> str:
    """The package's assembly name: its csproj's stem, since engine projects don't override AssemblyName."""
    return os.path.splitext(os.path.basename(package.project))[0]


def _ships(assembly: str, shipped: set[str]) -> bool:
    # A web export's file names carry a fingerprint before the extension (Buckminster.Core.3shg664ghc).
    return assembly in shipped or any(name.rsplit(".", 1)[0] == assembly for name in shipped)


def unlinked_packages(packages: dict[str, projectgen.Package], shipped: set[str], linked: set[str]) -> list[str]:
    """The packages with a Rust half whose assembly is among `shipped` (file names without their extension) though they aren't among `linked`, the packages whose Rust the build linked, sorted."""
    return sorted(name for name, package in packages.items() if name not in linked and has_rust_half(package) and _ships(package_assembly(package), shipped))


def link_features(packages: dict[str, projectgen.Package], closure: list[str]) -> list[str]:
    """The root features that link a project's Rust: its closure's packages with a Rust half, sorted."""
    return sorted(name for name in closure if has_rust_half(packages[name]))


@dataclasses.dataclass(frozen=True)
class RootManifest:
    """What a root's Cargo.toml says about linking, as cargo metadata reports it."""

    name: str
    features: dict[str, tuple[str, ...]]
    # Its optional normal dependencies, by package name.
    optional: frozenset[str]


def root_problems(root: RootManifest, floor: frozenset[str], package_crates: dict[str, str]) -> list[str]:
    """Each way the root breaks the shape the module doc gives, given `floor`, the crates it links with no features on, and `package_crates`, each package with a Rust half and its crate's name."""
    problems: list[str] = []
    where = f"{root.name}'s Cargo.toml"
    package_features = set(root.features) - _OWN_FEATURES
    for missing in sorted(set(package_crates) - package_features):
        problems.append(f"{where} has no feature for the package '{missing}', so no export could link it; add `{missing} = [...]` (tools/lib/linkset.py)")
    for stray in sorted(package_features - set(package_crates)):
        problems.append(f"{where}'s feature '{stray}' names no engine package with a Rust half; a root's features are packages (tools/lib/linkset.py)")
    default = set(root.features.get("default", ()))
    if default != set(package_crates):
        problems.append(f"{where}'s default features must be every package ({', '.join(sorted(package_crates))}), so every build but an export links them all; it has {', '.join(sorted(default)) or 'none'}")
    for package, crate in sorted(package_crates.items()):
        if package not in root.features:
            continue
        feature = root.features[package]
        if crate in floor:
            if crate in root.optional:
                problems.append(f"{where}: '{crate}' is linked even with no features on, through another dependency, so making it optional leaves nothing out; make it a plain dependency with an empty '{package}' feature")
            elif feature:
                problems.append(f"{where}: '{package}' is in the floor (linked whatever the features), so its feature must be empty, not {list(feature)}")
        else:
            # Beyond enabling the package's crate, the feature may forward to the same-named feature of a crate the host links, for a host whose own code handles the package's input (host-web's pads): `<crate>/<package>`.
            wanted = f"dep:{crate}"
            forwards = feature[1:]
            if crate not in root.optional or feature[:1] != (wanted,) or any(forward.partition("/")[2] != package or not forward.partition("/")[0] for forward in forwards):
                problems.append(f"{where}: '{package}' isn't in the floor, so '{crate}' must be an optional dependency and its feature {[wanted]}, optionally followed by forwards to the same-named feature of host crates ('<crate>/{package}'), not {list(feature)}")
    return problems


def _manifests(metadata: dict[str, object]) -> dict[str, tuple[str, RootManifest]]:
    """Each workspace package's manifest path and linking facts, by name."""
    result: dict[str, tuple[str, RootManifest]] = {}
    for entry in cast(list[dict[str, object]], metadata["packages"]):
        dependencies = [dependency for dependency in cast(list[dict[str, object]], entry["dependencies"]) if dependency.get("kind") is None]
        features = {name: tuple(values) for name, values in cast(dict[str, list[str]], entry["features"]).items()}
        manifest = RootManifest(name=str(entry["name"]), features=features, optional=frozenset(str(dependency["name"]) for dependency in dependencies if dependency.get("optional")))
        result[manifest.name] = (os.path.normcase(os.path.normpath(str(entry["manifest_path"]))), manifest)
    return result


def _cargo(cargo: str, src: str, args: list[str]) -> str:
    result = subprocess.run([cargo, *args], cwd=src, capture_output=True, text=True)
    if result.returncode != 0:
        raise LinkSetError(f"cargo {' '.join(args)} failed:\n{result.stderr}")
    return result.stdout


def gate(cargo: str, engine_root: str) -> list[str]:
    """root_problems for every executor root, over the engine's packages and cargo's view of the roots."""
    src = os.path.join(engine_root, "src")
    manifests = _manifests(cast(dict[str, object], json.loads(_cargo(cargo, src, ["metadata", "--format-version", "1", "--no-deps", "--locked"]))))
    by_manifest = {manifest_path: manifest.name for manifest_path, manifest in manifests.values()}
    package_crates = _package_crates(by_manifest, projectgen.load_packages(engine_root))
    problems: list[str] = []
    for root, triple in EXECUTOR_ROOTS:
        problems += root_problems(manifests[root][1], _floor(cargo, src, root, triple), package_crates)
    return problems


def _package_crates(by_manifest: dict[str, str], packages: dict[str, projectgen.Package]) -> dict[str, str]:
    """Each package with a Rust half and its crate's name, given the workspace's packages by manifest path."""
    package_crates: dict[str, str] = {}
    for name, package in packages.items():
        if has_rust_half(package):
            manifest_path = os.path.normcase(os.path.normpath(rust_half(package)))
            if manifest_path not in by_manifest:
                raise LinkSetError(f"the package '{name}' has a Cargo.toml that isn't a member of the engine's workspace ({manifest_path})")
            package_crates[name] = by_manifest[manifest_path]
    return package_crates


def _floor(cargo: str, src: str, root: str, triple: str | None) -> frozenset[str]:
    """The crates `root` links for `triple` (None: the host's) with no features on."""
    try:
        target = triple if triple is not None else rustc.host_triple(cargo)
    except rustc.RustcError as error:
        raise LinkSetError(str(error)) from error
    tree = _cargo(cargo, src, ["tree", "-e", "normal,no-proc-macro", "-p", root, "--target", target, "--no-default-features", "--prefix", "none", "--format", "{p}", "--locked"])
    try:
        return frozenset(name for name, _ in notices.parse_tree(tree))
    except notices.NoticesError as error:
        raise LinkSetError(str(error)) from error


def floor_packages(cargo: str, engine_root: str, root: str, triple: str | None) -> set[str]:
    """The packages whose Rust `root` links for `triple` (None: the host's) whatever the features say."""
    src = os.path.join(engine_root, "src")
    manifests = _manifests(cast(dict[str, object], json.loads(_cargo(cargo, src, ["metadata", "--format-version", "1", "--no-deps", "--locked"]))))
    by_manifest = {manifest_path: manifest.name for manifest_path, manifest in manifests.values()}
    floor = _floor(cargo, src, root, triple)
    return {package for package, crate in _package_crates(by_manifest, projectgen.load_packages(engine_root)).items() if crate in floor}
