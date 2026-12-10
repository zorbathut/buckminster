"""test-all's rows as data: each one's name, what it runs, the target it exercises, what it needs from the toolchains and the build, what it shares with the others, and the platforms it can't run on yet, declared before anything is provisioned or built. A run selects rows (by target or name), and provisions and builds only what those rows need; a row's run takes the context the run builds once that is done (test-all's Context), so the declarations exist without it."""

import dataclasses
import enum
import sys
from collections.abc import Callable, Mapping, Sequence
from types import MappingProxyType
from typing import Generic, TypeVar

from lib import sections
from lib import util
# Need and BUILD by name: Row has a field called toolchains, which would shadow the module inside the class.
from lib.toolchains import BUILD, Need

ContextT = TypeVar("ContextT")


class Target(enum.Enum):
    """Which build a row exercises, the axis CI's jobs split on (.github/workflows/ci.yml): the native desktop build, the web build (its Node and browser cells alike), or neither, for the static gates. Not PLAN.md's run targets (linux, wasm-desktop, web), which say where code runs: the Node cells are a run target of their own there, but test the web build."""
    DESKTOP = "desktop"
    WEB = "web"
    GATE = "gate"


class Platform(enum.Enum):
    LINUX = "linux"
    WINDOWS = "windows"

    @staticmethod
    def current() -> "Platform":
        platform = util.platformswitch(linux=Platform.LINUX, windows=Platform.WINDOWS, mac=None)
        if platform is None:
            raise SelectionError(f"test-all runs on Linux and Windows, not {sys.platform}")
        return platform


# What every row's build includes: the default scons build (which links the wasm test host too, so even a desktop row builds wasm), and so the toolchains it needs.
BASE_SCONS_TARGETS: tuple[str, ...] = ("build",)
BASE_TOOLCHAINS: frozenset[Need] = BUILD

_NO_PLATFORMS: Mapping[Platform, str] = MappingProxyType({})


@dataclasses.dataclass(frozen=True)
class Row(Generic[ContextT]):
    name: str
    target: Target
    run: Callable[[ContextT], bool]
    # As sections.Section's: the rows whose output this one consumes, and the shared trees or budgets it holds (sections.HOLDS).
    needs: tuple[str, ...] = ()
    holds: tuple[str, ...] = ()
    # Beyond BASE_TOOLCHAINS and BASE_SCONS_TARGETS.
    toolchains: frozenset[Need] = frozenset()
    scons_targets: tuple[str, ...] = ()
    # Platforms the row can't run on yet, each with the reason the summary prints: every blocker, so lifting one doesn't leave the row to crash on the next.
    unsupported: Mapping[Platform, str] = _NO_PLATFORMS


class SelectionError(Exception):
    """A selection naming a target or row that doesn't exist: the user's mistake, printed as a message."""


def select(rows: Sequence[Row[ContextT]], targets: Sequence[str], names: Sequence[str]) -> list[Row[ContextT]]:
    """The rows a run covers, in declared order: those of the named targets and the named rows, each with the rows it needs (transitively); every row when neither is given."""
    by_name = {row.name: row for row in rows}
    known_targets = {target.value: target for target in Target}
    for target in targets:
        if target not in known_targets:
            raise SelectionError(f"unknown target '{target}' (targets: {', '.join(known_targets)})")
    for name in names:
        if name not in by_name:
            raise SelectionError(f"unknown row '{name}' (rows: {', '.join(by_name)})")
    if not targets and not names:
        return list(rows)
    chosen = {row.name for row in rows if row.target in {known_targets[target] for target in targets}} | set(names)
    pending = list(chosen)
    while pending:
        for need in by_name[pending.pop()].needs:
            if need not in chosen:
                chosen.add(need)
                pending.append(need)
    return [row for row in rows if row.name in chosen]


def unrunnable(rows: Sequence[Row[ContextT]], platform: Platform) -> dict[str, str]:
    """The rows `platform` can't run, each with its reason: those unsupported there, and those needing one that is (transitively)."""
    reasons = {row.name: row.unsupported[platform] for row in rows if platform in row.unsupported}
    grew = True
    while grew:
        grew = False
        for row in rows:
            blocked = [need for need in row.needs if need in reasons]
            if row.name not in reasons and blocked:
                reasons[row.name] = f"needs {blocked[0]}, which can't run on {platform.value}"
                grew = True
    return reasons


def toolchain_needs(rows: Sequence[Row[ContextT]]) -> frozenset[Need]:
    return BASE_TOOLCHAINS.union(*(row.toolchains for row in rows))


def scons_targets(rows: Sequence[Row[ContextT]]) -> list[str]:
    return sorted(set(BASE_SCONS_TARGETS).union(*(row.scons_targets for row in rows)))


def bind(rows: Sequence[Row[ContextT]], context: ContextT) -> list[sections.Section]:
    """The rows as the scheduler's sections, each running against `context`."""
    return [sections.Section(row.name, _bound(row, context), needs=row.needs, holds=row.holds) for row in rows]


def _bound(row: Row[ContextT], context: ContextT) -> Callable[[], bool]:
    # A function rather than a lambda in the comprehension, so each section keeps its own row.
    return lambda: row.run(context)
