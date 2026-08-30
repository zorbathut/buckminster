"""Deterministic owned-directory writer shared by the generators: writes the exact file set (write-if-changed so identical regeneration doesn't dirty consumers; LF, UTF-8-no-BOM) and deletes strays -- the directory belongs to its generator outright."""

import os


class OwnedDirError(Exception):
    """A stray in an owned directory that cannot be safely deleted (not a regular file)."""


def write(directory: str, files: dict[str, str], label: str) -> None:
    os.makedirs(directory, exist_ok=True)
    for name, content in files.items():
        path = os.path.join(directory, name)
        if os.path.exists(path):
            with open(path, encoding="utf-8", newline="") as handle:
                if handle.read() == content:
                    continue
        with open(path, "w", encoding="utf-8", newline="\n") as handle:
            handle.write(content)
    for name in sorted(os.listdir(directory)):
        if name not in files:
            stray = os.path.join(directory, name)
            if not os.path.isfile(stray):
                raise OwnedDirError(f"unexpected non-file '{stray}' in an owned generated directory; remove it by hand")
            print(f"{label}: removing stray {stray}")
            os.remove(stray)
