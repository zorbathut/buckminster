"""API audiences: the closed, engine-owned list of who public API is for beside games, the default (ARCHITECTURE.md "API audiences"). The one home of the vocabulary: the generated engine-side table (tools/lib/featuregen.py), the API docs' sections (tools/lib/apigen.py) and the project opt-in (tools/lib/projectgen.py) all derive from here."""

from dataclasses import dataclass


@dataclass(frozen=True)
class Audience:
    # The namespaces whose types belong to it, as a .NET regular expression matched against a whole namespace: the convention its types follow, which the API dump's fence holds them to.
    namespace: str
    # The audiences whose API its own names: holding it means holding them too.
    implies: tuple[str, ...]
    # Its section of a module's docs/api page.
    heading: str
    description: str


# The name game-facing API goes by where an item's audience is written out (the FFI macros' `audience =`, the FFI dump): everyone's, the default, so never in AUDIENCES and never granted.
GAME = "game"

# In the order their docs sections appear, after the game-facing API.
AUDIENCES: dict[str, Audience] = {
    "binding": Audience(
        namespace=r"^Buckminster(\..+)?\.Ffi$",
        implies=(),
        heading="Binding-facing API",
        description="The plumbing generated bindings call and the handles and wire types they carry. Public so a module of any origin can have generated bindings; bypass-at-own-risk, and not meant for games.",
    ),
    "host": Audience(
        namespace=r"^Buckminster\.Host$",
        implies=("binding",),
        heading="Host-facing API",
        description="What a host implements and calls to run the engine on a platform. Not meant for games.",
    ),
}


def constant(name: str) -> str:
    """An audience's constant in core's generated Buckminster.Ffi.ApiAudiences (tools/lib/featuregen.py), which [ApiAudience] tags name."""
    return name[0].upper() + name[1:]


def tag(name: str) -> str:
    """The C# attribute that tags an item with the audience `name`, fully qualified for generated code."""
    return f"[global::Buckminster.Ffi.ApiAudience(global::Buckminster.Ffi.ApiAudiences.{constant(name)})]"


def granted(names: list[str] | tuple[str, ...]) -> tuple[str, ...]:
    """The audiences holding `names` grants, implications included, in vocabulary order. Every name must be in the vocabulary, which callers check where the names are written (a ValueError here is a bug); game-facing API is everyone's, so it is never granted."""
    pending = list(names)
    seen: set[str] = set()
    while pending:
        name = pending.pop()
        if name in seen:
            continue
        if name not in AUDIENCES:
            raise ValueError(f"'{name}' isn't an API audience (known: {', '.join(AUDIENCES)})")
        seen.add(name)
        pending.extend(AUDIENCES[name].implies)
    return tuple(name for name in AUDIENCES if name in seen)
