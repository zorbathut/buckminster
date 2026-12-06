"""`./tool.bat test-all` -- the full matrix: both languages on all three run targets (linux native, wasm-desktop/Node, web/browser), the demo project's desktop and web smokes, plus the static gates as their own rows, with a per-row summary. Every section runs even after a failure; the exit code is nonzero if anything failed. `./tool.bat test` is the quick native slice."""

import contextlib
import dataclasses
import io
import os
import shutil
import subprocess
import sys
from collections.abc import Callable
from typing import TextIO, cast

from lib import buildtargets
from lib import desktopsmoke
from lib import projectgen
from lib import toolchains
from lib import util
from lib import wasmbrowser
from lib import wasmnative
from lib import websmoke
from lib import webvariant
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


def _run_browser_page(chrome: str, serve_dir: str, page: str, label: str, dump_dir: str, display: str | None = None, isolated: bool = False, trace: bool = True) -> bool:
    try:
        run = wasmbrowser.run_page(chrome, serve_dir, page, display, isolated=isolated)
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
        if trace:
            _trace_rerun(chrome, serve_dir, page, label, display, isolated)
        return False
    return run.code == 0


# After an abort or hang, one more run with every JS exception traced, so the failure names the exception behind it (an abort over a swallowed JS exception otherwise says only "panic in a function that cannot unwind"). Diagnostic only: the cell has failed whatever this run does, and tracing shifts timing enough that it may not fail at all.
def _trace_rerun(chrome: str, serve_dir: str, page: str, label: str, display: str | None, isolated: bool) -> None:
    print(f"--- {label}: rerunning with JS exceptions traced ---")
    try:
        run = wasmbrowser.run_page(chrome, serve_dir, page, display, trace_exceptions=True, isolated=isolated)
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


def _publish_wasm(dotnet: str, csproj: str, out: str, variant: webvariant.WebVariant) -> str | None:
    try:
        return wasmnative.publish(dotnet, csproj, out, util.repo_root(), variant)
    except wasmnative.PublishError as error:
        print(f"FAIL: {error}")
        return None


# The web page smoke: the demo project's web executable, published and loaded in a headed browser (driver and verdict: websmoke). The build's build-projects step already generated its glue.
def _run_web_page_smoke(dotnet: str, chrome: str, variant: webvariant.WebVariant) -> bool:
    try:
        layout = projectgen.plan(os.path.join(util.repo_root(), "demo", "usergame"), util.repo_root())
    except projectgen.ProjectError as error:
        print(f"FAIL: {error}")
        return False
    page = _publish_wasm(dotnet, layout.web_project, projectgen.web_publish_dir(layout, variant), variant)
    if page is None:
        return False
    try:
        outcome = websmoke.run(chrome, page, os.path.join(projectgen.web_publish_dir(layout, variant), "smoke-failures"), variant.isolated)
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


# The web build variants the matrix runs the wasm C# cells in: today's default, and the two AOT variants (tools/lib/webvariant.py).
_WEB_VARIANTS = (webvariant.DEFAULT, webvariant.WebVariant(release=True, aot=True, threads=False), webvariant.WebVariant(release=True, aot=True, threads=True))


@dataclasses.dataclass(frozen=True)
class _KnownFailure:
    """Why a variant's cells are expected to fail for now, and how each one fails when it fails that way: a cell that fails some other way is a plain failure, so the marker can't hide a new problem."""
    reason: str
    # The text each expected-to-fail cell's output contains when it fails the known way, by its base name (_cell_name).
    signatures: dict[str, str]


def _known_failure(variant: webvariant.WebVariant) -> _KnownFailure | None:
    """A variant's known failure, or None. Its cells still run, so a fix shows up: an unexpected pass fails the matrix until this is updated."""
    if variant.threads:
        return _KnownFailure(
            reason="the threaded runtime runs managed code on a Web Worker, which the web host doesn't support yet (PLAN.md, threads on web)",
            signatures={
                # A canvas surface's lookup needs the page's document, which a worker lacks; the JS exception aborts as it crosses Rust.
                "cs-wasm-browser": "panic in a function that cannot unwind",
                # The engine's synchronous calls into the page are refused from the worker.
                "cs-web-page": "Cannot call synchronous JS function from inside a synchronous call to a C# method",
            })
    return None


def _cell_name(base: str, variant: webvariant.WebVariant) -> str:
    return base if variant.is_default else f"{base}-{variant.name}"


class _Tee(io.TextIOBase):
    """Passes text through to the real stdout while keeping a copy, so a cell's output can be checked against its known failure."""

    def __init__(self, target: TextIO) -> None:
        self._target = target
        self.seen = io.StringIO()

    def write(self, text: str) -> int:
        self._target.write(text)
        self.seen.write(text)
        return len(text)

    def flush(self) -> None:
        self._target.flush()


def _run_cell(results: list[tuple[str, bool, str | None]], base: str, variant: webvariant.WebVariant, cell: Callable[[], bool]) -> None:
    """Runs one variant cell and records its row, judged against the variant's known failure if it has one for this cell."""
    name = _cell_name(base, variant)
    _banner(name)
    known = _known_failure(variant)
    signature = None if known is None else known.signatures.get(base)
    if known is None or signature is None:
        results.append((name, cell(), None))
        return
    tee = _Tee(sys.stdout)
    with contextlib.redirect_stdout(tee):
        passed = cell()
    if not passed and signature not in tee.seen.getvalue():
        print(f"FAIL: {name} was expected to fail ({known.reason}), but not this way: its output lacks {signature!r}")
        results.append((name, False, None))
        return
    results.append((name, passed, known.reason))


def _run_wasm_cells(dotnet: str, chrome: str, variant: webvariant.WebVariant, results: list[tuple[str, bool, str | None]]) -> None:
    """The wasm C# cells for one web build variant: its publish of the test host, which is a row of its own so a variant that stops building fails whatever its cells are expected to do, the test host on Node (where the variant can run there) and in the browser, and the demo project's page."""
    src = os.path.join(util.repo_root(), "src")
    # A known-failing cell's traced rerun would only repeat the known failure.
    trace = _known_failure(variant) is None
    # One publish serves both test host cells: its two entry scripts (Node's main.mjs, the browser's index.html) share a bundle.
    bundles: list[str] = []

    def publish() -> bool:
        bundle = _publish_wasm(dotnet, os.path.join(src, "test-wasm", "cs", "Buckminster.Tests.Wasm.csproj"), os.path.join(src, "target", "wasm-publish", "test-wasm", variant.name), variant)
        if bundle is not None:
            bundles.append(bundle)
        return bundle is not None

    _run_cell(results, "cs-wasm-publish", variant, publish)

    def node() -> bool:
        return bool(bundles) and _run_section(["node", "main.mjs"], cwd=bundles[0], timeout=600)

    if variant.runs_on_node:
        _run_cell(results, "cs-wasm-node", variant, node)

    def browser() -> bool:
        if not bundles:
            return False
        # Headed, on an Xvfb of its own: the suite's canvas tests need a headed browser (lib/wasmbrowser.py _ChromePipe).
        try:
            with windowsmoke.xvfb(os.path.join(os.path.dirname(bundles[0]), "xvfb.log")) as display:
                return _run_browser_page(chrome, bundles[0], "index.html", "wasm test page", os.path.join(os.path.dirname(bundles[0]), "golden-failures"), display, isolated=variant.isolated, trace=trace)
        except (RuntimeError, OSError) as error:
            print(f"FAIL: {error}")
            return False

    _run_cell(results, "cs-wasm-browser", variant, browser)
    _run_cell(results, "cs-web-page", variant, lambda: _run_web_page_smoke(dotnet, chrome, variant))


# The code of src/WasmLink.props's backstop refusal, which _check_variant_backstop expects.
_BACKSTOP_REFUSAL = "BUCKMINSTERWEB001"


def _check_variant_backstop(dotnet: str) -> bool:
    """src/WasmLink.props's backstop: a build that asks the SDK for threads directly, past webvariant's flags, is refused unless it is also AOT. Runs the build for real, since the refusal is a target, and passes only if that exact refusal stopped it."""
    host = os.path.join(util.repo_root(), "src", "test-wasm", "cs")
    # A Release build with no switches set builds in the plain release variant's dirs (src/WasmVariant.props), which no matrix row uses; cleared afterwards.
    variant_name = webvariant.WebVariant(release=True, aot=False, threads=False).name
    command = [dotnet, "build", os.path.join(host, "Buckminster.Tests.Wasm.csproj"), "-c", "Release", "-p:WasmEnableThreads=true"]
    print("Executing: " + " ".join(command))
    try:
        completed = subprocess.run(command, cwd=util.repo_root(), capture_output=True, text=True, timeout=600)
    finally:
        for kind in ("obj", "bin"):
            shutil.rmtree(os.path.join(host, kind, f"web-{variant_name}"), ignore_errors=True)
    if completed.returncode != 0 and _BACKSTOP_REFUSAL in completed.stdout:
        print("refused as expected")
        return True
    print(completed.stdout[-4000:])
    print(f"FAIL: a threaded build without AOT was {'not refused' if completed.returncode == 0 else 'refused, but not by the backstop'} (exit {completed.returncode})")
    return False


def run(args: list[str]) -> None:
    if args:
        print(f"test-all takes no arguments (got: {' '.join(args)})")
        sys.exit(1)
    tc = toolchains.ensure_toolchains(NEEDS)
    src = os.path.join(util.repo_root(), "src")
    env = toolchains.tool_env(tc)
    util.run(["scons", "build", *sorted({target for variant in _WEB_VARIANTS for target in variant.scons_targets})], cwd=util.repo_root(), env=env)
    emsdk = toolchains.emsdk_env(tc.dotnet)
    chrome = tc.chrome

    # Each row: its name, whether it passed, and why it is expected to fail for now (None when it isn't).
    results: list[tuple[str, bool, str | None]] = []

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
    results.append(("rust-native", rust_native_ok, None))

    _banner("rust-wasm-node")
    # Node cells get timeouts because a hung wasm runtime would stall the matrix (and CI) forever; the browser cells are bounded by the CDP driver's own timeout. Default-members only: the dump bin never builds for wasm.
    results.append(("rust-wasm-node", _run_section([tc.cargo, "test", "--target", "wasm32-unknown-emscripten"], cwd=src, env=emsdk, timeout=600), None))

    _banner("rust-wasm-node-threads")
    # Rust's suite on the threaded web variants' std, so the thread tests single-threaded wasm leaves out run on wasm too. Node rather than the browser because only .NET refuses Node with threads; emscripten doesn't. Node can't load a Worker while the test thread blocks on a join, so every thread a test holds at once must find one already loaded: the pool covers the most any test starts together (rid's concurrent claims, 8) with room to spare, and a strict pool makes a test that outgrows it fail at once rather than deadlock. libtest itself runs tests on the main thread under emscripten. The heap grows because each Rust thread takes a 2 MiB stack from it, and emscripten's default 16 MiB runs out at rid's 8 (pthread_create then fails as heap corruption).
    threads_env, threads_args = buildtargets.threads_cargo(emsdk, tc.cargo, "threads-tests", ["-pthread", "-sPTHREAD_POOL_SIZE=12", "-sPTHREAD_POOL_SIZE_STRICT=2", "-sALLOW_MEMORY_GROWTH=1"])
    results.append(("rust-wasm-node-threads", _run_section([tc.cargo, "test", "--target", "wasm32-unknown-emscripten", *threads_args], cwd=src, env=threads_env, timeout=900), None))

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
    results.append(("rust-wasm-browser", ok, None))

    _banner("cs-native")
    ok = _run_section([tc.dotnet, "test", "--solution", "Buckminster.slnx", "--no-build"], cwd=util.repo_root())
    for solution in _project_test_solutions():
        ok = _run_section([tc.dotnet, "test", "--solution", solution, "--no-build"], cwd=util.repo_root()) and ok
    results.append(("cs-native", ok, None))

    demo_dll = _demo_executable(tc.dotnet)

    _banner("cs-desktop-host")
    results.append(("cs-desktop-host", demo_dll is not None and _run_desktop_smoke(tc.dotnet, demo_dll), None))

    _banner("cs-desktop-windowed")
    results.append(("cs-desktop-windowed", demo_dll is not None and _run_windowed_smoke(tc.dotnet, demo_dll), None))

    _banner("web-variant-backstop")
    results.append(("web-variant-backstop", _check_variant_backstop(tc.dotnet), None))

    for variant in _WEB_VARIANTS:
        _run_wasm_cells(tc.dotnet, chrome, variant, results)

    # Gates as matrix rows: the matrix can't be green while CI's check or api steps would fail. Last, so the behavior cells report first.
    tools = os.path.join(util.repo_root(), "tools")
    _banner("static-check")
    results.append(("static-check", _run_section([sys.executable, "-u", os.path.join(tools, "check.py")], cwd=tools), None))
    _banner("api-check")
    results.append(("api-check", _run_section([sys.executable, "-u", os.path.join(tools, "api.py"), "--check"], cwd=tools), None))

    _banner("summary")
    failed = False
    for name, passed, known_failure in results:
        if known_failure is None:
            print(f"{name:40s} {'PASS' if passed else 'FAIL'}")
            failed = failed or not passed
        elif passed:
            # The reason it was expected to fail has gone; until test-all says so, the row would keep claiming a failure it no longer has.
            print(f"{name:40s} UNEXPECTED PASS: no longer fails as expected ({known_failure}); update test-all's known failures")
            failed = True
        else:
            print(f"{name:40s} KNOWN FAIL: {known_failure}")
    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    run(sys.argv[1:])
