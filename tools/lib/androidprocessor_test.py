"""Unit tests for the versions an Android app is built against, which files outside the tooling name too."""

import os
import unittest

from lib import androidprocessor
from lib import androidsdk
from lib import projectgen
from lib import util


class Versions(unittest.TestCase):
    def test_the_app_half_of_the_host_builds_for_what_a_project_does(self) -> None:
        with open(os.path.join(util.repo_root(), "src", "host-android-app", "cs", "Buckminster.Host.AndroidApp.csproj"), encoding="utf-8") as handle:
            csproj = handle.read()
        self.assertIn(f"<TargetFramework>{projectgen.ANDROID_TARGET_FRAMEWORK}</TargetFramework>", csproj)
        self.assertIn(f"<SupportedOSPlatformVersion>{androidprocessor.MINIMUM_API}</SupportedOSPlatformVersion>", csproj)

    def test_the_pinned_platform_is_the_one_compiled_against(self) -> None:
        self.assertEqual(projectgen.ANDROID_TARGET_FRAMEWORK.rpartition("-android")[2], os.path.basename(androidsdk.PLATFORM.path).removeprefix("android-"))

    def test_each_processor_has_names_of_its_own(self) -> None:
        for names in ([processor.triple for processor in androidprocessor.ALL], [processor.abi for processor in androidprocessor.ALL], [processor.runtime_identifier for processor in androidprocessor.ALL], [processor.native_target for processor in androidprocessor.ALL]):
            self.assertEqual(len(set(names)), len(androidprocessor.ALL))


if __name__ == "__main__":
    unittest.main()
