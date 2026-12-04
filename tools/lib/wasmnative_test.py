"""Unit tests for the publish's function-names check over a wasm module."""

import unittest

from lib import wasmnative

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


if __name__ == "__main__":
    unittest.main()
