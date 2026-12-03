"""Unit tests for apigen's text layout."""

# pyright: reportPrivateUsage=false

import unittest

from lib import apigen


class JoinMembers(unittest.TestCase):
    def test_a_documented_member_after_the_first_gets_a_blank_line_ahead(self) -> None:
        members = ["    /// First.\n    public int A { get; }", "    /// Second.\n    public int B { get; }"]
        self.assertEqual(apigen._join_members(members), "    /// First.\n    public int A { get; }\n\n    /// Second.\n    public int B { get; }")

    def test_undocumented_members_stay_adjacent(self) -> None:
        self.assertEqual(apigen._join_members(["    A = 0,", "    B = 1,"]), "    A = 0,\n    B = 1,")
