"""Unit tests for the system libraries a Linux export links against (lib/linuxlibraries.py): what their installs make of the packages' files."""

import os
import re
import tempfile
import unittest

from lib import linuxlibraries
from lib import provision
from lib.arch import Arch


@unittest.skipUnless(os.name == "posix", "the installs, made on Linux only, hold symbolic links")
class Installs(unittest.TestCase):
    def _install(self, artifact: provision.Artifact, arch: Arch) -> str:
        """`artifact` for `arch` as provisioning leaves it, each file its own name."""
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        asset = artifact.assets["linux", arch]
        assert isinstance(asset, provision.Asset) and asset.finish is not None
        for file in asset.keep:
            path = os.path.join(directory.name, *file.split("/"))
            os.makedirs(os.path.dirname(path), exist_ok=True)
            with open(path, "w", encoding="utf-8") as handle:
                handle.write(os.path.basename(file))
        asset.finish(directory.name)
        self.assertTrue(os.path.isfile(os.path.join(directory.name, asset.probe)))
        return directory.name

    def test_every_name_a_link_asks_glibc_for_leads_to_its_library(self) -> None:
        for arch, loader in ((Arch.X64, "lib64/ld-linux-x86-64.so.2"), (Arch.ARM64, "lib/ld-linux-aarch64.so.1")):
            (machine,) = os.listdir(install := self._install(linuxlibraries.SYSROOT, arch))
            root = os.path.join(install, machine, "sysroot")
            for name, file in {loader: "ld-2.28.so", "lib64/libc.so.6": "libc-2.28.so", "lib64/libm.so.6": "libm-2.28.so", "usr/lib64/libpthread.so": "libpthread-2.28.so", "usr/lib64/libdl.so": "libdl-2.28.so", "usr/lib64/libc.so": "libc.so"}.items():
                with open(os.path.join(root, name), encoding="utf-8") as handle:
                    self.assertEqual(handle.read(), file, f"{arch}: {name}")

    def test_pkg_config_is_told_of_libudev_wherever_the_install_lies(self) -> None:
        for arch in Arch:
            install = self._install(linuxlibraries.UDEV, arch)
            with open(os.path.join(install, "lib", "pkgconfig", "libudev.pc"), encoding="utf-8") as handle:
                description = handle.read()
            self.assertNotIn(install, description)
            self.assertIn("-L${libdir} -ludev", description)
            self.assertTrue(os.path.isfile(os.path.join(install, "lib", "libudev.so")))


class Pins(unittest.TestCase):
    def test_the_glibc_linked_against_is_the_minimum(self) -> None:
        for asset in linuxlibraries.SYSROOT.assets.values():
            assert isinstance(asset, provision.Asset)
            found = re.search(r"/sysroot_linux-\w+-(\d+)\.(\d+)-", asset.url)
            assert found is not None
            self.assertEqual((int(found.group(1)), int(found.group(2))), linuxlibraries.GLIBC)

    def test_every_package_has_a_checksum(self) -> None:
        for artifact in (linuxlibraries.SYSROOT, linuxlibraries.UDEV):
            assert artifact.sha256 is not None
            for asset in artifact.assets.values():
                assert isinstance(asset, provision.Asset)
                self.assertRegex(artifact.sha256(asset.url), r"^[0-9a-f]{64}$")

    def test_the_docs_name_the_minimum(self) -> None:
        with open(os.path.join(os.path.dirname(__file__), "..", "..", "docs", "supported-versions.md"), encoding="utf-8") as handle:
            self.assertIn(f"The minimum: glibc {linuxlibraries.GLIBC[0]}.{linuxlibraries.GLIBC[1]} ", handle.read())


if __name__ == "__main__":
    unittest.main()
