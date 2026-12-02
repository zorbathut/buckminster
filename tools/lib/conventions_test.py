"""Unit tests for the source-convention rules: each rule against hand-built fixtures, plus the real tree, which must be clean."""

import unittest

from lib import conventions
from lib import util

_TEST_FILE = "src/core/tests/cs/ProbeTests.cs"


def _cs_test(body: str) -> str:
    return f"""namespace Buckminster.Tests;

public class ProbeTests
{{
    [Test]
    public void Probe_Case()
    {{
{body}
    }}
}}
"""


class EngineInitialize(unittest.TestCase):
    def test_test_code_outside_engine_scope_is_flagged(self) -> None:
        found = conventions.engine_initialize_violations({_TEST_FILE: _cs_test("        Engine.Initialize(EngineScope.ConfigTest, record => { }, modules);")})
        self.assertEqual(len(found), 1)
        self.assertIn(_TEST_FILE, found[0])

    def test_a_projects_tests_are_test_code(self) -> None:
        path = "demo/testproject/tests/Unit/ProbeTests.cs"
        found = conventions.engine_initialize_violations({path: _cs_test("        Engine.Initialize(EngineScope.ConfigTest, record => { }, modules);")})
        self.assertEqual(len(found), 1)
        self.assertIn(path, found[0])

    def test_engine_scope_and_product_code_are_exempt(self) -> None:
        files = {
            "src/test-support/cs/EngineScope.cs": "Engine.Initialize(config, SinkStrict, modules);",
            "src/host-desktop/cs/HostDesktop.cs": "Engine.Initialize(config, sink, modules);",
            "demo/testproject/Main.cs": "Engine.Initialize(config, sink, modules);",
        }
        self.assertEqual(conventions.engine_initialize_violations(files), [])


class CreateSinkRaw(unittest.TestCase):
    def test_an_unlisted_test_is_flagged(self) -> None:
        found = conventions.create_sink_raw_violations({_TEST_FILE: _cs_test("        using EngineScope scope = EngineScope.CreateSinkRaw(record => { });")}, frozenset())
        self.assertEqual(len(found), 1)
        self.assertIn("Probe_Case", found[0])

    def test_a_listed_test_passes_even_from_inside_a_lambda(self) -> None:
        body = "        Assert.Throws<InvalidOperationException>(() =>\n        {\n            EngineScope.CreateSinkRaw(record => { });\n        });"
        self.assertEqual(conventions.create_sink_raw_violations({_TEST_FILE: _cs_test(body)}, frozenset({(_TEST_FILE, "Probe_Case")})), [])

    def test_a_stale_entry_is_flagged(self) -> None:
        found = conventions.create_sink_raw_violations({_TEST_FILE: _cs_test("        using EngineScope scope = new EngineScope();")}, frozenset({(_TEST_FILE, "Probe_Case")}))
        self.assertEqual(len(found), 1)
        self.assertIn("stale", found[0])


class BareTest(unittest.TestCase):
    _RUST = "src/core/rust/probe.rs"

    def test_a_bare_test_attribute_is_flagged(self) -> None:
        found = conventions.bare_test_violations({self._RUST: "mod tests {\n    #[test]\n    fn probe() {}\n}\n"}, frozenset())
        self.assertEqual(len(found), 1)
        self.assertIn(f"{self._RUST}:2", found[0])

    def test_spelled_out_and_third_party_test_attributes_are_flagged(self) -> None:
        text = "#[core::prelude::v1::test]\nfn a() {}\n#[ignore] #[test]\nfn b() {}\n#[tokio::test]\nasync fn c() {}\n"
        self.assertEqual(len(conventions.bare_test_violations({self._RUST: text}, frozenset())), 3)

    def test_the_guarded_attribute_and_mentions_in_comments_pass(self) -> None:
        text = "// a bare #[test] would skip the guard\n#[buckminster_test_support::test]\nfn probe() {}\n"
        self.assertEqual(conventions.bare_test_violations({self._RUST: text}, frozenset()), [])

    def test_an_allowlisted_file_passes_and_a_stale_entry_is_flagged(self) -> None:
        stale = "src/core/tests/stale.rs"
        found = conventions.bare_test_violations({self._RUST: "#[test]\nfn probe() {}\n", stale: "fn helper() {}\n"}, frozenset({self._RUST, stale}))
        self.assertEqual(len(found), 1)
        self.assertIn(stale, found[0])


class Tree(unittest.TestCase):
    def test_the_tree_follows_every_convention(self) -> None:
        self.assertEqual(conventions.violations(util.repo_root()), [])


if __name__ == "__main__":
    unittest.main()
