"""Unit tests for the publish's checks: function names in a wasm module, a publish's identity as a web build variant, where a publish's flavour keeps the names, and the desktop native libraries it must not carry."""

import os
import tempfile
import unittest

from lib import wasmnames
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
                        mismatches = wasmnative.find_variant_mismatches(tree, asked, None)
                        self.assertEqual(mismatches == [], asked == published, mismatches)

    def test_a_drifted_layout_is_a_mismatch_not_a_pass(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            os.makedirs(os.path.join(temp, "_framework"))
            self.assertTrue(wasmnative.find_variant_mismatches(temp, webvariant.DEFAULT, None))


class NamesByFlavour(unittest.TestCase):
    """The names check a publish runs on its served module, for a flavour that keeps the names in it (names map None) and for one that moves them into a names map."""

    _NAMED = _HEADER + _TYPE_SECTION + _custom_section("name", _FUNCTION_NAMES)
    _STRIPPED = _HEADER + _TYPE_SECTION

    def _module(self, temp: str, content: bytes) -> str:
        path = os.path.join(temp, "dotnet.native.abc.wasm")
        with open(path, "wb") as handle:
            handle.write(content)
        return path

    def _map(self, temp: str, names: dict[int, str], module: bytes) -> str:
        path = os.path.join(temp, "dotnet.native.names")
        with open(path, "w", encoding="utf-8") as handle:
            handle.write(wasmnames.render(names, module))
        return path

    def test_a_kept_names_publish_passes_with_names_and_fails_without(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            self.assertIsNone(wasmnative.find_names_problem(self._module(temp, self._NAMED), None))
            self.assertIsNotNone(wasmnative.find_names_problem(self._module(temp, self._STRIPPED), None))

    def test_a_stripped_export_passes_with_its_own_map(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            module = self._module(temp, self._STRIPPED)
            self.assertIsNone(wasmnative.find_names_problem(module, self._map(temp, {0: "f"}, self._STRIPPED)))

    def test_a_stripping_publish_whose_module_kept_its_names_fails(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            module = self._module(temp, self._NAMED)
            self.assertIsNotNone(wasmnative.find_names_problem(module, self._map(temp, {0: "f"}, self._NAMED)))

    def test_a_stripped_module_with_another_modules_map_or_none_fails(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            module = self._module(temp, self._STRIPPED)
            self.assertIsNotNone(wasmnative.find_names_problem(module, self._map(temp, {0: "f"}, self._NAMED)))
            self.assertIsNotNone(wasmnative.find_names_problem(module, os.path.join(temp, "missing.names")))

    def test_the_aot_identity_is_read_from_the_map_of_a_stripped_module(self) -> None:
        aot = webvariant.WebVariant(release=True, aot=True, threads=False)
        with tempfile.TemporaryDirectory() as temp:
            tree = _publish_tree(os.path.join(temp, "tree"), threaded=False, aot=False)
            names = self._map(temp, {0: "Buckminster_Core_Buckminster_Engine_Initialize_Buckminster_EngineConfig"}, b"")
            self.assertEqual(wasmnative.find_variant_mismatches(tree, aot, names), [])
            self.assertTrue(wasmnative.find_variant_mismatches(tree, aot, None))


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
