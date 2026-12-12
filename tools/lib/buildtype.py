"""Build types (`--configuration`): how far down the layers, the game, the engine and third-party code, a build is debuggable. One closed vocabulary of four, each a cut through that order, from which everything a build of it does differently derives. ARCHITECTURE.md "Build types" has the table and the layers."""

import enum
import os

from lib import cargodirs
from lib import lanes
from lib import matrix
from lib.vocabulary import Entry


class BuildType(enum.Enum):
    RELEASE = "release"
    DEBUG_GAME = "debug-game"
    DEBUG_ENGINE = "debug-engine"
    DEBUG_ALL = "debug-all"

    @property
    def description(self) -> str:
        """What it debugs, as `--help` lists it."""
        return _DESCRIPTIONS[self]

    @property
    def cargo_profile(self) -> str:
        """The cargo profile the engine's native library builds in (src/Cargo.toml)."""
        if self in (BuildType.RELEASE, BuildType.DEBUG_GAME):
            return "release"
        return "dev" if self is BuildType.DEBUG_ENGINE else "dev-all"

    @property
    def game_configuration(self) -> str:
        """The MSBuild configuration the game's own C# and executable build in. Only ever Debug or Release: the SDK optimizes only a configuration named Release and defines DEBUG only for one named Debug, so another name would silently change nothing."""
        return "Release" if self is BuildType.RELEASE else "Debug"

    @property
    def engine_optimized(self) -> bool:
        """Whether the engine's C# is optimized (src/Directory.Build.props BuckminsterEngineOptimized), whatever the game's configuration."""
        return self in (BuildType.RELEASE, BuildType.DEBUG_GAME)

    @property
    def lane(self) -> str | None:
        """The MSBuild lane (lanes.py) a desktop build of this type builds in, or None for the default's ordinary bin/ and obj/: its own, since each type copies a different native library beside the executable, and MSBuild's copy keeps whichever is newer, so two types sharing an output dir would run each other's."""
        return None if self is DEFAULT else f"configuration-{self.value}"

    @property
    def native_target(self) -> str:
        """The scons target that builds the desktop native library in cargo_profile (buildtargets.py)."""
        return "build-rust" if self is DEFAULT else f"build-rust-{self.cargo_profile}"

    def msbuild_properties(self, csproj: str, repo_root: str) -> list[str]:
        """The arguments a desktop build of `csproj` as this type passes MSBuild: its configuration, its lane, the engine's optimization and its native library's dir, all global properties, so the engine's own references inherit them however they are reached. The default passes none: its configuration, ordinary dirs and native dir (cargodirs.dev_desktop_dir) are what a plain build gets."""
        if self is DEFAULT:
            return []
        lane = self.lane
        assert lane is not None, "only the default builds outside a lane"
        native_dir = self.native_dir(repo_root).replace(os.sep, "/")
        return [f"-p:Configuration={self.game_configuration}", *lanes.properties(csproj, lane), *(["-p:BuckminsterEngineOptimized=true"] if self.engine_optimized else []), f"-p:BuckminsterNativeDir={native_dir}/"]

    def native_dir(self, repo_root: str) -> str:
        """Where native_target's library, the wgpu-native beside it and its license notices land, which a build of this type points src/NativeLibraries.props at."""
        return cargodirs.profile_dir(repo_root, self.cargo_profile)


_DESCRIPTIONS = {
    BuildType.RELEASE: "everything optimized, as an export builds",
    BuildType.DEBUG_GAME: "the game's C# debuggable, the engine optimized",
    BuildType.DEBUG_ENGINE: "the game and the engine debuggable, third-party Rust optimized",
    BuildType.DEBUG_ALL: "everything built here debuggable, third-party Rust included (prebuilt wgpu-native, the .NET runtime and NuGet packages stay release)",
}

DEFAULT = BuildType.DEBUG_ENGINE


def entries(host: matrix.Platform) -> list[Entry[BuildType]]:
    """The build types, for a command's --configuration; every one builds on every host."""
    return [Entry(build_type.value, build_type, note=build_type.description) for build_type in BuildType]
