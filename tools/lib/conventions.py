"""Source conventions `./tool.bat check` enforces, because review let them slip: C# tests call Engine.Initialize only through EngineScope or in a named suite that shares one engine, each project's test assembly carries [EngineScopeAfterEachTest], raw (unchecked) log sinks appear only in named tests whose subject is the sink, every Rust test runs under the strict log guard, engine assemblies grant InternalsVisibleTo only to tests, no file in a Buckminster.* namespace has a file-level `using Godot;`, emscripten JS library functions declare their signatures, no public static conversion is named result-last (`XToY`), every Python the tools start with -I also passes -X utf8, emcc's extra flags quote what they splice in, and Rust never bakes in its crate's dir. Each rule is a pure function over {repo-relative path: text}, so the tests in conventions_test.py can feed it fixtures."""

import html
import os
import re
import shlex

# EngineScope, the one way the engine's own tests run an engine cycle.
_ENGINE_INITIALIZE_HOME = "src/test-support/cs/EngineScope.cs"
# The other files in C# test code that may call Engine.Initialize: a suite that shares one engine, with a sink of its own.
ENGINE_INITIALIZE_ALLOWED: frozenset[str] = frozenset({"src/test-projects/usergame/tests/SharedEngine/SharedEngine.cs"})

# (file, test method) pairs allowed to call EngineScope.CreateSinkRaw: tests whose subject is the sink itself (a throwing sink, residue rejection, records drained between cycles). Entries name the enclosing member, so listing a helper would exempt all its callers; list tests only.
CREATE_SINK_RAW_ALLOWED: frozenset[tuple[str, str]] = frozenset({
    ("src/core/tests/cs/LogPipelineTests.cs", "AThrowingSinkStillGetsTheRestOfTheCallsRecords"),
    ("src/core/tests/cs/LogPipelineTests.cs", "DropReportSurvivesAThrowingSink"),
    ("src/core/tests/cs/LogPipelineTests.cs", "InitializeFailureCleansUpTheSinkRegistration"),
    ("src/core/tests/cs/LogPipelineTests.cs", "Initialize_DeliversWhatAnotherThreadLoggedBetweenCycles"),
    ("src/core/tests/cs/LogPipelineTests.cs", "ThrowingSinkSurfacesAtTheCausalCallAlone"),
})

# Files allowed a bare #[test]: the trybuild drivers (they spawn cargo and log nothing), test-support's own guard tests, which open guards by hand, and the attribute macro, whose expansion is the one sanctioned emission.
BARE_TEST_ALLOWED: frozenset[str] = frozenset({
    "src/core/tests/compile_fail.rs",
    "src/ffi-macros/tests/compile_fail.rs",
    "src/test-macros/rust/lib.rs",
    "src/test-support/rust/lib.rs",
    "src/test-support/tests/orphan.rs",
})

# The test projects of this repo's own projects that run without [EngineScopeAfterEachTest], because their tests run in parallel or share an engine.
ENGINE_SCOPE_AFTER_EACH_EXEMPT: frozenset[str] = frozenset({
    "src/test-projects/usergame/tests/NoEngine",
    "src/test-projects/usergame/tests/SharedEngine",
})

_ENGINE_SCOPE_AFTER_EACH = re.compile(r"^\[assembly:\s*(?:Buckminster\.Tests\.)?EngineScopeAfterEachTest(?:Attribute)?\]", re.M)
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
# Test assemblies, test-support harnesses included: what an engine assembly may let see its internals. Case-insensitive, as the compiler matches an InternalsVisibleTo name to an assembly's.
IVT_GRANTEE = re.compile(r"^Buckminster\.Tests(?:\.[\w.]+)?$", re.IGNORECASE)


# compat-godot's namespace Godot shares type names with Buckminster's (Color, Vector2I, Vector3I, Vector4I and Rect2I, whose two-Vector2I constructors mean (position, size) in Godot's and (min, max) in Buckminster's), and inside a Buckminster.* namespace the enclosing namespace's types win over a file-level using, so the bare names there silently mean Buckminster's. A global using reaches every file of its project, Buckminster.* ones included, so it's refused anywhere. This comment is the list's one home.
_GODOT_USING = re.compile(r"^\s*(global\s+)?using\s+(?:global::)?Godot\s*;", re.MULTILINE)
_NAMESPACE = re.compile(r"^\s*namespace\s+([\w.]+)", re.MULTILINE)
_USING_ITEM = re.compile(r"<Using\b[^>]*>", re.S)
_USING_ITEM_GODOT = re.compile(r"\bInclude\s*=\s*\"(?:global::)?Godot\"")
_USING_ITEM_ALIAS = re.compile(r"\bAlias\s*=")
_CS_COMMENTS = re.compile(r"/\*.*?\*/|//[^\n]*", re.S)


# Where the repository's own Buckminster projects sit, each a directory under one of these, relative to the repo root and '/'-separated: the demos, and the projects that exist to test the engine. The latter are under src/ without being engine code: built from outside the engine, as anyone's project is.
DEMOS_DIR = "demo"
TEST_PROJECTS_DIR = "src/test-projects"
PROJECT_DIRS = (DEMOS_DIR, TEST_PROJECTS_DIR)


def _in_project(path: str) -> bool:
    return path.startswith(tuple(f"{directory}/" for directory in PROJECT_DIRS))


# A path inside one of a project's test projects, which it captures: tests/<name> in the project.
_PROJECT_TESTS = re.compile(rf"((?:{'|'.join(map(re.escape, PROJECT_DIRS))})/[^/]+/tests/[^/]+)/")


def _is_cs_test_code(path: str) -> bool:
    parts = path.split("/")
    # Engine test projects sit at src/<module>/tests/cs; a project's at tests/<name> in the project.
    in_tests = "tests" in parts and ("cs" in parts or _in_project(path))
    return path.endswith(".cs") and (in_tests or (len(parts) > 2 and parts[1].startswith("test-support")))


def _enclosing_member(lines: list[str], index: int) -> str | None:
    for line in reversed(lines[:index + 1]):
        match = _MEMBER.match(line)
        if match:
            return match.group(1)
    return None


def engine_initialize_violations(files: dict[str, str], allowed: frozenset[str]) -> list[str]:
    violations: list[str] = []
    for path in sorted(allowed):
        if not _ENGINE_INITIALIZE.search(files.get(path, "")):
            violations.append(f"{path}: stale ENGINE_INITIALIZE_ALLOWED entry (tools/lib/conventions.py): it no longer calls Engine.Initialize")
    for path, text in sorted(files.items()):
        if not _is_cs_test_code(path) or path == _ENGINE_INITIALIZE_HOME or path in allowed:
            continue
        for number, line in enumerate(text.splitlines(), start=1):
            if _ENGINE_INITIALIZE.search(line):
                violations.append(f"{path}:{number}: Engine.Initialize in test code; run the cycle through EngineScope (src/test-support/cs/EngineScope.cs), whose strict sink fails the test on unexpected Warn/Error records, or list the file in ENGINE_INITIALIZE_ALLOWED (tools/lib/conventions.py) if its suite shares one engine")
    return violations


def engine_scope_after_each_violations(files: dict[str, str], exempt: frozenset[str]) -> list[str]:
    """This repo's own projects' test projects without [EngineScopeAfterEachTest]. The engine's test projects get it from src/Directory.Build.props, but a project's add it themselves, and without it a stray Error fails some later test, or none."""
    violations: list[str] = []
    carrying: dict[str, bool] = {}
    for path, text in sorted(files.items()):
        match = _PROJECT_TESTS.match(path)
        if match is None or not path.endswith(".cs"):
            continue
        project = match.group(1)
        carrying[project] = carrying.get(project, False) or _ENGINE_SCOPE_AFTER_EACH.search(text) is not None
    for project, carries in carrying.items():
        if not carries and project not in exempt:
            violations.append(f"{project}: no [assembly: Buckminster.Tests.EngineScopeAfterEachTest], which fails the test that logs an Error outside any engine or leaves one running; add it, or list the project in ENGINE_SCOPE_AFTER_EACH_EXEMPT (tools/lib/conventions.py) if its tests run in parallel or share an engine")
    for project in sorted(exempt):
        if carrying.get(project, True):
            violations.append(f"{project}: stale ENGINE_SCOPE_AFTER_EACH_EXEMPT entry (tools/lib/conventions.py): the project has [EngineScopeAfterEachTest], or is gone")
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
    """Engine assemblies reach each other through public binding- and host-facing APIs (Buckminster.Ffi, Buckminster.Host), never each other's internals: InternalsVisibleTo names only a Buckminster.Tests* assembly. A project's grants to its own tests are its business, so only the engine's own code in src/ is checked."""
    violations: list[str] = []
    for path, text in sorted(files.items()):
        if not path.startswith("src/") or _in_project(path) or not (path.endswith(_MSBUILD_SUFFIXES) or path.endswith(".cs")):
            continue
        code = _COMMENTS.sub(lambda comment: "\n" * comment.group(0).count("\n"), text)
        for pattern in _IVT_GRANTS:
            for match in pattern.finditer(code):
                if not IVT_GRANTEE.match(match.group(1)):
                    number = code.count("\n", 0, match.start()) + 1
                    violations.append(f"{path}:{number}: InternalsVisibleTo {match.group(1)}: engine assemblies grant internals only to Buckminster.Tests* assemblies (tests and the test-support harnesses); reach another engine assembly through its public FFI or host-facing API instead")
    return violations


def godot_using_violations(files: dict[str, str]) -> list[str]:
    """No `using Godot;` reaches code in a Buckminster.* namespace from outside it, where Godot's types would lose silently to Buckminster's same-named ones: a C# file declaring a Buckminster.* namespace has no file-level `using Godot;`, and no file or MSBuild project has a global one (`global using Godot;`, a `<Using Include="Godot"/>` item). Code using Godot's types puts its `using Godot;` inside its file-scoped namespace, where it wins, or lives outside Buckminster.*."""
    advice = "put `using Godot;` inside the file-scoped namespace, where it wins, or keep code using Godot's types outside Buckminster.* namespaces (tools/lib/conventions.py has why)"
    violations: list[str] = []
    for path, text in sorted(files.items()):
        if path.endswith(_MSBUILD_SUFFIXES):
            code = _COMMENTS.sub(lambda comment: "\n" * comment.group(0).count("\n"), text)
            for item in _USING_ITEM.finditer(code):
                if _USING_ITEM_GODOT.search(item.group(0)) and not _USING_ITEM_ALIAS.search(item.group(0)):
                    number = code.count("\n", 0, item.start()) + 1
                    violations.append(f"{path}:{number}: a global using of Godot (a <Using> item) reaches every file of the project, Buckminster.* namespaces included, where Godot's types lose silently to Buckminster's same-named ones; {advice}")
            continue
        if not path.endswith(".cs"):
            continue
        code = _CS_COMMENTS.sub(lambda comment: "\n" * comment.group(0).count("\n"), text)
        namespaces = list(_NAMESPACE.finditer(code))
        in_buckminster = any(match.group(1) == "Buckminster" or match.group(1).startswith("Buckminster.") for match in namespaces)
        for match in _GODOT_USING.finditer(code):
            number = code.count("\n", 0, match.start()) + 1
            if match.group(1) is not None:
                violations.append(f"{path}:{number}: a `global using Godot;` reaches every file of the project, Buckminster.* namespaces included, where Godot's types lose silently to Buckminster's same-named ones; {advice}")
            elif in_buckminster and match.start() < namespaces[0].start():
                violations.append(f"{path}:{number}: a file-level `using Godot;` in a Buckminster.* namespace, where Godot's types lose silently to Buckminster's same-named ones; {advice}")
    return violations


# An emscripten JS library's file name, and a function entry at addToLibrary's top level (two-space indent); `$`-prefixed helpers and `name__deps`-style settings aren't functions wasm calls.
_JS_LIBRARY = re.compile(r"(?:^|/)library_\w+\.js$")
# Plain, quoted and method-shorthand entries alike.
_JS_LIBRARY_FUNCTION = re.compile(r"^  ['\"]?([A-Za-z_]\w*)['\"]?\s*[:(]", re.M)


def js_library_signature_violations(files: dict[str, str]) -> list[str]:
    """Every function the engine's and its projects' emscripten JS libraries give wasm declares its `__sig`: emscripten reads a `p` argument unsigned only when the signature says so, and a heap past 2 GB hands an undeclared one over as a negative number (docs/wasm-toolchain.md "Pointers past 2 GB"). The signature's arity and letters aren't checked."""
    violations: list[str] = []
    for path, text in sorted(files.items()):
        if not _JS_LIBRARY.search(path):
            continue
        names = [match.group(1) for match in _JS_LIBRARY_FUNCTION.finditer(text)]
        settings = {name for name in names if "__" in name}
        functions = [name for name in names if "__" not in name]
        if not functions:
            # Nothing found means a layout this reader can't see into (another indent, say), which must not pass as clean.
            violations.append(f"{path}: no function entries found at addToLibrary's top level (two-space indent), so their signatures can't be checked (tools/lib/conventions.py)")
        for name in functions:
            if f"{name}__sig" not in settings:
                violations.append(f"{path}: {name} has no {name}__sig; declare one so emscripten reads its pointer arguments unsigned, as a heap past 2 GB needs (docs/wasm-toolchain.md \"Pointers past 2 GB\")")
    return violations


_EMCC_FLAGS = re.compile(r"<(EmccExtra(?:LD|C)Flags)>(.*?)</\1>", re.S)


def _spliced(text: str, value: str) -> str:
    """text with every MSBuild $(...) expression, nested parentheses included, replaced by value."""
    out: list[str] = []
    index = 0
    while (start := text.find("$(", index)) != -1:
        out.append(text[index:start])
        depth = 0
        end = start + 1
        while True:
            depth += {"(": 1, ")": -1}.get(text[end], 0)
            if depth == 0:
                break
            end += 1
        out.append(value)
        index = end + 1
    out.append(text[index:])
    return "".join(out)


def emcc_flag_quoting_violations(files: dict[str, str]) -> list[str]:
    """Every property spliced into emcc's extra flags (EmccExtraLDFlags, EmccExtraCFlags) is quoted, since it may be a path: the SDK writes the flags into a response file that emcc splits as a shell would (shlex), so an unquoted path splits at a space, as under C:\\Users\\John Smith. Checked by splicing each $(...) with a spaced path and splitting as emcc does."""
    violations: list[str] = []
    for path, text in sorted(files.items()):
        if not path.endswith(_MSBUILD_SUFFIXES):
            continue
        for match in _EMCC_FLAGS.finditer(text):
            name = match.group(1)
            # The property's own earlier value is flags, not a path.
            flags = html.unescape(match.group(2)).replace(f"$({name})", "")
            split = [argument for argument in shlex.split(_spliced(flags, "/John Smith/")) if argument.endswith("/John") or argument.startswith("Smith/")]
            if split:
                number = text.count("\n", 0, match.start()) + 1
                violations.append(f"{path}:{number}: {name} splices a property unquoted, which emcc splits at a space in a path ({' '.join(split)}); wrap each argument holding one in &quot; (tools/lib/conventions.py)")
    return violations


_MANIFEST_DIR_BAKED = re.compile(r"\b(?:option_)?env!\(\s*\"CARGO_MANIFEST_DIR\"")


def manifest_dir_violations(files: dict[str, str]) -> list[str]:
    """Rust reads its crate's dir from the environment when it runs (std::env::var_os("CARGO_MANIFEST_DIR"), which cargo sets for build scripts, `cargo run` and `cargo test`), never with env!, which bakes in the dir it was compiled in: after the checkout moves, cargo runs the build scripts and binaries it already built, which then look in the old place, and a shipped library would carry the build machine's path."""
    violations: list[str] = []
    for path, text in sorted(files.items()):
        if not path.endswith(".rs"):
            continue
        for match in _MANIFEST_DIR_BAKED.finditer(text):
            number = text.count("\n", 0, match.start()) + 1
            violations.append(f"{path}:{number}: env!(\"CARGO_MANIFEST_DIR\") bakes in the dir the crate was compiled in, which a moved checkout leaves behind; read std::env::var_os(\"CARGO_MANIFEST_DIR\") when it runs (tools/lib/conventions.py)")
    return violations


_FORMAT_MODULE_RUST = re.compile(r"^src/format-[^/]+/rust/.+\.rs$")
# What an engine-free export would have to name to keep state, log, or reach the engine: handles, demesnes, registries, native objects and traits, logging, and statics.
_FORMAT_MODULE_FORBIDDEN = re.compile(r"\b(?:Rid|Demesne|RootRegistry|buckminster_object|buckminster_trait|static)\b|\blog::|\blogging::")


def format_module_violations(files: dict[str, str]) -> list[str]:
    """A format module's Rust (src/format-*/rust, ARCHITECTURE "Repo layout") is engine-free, so data loading may call it with no engine running, on any thread: it names no handle, demesne, registry, native object or trait, logs nothing and keeps no static. Its tests (a tests.rs) are exempt, since they run under the test logger."""
    violations: list[str] = []
    for path, text in sorted(files.items()):
        if not _FORMAT_MODULE_RUST.match(path) or path.endswith("/tests.rs"):
            continue
        code = _CS_COMMENTS.sub(lambda comment: "\n" * comment.group(0).count("\n"), text)
        for match in _FORMAT_MODULE_FORBIDDEN.finditer(code):
            number = code.count("\n", 0, match.start()) + 1
            violations.append(f"{path}:{number}: `{match.group(0)}` in a format module, whose exports must stay engine-free (no state, no logging, no engine); return a failure as data instead (ARCHITECTURE \"Repo layout\", src/format-png-read)")
    return violations


# Public API whose name reads like a result-last conversion but isn't one (a verb phrase such as SnapToGrid), as (dump, name). Listing a real conversion here defeats the rule; rename it instead.
CONVERSION_NAME_ALLOWED: frozenset[tuple[str, str]] = frozenset()

_API_DUMP = re.compile(r"^docs/api/[^/]+\.md$")
# Every fn a dump prints, `pub` or not (a trait's methods print without it), with any qualifiers; a doc line never starts this way.
_RUST_FN = re.compile(r"^[ \t]*(?:pub(?:\([^)\n]*\))?[ \t]+)?(?:(?:const|async|unsafe|safe|extern(?:[ \t]+\"[^\"\n]*\")?)[ \t]+)*fn[ \t]+([A-Za-z_]\w*)", re.M)
_RUST_FN_ANYWHERE = re.compile(r"^(?![ \t]*//)[^\n]*\bfn[ \t]+[A-Za-z_]\w*[ \t]*[<(]", re.M)
_RUST_RESULT_LAST = re.compile(r"(?:^|_)to_[a-z0-9]")
_RUST_RECEIVER = re.compile(r"^(?:#\[[^\]]*\]\s*)*(?:&\s*(?:'\w+\s+)?(?:mut\s+)?)?(?:mut\s+)?self\b")
_CS_STATIC = re.compile(r"^[ \t]*public[ \t]+(?:\w+[ \t]+)*?static[ \t]+([^\n]*)", re.M)
_CS_RESULT_LAST = re.compile(r"To[A-Z]")
_CS_TRAILING_NAME = re.compile(r"([A-Za-z_]\w*)$")
_CS_EXTENSION = re.compile(r"^(?:\[[^\]]*\]\s*)*(?:(?:scoped|ref|in|readonly)\s+)*this\s")


def _parameters_after(text: str, at: int) -> int | None:
    """Where the parameter list opens after a name ending at `at`, past any generic parameters (whose bounds may nest brackets and hold `->`), or None when there is no such list."""
    depth = 0
    index = at
    while index < len(text):
        char = text[index]
        if char == "<":
            depth += 1
        elif char == ">" and text[index - 1] != "-":
            depth -= 1
        elif char == "(" and depth == 0:
            return index + 1
        elif char in ";{" and depth == 0:
            return None
        index += 1
    return None


def _cs_static_name(signature: str) -> tuple[str | None, str]:
    """A C# static member's name and what follows its opening parenthesis, ("", "") for one that isn't a method (a field, a property, an operator), or (None, "") for a method this reader can't name."""
    depth = 0
    for index, char in enumerate(signature):
        if char == "<":
            depth += 1
        elif char == ">":
            depth -= 1
        elif char in "{=;" and depth == 0:
            return "", ""
        elif char == "(" and depth == 0:
            head = signature[:index].rstrip()
            if re.search(r"\boperator\b", head):
                return "", ""
            if head.endswith(">"):
                level = 0
                for back in range(len(head) - 1, -1, -1):
                    if head[back] == ">":
                        level += 1
                    elif head[back] == "<":
                        level -= 1
                        if level == 0:
                            head = head[:back].rstrip()
                            break
            name = _CS_TRAILING_NAME.search(head)
            return (name.group(1), signature[index + 1:]) if name else (None, "")
    return "", ""


def conversion_name_violations(files: dict[str, str], allowed: frozenset[tuple[str, str]]) -> list[str]:
    """Public statics named result-last (`XToY`, `x_to_y`), which the naming convention refuses (CLAUDE-code-style.md "Naming"), read from the API dumps (docs/api), which list exactly the public surface and which `api --check` keeps current. A method called on a value (a C# extension, a Rust method taking self) is exempt; a signature this reader can't parse is refused rather than passed."""
    violations: list[str] = []
    found: set[tuple[str, str]] = set()
    for path, text in sorted(files.items()):
        if not _API_DUMP.match(path):
            continue
        names: list[tuple[str, int]] = []
        unreadable: list[int] = []
        rust_starts: set[int] = set()
        for match in _RUST_FN.finditer(text):
            line_start = text.rfind("\n", 0, match.start()) + 1
            rust_starts.add(line_start)
            if not _RUST_RESULT_LAST.search(match.group(1)):
                continue
            opened = _parameters_after(text, match.end())
            if opened is None:
                unreadable.append(match.start())
            elif not _RUST_RECEIVER.match(text[opened:].lstrip()):
                names.append((match.group(1), match.start()))
        for match in _RUST_FN_ANYWHERE.finditer(text):
            if match.start() not in rust_starts:
                unreadable.append(match.start())
        for match in _CS_STATIC.finditer(text):
            name, rest = _cs_static_name(match.group(1))
            if name is None:
                unreadable.append(match.start())
            elif name and _CS_RESULT_LAST.search(name) and not _CS_EXTENSION.match(rest.lstrip()):
                names.append((name, match.start()))
        for start in sorted(unreadable):
            number = text.count("\n", 0, start) + 1
            violations.append(f"{path}:{number}: a function signature the conversion-name check can't read; teach it the shape (tools/lib/conventions.py)")
        for name, start in sorted(names, key=lambda item: item[1]):
            if (path, name) in allowed:
                found.add((path, name))
                continue
            number = text.count("\n", 0, start) + 1
            violations.append(f"{path}:{number}: `{name}` names a static conversion result-last; name it result-first (`YFromX`, `y_from_x`), or make it an extension method `x.ToY()`; if it isn't a conversion, list it in CONVERSION_NAME_ALLOWED (CLAUDE-code-style.md \"Naming\", tools/lib/conventions.py)")
    for path, name in sorted(allowed - found):
        violations.append(f"{path}: `{name}` is in CONVERSION_NAME_ALLOWED but no longer in the dump; remove the stale entry (tools/lib/conventions.py)")
    return violations


_GIT_LS_FILES = re.compile(r"[\"']ls-files[\"']")
_GIT_LS_FILES_HOME = "tools/lib/util.py"


def git_ls_files_violations(files: dict[str, str]) -> list[str]:
    """The tools list git's files only through util.git_ls_files, which keeps paths with spaces or non-ASCII names whole on every platform; a direct `git ls-files` splits or garbles them."""
    violations: list[str] = []
    for path, text in sorted(files.items()):
        if not (path.startswith("tools/") and path.endswith(".py")) or path == _GIT_LS_FILES_HOME:
            continue
        for match in _GIT_LS_FILES.finditer(text):
            number = text.count("\n", 0, match.start()) + 1
            violations.append(f"{path}:{number}: runs `git ls-files` directly; list files through util.git_ls_files, which reads its output NUL-separated and as UTF-8 ({_GIT_LS_FILES_HOME})")
    return violations


# A Python started with -I, which ignores PYTHONUTF8: in a tool's argv list, or after MSBuild's $(BuckminsterPython).
_ISOLATED_PYTHON = re.compile(r"[\"']-I[\"']|\$\(BuckminsterPython\)&quot;\s+(?:-X\s+utf8\s+)?-I\b")
_UTF8_FLAG = re.compile(r"[\"']-X[\"'],\s*[\"']utf8[\"']|-X\s+utf8")


def isolated_python_violations(files: dict[str, str]) -> list[str]:
    """Every Python the tools start with -I also passes -X utf8, since -I ignores the PYTHONUTF8 the bootstrap sets (ARCHITECTURE.md "Build tooling")."""
    violations: list[str] = []
    for path, text in sorted(files.items()):
        if not (path.endswith(".py") or path.endswith(_MSBUILD_SUFFIXES)):
            continue
        for number, line in enumerate(text.splitlines(), start=1):
            if _ISOLATED_PYTHON.search(line) and not _UTF8_FLAG.search(line):
                violations.append(f"{path}:{number}: starts a Python with -I but not -X utf8; -I ignores PYTHONUTF8, so pass -X utf8 too (ARCHITECTURE.md \"Build tooling\")")
    return violations


# The engine, and the engine's own projects, whose tests ride the same harness rules.
_SOURCE_ROOTS = ("src", DEMOS_DIR)


def _read_sources(root: str) -> dict[str, str]:
    files: dict[str, str] = {}
    for source_root in _SOURCE_ROOTS:
        for directory, subdirectories, names in os.walk(os.path.join(root, source_root)):
            subdirectories[:] = sorted(name for name in subdirectories if name not in _SKIPPED_DIRS)
            for name in names:
                if name.endswith((".cs", ".rs") + _MSBUILD_SUFFIXES) or _JS_LIBRARY.search(name):
                    path = os.path.join(directory, name)
                    with open(path, encoding="utf-8") as handle:
                        files[os.path.relpath(path, root).replace(os.sep, "/")] = handle.read()
    return files


def _read_api_dumps(root: str) -> dict[str, str]:
    files: dict[str, str] = {}
    directory = os.path.join(root, "docs", "api")
    for name in sorted(os.listdir(directory)):
        if name.endswith(".md"):
            with open(os.path.join(directory, name), encoding="utf-8") as handle:
                files[f"docs/api/{name}"] = handle.read()
    return files


def _read_tools(root: str) -> dict[str, str]:
    """The tooling's Python: tools/, and build/'s remote harness."""
    files: dict[str, str] = {}
    for tree in ("tools", "build"):
        for directory, subdirectories, names in os.walk(os.path.join(root, tree)):
            subdirectories[:] = sorted(name for name in subdirectories if not name.startswith(".") and name != "__pycache__")
            for name in names:
                if name.endswith(".py"):
                    path = os.path.join(directory, name)
                    with open(path, encoding="utf-8") as handle:
                        files[os.path.relpath(path, root).replace(os.sep, "/")] = handle.read()
    return files


def violations(root: str) -> list[str]:
    files = _read_sources(root) | _read_api_dumps(root) | _read_tools(root)
    return engine_initialize_violations(files, ENGINE_INITIALIZE_ALLOWED) + engine_scope_after_each_violations(files, ENGINE_SCOPE_AFTER_EACH_EXEMPT) + create_sink_raw_violations(files, CREATE_SINK_RAW_ALLOWED) + bare_test_violations(files, BARE_TEST_ALLOWED) + internals_visible_to_violations(files) + godot_using_violations(files) + js_library_signature_violations(files) + format_module_violations(files) + conversion_name_violations(files, CONVERSION_NAME_ALLOWED) + git_ls_files_violations(files) + manifest_dir_violations(files) + emcc_flag_quoting_violations(files) + isolated_python_violations(files)
