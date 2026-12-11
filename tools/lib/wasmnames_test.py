"""Unit tests for moving a wasm module's function names into a names map: what the map holds, that only the names section leaves the module, and the strip step's behaviour across incremental publishes."""

import os
import tempfile
import unittest

from lib import wasmnames

_HEADER = b"\0asm\x01\0\0\0"


def _section(section_id: int, body: bytes) -> bytes:
    return bytes([section_id, len(body)]) + body


def _custom(name: str, payload: bytes) -> bytes:
    return _section(0, bytes([len(name)]) + name.encode() + payload)


def _name_vector(names: dict[int, str]) -> bytes:
    entries = b"".join(bytes([index, len(name)]) + name.encode() for index, name in sorted(names.items()))
    return bytes([len(names)]) + entries


# One imported function (index 0) and two defined ones (1 and 2), as an emscripten module imports its JS functions ahead of its own.
_FUNCTION_NAMES = {0: "imported_js", 1: "Buckminster_Core_x", 2: "rust::fn<T>:with:colons"}
_TYPES = _section(1, bytes([1, 0x60, 0, 0]))
_IMPORTS = _section(2, bytes([1, 3]) + b"env" + bytes([1]) + b"f" + bytes([0, 0]))
_FUNCTIONS = _section(3, bytes([2, 0, 0]))
_CODE = _section(10, bytes([2, 2, 0, 0x0B, 2, 0, 0x0B]))
_PRODUCERS = _custom("producers", b"\x00")
_NAMES = _custom("name", bytes([0, 2, 1]) + b"m" + bytes([1]) + bytes([len(_name_vector(_FUNCTION_NAMES))]) + _name_vector(_FUNCTION_NAMES))
_MODULE = _HEADER + _TYPES + _IMPORTS + _FUNCTIONS + _PRODUCERS + _CODE + _NAMES
_STRIPPED = _HEADER + _TYPES + _IMPORTS + _FUNCTIONS + _PRODUCERS + _CODE


class Extraction(unittest.TestCase):
    def test_the_map_resolves_every_function_index(self) -> None:
        names = wasmnames.function_names(_MODULE)
        # The imported function and both defined ones: indices count imports first.
        self.assertEqual(sorted(names), [0, 1, 2])
        self.assertEqual(names, _FUNCTION_NAMES)

    def test_only_the_names_section_leaves_the_module(self) -> None:
        self.assertEqual(wasmnames.without_names(_MODULE), _STRIPPED)

    def test_a_module_without_names_has_none_and_strips_to_itself(self) -> None:
        self.assertEqual(wasmnames.function_names(_STRIPPED), {})
        self.assertEqual(wasmnames.without_names(_STRIPPED), _STRIPPED)

    def test_the_map_round_trips_names_with_colons(self) -> None:
        digest, names = wasmnames.parse(wasmnames.render(_FUNCTION_NAMES, _STRIPPED))
        self.assertEqual(names, _FUNCTION_NAMES)
        self.assertEqual(len(digest), 64)

    def test_a_non_module_is_refused(self) -> None:
        with self.assertRaises(wasmnames.NamesError):
            wasmnames.function_names(b"<html>")

    def test_a_truncated_module_is_refused(self) -> None:
        with self.assertRaises(wasmnames.NamesError):
            wasmnames.without_names(_MODULE[:-3])


class Strip(unittest.TestCase):
    def _write(self, path: str, content: bytes) -> None:
        with open(path, "wb") as handle:
            handle.write(content)

    def _read(self, path: str) -> bytes:
        with open(path, "rb") as handle:
            return handle.read()

    def test_a_linked_module_is_stripped_and_its_map_written(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            module, names = os.path.join(temp, "m.wasm"), os.path.join(temp, "m.names")
            self._write(module, _MODULE)
            wasmnames.strip(module, names)
            self.assertEqual(self._read(module), _STRIPPED)
            self.assertEqual(wasmnames.read_for(module, names), _FUNCTION_NAMES)

    def test_a_skipped_link_leaves_the_stripped_module_and_its_map_as_they_are(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            module, names = os.path.join(temp, "m.wasm"), os.path.join(temp, "m.names")
            self._write(module, _MODULE)
            wasmnames.strip(module, names)
            map_before = self._read(names)
            wasmnames.strip(module, names)
            self.assertEqual(self._read(module), _STRIPPED)
            self.assertEqual(self._read(names), map_before)

    def test_a_relink_replaces_the_previous_map(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            module, names = os.path.join(temp, "m.wasm"), os.path.join(temp, "m.names")
            self._write(module, _MODULE)
            wasmnames.strip(module, names)
            relinked = _HEADER + _TYPES + _IMPORTS + _FUNCTIONS + _CODE + _custom("name", bytes([1]) + bytes([len(_name_vector({1: "other"}))]) + _name_vector({1: "other"}))
            self._write(module, relinked)
            wasmnames.strip(module, names)
            self.assertEqual(wasmnames.read_for(module, names), {1: "other"})

    def test_a_module_that_lost_its_names_elsewhere_is_refused(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            module = os.path.join(temp, "m.wasm")
            self._write(module, _STRIPPED)
            with self.assertRaises(wasmnames.NamesError):
                wasmnames.strip(module, os.path.join(temp, "m.names"))

    def test_another_modules_map_is_refused(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            module, names = os.path.join(temp, "m.wasm"), os.path.join(temp, "m.names")
            self._write(names, wasmnames.render(_FUNCTION_NAMES, _STRIPPED + b"\0").encode())
            self._write(module, _STRIPPED)
            with self.assertRaises(wasmnames.NamesError):
                wasmnames.strip(module, names)

    def test_the_script_reports_a_refusal_as_an_msbuild_error(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            module = os.path.join(temp, "m.wasm")
            self._write(module, _STRIPPED)
            self.assertEqual(wasmnames.main(["strip", module, os.path.join(temp, "m.names")]), 1)


if __name__ == "__main__":
    unittest.main()
