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
        found = conventions.engine_initialize_violations({_TEST_FILE: _cs_test("        Engine.Initialize(EngineScope.ConfigTest, record => { }, modules);")}, frozenset())
        self.assertEqual(len(found), 1)
        self.assertIn(_TEST_FILE, found[0])

    def test_a_projects_tests_are_test_code(self) -> None:
        for directory in conventions.PROJECT_DIRS:
            path = f"{directory}/testproject/tests/Unit/ProbeTests.cs"
            found = conventions.engine_initialize_violations({path: _cs_test("        Engine.Initialize(EngineScope.ConfigTest, record => { }, modules);")}, frozenset())
            self.assertEqual(len(found), 1, path)
            self.assertIn(path, found[0])

    def test_engine_scope_and_product_code_are_exempt(self) -> None:
        files = {
            "src/test-support/cs/EngineScope.cs": "Engine.Initialize(config, SinkStrict, modules);",
            "src/host-desktop/cs/HostDesktop.cs": "Engine.Initialize(config, sink, modules);",
            "demo/testproject/Main.cs": "Engine.Initialize(config, sink, modules);",
        }
        self.assertEqual(conventions.engine_initialize_violations(files, frozenset()), [])

    def test_a_listed_file_passes_until_it_stops_calling_it(self) -> None:
        path = f"{conventions.TEST_PROJECTS_DIR}/testproject/tests/Shared/Engine.cs"
        self.assertEqual(conventions.engine_initialize_violations({path: "Engine.Initialize(config, sink, modules);"}, frozenset({path})), [])
        for files in ({path: _cs_test("")}, {}):
            found = conventions.engine_initialize_violations(files, frozenset({path}))
            self.assertEqual(len(found), 1)
            self.assertIn("stale", found[0])


class EngineScopeAfterEach(unittest.TestCase):
    _PROJECT = "demo/testproject/tests/Unit"

    def test_a_projects_tests_without_the_attribute_are_flagged_once(self) -> None:
        for directory in conventions.PROJECT_DIRS:
            project = f"{directory}/testproject/tests/Unit"
            found = conventions.engine_scope_after_each_violations({f"{project}/A.cs": _cs_test(""), f"{project}/Sub/B.cs": _cs_test("")}, frozenset())
            self.assertEqual(len(found), 1, project)
            self.assertIn(f"{project}:", found[0])

    def test_one_file_carrying_it_covers_the_assembly_and_no_other(self) -> None:
        for line in ("[assembly: EngineScopeAfterEachTest]", "[assembly: Buckminster.Tests.EngineScopeAfterEachTest]"):
            files = {f"{self._PROJECT}/A.cs": f"{line}\n\n{_cs_test('')}", f"{self._PROJECT}/B.cs": _cs_test("")}
            self.assertEqual(conventions.engine_scope_after_each_violations(files, frozenset()), [])
            self.assertEqual(len(conventions.engine_scope_after_each_violations(files | {"demo/testproject/tests/Other/A.cs": _cs_test("")}, frozenset())), 1)

    def test_a_commented_out_attribute_doesnt_count(self) -> None:
        self.assertEqual(len(conventions.engine_scope_after_each_violations({f"{self._PROJECT}/A.cs": "// [assembly: EngineScopeAfterEachTest]\n"}, frozenset())), 1)

    def test_an_exempt_project_passes_until_it_carries_the_attribute_or_is_gone(self) -> None:
        exempt = frozenset({self._PROJECT})
        self.assertEqual(conventions.engine_scope_after_each_violations({f"{self._PROJECT}/A.cs": _cs_test("")}, exempt), [])
        for files in ({f"{self._PROJECT}/A.cs": "[assembly: EngineScopeAfterEachTest]\n"}, {}):
            found = conventions.engine_scope_after_each_violations(files, exempt)
            self.assertEqual(len(found), 1)
            self.assertIn("stale", found[0])

    def test_engine_tests_and_a_projects_own_code_are_out_of_scope(self) -> None:
        self.assertEqual(conventions.engine_scope_after_each_violations({_TEST_FILE: _cs_test("")} | {f"{directory}/testproject/Main.cs": "" for directory in conventions.PROJECT_DIRS}, frozenset()), [])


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
        for directory in conventions.PROJECT_DIRS:
            self.assertEqual(conventions.internals_visible_to_violations({f"{directory}/testproject/Test.csproj": '<InternalsVisibleTo Include="Usergame.Tests" />'}), [], directory)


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


class ManifestDir(unittest.TestCase):
    def test_a_baked_in_crate_dir_is_refused_and_one_read_at_run_time_passes(self) -> None:
        baked = 'let tag = std::fs::read_to_string(concat!(env!("CARGO_MANIFEST_DIR"), "/pin"));\n'
        found = conventions.manifest_dir_violations({"src/probe/build.rs": "fn main() {\n" + baked + "}\n", "src/probe/rust/main.rs": baked})
        self.assertEqual([violation.split(": ", 1)[0] for violation in found], ["src/probe/build.rs:2", "src/probe/rust/main.rs:1"])
        self.assertEqual(conventions.manifest_dir_violations({"src/probe/build.rs": 'let dir = std::env::var_os("CARGO_MANIFEST_DIR");\n'}), [])


class EmccFlagQuoting(unittest.TestCase):
    def test_an_unquoted_spliced_path_is_refused_and_a_quoted_one_passes(self) -> None:
        unquoted = "<Project>\n<PropertyGroup>\n<EmccExtraLDFlags>$(EmccExtraLDFlags) -sX=1 --js-library=$(Dir)lib.js</EmccExtraLDFlags>\n</PropertyGroup>\n</Project>\n"
        found = conventions.emcc_flag_quoting_violations({"src/Probe.props": unquoted})
        self.assertEqual(len(found), 1)
        self.assertTrue(found[0].startswith("src/Probe.props:3:"), found[0])
        quoted = "<EmccExtraCFlags>$(EmccExtraCFlags) &quot;-ffile-prefix-map=$(Root.Replace('\\', '/').TrimEnd('/'))=/x&quot;</EmccExtraCFlags>\n"
        self.assertEqual(conventions.emcc_flag_quoting_violations({"src/Probe.props": unquoted.replace("--js-library=$(Dir)lib.js", "&quot;--js-library=$(Dir)lib.js&quot;"), "src/Probe.targets": quoted}), [])


class GitLsFiles(unittest.TestCase):
    def test_a_direct_call_outside_the_helper_is_refused(self) -> None:
        # Spelled in two parts, so the check doesn't find the call in this file.
        text = 'import subprocess\nlisted = subprocess.run(["git", "ls' + '-files", "-z"], cwd=".")\n'
        found = conventions.git_ls_files_violations({"tools/lib/probe.py": text})
        self.assertEqual(len(found), 1)
        self.assertTrue(found[0].startswith("tools/lib/probe.py:2:"), found[0])

    def test_the_helper_prose_and_build_pass(self) -> None:
        call = 'subprocess.run(["git", "ls' + '-files", "-z"])\n'
        self.assertEqual(conventions.git_ls_files_violations({"tools/lib/util.py": call, "tools/lib/probe.py": "# lists files as `git ls-files` would\n", "build/probe.py": call}), [])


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



_DUMP = "docs/api/probe.md"


class ConversionName(unittest.TestCase):
    def test_result_last_statics_are_flagged_in_both_languages(self) -> None:
        text = "```csharp\npublic static class Probe\n{\n    public static float LinearToSrgb(float linear);\n    public static Color ToColor(Vector4 value);\n}\n```\n```rust\npub fn srgb_to_linear(encoded: f32) -> f32;\n\nimpl Probe {\n    pub fn bytes_to_probe(\n        bytes: &[u8],\n    ) -> Probe;\n}\n```\n"
        found = conventions.conversion_name_violations({_DUMP: text}, frozenset())
        self.assertEqual([line.split("`")[1] for line in found], ["LinearToSrgb", "ToColor", "srgb_to_linear", "bytes_to_probe"])
        self.assertIn(f"{_DUMP}:4:", found[0])

    def test_result_first_statics_and_conversions_on_their_input_pass(self) -> None:
        text = "```csharp\n    public static float SrgbFromLinear(float linear);\n    public static Color ToColor(this Vector4 value);\n    public Vector4 ToVector4();\n    public static void Toggle(bool on);\n    public static int GetTotal();\n```\n```rust\npub fn linear_from_srgb(encoded: f32) -> f32;\n    pub fn to_linear(&self) -> f32;\n    pub fn into_parts(self) -> (u8, u8);\n    pub fn bytes_to_vec(\n        &mut self,\n    ) -> Vec<u8>;\npub fn set_total(value: u32);\n```\n"
        self.assertEqual(conventions.conversion_name_violations({_DUMP: text}, frozenset()), [])

    def test_nested_generics_trait_methods_qualifiers_and_acronyms_are_read(self) -> None:
        text = "```rust\npub fn bytes_to_root<'a, T: DescField<'a>>(\n    bytes: &'a [u8],\n) -> T;\npub trait Probe {\n    fn raw_to_probe(raw: u32) -> Self;\n}\npub async fn file_to_probe(path: &str);\npub fn screen_to_world(#[cfg(x)] &self, p: f32);\n```\n```csharp\n    public static Hsv RGBToHsv(Color c);\n    public static Color ToColor(ref this Vector4 v);\n    public static Color ToColor([Attr] this Vector4 v);\n    public static Color operator +(Color a, Color b);\n    public static implicit operator Color(Vector4 v);\n    public static readonly Color Black;\n    public static T ParseTo<T>(string s) where T : struct;\n```\n"
        found = conventions.conversion_name_violations({_DUMP: text}, frozenset())
        self.assertEqual([line.split("`")[1] for line in found], ["bytes_to_root", "raw_to_probe", "file_to_probe", "RGBToHsv"])

    def test_a_signature_this_check_cant_read_is_flagged_rather_than_passed(self) -> None:
        for text in ["```rust\npub fn bytes_to_probe;\n```\n", "```rust\n    default fn probe(x: u32);\n```\n"]:
            found = conventions.conversion_name_violations({_DUMP: text}, frozenset())
            self.assertEqual(len(found), 1, text)
            self.assertIn("can't read", found[0])

    def test_only_api_dumps_are_read(self) -> None:
        self.assertEqual(conventions.conversion_name_violations({"src/general/cs/Probe.cs": "    public static float LinearToSrgb(float linear)\n"}, frozenset()), [])

    def test_an_allowlisted_name_passes_and_a_stale_entry_is_flagged(self) -> None:
        text = "```rust\npub fn go_to_end(steps: u32);\n```\n"
        self.assertEqual(conventions.conversion_name_violations({_DUMP: text}, frozenset({(_DUMP, "go_to_end")})), [])
        found = conventions.conversion_name_violations({_DUMP: "```rust\n```\n"}, frozenset({(_DUMP, "go_to_end")}))
        self.assertEqual(len(found), 1)
        self.assertIn("stale", found[0])



class Tree(unittest.TestCase):
    def test_the_tree_follows_every_convention(self) -> None:
        self.assertEqual(conventions.violations(util.repo_root()), [])



class IsolatedPython(unittest.TestCase):
    # The flags are spelled in parts, so the check doesn't find them in this file.
    def test_an_isolated_launch_without_utf8_mode_is_refused(self) -> None:
        isolated = '"-' + 'I"'
        files = {
            "tools/lib/probe.py": f"subprocess.run([sys.executable, {isolated}, \"-m\", \"pip\"])\n",
            "src/Probe.props": '<Exec Command="&quot;$(BuckminsterPython)&quot; -' + 'I &quot;x.py&quot;" />\n',
        }
        found = conventions.isolated_python_violations(files)
        self.assertEqual(len(found), 2, found)
        self.assertTrue(found[0].startswith("src/Probe.props:1:"), found[0])

    def test_an_isolated_launch_in_utf8_mode_passes(self) -> None:
        isolated = '"-' + 'I"'
        files = {
            "tools/lib/probe.py": f"subprocess.run([sys.executable, \"-X\", \"utf8\", {isolated}, \"-m\", \"pip\"])\n",
            "build/probe.py": f"subprocess.run([sys.executable, \"-X\", \"utf8\", {isolated}])\n",
            "src/Probe.props": '<Exec Command="&quot;$(BuckminsterPython)&quot; -X utf8 -' + 'I &quot;x.py&quot;" />\n',
        }
        self.assertEqual(conventions.isolated_python_violations(files), [])


if __name__ == "__main__":
    unittest.main()
