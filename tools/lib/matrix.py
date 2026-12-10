"""test-all's rows as data: each one's name, what it runs, and what it shares with the others, declared before anything is provisioned or built. A row's run takes the context the run builds once those are done (test-all's Context), so the declarations exist without it."""

import dataclasses
from collections.abc import Callable, Sequence
from typing import Generic, TypeVar

from lib import sections

ContextT = TypeVar("ContextT")


@dataclasses.dataclass(frozen=True)
class Row(Generic[ContextT]):
    name: str
    run: Callable[[ContextT], bool]
    # As sections.Section's: the rows whose output this one consumes, and the shared trees or budgets it holds (sections.HOLDS).
    needs: tuple[str, ...] = ()
    holds: tuple[str, ...] = ()


def bind(rows: Sequence[Row[ContextT]], context: ContextT) -> list[sections.Section]:
    """The rows as the scheduler's sections, each running against `context`."""
    return [sections.Section(row.name, _bound(row, context), needs=row.needs, holds=row.holds) for row in rows]


def _bound(row: Row[ContextT], context: ContextT) -> Callable[[], bool]:
    # A function rather than a lambda in the comprehension, so each section keeps its own row.
    return lambda: row.run(context)
