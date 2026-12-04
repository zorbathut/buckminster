"""`./tool.bat test-all` -- the full matrix: both languages on all three run targets (linux native, wasm-desktop/Node, web/browser), the demo project's desktop and web smokes, plus the static gates as their own rows, with a per-row summary. Every section runs even after a failure; the exit code is nonzero if anything failed. `./tool.bat test` is the quick native slice."""

import os
import shutil
import subprocess
import sys
from typing import cast

from lib import desktopsmoke
from lib import projectgen
from lib import toolchains
from lib import util
from lib import wasmbrowser
from lib import wasmnative
from lib import websmoke
from lib import windowsmoke

# What this command resolves before it starts (toolchains.ensure_toolchains); `./tool.bat provision --resolve test-all` reads it too.
NEEDS = toolchains.TEST_ALL


def _banner(name: str) -> None:
    print()
    print(f"======== {name} ========")


def _run_section(command: list[str], cwd: str, env: dict[str, str] | None = None, timeout: float | None = None) -> bool:
    print("Executing: " + " ".join(command))
    try:
        return subprocess.run(command, cwd=cwd, env=env, timeout=timeout).returncode == 0
    except subprocess.TimeoutExpired:
        print(f"FAIL: timed out after {timeout}s (if this is the C# cell, the usual suspect is a genuinely-async test deadlocking under RunOnMainThread -- see RunnerWasm.cs)")
        return False


def _run_browser_page(chrome: str, serve_dir: str, page: str, label: str, dump_dir: str, display: str | None = None) -> bool:
    try:
        run = wasmbrowser.run_page(chrome, serve_dir, page, display)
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
        _trace_rerun(chrome, serve_dir, page, label, display)
        return False
    return run.code == 0


# After an abort or hang, one more run with every JS exception traced, so the failure names the exception behind it (an abort over a swallowed JS exception otherwise says only "panic in a function that cannot unwind"). Diagnostic only: the cell has failed whatever this run does, and tracing shifts timing enough that it may not fail at all.
def _trace_rerun(chrome: str, serve_dir: str, page: str, label: str, display: str | None) -> None:
    print(f"--- {label}: rerunning with JS exceptions traced ---")
    try:
        run = wasmbrowser.run_page(chrome, serve_dir, page, display, trace_exceptions=True)
    except (RuntimeError, OSError) as error:
        print(f"the traced rerun failed to run: {error}")
        return
    outcome = "aborted or hung again" if run.code is None else f"exited {run.code} this time"
    print(f"the traced rerun {outcome}; {len(run.caught)} JS exceptions beyond the runtime's routine ones, the latest last:")
    print("\n".join(run.caught[-8:]))
    if run.code is None:
        print("--- traced rerun's console tail ---")
        print("\n".join(run.console[-12:]))


# The desktop demo smoke: the demo project's built executable runs its headless composition to 100 ticks and exits clean (verdict: desktopsmoke.judge). Runs the dll scons built (dotnet run would rebuild outside scons's rust-before-dotnet ordering).
def _run_desktop_smoke(dotnet: str, dll: str) -> bool:
    command = [dotnet, dll, "--headless"]
    print("Executing: " + " ".join(command))
    ok = True
    try:
        completed = subprocess.run(command, cwd=util.repo_root(), capture_output=True, text=True, timeout=120)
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


# The windowed demo smoke: the same executable on an owned Xvfb with lavapipe, driven by xdotool (driver and verdict: windowsmoke). Screenshot failures dump next to the dll, where CI's failure upload collects them.
def _run_windowed_smoke(dotnet: str, dll: str) -> bool:
    try:
        outcome = windowsmoke.run(dotnet, dll, util.repo_root(), os.path.join(os.path.dirname(dll), "golden-failures"))
    except (RuntimeError, OSError) as error:
        print(f"FAIL: {error}")
        return False
    print(outcome.stdout, end="")
    if outcome.stderr:
        print("--- host stderr ---")
        print(outcome.stderr, end="")
    for reason in outcome.reasons:
        print(f"FAIL: {reason}")
    return not outcome.reasons


def _publish_wasm(dotnet: str, csproj: str, out: str) -> str | None:
    try:
        return wasmnative.publish(dotnet, csproj, out, util.repo_root())
    except wasmnative.PublishError as error:
        print(f"FAIL: {error}")
        return None


# The web page smoke: the demo project's web executable, published and loaded in a headed browser (driver and verdict: websmoke). The build's build-projects step already generated its glue.
def _run_web_page_smoke(dotnet: str, chrome: str) -> bool:
    try:
        layout = projectgen.plan(os.path.join(util.repo_root(), "demo", "usergame"), util.repo_root())
    except projectgen.ProjectError as error:
        print(f"FAIL: {error}")
        return False
    page = _publish_wasm(dotnet, layout.web_project, projectgen.web_publish_dir(layout))
    if page is None:
        return False
    try:
        outcome = websmoke.run(chrome, page, os.path.join(projectgen.web_publish_dir(layout), "smoke-failures"))
    except (RuntimeError, OSError) as error:
        print(f"FAIL: {error}")
        return False
    print("--- page console ---")
    print("\n".join(outcome.console))
    for reason in outcome.reasons:
        print(f"FAIL: {reason}")
    return not outcome.reasons


# The engine's projects that have tests, as the solutions dotnet test takes; the build already generated their glue.
def _project_test_solutions() -> list[str]:
    layouts = [projectgen.plan(project_dir, util.repo_root()) for project_dir in projectgen.discover(util.repo_root())]
    return [layout.solution for layout in layouts if layout.tests]


# The smokes' subject: the demo project's desktop executable, as MSBuild names it.
def _demo_executable(dotnet: str) -> str | None:
    try:
        return projectgen.executable(projectgen.plan(os.path.join(util.repo_root(), "demo", "usergame"), util.repo_root()), util.repo_root(), dotnet)
    except (projectgen.ProjectError, RuntimeError) as error:
        print(f"FAIL: {error}")
        return None


def run(args: list[str]) -> None:
    if args:
        print(f"test-all takes no arguments (got: {' '.join(args)})")
        sys.exit(1)
    tc = toolchains.ensure_toolchains(NEEDS)
    src = os.path.join(util.repo_root(), "src")
    env = toolchains.tool_env(tc)
    util.run(["scons"], cwd=util.repo_root(), env=env)
    emsdk = toolchains.emsdk_env(tc.dotnet)
    chrome = tc.chrome

    results: list[tuple[str, bool]] = []

    _banner("rust-native")
    # Separate invocations: plain `cargo test` covers the default-members, and each excluded crate runs in its own explicit -p invocation (reasons in src/Cargo.toml).
    rust_native_ok = _run_section([tc.cargo, "test"], cwd=src)
    rust_native_ok = _run_section([tc.cargo, "test", "-p", "buckminster-ffi-dump"], cwd=src) and rust_native_ok
    rust_native_ok = _run_section([tc.cargo, "test", "-p", "buckminster-api-dump"], cwd=src) and rust_native_ok
    rust_native_ok = _run_section([tc.cargo, "test", "-p", "buckminster-shader-compile"], cwd=src) and rust_native_ok
    rust_native_ok = _run_section([tc.cargo, "test", "-p", "buckminster-host-desktop"], cwd=src) and rust_native_ok
    # Same wgpu-native PATH setup, and no BUCKMINSTER_WGPU_NATIVE export, as in tools/test.py.
    webgpu_env = dict(os.environ)
    webgpu_env["PATH"] = os.pathsep.join([os.path.join(tc.wgpu_native, "lib"), webgpu_env.get("PATH", "")])
    rust_native_ok = _run_section([tc.cargo, "test", "-p", "buckminster-webgpu-sys"], cwd=src, env=webgpu_env) and rust_native_ok
    rust_native_ok = _run_section([tc.cargo, "test", "-p", "buckminster-rll"], cwd=src, env=webgpu_env) and rust_native_ok
    rust_native_ok = _run_section([tc.cargo, "test", "-p", "buckminster-host-web"], cwd=src, env=webgpu_env) and rust_native_ok
    results.append(("rust-native", rust_native_ok))

    _banner("rust-wasm-node")
    # Node cells get timeouts because a hung wasm runtime would stall the matrix (and CI) forever; the browser cells are bounded by the CDP driver's own timeout. Default-members only: the dump bin never builds for wasm.
    results.append(("rust-wasm-node", _run_section([tc.cargo, "test", "--target", "wasm32-unknown-emscripten"], cwd=src, env=emsdk, timeout=600)))

    _banner("rust-wasm-browser")
    ok = True
    try:
        # Staging dirs are keyed on hash-suffixed binary names; clear the parent so stale ones don't accumulate.
        shutil.rmtree(os.path.join(src, "target", "browser-rust-tests"), ignore_errors=True)
        binaries = wasmbrowser.list_rust_wasm_test_binaries(tc.cargo, emsdk)
        if not binaries:
            print("FAIL: no wasm test binaries found")
            ok = False
        for binary in binaries:
            staging = wasmbrowser.stage_rust_test(binary)
            ok = _run_browser_page(chrome, staging, "index.html", os.path.basename(binary), os.path.join(staging, "golden-failures")) and ok
    except (RuntimeError, OSError) as error:
        print(f"FAIL: {error}")
        ok = False
    results.append(("rust-wasm-browser", ok))

    _banner("cs-native")
    ok = _run_section([tc.dotnet, "test", "--solution", "Buckminster.slnx", "--no-build"], cwd=util.repo_root())
    for solution in _project_test_solutions():
        ok = _run_section([tc.dotnet, "test", "--solution", solution, "--no-build"], cwd=util.repo_root()) and ok
    results.append(("cs-native", ok))

    demo_dll = _demo_executable(tc.dotnet)

    _banner("cs-desktop-host")
    results.append(("cs-desktop-host", demo_dll is not None and _run_desktop_smoke(tc.dotnet, demo_dll)))

    _banner("cs-desktop-windowed")
    results.append(("cs-desktop-windowed", demo_dll is not None and _run_windowed_smoke(tc.dotnet, demo_dll)))

    # One publish serves both wasm cells: the test host's two entry scripts (Node's main.mjs, the browser's index.html) share a bundle.
    _banner("cs-wasm-publish")
    wasm_bundle = _publish_wasm(tc.dotnet, os.path.join(src, "test-wasm", "cs", "Buckminster.Tests.Wasm.csproj"), os.path.join(src, "target", "wasm-publish", "test-wasm"))

    _banner("cs-wasm-node")
    results.append(("cs-wasm-node", wasm_bundle is not None and _run_section(["node", "main.mjs"], cwd=wasm_bundle, timeout=600)))

    _banner("cs-wasm-browser")
    # Headed, on an Xvfb of its own: the suite's canvas tests need a headed browser (lib/wasmbrowser.py _ChromePipe).
    ok = False
    if wasm_bundle is not None:
        try:
            with windowsmoke.xvfb(os.path.join(os.path.dirname(wasm_bundle), "xvfb.log")) as display:
                ok = _run_browser_page(chrome, wasm_bundle, "index.html", "wasm test page", os.path.join(os.path.dirname(wasm_bundle), "golden-failures"), display)
        except (RuntimeError, OSError) as error:
            print(f"FAIL: {error}")
    results.append(("cs-wasm-browser", ok))

    _banner("cs-web-page")
    results.append(("cs-web-page", _run_web_page_smoke(tc.dotnet, chrome)))

    # Gates as matrix rows: the matrix can't be green while CI's check or api steps would fail. Last, so the behavior cells report first.
    tools = os.path.join(util.repo_root(), "tools")
    _banner("static-check")
    results.append(("static-check", _run_section([sys.executable, "-u", os.path.join(tools, "check.py")], cwd=tools)))
    _banner("api-check")
    results.append(("api-check", _run_section([sys.executable, "-u", os.path.join(tools, "api.py"), "--check"], cwd=tools)))

    _banner("summary")
    failed = False
    for name, passed in results:
        print(f"{name:20s} {'PASS' if passed else 'FAIL'}")
        failed = failed or not passed
    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    run(sys.argv[1:])
