"""Unit tests for the publish's checks: function names in a wasm module, its memory's maximum, a publish's identity as a web build variant, where a publish's flavour keeps the names, and the desktop native libraries it must not carry."""

import os
import re
import tempfile
import unittest

from lib import util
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


def _section(section_id: int, body: bytes) -> bytes:
    return bytes([section_id]) + _leb128(len(body)) + body


def _leb128(value: int) -> bytes:
    encoded = bytearray()
    while True:
        byte = value & 0x7F
        value >>= 7
        if value:
            encoded.append(byte | 0x80)
        else:
            encoded.append(byte)
            return bytes(encoded)


def _import(module: str, field: str, description: bytes) -> bytes:
    return bytes([len(module)]) + module.encode() + bytes([len(field)]) + field.encode() + description


# Limits of a 4 GB memory: 65536 pages, whose LEB128 takes three bytes.
_PAGES_4GB = _leb128(65536)
# One import of every other kind, ahead of the memory, as a threaded link's import section has: a function, a table (funcref, min 1, max 2), an immutable i32 global, and a tag.
_OTHER_IMPORTS = [_import("env", "f", bytes([0, 0])), _import("env", "t", bytes([1, 0x70, 1, 1, 2])), _import("env", "g", bytes([3, 0x7F, 0])), _import("env", "e", bytes([4, 0, 0]))]


def _imports(*entries: bytes) -> bytes:
    return _section(2, bytes([len(entries)]) + b"".join(entries))


class MemoryMaximum(unittest.TestCase):
    def test_a_defined_memorys_maximum_is_read(self) -> None:
        module = _HEADER + _TYPE_SECTION + _section(5, bytes([1, 1, 0x80, 0x04]) + _PAGES_4GB)
        self.assertEqual(wasmnative.read_memory_maximum(module), 4 * 1024**3)

    def test_an_imported_shared_memorys_maximum_is_read_past_imports_of_every_other_kind(self) -> None:
        module = _HEADER + _TYPE_SECTION + _imports(*_OTHER_IMPORTS, _import("env", "memory", bytes([2, 3, 0x80, 0x04]) + _PAGES_4GB))
        self.assertEqual(wasmnative.read_memory_maximum(module), 4 * 1024**3)

    def test_a_memory_without_a_maximum_reads_none(self) -> None:
        self.assertIsNone(wasmnative.read_memory_maximum(_HEADER + _section(5, bytes([1, 0, 1]))))

    def test_a_module_without_memory_raises(self) -> None:
        with self.assertRaises(ValueError):
            wasmnative.read_memory_maximum(_HEADER + _TYPE_SECTION + _imports(*_OTHER_IMPORTS))

    def test_an_unknown_import_kind_raises_rather_than_guessing(self) -> None:
        with self.assertRaises(ValueError):
            wasmnative.read_memory_maximum(_HEADER + _imports(_import("env", "x", bytes([9, 0])), _import("env", "memory", bytes([2, 1, 1]) + _PAGES_4GB)))

    def test_a_truncated_module_raises_value_error(self) -> None:
        module = _HEADER + _imports(*_OTHER_IMPORTS, _import("env", "memory", bytes([2, 3, 0x80, 0x04]) + _PAGES_4GB))
        with self.assertRaises(ValueError):
            wasmnative.read_memory_maximum(module[:-6])

    def test_a_section_whose_entries_overrun_its_declared_size_raises_value_error(self) -> None:
        # The section's size fits the file, but its one import claims a name longer than what's left.
        with self.assertRaises(ValueError):
            wasmnative.read_memory_maximum(_HEADER + _section(2, bytes([1, 3]) + b"env"))

    def test_the_caps_pinned_here_are_the_ones_wasm_link_props_sets(self) -> None:
        with open(os.path.join(util.repo_root(), "src", "WasmLink.props"), encoding="utf-8") as handle:
            defaults = re.findall(r"<EmccMaximumHeapSize Condition=\"([^\"]*)\">(\d+)</EmccMaximumHeapSize>", handle.read())
        threaded = [int(value) for condition, value in defaults if "BuckminsterWebThreads" in condition]
        others = [int(value) for condition, value in defaults if "BuckminsterWebThreads" not in condition]
        self.assertEqual((threaded, others), ([wasmnative.ENGINE_HEAP_MAXIMUM_THREADED], [wasmnative.ENGINE_HEAP_MAXIMUM]), defaults)

    def test_a_published_module_off_its_variants_cap_is_a_mismatch(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            framework = os.path.join(temp, "_framework")
            os.makedirs(framework)
            path = os.path.join(framework, "dotnet.native.abc123.wasm")
            threaded = webvariant.from_flags(["--release", "--aot", "--threads"])
            for variant, pages, mismatched in ((webvariant.DEFAULT, _PAGES_4GB, False), (webvariant.DEFAULT, _leb128(32768), True), (threaded, _leb128(32768), False), (threaded, _PAGES_4GB, True)):
                with self.subTest(variant=variant.name, mismatched=mismatched):
                    with open(path, "wb") as handle:
                        handle.write(_HEADER + _section(5, bytes([1, 1, 0x80, 0x04]) + pages))
                    self.assertEqual(wasmnative.find_heap_maximum_mismatch(temp, variant) is not None, mismatched)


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
