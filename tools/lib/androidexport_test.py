"""Unit tests for an Android export's package: what a project must say first, and reading assemblies back out of a package, over a store laid out as .NET's android workload does it."""

import io
import os
import struct
import tempfile
import unittest
import zipfile

from lib import androidapp
from lib import androidexport
from lib import androidsigning
from lib import appinfo
from lib import pathleaks
from lib import provision

_KEY = androidsigning.Key("/keys/k.jks", "upload", "secret", "ab" * 32)


def _compressed(plain: bytes) -> bytes:
    return b"XAZS" + struct.pack("<II", 0, len(plain)) + provision.zstd_module().compress(plain)


def _store(assemblies: dict[str, bytes], version: int = 0x80010003) -> bytes:
    index_size = 18 * len(assemblies)
    names = b"".join(struct.pack("<I", len(name)) + name.encode() for name in assemblies)
    offset = 20 + index_size + 28 * len(assemblies) + len(names)
    descriptors = b""
    for number, data in enumerate(assemblies.values()):
        descriptors += struct.pack("<7I", number, offset, len(data), 0, 0, 0, 0)
        offset += len(data)
    # In a library's section, so not at the file's start.
    return b"\x7fELF" + bytes(60) + b"XABA" + struct.pack("<4I", version, len(assemblies), 2 * len(assemblies), index_size) + bytes(index_size) + descriptors + names + b"".join(assemblies.values())


class ReadStore(unittest.TestCase):
    def test_each_assembly_comes_back_as_it_is_stored(self) -> None:
        assemblies = {"Test.Core.dll": _compressed(b"MZ core"), "TestGame.dll": b"MZ game"}
        self.assertEqual(androidexport.read_store(_store(assemblies)), assemblies)

    def test_a_store_it_doesnt_know_is_refused(self) -> None:
        good = _store({"Test.Core.dll": b"MZ core"})
        cases = {"no store": b"\x7fELF" + bytes(100), "another version": _store({"Test.Core.dll": b"MZ core"}, version=4), "empty": _store({}), "cut short": good[:-2], "cut in its records": good[:100], "other data": _store({"Test.Core.dll": b"XALZ core"})}
        for case, data in cases.items():
            with self.subTest(case=case), self.assertRaises(RuntimeError):
                androidexport.read_store(data)


class Unpack(unittest.TestCase):
    def _unpacked(self, root: str, format: androidexport.Format, stored: dict[str, bytes], content: str = "") -> str:
        package = os.path.join(root, f"a.{format.value}")
        inner = io.BytesIO()
        with zipfile.ZipFile(inner, "w", zipfile.ZIP_DEFLATED) as archive:
            archive.writestr("deep/story.txt", content)
        with zipfile.ZipFile(package, "w") as archive:
            archive.writestr(f"{format.root}lib/arm64-v8a/libassembly-store.so", _store(stored))
            archive.writestr(f"{format.root}assets/{androidapp.CONTENT_ARCHIVE}", inner.getvalue())
        self.assertEqual(androidexport.shipped_assemblies(package, format), {name[:-len(".dll")] for name in stored})
        return androidexport.unpack(package, format, os.path.join(root, "unpacked"))

    def test_each_assembly_is_there_in_plain_form(self) -> None:
        for format in androidexport.Format:
            with self.subTest(format=format), tempfile.TemporaryDirectory() as root:
                assemblies = self._unpacked(root, format, {"Test.Core.dll": _compressed(b"MZ core"), "TestGame.dll": b"MZ game"})
                found: dict[str, bytes] = {}
                for name in os.listdir(assemblies):
                    with open(os.path.join(assemblies, name), "rb") as handle:
                        found[name] = handle.read()
                self.assertEqual(found, {"Test.Core.dll": b"MZ core", "TestGame.dll": b"MZ game"})

    def test_one_that_isnt_what_it_says_is_refused(self) -> None:
        for case, stored in {"damaged": _compressed(b"MZ core")[:-4], "of another size": _compressed(b"MZ core")[:8] + struct.pack("<I", 99) + _compressed(b"MZ core")[12:], "no assembly": _compressed(b"text")}.items():
            with self.subTest(case=case), tempfile.TemporaryDirectory() as root, self.assertRaises(RuntimeError) as raised:
                self._unpacked(root, androidexport.Format.APK, {"Test.Core.dll": stored})
            self.assertIn("Test.Core.dll", str(raised.exception))

    # What the compressed forms still show of one is luck.
    def test_a_path_of_this_machine_is_found_in_an_assembly_and_in_the_content(self) -> None:
        needles = pathleaks.Needles(roots=("/home/someone",), username=None, case_insensitive=False)
        leak = "built in /home/someone/engine " * 20
        for format in androidexport.Format:
            with self.subTest(format=format), tempfile.TemporaryDirectory() as root:
                self._unpacked(root, format, {"Test.Core.dll": _compressed(b"MZ " + leak.encode())}, content=leak)
                found = {problem.path for problem in pathleaks.scan(os.path.join(root, "unpacked"), needles, frozenset())}
                self.assertLessEqual({"assemblies/Test.Core.dll", f"{format.root}assets/content/deep/story.txt"}, found)


class WorkloadLibraries(unittest.TestCase):
    def test_only_the_ones_for_the_exports_processor_are_named(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            # As the paths come back: a runner's own can be a short form (Windows) or a link (macOS).
            root = os.path.realpath(temp)
            for runtime in ("android-arm64", "android-x64"):
                native = os.path.join(root, "packs", f"Microsoft.Android.Runtime.CoreCLR.37.{runtime}", "37.2.31", "runtimes", runtime, "native")
                os.makedirs(native)
                for name in ("libnet-android.release.so", "libthing.a"):
                    open(os.path.join(native, name), "wb").close()
            found = androidexport.workload_libraries(os.path.join(root, "dotnet"))
            self.assertEqual([os.path.relpath(path, root).split(os.sep)[1] for path in found], ["Microsoft.Android.Runtime.CoreCLR.37.android-arm64"])


class Notes(unittest.TestCase):
    def _notes(self, format: androidexport.Format, size: int) -> list[str]:
        with tempfile.TemporaryDirectory() as root:
            package = os.path.join(root, "package")
            with open(package, "wb") as handle:
                handle.truncate(size)
            return androidexport.notes(package, format, _KEY)

    def test_every_export_says_that_it_is_incomplete(self) -> None:
        for format in androidexport.Format:
            self.assertIn(androidexport.INCOMPLETE, self._notes(format, 1))

    def test_only_a_large_bundle_is_warned_of_its_size(self) -> None:
        self.assertEqual(len(self._notes(androidexport.Format.BUNDLE, 160_000_000)), len(self._notes(androidexport.Format.BUNDLE, 1)) + 1)
        self.assertEqual(self._notes(androidexport.Format.APK, 160_000_000), self._notes(androidexport.Format.APK, 1))


class Missing(unittest.TestCase):
    def test_the_orientation_and_the_certificate_may_be_left_out(self) -> None:
        self.assertEqual(androidexport.missing(appinfo.App(id="a.b", version="1", build=1, icon=appinfo.Icon("a.png", "b.png"))), [])


if __name__ == "__main__":
    unittest.main()
