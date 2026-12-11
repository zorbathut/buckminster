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


class InternalsVisibleTo(unittest.TestCase):
    def test_a_grant_to_a_test_assembly_passes(self) -> None:
        files = {
            "src/core/cs/Buckminster.Core.csproj": '<InternalsVisibleTo Include="Buckminster.Tests.Core" />\n<InternalsVisibleTo Include="Buckminster.Tests" />',
            "src/host-web/cs/Properties/AssemblyInfo.cs": '[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Buckminster.Tests.Wasm")]',
        }
        self.assertEqual(conventions.internals_visible_to_violations(files), [])

    def test_a_grant_to_an_engine_assembly_is_flagged_in_either_spelling(self) -> None:
        files = {
            "src/core/cs/Buckminster.Core.csproj": '<InternalsVisibleTo Include="Buckminster.Rll" />',
            "src/rll/cs/Properties/AssemblyInfo.cs": '[assembly: InternalsVisibleTo("Buckminster.Host.Web")]',
        }
        found = conventions.internals_visible_to_violations(files)
        self.assertEqual(len(found), 2)
        self.assertIn("Buckminster.Rll", found[0])
        self.assertIn("Buckminster.Host.Web", found[1])

    def test_msbuild_files_multiline_items_and_the_assembly_attribute_item_are_flagged(self) -> None:
        files = {
            "src/Directory.Build.props": '<ItemGroup>\n  <InternalsVisibleTo\n      Include="Buckminster.Rll" />\n</ItemGroup>',
            "src/rll/cs/Buckminster.Rll.csproj": '<AssemblyAttribute Include="System.Runtime.CompilerServices.InternalsVisibleTo">\n  <_Parameter1>Buckminster.Host.Web</_Parameter1>\n</AssemblyAttribute>',
        }
        found = conventions.internals_visible_to_violations(files)
        self.assertEqual(len(found), 2)
        self.assertIn("src/Directory.Build.props:2:", found[0])
        self.assertIn("Buckminster.Host.Web", found[1])

    def test_a_grant_in_a_comment_is_ignored(self) -> None:
        files = {
            "src/core/cs/Buckminster.Core.csproj": '<!-- once: <InternalsVisibleTo Include="Buckminster.Rll" /> -->',
            "src/core/cs/Engine.cs": '// [assembly: InternalsVisibleTo("Buckminster.Rll")] would be refused',
        }
        self.assertEqual(conventions.internals_visible_to_violations(files), [])

    def test_a_lookalike_name_is_flagged(self) -> None:
        self.assertEqual(len(conventions.internals_visible_to_violations({"src/core/cs/Buckminster.Core.csproj": '<InternalsVisibleTo Include="Buckminster.TestsHelper" />'})), 1)

    def test_a_projects_grants_are_its_own(self) -> None:
        self.assertEqual(conventions.internals_visible_to_violations({"demo/usergame/Usergame.csproj": '<InternalsVisibleTo Include="Usergame.Tests" />'}), [])


class FormatModule(unittest.TestCase):
    def test_state_logging_and_engine_handles_are_flagged(self) -> None:
        for text in ["static CACHE: Mutex<u32> = Mutex::new(0);\n", "fn f() { log::warn!(\"x\"); }\n", "fn f(x: Rid<Marker>) {}\n", "use buckminster_core::demesne::Demesne;\n", "#[buckminster_object(prefix = x)]\nimpl X {}\n"]:
            found = conventions.format_module_violations({"src/format-probe/rust/lib.rs": text})
            self.assertEqual(len(found), 1, text)
            self.assertIn("src/format-probe/rust/lib.rs:", found[0])

    def test_comments_tests_and_other_modules_pass(self) -> None:
        files = {
            "src/format-probe/rust/lib.rs": "// never logs, keeps no static state\nfn decode(file: &[u8]) -> Result<(), String> { Ok(()) }\n",
            "src/format-probe/rust/tests.rs": "static FIXTURE: &[u8] = &[];\n",
            "src/text/rust/lib.rs": "static LIBRARIES: u32 = 0;\n",
        }
        self.assertEqual(conventions.format_module_violations(files), [])


class GodotUsing(unittest.TestCase):
    _PATH = "src/probe/cs/Probe.cs"

    def test_a_file_level_using_in_a_buckminster_namespace_is_flagged(self) -> None:
        for text in ["using System;\nusing Godot;\n\nnamespace Buckminster.Usergame.Probe;\n", "using Godot;\nnamespace Buckminster\n{\n}\n", "using global::Godot;\nnamespace Buckminster.Tests;\n"]:
            found = conventions.godot_using_violations({self._PATH: text})
            self.assertEqual(len(found), 1, text)
            self.assertIn(f"{self._PATH}:", found[0])

    def test_a_global_using_is_flagged_in_any_namespace(self) -> None:
        for text in ["global using Godot;\nnamespace Buckminster.Tests;\n", "global using Godot;\n", "global using global::Godot;\nnamespace Pong;\n"]:
            found = conventions.godot_using_violations({"demo/pong/Usings.cs": text})
            self.assertEqual(len(found), 1, text)
            self.assertIn("demo/pong/Usings.cs:1:", found[0])

    def test_a_using_item_in_msbuild_is_flagged(self) -> None:
        for path, text in [("demo/pong/Pong.csproj", "<Project>\n  <ItemGroup>\n    <Using Include=\"Godot\" />\n  </ItemGroup>\n</Project>\n"), ("src/probe/Probe.props", "<Project><ItemGroup><Using\n Include=\"global::Godot\"></Using></ItemGroup></Project>")]:
            found = conventions.godot_using_violations({path: text})
            self.assertEqual(len(found), 1, text)
            self.assertIn(f"{path}:", found[0])

    def test_using_items_that_alias_name_another_namespace_or_are_commented_out_pass(self) -> None:
        files = {
            "demo/a/A.csproj": "<Project><ItemGroup><Using Include=\"Godot\" Alias=\"G\" /></ItemGroup></Project>",
            "demo/b/B.csproj": "<Project><ItemGroup><Using Include=\"Godot.Collections\" /></ItemGroup></Project>",
            "demo/c/C.csproj": "<Project><!-- <Using Include=\"Godot\" /> --></Project>",
        }
        self.assertEqual(conventions.godot_using_violations(files), [])

    def test_a_using_inside_the_namespace_an_alias_or_another_namespace_passes(self) -> None:
        files = {
            "src/a/cs/Inside.cs": "using System;\n\nnamespace Buckminster.Tests.CompatGodotT;\n\nusing Godot;\n",
            "src/b/cs/Alias.cs": "using GodotColor = global::Godot.Color;\n\nnamespace Buckminster.Compat;\n",
            "demo/pong/Game.cs": "using Godot;\n\nnamespace Pong;\n",
            "src/c/cs/Lookalike.cs": "using Godot.Collections;\nusing GodotSharp;\n\nnamespace Buckminster;\n",
            "src/d/cs/Comment.cs": "// using Godot;\nnamespace Buckminster;\n",
            "src/e/cs/BuckminsterLike.cs": "using Godot;\nnamespace BuckminsterFan;\n",
        }
        self.assertEqual(conventions.godot_using_violations(files), [])


_JS_LIBRARY = "src/rll/js/library_buckminster_rll.js"


class JsLibrarySignature(unittest.TestCase):
    def test_a_function_without_a_signature_is_flagged(self) -> None:
        text = "addToLibrary({\n  probe_found__deps: ['$findCanvasEventTarget'],\n  probe_found: (selector) => !!findCanvasEventTarget(selector),\n});\n"
        self.assertEqual(len(conventions.js_library_signature_violations({_JS_LIBRARY: text})), 1)

    def test_a_declared_function_and_helpers_pass(self) -> None:
        text = "addToLibrary({\n  $ProbeHelper: {\n    install() {\n    },\n  },\n  probe_found__sig: 'ip',\n  probe_found: (selector) => !!findCanvasEventTarget(selector),\n});\n"
        self.assertEqual(conventions.js_library_signature_violations({_JS_LIBRARY: text}), [])

    def test_quoted_and_shorthand_entries_are_functions_too(self) -> None:
        text = "addToLibrary({\n  'probe_quoted': () => 0,\n  probe_shorthand(id) {\n  },\n});\n"
        self.assertEqual(len(conventions.js_library_signature_violations({_JS_LIBRARY: text})), 2)

    def test_a_library_this_check_cant_read_is_flagged_rather_than_passed(self) -> None:
        text = "addToLibrary({\n    probe_found: (selector) => 0,\n});\n"
        self.assertEqual(len(conventions.js_library_signature_violations({_JS_LIBRARY: text})), 1)

    def test_a_projects_libraries_are_checked_too(self) -> None:
        self.assertEqual(len(conventions.js_library_signature_violations({"demo/usergame/js/library_probe.js": "addToLibrary({\n  probe: () => 0,\n});\n"})), 1)

    def test_other_js_is_not_a_library(self) -> None:
        self.assertEqual(conventions.js_library_signature_violations({"src/host-web/cs/wwwroot/host.js": "addToLibrary({\n  probe: () => 0,\n});\n"}), [])


class Tree(unittest.TestCase):
    def test_the_tree_follows_every_convention(self) -> None:
        self.assertEqual(conventions.violations(util.repo_root()), [])


if __name__ == "__main__":
    unittest.main()
