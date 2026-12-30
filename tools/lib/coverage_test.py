"""Unit tests for the coverage report's merge, exclusions, summary and undercount guards."""

import os
import posixpath
import unittest

from lib import coverage
from lib import util

# As the Linux build the report is of writes them, whatever the host the tests run on.
_REPO = "/home/u/buckminster"
_CARGO_HOME = "/home/u/.cargo"
_DROPPED = [_CARGO_HOME, "/rustc"]


def _record(path: str, lines: dict[int, int], branches: dict[tuple[int, str, str], int | None] | None = None) -> str:
    out = [f"SF:{path}"]
    out += [f"BRDA:{line},{block},{branch},{'-' if taken is None else taken}" for (line, block, branch), taken in (branches or {}).items()]
    out += [f"DA:{line},{hits}" for line, hits in lines.items()]
    out += ["end_of_record"]
    return "\n".join(out) + "\n"


class MergeTest(unittest.TestCase):
    def test_paths_become_repo_relative_and_the_same_file_sums_across_inputs(self) -> None:
        rust = _record(posixpath.join(_REPO, "src", "core", "rust", "lib.rs"), {1: 1, 2: 0})
        first = _record("./src/core/cs/Engine.cs", {10: 1, 11: 0}, {(10, "0", "0"): 1, (10, "0", "1"): None})
        second = _record("./src/core/cs/Engine.cs", {10: 2, 11: 3}, {(10, "0", "0"): None, (10, "0", "1"): 4})
        records = coverage.merge([("rust", rust), ("a", first), ("b", second)], _REPO, _DROPPED)
        self.assertEqual(sorted(records), ["src/core/cs/Engine.cs", "src/core/rust/lib.rs"])
        engine = records["src/core/cs/Engine.cs"]
        self.assertEqual(engine.lines, {10: 3, 11: 3})
        self.assertEqual(engine.branches, {(10, "0", "0"): 1, (10, "0", "1"): 4})

    def test_third_party_and_excluded_files_are_dropped(self) -> None:
        inputs = [
            ("registry", _record(posixpath.join(_CARGO_HOME, "registry", "src", "x", "lib.rs"), {1: 1})),
            ("std", _record("/rustc/abc/library/core/src/option.rs", {1: 1})),
            ("vendor", _record("./src/compat-godot/vendor/Vector2.cs", {1: 1})),
            ("tests", _record("./src/core/tests/cs/EngineTests.cs", {1: 1})),
            ("obj", _record("./src/core/cs/obj/Debug/net11.0/AssemblyInfo.cs", {1: 1})),
            ("tooling", _record(posixpath.join(_REPO, "src", "ffi-dump", "rust", "main.rs"), {1: 1})),
            ("split tests", _record(posixpath.join(_REPO, "src", "text", "rust", "tests.rs"), {1: 1})),
            ("browser only", _record("./src/host-web/cs/HostWeb.cs", {1: 1})),
        ]
        self.assertEqual(coverage.merge(inputs, _REPO, _DROPPED), {})

    def test_a_path_outside_the_repo_and_every_dropped_root_is_refused(self) -> None:
        with self.assertRaises(coverage.CoverageError):
            coverage.merge([("stray", _record("/home/u/elsewhere/lib.rs", {1: 1}))], _REPO, _DROPPED)

    def test_a_source_among_the_build_outputs_is_refused(self) -> None:
        with self.assertRaises(coverage.CoverageError):
            coverage.merge([("generated", _record(posixpath.join(_REPO, "src", "target", "coverage", "out", "gen.rs"), {1: 1}))], _REPO, _DROPPED)

    def test_a_relative_path_climbing_out_of_the_repo_is_refused(self) -> None:
        with self.assertRaises(coverage.CoverageError):
            coverage.merge([("stray", _record("../elsewhere/lib.rs", {1: 1}))], _REPO, _DROPPED)

    def test_an_unknown_lcov_line_is_refused(self) -> None:
        with self.assertRaises(coverage.CoverageError):
            coverage.parse_lcov("SF:src/core/cs/A.cs\nXYZ:1\nend_of_record\n", "fixture")

    def test_rendering_is_sorted_and_round_trips(self) -> None:
        text = _record("./src/ui/cs/B.cs", {2: 1, 1: 0}) + _record("./src/core/cs/A.cs", {5: 2})
        records = coverage.merge([("a", text)], _REPO, _DROPPED)
        rendered = coverage.render_lcov(records)
        self.assertLess(rendered.index("SF:src/core/cs/A.cs"), rendered.index("SF:src/ui/cs/B.cs"))
        self.assertEqual(coverage.merge([("again", rendered)], _REPO, _DROPPED), records)

    def test_functions_merge_by_name_across_both_fn_forms(self) -> None:
        first = "SF:src/core/rust/lib.rs\nFN:3,7,_RNv_f\nFNDA:1,_RNv_f\nDA:3,1\nend_of_record\n"
        second = "SF:src/core/rust/lib.rs\nFN:3,_RNv_f\nFNDA:2,_RNv_f\nDA:3,2\nend_of_record\n"
        record = coverage.merge([("a", first), ("b", second)], _REPO, _DROPPED)["src/core/rust/lib.rs"]
        self.assertEqual(record.function_lines, {"_RNv_f": 3})
        self.assertEqual(record.function_calls, {"_RNv_f": 3})


class ExclusionTest(unittest.TestCase):
    def test_every_excluded_prefix_exists(self) -> None:
        # A moved dir would otherwise silently rejoin the report.
        for prefix in coverage.EXCLUDED_PREFIXES + coverage.NATIVE_UNREACHABLE:
            with self.subTest(prefix=prefix):
                self.assertTrue(os.path.isdir(os.path.join(util.repo_root(), prefix)))


    def test_a_folder_that_counts_is_a_package_or_known_to_be_engine_code(self) -> None:
        # So a new tool or test harness under src/ can't join the report unnoticed.
        source = os.path.join(util.repo_root(), "src")
        counted = {name for name in os.listdir(source) if any(os.path.isdir(os.path.join(source, name, language)) for language in ("rust", "cs")) and not coverage.is_excluded(f"src/{name}/rust/lib.rs")}
        packages = {name for name in counted if os.path.isfile(os.path.join(source, name, "package.xml"))}
        self.assertEqual(counted - packages - set(coverage.OTHER_HOSTS), {"ffi-macros", "host-desktop", "wasm-root", "webgpu-sys"})


class SummaryTest(unittest.TestCase):
    def test_totals_per_language_and_module(self) -> None:
        text = _record("./src/core/cs/A.cs", {1: 1, 2: 0}, {(1, "0", "0"): 1, (1, "0", "1"): 0}) + _record("src/core/rust/lib.rs", {1: 0, 2: 0, 3: 1}) + _record("src/ui/cs/B.cs", {1: 1})
        totals = coverage.summary(coverage.merge([("a", text)], _REPO, _DROPPED))
        self.assertEqual(totals["linux_desktop"], {
            "languages": {"csharp": {"lines": {"covered": 2, "total": 3}, "branches": {"covered": 1, "total": 2}}, "rust": {"lines": {"covered": 1, "total": 3}}},
            "modules": {"core": {"csharp": {"lines": {"covered": 1, "total": 2}, "branches": {"covered": 1, "total": 2}}, "rust": {"lines": {"covered": 1, "total": 3}}}, "ui": {"csharp": {"lines": {"covered": 1, "total": 1}}}},
        })
        markdown = coverage.summary_markdown(totals)
        self.assertIn("`core`", markdown)
        self.assertIn("`ui`", markdown)

    def test_other_platforms_hosts_stay_out_of_the_headline(self) -> None:
        text = _record("src/core/rust/lib.rs", {1: 1}) + _record("src/host-desktop/rust/lib.rs", {1: 0}) + "".join(_record(f"src/{name}/rust/lib.rs", {1: 1, 2: 0}) for name in coverage.OTHER_HOSTS)
        totals = coverage.summary(coverage.merge([("a", text)], _REPO, _DROPPED))
        linux, hosts = totals["linux_desktop"], totals["other_hosts"]
        assert isinstance(linux, dict) and isinstance(hosts, dict)
        self.assertEqual(linux["languages"], {"rust": {"lines": {"covered": 1, "total": 2}}})
        self.assertEqual({name for name in ("core", "host-desktop", *coverage.OTHER_HOSTS) if name in linux["modules"]}, {"core", "host-desktop"})
        for name in coverage.OTHER_HOSTS:
            self.assertEqual(hosts[name]["rust"], {"lines": {"covered": 1, "total": 2}}, name)

    def test_what_nothing_here_can_run_isnt_measured_rather_than_uncovered(self) -> None:
        totals = coverage.summary(coverage.merge([("a", _record("./src/host-ios/cs/HostIos.cs", {1: 0}))], _REPO, _DROPPED))
        hosts = totals["other_hosts"]
        assert isinstance(hosts, dict)
        self.assertEqual(hosts["host-ios"], {"csharp": None})
        rows = {line.split("|")[1].strip(): line for line in coverage.summary_markdown(totals).splitlines() if line.startswith("| `")}
        self.assertIn("not measured", rows["`host-ios`"])
        self.assertNotIn("%", rows["`host-ios`"])

    def test_every_host_but_the_desktops_is_listed(self) -> None:
        hosts = {name for name in os.listdir(os.path.join(util.repo_root(), "src")) if name.startswith(("host-", "launcher-"))}
        self.assertEqual(hosts - {"host-desktop"}, set(coverage.OTHER_HOSTS))

    def test_code_outside_a_module_is_refused(self) -> None:
        with self.assertRaises(coverage.CoverageError):
            coverage.summary(coverage.merge([("a", _record("tools/x.cs", {1: 1}))], _REPO, _DROPPED))


class GuardTest(unittest.TestCase):
    def test_a_missing_engine_module_is_refused(self) -> None:
        projects = [os.path.join(_REPO, *path.split("/")) for path in ("src/core/cs/Core.csproj", "src/ui/cs/Ui.csproj", "src/host-web/cs/Web.csproj", "src/test-support/cs/S.csproj", "src/core/tests/cs/T.csproj")]
        expected = coverage.expected_cs_modules(projects, _REPO)
        self.assertEqual(expected, ["core", "ui"])
        records = coverage.merge([("a", _record("./src/core/cs/A.cs", {1: 1}))], _REPO, _DROPPED)
        with self.assertRaises(coverage.CoverageError):
            coverage.check_cs_modules(records, expected)
        coverage.check_cs_modules(records, ["core"])


class AppRunTest(unittest.TestCase):
    def test_only_engine_assemblies_are_measured(self) -> None:
        projects = [os.path.join(_REPO, *path.split("/")) for path in ("src/core/cs/Test.Core.csproj", "src/core/tests/cs/Test.Tests.Core.csproj", "src/test-support/cs/Test.Support.csproj", "src/host-ios/cs/Test.Host.Ios.csproj")]
        self.assertEqual(coverage.engine_assemblies(projects, _REPO), ["Test.Core"])

    def test_an_assembly_coverlet_left_out_is_named_and_one_that_never_ran_isnt(self) -> None:
        projects = [os.path.join(_REPO, *path.split("/")) for path in ("src/core/cs/Test.Core.csproj", "src/ui/cs/Test.Ui.csproj", "src/ui-windowing/cs/Test.Ui.Windowing.csproj")]
        text = _record("./src/core/cs/A.cs", {1: 1}) + _record("./src/ui/cs/Deep/B.cs", {1: 0})
        self.assertEqual(coverage.unmeasured_assemblies(text, "a", ["Test.Core", "Test.Ui", "Test.Ui.Windowing"], projects, _REPO), ["Test.Ui.Windowing"])

    def test_lines_only_one_of_the_two_collectors_counts_are_refused(self) -> None:
        def merged(lines: dict[int, int]) -> dict[str, coverage.FileRecord]:
            return coverage.merge([("a", _record("./src/core/cs/A.cs", lines))], _REPO, _DROPPED)
        coverage.check_same_lines(merged({1: 0, 2: 3}), merged({1: 5, 2: 0}))
        for apps in ({1: 1, 2: 1, 3: 1}, {1: 1}):
            with self.assertRaises(coverage.CoverageError) as raised:
                coverage.check_same_lines(merged({1: 1, 2: 1}), merged(apps))
            self.assertIn("src/core/cs/A.cs", str(raised.exception))


if __name__ == "__main__":
    unittest.main()
