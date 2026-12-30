"""Code coverage of the engine's native test suites (`./tool.bat coverage`): what counts, where the run's files go, and the lcov merge and summary the report is built from. The command (tools/coverage.py) runs the suites and the tools; ARCHITECTURE.md "Build tooling" has the run's shape."""

import dataclasses
import json
import os
import posixpath

from lib import cargodirs
from lib import patchedcrates
from lib import provision


class CoverageError(Exception):
    """The run's evidence can't be turned into an honest report; the message says what was wrong."""


# The worker's collected outputs include a dir by this name (build/worker.py OUTPUT_DIR_NAMES), which is how a remote run brings the report back.
REPORT_DIR_NAME = "coverage-report"
LCOV_NAME = "lcov.info"
SUMMARY_JSON_NAME = "summary.json"
SUMMARY_MD_NAME = "summary.md"
HTML_DIR_NAME = "html"


@dataclasses.dataclass(frozen=True)
class Layout:
    """Where one run's files go, all under the coverage build's target dir, so the build guard's src/target root covers them."""

    root: str

    @property
    def profiles(self) -> str:
        """The LLVM profiles the instrumented Rust writes, one dir per phase, so the C# phase's can be told apart."""
        return os.path.join(self.root, "profiles")

    def phase_profiles(self, phase: str) -> str:
        return os.path.join(self.profiles, phase)

    @property
    def tmp(self) -> str:
        """The test run's TMPDIR, where coverlet backs up the assemblies it rewrites."""
        return os.path.join(self.root, "tmp")

    @property
    def cs_results(self) -> str:
        """coverlet's lcov files of the C# test suites, one dir per test project."""
        return os.path.join(self.root, "cs")

    @property
    def app_results(self) -> str:
        """coverlet's lcov files of the projects run as apps (tools/lib/coverageruns.py), one dir per project."""
        return os.path.join(self.root, "apps")

    @property
    def report(self) -> str:
        return os.path.join(self.root, REPORT_DIR_NAME)

    def scratch_dirs(self) -> list[str]:
        """What a run empties before it starts: a killed run's profiles, backups or results must never merge into the next report."""
        return [self.profiles, self.tmp, self.cs_results, self.app_results, self.report]


def layout(repo_root: str) -> Layout:
    return Layout(os.path.join(cargodirs.separate_target_dir(repo_root, cargodirs.COVERAGE), "run"))


# What the report leaves out, as repo-relative path prefixes, each with why. Everything else the tests reach in the repo counts, generated code included.
EXCLUDED_PREFIXES = (
    # Vendored: someone else's code.
    "src/compat-godot/vendor/",
    # The dec package is vendored whole: its cs/ is only the project that builds vendor/.
    "src/dec/",
    # Test code: harnesses and helpers, not what's under test.
    "src/test-ios/",
    "src/test-macros/",
    "src/test-support/",
    "src/test-support-gamepad/",
    "src/test-support-rll/",
    "src/test-support-text/",
    "src/test-support-windowing/",
    "src/test-wasm/",
    # Build tooling: their tests still run, but they're not the engine.
    "src/api-dump/",
    "src/export-link/",
    "src/ffi-dump/",
    "src/ref-filter/",
    "src/shader-compile/",
    # The projects that test the engine by running on it: test code too.
    "src/test-projects/",
)
# The modules that are another platform's host, reported apart from the headline, which is what Linux desktop can test. Some of their code runs natively all the same (their Rust suites, host-android's C# tests).
OTHER_HOSTS = ("host-android", "host-android-app", "host-ios", "host-web", "launcher-ios")
# What of other platforms' hosts nothing can run on Linux, so the report says it isn't measured: counted, it would only read as uncovered, by however many lines some test app happens to load.
NATIVE_UNREACHABLE = ("src/host-android-app/cs/", "src/host-ios/cs/", "src/host-web/cs/")
# Path segments that exclude a file wherever they appear: a module's tests, and build intermediates (the compiler's generated assembly attributes and entry points).
EXCLUDED_SEGMENTS = ("tests", "obj")
# File names that exclude a file wherever it is: a Rust module's tests split out of its file, and what stands in for a phone host's app where that phone's system isn't there.
EXCLUDED_FILE_NAMES = ("tests.rs", "app_absent.rs")


def is_excluded(path: str) -> bool:
    """Whether a repo-relative path stays out of the report."""
    if path.startswith(EXCLUDED_PREFIXES + NATIVE_UNREACHABLE):
        return True
    parts = path.split("/")
    return parts[-1] in EXCLUDED_FILE_NAMES or any(segment in EXCLUDED_SEGMENTS for segment in parts[:-1])


def third_party_roots(env: dict[str, str], sysroot: str, repo: str) -> list[str]:
    """Where the sources the report drops as third-party live: cargo's registry and git checkouts, the patched crates' trees in either install root, the toolchain's std, and std as rustc names it in its debug info."""
    return [cargodirs.cargo_home(env), *patchedcrates.trees_dirs(provision.main_checkout(repo), provision.user_cache_root()), sysroot, "/rustc"]


# --- lcov ---


@dataclasses.dataclass
class FileRecord:
    """One SF record's counts: hits per line, taken counts per branch (None for lcov's "-", a branch whose block never ran), and per function its line and calls."""

    lines: dict[int, int] = dataclasses.field(default_factory=dict[int, int])
    branches: dict[tuple[int, str, str], int | None] = dataclasses.field(default_factory=dict[tuple[int, str, str], int | None])
    function_lines: dict[str, int] = dataclasses.field(default_factory=dict[str, int])
    function_calls: dict[str, int] = dataclasses.field(default_factory=dict[str, int])

    def add(self, other: "FileRecord") -> None:
        for line, hits in other.lines.items():
            self.lines[line] = self.lines.get(line, 0) + hits
        for key, taken in other.branches.items():
            mine = self.branches.get(key)
            self.branches[key] = taken if mine is None else mine if taken is None else mine + taken
        for name, line in other.function_lines.items():
            self.function_lines.setdefault(name, line)
        for name, calls in other.function_calls.items():
            self.function_calls[name] = self.function_calls.get(name, 0) + calls


def parse_lcov(text: str, source: str) -> dict[str, FileRecord]:
    """The records of one lcov file by their SF path as written. Lines lcov allows but the report doesn't read (TN, the totals it recomputes) are skipped; anything else unknown is refused, since it would be counts silently lost."""
    records: dict[str, FileRecord] = {}
    path: str | None = None
    record = FileRecord()
    for number, line in enumerate(text.splitlines(), start=1):
        line = line.strip()
        if not line:
            continue
        key, _, value = line.partition(":")
        if key == "SF":
            path = value
            record = records.setdefault(path, FileRecord())
            continue
        if key == "end_of_record":
            path = None
            continue
        if key in ("TN", "LF", "LH", "BRF", "BRH", "FNF", "FNH"):
            continue
        if path is None:
            raise CoverageError(f"{source}:{number}: {key} outside an SF record")
        if key == "DA":
            fields = value.split(",")
            line_number, hits = int(fields[0]), int(fields[1])
            record.lines[line_number] = record.lines.get(line_number, 0) + hits
        elif key == "BRDA":
            line_text, block, branch, taken = value.split(",")
            record.add(FileRecord(branches={(int(line_text), block, branch): None if taken == "-" else int(taken)}))
        elif key == "FN":
            # FN:<line>,<name> (llvm-cov also writes FN:<line>,<end>,<name>; a name may hold commas).
            fields = value.split(",", 1)
            rest = fields[1]
            end_and_name = rest.split(",", 1)
            name = end_and_name[1] if len(end_and_name) == 2 and end_and_name[0].isdigit() else rest
            record.function_lines.setdefault(name, int(fields[0]))
        elif key == "FNDA":
            calls, name = value.split(",", 1)
            record.function_calls[name] = record.function_calls.get(name, 0) + int(calls)
        else:
            raise CoverageError(f"{source}:{number}: unknown lcov line {key!r}")
    return records


def repo_relative(path: str, repo_root: str, dropped_roots: list[str]) -> str | None:
    """`path` (absolute, or relative to the repo root as the engine's PathMap writes C# sources, "./src/...") as a repo-relative path with forward slashes; None for a file under one of `dropped_roots` (third-party sources). Anything else outside the repo is refused, since it would be a machine path in a published report, and so is a source under the build's outputs, which no module owns."""
    # POSIX paths whatever the host: the report is of the Linux build (the command refuses elsewhere), whose tools write them.
    normalized = path.replace("\\", "/")
    if posixpath.isabs(normalized):
        absolute = posixpath.normpath(normalized)
        for dropped in dropped_roots:
            dropped = posixpath.normpath(dropped)
            if posixpath.commonpath([absolute, dropped]) == dropped:
                return None
        root = posixpath.normpath(repo_root)
        if posixpath.commonpath([absolute, root]) != root:
            raise CoverageError(f"source path {path!r} is outside the repo and outside every third-party root ({', '.join(dropped_roots)}); add its root to coverage.third_party_roots if it's third-party")
        relative = posixpath.relpath(absolute, root)
    else:
        relative = posixpath.normpath(normalized)
        if relative.startswith("../") or relative == "..":
            raise CoverageError(f"source path {path!r} climbs out of the repo")
    if relative.startswith("src/target/"):
        raise CoverageError(f"source path {path!r} is a build output (generated into the target dir); decide whether the report counts it, under which module, in tools/lib/coverage.py")
    return relative


def merge(inputs: list[tuple[str, str]], repo_root: str, dropped_roots: list[str]) -> dict[str, FileRecord]:
    """The report's records, by repo-relative path, from lcov texts named by their source: third-party and excluded files dropped, and a file several inputs cover (each C# test app reports every engine assembly it loads) summed."""
    merged: dict[str, FileRecord] = {}
    for source, text in inputs:
        for path, record in parse_lcov(text, source).items():
            relative = repo_relative(path, repo_root, dropped_roots)
            if relative is None or is_excluded(relative):
                continue
            merged.setdefault(relative, FileRecord()).add(record)
    return merged


def render_lcov(records: dict[str, FileRecord]) -> str:
    """lcov text, files and entries sorted, totals recomputed, so two runs over the same coverage write the same bytes."""
    out: list[str] = []
    for path in sorted(records):
        record = records[path]
        out.append(f"SF:{path}")
        for name, line in sorted(record.function_lines.items(), key=lambda item: (item[1], item[0])):
            out.append(f"FN:{line},{name}")
        for name in sorted(record.function_calls):
            out.append(f"FNDA:{record.function_calls[name]},{name}")
        out.append(f"FNF:{len(record.function_lines)}")
        out.append(f"FNH:{sum(1 for name in record.function_lines if record.function_calls.get(name, 0) > 0)}")
        for (line, block, branch), taken in sorted(record.branches.items(), key=lambda item: (item[0][0], item[0][1], item[0][2])):
            out.append(f"BRDA:{line},{block},{branch},{'-' if taken is None else taken}")
        if record.branches:
            out.append(f"BRF:{len(record.branches)}")
            out.append(f"BRH:{sum(1 for taken in record.branches.values() if taken)}")
        for line, hits in sorted(record.lines.items()):
            out.append(f"DA:{line},{hits}")
        out.append(f"LF:{len(record.lines)}")
        out.append(f"LH:{sum(1 for hits in record.lines.values() if hits > 0)}")
        out.append("end_of_record")
    return "\n".join(out) + "\n"


# --- summary ---


_LANGUAGES = {".rs": "rust", ".cs": "csharp"}


def language(path: str) -> str:
    language_name = _LANGUAGES.get(os.path.splitext(path)[1])
    if language_name is None:
        raise CoverageError(f"{path}: no language is known for its extension; add it to tools/lib/coverage.py _LANGUAGES")
    return language_name


def module(path: str) -> str:
    """The engine module a repo-relative path belongs to: its src/<module> dir, the repo's unit across both language halves."""
    parts = path.split("/")
    if len(parts) < 3 or parts[0] != "src":
        raise CoverageError(f"{path}: covered code outside src/<module>/; the report has no module to count it under")
    return parts[1]


def _counts(covered: int, total: int) -> dict[str, int]:
    return {"covered": covered, "total": total}


def _add_totals(totals: dict[str, dict[str, int]], record: FileRecord) -> None:
    for kind, covered, total in (
        ("lines", sum(1 for hits in record.lines.values() if hits > 0), len(record.lines)),
        ("branches", sum(1 for taken in record.branches.values() if taken), len(record.branches)),
    ):
        if total == 0:
            continue
        counts = totals.setdefault(kind, _counts(0, 0))
        counts["covered"] += covered
        counts["total"] += total


def summary(records: dict[str, FileRecord]) -> dict[str, object]:
    """The report's totals, as lines (and branches where the collector measures them) covered of total: the headline, `linux_desktop`, per language and per module per language, and apart from it `other_hosts`, each other platform's host per language, null for one nothing here can run (NATIVE_UNREACHABLE)."""
    languages: dict[str, dict[str, dict[str, int]]] = {}
    modules: dict[str, dict[str, dict[str, dict[str, int]]]] = {}
    hosts: dict[str, dict[str, dict[str, dict[str, int]] | None]] = {name: {} for name in OTHER_HOSTS}
    for prefix in NATIVE_UNREACHABLE:
        hosts[module(prefix)]["csharp"] = None
    for path in sorted(records):
        record = records[path]
        language_name = language(path)
        name = module(path)
        if name in OTHER_HOSTS:
            totals = hosts[name].get(language_name)
            if totals is None:
                totals = hosts[name][language_name] = {}
            _add_totals(totals, record)
            continue
        _add_totals(languages.setdefault(language_name, {}), record)
        _add_totals(modules.setdefault(name, {}).setdefault(language_name, {}), record)
    return {"linux_desktop": {"languages": languages, "modules": modules}, "other_hosts": hosts}


def _percent(by_language: dict[str, dict[str, dict[str, int]] | None], language_name: str, kind: str) -> str:
    """One cell: a dash where the module has no such code, and "not measured" where it has some that nothing here can run."""
    if language_name not in by_language:
        return "–"
    totals = by_language[language_name]
    if totals is None:
        return "not measured"
    counts = totals.get(kind)
    if counts is None or counts["total"] == 0:
        return "–"
    return f"{100.0 * counts['covered'] / counts['total']:.1f}% ({counts['covered']}/{counts['total']})"


def summary_markdown(totals: dict[str, object]) -> str:
    """The summary as Markdown tables, the headline's and the other platforms' hosts', for a CI job's summary page and the terminal."""
    linux = totals["linux_desktop"]
    hosts = totals["other_hosts"]
    assert isinstance(linux, dict) and isinstance(hosts, dict)

    def table(title: str, rows: list[tuple[str, dict[str, dict[str, dict[str, int]] | None]]]) -> list[str]:
        out = [f"## {title}", "", "| | Rust lines | C# lines | C# branches |", "|---|---|---|---|"]
        return [*out, *(f"| {label} | {_percent(row, 'rust', 'lines')} | {_percent(row, 'csharp', 'lines')} | {_percent(row, 'csharp', 'branches')} |" for label, row in rows)]

    modules = linux["modules"]  # pyright: ignore[reportUnknownVariableType]
    headline = [("**All**", linux["languages"]), *((f"`{name}`", modules[name]) for name in sorted(modules))]  # pyright: ignore[reportUnknownArgumentType, reportUnknownVariableType]
    apart = [(f"`{name}`", hosts[name]) for name in sorted(hosts)]  # pyright: ignore[reportUnknownArgumentType, reportUnknownVariableType]
    return "\n".join([*table("Coverage: Linux desktop", headline), "", *table("Other platforms' hosts, as far as Linux can test them", apart), "", "Rust that only the platform itself compiles isn't in these numbers at all."]) + "\n"  # pyright: ignore[reportUnknownArgumentType]


def write_report(records: dict[str, FileRecord], report_dir: str) -> dict[str, object]:
    """The merged lcov and both summaries in `report_dir`; returns the summary."""
    os.makedirs(report_dir, exist_ok=True)
    totals = summary(records)
    with open(os.path.join(report_dir, LCOV_NAME), "w", encoding="utf-8", newline="\n") as handle:
        handle.write(render_lcov(records))
    with open(os.path.join(report_dir, SUMMARY_JSON_NAME), "w", encoding="utf-8", newline="\n") as handle:
        json.dump(totals, handle, indent=2, sort_keys=True)
        handle.write("\n")
    with open(os.path.join(report_dir, SUMMARY_MD_NAME), "w", encoding="utf-8", newline="\n") as handle:
        handle.write(summary_markdown(totals))
    return totals


# --- undercount guards ---


def expected_cs_modules(projects: list[str], repo_root: str) -> list[str]:
    """The engine modules whose C# a complete native C# run must report: every non-test project of the solution that the report counts and a native test can reach."""
    expected: set[str] = set()
    for project in projects:
        relative = os.path.relpath(project, repo_root).replace("\\", "/")
        if is_excluded(relative):
            continue
        expected.add(module(relative))
    return sorted(expected)


def engine_assemblies(projects: list[str], repo_root: str) -> list[str]:
    """The names of the assemblies whose C# counts, among the solution's `projects` (every csproj is named after its assembly): what a run of an app is measured over, since its folder holds the game's own beside them, whose sources are named from the game's folder and so would pass for the repository's."""
    return sorted(os.path.splitext(os.path.basename(project))[0] for project in projects if not is_excluded(os.path.relpath(project, repo_root).replace("\\", "/")))


def unmeasured_assemblies(text: str, source: str, assemblies: list[str], projects: list[str], repo_root: str) -> list[str]:
    """Those of `assemblies`, which an app's folder holds, that its lcov text says nothing of, not even a line that never ran: coverlet leaves out one it can't instrument with no more than a warning. `projects` are the solution's, which say where an assembly's sources are."""
    reported = {posixpath.dirname(posixpath.normpath(path)) + "/" for path in parse_lcov(text, source)}
    sources = {os.path.splitext(os.path.basename(project))[0]: os.path.relpath(os.path.dirname(project), repo_root).replace("\\", "/") + "/" for project in projects}
    return [name for name in assemblies if not any(directory.startswith(sources[name]) for directory in reported)]


def check_same_lines(suites: dict[str, FileRecord], apps: dict[str, FileRecord]) -> None:
    """Refuses C# coverage in which the test suites and the apps' runs, measured by two halves of coverlet over the same assemblies, don't find the same lines in a file both report: the difference would only count as covered or uncovered by which half found it."""
    differing = [path for path in sorted(suites.keys() & apps.keys()) if suites[path].lines.keys() != apps[path].lines.keys()]
    if differing:
        first = differing[0]
        lines = sorted(suites[first].lines.keys() ^ apps[first].lines.keys())
        raise CoverageError(f"the test suites and the test projects' runs count different lines of {len(differing)} files (in {first}, line {lines[0]}, for one); give coverlet's command-line tool the settings coverlet.MTP has (tools/coverage.py)")


def check_cs_modules(records: dict[str, FileRecord], expected: list[str]) -> None:
    """Refuse a C# report missing an engine module: coverlet skips assemblies its controller had already loaded, and says nothing. Per module across the run, not per test app: an app whose skipped assembly another app reports passes."""
    reported = {module(path) for path in records if language(path) == "csharp"}
    missing = [name for name in expected if name not in reported]
    if missing:
        raise CoverageError(f"no C# coverage was reported for {', '.join(missing)}; coverlet skipped the assemblies, or no test loads them (add its C# to tools/lib/coverage.py NATIVE_UNREACHABLE if none can)")
