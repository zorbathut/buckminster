"""An exclusive lock on an open file, held until the file is closed or the process ends, however it ends: the kernel releases it on SIGKILL too, so a lock still held means its holder is alive."""

import errno
import sys
from typing import BinaryIO


def acquire(handle: BinaryIO, wait: bool) -> bool:
    """Locks the file exclusively against other processes. With wait, blocks until it's free and returns True; without, returns whether it was free. Not re-entrant: a second handle on the same file in this process contends like another process would."""
    # sys.platform rather than util.platformswitch: pyright narrows on it, so each branch type-checks against its own platform's stdlib.
    if sys.platform == "win32":
        import msvcrt
        if not wait:
            try:
                msvcrt.locking(handle.fileno(), msvcrt.LK_NBLCK, 1)
            except OSError as error:
                if error.errno in (errno.EACCES, errno.EDEADLOCK):
                    return False
                raise
            return True
        # LK_LOCK gives up after ~10s of contention with EDEADLOCK; retry only that, so a long hold elsewhere is waited out and any other failure still raises.
        while True:
            try:
                msvcrt.locking(handle.fileno(), msvcrt.LK_LOCK, 1)
                return True
            except OSError as error:
                if error.errno != errno.EDEADLOCK:
                    raise
    else:
        import fcntl
        try:
            fcntl.flock(handle.fileno(), fcntl.LOCK_EX if wait else fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            return False
        return True
