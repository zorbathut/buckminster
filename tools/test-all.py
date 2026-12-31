"""Runs the test matrix, or part of it.

The full matrix: both languages on all three run targets (linux native, wasm-desktop/Node, web/browser; lib/matrix.py's Target is the build axis CI splits on, one per web variant), every project's generic desktop and web runs and the demo project's scripted smokes, plus the static gates as their own rows, with a per-row summary. `--target` and `--row` run part of it (lib/matrix.py), provisioning and building only what that part needs. Sections run concurrently (lib/sections.py), each printed whole in the order below once it and those before it finish. Every section runs even after a failure, except one whose input a failed section was meant to produce; the exit code is nonzero if anything failed. `./tool.bat test` is the quick native slice."""

import contextlib
import dataclasses
import filecmp
import functools
import json
import os
import re
import shutil
import subprocess
import sys
import secrets
import socket
import tempfile
import time
import traceback
from collections.abc import Callable, Generator, Mapping
from types import MappingProxyType
from typing import Any, cast

from lib import androidapp
from lib import androidemulator
from lib import androidexport
from lib import androidexportcheck
from lib import androidprocessor
from lib import androidsdk
from lib import androidsigning
from lib import androidsmoke
from lib import binaryid
from lib import browsers
from lib import buildguard
from lib import buildtargets
from lib import buildtype
from lib import cli
from lib import desktopsmoke
from lib import export
from lib import gpuvalidation
from lib import iosapp
from lib import iossmoke
from lib import linkset
from lib import matrix
from lib import notices
from lib import provision
from lib import platforms
from lib import projectgen
from lib import projectsmoke
from lib import rustc
from lib import sections
from lib import shadergen
from lib import simulator
from lib import smokeinput
from lib import softvulkan
from lib import suites
from lib import timing
from lib import timingrecord
from lib import toolchains
from lib import util
from lib import vocabulary
from lib import wasmbrowser
from lib import wasmnative
from lib import websmoke
from lib import webvariant
from lib import windowlost
from lib import windowsmoke
from lib import xsession

def _banner(name: str) -> None:
    print()
    print(f"======== {name} ========")


def _run_section(command: list[str], cwd: str, env: dict[str, str] | None = None, timeout: float | None = None) -> bool:
    print("Executing: " + " ".join(command))
    with timing.span(timing.command_label(command, util.repo_root())) as timed:
        try:
            timed.ok = subprocess.run(command, cwd=cwd, env=env, timeout=timeout).returncode == 0
        except subprocess.TimeoutExpired:
            print(f"FAIL: timed out after {timeout}s (if this is a C# wasm cell, the usual suspect is a genuinely-async test deadlocking under RunOnMainThread -- see RunnerInProcess.cs)")
            timed.ok = False
    return timed.ok


def _run_browser_page(browser: browsers.Browser, opener: wasmbrowser.PageOpener, executable: str, serve_dir: str, page: str, label: str, dump_dir: str, screen: wasmbrowser.Screen, isolated: bool) -> bool:
    with timing.span(f"page {timing.label(label, util.repo_root())}") as timed:
        timed.ok = _browser_page_passes(browser, opener, executable, serve_dir, page, label, dump_dir, screen, isolated)
    return timed.ok


# `opener` loads the page: the browser's own (browsers.Browser.open_page), or the one its row shares (browsers.Browser.shared_opener).
def _browser_page_passes(browser: browsers.Browser, opener: wasmbrowser.PageOpener, executable: str, serve_dir: str, page: str, label: str, dump_dir: str, screen: wasmbrowser.Screen, isolated: bool) -> bool:
    try:
        run = wasmbrowser.run_page(functools.partial(opener, executable, serve_dir, page, screen, None, isolated))
    except (RuntimeError, OSError) as error:
        # TimeoutError is an OSError; either way the section fails and the summary still prints.
        print(f"FAIL: {label}: {error}")
        return False
    print(run.text)
    if run.console:
        print("--- page console ---")
        print("\n".join(run.console))
    for path in wasmbrowser.save_golden_failures(run.text, dump_dir):
        print(f"golden failure dump: {path}")
    if run.code is None:
        print(f"FAIL: {label}: the page never produced the BUCKMINSTER-TEST-EXIT sentinel (see captured output above)")
        if browser.trace_opener is not None:
            _trace_rerun(browser.trace_opener, executable, serve_dir, page, label, screen, isolated)
        else:
            print(f"no traced rerun: {browser.name}'s driver can't collect caught exceptions (WAITING.md \"WebDriver BiDi: no pause on caught exceptions\"); the Chrome row's rerun names them if it fails the same way")
        return False
    return run.code == 0


# After an abort or hang, one more run with every JS exception traced (browsers.Browser.trace_opener), so the failure names the exception behind it (an abort over a swallowed JS exception otherwise says only "panic in a function that cannot unwind"). Diagnostic only: the cell has failed whatever this run does, and tracing shifts timing enough that it may not fail at all.
def _trace_rerun(trace_opener: wasmbrowser.PageOpener, executable: str, serve_dir: str, page: str, label: str, screen: wasmbrowser.Screen, isolated: bool) -> None:
    print(f"--- {label}: rerunning with JS exceptions traced ---")
    try:
        with timing.span("traced rerun"):
            run = wasmbrowser.run_page(functools.partial(trace_opener, executable, serve_dir, page, screen, None, isolated))
    except (RuntimeError, OSError) as error:
        print(f"the traced rerun failed to run: {error}")
        return
    outcome = "aborted or hung again" if run.code is None else f"exited {run.code} this time"
    print(f"the traced rerun {outcome}; {len(run.caught)} JS exceptions beyond the runtime's routine ones, the latest last:")
    print("\n".join(run.caught[-8:]))
    if run.code is None:
        print("--- traced rerun's console tail ---")
        print("\n".join(run.console[-12:]))


# A headed browser's screen for the block: an Xvfb of its own on Linux, logging to log_path, and the session's own desktop on Windows and macOS, which have no display a test can own.
@contextlib.contextmanager
def _headed_screen(log_path: str) -> Generator[wasmbrowser.Screen, None, None]:
    if matrix.Platform.current().shared_desktop:
        yield wasmbrowser.DESKTOP
        return
    os.makedirs(os.path.dirname(log_path), exist_ok=True)
    with xsession.xvfb(log_path, xsession.SCREEN) as display:
        yield wasmbrowser.x_display(display)


# The desktop demo smoke: the demo project's built executable runs its headless composition to 100 ticks and exits clean (verdict: desktopsmoke.judge). Runs the dll scons built (dotnet run would rebuild outside scons's rust-before-dotnet ordering).
@timing.timed_passed("smoke")
def _run_desktop_smoke(dotnet: str, dll: str) -> bool:
    command = [dotnet, dll, "--headless"]
    print("Executing: " + " ".join(command))
    ok = True
    try:
        completed = util.run_console_text(command, cwd=util.repo_root(), timeout=120)
        print(completed.stdout, end="")
        if completed.stderr:
            print("--- host stderr ---")
            print(completed.stderr, end="")
        for reason in desktopsmoke.judge(completed.returncode, completed.stdout, completed.stderr):
            print(f"FAIL: {reason}")
            ok = False
    except subprocess.TimeoutExpired as error:
        # The exception carries whatever the host printed before hanging; swallowing it would make a hang undiagnosable.
        for stream_name, partial in (("stdout", error.stdout), ("stderr", error.stderr)):
            # The runtime type varies by platform even with text=True (bytes on POSIX, str on Windows), so cast to object (a cast defeats pyright's narrowing, an annotation doesn't) and handle both.
            partial_widened = cast(object, partial)
            if partial_widened:
                print(f"--- partial {stream_name} before timeout ---")
                print(partial_widened.decode(errors="replace") if isinstance(partial_widened, bytes) else partial_widened)
        print("FAIL: the desktop host timed out after 120s; the demo usergame never queued exit (partial output above)")
        ok = False
    return ok


# The windowed demo smokes: the same executable on an owned Xvfb with lavapipe, driven by xdotool, each dumping its failed screenshots next to the dll, where CI's failure upload collects them. windowsmoke steps it through input, resizes and screenshots; windowlost destroys its window from outside (another X client's XDestroyWindow), and the run must end through the game's close path.
def _run_windowed_smoke(dotnet: str, dll: str) -> bool:
    return windowsmoke.report(lambda: windowsmoke.run(dotnet, dll, util.repo_root(), os.path.join(os.path.dirname(dll), "golden-failures")))


def _run_window_lost_smoke(dotnet: str, dll: str) -> bool:
    return windowsmoke.report(lambda: windowlost.run(dotnet, dll, util.repo_root(), os.path.join(os.path.dirname(dll), "golden-failures")))


def _report_page(drive: Callable[[], websmoke.Outcome]) -> bool:
    """Runs a page driver and prints the page's console and each reason it failed; True for a pass."""
    try:
        outcome = drive()
    except (RuntimeError, OSError) as error:
        print(f"FAIL: {error}")
        return False
    print("--- page console ---")
    print("\n".join(outcome.console))
    for reason in outcome.reasons:
        print(f"FAIL: {reason}")
    return not outcome.reasons


def _publish_wasm(dotnet: str, csproj: str, out: str, variant: webvariant.WebVariant, game: notices.GameNotices) -> str | None:
    try:
        wwwroot = wasmnative.publish(dotnet, csproj, out, util.repo_root(), variant, wasmnative.dev_flavour(variant), game)
    except wasmnative.PublishError as error:
        print(f"FAIL: {error}")
        return None
    # Checked here rather than in every publish because a game may lower the cap; the engine's own executables keep src/WasmLink.props's for their variant.
    if mismatch := wasmnative.find_heap_maximum_mismatch(wwwroot, variant):
        print(f"FAIL: {mismatch}")
        return None
    return wwwroot


# The demo project, which the scripted smokes and the release exports run.
_DEMO_DIR = os.path.join(util.repo_root(), "src", "test-projects", "usergame")


def _project_layout(project_dir: str) -> projectgen.Layout | None:
    """A project's layout, or None after reporting why it can't be planned."""
    try:
        return projectgen.plan(project_dir, util.repo_root())
    except projectgen.ProjectError as error:
        print(f"FAIL: {error}")
        return None


# A project's web executable, published for the variant's page rows; the build's build-projects step already generated its glue.
def _publish_web_page(dotnet: str, project_dir: str, variant: webvariant.WebVariant) -> bool:
    layout = _project_layout(project_dir)
    if layout is None:
        return False
    page = _publish_wasm(dotnet, layout.web_project, projectgen.web_publish_dir(layout, variant), variant, layout.notices)
    if page is None:
        return False
    if problems := notices.output_problems(page, notices.WEB_EXPECTED, layout.notices):
        for problem in problems:
            print(f"FAIL: {problem}")
        return False
    return True


# The web page smoke: the demo project's web executable, as its publish row left it, loaded in a headed browser (driver and verdict: websmoke).
def _run_web_page_smoke(browser: browsers.Browser, executable: str, variant: webvariant.WebVariant) -> bool:
    layout = _project_layout(_DEMO_DIR)
    if layout is None:
        return False
    out = projectgen.web_publish_dir(layout, variant)
    return _report_page(lambda: websmoke.run(browser, executable, wasmnative.served_dir(out), os.path.join(out, browser.name, "smoke-failures"), variant.isolated))


# The web page's render-failure notice: the demo project's web executable, as its publish row left it, loaded in a Firefox with WebGPU turned off (driver and verdict: websmoke.run_notice).
def _run_web_page_notice(firefox: str, variant: webvariant.WebVariant) -> bool:
    layout = _project_layout(_DEMO_DIR)
    if layout is None:
        return False
    return _report_page(lambda: websmoke.run_notice(firefox, wasmnative.served_dir(projectgen.web_publish_dir(layout, variant)), variant.isolated))


# The web page's start-failure notice: the same page broken so that the runtime, or the project, can't start (driver and verdict: websmoke.run_start_notice).
def _run_web_page_start_notice(firefox: str, variant: webvariant.WebVariant) -> bool:
    layout = _project_layout(_DEMO_DIR)
    if layout is None:
        return False
    publish = projectgen.web_publish_dir(layout, variant)
    return _report_page(lambda: websmoke.run_start_notice(firefox, wasmnative.served_dir(publish), os.path.join(publish, "start-notice"), variant.isolated))


# An export row's folder, in the tree's own folder for them (buildguard.TEST_EXPORTS), which crash recovery spares, since an export refuses a folder recovery would delete. The web export lasts until its row's next run clears it, so the rows that read it find it; they need the row, so they never read one an earlier run left. The desktop export, which nothing else reads, its row removes on passing, being the larger. The readers' failure dumps go under _export_smoke_dir, which the row clears with the export.
def _export_out(row_name: str) -> str:
    return os.path.join(util.repo_root(), buildguard.TEST_EXPORTS, row_name)


# Where the rows reading an export dump their failures, each under its own subdirectory: beside the export, in the tree, where CI's upload and the remote worker collect smoke-failures.
def _export_smoke_dir(row_name: str) -> str:
    return _export_out(row_name) + "-smoke"


def _export_demo(context: "Context", target_name: str, row_name: str, symbols: str) -> str | None:
    """Exports the demo project as `target_name` through the command's own entry point (export.export_project), its checks and build included, and returns the export's folder."""
    out = _export_out(row_name)
    for leftover in (out, out + ".partial", _export_smoke_dir(row_name)):
        _remove_tree(leftover)
    os.makedirs(os.path.dirname(out), exist_ok=True)
    try:
        target = export.parse_target(target_name, matrix.Host.current())
        return export.export_project(context.tc.dotnet, context.tc.cargo, context.tc.dxc, toolchains.tool_env(context.tc), _DEMO_DIR, target, symbols, out)
    except (export.ExportError, export.BuildError, projectgen.ProjectError, shadergen.ShaderError, wasmnative.PublishError) as error:
        print(f"FAIL: {error}")
        return None


def _stamp_problems(game: str, record: dict[str, object], assemblies: list[str]) -> list[str]:
    """Whether each assembly with a PDB carries its own repository's revision: the engine's packages and host the engine's, the rest (the game's library and executable) the project's. In the engine's own checkout the two are equal, so the mapping itself is pinned by projectgen_test."""
    engine_assemblies = {os.path.splitext(os.path.basename(package.project))[0] for package in projectgen.load_packages(util.repo_root()).values()} | {"Buckminster.Host.Desktop", "Buckminster.Host.Web"}
    problems: list[str] = []
    for assembly in assemblies:
        own = record["engine_revision"] if os.path.splitext(os.path.basename(assembly))[0] in engine_assemblies else record["project_revision"]
        if not own:
            problems.append(f"the record has no revision for {assembly}'s repository, though it is a git checkout")
            continue
        with open(os.path.join(game, assembly), "rb") as handle:
            if f"+{own}".encode() not in handle.read():
                problems.append(f"{assembly} doesn't carry its repository's revision +{own}")
    return problems


def _content_problems(source: str, shipped: str) -> list[str]:
    """Each file of a project's content that an export doesn't carry byte for byte."""
    problems: list[str] = []
    for directory, subdirs, names in os.walk(source):
        subdirs.sort()
        for name in sorted(names):
            relative = os.path.relpath(os.path.join(directory, name), source)
            copy = os.path.join(shipped, relative)
            if not os.path.isfile(copy):
                problems.append(f"the export doesn't ship content/{relative}")
                continue
            with open(os.path.join(source, relative), "rb") as origin, open(copy, "rb") as handle:
                if origin.read() != handle.read():
                    problems.append(f"the export's content/{relative} differs from the project's")
    return problems


def _native_binary_problems(game: str, platform: platforms.Platform, binary: dict[str, Any]) -> list[str]:
    """Whether the engine's native library, which the record's entry `binary` describes, belongs to its debug file, and it, the wgpu-native beside it and the executable are built for `platform`."""
    problems: list[str] = []
    debug_file = os.path.join(game, binary["debug_files"][0])
    # One that isn't there is reported with every other missing debug file (_export_desktop).
    if os.path.isfile(debug_file):
        with open(debug_file, "rb") as handle:
            debug = handle.read()
        if platform.debug_split == platforms.DebugSplit.GNU_DEBUGLINK:
            matches = binaryid.elf_build_id(debug) == binary["elf_build_id"]
        else:
            matches = binaryid.native_pdb_guid(debug) == binary["pdb_guid"]
        if not matches:
            problems.append(f"{binary['debug_files'][0]} isn't {binary['path']}'s: their ids differ")
    for name in (platform.library, platform.wgpu_native, platform.executable("BuckminsterDemo")):
        with open(os.path.join(game, name), "rb") as handle:
            arch = binaryid.architecture(handle.read())
        if arch != platform.host.arch:
            problems.append(f"{name} is built for {arch.value}, not {platform.host.arch.value}")
    return problems


def _export_desktop(context: "Context") -> bool:
    """The desktop export row, with the symbols shipped (the web row keeps them, so both modes run): the demo exported for this host's platform (whose own leak scan, pathleaks.py, refuses any path of this machine) runs headless from its folder alone; each assembly carries its repository's revision; each debug file the record names sits beside its binary, the Rust library's matching it by the id they share; the native binaries are built for the platform's architecture; and the demo's content ships beside the executable unchanged."""
    platform = platforms.exported_by(matrix.Host.current())
    if platform is None:
        print(f"FAIL: no desktop export target builds on {matrix.Host.current().name}")
        return False
    out = _export_demo(context, platform.name, _EXPORT_DESKTOP_ROW, export.SYMBOLS_SHIP)
    if out is None:
        return False
    game = os.path.join(out, export.GAME_DIR)
    with open(os.path.join(out, export.SYMBOLS_DIR, export.RECORD_FILE), encoding="utf-8") as handle:
        record = json.load(handle)
    problems = _stamp_problems(game, record, [binary["path"] for binary in record["binaries"] if "mvid" in binary])
    problems += _content_problems(os.path.join(util.repo_root(), "src", "test-projects", "usergame", projectgen.CONTENT_DIR), os.path.join(game, projectgen.CONTENT_DIR))
    problems += _link_set_notice_problems(context.tc.cargo, game, notices.DESKTOP_ROOT, None)
    # The headless run never reads content, so the option that finds it beside the executable is checked where it lands.
    with open(os.path.join(game, "BuckminsterDemo.runtimeconfig.json"), encoding="utf-8") as handle:
        options = json.load(handle).get("runtimeOptions", {}).get("configProperties", {})
    content_option = options.get("Buckminster.ContentDirectory")
    if content_option != projectgen.CONTENT_DIR:
        problems.append(f"the export's content directory option is {content_option!r}, not {projectgen.CONTENT_DIR!r}, beside the executable")
    # The stage titles the demo's window in code, so its project-name option is checked where it lands too.
    project_xml = os.path.join(_DEMO_DIR, projectgen.PROJECT_FILE)
    with open(project_xml, encoding="utf-8") as handle:
        name = projectgen.parse_project(handle.read(), project_xml).name
    if options.get("Buckminster.ProjectName") != name:
        problems.append(f"the export's project name option is {options.get('Buckminster.ProjectName')!r}, not {name!r}")
    for binary in record["binaries"]:
        problems += [f"{binary['path']}'s debug file {debug} isn't beside it in game/" for debug in binary["debug_files"] if not os.path.isfile(os.path.join(game, debug))]
    (native,) = [binary for binary in record["binaries"] if binary["path"] == platform.library]
    problems += _native_binary_problems(game, platform, native)
    for problem in problems:
        print(f"FAIL: {problem}")
    executable = os.path.join(game, platform.executable("BuckminsterDemo"))
    print("Executing: " + executable + " --headless")
    # No DOTNET_ROOT: a self-contained export must run without the .NET install the tool uses.
    env = {name: value for name, value in os.environ.items() if name != "DOTNET_ROOT"}
    try:
        completed = subprocess.run([executable, "--headless"], cwd=out, env=env, capture_output=True, text=True, timeout=120)
    except subprocess.TimeoutExpired:
        print("FAIL: the exported demo timed out after 120s")
        return False
    print(completed.stdout, end="")
    if completed.stderr:
        print("--- host stderr ---")
        print(completed.stderr, end="")
    reasons = desktopsmoke.judge(completed.returncode, completed.stdout, completed.stderr)
    for reason in reasons:
        print(f"FAIL: {reason}")
    if problems or reasons:
        return False
    _remove_tree(out)
    return True


# The row of both Android exports.
_EXPORT_ANDROID_ROW = "export-android"
# The desktop export's row.
_EXPORT_DESKTOP_ROW = "export-desktop"
# The web export's row, which its page rows need and read from, and the target it exports.
_EXPORT_WEB_ROW = "export-web-release"
_EXPORT_WEB_TARGET = "web-release"


def _export_web(context: "Context") -> bool:
    """The web export row, with the symbols kept: the demo exported for web-release serves no names section and keeps a names map in symbols/ that belongs to its module (the export's own leak scan refuses any path of this machine), and carries its notices. Its page rows smoke it in each browser (_export_web_page)."""
    out = _export_demo(context, _EXPORT_WEB_TARGET, _EXPORT_WEB_ROW, export.SYMBOLS_KEEP)
    layout = _project_layout(_DEMO_DIR)
    if out is None or layout is None:
        return False
    game = os.path.join(out, export.GAME_DIR)
    with open(os.path.join(out, export.SYMBOLS_DIR, export.RECORD_FILE), encoding="utf-8") as handle:
        (module,) = json.load(handle)["binaries"]
    problems = [problem for problem in [wasmnative.find_names_problem(os.path.join(game, module["path"]), os.path.join(out, export.SYMBOLS_DIR, *module["debug_files"]))] if problem is not None]
    problems += notices.output_problems(game, notices.WEB_EXPORT_EXPECTED, layout.notices)
    problems += _link_set_notice_problems(context.tc.cargo, game, notices.WEB_ROOT, notices.WEB_TRIPLE)
    for problem in problems:
        print(f"FAIL: {problem}")
    return not problems


# Whether a demo export's engine notices describe the link its project's packages call for, derived as the export derives it (tools/lib/linkset.py): each third-party crate `root` links for `triple` (None: the host's) with the demo's package features, none that only the packages it leaves out would bring, and Inter just when the text crate is linked.
def _link_set_notice_problems(cargo: str, game: str, root: str, triple: str | None) -> list[str]:
    src = os.path.join(util.repo_root(), "src")
    features = linkset.link_features(projectgen.load_packages(util.repo_root()), list(projectgen.plan(_DEMO_DIR, util.repo_root()).closure))
    try:
        target = triple if triple is not None else rustc.host_triple(cargo)
        metadata = notices.cargo_metadata(cargo, src, target)
        linked = notices.shipped_crates(cargo, src, root, target, features, metadata)
        every = notices.shipped_crates(cargo, src, root, target, None, metadata)
    except (notices.NoticesError, rustc.RustcError) as error:
        return [f"can't work out what the export should link: {error}"]
    path = os.path.join(game, notices.NOTICES_DIR, notices.ENGINE_NOTICES)
    with open(path, encoding="utf-8") as handle:
        text = handle.read()
    linked_names = {crate.name for crate in linked}
    # The notices of the wgpu-native shipped beside the library name its own crates, which may be ones only a left-out package links into the library.
    beside = notices.read_text(notices.wgpu_native_notices_path(target)) if root == notices.DESKTOP_ROOT else ""
    problems = [f"{path} doesn't name {crate.name} {crate.version}, which the demo's packages link" for crate in linked if not crate.workspace and f"\n{crate.name} {crate.version}" not in text]
    problems += [f"{path} names {crate.name} {crate.version}, which only packages the demo leaves out link" for crate in every if not crate.workspace and crate.name not in linked_names and f"\n{crate.name} {crate.version}" in text and f"\n{crate.name} {crate.version}" not in beside]
    fonts = notices.font_components(linked)
    carries_inter = f"\n{notices.INTER_EXPECTED}" in text
    if fonts and not carries_inter:
        problems.append(f"{path} lacks {notices.INTER!r}, though the text crate that embeds it is linked")
    if carries_inter and not fonts:
        problems.append(f"{path} carries {notices.INTER!r}, though the text crate that embeds it isn't linked")
    return problems


def _export_web_page(browser: browsers.Browser) -> Callable[["Context"], bool]:
    """The page smoke in `browser` on the web export's game/, as its export row left it."""
    def run(context: "Context") -> bool:
        target = cast(export.WebTarget, export.parse_target(_EXPORT_WEB_TARGET, matrix.Host.current()))
        return _report_page(lambda: websmoke.run(browser, browser.executable(context.tc), os.path.join(_export_out(_EXPORT_WEB_ROW), export.GAME_DIR), os.path.join(_export_smoke_dir(_EXPORT_WEB_ROW), browser.name, "smoke-failures"), target.variant.isolated))
    return run


# The engine's projects that have tests; the build already generated their glue.
def _tested_projects() -> list[projectgen.Layout]:
    layouts = [projectgen.plan(project_dir, util.repo_root()) for project_dir in projectgen.discover(util.repo_root())]
    return [layout for layout in layouts if layout.tests]


# A smoke's subject: a project's desktop executable, as MSBuild names it, or None after reporting why there's none to run.
def _project_executable(dotnet: str, project_dir: str) -> str | None:
    try:
        layout = projectgen.plan(project_dir, util.repo_root())
        dll = projectgen.executable(layout, util.repo_root(), dotnet, [])
    except (projectgen.ProjectError, RuntimeError) as error:
        print(f"FAIL: {error}")
        return None
    # The output's license notices, which the build wrote (tools/lib/notices.py).
    if problems := notices.output_problems(os.path.dirname(dll), notices.DESKTOP_EXPECTED, layout.notices):
        for problem in problems:
            print(f"FAIL: {problem}")
        return None
    return dll


# The build types whose engine layers differ from the ones the other desktop rows run (which are the default's): the engine optimized, the game either way. debug-all differs from the default only in its native library, and building it here would cost a full unoptimized build of every third-party crate per run.
_CHECKED_CONFIGURATIONS = tuple(build_type for build_type in buildtype.BuildType if build_type.engine_optimized)


# The demo's desktop executable in each of _CHECKED_CONFIGURATIONS (tools/lib/buildtype.py), from the glue the full build generated: each built in its own lane, checked for the native library and the optimization its layers should have, then smoked headless. What it catches: a lane running another type's native library (MSBuild's copy keeps whichever is newer), and an engine or game assembly built at the wrong optimization, as an engine project reached by a second path in another configuration would be.
def _check_configurations(context: "Context") -> bool:
    layout = _project_layout(_DEMO_DIR)
    if layout is None:
        return False
    if layout.library is None:
        print(f"FAIL: {_DEMO_DIR} has no library, so there's no game assembly to check")
        return False
    ok = True
    for build_type in _CHECKED_CONFIGURATIONS:
        print(f"--- {build_type.value} ---")
        properties = build_type.msbuild_properties(layout.desktop_project, util.repo_root())
        try:
            projectgen.build_desktop_prepared(layout, util.repo_root(), context.tc.dotnet, properties)
            dll = projectgen.executable(layout, util.repo_root(), context.tc.dotnet, properties)
        except (projectgen.ProjectError, projectgen.ProjectBuildError) as error:
            print(f"FAIL: {error}")
            ok = False
            continue
        out = os.path.dirname(dll)
        library = util.platformswitch(linux="libbuckminster.so", windows="buckminster.dll", mac="libbuckminster.dylib")
        if not filecmp.cmp(os.path.join(out, library), os.path.join(build_type.native_dir(util.repo_root()), library), shallow=False):
            print(f"FAIL: {build_type.value}'s {library} isn't the one its cargo profile built in {build_type.native_dir(util.repo_root())}")
            ok = False
        # The game's layer: its executable, and its library, whose assembly is its csproj's stem (projects don't override AssemblyName). Every other Buckminster.* beside them is the engine's.
        game = {os.path.basename(dll), os.path.splitext(os.path.basename(layout.library))[0] + ".dll"}
        for name in sorted(os.listdir(out)):
            if not (name in game or (name.startswith("Buckminster.") and name.endswith(".dll"))):
                continue
            with open(os.path.join(out, name), "rb") as handle:
                modes = binaryid.assembly_debugging_modes(handle.read())
            if modes is None:
                print(f"FAIL: {name} has no DebuggableAttribute, which the compiler always emits")
                ok = False
                continue
            optimized = not modes & _DEBUGGING_MODES_DISABLE_OPTIMIZATIONS
            should_be = build_type.game_configuration == "Release" if name in game else build_type.engine_optimized
            if optimized != should_be:
                print(f"FAIL: {build_type.value} built {name} {'optimized' if optimized else 'unoptimized'}, not {'optimized' if should_be else 'unoptimized'}")
                ok = False
        ok = _run_desktop_smoke(context.tc.dotnet, dll) and ok
    return ok


# DebuggableAttribute.DebuggingModes.DisableOptimizations, which the compiler sets only when it didn't optimize.
_DEBUGGING_MODES_DISABLE_OPTIMIZATIONS = 0x100


# The web build variants the matrix runs the wasm C# cells in, each a target of its own (matrix.web_target): today's default, and the two AOT variants (tools/lib/webvariant.py).
_WEB_THREADS = webvariant.WebVariant(release=True, aot=True, threads=True)
WEB_VARIANTS = (webvariant.DEFAULT, webvariant.WebVariant(release=True, aot=True, threads=False), _WEB_THREADS)
# The targets the web rows that belong to no C# variant run in, placed to keep the variants' CI jobs even (ARCHITECTURE.md "The test matrix"): the plain Rust wasm rows beside the default variant, and the threaded Rust and the threads backstop beside the threaded variant.
_WEB_RUST = matrix.web_target(webvariant.DEFAULT)
_WEB_RUST_THREADS = matrix.web_target(_WEB_THREADS)


def _cell_name(base: str, variant: webvariant.WebVariant) -> str:
    return base if variant.is_default else f"{base}-{variant.name}"


def _test_host_out(variant: webvariant.WebVariant) -> str:
    return os.path.join(wasmnative.tool_publish_root(util.repo_root()), "test-wasm", variant.name)


class Context:
    """What a row runs against, built in the row's own process: the resolved toolchains, and what derives from them once the build is done. Each is derived only for the rows that read it, whose toolchains the rest may not have."""

    def __init__(self, tc: toolchains.Toolchains) -> None:
        self.tc = tc
        self.src = os.path.join(util.repo_root(), "src")
        self.tools = os.path.join(util.repo_root(), "tools")

    @functools.cached_property
    def emsdk(self) -> dict[str, str]:
        return toolchains.emsdk_env(self.tc.dotnet)

    @functools.cached_property
    def threads_cargo(self) -> tuple[dict[str, str], list[str]]:
        # Rust's suite on the threaded web variants' std, so the thread tests single-threaded wasm leaves out run on wasm too. Node rather than the browser because only .NET refuses Node with threads; emscripten doesn't. Node can't load a Worker while the test thread blocks on a join, so every thread a test holds at once must find one already loaded: the pool covers the most any test starts together (rid's concurrent claims, 8) with room to spare, and a strict pool makes a test that outgrows it fail at once rather than deadlock. libtest itself runs tests on the main thread under emscripten. The heap grows because each Rust thread takes a 2 MiB stack from it, and emscripten's default 16 MiB runs out at rid's 8 (pthread_create then fails as heap corruption).
        return buildtargets.threads_cargo(self.emsdk, self.tc.cargo, "threads-tests", ["-pthread", "-sPTHREAD_POOL_SIZE=12", "-sPTHREAD_POOL_SIZE_STRICT=2", "-sALLOW_MEMORY_GROWTH=1"])

    @functools.cached_property
    def demo_dll(self) -> str | None:
        return _project_executable(self.tc.dotnet, _DEMO_DIR)


def _blockers(*reasons: Mapping[matrix.Platform, str]) -> Mapping[matrix.Platform, str]:
    """Every blocker per platform, joined, so lifting one doesn't leave the row to crash on the next (matrix.Row.unsupported)."""
    joined: dict[matrix.Platform, str] = {}
    for table in reasons:
        for platform, reason in table.items():
            joined[platform] = f"{joined[platform]}; and {reason}" if platform in joined else reason
    return MappingProxyType(joined)


# Why rows can't run on a platform yet, beyond their browser's own reasons (browsers.Browser.unsupported): the reasons the summary prints. _PAGE_SMOKE is the page smoke's under xdotool input.
_PAGE_SMOKE = MappingProxyType({matrix.Platform.WINDOWS: "it drives the page with xdotool on Xvfb, X11-only until the Win32 input driver lands", matrix.Platform.MACOS: "it drives the page with xdotool on Xvfb, X11-only"})
_EXPORT_DESKTOP = MappingProxyType({platform: f"nothing exports a {platform.value} desktop game yet" for platform in matrix.Platform if not any(target.host.platform is platform for target in platforms.PLATFORMS)})
_WINDOWED_SMOKE = MappingProxyType({matrix.Platform.WINDOWS: "drives the window with xdotool on Xvfb and captures it with ImageMagick, X11-only until the Win32 input driver lands", matrix.Platform.MACOS: "it drives the window with xdotool on Xvfb and captures it with ImageMagick, X11-only until a macOS input driver lands (System Events can't hold a key down)"})
_WINDOW_LOST_SMOKE = MappingProxyType({matrix.Platform.WINDOWS: "X11-only by nature: no other platform lets another process destroy a window", matrix.Platform.MACOS: "X11-only by nature: no other platform lets another process destroy a window"})
_PROJECT_DESKTOP = MappingProxyType({matrix.Platform.WINDOWS: "finds the window with xdotool on Xvfb and asks it to close through libX11, X11-only until a Win32 close request lands"})


_ONLY_ON_A_MAC = "the iOS Simulator comes with Xcode, which only macOS runs"
_ANDROID_EMULATOR_ONLY_LINUX = MappingProxyType({matrix.Platform.WINDOWS: androidsdk.LINUX_ONLY, matrix.Platform.MACOS: androidsdk.LINUX_ONLY})
_IOS_SIMULATOR_ONLY_MACOS = MappingProxyType({matrix.Platform.LINUX: _ONLY_ON_A_MAC, matrix.Platform.WINDOWS: _ONLY_ON_A_MAC})


def _page_smoke_name(browser: browsers.Browser, base: str) -> str:
    """A page smoke row's name in `browser`: under WebDriver input, whose smoke is judged by log lines alone (websmoke), "-logs" says it checks no pixels."""
    return browser.row_name(f"{base}-logs" if browser.page_input is smokeinput.Driver.WEBDRIVER else base)


def _page_smoke_needs(browser: browsers.Browser) -> frozenset[toolchains.Need]:
    """What a page smoke row in `browser` needs: Xvfb and xdotool too under xdotool input."""
    return browser.needs | {toolchains.Need.WINDOWED_SMOKE} if browser.page_input is smokeinput.Driver.XDOTOOL else browser.needs


def _page_smoke_blockers(browser: browsers.Browser) -> Mapping[matrix.Platform, str]:
    return _blockers(browser.unsupported, _PAGE_SMOKE) if browser.page_input is smokeinput.Driver.XDOTOOL else browser.unsupported


def _wasm_rows(variant: webvariant.WebVariant) -> list[matrix.Row[Context]]:
    """The wasm C# cells for one web build variant: its publish of the test host, which is a row of its own so a variant that stops building fails whatever its cells are expected to do, the test host on Node (where the variant can run there) and in each browser, and the demo project's page, published once in a row of its own, smoked in each browser and loaded in Firefox for its notices, without WebGPU and broken so it can't start, and for the threaded variant smoked on Android too. The AOT publishes hold the "aot" budget."""
    publish_holds = ("aot",) if variant.aot else ()
    publish_name = _cell_name("cs-wasm-publish", variant)
    page_publish_name = _cell_name("cs-web-page-publish", variant)

    def publish(context: Context) -> bool:
        return _publish_wasm(context.tc.dotnet, os.path.join(context.src, "test-wasm", "cs", "Buckminster.Tests.Wasm.csproj"), _test_host_out(variant), variant, game=notices.NO_GAME) is not None

    def node(context: Context) -> bool:
        # One publish serves every test host cell: its entry scripts (Node's main.mjs, the browser's index.html) share a bundle.
        return _run_section(["node", "main.mjs"], cwd=wasmnative.served_dir(_test_host_out(variant)), timeout=600)

    def browser_cell(browser: browsers.Browser) -> Callable[[Context], bool]:
        def run(context: Context) -> bool:
            bundle = wasmnative.served_dir(_test_host_out(variant))
            written = os.path.join(os.path.dirname(bundle), browser.name)
            # Headed: the suite's canvas tests need a headed browser (lib/wasmbrowser.py _ChromePipe, lib/wasmbrowserfirefox.py).
            try:
                with _headed_screen(os.path.join(written, "xvfb.log")) as screen:
                    return _run_browser_page(browser, browser.open_page, browser.executable(context.tc), bundle, "index.html", "wasm test page", os.path.join(written, "golden-failures"), screen, variant.isolated)
            except (RuntimeError, OSError) as error:
                print(f"FAIL: {error}")
                return False
        return run

    def page_cell(browser: browsers.Browser) -> Callable[[Context], bool]:
        def run(context: Context) -> bool:
            return _run_web_page_smoke(browser, browser.executable(context.tc), variant)
        return run

    web = matrix.web_target(variant)
    build = tuple(buildtargets.executable_targets(variant, buildtargets.BuildKind.DEV))
    rows: list[matrix.Row[Context]] = [matrix.Row(publish_name, web, publish, holds=publish_holds, scons_targets=build)]
    if variant.runs_on_node:
        rows.append(matrix.Row(_cell_name("cs-wasm-node", variant), web, node, needs=(publish_name,), toolchains=frozenset({toolchains.Need.NODE})))
    rows.append(matrix.Row(page_publish_name, web, lambda context: _publish_web_page(context.tc.dotnet, _DEMO_DIR, variant), holds=publish_holds, scons_targets=build))
    for browser in browsers.ALL:
        rows.append(matrix.Row(_cell_name(browser.row_name("cs-wasm-browser"), variant), web, browser_cell(browser), needs=(publish_name,), toolchains=browser.needs | {toolchains.Need.WINDOWED_SMOKE}, unsupported=browser.unsupported, desktop=True))
    for browser in browsers.ALL:
        rows.append(matrix.Row(_cell_name(_page_smoke_name(browser, "cs-web-page"), variant), web, page_cell(browser), needs=(page_publish_name,), toolchains=_page_smoke_needs(browser), unsupported=_page_smoke_blockers(browser), desktop=not browser.headless))
    if variant == _WEB_THREADS:
        # One variant, on one device: the one that asks the most of a browser, isolation and workers with it.
        android = browsers.CHROMIUM_ANDROID
        rows.append(matrix.Row(_cell_name(_page_smoke_name(android, "cs-web-page"), variant), web, page_cell(android), needs=(page_publish_name,), toolchains=_page_smoke_needs(android), unsupported=_page_smoke_blockers(android)))
    firefox = browsers.FIREFOX
    rows.append(matrix.Row(_cell_name(firefox.row_name("cs-web-notice"), variant), web, lambda context: _run_web_page_notice(firefox.executable(context.tc), variant), needs=(page_publish_name,), toolchains=firefox.needs, unsupported=firefox.unsupported))
    rows.append(matrix.Row(_cell_name(firefox.row_name("cs-web-start-notice"), variant), web, lambda context: _run_web_page_start_notice(firefox.executable(context.tc), variant), needs=(page_publish_name,), toolchains=firefox.needs, unsupported=firefox.unsupported))
    return rows


# The web build variant every project's page is published and smoked in: the default only, since every publish costs.
_PROJECT_WEB_VARIANT = webvariant.DEFAULT


def _project_row(kind: str, project_dir: str) -> str:
    """The name of a per-project row: its kind, then the project's directory."""
    return f"project-{kind}-{os.path.basename(project_dir)}"


def _project_page_publish_row(project_dir: str) -> str:
    """The row that publishes a project's page in _PROJECT_WEB_VARIANT: for the demo project, its page rows' own (_wasm_rows), so it's published once."""
    return _cell_name("cs-web-page-publish", _PROJECT_WEB_VARIANT) if project_dir == _DEMO_DIR else _project_row("web-publish", project_dir)


# The generic desktop run of one project's executable (driver and verdict: projectsmoke). The session's logs go beside the executable.
def _run_project_desktop(dotnet: str, project_dir: str) -> bool:
    layout = _project_layout(project_dir)
    dll = _project_executable(dotnet, project_dir)
    return layout is not None and dll is not None and windowsmoke.report(lambda: projectsmoke.run_desktop(dotnet, dll, util.repo_root(), os.path.join(os.path.dirname(dll), "project-smoke"), list(layout.modules), projectsmoke.Ending.CLOSE))


# The empty project quit through macOS's Quit (its app menu's, where Cmd+Q goes too), which the desktop host turns into a close request on each window, so it must end as cleanly as on its close button.
_QUIT_PROJECT = os.path.join(util.repo_root(), "demo", "empty")
_QUIT = MappingProxyType({matrix.Platform.LINUX: "Quit is macOS's, an app-wide request no other desktop has", matrix.Platform.WINDOWS: "Quit is macOS's, an app-wide request no other desktop has"})


def _run_project_quit(dotnet: str) -> bool:
    layout = _project_layout(_QUIT_PROJECT)
    dll = _project_executable(dotnet, _QUIT_PROJECT)
    return layout is not None and dll is not None and windowsmoke.report(lambda: projectsmoke.run_desktop(dotnet, dll, util.repo_root(), os.path.join(os.path.dirname(dll), "project-smoke-quit"), list(layout.modules), projectsmoke.Ending.QUIT))


# The generic headless run of one project's executable (driver and verdict: projectsmoke).
def _run_project_headless(dotnet: str, project_dir: str) -> bool:
    layout = _project_layout(project_dir)
    dll = _project_executable(dotnet, project_dir)
    return layout is not None and dll is not None and windowsmoke.report(lambda: projectsmoke.run_headless(dotnet, dll, util.repo_root(), list(layout.modules)))


# The generic web run of one project's page, as its publish row left it, in one browser (driver and verdict: projectsmoke).
def _run_project_web(browser: browsers.Browser, executable: str, project_dir: str) -> bool:
    layout = _project_layout(project_dir)
    if layout is None:
        return False
    out = projectgen.web_publish_dir(layout, _PROJECT_WEB_VARIANT)

    def drive() -> websmoke.Outcome:
        with _headed_screen(os.path.join(out, browser.name, "project-smoke", "xvfb.log")) as screen:
            return projectsmoke.run_web(browser, executable, wasmnative.served_dir(out), screen, _PROJECT_WEB_VARIANT.isolated, list(layout.modules), functools.partial(projectsmoke.drive_web_storage, browser.page_input is smokeinput.Driver.XDOTOOL) if project_dir == _APP_PROJECT else None)
    return _report_page(drive)


def _project_rows(project_dir: str) -> list[matrix.Row[Context]]:
    """The rows every project of the engine's gets, whatever its code does: the generic desktop runs of its executable, windowed and headless, both of its iOS Simulator app and of its Android app, and the generic web run of its page in each browser, published in a row of its own. The desktop run reads the shared Debug tree's executable."""
    web = matrix.web_target(_PROJECT_WEB_VARIANT)
    publish = _project_page_publish_row(project_dir)

    def web_cell(browser: browsers.Browser) -> Callable[[Context], bool]:
        def run(context: Context) -> bool:
            return _run_project_web(browser, browser.executable(context.tc), project_dir)
        return run

    rows: list[matrix.Row[Context]] = [matrix.Row(_project_row("desktop", project_dir), matrix.DESKTOP, lambda context: _run_project_desktop(context.tc.dotnet, project_dir), holds=("shared-tree",), toolchains=frozenset({toolchains.Need.WINDOWED_SMOKE, toolchains.Need.SOFTWARE_VULKAN}), unsupported=_PROJECT_DESKTOP, desktop=True)]
    rows.append(matrix.Row(_project_row("headless", project_dir), matrix.DESKTOP, lambda context: _run_project_headless(context.tc.dotnet, project_dir), holds=("shared-tree",)))
    # Holds cargo for the shader compiler the build may run, and the shared tree for the engine's assemblies.
    rows.append(matrix.Row(_project_row("ios", project_dir), matrix.IOS_SIMULATOR, lambda context: _run_project_ios(context, project_dir), holds=("cargo", "shared-tree"), toolchains=toolchains.RUN_IOS_SIMULATOR, scons_targets=tuple(buildtargets.IOS_SIMULATOR_TARGETS), unsupported=_IOS_SIMULATOR_ONLY_MACOS))
    # As the iOS row.
    rows.append(matrix.Row(_project_row("android", project_dir), matrix.ANDROID_EMULATOR, lambda context: _run_project_android(context, project_dir, androidprocessor.EMULATOR, driven=True), holds=("cargo", "shared-tree"), toolchains=toolchains.RUN_ANDROID_EMULATOR, scons_targets=tuple(buildtargets.android_targets(androidprocessor.EMULATOR)), unsupported=_ANDROID_EMULATOR_ONLY_LINUX))
    if project_dir != _DEMO_DIR:
        rows.append(matrix.Row(publish, web, lambda context: _publish_web_page(context.tc.dotnet, project_dir, _PROJECT_WEB_VARIANT), scons_targets=tuple(buildtargets.executable_targets(_PROJECT_WEB_VARIANT, buildtargets.BuildKind.DEV))))
    for browser in browsers.ALL:
        rows.append(matrix.Row(browser.row_name(_project_row("web", project_dir)), web, web_cell(browser), needs=(publish,), toolchains=browser.needs | {toolchains.Need.WINDOWED_SMOKE}, unsupported=browser.unsupported, desktop=True))
    return rows


def _projects_rows(project_dirs: list[str]) -> list[matrix.Row[Context]]:
    """Every project's rows (_project_rows). Finding no projects is a failing row rather than none: the glob broke, and a run without them would pass with nothing smoked. Not an exception, since test-all must still load for its other rows and for provisioning. A desktop row, so the CI job that runs the desktop rows reports it."""
    if not project_dirs:
        def none_found(context: Context) -> bool:
            print(f"FAIL: projectgen.discover found no projects under {util.repo_root()}; the engine's own demos should be there")
            return False
        return [matrix.Row("project-discovery", matrix.DESKTOP, none_found)]
    return [row for project_dir in project_dirs for row in _project_rows(project_dir)]


# Clears a directory the run regenerates. A missing one is the clean state; any other failure (on Windows, a file another process still holds) raises, failing the section, because a half-cleared tree would let stale output pass.
def _remove_tree(path: str) -> None:
    if os.path.lexists(path):
        shutil.rmtree(path)


# The code of src/WasmLink.props's backstop refusal, which _check_variant_backstop expects.
_BACKSTOP_REFUSAL = "BUCKMINSTERWEB001"


def _check_variant_backstop(dotnet: str) -> bool:
    """src/WasmLink.props's backstop: a build that asks the SDK for threads directly, past webvariant's flags, is refused unless it is also AOT. Runs the build for real, since the refusal is a target, and passes only if that exact refusal stopped it."""
    host = os.path.join(util.repo_root(), "src", "test-wasm", "cs")
    # A Release build with no switches set builds in the plain release variant's dirs (src/WasmVariant.props), which no matrix row uses; cleared afterwards.
    variant = webvariant.WebVariant(release=True, aot=False, threads=False)
    command = [dotnet, "build", os.path.join(host, "Buckminster.Tests.Wasm.csproj"), "-c", "Release", "-p:WasmEnableThreads=true"]
    print("Executing: " + " ".join(command))
    try:
        completed = util.run_console_text(command, cwd=util.repo_root(), timeout=600)
    finally:
        _remove_tree(variant.obj_root(host))
        _remove_tree(os.path.join(host, "bin", os.path.basename(variant.obj_root(host))))
    if completed.returncode != 0 and _BACKSTOP_REFUSAL in completed.stdout:
        print("refused as expected")
        return True
    print(completed.stdout[-4000:])
    print(f"FAIL: a threaded build without AOT was {'not refused' if completed.returncode == 0 else 'refused, but not by the backstop'} (exit {completed.returncode})")
    return False


# The projects that opt into core's experimental Probe feature, and into the host-facing API, and use what they opt into, which the gate rows build without the opt-in.
_EXPERIMENTAL_PROJECT = os.path.join(util.repo_root(), "src", "test-projects", "fixture-experimental")
_AUDIENCE_PROJECT = os.path.join(util.repo_root(), "src", "test-projects", "fixture-audience")
# What the phone smokes put through what no demo is made for (androidsmoke.drive_fixture).
_PHONE_PROJECT = os.path.join(util.repo_root(), "src", "test-projects", "fixture-phone")
# What the Android exports' row exports.
_APP_PROJECT = os.path.join(util.repo_root(), "src", "test-projects", "fixture-app")


def _check_experimental_gate(context: "Context") -> bool:
    return _check_opt_in_gate(context, _EXPERIMENTAL_PROJECT, "experimental", "ExperimentalProbe")


# The second test program's one source file, by what it holds, and how that ends a run of all the programs: dotnet's exit code, so that a run can't fail as expected for another reason, a failed build say (1).
_SECOND_SOURCE = "using NUnit.Framework;\n\nnamespace Buckminster.Tests;\n\n[TestFixture]\npublic class SecondTests\n{{\n{body}}}\n"
_SECOND_PASSES = _SECOND_SOURCE.format(body="    [Test]\n    public void Second_Test()\n    {\n    }\n")
_SECOND_FAILS = _SECOND_SOURCE.format(body="    [Test]\n    public void Second_Test()\n    {\n        Assert.Fail(\"Expected: the row has this test fail.\");\n    }\n")
_SECOND_EMPTY = _SECOND_SOURCE.format(body="")
_TEST_FAILED, _NO_TESTS_RAN, _TOO_FEW_TESTS_RAN = 2, 8, 9


def _check_test_project(context: "Context") -> bool:
    """`./tool.bat test-project`, run for real on a game outside the checkout, where neither the engine's global.json nor its MSBuild files are above it: a copy of a small project, with a second test program, in a directory with a space in its name."""
    with tempfile.TemporaryDirectory(prefix="buckminster test-project ") as parent:
        project = os.path.join(parent, "game")
        shutil.copytree(_EXPERIMENTAL_PROJECT, project, ignore=shutil.ignore_patterns(projectgen.GENERATED_DIR, "bin", "obj"))
        second = os.path.join(project, "tests", "Second")
        os.makedirs(second)
        first = projectgen.plan(project, util.repo_root()).tests[0]
        shutil.copyfile(first, os.path.join(second, "Buckminster.Usergame.FixtureExperimental.TestsSecond.csproj"))
        ok = True
        for source, test_args, expected in (
            (_SECOND_PASSES, [], 0),
            (_SECOND_PASSES, ["--diagnostic", "--filter", "Name~Second_"], 0),
            (_SECOND_PASSES, ["--filter", "Name~NoSuchTest"], _NO_TESTS_RAN),
            (_SECOND_FAILS, [], _TEST_FAILED),
            (_SECOND_EMPTY, [], _TOO_FEW_TESTS_RAN),
        ):
            with open(os.path.join(second, "SecondTests.cs"), "w", encoding="utf-8", newline="\n") as handle:
                handle.write(source)
            command = [sys.executable, "-u", os.path.join(context.tools, "test-project.py"), "--gpu-validation", gpuvalidation.inherited_level().value, "game", *test_args]
            print("Executing: " + " ".join(command))
            with timing.span(timing.command_label(command, util.repo_root())) as timed:
                code = subprocess.run(command, cwd=context.tools, env={**os.environ, util.INVOCATION_DIR_ENV: parent}).returncode
                timed.ok = code == expected
            if code != expected:
                print(f"FAIL: exit {code}, not {expected}")
                ok = False
        generated = os.path.join(project, projectgen.GENERATED_DIR)
        # --diagnostic's logs.
        if not os.path.isdir(os.path.join(generated, "TestResults")) or not os.listdir(os.path.join(generated, "TestResults")):
            print("FAIL: the programs' results aren't in the project")
            ok = False
        # Building it would fail on Windows while the game is open.
        if os.path.exists(os.path.join(generated, "desktop", "bin")):
            print("FAIL: testing the project built its executable")
            ok = False
    return ok


def _check_audience_gate(context: "Context") -> bool:
    return _check_opt_in_gate(context, _AUDIENCE_PROJECT, "audiences", "IHostPlatform")


def _check_opt_in_gate(context: "Context", project: str, element: str, symbol: str) -> bool:
    """The reference filter (src/RefFilter.targets): a copy of `project` without its `<element>` opt-in must fail to build, and only because `symbol`, which its code uses, is out of reach (CS0122), so a restore or an unrelated error can't pass for the API's absence. The generic project rows build the project as it is, which proves the opt-in works. The copy lives in the project's generated dir, which its own build leaves out and the build guard cleans."""
    copy = os.path.join(project, projectgen.GENERATED_DIR, f"{element}-gate")
    _remove_tree(copy)
    shutil.copytree(project, copy, ignore=shutil.ignore_patterns(projectgen.GENERATED_DIR, "bin", "obj"))
    source = os.path.join(copy, projectgen.PROJECT_FILE)
    with open(source, encoding="utf-8") as handle:
        text = handle.read()
    opt_in = re.search(rf"\s*<{element}>.*?</{element}>", text, re.DOTALL)
    if opt_in is None:
        print(f"FAIL: {os.path.join(project, projectgen.PROJECT_FILE)} has no <{element}> to remove")
        return False
    with open(source, "w", encoding="utf-8", newline="\n") as handle:
        handle.write(text[:opt_in.start()] + text[opt_in.end():])
    try:
        layout = projectgen.prepare(copy, util.repo_root(), shadergen.ShaderTools(cargo=context.tc.cargo, dxc=context.tc.dxc, engine_root=util.repo_root()))
        if layout.library is None:
            print(f"FAIL: {project} has no library, so nothing of its uses {symbol}")
            return False
        command = [context.tc.dotnet, "build", layout.library]
        print("Executing: " + " ".join(command))
        completed = util.run_console_text(command, cwd=util.repo_root(), timeout=600)
    except projectgen.ProjectError as error:
        print(f"FAIL: {error}")
        return False
    finally:
        _remove_tree(copy)
    errors = sorted({line.strip() for line in completed.stdout.splitlines() if ": error " in line})
    unexpected = [line for line in errors if not ("CS0122" in line and symbol in line)]
    if completed.returncode != 0 and errors and not unexpected:
        print(f"refused as expected: {errors[0]}")
        return True
    print(completed.stdout[-4000:])
    print(f"FAIL: building {project} without its <{element}> {'succeeded' if completed.returncode == 0 else f'failed, but not only because {symbol} was out of reach'} (exit {completed.returncode})")
    return False


def _rust_native(context: Context) -> bool:
    ok = True
    for suite in suites.RUST_NATIVE:
        suite_env = softvulkan.native_suite_env(dict(os.environ))
        if suite.wgpu_native_on_path:
            suite_env = suites.wgpu_native_env(suite_env, context.tc.wgpu_native)
        ok = _run_section([context.tc.cargo, *suite.args()], cwd=context.src, env=suite_env) and ok
    return ok


def _simulator_variables() -> dict[str, str]:
    """What a process in the simulator gets in its environment: the run's GPU validation, and a backtrace for a panic."""
    return {**gpuvalidation.variables(gpuvalidation.inherited_level(), matrix.Platform.current(), None, {}), "RUST_BACKTRACE": "1"}


def _run_project_ios(context: Context, project_dir: str) -> bool:
    """One project's iOS Simulator app, built, then run headless and in its window (driver and verdict: projectsmoke), and the demo driven further (iossmoke)."""
    try:
        layout = iosapp.build(project_dir, util.repo_root(), context.tc.dotnet, shadergen.ShaderTools(cargo=context.tc.cargo, dxc=context.tc.dxc, engine_root=util.repo_root()))
    except (projectgen.ProjectError, projectgen.ProjectBuildError, shadergen.ShaderError) as error:
        print(f"FAIL: {error}")
        return False
    app = iosapp.app_path(layout)
    if problems := notices.output_problems(app, notices.IOS_EXPECTED, layout.notices):
        for problem in problems:
            print(f"FAIL: {problem}")
        return False
    # Uploaded from CI when a row fails (.github/workflows/ci.yml).
    output_dir = os.path.join(os.path.dirname(app), "smoke-failures")
    _remove_tree(output_dir)
    try:
        device = simulator.wait_booted()
        device.install(app)
    except simulator.SimulatorError as error:
        print(f"FAIL: {error}")
        return False
    window_dir = os.path.join(output_dir, "window")
    demo = project_dir == _DEMO_DIR
    drive = functools.partial(iossmoke.drive_window, device, iosapp.bundle_id(layout), window_dir) if demo else projectsmoke.drive_second_run if project_dir == _APP_PROJECT else None
    passed = windowsmoke.report(lambda: projectsmoke.run_ios(device, layout, True, iossmoke.drive_headless if demo else None, _simulator_variables(), os.path.join(output_dir, "headless")))
    passed = windowsmoke.report(lambda: projectsmoke.run_ios(device, layout, False, drive, _simulator_variables(), window_dir)) and passed
    # Gone again on passing: each app carries the whole .NET runtime.
    if passed:
        _remove_tree(app)
        _remove_tree(output_dir)
    return passed


def _rust_ios_simulator(context: Context) -> bool:
    """The Rust suites inside the run's simulator, cargo handing each test binary to simctl, once all are built, since the build can run while the simulator boots. They run at the level of GPU validation the run does, which, like every variable, reaches a process inside only when simctl is told to pass it."""
    triple = notices.IOS_SIMULATOR_TRIPLE
    commands = [[context.tc.cargo, *suite.args(), "--target", triple] for suite in suites.RUST_IOS_SIMULATOR]
    for command in commands:
        if not _run_section([*command, "--no-run"], cwd=context.src, timeout=600):
            return False
    try:
        device = simulator.wait_booted()
    except simulator.SimulatorError as error:
        print(f"FAIL: {error}")
        return False
    env = {**os.environ, **simulator.env_for_child(_simulator_variables()), f"CARGO_TARGET_{triple.upper().replace('-', '_')}_RUNNER": " ".join(device.spawn_command())}
    ok = True
    for command in commands:
        # Its doc tests are still compiled here.
        ok = _run_section(command, cwd=context.src, env=env, timeout=300) and ok
    return ok


def _run_project_android(context: Context, project_dir: str, processor: androidprocessor.Processor, driven: bool) -> bool:
    """One project's Android app for `processor`, built, then run headless and in its window (driver and verdict: projectsmoke), and when `driven`, the demo and the phone fixture put through more (androidsmoke)."""
    try:
        layout = androidapp.build(project_dir, util.repo_root(), androidapp.Tools(context.tc.dotnet, context.tc.android_build_sdk, context.tc.jdk), processor, shadergen.ShaderTools(cargo=context.tc.cargo, dxc=context.tc.dxc, engine_root=util.repo_root()))
    except (projectgen.ProjectError, projectgen.ProjectBuildError, shadergen.ShaderError) as error:
        print(f"FAIL: {error}")
        return False
    app = androidapp.app_path(layout, processor)
    package = projectgen.app_id(layout.executable)
    with tempfile.TemporaryDirectory(dir=os.path.dirname(app)) as unpacked:
        if problems := androidapp.notices_problems(layout, processor, unpacked):
            for problem in problems:
                print(f"FAIL: {problem}")
            return False
    # Uploaded from CI when a row fails (.github/workflows/ci.yml).
    output_dir = os.path.join(os.path.dirname(layout.android_project), "smoke-failures", processor.arch)
    _remove_tree(output_dir)
    demo = driven and project_dir == _DEMO_DIR
    window_dir = os.path.join(output_dir, "window")
    try:
        with androidemulator.turn() as device:
            since = device.log_position()
            device.install(app)
            driver = androidsmoke.drive_demo if demo else androidsmoke.drive_fixture if driven and project_dir == _PHONE_PROJECT else None
            drive = functools.partial(driver, device, window_dir) if driver is not None else projectsmoke.drive_second_run if project_dir == _APP_PROJECT else None
            passed = windowsmoke.report(lambda: projectsmoke.run_android(device, layout, package, True, androidsmoke.drive_demo_headless if demo else None, os.path.join(output_dir, "headless")))
            passed = windowsmoke.report(lambda: projectsmoke.run_android(device, layout, package, False, drive, window_dir)) and passed
            if not passed:
                # What an app printed doesn't say what became of it, or of Android.
                with open(os.path.join(output_dir, "android.log"), "w", encoding="utf-8") as handle:
                    handle.write(device.shell(f"logcat -b all -d -T {since}", timeout=120))
    except (androidemulator.DeviceError, androidapp.LaunchError) as error:
        print(f"FAIL: {error}")
        return False
    # Gone again on passing: each app carries the whole .NET runtime.
    if passed:
        _remove_tree(os.path.dirname(app))
        _remove_tree(output_dir)
    return passed


def _export_android(context: Context) -> bool:
    """The app fixture exported for a player twice, signed with a throwaway key: the APK, which the emulator's Android installs, runs and runs again, and the app bundle of a copy with the next build number, which bundletool makes an APK of as Google Play does. That installs over the first and goes on with what it saved, and so does one installed anew where Android restores its backup. Both packages are read back with Google's tools first (androidexportcheck), and every key that mustn't sign is refused."""
    tools = androidapp.Tools(context.tc.dotnet, context.tc.android_build_sdk, context.tc.jdk)
    root = _export_out(_EXPORT_ANDROID_ROW)
    _remove_tree(root)
    os.makedirs(root)
    asked = androidexportcheck.make_key(tools.jdk, os.path.join(root, "keys.jks"), "throwaway", "Buckminster Tests")
    key = androidsigning.open_key(tools.jdk, tools.build_tools, asked, androidexportcheck.PASSWORD)
    problems = androidexportcheck.refusal_problems(tools, root, asked)
    # In the project's generated dir, which its own build leaves out and the build guard cleans.
    update = os.path.join(_APP_PROJECT, projectgen.GENERATED_DIR, "next-build")
    _remove_tree(update)
    shutil.copytree(_APP_PROJECT, update, ignore=shutil.ignore_patterns(projectgen.GENERATED_DIR, "bin", "obj"))
    _raise_build_number(os.path.join(update, projectgen.PROJECT_FILE))
    installed: list[tuple[str, projectgen.Layout]] = []
    try:
        for project_dir, format in ((_APP_PROJECT, androidexport.Format.APK), (update, androidexport.Format.BUNDLE)):
            target = export.AndroidTarget(format)
            out = export.export_project(context.tc.dotnet, context.tc.cargo, context.tc.dxc, toolchains.tool_env(context.tc), project_dir, target, export.SYMBOLS_KEEP, os.path.join(root, target.name), export.AndroidInputs(tools, key))
            layout = projectgen.plan(project_dir, util.repo_root())
            package = os.path.join(out, export.GAME_DIR, target.package(layout.executable))
            apk = package
            if format is androidexport.Format.BUNDLE:
                problems += androidexportcheck.bundle_certificate_problems(tools.jdk, package, key)
                apk = os.path.join(root, "from-bundle.apk")
                androidexportcheck.apk_from_bundle(tools, package, key, apk)
            problems += [f"{target.name}: {problem}" for problem in androidexportcheck.apk_problems(tools, apk, layout, key)]
            installed.append((apk, layout))
    except (export.ExportError, export.BuildError, projectgen.ProjectBuildError, projectgen.ProjectError, shadergen.ShaderError) as error:
        problems.append(str(error))
    finally:
        _remove_tree(update)
    for problem in problems:
        print(f"FAIL: {problem}")
    if len(installed) != 2:
        return False
    passed = not problems
    output_dir = os.path.join(root, "smoke-failures")
    try:
        with androidemulator.turn() as device:
            since = device.log_position()
            # Its first run, its second, one after the update, and one on what is a new phone to it, where only its saves came along, after a fourth in which it was backed up.
            for run, (apk, layout) in ((1, installed[0]), (2, installed[0]), (3, installed[1]), (5, installed[1])):
                assert layout.app.id is not None
                if run in (1, 3):
                    device.install(apk)
                elif run == 5:
                    androidsmoke.back_up_and_restore(device, layout.app.id, apk)
                run_dir = os.path.join(output_dir, f"run-{run}")
                app_id = layout.app.id
                drive = functools.partial(androidsmoke.drive_exported, device, run_dir, run, 1 if run == 5 else run)
                passed = windowsmoke.report(lambda layout=layout, app_id=app_id, drive=drive, run_dir=run_dir: projectsmoke.run_android(device, layout, app_id, False, drive, run_dir)) and passed
            if not passed:
                with open(os.path.join(output_dir, "android.log"), "w", encoding="utf-8") as handle:
                    handle.write(device.shell(f"logcat -b all -d -T {since}", timeout=120))
    except (androidemulator.DeviceError, androidapp.LaunchError) as error:
        print(f"FAIL: {error}")
        return False
    if passed:
        _remove_tree(root)
    return passed


def _raise_build_number(project_xml: str) -> None:
    with open(project_xml, encoding="utf-8") as handle:
        text = handle.read()
    raised, count = re.subn(r"<build>(\d+)</build>", lambda found: f"<build>{int(found[1]) + 1}</build>", text)
    assert count == 1
    with open(project_xml, "w", encoding="utf-8", newline="\n") as handle:
        handle.write(raised)


def _rust_android_emulator(context: Context) -> bool:
    """The Rust suites on the run's Android device: each test binary, once all are built, put there and run in its shell, with wgpu-native beside it."""
    processor = androidprocessor.EMULATOR
    env = {**os.environ, **processor.cargo_env(toolchains.android_ndk(context.tc))}
    binaries: list[str] = []
    for suite in suites.RUST_ANDROID_EMULATOR:
        built = _built_tests([context.tc.cargo, *suite.args(), "--target", processor.triple], context.src, env)
        if built is None:
            return False
        # Not the macro crates' own tests, which cargo builds for this machine whatever the target.
        binaries += [binary for binary in built if f"{os.sep}{processor.triple}{os.sep}" in binary]
    ok = True
    try:
        with androidemulator.turn() as device:
            device.adb(["push", os.path.join(toolchains.find_wgpu_native_android(processor), "lib", "libwgpu_native.so"), _DEVICE_TESTS_DIR + "/"])
            for binary in binaries:
                name = os.path.basename(binary)
                print(f"Executing on the Android device: {name}")
                device.adb(["push", binary, f"{_DEVICE_TESTS_DIR}/{name}"])
                # Its exit code is printed, since the shell's would be a DeviceError without the output.
                # One test at a time: the emulator's Vulkan deadlocks under several threads (WAITING.md "Android emulator: Vulkan from two threads").
                printed = device.shell(f"cd {_DEVICE_TESTS_DIR} && LD_LIBRARY_PATH=. RUST_BACKTRACE=1 ./{name} --test-threads=1 2>&1; echo exit $?; rm {name}", timeout=300)
                print(printed)
                if "\nexit 0\n" not in f"\n{printed}":
                    print(f"FAIL: {name}")
                    ok = False
    except androidemulator.DeviceError as error:
        print(f"FAIL: {error}")
        return False
    return ok


# Where the device keeps files its shell may run.
_DEVICE_TESTS_DIR = "/data/local/tmp"


def _built_tests(command: list[str], cwd: str, env: dict[str, str]) -> list[str] | None:
    """Builds what `command`, a cargo test, would run, and returns the binaries; None when that fails, its errors printed."""
    command = [*command, "--no-run", "--message-format=json-render-diagnostics"]
    print("Executing: " + " ".join(command))
    completed = subprocess.run(command, cwd=cwd, env=env, stdout=subprocess.PIPE, text=True)
    if completed.returncode != 0:
        print(f"FAIL: cargo exited with {completed.returncode}")
        return None
    messages = [json.loads(line) for line in completed.stdout.splitlines() if line.startswith("{")]
    binaries = [message["executable"] for message in messages if message.get("reason") == "compiler-artifact" and message.get("executable") and message["profile"]["test"]]
    if not binaries:
        print("FAIL: cargo built no tests")
        return None
    return binaries


def _cs_ios_simulator(context: Context) -> bool:
    """The engine's C# suite inside the run's simulator (src/test-ios), at the level of GPU validation the run does."""
    program = iosapp.build_test_host(util.repo_root(), context.tc.dotnet)
    if program is None:
        return False
    try:
        device = simulator.wait_booted()
    except simulator.SimulatorError as error:
        print(f"FAIL: {error}")
        return False
    report = os.path.join(os.path.dirname(program), "report.txt")
    if not _run_section([*device.spawn_command(), program, report], cwd=util.repo_root(), env={**os.environ, **simulator.env_for_child(_simulator_variables())}, timeout=900):
        return False
    # Written last, so without it something ended the process early, whatever it exited with. The build cleared any earlier run's.
    if not os.path.isfile(report):
        print("FAIL: the suite exited with 0 but never finished; the last START line above is the test it was in")
        return False
    return True


def _rust_wasm_browser_stage(context: Context) -> bool:
    try:
        # Staging dirs are keyed on hash-suffixed binary names; clear the parent so stale ones don't accumulate.
        _remove_tree(wasmbrowser.rust_staging_root())
        binaries = wasmbrowser.list_rust_wasm_test_binaries(context.tc.cargo, context.emsdk)
        if not binaries:
            print("FAIL: no wasm test binaries found")
            return False
        for binary in binaries:
            print(f"staged {wasmbrowser.stage_rust_test(binary)}")
    except (RuntimeError, OSError) as error:
        print(f"FAIL: {error}")
        return False
    return True


def _rust_wasm_browser(browser: browsers.Browser) -> Callable[[Context], bool]:
    """The staged Rust wasm test binaries, each in its own page, headless where the browser can be (the Rust wasm suite renders nothing), else headed (browsers.Browser.headless). The pages share one session where the browser offers that (browsers.Browser.shared_opener: Safari)."""
    def run(context: Context) -> bool:
        root = wasmbrowser.rust_staging_root()
        staged = sorted(os.listdir(root)) if os.path.isdir(root) else []
        if not staged:
            print(f"FAIL: nothing is staged in {root}")
            return False
        ok = True
        with contextlib.ExitStack() as shared:
            opener = browser.open_page
            for name in staged:
                if browser.shared_opener is not None and opener is browser.open_page:
                    opener = shared.enter_context(browser.shared_opener())
                staging = os.path.join(root, name)
                dump_dir = os.path.join(staging, browser.name, "golden-failures")
                with contextlib.ExitStack() as screened:
                    screen = wasmbrowser.HEADLESS if browser.headless else screened.enter_context(_headed_screen(os.path.join(staging, browser.name, "xvfb.log")))
                    passed = _run_browser_page(browser, opener, browser.executable(context.tc), staging, "index.html", name, dump_dir, screen, False)
                if not passed and browser.shared_opener is not None:
                    # A failed page ends the shared session, so whatever failed it can't fail the next binary's page too.
                    shared.close()
                    opener = browser.open_page
                ok = passed and ok
        return ok
    return run


def _cs_native(context: Context) -> bool:
    ok = _run_section([context.tc.dotnet, "test", "--solution", suites.SOLUTION, "--no-build"], cwd=util.repo_root(), env=softvulkan.native_suite_env(dict(os.environ)))
    for layout in _tested_projects():
        ok = _run_section(projectgen.tests_command(layout, context.tc.dotnet, []), cwd=util.repo_root(), env=softvulkan.native_suite_env(dict(os.environ))) and ok
    return ok


def _check_outputs_covered() -> bool:
    """Every ignored path in the tree lies where a killed run's recovery would reach it (tools/lib/buildguard.py output_roots), so a producer can't write outputs recovery doesn't know of."""
    uncovered = buildguard.uncovered_outputs(util.repo_root())
    for path in uncovered:
        print(f"FAIL: {path} is ignored output that no recovery root covers: register its producer's directory in buildguard.output_roots, declare it in buildguard.NOT_OUTPUTS if it isn't build output, or delete it if it's left over from an old layout")
    return not uncovered


def _rows(project_dirs: list[str]) -> list[matrix.Row[Context]]:
    """The matrix, given the engine's projects (projectgen.discover), in the order the logs and the summary list them. What each holds: see lib/sections.py HOLDS."""
    return [
        matrix.Row("rust-native", matrix.DESKTOP, _rust_native, holds=("cargo",), toolchains=frozenset({toolchains.Need.SOFTWARE_VULKAN})),
        # Node cells get timeouts because a hung wasm runtime would stall the matrix (and CI) forever; the browser cells are bounded by their drivers' own timeouts. Default-members only: the dump bin never builds for wasm.
        matrix.Row("rust-wasm-node", _WEB_RUST, lambda context: _run_section([context.tc.cargo, "test", "--target", "wasm32-unknown-emscripten"], cwd=context.src, env=context.emsdk, timeout=600), holds=("cargo",), toolchains=frozenset({toolchains.Need.NODE})),
        # Its own target and build dirs (buildtargets.threads_cargo), so no cargo hold.
        matrix.Row("rust-wasm-node-threads", _WEB_RUST_THREADS, lambda context: _run_section([context.tc.cargo, "test", "--target", "wasm32-unknown-emscripten", *context.threads_cargo[1]], cwd=context.src, env=context.threads_cargo[0], timeout=900), toolchains=frozenset({toolchains.Need.NODE})),
        # Staged once for every browser's row, which then holds nothing while its browser runs.
        matrix.Row("rust-wasm-browser-stage", _WEB_RUST, _rust_wasm_browser_stage, holds=("cargo",)),
        *[matrix.Row(browser.row_name("rust-wasm-browser"), _WEB_RUST, _rust_wasm_browser(browser), needs=("rust-wasm-browser-stage",), toolchains=browser.needs, unsupported=browser.unsupported, desktop=not browser.headless) for browser in browsers.ALL],
        matrix.Row("cs-native", matrix.DESKTOP, _cs_native, holds=("shared-tree",), toolchains=frozenset({toolchains.Need.SOFTWARE_VULKAN})),
        matrix.Row("cs-desktop-configurations", matrix.DESKTOP, _check_configurations, scons_targets=tuple(sorted({target for build_type in _CHECKED_CONFIGURATIONS for target in buildtargets.desktop_targets(build_type)}))),
        matrix.Row("cs-desktop-host", matrix.DESKTOP, lambda context: context.demo_dll is not None and _run_desktop_smoke(context.tc.dotnet, context.demo_dll), holds=("shared-tree",)),
        matrix.Row("cs-desktop-windowed", matrix.DESKTOP, lambda context: context.demo_dll is not None and _run_windowed_smoke(context.tc.dotnet, context.demo_dll), holds=("shared-tree",), toolchains=frozenset({toolchains.Need.WINDOWED_SMOKE, toolchains.Need.SOFTWARE_VULKAN}), unsupported=_WINDOWED_SMOKE),
        matrix.Row("cs-desktop-window-lost", matrix.DESKTOP, lambda context: context.demo_dll is not None and _run_window_lost_smoke(context.tc.dotnet, context.demo_dll), holds=("shared-tree",), toolchains=frozenset({toolchains.Need.WINDOWED_SMOKE, toolchains.Need.SOFTWARE_VULKAN}), unsupported=_WINDOW_LOST_SMOKE),
        # Builds a copy of the experimental fixture against the engine projects' shared Debug outputs.
        matrix.Row("experimental-gate", matrix.DESKTOP, _check_experimental_gate, holds=("shared-tree",)),
        # Builds a copy of the audience fixture the same way.
        matrix.Row("audience-gate", matrix.DESKTOP, _check_audience_gate, holds=("shared-tree",)),
        # Its scons run finds the parent's targets current; the shader compiler the project build may run is cargo's.
        matrix.Row("test-project-command", matrix.DESKTOP, _check_test_project, holds=("cargo", "shared-tree"), toolchains=frozenset({toolchains.Need.SOFTWARE_VULKAN}), scons_targets=tuple(buildtargets.desktop_targets(buildtype.DEFAULT))),
        # A raw Release build, outside any publish lane: it restores into the libraries' shared obj/.
        matrix.Row("web-variant-backstop", _WEB_RUST_THREADS, lambda context: _check_variant_backstop(context.tc.dotnet), holds=("shared-tree",)),
        *[row for variant in WEB_VARIANTS for row in _wasm_rows(variant)],
        # After the wasm rows, since the demo project's web runs take its page from the default variant's page publish.
        *_projects_rows(project_dirs),
        matrix.Row("cs-desktop-quit", matrix.DESKTOP, lambda context: _run_project_quit(context.tc.dotnet), holds=("shared-tree",), unsupported=_QUIT, desktop=True),
        # The release exports (tools/lib/export.py), each run through the command's own entry point. They hold cargo, since each builds its native library for the demo's packages itself (the parent has built their scons targets already, so the export's scons run finds them current); their MSBuild lanes are their own. The AOT web exports are checked by hand.
        matrix.Row(_EXPORT_DESKTOP_ROW, matrix.DESKTOP, _export_desktop, holds=("cargo",), toolchains=toolchains.EXPORT_DESKTOP, scons_targets=tuple(buildtargets.executable_targets(None, buildtargets.BuildKind.EXPORT)), unsupported=_EXPORT_DESKTOP),
        # In the default variant's target, beside the plain Rust wasm rows: test-all runs no plain release variant of its own. Its page rows, one per browser, hold nothing while their browser runs.
        matrix.Row(_EXPORT_WEB_ROW, matrix.web_target(webvariant.DEFAULT), _export_web, holds=("cargo",), scons_targets=tuple(export.parse_target(_EXPORT_WEB_TARGET, matrix.Host.current()).scons_targets())),
        *[matrix.Row(_page_smoke_name(browser, _EXPORT_WEB_ROW + "-page"), matrix.web_target(webvariant.DEFAULT), _export_web_page(browser), needs=(_EXPORT_WEB_ROW,), toolchains=_page_smoke_needs(browser), unsupported=_page_smoke_blockers(browser), desktop=not browser.headless) for browser in browsers.ALL],
        matrix.Row("rust-ios-simulator", matrix.IOS_SIMULATOR, _rust_ios_simulator, holds=("cargo",), unsupported=_IOS_SIMULATOR_ONLY_MACOS),
        # Its publish builds the engine projects into their shared Debug outputs.
        matrix.Row("cs-ios-simulator", matrix.IOS_SIMULATOR, _cs_ios_simulator, holds=("shared-tree",), toolchains=toolchains.RUN_IOS_SIMULATOR, scons_targets=tuple(buildtargets.IOS_TEST_HOST_TARGETS), unsupported=_IOS_SIMULATOR_ONLY_MACOS),
        # The build a phone gets (`./tool.bat run --target android-device`), which the emulator's Android translates to run.
        matrix.Row("android-phone-app", matrix.ANDROID_EMULATOR, lambda context: _run_project_android(context, _DEMO_DIR, androidprocessor.PHONE, driven=False), holds=("cargo", "shared-tree"), toolchains=toolchains.RUN_ANDROID_EMULATOR, scons_targets=tuple(buildtargets.android_targets(androidprocessor.PHONE)), unsupported=_ANDROID_EMULATOR_ONLY_LINUX),
        matrix.Row(_EXPORT_ANDROID_ROW, matrix.ANDROID_EMULATOR, _export_android, holds=("cargo",), toolchains=toolchains.RUN_ANDROID_EMULATOR, scons_targets=tuple(export.AndroidTarget(androidexport.Format.APK).scons_targets()), unsupported=_ANDROID_EMULATOR_ONLY_LINUX),
        matrix.Row("rust-android-emulator", matrix.ANDROID_EMULATOR, _rust_android_emulator, holds=("cargo",), unsupported=_ANDROID_EMULATOR_ONLY_LINUX),
        # Gates as matrix rows, so a full local run covers what CI's gates check. Last, so the behavior cells report first. api-check builds its dump tool in the shared Debug tree.
        matrix.Row("static-check", matrix.GATE, lambda context: _run_section([sys.executable, "-u", os.path.join(context.tools, "check.py")], cwd=context.tools), holds=("cargo",), toolchains=toolchains.CHECK),
        matrix.Row("api-check", matrix.GATE, lambda context: _run_section([sys.executable, "-u", os.path.join(context.tools, "api.py"), "--check"], cwd=context.tools), holds=("cargo", "shared-tree")),
        # A row of its own, since a draft waiting for the owner's words is no fault in the code: failing alone says everything else passed.
        matrix.Row("placeholders", matrix.GATE, lambda context: _run_section([sys.executable, "-u", os.path.join(context.tools, "placeholders.py")], cwd=context.tools)),
    ]


# What macOS runs: what only a Mac can check, Safari, the native engine on macOS and the iOS Simulator, the gates, so clippy sees macOS's cfg, and the rows those need; Linux and Windows run the rest (GitHub's macOS runner is the slowest, with 3 CPUs and 7 GB).
_MACOS_SCOPE = "Linux runs it, and macOS runs only the Safari rows, the desktop and iOS Simulator targets' rows, the gates, and the rows they need"


# The targets macOS runs whole.
_MACOS_TARGETS = (matrix.DESKTOP, matrix.IOS_SIMULATOR, matrix.GATE)


def _scoped_on_macos(rows: list[matrix.Row[Context]]) -> list[matrix.Row[Context]]:
    """`rows`, each that is neither a Safari row, nor in one of _MACOS_TARGETS, nor needed (transitively) by one also NOT RUN on macOS (_MACOS_SCOPE)."""
    by_name = {row.name: row for row in rows}
    kept = {row.name for row in rows if toolchains.Need.SAFARI in row.toolchains or row.target in _MACOS_TARGETS}
    pending = list(kept)
    while pending:
        for need in by_name[pending.pop()].needs:
            if need not in kept:
                kept.add(need)
                pending.append(need)
    return [row if row.name in kept else dataclasses.replace(row, unsupported=_blockers(row.unsupported, {matrix.Platform.MACOS: _MACOS_SCOPE})) for row in rows]


def _validated(rows: list[matrix.Row[Context]]) -> list[matrix.Row[Context]]:
    """Every desktop row with the layers GPU validation runs on (lib/gpuvalidation.py), which the run's level leaves out at off: derived from the target rather than declared per row, since a desktop row that renders natively and forgot them would validate only partly, or not at all, with nothing to say so."""
    return [dataclasses.replace(row, toolchains=row.toolchains | {toolchains.Need.GPU_VALIDATION}) if row.target == matrix.DESKTOP else row for row in rows]


ROWS = _validated(_scoped_on_macos(_rows(projectgen.discover(util.repo_root()))))


# What `./tool.bat provision --resolve test-all` provisions: every row's needs, whatever a run selects, so a remote worker is ready for any selection. A run itself resolves only its selection's (matrix.toolchain_needs).
NEEDS = matrix.toolchain_needs(ROWS)
# How much of this command holds the tree against killed builds (tools/lib/buildguard.py).
BUILD_GUARD = buildguard.Scope.WHOLE


def _row_entries(host: matrix.Host) -> list[vocabulary.Entry[str]]:
    """Every row, with why `host` can't run it: the reasons the run's summary reports NOT RUN, since a selection holds the rows its rows need (matrix.select)."""
    unrunnable = matrix.unrunnable(ROWS, host.platform)
    return [vocabulary.Entry(row.name, row.name, unrunnable.get(row.name)) for row in ROWS]


def _target_entries(host: matrix.Host) -> list[vocabulary.Entry[str]]:
    """Every target and family, noting how many of its rows can't run on `host`: a run takes it anyway and reports those NOT RUN."""
    unrunnable = matrix.unrunnable(ROWS, host.platform)
    entries: list[vocabulary.Entry[str]] = []
    for name in matrix.target_names(ROWS):
        rows = matrix.select(ROWS, [name], [])
        blocked = sum(1 for row in rows if row.name in unrunnable)
        entries.append(vocabulary.Entry(name, name, note=f"{blocked} of its {len(rows)} rows don't run on {host.platform.value}" if blocked else None))
    return entries


TARGET = cli.RepeatedOption("--target", "target", "run every row of this target, or of every target of this family", cli.Choices(_target_entries))
# A row asked for by name that can't run here is taken and reported NOT RUN with its reason, as a target's are, while the rest run.
ROW = cli.RepeatedOption("--row", "row", "run this row, and the rows it needs", cli.Choices(_row_entries))
GPU_VALIDATION = cli.Option("--gpu-validation", "level", f"how much the graphics backend checks the rows' native GPU use (default {gpuvalidation.TEST_DEFAULT.value})", cli.Choices(gpuvalidation.entries))
# Internal: the scheduler's child for one row, after the parent has provisioned and built (lib/sections.py).
CHILD = cli.Option("--child", "row", "run one row as the scheduler's child", cli.text, hidden=True)
CLI = cli.Command(doc=__doc__, arguments=(TARGET, ROW, GPU_VALIDATION, CHILD), runs_on=tuple(matrix.Platform), installs=True)


def _without_absent_simulator(rows: list[matrix.Row[Context]], platform: matrix.Platform) -> list[matrix.Row[Context]]:
    """`rows` as a run of everything takes them: on a Mac that can't run the iOS Simulator, which only the user can install (toolchains.Need.SIMULATOR), its rows NOT RUN. A run that asks for them is refused instead, with what to install."""
    if platform is not matrix.Platform.MACOS or simulator.usable():
        return rows
    absent = {matrix.Platform.MACOS: "this Mac has no iOS Simulator the engine can use; `./tool.bat test-all --target ios-simulator` says what to install"}
    return [dataclasses.replace(row, unsupported=_blockers(row.unsupported, absent)) if toolchains.Need.SIMULATOR in matrix.toolchain_needs([row]) else row for row in rows]


def _without_unusable_android(rows: list[matrix.Row[Context]]) -> list[matrix.Row[Context]]:
    """`rows`, the Android ones NOT RUN where this machine can't use Google's SDK, as before its license is accepted. Judged once per run rather than declared in ROWS, which every command that lists rows loads. Raises provision.Abort when a build server's acceptance is stale (androidsdk.not_accepted): it must fail there, not fall silent."""
    if not matrix.toolchain_needs(rows) & toolchains.ANDROID_NEEDS or matrix.Platform.current() is not matrix.Platform.LINUX:
        return rows
    reason = androidsdk.unusable()
    if reason is None:
        return rows
    return [dataclasses.replace(row, unsupported=_blockers(row.unsupported, {matrix.Platform.LINUX: reason})) if matrix.toolchain_needs([row]) & toolchains.ANDROID_NEEDS else row for row in rows]


def _run_child(name: str) -> None:
    """One row, in the process the scheduler started for it: the parent has provisioned and built, and set the GPU validation level in the environment the child inherits, so resolving the row's toolchains only finds them. The exit code is the verdict."""
    row = next((row for row in ROWS if row.name == name), None)
    if row is None:
        raise RuntimeError(f"the scheduler asked for row {name!r}, which ROWS doesn't declare")
    context = Context(toolchains.ensure_toolchains(gpuvalidation.needs(matrix.toolchain_needs([row]), gpuvalidation.inherited_level())))
    sys.exit(0 if row.run(context) else 1)


def run(arguments: cli.Arguments) -> None:
    child = arguments[CHILD]
    if child is not None:
        _run_child(child)
    selected = matrix.select(ROWS, arguments[TARGET], arguments[ROW])
    platform = matrix.Platform.current()
    if not arguments[TARGET] and not arguments[ROW]:
        selected = _without_absent_simulator(selected, platform)
    try:
        selected = _without_unusable_android(selected)
        runnable, not_run = matrix.partition(selected, platform)
    except (matrix.SelectionError, provision.Abort) as error:
        print(f"Error: {error}")
        sys.exit(1)
    # Up front as well as in the summary, which a failed build or an interrupt never reaches.
    for name, reason in not_run.items():
        print(f"NOT RUN on {platform.value}: {name}: {reason}")
    _run_recorded(arguments.argv, selected, runnable, not_run, platform, arguments[GPU_VALIDATION] or gpuvalidation.TEST_DEFAULT)


def _git_facts(root: str) -> tuple[str | None, bool | None]:
    """The checkout's commit and whether its tree differs from it, untracked files included; neither for a tree without git metadata (an extracted archive), or when git can't say, which is reported, since the record is telemetry and mustn't stop the run."""
    if not os.path.exists(os.path.join(root, ".git")):
        return None, None
    commit = subprocess.run(["git", "rev-parse", "HEAD"], cwd=root, capture_output=True, text=True)
    status = subprocess.run(["git", "status", "--porcelain"], cwd=root, capture_output=True, text=True)
    if commit.returncode != 0 or status.returncode != 0:
        print(f"warning: the timing record won't name the commit: git failed ({(commit.stderr or status.stderr).strip()})")
        return None, None
    return commit.stdout.strip(), bool(status.stdout.strip())


def _run_recorded(args: list[str], selected: list[matrix.Row[Context]], runnable: list[matrix.Row[Context]], not_run: Mapping[str, str], platform: matrix.Platform, validation: gpuvalidation.Level) -> None:
    """Provisions, builds and runs the rows, and records where the time went (lib/timing.py, lib/timingrecord.py): every exit that test-all's own process survives writes the run's record, to the main checkout's history or where timing.RECORD_ENV says. The record is telemetry: failing to write it is reported, never a failed run."""
    anchor = time.monotonic()
    started = time.time()
    root = util.repo_root()
    commit, dirty = _git_facts(root)
    worktree = os.path.basename(root)
    # Read once and dropped, so nothing this run starts writes a record over this one.
    record_path = os.environ.pop(timing.RECORD_ENV, None) or timingrecord.history_path(provision.main_checkout(root), worktree, started, secrets.token_hex(4))
    # The run's own spans, fresh. Set in this process's environment, so the build's scons inherits it; each row's child gets a sink of its own instead, and whatever sink or open span this process was started under is replaced.
    run_sink = record_path + ".spans"
    try:
        os.makedirs(os.path.dirname(run_sink), exist_ok=True)
        open(run_sink, "w", encoding="utf-8").close()
        os.environ[timing.SINK_ENV] = run_sink
    except OSError as error:
        print(f"warning: no timing record for this run: couldn't create {run_sink}: {error}")
        os.environ.pop(timing.SINK_ENV, None)
    os.environ.pop(timing.PARENT_ENV, None)
    report = sections.Report()
    log_dir: str | None = None
    outcome = "error"
    record: dict[str, object] | None = None

    def build_record() -> dict[str, object]:
        now = time.monotonic()
        facts = timingrecord.RunFacts(
            started_utc=time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(started)),
            commit=commit,
            dirty=dirty,
            worktree=worktree,
            argv=args,
            rows=[row.name for row in selected],
            not_run=not_run,
            complete=len(selected) == len(ROWS),
            host={"name": socket.gethostname(), "platform": platform.value, "cpus": os.cpu_count(), "memory_mib": round(sections.memory_total_mib()), "cargo_build_jobs": os.environ.get("CARGO_BUILD_JOBS"), "slots": sections.SLOTS, "holds": dict(sections.HOLDS)},
            outcome=outcome,
            memory_start_mib=report.memory_start_mib,
            memory_peak_mib=report.memory_peak_mib,
        )
        # No log dir: the run stopped before the matrix, so no row ran.
        rows = [] if log_dir is None else [timingrecord.row_entry(row.name, report, os.path.join(log_dir, f"{row.name}.spans"), anchor, now) for row in runnable]
        return timingrecord.run_record(facts, timing.read_spans(run_sink, anchor), rows)

    try:
        with contextlib.ExitStack() as guarded:
            with timing.span("provision"):
                tc = toolchains.ensure_toolchains(gpuvalidation.needs(matrix.toolchain_needs(runnable), validation))
            gpuvalidation.apply(validation, tc)
            with timing.span("guard"):
                guarded.enter_context(buildguard.guard(tc.cargo))
            if toolchains.Need.SIMULATOR in matrix.toolchain_needs(runnable):
                # Before the build, scons's or a row's own, which its boot runs beside.
                try:
                    guarded.enter_context(simulator.for_run())
                except simulator.SimulatorError as error:
                    print(f"Error: {error}")
                    sys.exit(1)
            targets = matrix.scons_targets(runnable)
            command = ["scons", *targets]
            with timing.span(timingrecord.BUILD_SPAN) as build:
                # Without targets scons would build its default ones.
                code = util.run(command, check=False, cwd=root, env=toolchains.tool_env(tc)) if targets else 0
                build.ok = code == 0
            if code != 0:
                outcome = "build-failed"
                print(f"Command failed with exit code {code}: " + " ".join(command))
                sys.exit(code)

            with timing.span(timingrecord.MATRIX_SPAN):
                # Cargo's own dir, which a selection building nothing beforehand may be the first to need.
                os.makedirs(os.path.join(root, "src", "target"), exist_ok=True)
                # Kept when the run is cut short, since what was still running is only in there.
                log_dir = tempfile.mkdtemp(prefix="test-all-logs-", dir=os.path.join(root, "src", "target"))
                this = os.path.abspath(__file__)
                schedule = [sections.Section(row.name, (sys.executable, "-u", this, "--child", row.name), needs=row.needs, holds=matrix.holds_on(row, platform), env={timing.SINK_ENV: os.path.join(log_dir, f"{row.name}.spans")}) for row in runnable]
                sections.run(schedule, log_dir, _banner, report, {matrix.ANDROID_HOLD: lambda: androidemulator.for_run(tc.android_sdk)})
            # After every section, so it sees everything they wrote.
            _banner(timingrecord.COVERED_SPAN)
            with timing.span(timingrecord.COVERED_SPAN) as checked:
                covered = _check_outputs_covered()
                checked.ok = covered
            passed = covered and all(each.passed for each in report.outcomes.values())
            outcome = "killed" if report.killed else "passed" if passed else "failed"
            record = build_record()
            shutil.rmtree(log_dir)

            _banner("summary")
            for line in timingrecord.summary_lines(record):
                print(line)
            print(f"{'total (wall clock)':40s}      {time.monotonic() - anchor:7.1f}s")
            if not_run:
                print(f"{len(not_run)} of {len(selected)} rows not run on {platform.value} (reasons above)")
            memory = cast(dict[str, int], record["memory_mib"])
            print(f"memory in use: {memory['start']} MiB at the start, {memory['peak']} MiB at the peak")
            if report.killed:
                # The backstop's kill may have torn what the section was writing, so the tree stays marked unfinished (tools/lib/buildguard.py).
                raise util.Terminated(1)
            sys.exit(0 if passed else 1)
    except (KeyboardInterrupt, util.Terminated):
        if outcome not in ("killed", "passed", "failed"):
            outcome = "interrupted"
        raise
    finally:
        _write_run_record(record_path, run_sink, record, build_record)


def _write_run_record(record_path: str, run_sink: str, record: dict[str, object] | None, build_record: Callable[[], dict[str, object]]) -> None:
    """Writes the run's record, built now unless the run got as far as building it, and says where. Any failure here, a bug included, is reported with its trace and doesn't change how the run ended: the record is telemetry."""
    if os.environ.get(timing.SINK_ENV) != run_sink:
        # The sink couldn't be created; that was reported when the run began.
        return
    try:
        timingrecord.write_record(record_path, record if record is not None else build_record())
        os.remove(run_sink)
    except Exception:
        print(f"warning: couldn't write the run's timing record {record_path}:\n{traceback.format_exc()}")
        return
    print(f"timing record: {record_path}")

if __name__ == "__main__":
    cli.main(CLI, run)
