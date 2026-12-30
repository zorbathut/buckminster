"""The refusal of web builds with threads, which .NET can crash at random (WAITING.md ".NET's threaded wasm runtime: finalizable objects made while another thread allocates corrupt the heap"): what `./tool.bat export` and `serve` say of it, and the flag that lets one through."""

from lib import cli
from lib import webvariant

ALLOW = cli.Flag("--allow-unsafe-threads", "allow a web build with threads, which a bug in .NET can crash at random; for trying one out, never for players")


class ThreadsError(Exception):
    """A threaded web build nobody allowed; the message says why it's refused and what to do instead."""


def warning(variant: webvariant.WebVariant) -> str:
    """What to tell someone who allowed `variant`, which has threads."""
    return f"Warning: a web-{variant.name} build can crash at random, mostly once C# runs on more than one thread (dotnet/runtime#137903), so don't ship it."


def check(variant: webvariant.WebVariant, refused: str, instead: str, allowed: bool) -> None:
    """Refuses a variant with threads, or with `allowed` only warns. `refused` says what isn't safe, and `instead` what to do about it, for the message."""
    if not variant.threads:
        return
    if not allowed:
        raise ThreadsError(f"{refused}: a bug in .NET crashes web builds with threads at random, mostly once C# runs on more than one of them (dotnet/runtime#137903). {instead}, or, to try it anyway, pass {ALLOW.name}.")
    print(warning(variant))
