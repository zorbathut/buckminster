"""Project build glue: a Buckminster project is a directory holding a project.xml, plus at most one library csproj of its own and test csprojs under tests/*/. This module reads project.xml and the engine's packages, resolves the project's package closure, and writes the generated .buckminster/ directory the project's csprojs import: the MSBuild props, the per-target executable projects (desktop, web: a browser page, and the iOS Simulator's: an app), and a solution covering them.

A package is an engine module directory marked by src/<module>/package.xml, whose cs/ project is what a project references; its edges are that project's ProjectReferences, so the csprojs stay the one place the dependency graph is written."""

import glob
import html
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ElementTree
from dataclasses import dataclass

from lib import androidprocessor
from lib import appinfo
from lib import audiences
from lib import conventions
from lib import features
from lib import notices
from lib import shadergen
from lib import strictxml
from lib import util
from lib import webvariant

PROJECT_FILE = "project.xml"
GENERATED_DIR = ".buckminster"
# The game's own files, read at runtime through Content.Directory (src/core/cs/Content.cs) and shipped as loose files: read in place on desktop and by the game's tests, staged into the runtime's in-memory filesystem on web, copied beside the executable by an export.
CONTENT_DIR = "content"
# The runtime option Content.Directory reads.
_CONTENT_OPTION = "Buckminster.ContentDirectory"
# What names a game's storage (src/core/cs/Storage.cs).
STORAGE_OPTION = "Buckminster.StorageId"
# The project's name at runtime, which the stage titles its main window with (src/stage/cs/ModuleStage.cs).
_PROJECT_NAME_OPTION = "Buckminster.ProjectName"
# Where a web build stages the content, in the runtime's in-memory filesystem.
_WEB_CONTENT_ROOT = "/content"
# project.xml's format version.
PROJECT_FORMAT = "2"

_HOST_DESKTOP_PROJECT = os.path.join("src", "host-desktop", "cs", "Buckminster.Host.Desktop.csproj")
# .NET's name for the simulator on an Apple silicon Mac.
IOS_RUNTIME_IDENTIFIER = "iossimulator-arm64"
# What the app compiles against, as src/host-android-app does: the newest Android .NET's workload knows, whose platform androidsdk.PLATFORM is.
ANDROID_TARGET_FRAMEWORK = "net11.0-android37.0"
_HOST_ANDROID_PROJECT = os.path.join("src", "host-android", "cs", "Buckminster.Host.Android.csproj")
_HOST_ANDROID_APP_PROJECT = os.path.join("src", "host-android-app", "cs", "Buckminster.Host.AndroidApp.csproj")
_HOST_IOS_PROJECT = os.path.join("src", "host-ios", "cs", "Buckminster.Host.Ios.csproj")
_HOST_WEB_PROJECT = os.path.join("src", "host-web", "cs", "Buckminster.Host.Web.csproj")
# The generated page's entry script, main.js: these, one after the other.
_PAGE_SCRIPTS = (os.path.join("src", "host-web", "cs", "notice.js"), os.path.join("src", "host-web", "cs", "page-start.js"))
_TEST_SUPPORT_WINDOWING_PROJECT = os.path.join("src", "test-support-windowing", "cs", "Buckminster.Tests.Support.Windowing.csproj")
_RHL_PACKAGE = "rhl"
# A project whose closure holds the RLL gets its test harness too, whose fake platform renders offscreen (ModulePlatformFakeRendering).
_RLL_PACKAGE = "rll"
_TEST_SUPPORT_RLL_PROJECT = os.path.join("src", "test-support-rll", "cs", "Buckminster.Tests.Support.Rll.csproj")
# Project-root folders that never ship, so no license file in them is the game's: its tests and MSBuild's outputs. Dot-folders (the generated glue among them) are skipped everywhere.
_LICENSE_SKIPPED_ROOTS = ("tests", "bin", "obj")
# How the game's notices list a license file in the project's own folder.
_PROJECT_FOLDER = "(project folder)"
_DOTTED_IDENTIFIER = re.compile(r"[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)*")
# An experimental opt-in in project.xml: a package's name, then one of its features.
_OPT_IN = re.compile(r"[a-z0-9][a-z0-9-]*/[A-Za-z0-9]+")
# What a project's tests are granted beyond its own <audiences>: the test fakes and HostHeadlessPlatform are host-facing (owner call, 2026-12-18).
_TESTS_AUDIENCE = "host"


class ProjectError(Exception):
    """A user mistake in a project or package file; the message is complete and names the file."""


class ProjectBuildError(Exception):
    """A project's build failed; the tool it ran has already printed why."""


@dataclass(frozen=True)
class Package:
    name: str
    # Absolute path of the package's cs/ project.
    project: str
    # Names of the packages its project references, sorted.
    depends: tuple[str, ...]
    # A glue package (marker `<package><auto>true</auto></package>`): never listed, it joins any closure that holds every package it references.
    auto: bool
    # The full name of the module every project whose closure holds this package boots (marker `<package><module>Full.Type</module></package>`), constructed by the generated executables with its public parameterless constructor; None for a package with no module.
    module: str | None
    # The experimental features it declares (tools/lib/features.py).
    features: features.Features


@dataclass(frozen=True)
class Project:
    name: str
    # As declared, in file order; the closure is computed separately.
    packages: tuple[str, ...]
    # The IUsergame type's full name; None for a project with no code entry.
    usergame: str | None
    # The experimental features it opts into, as written: package/Feature, in file order.
    experimental: tuple[str, ...]
    # The API audiences it opts into, as written, in file order (tools/lib/audiences.py).
    audiences: tuple[str, ...]
    # What a store or a phone needs to know of the game; empty when project.xml has no <app>.
    app: appinfo.App
    # The licenses it states for NuGet packages, in file order.
    nuget_licenses: tuple[notices.NugetLicense, ...]


def parse_project(text: str, source: str) -> Project:
    reader = strictxml.Reader(source, ProjectError)
    root = reader.parse(text, "project", PROJECT_FORMAT)
    fields = reader.fields(root, {"name"}, {"app", "packages", "entry", "experimental", "audiences", "nugetLicenses"}, "")
    name = reader.text(fields["name"], "")
    packages = reader.items(fields["packages"], "") if "packages" in fields else []
    experimental = reader.items(fields["experimental"], "") if "experimental" in fields else []
    for item in experimental:
        if not _OPT_IN.fullmatch(item):
            raise reader.fail_at("<experimental>", f"<li>{item}</li> must name a package's feature as package/Feature, like core/Probe")
    opted_audiences = reader.items(fields["audiences"], "") if "audiences" in fields else []
    for item in opted_audiences:
        if item not in audiences.AUDIENCES:
            raise reader.fail_at("<audiences>", f"<li>{item}</li> isn't an API audience (known: {', '.join(audiences.AUDIENCES)}); game-facing API needs no opt-in")
    usergame: str | None = None
    if "entry" in fields:
        usergame = reader.text(reader.fields(fields["entry"], {"usergame"}, set(), "<entry>")["usergame"], "<entry>")
        if not _DOTTED_IDENTIFIER.fullmatch(usergame):
            raise reader.fail_at("<entry>", f"<usergame>{usergame}</usergame> must be a type's full name, like My.Game.Usergame")
    return Project(name=name, packages=tuple(packages), usergame=usergame, experimental=tuple(experimental), audiences=tuple(opted_audiences), app=appinfo.parse(reader, fields["app"]) if "app" in fields else appinfo.App(), nuget_licenses=_parse_nuget_licenses(reader, fields["nugetLicenses"]) if "nugetLicenses" in fields else ())


def _parse_nuget_licenses(reader: strictxml.Reader, element: ElementTree.Element) -> tuple[notices.NugetLicense, ...]:
    licenses: dict[str, notices.NugetLicense] = {}
    for number, item in enumerate(reader.item_records(element, ""), 1):
        where = f"<nugetLicenses>, entry {number}"
        fields = reader.fields(item, {"id", "license", "file"}, {"version"}, where)
        license = notices.NugetLicense(
            id=reader.text(fields["id"], where),
            license=reader.text(fields["license"], where),
            version=reader.text(fields["version"], where) if "version" in fields else None,
            file=reader.inner_path(fields["file"], where, "the project's folder"),
        )
        # NuGet ignores the case of ids.
        if license.id.casefold() in licenses:
            raise reader.fail_at(where, f"<id>{license.id}</id> is listed twice")
        licenses[license.id.casefold()] = license
    return tuple(licenses.values())


def _stated_licenses(project: Project, project_dir: str, source: str) -> tuple[notices.StatedLicense, ...]:
    """The project's <nugetLicenses> with their files' texts."""
    stated: list[notices.StatedLicense] = []
    for entry in project.nuget_licenses:
        where = f"{source}: <nugetLicenses>, {entry.id}"
        path = os.path.join(project_dir, *entry.file.split("/"))
        if not os.path.isfile(path):
            raise ProjectError(f"{where}: {entry.file} doesn't exist; it holds the package's license text")
        try:
            stated.append(notices.StatedLicense(entry=entry, text=notices.read_game_license(path, entry.file)))
        except notices.NoticesError as error:
            raise ProjectError(f"{where}: {error}") from error
    return tuple(stated)


def _library_condition(library: str | None) -> str:
    """The attribute that limits an element of Project.props, which the executables import too, to the library; empty when there's no library."""
    if library is None:
        return ""
    return f" Condition=\"'$([MSBuild]::NormalizePath($(MSBuildProjectFullPath)))' == '$([MSBuild]::NormalizePath({_msbuild_path(library)}))'\""


def _resolve_opt_ins(items: tuple[str, ...], packages: dict[str, Package], closure: list[str], source: str) -> tuple[tuple[tuple[str, str], ...], tuple[str, ...]]:
    """The current features `items` opt into, as (package, feature), and a warning for each that names a graduated or removed feature still inside its grace window (features.in_grace; a record past it is gone from package.xml, so its name is unknown). Refuses a package outside the closure and a feature its package doesn't declare."""
    opted: list[tuple[str, str]] = []
    stale: list[str] = []
    for item in items:
        package, feature = item.split("/")
        if package not in closure:
            raise ProjectError(f"{source}: <experimental> names {item}, but '{package}' isn't one of the project's packages; list it in <packages>, or drop the opt-in")
        declared = packages[package].features
        graduated = dict(declared.graduated)
        removed = dict(declared.removed)
        if feature in declared.current:
            opted.append((package, feature))
        elif feature in graduated:
            stale.append(f"{source}: <experimental> names {item}, which graduated in {graduated[feature]}: its API is settled and needs no opt-in; drop the line, which is an error from two release units on")
        elif feature in removed:
            stale.append(f"{source}: <experimental> names {item}, which was removed in {removed[feature]} with its API; drop the line, which is an error from two release units on")
        else:
            current = ", ".join(declared.current) or "none"
            raise ProjectError(f"{source}: <experimental> names {item}, which src/{package}/package.xml doesn't declare (its current features: {current}); a graduated or removed feature's name stops being known once its grace window closes")
    return tuple(opted), tuple(stale)


def _project_references(csproj: str) -> list[str]:
    """The absolute paths a csproj's ProjectReference items name. Only literal relative paths: a package's edges must be readable without evaluating MSBuild."""
    return _references(csproj, {}, "package edges are read from it without MSBuild")


def _references(csproj: str, properties: dict[str, str], why: str) -> list[str]:
    """_project_references, also expanding `properties` (an MSBuild property's name and its value) where an Include starts with one; `why` says why anything else is refused."""
    try:
        root = ElementTree.parse(csproj).getroot()
    except ElementTree.ParseError as error:
        raise ProjectError(f"{csproj}: not well-formed XML: {error}") from error
    references: list[str] = []
    for group in root.iter("ItemGroup"):
        for item in group.iter("ProjectReference"):
            include = item.get("Include", "")
            expanded = include
            for name, value in properties.items():
                if expanded.startswith(f"$({name})"):
                    expanded = value + expanded[len(f"$({name})"):]
            if "$(" in expanded or "*" in expanded or group.get("Condition") is not None or item.get("Condition") is not None:
                allowed = "".join(f" or start with $({name})" for name in properties)
                raise ProjectError(f"{csproj}: ProjectReference '{include}' must be an unconditional literal relative path{allowed}, since {why}")
            # MSBuild accepts either separator on every platform, and Visual Studio writes backslashes.
            references.append(os.path.normcase(os.path.normpath(os.path.join(os.path.dirname(csproj), expanded.replace("\\", "/")))))
    return references


# The engine's per-platform executable wiring, which only the tooling's generated executables import (src/NativeDesktop.props, src/WasmLink.props).
_PLATFORM_PROPS = ("NativeDesktop.props", "WasmLink.props")


def _refuse_platform_imports(csproj: str) -> None:
    """Refuses a project csproj of the game's own that imports an engine platform's executable wiring: a game names no platform, and the generated executables carry each platform's (owner's rule: a game says what platform it's for when it's built, and the tooling takes care of the details)."""
    try:
        root = ElementTree.parse(csproj).getroot()
    except ElementTree.ParseError as error:
        raise ProjectError(f"{csproj}: not well-formed XML: {error}") from error
    for item in root.iter("Import"):
        imported = item.get("Project", "").replace("\\", "/").rsplit("/", 1)[-1]
        if imported in _PLATFORM_PROPS:
            raise ProjectError(f"{csproj} imports {imported}, a platform's executable wiring, which a project never names: the tooling's generated executables (.buckminster/) carry it for each platform it builds for; remove the import")


def _refuse_engine_references(library: str, engine_root: str, packages: dict[str, Package], source: str) -> None:
    """Refuses a project whose library reaches an engine project by a ProjectReference of its own, directly or through other csprojs outside the engine: project.xml's packages are the one way in, which is what an export's native link follows (tools/lib/linkset.py), and an engine project that isn't a package (test support, a host, a tool) isn't a game's API at all. Refused for every command, not only an export, so a project that runs also exports. The early, friendly error only: the walk reads csprojs without MSBuild, so it can't see a reference a Directory.Build.props or an import adds, and the export's own check of what it ships (export.check_link_set) is the guarantee."""
    by_project = {os.path.normcase(package.project): name for name, package in packages.items()}
    engine_src = os.path.normcase(os.path.join(os.path.abspath(engine_root), "src")) + os.sep
    # Under src/, but games: what one keeps beside itself is its own.
    test_projects = os.path.normcase(os.path.join(os.path.abspath(engine_root), *conventions.TEST_PROJECTS_DIR.split("/"))) + os.sep
    seen: set[str] = set()
    pending = [os.path.normcase(os.path.abspath(library))]
    while pending:
        csproj = pending.pop()
        if csproj in seen:
            continue
        seen.add(csproj)
        if not os.path.isfile(csproj):
            raise ProjectError(f"{library} reaches {csproj} through its ProjectReferences, which doesn't exist")
        properties = {"BuckminsterRoot": engine_root.rstrip("/\\") + "/", "MSBuildThisFileDirectory": os.path.dirname(csproj) + "/"}
        for reference in _references(csproj, properties, "the tool reads which engine packages the project's library reaches from it"):
            if reference in by_project:
                raise ProjectError(f"{csproj} references the engine package '{by_project[reference]}' itself; remove that ProjectReference and list the package in {source}'s <packages> (<li>{by_project[reference]}</li>), the one way a project takes engine packages, whose list decides the native code an export links")
            elif reference.startswith(engine_src) and not reference.startswith(test_projects):
                raise ProjectError(f"{csproj} references the engine's {os.path.relpath(reference, engine_root)}, which isn't a package; a project's library takes the engine only through {source}'s <packages>, so remove that ProjectReference")
            else:
                pending.append(reference)


def load_packages(engine_root: str) -> dict[str, Package]:
    """Every package in the engine, keyed by name (its module directory's name)."""
    projects: dict[str, str] = {}
    autos: set[str] = set()
    modules: dict[str, str] = {}
    declared: dict[str, features.Features] = {}
    engine = features.engine_version(engine_root)
    for marker in sorted(glob.glob(os.path.join(engine_root, "src", "*", "package.xml"))):
        module_dir = os.path.dirname(marker)
        name = os.path.basename(module_dir)
        reader = strictxml.Reader(marker, ProjectError)
        with open(marker, encoding="utf-8") as handle:
            root = reader.parse(handle.read(), "package", None)
        fields = reader.fields(root, set(), {"auto", "module"} | features.FIELDS, "")
        if "auto" in fields:
            auto = reader.text(fields["auto"], "")
            if auto != "true":
                raise ProjectError(f"{marker}: <auto>{auto}</auto> isn't a value; a glue package says <auto>true</auto>, and any other package leaves it out")
            autos.add(name)
        if "module" in fields:
            module = reader.text(fields["module"], "")
            if not _DOTTED_IDENTIFIER.fullmatch(module):
                raise ProjectError(f"{marker}: <module>{module}</module> must be a type's full name, like Buckminster.Input.ModuleGamepad")
            modules[name] = module
        declared[name] = features.parse(reader, fields, engine, reader.fail)
        csprojs = sorted(glob.glob(os.path.join(module_dir, "cs", "*.csproj")))
        if len(csprojs) != 1:
            raise ProjectError(f"{marker}: a package needs exactly one cs/*.csproj, found {len(csprojs)}")
        projects[name] = os.path.normpath(csprojs[0])
    # The C# names derived from package names (the diagnostic IDs, the constants classes) must not collide.
    by_pascal: dict[str, str] = {}
    for name in projects:
        other = by_pascal.setdefault(features.pascal_package(name), name)
        if other != name:
            raise ProjectError(f"packages '{other}' and '{name}' are both {features.pascal_package(name)} in C#, so their feature IDs would collide; rename one")
    # Compared case-folded on Windows, where a reference may differ in case from the file and still resolve; the stored path keeps the file's own case, since the generated props emit it.
    by_project = {os.path.normcase(project): name for name, project in projects.items()}
    packages: dict[str, Package] = {}
    for name, project in projects.items():
        depends: list[str] = []
        for reference in _project_references(project):
            if reference not in by_project:
                raise ProjectError(f"{project}: package '{name}' references {reference}, which is not a package's project (packages may depend only on packages)")
            depends.append(by_project[reference])
        if name in autos and not depends:
            raise ProjectError(f"{project}: glue package '{name}' references no package, so it would join every project; glue bridges the packages it references")
        packages[name] = Package(name=name, project=project, depends=tuple(sorted(depends)), auto=name in autos, module=modules.get(name), features=declared[name])
    return packages


def package_closure(packages: dict[str, Package], roots: tuple[str, ...], source: str) -> list[str]:
    """The roots and everything they depend on, then every glue package whose references are all in, repeated until none joins, dependencies before dependents and ties broken by name so the order is stable."""
    for root in roots:
        if root not in packages:
            raise ProjectError(f"{source}: unknown package '{root}' (packages: {', '.join(sorted(packages))})")
        if packages[root].auto:
            raise ProjectError(f"{source}: package '{root}' is glue: it joins on its own whenever {', '.join(packages[root].depends)} are all in, so it isn't listed")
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
    # Glue joins to a fixed point, since one glue package may bridge another.
    joined = True
    while joined:
        joined = False
        for name in sorted(packages):
            package = packages[name]
            if package.auto and name not in done and all(dependency in done for dependency in package.depends):
                visit(name)
                joined = True
    return order


def assembly_name(project_name: str, source: str) -> str:
    """The executable's name, from the project's: its letter-and-digit runs, each capitalized, run together ("My Game 2" -> "MyGame2")."""
    words = re.findall(r"[A-Za-z0-9]+", project_name)
    name = "".join(word[0].upper() + word[1:] for word in words)
    if not name or name[0].isdigit():
        raise ProjectError(f"{source}: the project name \"{project_name}\" must start with a letter, since the executable is named after it")
    return name


def app_id(executable: str) -> str:
    """The id a phone app has while in development, a placeholder made from the project's name: a phone tells apps apart by it, and gives each its saves, so this one never touches those of the game its player installed."""
    return f"{appinfo.PLACEHOLDER_ID}.{executable}"


def development_storage_id(app_id: str) -> str:
    """The id a game's storage goes by in development, beside the installed game's: no real one, which can hold no dash (appinfo)."""
    return f"{app_id}-dev"


def development_name(name: str) -> str:
    """The name under such an app's icon."""
    return f"{name} (dev)"


def _android_label(name: str) -> str:
    """A name as Android's manifest writes it, where a backslash escapes and a leading @ or ? refers to a resource."""
    escaped = name.replace("\\", "\\\\")
    return "\\" + escaped if escaped[0] in "@?" else escaped


# Android's names for either way up, whatever the player's rotation lock says, as iOS has it.
_ANDROID_ORIENTATIONS = {"landscape": "sensorLandscape", "portrait": "sensorPortrait"}


def _android_manifest(app: appinfo.App) -> str:
    """What Android is told of the app beyond what .NET's workload writes from the C# (src/host-android-app/cs/GameActivity.cs) and the csproj, merged over that."""
    orientation = f' android:screenOrientation="{_ANDROID_ORIENTATIONS[app.orientation]}"' if app.orientation is not None else ""
    icon = ' android:icon="@mipmap/icon"' if app.icon is not None else ""
    return "\n".join([
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>",
        _HEADER,
        "<manifest xmlns:android=\"http://schemas.android.com/apk/res/android\">",
        # Which .NET's workload gives a development app anyway, so a game that needs it would work until it shipped.
        "    <uses-permission android:name=\"android.permission.INTERNET\" />",
        # On large screens Android ignores the orientation of an app that isn't a game.
        f"    <application android:appCategory=\"game\" android:dataExtractionRules=\"@xml/backup_rules\"{icon}>",
        f"        <activity android:name=\"buckminster.GameActivity\"{orientation} />",
        "    </application>",
        "</manifest>",
        "",
    ])


def _android_backup_rules(path: str) -> str:
    """What Android copies of the app's files, to the player's Google account and to a new phone: the one path below its files folder, and so nothing else. A kind of copy with no section of its own would take everything."""
    include = f"        <include domain=\"file\" path=\"{path}\" />"
    return "\n".join([
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>",
        "<data-extraction-rules>",
        "    <cloud-backup>",
        include,
        "    </cloud-backup>",
        "    <device-transfer>",
        include,
        "    </device-transfer>",
        "</data-extraction-rules>",
        "",
    ])


_ANDROID_ICON = "\n".join([
    "<?xml version=\"1.0\" encoding=\"utf-8\"?>",
    "<adaptive-icon xmlns:android=\"http://schemas.android.com/apk/res/android\">",
    "    <background android:drawable=\"@drawable/icon_background\" />",
    "    <foreground android:drawable=\"@drawable/icon_foreground\" />",
    "</adaptive-icon>",
    "",
])


def _cs_string(value: str) -> str:
    escaped: list[str] = []
    for character in value:
        if character in "\"\\":
            escaped.append("\\" + character)
        elif ord(character) < 0x20 or ord(character) == 0x7F:
            escaped.append(f"\\u{ord(character):04x}")
        else:
            escaped.append(character)
    return '"' + "".join(escaped) + '"'


def _xml_attribute(value: str) -> str:
    return value.replace("&", "&amp;").replace('"', "&quot;").replace("<", "&lt;").replace(">", "&gt;")


def _msbuild_escape(value: str) -> str:
    """A literal for an MSBuild item or property value: the characters MSBuild would expand or split on, %-escaped."""
    return "".join(f"%{ord(character):02X}" if character in "%$@;'*?" else character for character in value)


def _msbuild_path(path: str) -> str:
    # Forward slashes, which MSBuild accepts on every platform, so the generated files read the same everywhere.
    return _xml_attribute(path.replace("\\", "/"))


@dataclass(frozen=True)
class Layout:
    """Where a project's pieces are, and the files generation writes."""

    project_dir: str
    # The project's name, and the executable's, from it (assembly_name).
    name: str
    executable: str
    library: str | None
    tests: tuple[str, ...]
    files: dict[str, str]
    # The project's shaders, compiled into the library; None for a project without a library (which plan has checked holds no shaders).
    shaders: shadergen.ShaderTree | None
    # The project's content directory, or None when it has none.
    content: str | None
    # Its license files (game_notices) and what it states of its NuGet packages' licenses.
    notices: notices.GameNotices
    # The project's package closure (package_closure), dependencies first.
    closure: tuple[str, ...]
    # The full type names of the modules the closure's packages declare, which the generated executables construct and the hosts boot: in closure order, so the boot order doesn't follow project.xml's line order.
    modules: tuple[str, ...]
    # The current experimental features the project opts into, as (package, feature), in project.xml's order.
    opted: tuple[tuple[str, str], ...]
    # project.xml's <app>.
    app: appinfo.App

    @property
    def solution(self) -> str:
        return os.path.join(self.project_dir, GENERATED_DIR, "Project.slnx")

    @property
    def desktop_project(self) -> str:
        return os.path.join(self.project_dir, GENERATED_DIR, "desktop", "Desktop.csproj")

    @property
    def android_project(self) -> str:
        return os.path.join(self.project_dir, GENERATED_DIR, "android", "Android.csproj")

    @property
    def ios_project(self) -> str:
        return os.path.join(self.project_dir, GENERATED_DIR, "ios", "Ios.csproj")

    @property
    def web_project(self) -> str:
        return os.path.join(self.project_dir, GENERATED_DIR, "web", "Web.csproj")


_HEADER = "<!-- Generated by the Buckminster tooling from project.xml and rewritten on every build; edits are lost. -->"


def _library_csprojs(project_dir: str) -> list[str]:
    return sorted(glob.glob(os.path.join(project_dir, "*.csproj")))


def _test_csprojs(project_dir: str) -> list[str]:
    return sorted(glob.glob(os.path.join(project_dir, "tests", "*", "*.csproj")))


def project_csprojs(project_dir: str) -> list[str]:
    """Every csproj of the project's own, its library and its tests, as plan finds them, whether or not plan would accept the project."""
    return [*_library_csprojs(project_dir), *_test_csprojs(project_dir)]


def project_dir_given(path: str) -> str:
    """The project directory a command was given as `path`, absolute, with symlinks resolved: NuGet and MSBuild name projects relative to one another, and a `..` from a path through a symlink leads somewhere else. Windows resolves `..` in the path's text, so there it stays as given, a mapped drive included."""
    given = os.path.join(util.invocation_dir(), path)
    return os.path.abspath(given) if sys.platform == "win32" else os.path.realpath(given)


def plan(project_dir: str, engine_root: str) -> Layout:
    """Reads the project and the engine's packages and computes every generated file; writes nothing."""
    project_dir = os.path.abspath(project_dir)
    engine_root = os.path.abspath(engine_root)
    source = os.path.join(project_dir, PROJECT_FILE)
    if not os.path.isfile(source):
        raise ProjectError(f"{project_dir} is not a Buckminster project: it has no {PROJECT_FILE}")
    with open(source, encoding="utf-8") as handle:
        project = parse_project(handle.read(), source)
    icon_problems = appinfo.icon_problems(project.app, project_dir)
    if icon_problems:
        raise ProjectError(f"{source}: {'; '.join(icon_problems)}")
    stated_licenses = _stated_licenses(project, project_dir, source)
    packages = load_packages(engine_root)
    closure = package_closure(packages, project.packages, source)
    modules = tuple(module for module in (packages[name].module for name in closure) if module is not None)
    opted, stale = _resolve_opt_ins(project.experimental, packages, closure, source)
    granted = audiences.granted(project.audiences)
    executable = assembly_name(project.name, source)
    libraries = _library_csprojs(project_dir)
    if len(libraries) > 1:
        raise ProjectError(f"{project_dir}: a project holds at most one library csproj at its root, found {', '.join(os.path.basename(path) for path in libraries)}")
    library = libraries[0] if libraries else None
    if library is not None:
        _refuse_engine_references(library, engine_root, packages, source)
    for csproj in project_csprojs(project_dir):
        _refuse_platform_imports(csproj)
        # Engine assemblies let assemblies of these names see their internals, the reference filter's hidden API included.
        if conventions.IVT_GRANTEE.match(os.path.splitext(os.path.basename(csproj))[0]):
            raise ProjectError(f"{csproj}: Buckminster.Tests and Buckminster.Tests.* are the engine's own test assemblies, which see the engine's internals; rename the csproj")
    if library is None and project.usergame is not None:
        raise ProjectError(f"{source}: <entry>'s <usergame>{project.usergame}</usergame> names code, but the project has no library csproj to hold it")
    if project.usergame is None and not project.packages:
        raise ProjectError(f"{source}: the project has no <entry> and no <packages>, so it would run nothing; list the packages it uses (the stage package gives it a window)")
    # The executable copies every assembly it references into one directory, so a name it shares with one of them is a collision.
    taken = {os.path.splitext(os.path.basename(packages[name].project))[0].lower() for name in packages}
    taken.add(os.path.splitext(os.path.basename(_HOST_DESKTOP_PROJECT))[0].lower())
    taken |= {os.path.splitext(os.path.basename(project))[0].lower() for project in (_HOST_ANDROID_APP_PROJECT, _HOST_ANDROID_PROJECT)}
    taken.add(os.path.splitext(os.path.basename(_HOST_IOS_PROJECT))[0].lower())
    taken.add(os.path.splitext(os.path.basename(_HOST_WEB_PROJECT))[0].lower())
    if library is not None:
        taken.add(os.path.splitext(os.path.basename(library))[0].lower())
    if executable.lower() in taken:
        raise ProjectError(f"{source}: the project name \"{project.name}\" makes the executable {executable}.dll, which collides with an assembly of the same name it references; rename the project or the library csproj")
    tests = tuple(_test_csprojs(project_dir))
    if tests and library is None:
        raise ProjectError(f"{project_dir}: tests/ holds test projects, but the project has no library csproj for them to test")
    # The library's assembly name is its csproj's stem (projects don't override AssemblyName), and so is its default root namespace, where the shader classes go.
    shaders = shadergen.project_tree(project_dir, GENERATED_DIR, CONTENT_DIR, os.path.splitext(os.path.basename(library))[0]) if library is not None else None
    # A set's generated class is written against the RHL's types.
    if shaders is not None and shaders.shadersets and _RHL_PACKAGE not in closure:
        raise ProjectError(f"{source}: {os.path.relpath(shaders.shadersets[0], project_dir)} is a shader set, which needs the '{_RHL_PACKAGE}' package; add <li>{_RHL_PACKAGE}</li> to its <packages>")
    if library is None:
        stray = shadergen.project_tree(project_dir, GENERATED_DIR, CONTENT_DIR, "")
        stray_files = [*stray.sources, *stray.shadersets]
        if stray_files:
            raise ProjectError(f"{project_dir}: {os.path.relpath(stray_files[0], project_dir)} is a shader, but the project has no library csproj to compile shaders into")

    generated = os.path.join(project_dir, GENERATED_DIR)
    content = os.path.join(project_dir, CONTENT_DIR)
    content_ref = _msbuild_path(content)
    has_content = os.path.isdir(content)
    # Content.Directory for the desktop executable: the content in place, or, in an export (which sets BuckminsterExport), a copy beside the executable.
    desktop_content = [
        "    <PropertyGroup>",
        f"        <BuckminsterContentDirectory>{content_ref}</BuckminsterContentDirectory>",
        f"        <BuckminsterContentDirectory Condition=\"'$(BuckminsterExport)' == 'true'\">{CONTENT_DIR}</BuckminsterContentDirectory>",
        "    </PropertyGroup>",
        "    <ItemGroup>",
        f"        <RuntimeHostConfigurationOption Include=\"{_CONTENT_OPTION}\" Value=\"$(BuckminsterContentDirectory)\" />",
        f"        <None Include=\"{content_ref}/**\" Link=\"{CONTENT_DIR}/%(RecursiveDir)%(Filename)%(Extension)\" CopyToPublishDirectory=\"PreserveNewest\" Condition=\"'$(BuckminsterExport)' == 'true'\" />",
        "    </ItemGroup>",
    ] if has_content else []
    # An app carries its content, beside the assemblies.
    ios_content = [
        "    <ItemGroup>",
        f"        <RuntimeHostConfigurationOption Include=\"{_CONTENT_OPTION}\" Value=\"{CONTENT_DIR}\" />",
        f"        <None Include=\"{content_ref}/**\" Link=\"{CONTENT_DIR}/%(RecursiveDir)%(Filename)%(Extension)\" CopyToPublishDirectory=\"PreserveNewest\" />",
        "    </ItemGroup>",
    ] if has_content else []
    # The game's tests read the content in place.
    tests_content = [
        "    <ItemGroup>",
        f"        <RuntimeHostConfigurationOption Include=\"{_CONTENT_OPTION}\" Value=\"{content_ref}\" />",
        "    </ItemGroup>",
    ] if has_content else []
    # On web the content is static web assets, tagged for the in-memory filesystem, which the runtime fills before Main runs, so System.IO reads it synchronously as on desktop. The SDK takes only assets under the project's own wwwroot (linked items break its publish), so write mirrors the content there (WEB_CONTENT_MIRROR).
    web_content = [
        "    <ItemGroup>",
        f"        <RuntimeHostConfigurationOption Include=\"{_CONTENT_OPTION}\" Value=\"{_WEB_CONTENT_ROOT}\" />",
        f"        <_BuckminsterContent Include=\"wwwroot/{CONTENT_DIR}/**\" />",
        f"        <WasmFilesToIncludeInFileSystem Include=\"@(_BuckminsterContent->'{CONTENT_DIR}/%(RecursiveDir)%(Filename)%(Extension)')\" />",
        "    </ItemGroup>",
    ] if has_content else []
    root_ref = _msbuild_path(engine_root.rstrip(os.sep) + "/")
    # Source paths relative to the project root, through the PathMap src/Buckminster.Common.props builds from BuckminsterPathMapRoot, as the engine's own projects have.
    common = "\n".join([
        "    <PropertyGroup>",
        f"        <BuckminsterRoot>{root_ref}</BuckminsterRoot>",
        "        <BuckminsterPathMapRoot>$(MSBuildThisFileDirectory)..</BuckminsterPathMapRoot>",
        "        <!-- The project's commit, which an export passes (src/Buckminster.Common.props). -->",
        "        <BuckminsterRevision>$(BuckminsterProjectRevision)</BuckminsterRevision>",
        "    </PropertyGroup>",
        "    <Import Project=\"$(BuckminsterRoot)src/Buckminster.Common.props\" />",
        "    <ItemGroup>",
        f"        <RuntimeHostConfigurationOption Include=\"{_PROJECT_NAME_OPTION}\" Value=\"{_xml_attribute(_msbuild_escape(project.name))}\" />",
        "    </ItemGroup>",
        "    <!-- The experimental features project.xml's <experimental> opts into, whose [Experimental] diagnostics every project of the game suppresses (from a target, so a csproj's own NoWarn can't drop them; src/RefFilter.targets). -->",
        "    <PropertyGroup>",
        f"        <BuckminsterExperimentalOpted>{';'.join(features.diagnostic_id(package, feature) for package, feature in opted)}</BuckminsterExperimentalOpted>",
        "    </PropertyGroup>",
        "    <Import Project=\"$(BuckminsterRoot)src/RefFilter.targets\" />",
    ])
    # The reference filter's glue, for the library and its tests: the executables hold only generated code, which compiles against the packages' full API, opted experimental API included, so they take the opt-ins' suppression (in common) but no filtering (src/RefFilter.targets).
    def filter_glue(condition: str, grant: tuple[str, ...]) -> list[str]:
        return [
            "    <!-- The library and its tests compile against engine reference assemblies in which the experimental API project.xml's <experimental> doesn't opt into, and the API audiences they aren't granted, are internal (src/RefFilter.targets, ARCHITECTURE.md \"Experimental features\" and \"API audiences\"). -->",
            f"    <PropertyGroup{condition}>",
            "        <BuckminsterFilterReferences>true</BuckminsterFilterReferences>",
            f"        <BuckminsterAudiencesGranted>{';'.join(grant)}</BuckminsterAudiencesGranted>",
            "        <BuckminsterFilterGlue>$(MSBuildThisFileFullPath)</BuckminsterFilterGlue>",
            "    </PropertyGroup>",
        ]

    # A stale opt-in warns once per build, from the library, or from each executable when there is none.
    stale_warning = [
        "    <!-- Opt-ins for graduated or removed experimental features, still inside their grace window. -->",
        f"    <Target Name=\"BuckminsterStaleExperimental\" BeforeTargets=\"CoreCompile\"{_library_condition(library)}>",
        *(f"        <Warning Text=\"{_xml_attribute(_msbuild_escape(message))}\" />" for message in stale),
        "    </Target>",
    ] if stale else []
    # Shader classes belong to the library alone; the executable project imports this file too, so the item is conditioned on the importing project.
    shader_items = [
        "    <!-- The shader classes tools/lib/shadergen.py compiles from the project's .hlsl files. -->",
        f"    <ItemGroup{_library_condition(library)}>",
        "        <Compile Include=\"$(MSBuildThisFileDirectory)shaders/*.g.cs\" />",
        "    </ItemGroup>",
    ] if library is not None else []
    package_refs = "\n".join(f"        <ProjectReference Include=\"$(BuckminsterRoot){_msbuild_path(os.path.relpath(packages[name].project, engine_root))}\" />" for name in closure)
    project_props = "\n".join([
        "<Project>",
        "    " + _HEADER,
        common,
        *(filter_glue(_library_condition(library), granted) if library is not None else []),
        "    <PropertyGroup>",
        f"        <!-- A library's sources are everything under the project root except its tests, its content and this directory. -->",
        f"        <DefaultItemExcludes>$(DefaultItemExcludes);tests/**;{CONTENT_DIR}/**;.buckminster/**</DefaultItemExcludes>",
        "    </PropertyGroup>",
        "    <!-- The package closure of project.xml's <packages> list, dependencies first. -->",
        "    <ItemGroup>",
        package_refs,
        "    </ItemGroup>",
        *shader_items,
        *stale_warning,
        "</Project>",
        "",
    ])
    tests_props_refs = [f"        <ProjectReference Include=\"{_msbuild_path(path)}\" />" for path in ([library] if library else [])]
    tests_props_refs.append(f"        <ProjectReference Include=\"$(BuckminsterRoot){_msbuild_path(_TEST_SUPPORT_WINDOWING_PROJECT)}\" />")
    if _RLL_PACKAGE in closure:
        tests_props_refs.append(f"        <ProjectReference Include=\"$(BuckminsterRoot){_msbuild_path(_TEST_SUPPORT_RLL_PROJECT)}\" />")
    tests_props = "\n".join([
        "<Project>",
        "    " + _HEADER,
        common,
        *filter_glue("", audiences.granted([*project.audiences, _TESTS_AUDIENCE])),
        "    <Import Project=\"$(BuckminsterRoot)src/Buckminster.Tests.props\" />",
        "    <ItemGroup>",
        *tests_props_refs,
        "    </ItemGroup>",
        *tests_content,
        "</Project>",
        "",
    ])
    library_refs = [f"        <ProjectReference Include=\"{_msbuild_path(library)}\" />"] if library is not None else []
    # Under what id Storage keeps the game's files, for the executables alone, so a test has no storage but one it makes; a project without an id has none.
    storage = [
        "    <PropertyGroup>",
        f"        <BuckminsterStorageId>{development_storage_id(project.app.id)}</BuckminsterStorageId>",
        f"        <BuckminsterStorageId Condition=\"'$(BuckminsterExport)' == 'true'\">{project.app.id}</BuckminsterStorageId>",
        "    </PropertyGroup>",
        "    <ItemGroup>",
        f"        <RuntimeHostConfigurationOption Include=\"{STORAGE_OPTION}\" Value=\"$(BuckminsterStorageId)\" />",
        "    </ItemGroup>",
    ] if project.app.id is not None else []
    desktop_project = "\n".join([
        "<Project Sdk=\"Microsoft.NET.Sdk\">",
        "    " + _HEADER,
        "    <Import Project=\"../Project.props\" />",
        "    <!-- The desktop native libraries, which every desktop executable carries (src/NativeDesktop.props). -->",
        "    <Import Project=\"$(BuckminsterRoot)src/NativeDesktop.props\" />",
        "    <PropertyGroup>",
        "        <OutputType>Exe</OutputType>",
        f"        <AssemblyName>{executable}</AssemblyName>",
        "    </PropertyGroup>",
        "    <ItemGroup>",
        f"        <ProjectReference Include=\"$(BuckminsterRoot){_msbuild_path(_HOST_DESKTOP_PROJECT)}\" />",
        *library_refs,
        "    </ItemGroup>",
        *desktop_content,
        *storage,
        "</Project>",
        "",
    ])
    # The images as they are, at one size for every screen.
    android_icon = [
        "        <AndroidResource Include=\"icon.xml\" Link=\"Resources/mipmap-anydpi/icon.xml\" />",
        "        <AndroidResource Include=\"icon_foreground.png\" Link=\"Resources/drawable-nodpi/icon_foreground.png\" />",
        "        <AndroidResource Include=\"icon_background.png\" Link=\"Resources/drawable-nodpi/icon_background.png\" />",
    ] if project.app.icon is not None else []
    # The Android app, which .NET's android workload builds whole, its package included (tools/lib/androidapp.py): kept out of the solution, since only a machine with the Android tools builds it.
    android_project = "\n".join([
        "<Project Sdk=\"Microsoft.NET.Sdk\">",
        "    " + _HEADER,
        "    <Import Project=\"../Project.props\" />",
        "    <PropertyGroup>",
        f"        <TargetFramework>{ANDROID_TARGET_FRAMEWORK}</TargetFramework>",
        f"        <SupportedOSPlatformVersion>{androidprocessor.MINIMUM_API}</SupportedOSPlatformVersion>",
        "        <OutputType>Exe</OutputType>",
        f"        <AssemblyName>{executable}</AssemblyName>",
        f"        <ApplicationId>{app_id(executable)}</ApplicationId>",
        f"        <ApplicationTitle>{_xml_attribute(_msbuild_escape(_android_label(development_name(project.name))))}</ApplicationTitle>",
        f"        <ApplicationVersion>{project.app.build or 1}</ApplicationVersion>",
        f"        <ApplicationDisplayVersion>{project.app.version or '1.0'}</ApplicationDisplayVersion>",
        "        <RuntimeIdentifier>$(BuckminsterAndroidRuntime)</RuntimeIdentifier>",
        "        <AndroidPackageFormat>apk</AndroidPackageFormat>",
        "        <EmbedAssembliesIntoApk>true</EmbedAssembliesIntoApk>",
        "    </PropertyGroup>",
        "    <!-- An export (tools/lib/androidexport.py), the one build that is the game itself rather than a development app beside it. .NET's own libraries are trimmed, and a NuGet package that says it may be, but neither the engine's code nor the game's, which reflection reaches into; the trim analyses, which would warn of that code, are off. -->",
        "    <PropertyGroup Condition=\"'$(BuckminsterExport)' == 'true'\">",
        *([f"        <ApplicationId>{project.app.id}</ApplicationId>"] if project.app.id is not None else []),
        f"        <ApplicationTitle>{_xml_attribute(_msbuild_escape(_android_label(project.name)))}</ApplicationTitle>",
        "        <PublishTrimmed>true</PublishTrimmed>",
        "        <TrimMode>partial</TrimMode>",
        "        <EnableTrimAnalyzer>false</EnableTrimAnalyzer>",
        "        <SuppressTrimAnalysisWarnings>true</SuppressTrimAnalysisWarnings>",
        "        <!-- Trimming swaps .NET's exception messages for bare resource keys; the engine's errors quote them. -->",
        "        <UseSystemResourceKeys>false</UseSystemResourceKeys>",
        "        <!-- A bundle's resource table would name each resource's file on this machine. -->",
        "        <AndroidAapt2LinkExtraArgs>$(AndroidAapt2LinkExtraArgs) --exclude-sources</AndroidAapt2LinkExtraArgs>",
        "    </PropertyGroup>",
        "    <ItemGroup>",
        # The engine's native half, which the tool builds first and names the place of, by Android's own name for the processor.
        "        <AndroidNativeLibrary Include=\"$(BuckminsterAndroidNativeDir)*.so\" Abi=\"$(BuckminsterAndroidAbi)\" />",
        "        <AndroidAsset Include=\"$(BuckminsterAndroidAssetsDir)**\" Link=\"%(RecursiveDir)%(Filename)%(Extension)\" />",
        "        <AndroidManifestOverlay Include=\"manifest.xml\" />",
        "        <AndroidResource Include=\"backup_rules.xml\" Link=\"Resources/xml/backup_rules.xml\" Condition=\"'$(BuckminsterExport)' == 'true'\" />",
        "        <AndroidResource Include=\"backup_rules_development.xml\" Link=\"Resources/xml/backup_rules.xml\" Condition=\"'$(BuckminsterExport)' != 'true'\" />",
        *android_icon,
        f"        <ProjectReference Include=\"$(BuckminsterRoot){_msbuild_path(_HOST_ANDROID_APP_PROJECT)}\" />",
        *library_refs,
        "    </ItemGroup>",
        *storage,
        "</Project>",
        "",
    ])
    # The iOS Simulator app's managed half, which tools/lib/iosapp.py publishes and wraps in the app: kept out of the solution, since it publishes a runtime no desktop build restores. .NET has no launcher of its own for iOS (src/launcher-ios is the app's), and its runtime comes from NuGet as it is, with no Apple workload.
    ios_project = "\n".join([
        "<Project Sdk=\"Microsoft.NET.Sdk\">",
        "    " + _HEADER,
        "    <Import Project=\"../Project.props\" />",
        "    <PropertyGroup>",
        "        <OutputType>Exe</OutputType>",
        f"        <AssemblyName>{executable}</AssemblyName>",
        f"        <RuntimeIdentifier>{IOS_RUNTIME_IDENTIFIER}</RuntimeIdentifier>",
        "        <SelfContained>true</SelfContained>",
        "        <UseAppHost>false</UseAppHost>",
        "    </PropertyGroup>",
        "    <ItemGroup>",
        # What .NET's own launcher tells the runtime of itself (RuntimeInformation.RuntimeIdentifier); the app's passes on whatever the options say.
        "        <RuntimeHostConfigurationOption Include=\"RUNTIME_IDENTIFIER\" Value=\"$(RuntimeIdentifier)\" />",
        f"        <ProjectReference Include=\"$(BuckminsterRoot){_msbuild_path(_HOST_IOS_PROJECT)}\" />",
        *library_refs,
        "    </ItemGroup>",
        *ios_content,
        *storage,
        "</Project>",
        "",
    ])
    # The web executable: kept out of the solution, so a desktop build never needs the wasm link's inputs; ./tool.bat serve and test-all publish it. A browser-wasm app (the WebAssembly SDK implies browser-wasm and Exe) linked as every wasm executable is (src/WasmLink.props), whose publish output is the deployable page. Shaped like the .NET wasmbrowser template, which is what the placeholder and fingerprint settings wire index.html to.
    # The SDK is imported explicitly so the web build variant's directories (src/WasmVariant.props) are set ahead of its props, before Project.props has defined $(BuckminsterRoot).
    web_project = "\n".join([
        "<Project>",
        "    " + _HEADER,
        f"    <Import Project=\"{_msbuild_path(os.path.join(engine_root, 'src', 'WasmVariant.props'))}\" />",
        "    <Import Project=\"Sdk.props\" Sdk=\"Microsoft.NET.Sdk.WebAssembly\" />",
        "    <Import Project=\"../Project.props\" />",
        "    <Import Project=\"$(BuckminsterRoot)src/WasmLink.props\" />",
        "    <PropertyGroup>",
        f"        <AssemblyName>{executable}</AssemblyName>",
        "        <OverrideHtmlAssetPlaceholders>true</OverrideHtmlAssetPlaceholders>",
        "        <!-- Untrimmed until trimming a game is worked through (the engine discovers some things by reflection); an AOT variant must trim, partially (src/WasmLink.props). -->",
        "        <PublishTrimmed Condition=\"'$(BuckminsterWebAot)' != 'true'\">false</PublishTrimmed>",
        "    </PropertyGroup>",
        "    <ItemGroup>",
        "        <StaticWebAssetFingerprintPattern Include=\"JS\" Pattern=\"*.js\" Expression=\"#[.{fingerprint}]!\" />",
        f"        <ProjectReference Include=\"$(BuckminsterRoot){_msbuild_path(_HOST_WEB_PROJECT)}\" />",
        *library_refs,
        "    </ItemGroup>",
        *web_content,
        *storage,
        "    <Import Project=\"Sdk.targets\" Sdk=\"Microsoft.NET.Sdk.WebAssembly\" />",
        "</Project>",
        "",
    ])
    usergame_expression = f"new global::{project.usergame}()" if project.usergame is not None else "null"
    constructions = [f"new global::{module}()" for module in modules]
    modules_expression = f"new global::Buckminster.IModule[] {{ {', '.join(constructions)} }}" if constructions else "global::System.Array.Empty<global::Buckminster.IModule>()"
    web_program = "\n".join([
        "// <auto-generated/> by the Buckminster tooling from project.xml; rewritten on every build.",
        "internal static class Program",
        "{",
        "    private static async global::System.Threading.Tasks.Task Main()",
        "    {",
        f"        await global::Buckminster.Host.Web.HostWeb.Start({_cs_string(project.name)}, {usergame_expression}, {modules_expression});",
        "    }",
        "}",
        "",
    ])
    # The page: the host appends each window's canvas to the body (src/host-web/cs/host.js), and this page's CSS decides how big a window is shown, which is its size: here every window fills the viewport, the default export. The import map and fingerprinted names are filled in at publish.
    web_page = "\n".join([
        "<!DOCTYPE html>",
        "<!-- Generated by the Buckminster tooling from project.xml and rewritten on every build; edits are lost. -->",
        "<html>",
        "<head>",
        f"  <title>{html.escape(project.name)}</title>",
        "  <meta charset=\"UTF-8\">",
        "  <meta name=\"viewport\" content=\"width=device-width, initial-scale=1.0, viewport-fit=cover\">",
        "  <style>body { margin: 0; background: #000; } .buckminster-window { position: fixed; inset: 0; width: 100%; height: 100%; }</style>",
        "  <link rel=\"preload\" id=\"webassembly\" />",
        "  <script type=\"importmap\"></script>",
        "  <script type=\"module\" src=\"main#[.{fingerprint}].js\"></script>",
        "</head>",
        "<body></body>",
        "</html>",
        "",
    ])
    web_main = "// Generated by the Buckminster tooling and rewritten on every build; edits are lost.\n"
    for script in _PAGE_SCRIPTS:
        with open(os.path.join(engine_root, script), encoding="utf-8") as handle:
            web_main += handle.read()
    def program(host: str) -> str:
        return "\n".join([
            "// <auto-generated/> by the Buckminster tooling from project.xml; rewritten on every build.",
            "internal static class Program",
            "{",
            "    private static int Main(string[] args)",
            "    {",
            f"        return global::{host}.Run({_cs_string(project.name)}, {usergame_expression}, {modules_expression}, args);",
            "    }",
            "}",
            "",
        ])

    android_program = "\n".join([
        "// <auto-generated/> by the Buckminster tooling from project.xml; rewritten on every build.",
        "#nullable enable",
        # Before Android 16, an app that doesn't ask for them gets no Back callbacks, which is how the engine hears of Back (src/host-android-app/cs/GameActivity.cs).
        "[global::Android.App.Application(EnableOnBackInvokedCallback = true)]",
        "internal sealed class ProjectApplication : global::Buckminster.Host.AndroidApp.GameApplication",
        "{",
        "    public ProjectApplication(global::System.IntPtr handle, global::Android.Runtime.JniHandleOwnership ownership) : base(handle, ownership)",
        "    {",
        "    }",
        "",
        "    public override string ProjectName",
        "    {",
        f"        get {{ return {_cs_string(project.name)}; }}",
        "    }",
        "",
        "    public override global::Buckminster.IUsergame? CreateUsergame()",
        "    {",
        f"        return {usergame_expression};",
        "    }",
        "",
        "    public override global::System.Collections.Generic.IReadOnlyList<global::Buckminster.IModule> CreateModules()",
        "    {",
        f"        return {modules_expression};",
        "    }",
        "}",
        "",
    ])
    solution_projects = [path for path in ([library] if library else [])] + list(tests)
    solution = "\n".join([
        "<Solution>",
        *(f"    <Project Path=\"{_msbuild_path(os.path.relpath(path, generated))}\" />" for path in solution_projects),
        "    <Project Path=\"desktop/Desktop.csproj\" />",
        "</Solution>",
        "",
    ])
    files = {
        ".gitignore": "# Generated build glue; every file here is rewritten on every build.\n*\n",
        "Project.props": project_props,
        "ProjectTests.props": tests_props,
        "Project.slnx": solution,
        os.path.join("android", "Android.csproj"): android_project,
        os.path.join("android", "Program.g.cs"): android_program,
        os.path.join("android", "icon.xml"): _ANDROID_ICON,
        os.path.join("android", "manifest.xml"): _android_manifest(project.app),
        # Storage.SavesDirectory (src/host-android/cs/HostAndroid.cs).
        os.path.join("android", "backup_rules.xml"): _android_backup_rules("saves"),
        # A path that is never there: saves restored whenever a development app is installed again would be in the way.
        os.path.join("android", "backup_rules_development.xml"): _android_backup_rules("nothing-in-development"),
        os.path.join("desktop", "Desktop.csproj"): desktop_project,
        os.path.join("desktop", "Program.g.cs"): program("Buckminster.Host.Desktop.HostDesktop"),
        os.path.join("ios", "Ios.csproj"): ios_project,
        os.path.join("ios", "Program.g.cs"): program("Buckminster.Host.Ios.HostIos"),
        os.path.join("web", "Web.csproj"): web_project,
        os.path.join("web", "Program.g.cs"): web_program,
        os.path.join("web", "wwwroot", "index.html"): web_page,
        os.path.join("web", "wwwroot", "main.js"): web_main,
    }
    return Layout(project_dir=project_dir, name=project.name, executable=executable, library=library, tests=tests, files=files, shaders=shaders, content=content if has_content else None, notices=notices.GameNotices(own=game_notices(project_dir, project.name, project.nuget_licenses), nuget=stated_licenses), closure=tuple(closure), modules=modules, opted=opted, app=project.app)


# Where write puts copies of the Android app's icon, relative to the generated dir: Android takes only some file names, and a project's may be others.
ANDROID_ICON_FOREGROUND = os.path.join("android", "icon_foreground.png")
ANDROID_ICON_BACKGROUND = os.path.join("android", "icon_background.png")
# Where write mirrors the project's content for the web executable, relative to the generated dir.
WEB_CONTENT_MIRROR = os.path.join("web", "wwwroot", CONTENT_DIR)


def mirror(source: str | None, target: str) -> None:
    """Makes `target` an exact copy of the directory `source` (or removes it when `source` is None), following symlinked directories as desktop reads do, and refreshing only files whose size or modification time differ, so an unchanged tree costs a walk and MSBuild's incremental checks hold. Each file is a hard link where the filesystem allows, so the mirror costs no space; a copy otherwise."""
    if source is None:
        if os.path.islink(target):
            os.remove(target)
        elif os.path.lexists(target):
            shutil.rmtree(target)
        return
    os.makedirs(target, exist_ok=True)
    for directory, subdirs, names in os.walk(target, topdown=False):
        relative = os.path.relpath(directory, target)
        for name in names:
            if not os.path.isfile(os.path.join(source, relative, name)):
                os.remove(os.path.join(directory, name))
        for name in subdirs:
            if not os.path.isdir(os.path.join(source, relative, name)):
                shutil.rmtree(os.path.join(directory, name))
    for directory, subdirs, names in os.walk(source, followlinks=True):
        subdirs.sort()
        relative = os.path.relpath(directory, source)
        os.makedirs(os.path.join(target, relative), exist_ok=True)
        for name in sorted(names):
            origin = os.path.join(directory, name)
            copy = os.path.join(target, relative, name)
            if os.path.isfile(copy):
                have = os.stat(copy)
                want = os.stat(origin)
                if have.st_size == want.st_size and have.st_mtime_ns == want.st_mtime_ns:
                    continue
                os.remove(copy)
            try:
                os.link(origin, copy)
            except OSError:
                # Across filesystems, or where links aren't supported.
                shutil.copy2(origin, copy)


def _write_image(origin: str, copy: str) -> None:
    """Makes `copy` hold what `origin` does, dated when that last changed here: .NET's android workload passes over an image older than the one it last took, as an earlier drawing put back would be."""
    with open(origin, "rb") as handle:
        data = handle.read()
    if os.path.isfile(copy):
        with open(copy, "rb") as handle:
            if handle.read() == data:
                return
    with open(copy, "wb") as handle:
        handle.write(data)


def write(layout: Layout) -> None:
    """Writes the generated files, rewriting only those whose content changed so MSBuild's incremental checks hold, and mirrors the project's content for the web executable."""
    generated = os.path.join(layout.project_dir, GENERATED_DIR)
    mirror(layout.content, os.path.join(generated, WEB_CONTENT_MIRROR))
    for name, content in layout.files.items():
        path = os.path.join(generated, name)
        os.makedirs(os.path.dirname(path), exist_ok=True)
        if os.path.exists(path):
            with open(path, encoding="utf-8", newline="") as handle:
                if handle.read() == content:
                    continue
        with open(path, "w", encoding="utf-8", newline="\n") as handle:
            handle.write(content)
    if layout.app.icon is not None:
        for source, name in ((layout.app.icon.foreground, ANDROID_ICON_FOREGROUND), (layout.app.icon.background, ANDROID_ICON_BACKGROUND)):
            _write_image(os.path.join(layout.project_dir, source), os.path.join(generated, name))


def discover(engine_root: str) -> list[str]:
    """The projects the engine's own build and tests cover: each directory with a project.xml in one of conventions.PROJECT_DIRS, sorted."""
    return sorted(project for directory in conventions.PROJECT_DIRS for project in _projects_in(engine_root, directory))


def discover_test_projects(engine_root: str) -> list[str]:
    """Those of discover's projects that exist to test the engine, whose runs count toward its coverage (tools/lib/coverageruns.py), sorted: a demo's never do."""
    return _projects_in(engine_root, conventions.TEST_PROJECTS_DIR)


def _projects_in(engine_root: str, directory: str) -> list[str]:
    return sorted(os.path.dirname(path) for path in glob.glob(os.path.join(engine_root, *directory.split("/"), "*", PROJECT_FILE)))


def prepare(project_dir: str, engine_root: str, shader_tools: shadergen.ShaderTools) -> Layout:
    """Generates a project's glue and compiles its shaders: everything a build or publish of its executables needs before dotnet runs. A failing shader raises shadergen.ShaderError."""
    layout = plan(project_dir, engine_root)
    write(layout)
    if layout.shaders is not None:
        shadergen.build_tree(layout.shaders, shader_tools)
    return layout


def build(project_dir: str, engine_root: str, dotnet: str, shader_tools: shadergen.ShaderTools) -> Layout:
    """Generates a project's glue, compiles its shaders, and builds its solution (library, tests, executable), as the default build type. A failing build raises ProjectBuildError after dotnet has printed its errors; a failing shader raises shadergen.ShaderError."""
    layout = prepare(project_dir, engine_root, shader_tools)
    _dotnet_build(layout, engine_root, dotnet, layout.solution, [])
    _write_desktop_notices(layout, engine_root, dotnet, [])
    return layout


def build_tests(project_dir: str, engine_root: str, dotnet: str, shader_tools: shadergen.ShaderTools) -> Layout:
    """build's test programs alone, and the library they test: no executable, so neither a running game's files nor what only shipping one asks (the notices of its packages) can stop the tests. Raises as build does."""
    layout = prepare(project_dir, engine_root, shader_tools)
    for csproj in layout.tests:
        _dotnet_build(layout, engine_root, dotnet, csproj, [])
    return layout


def tests_command(layout: Layout, dotnet: str, test_args: list[str]) -> list[str]:
    """The `dotnet test` of a built project's test programs, all of them, run with cwd the engine's root for its global.json. `test_args` go to every one of the programs, past the `--`, so that dotnet itself takes none: a `-c Release` would have it run what an earlier build left.

    It fails when no test ran. Without `test_args` it also fails when any one program ran none, so that a program whose tests are no longer found can't pass; with them it doesn't, since they may pick tests that only some of the programs have."""
    # --no-build: the build is the caller's, which may have left out the project's executables. The results go in the project, not in the cwd.
    return [dotnet, "test", "--solution", layout.solution, "--no-build", "--results-directory", os.path.join(layout.project_dir, GENERATED_DIR, "TestResults"), "--", *(test_args or ["--minimum-expected-tests", "1"])]


def build_desktop(project_dir: str, engine_root: str, dotnet: str, shader_tools: shadergen.ShaderTools, properties: list[str]) -> Layout:
    """build's desktop executable alone, and the library it references, without the project's tests: what running the game needs, built with MSBuild `properties` (a build type's, buildtype.BuildType.msbuild_properties). Raises as build does."""
    layout = prepare(project_dir, engine_root, shader_tools)
    build_desktop_prepared(layout, engine_root, dotnet, properties)
    return layout


def build_desktop_prepared(layout: Layout, engine_root: str, dotnet: str, properties: list[str]) -> None:
    """build_desktop past the glue and shaders, for a project something has already prepared (the full build's build-projects), so a caller beside others reading the glue doesn't rewrite it. Raises ProjectBuildError as build does."""
    _dotnet_build(layout, engine_root, dotnet, layout.desktop_project, properties)
    _write_desktop_notices(layout, engine_root, dotnet, properties)


def _dotnet_build(layout: Layout, engine_root: str, dotnet: str, target: str, properties: list[str]) -> None:
    command = [dotnet, "build", target, *properties]
    print("Executing: " + " ".join(command))
    # cwd in the engine, whose global.json pins the SDK and opts into the test runner; a project outside the checkout has none of its own.
    code = subprocess.run(command, cwd=engine_root).returncode
    if code != 0:
        raise ProjectBuildError(f"building {layout.project_dir} failed (dotnet exit {code}; its errors are above)")


def _write_desktop_notices(layout: Layout, engine_root: str, dotnet: str, build_properties: list[str]) -> None:
    """The desktop output's .NET license notices and the game's own, beside the engine's native half that the executable's src/NativeDesktop.props copies in (tools/lib/notices.py)."""
    properties = msbuild_properties(layout.desktop_project, engine_root, dotnet, build_properties, ["TargetPath", "MSBuildProjectExtensionsPath"])
    try:
        notices.write_output(os.path.dirname(properties["TargetPath"]), properties["MSBuildProjectExtensionsPath"], f"{os.path.splitext(os.path.basename(properties['TargetPath']))[0]} (desktop build)", engine=None, game=layout.notices)
    except notices.NoticesError as error:
        raise ProjectError(str(error)) from error


def msbuild_properties(csproj: str, engine_root: str, dotnet: str, build_properties: list[str], names: list[str]) -> dict[str, str]:
    """MSBuild's values of a generated executable project's `names` in the build `build_properties` make, so callers never hand-assemble bin/ and obj/ paths."""
    # Through a file, which MSBuild writes as UTF-8: on Windows its console output is in the console's code page, which would garble a path outside ASCII (ARCHITECTURE.md "Build tooling").
    with tempfile.TemporaryDirectory() as scratch:
        answer_path = os.path.join(scratch, "properties.txt")
        result = util.run_console_text([dotnet, "msbuild", csproj, *build_properties, *[f"-getProperty:{name}" for name in names], f"-getResultOutputFile:{answer_path}"], cwd=engine_root, timeout=120)
        # Infrastructure, not a user mistake: the project just built.
        if result.returncode != 0:
            raise RuntimeError(f"could not ask MSBuild for {csproj}'s {', '.join(names)} (exit {result.returncode}): {result.stderr.strip() or result.stdout.strip()}")
        with open(answer_path, encoding="utf-8-sig") as answer_file:
            answer = answer_file.read()
    # MSBuild answers one property as its bare value, several as JSON.
    try:
        values = json.loads(answer)["Properties"] if len(names) > 1 else {names[0]: answer.strip()}
    except (json.JSONDecodeError, KeyError) as error:
        raise RuntimeError(f"could not read MSBuild's answer for {csproj}'s {', '.join(names)}: {error}: {answer.strip()}") from error
    if not all(values.get(name) for name in names):
        raise RuntimeError(f"MSBuild gave {csproj} no {', '.join(name for name in names if not values.get(name))}")
    return {name: str(values[name]) for name in names}


def executable(layout: Layout, engine_root: str, dotnet: str, properties: list[str]) -> str:
    """The desktop executable's dll as MSBuild names it in the build `properties` make (a build type's, buildtype.BuildType.msbuild_properties), so callers never hand-assemble bin/ paths."""
    return msbuild_properties(layout.desktop_project, engine_root, dotnet, properties, ["TargetPath"])["TargetPath"]


def export_publish_dir(layout: Layout, lane_kind: str) -> str:
    """Where an export publishes the web executable before copying its page into the export, beside the dev publishes and one dir per export lane, so it never replaces a dev publish's page."""
    return os.path.join(layout.project_dir, GENERATED_DIR, "export-publish", lane_kind)


def web_publish_dir(layout: Layout, variant: webvariant.WebVariant) -> str:
    """Where the web executable's page is published as one web build variant; its wwwroot/ is the servable page. Beside the generated glue, so no path names the target framework, and one dir per variant, so publishing one never replaces another's page."""
    return os.path.join(layout.project_dir, GENERATED_DIR, "web-publish", variant.name)



def game_notices(project_dir: str, name: str, nuget_licenses: tuple[notices.NugetLicense, ...]) -> str | None:
    """The game's own notices (notices.game_notices, titled with the project's `name`): its license files, found by name (notices.is_game_license_file) in every folder but its tests, MSBuild's outputs and dot-folders, following symlinked folders as the content mirror does, each listed under its folder; None when it has none. A file that `nuget_licenses` names is one of them if its name says so, since it may credit the files beside it too. Each credits the files beside it and in folders under it, a convention the tooling checks only inside content/, the one folder whose every file ships: there a license file with no other file beside or under it is refused, since what it credited is gone. Refused anywhere: a text file named almost like one (notices.is_near_game_license_file), which wouldn't ship, unless `nuget_licenses` names it, and one that isn't text (notices.read_game_license). Folder names compare as the filesystem does, so a Content/ folder on Windows is the content folder. Raises ProjectError, worded for whoever keeps the files, an artist as often as not."""
    texts: dict[str, dict[str, str]] = {}
    of_packages = {os.path.normcase(entry.file) for entry in nuget_licenses}
    content_files: list[tuple[str, ...]] = []
    licenses: list[tuple[tuple[str, ...], str, str]] = []
    for root, folders, files in os.walk(project_dir, followlinks=True):
        parts = () if root == project_dir else tuple(os.path.relpath(root, project_dir).split(os.sep))
        skipped: set[str] = {os.path.normcase(folder) for folder in _LICENSE_SKIPPED_ROOTS} if not parts else set()
        folders[:] = sorted(folder for folder in folders if not folder.startswith(".") and os.path.normcase(folder) not in skipped)
        in_content = bool(parts) and os.path.normcase(parts[0]) == os.path.normcase(CONTENT_DIR)
        for file in sorted(files):
            shown = "/".join((*parts, file))
            if notices.is_game_license_file(file):
                licenses.append((parts, file, shown))
            elif notices.is_near_game_license_file(file) and os.path.normcase(shown) not in of_packages:
                raise ProjectError(f"{project_dir}: {shown} is named like a license file but not quite, so it wouldn't ship with the game: name it LICENSE.txt, CREDITS.txt or a name ARCHITECTURE.md \"Projects\" lists (LICENSE-<anything>.txt works), or rename it away from the word if it isn't one.")
            elif in_content:
                content_files.append(parts)
    for parts, file, shown in licenses:
        if parts and os.path.normcase(parts[0]) == os.path.normcase(CONTENT_DIR) and not any(found[:len(parts)] == parts for found in content_files):
            raise ProjectError(f"{project_dir}: the license file {shown} credits nothing the game ships: no other file is in its folder or in folders under it. Delete it if what it credited is gone, or move it beside the files it credits.")
        try:
            texts.setdefault("/".join(parts) if parts else _PROJECT_FOLDER, {})[file] = notices.read_game_license(os.path.join(project_dir, *parts, file), shown)
        except notices.NoticesError as error:
            raise ProjectError(f"{project_dir}: {error}") from error
    return notices.game_notices(f"{name}: notices", texts)
