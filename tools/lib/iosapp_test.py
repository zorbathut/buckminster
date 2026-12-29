"""Unit tests for an iOS Simulator app's contents: what the bundle holds and what its Info.plist says, over a stand-in for what `dotnet publish` and cargo make."""

import os
import plistlib
import tempfile
import unittest

from lib import iosapp
from lib import notices
from lib import projectgen
from lib import util

_PROJECT = """<project format="2">
    <name>My Game 2</name>
    <packages><li>stage</li></packages>
    <app><id>com.mystudio.mygame</id><version>1.2</version><build>7</build><orientation>landscape</orientation></app>
</project>
"""


def _touch(path: str) -> None:
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8") as handle:
        handle.write(os.path.basename(path))


class Assemble(unittest.TestCase):
    def test_the_bundle_holds_the_launcher_under_the_name_its_plist_gives_and_the_libraries_beside_the_assemblies(self) -> None:
        with tempfile.TemporaryDirectory() as root:
            project = os.path.join(root, "game")
            os.makedirs(project)
            with open(os.path.join(project, projectgen.PROJECT_FILE), "w", encoding="utf-8") as handle:
                handle.write(_PROJECT)
            layout = projectgen.plan(project, util.repo_root())
            app = iosapp.app_path(layout)
            for name in ("MyGame2.dll", "libcoreclr.dylib", "libbrotlienc.a"):
                _touch(os.path.join(app, "managed", name))
            native = os.path.join(root, "native")
            for name in ("libbuckminster.dylib", "libwgpu_native.dylib", notices.IOS_LAUNCHER):
                _touch(os.path.join(native, name))
            iosapp.assemble(layout, native)
            files = sorted(os.path.relpath(os.path.join(directory, name), app).replace(os.sep, "/") for directory, _, names in os.walk(app) for name in names)
            self.assertEqual(files, ["Info.plist", "MyGame2", "managed/MyGame2.dll", "managed/libbuckminster.dylib", "managed/libcoreclr.dylib", "managed/libwgpu_native.dylib"])
            with open(os.path.join(app, "Info.plist"), "rb") as handle:
                info = plistlib.load(handle)
            self.assertEqual(info["CFBundleExecutable"], "MyGame2")
            self.assertEqual(info["CFBundleDisplayName"], "My Game 2 (dev)")
            self.assertEqual(info["CFBundleIdentifier"], iosapp.bundle_id(layout))
            self.assertRegex(info["CFBundleIdentifier"], r"^[A-Za-z0-9.-]+$")
            # The game's own is its players' copy's.
            self.assertNotEqual(info["CFBundleIdentifier"], "com.mystudio.mygame")
            self.assertEqual((info["CFBundleShortVersionString"], info["CFBundleVersion"]), ("1.2", "7"))
            self.assertEqual(info["UISupportedInterfaceOrientations"], ["UIInterfaceOrientationLandscapeLeft", "UIInterfaceOrientationLandscapeRight"])


if __name__ == "__main__":
    unittest.main()
