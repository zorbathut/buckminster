"""Unit tests for ffigen's tables and fences: invariants the tree's project files must agree with, and shapes no linked crate produces yet, which only a hand-built registry reaches."""

# pyright: reportPrivateUsage=false

import glob
import os
import unittest
import xml.etree.ElementTree as ElementTree

from lib import ffigen
from lib import util


def _csproj_of(crate: str) -> str:
    # A crate's generated code lands under its assembly's project directory: src/<module>/cs/Ffi/Generated.
    project_dir = os.path.join(util.repo_root(), *ffigen._CRATES[crate].out_dir[:-2])
    found = glob.glob(os.path.join(project_dir, "*.csproj"))
    if len(found) != 1:
        raise AssertionError(f"{crate}: expected exactly one csproj in {project_dir}, found {found}")
    return found[0]


def _items(csproj: str, tag: str) -> set[str]:
    return {item.attrib["Include"] for item in ElementTree.parse(csproj).getroot().iter(tag)}


class AssemblyRefsMatchTheProjects(unittest.TestCase):
    def test_every_edge_has_its_project_reference_and_internals_visible_to(self) -> None:
        # Each _ASSEMBLY_REFS edge promises the referencing assembly sees the owner's internal generated types; a missing half fails the C# build only once generated code first crosses that edge.
        for crate, owners in ffigen._ASSEMBLY_REFS.items():
            csproj = _csproj_of(crate)
            assembly = os.path.splitext(os.path.basename(csproj))[0]
            references = {os.path.basename(include) for include in _items(csproj, "ProjectReference")}
            for owner in owners:
                owner_csproj = _csproj_of(owner)
                with self.subTest(edge=f"{crate} -> {owner}"):
                    self.assertIn(os.path.basename(owner_csproj), references, f"{csproj} lacks the ProjectReference")
                    self.assertIn(assembly, _items(owner_csproj, "InternalsVisibleTo"), f"{owner_csproj} lacks InternalsVisibleTo {assembly}")


if __name__ == "__main__":
    unittest.main()
