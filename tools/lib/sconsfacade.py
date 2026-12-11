# pyright: basic
"""Typed facade over the SCons API we use. All SCons type suppressions are quarantined here (SCons ships no type information), and nothing outside this file touches the SCons API, which makes it the migration seam if SCons is ever replaced."""

from typing import Callable

from SCons.Script import Action, Alias, AlwaysBuild, Default, Depends  # type: ignore

from lib import timing

# SCons node objects are opaque to callers; they only flow back into this facade.
Target = object


def phony(name: str, action: Callable[[], int]) -> Target:
    """Define an always-run named target executing `action`; a nonzero return fails the build. Each run is a span (lib/timing.py) named after the target, so every target is timed in whatever run asked for it."""

    def scons_action(target: object, source: object, env: object) -> int:
        with timing.span(name) as timed:
            code = action()
            timed.ok = code == 0
        return code

    # cmdstr=None: the action echoes its own command; SCons's default function-call echo is just noise.
    node = Alias(name, [], Action(scons_action, cmdstr=None))
    AlwaysBuild(node)
    return node


def group(name: str, members: list[Target]) -> Target:
    """Define a named target that builds all of `members`."""
    return Alias(name, members)


def depends(dependent: Target, prerequisite: Target) -> None:
    """Order `dependent` after `prerequisite` (and make building `dependent` pull `prerequisite` in)."""
    Depends(dependent, prerequisite)


def default(target: Target) -> None:
    """Mark `target` as what a bare `scons` builds."""
    Default(target)
