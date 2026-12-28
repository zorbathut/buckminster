"""Lists the draft text still waiting for its real words, and fails if there is any.

Draft text is marked `[PLACEHOLDER-COPY: …]`. It lists what the engine and this repository's projects hold, each with its file and line; `./tool.bat test` and test-all end with it, so a draft can't go unnoticed into a release."""

import sys

from lib import buildguard
from lib import cli
from lib import placeholders
from lib import util

# How much of this command holds the tree against killed builds (tools/lib/buildguard.py): none, since it only reads the source.
BUILD_GUARD = buildguard.Scope.NONE

CLI = cli.Command(doc=__doc__)


def run(arguments: cli.Arguments) -> None:
    try:
        found = placeholders.find_all(util.repo_root())
    except util.GitError as error:
        print(f"Error: {error}")
        sys.exit(1)
    if not found:
        print("No placeholder text left.")
        return
    for placeholder in found:
        print(placeholder)
    print(f"Error: {len(found)} line(s) of placeholder text above still need their real words.")
    sys.exit(1)


if __name__ == "__main__":
    cli.main(CLI, run)
