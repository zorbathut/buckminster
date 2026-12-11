"""Unit tests for the X11 session's pure part: the lavapipe ICD glob."""

import os
import platform
import tempfile
import unittest

from lib import xsession


class LavapipeIcd(unittest.TestCase):
    def test_the_glob_prefers_this_machines_architecture(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            for name in ["lvp_icd.aaa_other.json", "lvp_icd.json", f"lvp_icd.{platform.machine()}.json", "radeon_icd.json"]:
                open(os.path.join(directory, name), "w").close()
            self.assertEqual(xsession.find_lavapipe_icd([directory]), os.path.join(directory, f"lvp_icd.{platform.machine()}.json"))

    def test_an_unsuffixed_manifest_is_found(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            open(os.path.join(directory, "lvp_icd.json"), "w").close()
            self.assertEqual(xsession.find_lavapipe_icd([directory, os.path.join(directory, "absent")]), os.path.join(directory, "lvp_icd.json"))

    def test_no_manifest_for_this_machine_is_none(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            for name in ["radeon_icd.json", "lvp_icd.aaa_other.json"]:
                open(os.path.join(directory, name), "w").close()
            self.assertIsNone(xsession.find_lavapipe_icd([directory]))


if __name__ == "__main__":
    unittest.main()
