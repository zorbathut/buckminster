"""Engine packages: a package is an engine module directory marked by src/<module>/package.xml, whose cs/ project is what something building against the engine references. Its edges are that project's ProjectReferences, so the csprojs stay the one place the dependency graph is written; this module discovers the packages and resolves a closure over them."""

import glob
import os
import xml.etree.ElementTree as ElementTree
from dataclasses import dataclass


class ProjectError(Exception):
    """A user mistake in a project or package file; the message is complete and names the file."""


@dataclass(frozen=True)
class Package:
    name: str
    # Absolute path of the package's cs/ project.
    project: str
    # Names of the packages its project references, sorted.
    depends: tuple[str, ...]


def _refuse_unknown_attributes(element: ElementTree.Element, allowed: set[str], source: str) -> None:
    for attribute in sorted(element.attrib):
        if attribute not in allowed:
            raise ProjectError(f"{source}: <{element.tag}> has unknown attribute '{attribute}' (known: {', '.join(sorted(allowed)) or 'none'})")


def _refuse_text(element: ElementTree.Element, source: str) -> None:
    if (element.text or "").strip() or any((child.tail or "").strip() for child in element):
        raise ProjectError(f"{source}: <{element.tag}> holds text; project files carry data only in elements and attributes")


def _project_references(csproj: str) -> list[str]:
    """The absolute paths a csproj's ProjectReference items name. Only literal relative paths: a package's edges must be readable without evaluating MSBuild."""
    try:
        root = ElementTree.parse(csproj).getroot()
    except ElementTree.ParseError as error:
        raise ProjectError(f"{csproj}: not well-formed XML: {error}") from error
    references: list[str] = []
    for group in root.iter("ItemGroup"):
        for item in group.iter("ProjectReference"):
            include = item.get("Include", "")
            if "$(" in include or "*" in include or group.get("Condition") is not None or item.get("Condition") is not None:
                raise ProjectError(f"{csproj}: ProjectReference '{include}' must be an unconditional literal relative path, since package edges are read from it without MSBuild")
            # MSBuild accepts either separator on every platform, and Visual Studio writes backslashes.
            references.append(os.path.normcase(os.path.normpath(os.path.join(os.path.dirname(csproj), include.replace("\\", "/")))))
    return references


def load_packages(engine_root: str) -> dict[str, Package]:
    """Every package in the engine, keyed by name (its module directory's name)."""
    projects: dict[str, str] = {}
    for marker in sorted(glob.glob(os.path.join(engine_root, "src", "*", "package.xml"))):
        module_dir = os.path.dirname(marker)
        name = os.path.basename(module_dir)
        try:
            root = ElementTree.parse(marker).getroot()
        except ElementTree.ParseError as error:
            raise ProjectError(f"{marker}: not well-formed XML: {error}") from error
        if root.tag != "package":
            raise ProjectError(f"{marker}: the root element must be <package>, not <{root.tag}>")
        _refuse_unknown_attributes(root, set(), marker)
        _refuse_text(root, marker)
        if len(root):
            raise ProjectError(f"{marker}: <package> takes no child elements yet")
        csprojs = sorted(glob.glob(os.path.join(module_dir, "cs", "*.csproj")))
        if len(csprojs) != 1:
            raise ProjectError(f"{marker}: a package needs exactly one cs/*.csproj, found {len(csprojs)}")
        projects[name] = os.path.normcase(os.path.normpath(csprojs[0]))
    by_project = {project: name for name, project in projects.items()}
    packages: dict[str, Package] = {}
    for name, project in projects.items():
        depends: list[str] = []
        for reference in _project_references(project):
            if reference not in by_project:
                raise ProjectError(f"{project}: package '{name}' references {reference}, which is not a package's project (packages may depend only on packages)")
            depends.append(by_project[reference])
        packages[name] = Package(name=name, project=project, depends=tuple(sorted(depends)))
    return packages


def package_closure(packages: dict[str, Package], roots: tuple[str, ...], source: str) -> list[str]:
    """The roots and everything they depend on, dependencies before dependents, ties broken by name so the order is stable."""
    for root in roots:
        if root not in packages:
            raise ProjectError(f"{source}: unknown package '{root}' (packages: {', '.join(sorted(packages))})")
    order: list[str] = []
    done: set[str] = set()
    path: list[str] = []

    def visit(name: str) -> None:
        if name in done:
            return
        if name in path:
            cycle = path[path.index(name):] + [name]
            raise ProjectError(f"package dependency cycle: {' -> '.join(cycle)}")
        path.append(name)
        for dependency in packages[name].depends:
            visit(dependency)
        path.pop()
        done.add(name)
        order.append(name)

    for root in sorted(roots):
        visit(root)
    return order
