"""Unit tests for MSBuild lanes: which builds share a tree, and where a lane's intermediates are."""

import os
import unittest

from lib import lanes


class Lanes(unittest.TestCase):
    def test_same_named_executables_get_different_lanes(self) -> None:
        # Every game's web executable is a Web.csproj, and two of them publishing at once must not share a library's build.
        first = lanes.name(os.path.join("games", "one", "Web.csproj"), "debug")
        second = lanes.name(os.path.join("games", "two", "Web.csproj"), "debug")
        self.assertNotEqual(first, second)

    def test_each_kind_of_build_of_one_executable_gets_its_own_lane(self) -> None:
        kinds = ["debug", "release-aot", "release-aot-threads"]
        names = {lanes.name(os.path.join("p", "Web.csproj"), kind) for kind in kinds}
        self.assertEqual(len(names), len(kinds))

    def test_the_obj_root_is_where_the_lane_properties_put_the_executables_intermediates(self) -> None:
        # The m2n check reads obj_root; MSBuild writes where the -p argument says, relative to the project's dir.
        csproj = os.path.join("p", "Web.csproj")
        prefix = "-p:BaseIntermediateOutputPath="
        argument = next(argument for argument in lanes.properties(csproj, "debug") if argument.startswith(prefix))
        self.assertEqual(os.path.normpath(os.path.join("p", argument[len(prefix):])), lanes.obj_root(csproj, "debug"))


if __name__ == "__main__":
    unittest.main()
