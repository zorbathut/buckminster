"""Unit tests for the publish's checks: function names in a wasm module, a publish's identity as a web build variant, and the desktop native libraries it must not carry; and the build tree it publishes in."""

import os
import tempfile
import unittest

from lib import wasmnative
from lib import webvariant

_HEADER = b"\0asm\x01\0\0\0"
_TYPE_SECTION = bytes([1, 4, 1, 0x60, 0, 0])


def _custom_section(name: str, payload: bytes) -> bytes:
    body = bytes([len(name)]) + name.encode() + payload
    return bytes([0, len(body)]) + body


# A function-names subsection (id 1) naming function 0 "f".
_FUNCTION_NAMES = bytes([1, 4, 1, 0, 1]) + b"f"
# A module-name subsection (id 0) naming the module "m".
_MODULE_NAME = bytes([0, 2, 1]) + b"m"


class FunctionNames(unittest.TestCase):
    def test_a_module_with_function_names_passes(self) -> None:
        module = _HEADER + _TYPE_SECTION + _custom_section("producers", b"") + _custom_section("name", _MODULE_NAME + _FUNCTION_NAMES)
        self.assertIsNone(wasmnative.find_missing_function_names(module))

    def test_a_stripped_module_fails(self) -> None:
        self.assertIsNotNone(wasmnative.find_missing_function_names(_HEADER + _TYPE_SECTION))

    def test_a_names_section_with_only_a_module_name_fails(self) -> None:
        self.assertIsNotNone(wasmnative.find_missing_function_names(_HEADER + _custom_section("name", _MODULE_NAME)))

    def test_a_multi_byte_section_size_is_skipped_whole(self) -> None:
        module = _HEADER + bytes([1, 0x81, 0x01]) + bytes(129) + _custom_section("name", _FUNCTION_NAMES)
        self.assertIsNone(wasmnative.find_missing_function_names(module))

    def test_a_non_wasm_file_fails(self) -> None:
        self.assertIsNotNone(wasmnative.find_missing_function_names(b"<html>"))

    def test_a_truncated_module_fails_rather_than_raising(self) -> None:
        module = _HEADER + _custom_section("name", _FUNCTION_NAMES)
        self.assertIsNotNone(wasmnative.find_missing_function_names(module[:-3]))


def _publish_tree(root: str, threaded: bool, aot: bool) -> str:
    """A minimal served tree: the fingerprinted loader beside the runtime's other scripts (which must not be mistaken for it), and the native module."""
    framework = os.path.join(root, "_framework")
    os.makedirs(framework)
    for name, text in (("dotnet.abc123.js", b"loader " + (b"This build of dotnet is multi-threaded" if threaded else b"")), ("dotnet.native.def456.js", b"native"), ("dotnet.runtime.ghi789.js", b"runtime")):
        with open(os.path.join(framework, name), "wb") as handle:
            handle.write(text)
    with open(os.path.join(framework, "dotnet.native.jkl012.wasm"), "wb") as handle:
        # An interpreted module still names native-to-interp stubs after managed callbacks, which must not read as AOT.
        handle.write(_HEADER + b"\0wasm_native_to_interp_Buckminster_Core_Buckminster_Engine_Initialize_x\0" + (b"\0Buckminster_Core_Buckminster_Engine_Initialize_Buckminster_EngineConfig\0" if aot else b""))
    return root


class VariantIdentity(unittest.TestCase):
    def test_each_variant_matches_its_own_publish_and_no_other(self) -> None:
        variants = [webvariant.from_flags(flags) for flags in ([], ["--release", "--aot"], ["--release", "--aot", "--threads"])]
        with tempfile.TemporaryDirectory() as temp:
            for index, published in enumerate(variants):
                tree = _publish_tree(os.path.join(temp, str(index)), published.threads, published.aot)
                for asked in variants:
                    with self.subTest(published=published.name, asked=asked.name):
                        mismatches = wasmnative.find_variant_mismatches(tree, asked)
                        self.assertEqual(mismatches == [], asked == published, mismatches)

    def test_a_drifted_layout_is_a_mismatch_not_a_pass(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            os.makedirs(os.path.join(temp, "_framework"))
            self.assertTrue(wasmnative.find_variant_mismatches(temp, webvariant.DEFAULT))


class PublishLane(unittest.TestCase):
    def test_same_named_executables_get_different_lanes(self) -> None:
        # Every game's web executable is a Web.csproj, and two of them publishing at once must not share a library's build.
        first = wasmnative.publish_lane(os.path.join("games", "one", "Web.csproj"), webvariant.DEFAULT)
        second = wasmnative.publish_lane(os.path.join("games", "two", "Web.csproj"), webvariant.DEFAULT)
        self.assertNotEqual(first, second)

    def test_each_variant_of_one_executable_gets_its_own_lane(self) -> None:
        variants = [webvariant.DEFAULT, webvariant.WebVariant(release=True, aot=True, threads=False), webvariant.WebVariant(release=True, aot=True, threads=True)]
        lanes = {wasmnative.publish_lane(os.path.join("p", "Web.csproj"), variant) for variant in variants}
        self.assertEqual(len(lanes), len(variants))

    def test_the_obj_root_is_where_the_lane_properties_put_the_executables_intermediates(self) -> None:
        # The m2n check reads publish_obj_root; MSBuild writes where the -p argument says, relative to the project's dir.
        csproj = os.path.join("p", "Web.csproj")
        prefix = "-p:BaseIntermediateOutputPath="
        argument = next(argument for argument in wasmnative.publish_lane_properties(csproj, webvariant.DEFAULT) if argument.startswith(prefix))
        self.assertEqual(os.path.normpath(os.path.join("p", argument[len(prefix):])), wasmnative.publish_obj_root(csproj, webvariant.DEFAULT))


class DesktopNatives(unittest.TestCase):
    def test_each_platforms_desktop_libraries_are_found_and_nothing_else(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            os.makedirs(os.path.join(temp, "wwwroot", "_framework"))
            natives = ["libbuckminster.so", "buckminster.dll", "libwgpu_native.so", "wgpu_native.dll", "libbuckminster.dylib"]
            others = ["dotnet.native.wasm", "buckminster.a", "Buckminster.Core.dll"]
            for name in natives:
                open(os.path.join(temp, name), "wb").close()
            for name in others:
                open(os.path.join(temp, "wwwroot", "_framework", name), "wb").close()
            self.assertEqual(sorted(os.path.basename(path) for path in wasmnative.find_desktop_natives(temp)), sorted(natives))


if __name__ == "__main__":
    unittest.main()
