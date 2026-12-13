"""The values of a closed vocabulary as the module that owns them lists them for one host, so a command's help, its parsing and its refusals all read one answer (lib/cli.py)."""

import dataclasses
from typing import Generic, TypeVar

T = TypeVar("T")


@dataclasses.dataclass(frozen=True)
class Entry(Generic[T]):
    """One value. `name` is what the command line says, always derived from `value` (a target's name, a row's), never written beside it."""
    name: str
    value: T
    # Why this host can't take it (or, for a vocabulary whose command takes it anyway, can't run it: lib/cli.py's Choices), or None when it can.
    unavailable: str | None = None
    # What else help says about it on this host, for a value it takes (a target some of whose rows don't run here).
    note: str | None = None
