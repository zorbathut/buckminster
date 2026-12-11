"""MSBuild lanes: a build tree of its own, under obj/ and bin/ of every project one build of an executable touches, the engine's libraries and a game's own project included. The tool's publishes build in lanes (a web variant's, an export's), so builds of different executables or kinds (test-all's concurrent cells, an export beside a serve) never share a library's build, restore included, and never rebuild each other's outputs."""

import hashlib
import os


def name(csproj: str, kind: str) -> str:
    """The lane's directory name for one executable and one kind of build (a web variant's name, an export's): the executable's name, then a hash of its path and the kind, which tells apart two projects' identically named executables (every game's is Web.csproj) and keeps the name short whatever the kind, since it appears twice in every path of the build and Windows paths have a length limit. Two builds of the same executable and kind share the lane, as they share an output dir, and must not run at once."""
    digest = hashlib.sha256(f"{os.path.abspath(csproj)}\0{kind}".encode()).hexdigest()[:10]
    return f"lane-{os.path.splitext(os.path.basename(csproj))[0]}-{digest}"


def obj_root(csproj: str, kind: str) -> str:
    """The executable's intermediates in its lane. Known by construction: the lane's paths are global properties (properties), which no project file can override."""
    return os.path.join(os.path.dirname(csproj), "obj", name(csproj, kind))


def properties(csproj: str, kind: str) -> list[str]:
    """The -p arguments that put a build in its lane: relative paths, so each project resolves them under its own dir, and hard links for copy-to-output files, or every library in every lane would hold its own copies of whatever its references ship."""
    return named_properties(name(csproj, kind))


def named_properties(lane: str) -> list[str]:
    """properties for a lane named by its caller rather than for one executable: one build tree that several executables share, which must then never build at once with anything else in it (the coverage build's test projects, tools/lib/coverage.py)."""
    return [f"-p:BaseIntermediateOutputPath=obj/{lane}/", f"-p:BaseOutputPath=bin/{lane}/", "-p:CreateHardLinksForAdditionalFilesIfPossible=true"]
