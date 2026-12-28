"""test-all's rows as data: each one's name, what it runs, the target it exercises, what it needs from the toolchains and the build, what it shares with the others, and the platforms it can't run on yet, declared before anything is provisioned or built. A run selects rows (by target or name), and provisions and builds only what those rows need; a row's run takes the context the run builds once that is done (test-all's Context), so the declarations exist without it."""

import dataclasses
import enum
import itertools
import os
from collections.abc import Callable, Mapping, Sequence
from types import MappingProxyType
from typing import Generic, TypeVar

from lib import util
from lib.arch import Arch
# Need and BUILD by name: Row has a field called toolchains, which would shadow the module inside the class.
from lib.toolchains import BUILD, Need
from lib.webvariant import WebVariant

ContextT = TypeVar("ContextT")


class TargetFamily(enum.Enum):
    """A kind of target: the native desktop build, a web build, the iOS Simulator build, the Android emulator's, or none, for the static gates. `--target <family>` selects every target of it."""
    DESKTOP = "desktop"
    WEB = "web"
    # Not "ios": nothing here builds for a phone.
    IOS_SIMULATOR = "ios-simulator"
    # Nor "android", which a phone would be too.
    ANDROID_EMULATOR = "android-emulator"
    GATE = "gate"


@dataclasses.dataclass(frozen=True)
class Target:
    """The axis CI's jobs split on, one job per host and target (.github/workflows/ci.yml): the native desktop build, each web build variant (its Node and browser cells alike), the iOS Simulator build, the Android emulator's, or none, for the static gates. A row's target is the build it exercises, except the web rows that belong to no variant, which test-all places in whichever web target keeps the jobs even. The targets are those the rows declare, not a list of their own. Not PLAN.md's run targets (linux, wasm-desktop, web), which say where code runs: the Node cells are a run target of their own there, but test a web build."""
    family: TargetFamily
    name: str


DESKTOP = Target(TargetFamily.DESKTOP, "desktop")
IOS_SIMULATOR = Target(TargetFamily.IOS_SIMULATOR, "ios-simulator")
ANDROID_EMULATOR = Target(TargetFamily.ANDROID_EMULATOR, "android-emulator")
GATE = Target(TargetFamily.GATE, "gate")


def web_target(variant: WebVariant) -> Target:
    """The target of a web build variant's rows. CI's jobs key the family's caches on the `web-` prefix (.github/workflows/ci.yml CACHE_FAMILY)."""
    return Target(TargetFamily.WEB, f"web-{variant.name}")


class Platform(enum.Enum):
    LINUX = "linux"
    WINDOWS = "windows"
    # A host for the desktop target, whose rows run the engine on Metal, the web ones (and Safari), and the only one for the iOS Simulator's; nothing exports a macOS desktop game yet.
    MACOS = "macos"

    @staticmethod
    def current() -> "Platform":
        """This host."""
        return util.platformswitch(linux=Platform.LINUX, windows=Platform.WINDOWS, mac=Platform.MACOS)

    @property
    def shared_desktop(self) -> bool:
        """Whether a window or a headed browser shows on the session's own desktop, which no test owns (Windows, macOS), rather than on a display of the test's own (an Xvfb on Linux): there such rows hold the desktop one at a time and run only on the user's opt-in (Row.desktop)."""
        return self != Platform.LINUX


@dataclasses.dataclass(frozen=True)
class Host:
    """A machine the tools run on. What only its operating system decides (a row's platforms, a command's runs_on, the holds) asks for the Platform alone; what its architecture decides too (which desktop export it builds) asks for the host."""
    platform: Platform
    arch: Arch

    @property
    def name(self) -> str:
        """As the export targets are named: linux-x64."""
        return f"{self.platform.value}-{self.arch.value}"

    @staticmethod
    def current() -> "Host":
        return Host(Platform.current(), Arch.current())


HOSTS = tuple(Host(platform, arch) for platform, arch in itertools.product(Platform, Arch))


@dataclasses.dataclass(frozen=True)
class Base:
    """What every row of a family builds and needs, before what it declares itself."""
    scons_targets: tuple[str, ...]
    toolchains: frozenset[Need]


# The default scons build, which links the wasm test host too, so even a desktop row builds wasm.
_BASE_DEFAULT = Base(("build",), BUILD)
BASES: Mapping[TargetFamily, Base] = MappingProxyType({
    TargetFamily.DESKTOP: _BASE_DEFAULT,
    TargetFamily.WEB: _BASE_DEFAULT,
    # Nothing scons builds that every row needs: the Rust suites are cargo's alone, and the rows that run projects name what they need.
    TargetFamily.IOS_SIMULATOR: Base((), frozenset({Need.RUST, Need.IOS_SIMULATOR_NATIVE, Need.SIMULATOR})),
    # As for the simulator.
    TargetFamily.ANDROID_EMULATOR: Base((), frozenset({Need.RUST, Need.ANDROID_BUILD, Need.ANDROID_DEVICE})),
    TargetFamily.GATE: _BASE_DEFAULT,
})

# Turns on a run's desktop rows (Row.desktop) on a shared desktop (Platform.shared_desktop), which otherwise don't run there: they put windows over the user's own and take input focus. A CI job that runs them must set it to 1.
DESKTOP_OPT_IN = "BUCKMINSTER_ALLOW_DESKTOP_INPUT"
# The hold every desktop row takes on a shared desktop (sections.HOLDS).
_DESKTOP_HOLD = "desktop"
# The hold every row running a browser, one needing a browser toolchain, takes on a shared desktop (sections.HOLDS).
_BROWSER_HOLD = "browser"
BROWSER_NEEDS = frozenset({Need.CHROME, Need.FIREFOX, Need.SAFARI})
# The hold every row using the run's one Android device takes (sections.HOLDS).
ANDROID_HOLD = "android"
# The hold every Safari row takes, wherever it runs (sections.HOLDS).
_SAFARI_HOLD = "safari"
# The hold every row using the run's simulator takes (sections.HOLDS).
_SIMULATOR_HOLD = "simulator"


@dataclasses.dataclass(frozen=True)
class Row(Generic[ContextT]):
    name: str
    target: Target
    run: Callable[[ContextT], bool]
    # As sections.Section's: the rows whose output this one consumes, and the shared trees or budgets it holds (sections.HOLDS).
    needs: tuple[str, ...] = ()
    holds: tuple[str, ...] = ()
    # Beyond its family's (BASES).
    toolchains: frozenset[Need] = frozenset()
    scons_targets: tuple[str, ...] = ()
    # Platforms the row can't run on yet, each with the reason the summary prints: every blocker, so lifting one doesn't leave the row to crash on the next.
    unsupported: Mapping[Platform, str] = dataclasses.field(default_factory=lambda: MappingProxyType({}))
    # Shows a window on the session's own desktop on a platform where no display is a test's own (Platform.shared_desktop): such rows hold the desktop one at a time and run only on the user's opt-in (DESKTOP_OPT_IN), both derived here (holds_on, unrunnable).
    desktop: bool = False


class SelectionError(Exception):
    """A selection naming a target, family or row that doesn't exist: the user's mistake, printed as a message."""


def select(rows: Sequence[Row[ContextT]], targets: Sequence[str], names: Sequence[str]) -> list[Row[ContextT]]:
    """The rows a run covers, in declared order: those of the named targets or families and the named rows, each with the rows it needs (transitively); every row when neither is given."""
    by_name = {row.name: row for row in rows}
    known_targets = target_names(rows)
    for target in targets:
        if target not in known_targets:
            raise SelectionError(f"unknown target '{target}' (targets: {', '.join(known_targets)})")
    for name in names:
        if name not in by_name:
            raise SelectionError(f"unknown row '{name}' (rows: {', '.join(by_name)})")
    if not targets and not names:
        return list(rows)
    chosen = {row.name for row in rows if row.target.name in targets or row.target.family.value in targets} | set(names)
    pending = list(chosen)
    while pending:
        for need in by_name[pending.pop()].needs:
            if need not in chosen:
                chosen.add(need)
                pending.append(need)
    return [row for row in rows if row.name in chosen]


def target_names(rows: Sequence[Row[ContextT]]) -> list[str]:
    """What `--target` takes: each family the rows declare, followed by its targets by name."""
    names: list[str] = []
    for family in TargetFamily:
        targets = sorted({row.target.name for row in rows if row.target.family == family})
        if targets:
            names += [family.value] + [name for name in targets if name != family.value]
    return names


def holds_on(row: Row[ContextT], platform: Platform) -> tuple[str, ...]:
    """What the row holds when it runs on `platform`: its own holds; on a shared desktop, the desktop for a desktop row and the browser for a row running one; safaridriver's one session for a Safari row; and the run's one simulator or Android device for a row using it."""
    shared = platform.shared_desktop
    needs = toolchain_needs([row])
    return row.holds + ((_DESKTOP_HOLD,) if row.desktop and shared else ()) + ((_BROWSER_HOLD,) if needs & BROWSER_NEEDS and shared else ()) + ((_SAFARI_HOLD,) if Need.SAFARI in needs else ()) + ((_SIMULATOR_HOLD,) if Need.SIMULATOR in needs else ()) + ((ANDROID_HOLD,) if Need.ANDROID_DEVICE in needs else ())


def _reasons(row: Row[ContextT], platform: Platform) -> list[str]:
    reasons = [row.unsupported[platform]] if platform in row.unsupported else []
    if row.desktop and platform.shared_desktop and os.environ.get(DESKTOP_OPT_IN) != "1":
        reasons.append(f"it shows windows on your desktop and takes its focus; set {DESKTOP_OPT_IN}=1 to let it")
    return reasons


def unrunnable(rows: Sequence[Row[ContextT]], platform: Platform) -> dict[str, str]:
    """The rows `platform` can't run, each with its reason: those unsupported there (a desktop row on Windows without the opt-in included), and those needing one that is (transitively)."""
    reasons = {row.name: "; and ".join(_reasons(row, platform)) for row in rows if _reasons(row, platform)}
    grew = True
    while grew:
        grew = False
        for row in rows:
            blocked = [need for need in row.needs if need in reasons]
            if row.name not in reasons and blocked:
                reasons[row.name] = f"needs {blocked[0]}, which can't run on {platform.value}"
                grew = True
    return reasons


def partition(rows: Sequence[Row[ContextT]], platform: Platform) -> tuple[list[Row[ContextT]], dict[str, str]]:
    """The rows `platform` runs, and those it can't with their reasons (unrunnable), which a run reports NOT RUN. Refuses a selection it runs none of, naming each row's reason, since a run that checks nothing would pass with no evidence."""
    not_run = unrunnable(rows, platform)
    runnable = [row for row in rows if row.name not in not_run]
    if not runnable:
        reasons = "; ".join(f"{name}: {reason}" for name, reason in not_run.items())
        raise SelectionError(f"none of the selected rows can run on {platform.value} ({reasons})")
    return runnable, not_run


def toolchain_needs(rows: Sequence[Row[ContextT]]) -> frozenset[Need]:
    return frozenset(need for row in rows for need in BASES[row.target.family].toolchains | row.toolchains)


def scons_targets(rows: Sequence[Row[ContextT]]) -> list[str]:
    """Empty when scons has nothing to build for the rows."""
    return sorted({target for row in rows for target in (*BASES[row.target.family].scons_targets, *row.scons_targets)})
