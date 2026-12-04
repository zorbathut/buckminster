"""Source conventions `./tool.bat check` enforces, because review let them slip: C# tests call Engine.Initialize only through EngineScope, raw (unchecked) log sinks appear only in named tests whose subject is the sink, every Rust test runs under the strict log guard, and engine assemblies grant InternalsVisibleTo only to tests. Each rule is a pure function over {repo-relative path: text}, so the tests in conventions_test.py can feed it fixtures."""

import os
import re

# The one file in C# test code that may call Engine.Initialize: EngineScope is the only way tests run an engine cycle.
_ENGINE_INITIALIZE_HOME = "src/test-support/cs/EngineScope.cs"

# (file, test method) pairs allowed to call EngineScope.CreateSinkRaw: tests whose subject is the sink itself (a throwing sink, residue rejection, records drained between cycles). Entries name the enclosing member, so listing a helper would exempt all its callers; list tests only.
CREATE_SINK_RAW_ALLOWED: frozenset[tuple[str, str]] = frozenset({
    ("src/core/tests/cs/LogPipelineTests.cs", "DisposeDeliversTheStrandedTail"),
    ("src/core/tests/cs/LogPipelineTests.cs", "DropReportSurvivesAThrowingSink"),
    ("src/core/tests/cs/LogPipelineTests.cs", "InitializeFailureCleansUpTheSinkRegistration"),
    ("src/core/tests/cs/LogPipelineTests.cs", "TailRedeliversAheadOfFreshRecords"),
    ("src/core/tests/cs/LogPipelineTests.cs", "ThrowingSinkSurfacesAtTheCausalCallAndTheTailRedelivers"),
})

# Files allowed a bare #[test]: the trybuild drivers (they spawn cargo and log nothing), test-support's own guard tests, which open guards by hand, and the attribute macro, whose expansion is the one sanctioned emission.
BARE_TEST_ALLOWED: frozenset[str] = frozenset({
    "src/core/tests/compile_fail.rs",
    "src/ffi-macros/tests/compile_fail.rs",
    "src/test-macros/rust/lib.rs",
    "src/test-support/rust/lib.rs",
    "src/test-support/tests/orphan.rs",
})

_ENGINE_INITIALIZE = re.compile(r"\bEngine\.Initialize\(")
_CREATE_SINK_RAW = re.compile(r"\bCreateSinkRaw\(")
# Any attribute whose path ends in `test` (#[test], #[core::prelude::v1::test], #[tokio::test]) on a code line, except the guarded one.
_TEST_ATTRIBUTE = re.compile(r"#\[\s*(?:::)?(?:[A-Za-z_]\w*::)*test\s*\]")
_GUARDED_TEST = "buckminster_test_support::test"
# A member declaration at class-body indent in a file-scoped-namespace test file; lambda bodies and nested blocks sit deeper.
_MEMBER = re.compile(r"^    (?:public|private|internal|protected)\b[^=;]*?\b(\w+)\s*\(")
_SKIPPED_DIRS = {"bin", "obj", "target", ".buckminster"}
# Every spelling of a grant: the MSBuild item, the generic AssemblyAttribute item, and the attribute in source. Matched over whole files, so a grant split across lines still counts.
_IVT_GRANTS = (
    re.compile(r"<InternalsVisibleTo\s+Include\s*=\s*\"([^\"]*)\""),
    re.compile(r"<AssemblyAttribute\s+Include\s*=\s*\"System\.Runtime\.CompilerServices\.InternalsVisibleTo(?:Attribute)?\"\s*>\s*<_Parameter1>\s*([^<\s]*)\s*</_Parameter1>"),
    re.compile(r"InternalsVisibleTo(?:Attribute)?\(\s*\"([^\"]*)\""),
)
# Comments, blanked so a grant mentioned in prose doesn't count; newlines survive, so line numbers stay true.
_COMMENTS = re.compile(r"<!--.*?-->|//[^\n]*", re.S)
_MSBUILD_SUFFIXES = (".csproj", ".props", ".targets")
# Test assemblies, test-support harnesses included: what an engine assembly may let see its internals.
_IVT_GRANTEE = re.compile(r"^Buckminster\.Tests(?:\.[\w.]+)?$")


def _is_cs_test_code(path: str) -> bool:
    parts = path.split("/")
    # Engine test projects sit at src/<module>/tests/cs; a project's at demo/<project>/tests/<name>.
    in_tests = "tests" in parts and ("cs" in parts or parts[0] == "demo")
    return path.endswith(".cs") and (in_tests or (len(parts) > 2 and parts[1].startswith("test-support")))


def _enclosing_member(lines: list[str], index: int) -> str | None:
    for line in reversed(lines[:index + 1]):
        match = _MEMBER.match(line)
        if match:
            return match.group(1)
    return None


def engine_initialize_violations(files: dict[str, str]) -> list[str]:
    violations: list[str] = []
    for path, text in sorted(files.items()):
        if not _is_cs_test_code(path) or path == _ENGINE_INITIALIZE_HOME:
            continue
        for number, line in enumerate(text.splitlines(), start=1):
            if _ENGINE_INITIALIZE.search(line):
                violations.append(f"{path}:{number}: Engine.Initialize in test code; run the cycle through EngineScope (src/test-support/cs/EngineScope.cs), whose strict sink fails the test on unexpected Warn/Error records")
    return violations


def create_sink_raw_violations(files: dict[str, str], allowed: frozenset[tuple[str, str]]) -> list[str]:
    violations: list[str] = []
    seen: set[tuple[str, str]] = set()
    for path, text in sorted(files.items()):
        if not _is_cs_test_code(path) or path == _ENGINE_INITIALIZE_HOME:
            continue
        lines = text.splitlines()
        for index, line in enumerate(lines):
            if not _CREATE_SINK_RAW.search(line):
                continue
            member = _enclosing_member(lines, index)
            if member is None:
                violations.append(f"{path}:{index + 1}: CreateSinkRaw outside any recognizable member; the allowlist names test methods (tools/lib/conventions.py)")
                continue
            seen.add((path, member))
            if (path, member) not in allowed:
                violations.append(f"{path}:{index + 1}: CreateSinkRaw in {member}, which is not in CREATE_SINK_RAW_ALLOWED (tools/lib/conventions.py); use new EngineScope(observe: ...) plus scope.Expect unless the test's subject is the sink itself")
    for path, member in sorted(allowed - seen):
        violations.append(f"{path}: stale CREATE_SINK_RAW_ALLOWED entry {member} (tools/lib/conventions.py): it no longer calls CreateSinkRaw")
    return violations


def bare_test_violations(files: dict[str, str], allowed: frozenset[str]) -> list[str]:
    violations: list[str] = []
    seen: set[str] = set()
    for path, text in sorted(files.items()):
        if not path.endswith(".rs"):
            continue
        for number, line in enumerate(text.splitlines(), start=1):
            code = line.split("//", 1)[0]
            if not any(_GUARDED_TEST not in match.group(0) for match in _TEST_ATTRIBUTE.finditer(code)):
                continue
            seen.add(path)
            if path not in allowed:
                violations.append(f"{path}:{number}: bare #[test]; use #[buckminster_test_support::test], whose log guard fails the test on unexpected Warn/Error records")
    for path in sorted(allowed - seen):
        violations.append(f"{path}: stale BARE_TEST_ALLOWED entry (tools/lib/conventions.py): it has no bare #[test]")
    return violations


def internals_visible_to_violations(files: dict[str, str]) -> list[str]:
    """Engine assemblies reach each other through public binding- and host-facing APIs (Buckminster.Ffi, Buckminster.Hosting), never each other's internals: InternalsVisibleTo names only a Buckminster.Tests* assembly. A project's grants to its own tests are its business, so only src/ is checked."""
    violations: list[str] = []
    for path, text in sorted(files.items()):
        if not path.startswith("src/") or not (path.endswith(_MSBUILD_SUFFIXES) or path.endswith(".cs")):
            continue
        code = _COMMENTS.sub(lambda comment: "\n" * comment.group(0).count("\n"), text)
        for pattern in _IVT_GRANTS:
            for match in pattern.finditer(code):
                if not _IVT_GRANTEE.match(match.group(1)):
                    number = code.count("\n", 0, match.start()) + 1
                    violations.append(f"{path}:{number}: InternalsVisibleTo {match.group(1)}: engine assemblies grant internals only to Buckminster.Tests* assemblies (tests and the test-support harnesses); reach another engine assembly through its public FFI or host-facing API instead")
    return violations


# The engine, and the engine's own projects, whose tests ride the same harness rules.
_SOURCE_ROOTS = ("src", "demo")


def _read_sources(root: str) -> dict[str, str]:
    files: dict[str, str] = {}
    for source_root in _SOURCE_ROOTS:
        for directory, subdirectories, names in os.walk(os.path.join(root, source_root)):
            subdirectories[:] = sorted(name for name in subdirectories if name not in _SKIPPED_DIRS)
            for name in names:
                if name.endswith((".cs", ".rs") + _MSBUILD_SUFFIXES):
                    path = os.path.join(directory, name)
                    with open(path, encoding="utf-8") as handle:
                        files[os.path.relpath(path, root).replace(os.sep, "/")] = handle.read()
    return files


def violations(root: str) -> list[str]:
    files = _read_sources(root)
    return engine_initialize_violations(files) + create_sink_raw_violations(files, CREATE_SINK_RAW_ALLOWED) + bare_test_violations(files, BARE_TEST_ALLOWED) + internals_visible_to_violations(files)
