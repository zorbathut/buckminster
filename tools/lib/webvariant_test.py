"""Unit tests for webvariant: the refused combinations are refused with the missing flag named, and the buildable ones derive distinct names, configurations and directories."""

import os
import unittest

from lib import util
from lib import webvariant


class Refusals(unittest.TestCase):
    def test_aot_without_release_names_release(self) -> None:
        with self.assertRaisesRegex(webvariant.VariantError, "--release"):
            webvariant.from_flags(["--aot"])

    def test_threads_without_aot_names_aot(self) -> None:
        for flags in (["--threads"], ["--release", "--threads"]):
            with self.subTest(flags=flags), self.assertRaisesRegex(webvariant.VariantError, "--aot"):
                webvariant.from_flags(flags)

    def test_unknown_and_repeated_flags(self) -> None:
        with self.assertRaisesRegex(webvariant.VariantError, "--fast"):
            webvariant.from_flags(["--fast"])
        with self.assertRaisesRegex(webvariant.VariantError, "twice"):
            webvariant.from_flags(["--release", "--release"])


class Derivation(unittest.TestCase):
    _BUILDABLE: tuple[list[str], ...] = ([], ["--release"], ["--release", "--aot"], ["--threads", "--aot", "--release"])

    def test_buildable_variants_have_distinct_names_and_dirs(self) -> None:
        variants = [webvariant.from_flags(flags) for flags in self._BUILDABLE]
        self.assertEqual([variant.name for variant in variants], ["debug", "release", "release-aot", "release-aot-threads"])
        self.assertEqual(len({variant.obj_root("p") for variant in variants}), len(variants))

    def test_all_is_every_buildable_variant_default_first(self) -> None:
        self.assertEqual(list(webvariant.ALL), [webvariant.from_flags(flags) for flags in self._BUILDABLE])

    def test_default_keeps_the_sdk_layout_and_passes_no_variant(self) -> None:
        default = webvariant.from_flags([])
        self.assertTrue(default.is_default)
        self.assertEqual(default.obj_root("p"), os.path.join("p", "obj", "Debug"))
        self.assertEqual(default.msbuild_properties(), [])

    def test_threads_are_isolated_browser_only_and_need_their_archives(self) -> None:
        threaded = webvariant.from_flags(["--release", "--aot", "--threads"])
        unthreaded = webvariant.from_flags(["--release", "--aot"])
        self.assertTrue(threaded.isolated and not threaded.runs_on_node)
        self.assertFalse(unthreaded.isolated or not unthreaded.runs_on_node)
        self.assertIn("build-rust-wasm-threads-release", threaded.native_targets)
        self.assertIn("build-emdawnwebgpu-threads", threaded.export_provider_targets)
        self.assertFalse([name for name in unthreaded.native_targets + unthreaded.export_provider_targets if "threads" in name])
        self.assertIn("-p:BuckminsterWebThreads=true", threaded.msbuild_properties())
        self.assertEqual(unthreaded.configuration, "Release")



class NativeDirs(unittest.TestCase):
    def test_raw_builds_default_to_the_dirs_the_tool_builds_into(self) -> None:
        # src/WasmLink.props' defaults, which a build passing no BuckminsterWasmNativeDir uses: the default variant's archive, and the threaded one's, which is only ever release.
        root = util.repo_root()
        with open(os.path.join(root, "src", "WasmLink.props"), encoding="utf-8") as handle:
            props = handle.read()
        for variant in (webvariant.DEFAULT, webvariant.from_flags(["--release", "--aot", "--threads"])):
            with self.subTest(variant=variant.name):
                self.assertIn("$(MSBuildThisFileDirectory)" + os.path.relpath(variant.native_dir(root), os.path.join(root, "src")).replace(os.sep, "/") + "/", props)


if __name__ == "__main__":
    unittest.main()
