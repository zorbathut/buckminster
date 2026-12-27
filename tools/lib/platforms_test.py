"""Unit tests pinning the desktop platform table to the other places that name the engine's native library."""

import os
import re
import unittest
import xml.etree.ElementTree as ElementTree

from lib import platforms
from lib import util
from lib import wasmnative


class Library(unittest.TestCase):
    def test_each_platforms_library_is_what_native_libraries_props_ships(self) -> None:
        root = ElementTree.parse(os.path.join(util.repo_root(), "src", "NativeDesktop.props")).getroot()
        shipped = {(element.text or "").removeprefix("$(BuckminsterNativeDir)") for element in root.iter("BuckminsterNativeLibrary")}
        # macOS builds its library, which nothing exports yet: the mac target isn't a platform of the table.
        self.assertEqual(shipped, {platform.library for platform in platforms.PLATFORMS} | {"libbuckminster.dylib"})
        beside = {(element.text or "").removeprefix("$(BuckminsterNativeDir)") for element in root.iter("BuckminsterWgpuNativeLibrary")}
        self.assertEqual(beside, {platform.wgpu_native for platform in platforms.PLATFORMS} | {"libwgpu_native.dylib"})

    def test_each_platforms_library_is_one_a_wasm_publish_keeps_out(self) -> None:
        for platform in platforms.PLATFORMS:
            with self.subTest(platform=platform.name):
                self.assertIsNotNone(wasmnative.DESKTOP_NATIVE.match(platform.library))

    def test_names_and_rids_are_distinct(self) -> None:
        self.assertEqual(len({platform.name for platform in platforms.PLATFORMS}), len(platforms.PLATFORMS))
        self.assertEqual(len({platform.rid for platform in platforms.PLATFORMS}), len(platforms.PLATFORMS))
        self.assertTrue(all(re.fullmatch(r"[a-z0-9-]+", platform.name) for platform in platforms.PLATFORMS))


if __name__ == "__main__":
    unittest.main()
