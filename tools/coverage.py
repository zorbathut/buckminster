"""Measures how much of the engine Linux desktop tests cover.

It builds the engine instrumented, runs its native Rust and C# test suites and the test projects (src/test-projects/, in a window of its own X session; never the demos), and writes the coverage report to src/target/coverage/run/coverage-report/: the merged lcov.info, summary.json, summary.md and html/. The headline is what Linux desktop can test; other platforms' hosts are listed apart. Rust reached from C# through FFI counts toward Rust. The report is written whether or not the tests pass; the command then fails if any did not. Linux only: the instrumented native library and its profiles are set up for Linux's (ARCHITECTURE.md "Build tooling")."""

import glob
import json
import os
import shutil
import subprocess
import sys
import tempfile

from lib import buildguard
from lib import buildtargets
from lib import cargodirs
from lib import cli
from lib import coverage
from lib import lanes
from lib import matrix
from lib import projectgen
from lib import rustc
from lib import shadergen
from lib import softvulkan
from lib import suites
from lib import toolchains
from lib import util

# What this command resolves before it starts (toolchains.ensure_toolchains); `./tool.bat provision --resolve coverage` reads it too.
NEEDS = toolchains.COVERAGE
# How much of this command holds the tree against killed builds (tools/lib/buildguard.py).
BUILD_GUARD = buildguard.Scope.WHOLE

# The MSBuild lane every engine test project builds in for coverage: one tree, so each engine library builds once, apart from the dev build's bin/, which coverlet's in-place rewrite must never reach.
_LANE = "lane-coverage"
_PHASE_RUST = "rust"
_PHASE_CS = "cs"
# What coverlet.MTP leaves out of the suites' coverage by default and coverlet's command-line tool counts unless told: code marked as generated, automatic properties' accessors among it. A line must count alike in both, or the runs would add lines to the total (coverage.check_same_lines).
_COVERLET_AS_IN_SUITES = tuple(argument for name in ("ExcludeFromCodeCoverageAttribute", "GeneratedCodeAttribute", "CompilerGeneratedAttribute") for argument in ("--exclude-by-attribute", name))


def _passed(command: list[str], cwd: str, env: dict[str, str] | None) -> bool:
    return util.run(command, check=False, cwd=cwd, env=env) == 0


def _profile_env(env: dict[str, str], layout: coverage.Layout, phase: str) -> dict[str, str]:
    env = dict(env)
    # %p and %m: several processes load the same instrumented code (each test binary, each C# test app's copy of the cdylib), and each must write a file of its own.
    env["LLVM_PROFILE_FILE"] = os.path.join(layout.phase_profiles(phase), "%p-%m.profraw")
    return env


def _rust_suites(cargo: str, wgpu_native: str, layout: coverage.Layout, src: str) -> tuple[bool, list[str]]:
    """Runs the native Rust suites instrumented; returns whether they all passed and the instrumented test executables, as cargo reports them."""
    triple = rustc.host_triple(cargo)
    ok = True
    executables: list[str] = []
    for suite in suites.RUST_NATIVE:
        base = softvulkan.native_suite_env(dict(os.environ))
        if suite.wgpu_native_on_path:
            base = suites.wgpu_native_env(base, wgpu_native)
        env, cargo_args, _ = buildtargets.coverage_cargo(base, cargo, triple)
        env = _profile_env(env, layout, _PHASE_RUST)
        ok = _passed([cargo, *suite.args(), *cargo_args], src, env) and ok
        listing = subprocess.run([cargo, *suite.args(), *cargo_args, "--no-run", "--message-format=json"], cwd=src, env=env, capture_output=True, text=True)
        if listing.returncode != 0:
            print(listing.stderr)
            raise coverage.CoverageError(f"`cargo {' '.join(suite.args())} --no-run` failed while listing the test executables")
        for line in listing.stdout.splitlines():
            message = json.loads(line)
            executable = message.get("executable")
            # Proc-macro crates' tests build for the host without --target's rustflags, so they're outside the triple's dir (in the target dir or a configured build dir, whichever holds executables) and carry no instrumentation.
            if message.get("reason") == "compiler-artifact" and message.get("profile", {}).get("test") and executable and triple in executable.split(os.sep):
                executables.append(executable)
    return ok, sorted(set(executables))


def _cs_suites(dotnet: str, layout: coverage.Layout, native_dir: str) -> tuple[bool, list[str]]:
    """Builds the engine's C# test projects in the coverage lane against the instrumented native library and runs each under coverlet; returns whether they all passed, and the projects that left no coverage (a failed build, a test app that died)."""
    properties = [*lanes.named_properties(_LANE), "-p:BuckminsterCoverage=true", f"-p:BuckminsterNativeDir={native_dir.replace(os.sep, '/')}/"]
    test_env = _profile_env(softvulkan.native_suite_env(dict(os.environ)), layout, _PHASE_CS)
    # coverlet backs up the assemblies it rewrites into the temp dir and has no option of its own for where. Only the test apps see it: a build server started under it would outlive the run's temp dir.
    test_env["TMPDIR"] = layout.tmp
    # The test platform's controller talks to its test host over a Unix socket in the temp dir, whose path may not pass 103 bytes, which a temp dir inside a checkout can: the sockets get a short dir of their own.
    pipes = tempfile.mkdtemp(prefix="buckminster-coverage-")
    test_env["TESTINGPLATFORM_PIPE_DIRECTORY"] = pipes
    ok = True
    missing: list[str] = []
    try:
        for project in suites.cs_test_projects(util.repo_root()):
            name = os.path.splitext(os.path.basename(project))[0]
            results = os.path.join(layout.cs_results, name)
            if _passed([dotnet, "build", project, *properties], util.repo_root(), None):
                ok = _passed([dotnet, _target_path(dotnet, project, properties), "--coverlet", "--coverlet-output-format", "lcov", "--results-directory", results], util.repo_root(), test_env) and ok
            else:
                ok = False
            if not glob.glob(os.path.join(results, "*.info")):
                missing.append(name)
    finally:
        shutil.rmtree(pipes)
    return ok, missing


def _app_runs(tc: toolchains.Toolchains, layout: coverage.Layout, native_dir: str) -> tuple[bool, list[str]]:
    """Builds each test project's desktop executable in the coverage lane against the instrumented native library, and runs it under coverlet's command-line tool (tools/lib/coverageruns.py); returns whether every run passed, and the projects whose coverage lacks an engine assembly they ship."""
    root = util.repo_root()
    properties = [*lanes.named_properties(_LANE), f"-p:BuckminsterNativeDir={native_dir.replace(os.sep, '/')}/"]
    shader_tools = shadergen.ShaderTools(cargo=tc.cargo, dxc=tc.dxc, engine_root=root)
    projects = suites.solution_projects(root)
    measured = coverage.engine_assemblies(projects, root)
    include = [argument for name in measured for argument in ("--include", f"[{name}]*")]
    # coverlet backs up what it rewrites into the temp dir, as for the suites, and its driver is a module of the tools'.
    env = {**os.environ, "TMPDIR": layout.tmp, "PYTHONPATH": os.path.join(root, "tools")}
    ok = True
    missing: list[str] = []
    for project_dir in projectgen.discover_test_projects(root):
        name = os.path.basename(project_dir)
        output = os.path.join(layout.app_results, name, "coverage.info")
        os.makedirs(os.path.dirname(output))
        try:
            dll = projectgen.executable(projectgen.build_desktop(project_dir, root, tc.dotnet, shader_tools, properties), root, tc.dotnet, properties)
        except (projectgen.ProjectError, projectgen.ProjectBuildError, shadergen.ShaderError, RuntimeError) as error:
            print(f"Error: {error}")
            ok = False
            missing.append(name)
            continue
        driver = " ".join(f'"{argument}"' for argument in ("-X", "utf8", "-u", "-m", "lib.coverageruns", tc.dotnet, dll, project_dir, layout.profiles))
        # cwd in the repository, which is where coverlet looks for the sources an assembly names ("./src/..."), leaving out one whose sources it can't find.
        ok = _passed([tc.dotnet, tc.coverlet, os.path.dirname(dll), "--target", sys.executable, "--targetargs", driver, "--format", "lcov", "--output", output, *_COVERLET_AS_IN_SUITES, *include], root, env) and ok
        shipped = [assembly for assembly in measured if os.path.isfile(os.path.join(os.path.dirname(dll), assembly + ".dll"))]
        text = ""
        if os.path.isfile(output):
            with open(output, encoding="utf-8") as handle:
                text = handle.read()
        if unmeasured := coverage.unmeasured_assemblies(text, output, shipped, projects, root):
            print(f"Error: coverlet left {', '.join(unmeasured)} out of {name}'s coverage")
            missing.append(name)
    return ok, missing


def _target_path(dotnet: str, project: str, properties: list[str]) -> str:
    """The test assembly the lane's build wrote, as MSBuild names it."""
    result = subprocess.run([dotnet, "msbuild", project, *properties, "-getProperty:TargetPath"], cwd=util.repo_root(), capture_output=True, text=True)
    if result.returncode != 0:
        print(result.stdout + result.stderr)
        raise coverage.CoverageError(f"MSBuild couldn't name {project}'s test assembly")
    return result.stdout.strip()


def _rust_lcov(llvm_tools: str, layout: coverage.Layout, objects: list[str]) -> str:
    """The Rust lcov over every profile both phases wrote."""
    profiles = sorted(glob.glob(os.path.join(layout.profiles, "*", "*.profraw")))
    if not glob.glob(os.path.join(layout.phase_profiles(_PHASE_CS), "*.profraw")):
        raise coverage.CoverageError("the C# tests wrote no Rust profile, so the Rust they reach through FFI would count as uncovered; a test app that crashes or is killed writes none")
    merged = os.path.join(layout.profiles, "merged.profdata")
    profdata = subprocess.run([os.path.join(llvm_tools, "llvm-profdata"), "merge", "-sparse", *profiles, "-o", merged], capture_output=True, text=True)
    sys.stdout.write(profdata.stdout + profdata.stderr)
    if profdata.returncode != 0:
        raise coverage.CoverageError("llvm-profdata merge failed")
    object_args = [arg for path in objects[1:] for arg in ("-object", path)]
    export = subprocess.run([os.path.join(llvm_tools, "llvm-cov"), "export", "-format=lcov", f"-instr-profile={merged}", objects[0], *object_args], capture_output=True, text=True)
    sys.stdout.write(export.stderr)
    if export.returncode != 0:
        raise coverage.CoverageError("llvm-cov export failed")
    return export.stdout


def _lcov_files(results: str) -> list[tuple[str, str]]:
    """coverlet's lcov texts under a results dir, each with its path."""
    inputs: list[tuple[str, str]] = []
    for path in sorted(glob.glob(os.path.join(results, "*", "*.info"))):
        with open(path, "r", encoding="utf-8") as handle:
            inputs.append((path, handle.read()))
    return inputs


def _report(tc: toolchains.Toolchains, layout: coverage.Layout, rust_objects: list[str], cs_complete: bool) -> str:
    """Merges both languages' lcov into the report and renders it; returns the Markdown summary. The C# undercount guard runs only over a complete C# run: one with a project that left no coverage has failed already, and says so."""
    third_party = coverage.third_party_roots(dict(os.environ), rustc.sysroot(tc.cargo), util.repo_root())
    cs_suites = _lcov_files(layout.cs_results)
    cs_apps = _lcov_files(layout.app_results)
    coverage.check_same_lines(coverage.merge(cs_suites, util.repo_root(), third_party), coverage.merge(cs_apps, util.repo_root(), third_party))
    records = coverage.merge([("rust", _rust_lcov(tc.llvm_tools, layout, rust_objects)), *cs_suites, *cs_apps], util.repo_root(), third_party)
    if cs_complete:
        # The suites alone: an app's coverage names every assembly it ships, so it would hide one the suites' collector skipped.
        coverage.check_cs_modules(coverage.merge(cs_suites, util.repo_root(), third_party), coverage.expected_cs_modules(suites.solution_projects(util.repo_root()), util.repo_root()))
    totals = coverage.write_report(records, layout.report)
    html = os.path.join(layout.report, coverage.HTML_DIR_NAME)
    if not _passed([tc.dotnet, tc.reportgenerator, f"-reports:{os.path.join(layout.report, coverage.LCOV_NAME)}", f"-targetdir:{html}", "-reporttypes:Html", f"-sourcedirs:{util.repo_root()}"], util.repo_root(), None):
        raise coverage.CoverageError("ReportGenerator failed")
    return coverage.summary_markdown(totals)


GITHUB_OUTPUTS = cli.Flag("--github-outputs", "in a GitHub Actions step, also put the summary on the job's page and the report's dir in the step's outputs (report_dir)")
CLI = cli.Command(doc=__doc__, arguments=(GITHUB_OUTPUTS,), runs_on=(matrix.Platform.LINUX,), installs=True)


def run(arguments: cli.Arguments) -> None:
    github = arguments[GITHUB_OUTPUTS]
    if github and not (os.environ.get("GITHUB_OUTPUT") and os.environ.get("GITHUB_STEP_SUMMARY")):
        print("coverage --github-outputs writes GitHub Actions step outputs and the job summary, and GITHUB_OUTPUT or GITHUB_STEP_SUMMARY isn't set: run it in a workflow step")
        sys.exit(1)
    tc = toolchains.ensure_toolchains(NEEDS)
    layout = coverage.layout(util.repo_root())
    src = os.path.join(util.repo_root(), "src")
    with buildguard.guard(tc.cargo):
        for directory in layout.scratch_dirs():
            if os.path.exists(directory):
                shutil.rmtree(directory)
        os.makedirs(layout.tmp)
        # Inside the guard, so the children see its token (buildguard.ENV_TOKEN). The codegen and shader classes the C# compiles, and the instrumented native library; never the wasm link.
        util.run(["scons", *buildtargets.ENGINE_LIBRARY_TARGETS, "build-shaders", "build-ref-filter", "build-rust-coverage"], cwd=util.repo_root(), env=toolchains.tool_env(tc))
        try:
            rust_ok, executables = _rust_suites(tc.cargo, tc.wgpu_native, layout, src)
            _, _, native_dir = buildtargets.coverage_cargo(dict(os.environ), tc.cargo, rustc.host_triple(tc.cargo))
            cs_ok, cs_missing = _cs_suites(tc.dotnet, layout, native_dir)
            if cs_missing:
                print(f"Error: {', '.join(cs_missing)} left no C# coverage (a failed build, or a test app that died); the report leaves them out.")
            apps_ok, apps_missing = _app_runs(tc, layout, native_dir)
            if apps_missing:
                print(f"Error: the test projects {', '.join(apps_missing)} left no C# coverage of some engine assembly they ship (a failed build, or one coverlet couldn't instrument); the report lacks what they reached.")
            summary = _report(tc, layout, [os.path.join(native_dir, "libbuckminster.so"), *executables], not cs_missing)
        except (coverage.CoverageError, rustc.RustcError, cargodirs.CargoDirsError) as error:
            print(f"Error: {error}")
            sys.exit(1)
    print(summary)
    if github:
        # The summary on the job's page, and the report's dir for the workflow's upload step, which names no path of its own.
        with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as handle:
            handle.write(summary)
        with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as handle:
            handle.write(f"report_dir={layout.report}\n")
    print(f"Coverage report: {layout.report}")
    if not (rust_ok and cs_ok and apps_ok and not apps_missing):
        print("Error: tests failed under coverage; the report covers the run as it went.")
        sys.exit(1)


if __name__ == "__main__":
    cli.main(CLI, run)
