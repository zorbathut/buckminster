"""Unit tests for MSBuild lanes: which builds share a tree, and where a lane's intermediates are."""

import os
import unittest

from lib import lanes


class Lanes(unittest.TestCase):
    def test_each_kind_of_build_of_one_executable_gets_its_own_lane(self) -> None:
        kinds = ["debug", "release-aot", "release-aot-threads", "export-web-release-aot"]
        names = {lanes.name(os.path.join("p", "Web.csproj"), kind) for kind in kinds}
        self.assertEqual(len(names), len(kinds))

    def test_a_lane_name_stays_short_whatever_the_kind(self) -> None:
        # It appears twice in every path of the build (obj/<lane>/ and bin/<lane>/ under each project), against Windows' path limit.
        self.assertLessEqual(len(lanes.name(os.path.join("p", "Web.csproj"), "export-web-release-aot-threads-names-stripped")), len("lane-Web-") + 10)

    def test_the_obj_root_is_where_the_lane_properties_put_the_executables_intermediates(self) -> None:
        # The m2n check reads obj_root; MSBuild writes where the -p argument says, relative to the project's dir.
        csproj = os.path.join("p", "Web.csproj")
        prefix = "-p:BaseIntermediateOutputPath="
        argument = next(argument for argument in lanes.properties(csproj, "debug") if argument.startswith(prefix))
        self.assertEqual(os.path.normpath(os.path.join("p", argument[len(prefix):])), lanes.obj_root(csproj, "debug"))


if __name__ == "__main__":
    unittest.main()
