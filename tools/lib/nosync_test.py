"""Unit tests for the browsers' no-sync shim: its source compiles clean, it builds once per source, preloaded it answers the syncs a process makes, and the drivers' preload and its check."""

import os
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

from lib import nosync
from lib import provision
from lib import toolchains

# What each call answers: -1 from the kernel for a bad file descriptor, 0 from the shim, which never asks it.
_PROBE = "import ctypes; c = ctypes.CDLL(None); print(c.fsync(-1), c.fdatasync(-1), c.syncfs(-1), c.sync_file_range(-1, ctypes.c_int64(0), ctypes.c_int64(0), 0))"


@unittest.skipUnless(sys.platform.startswith("linux"), "the shim is preloaded on Linux only")
class Shim(unittest.TestCase):
    def test_the_source_compiles_without_a_warning(self) -> None:
        compiler = toolchains.c_compiler()
        assert compiler is not None
        completed = subprocess.run([compiler, "-fsyntax-only", "-Wall", "-Wextra", "-Werror", nosync.SOURCE], capture_output=True, text=True)
        self.assertEqual(completed.returncode, 0, completed.stderr)

    def test_preloaded_it_answers_the_syncs_without_reaching_the_kernel(self) -> None:
        with tempfile.TemporaryDirectory() as local, tempfile.TemporaryDirectory() as user, mock.patch.object(nosync.provision, "local_root", return_value=local), mock.patch.object(nosync.provision, "user_cache_root", return_value=user):
            session = provision.Session(local, interactive=False, assume_yes=True)
            library = nosync.ensure(session, toolchains.c_compiler())
            self.assertTrue(library.startswith(local))
            self.assertEqual(nosync.ensure(session, None), library, "a built shim is reused, needing no compiler")
            plain = subprocess.run([sys.executable, "-c", _PROBE], capture_output=True, text=True, check=True).stdout.split()
            preloaded = subprocess.run([sys.executable, "-c", _PROBE], capture_output=True, text=True, check=True, env={**os.environ, "LD_PRELOAD": library}).stdout.split()
            self.assertEqual(plain, ["-1"] * 4)
            self.assertEqual(preloaded, ["0"] * 4)

    def test_an_edited_source_builds_anew(self) -> None:
        with tempfile.TemporaryDirectory() as local, tempfile.TemporaryDirectory() as user, mock.patch.object(nosync.provision, "local_root", return_value=local), mock.patch.object(nosync.provision, "user_cache_root", return_value=user):
            session = provision.Session(local, interactive=False, assume_yes=True)
            first = nosync.ensure(session, toolchains.c_compiler())
            edited = os.path.join(local, "nosync.c")
            with open(nosync.SOURCE, encoding="utf-8") as handle, open(edited, "w", encoding="utf-8") as out:
                out.write(handle.read() + "\n// edited\n")
            with mock.patch.object(nosync, "SOURCE", edited):
                self.assertIsNone(nosync.find(local))
                self.assertNotEqual(nosync.ensure(session, toolchains.c_compiler()), first)

    def test_no_compiler_is_a_provisioning_error(self) -> None:
        with tempfile.TemporaryDirectory() as local, tempfile.TemporaryDirectory() as user, mock.patch.object(nosync.provision, "local_root", return_value=local), mock.patch.object(nosync.provision, "user_cache_root", return_value=user):
            with self.assertRaises(provision.Abort):
                nosync.ensure(provision.Session(local, interactive=False, assume_yes=True), None)


class Preload(unittest.TestCase):
    def test_the_shim_is_preloaded_after_any_preload_already_there(self) -> None:
        with mock.patch.object(nosync.sys, "platform", "linux"), mock.patch.object(nosync, "find", return_value="/tools/nosync/x/libbuckminster-nosync.so"):
            self.assertEqual(nosync.preload_env({"A": "1"}), {"A": "1", "LD_PRELOAD": "/tools/nosync/x/libbuckminster-nosync.so"})
            self.assertEqual(nosync.preload_env({"LD_PRELOAD": "libmine.so"})["LD_PRELOAD"], "libmine.so:/tools/nosync/x/libbuckminster-nosync.so")

    def test_an_unbuilt_shim_is_refused_rather_than_skipped(self) -> None:
        with mock.patch.object(nosync.sys, "platform", "linux"), mock.patch.object(nosync, "find", return_value=None):
            with self.assertRaises(RuntimeError):
                nosync.preload_env({})

    def test_other_platforms_start_browsers_unchanged(self) -> None:
        with mock.patch.object(nosync.sys, "platform", "win32"):
            self.assertEqual(nosync.preload_env({"A": "1"}), {"A": "1"})

    def test_the_maps_check_wants_the_shim_mapped(self) -> None:
        firefox = "55d0-55e0 r-xp 0 08:01 1 /opt/firefox/firefox\n"
        self.assertIsNone(nosync.mapped_problem(firefox + "7f00-7f01 r-xp 0 08:01 2 /home/u/.tools/nosync/ab12/libbuckminster-nosync.so\n"))
        for other in ["/home/u/libbuckminster-nosync.so.old", "/home/u/.tools/nosync/ab12/libbuckminster-nosync.so (deleted)"]:
            with self.subTest(other=other):
                self.assertIsNotNone(nosync.mapped_problem(firefox + f"7f00-7f01 r-xp 0 08:01 2 {other}\n"))


if __name__ == "__main__":
    unittest.main()
