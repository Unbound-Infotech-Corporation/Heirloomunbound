"""Cross-platform exclusive file lock.

Linux and macOS use ``fcntl.flock``. Windows uses ``msvcrt.locking``.
The backend must import on native Windows, where ``fcntl`` does not exist.
"""
from __future__ import annotations

import time
from typing import IO, Any

try:
    import fcntl
except ImportError:  # Windows
    fcntl = None  # type: ignore[assignment]

try:
    import msvcrt
except ImportError:  # POSIX
    msvcrt = None  # type: ignore[assignment]


def lock_exclusive(handle: IO[Any]) -> None:
    """Block until this process holds an exclusive lock on ``handle``."""
    fd = handle.fileno()
    if fcntl is not None:
        fcntl.flock(fd, fcntl.LOCK_EX)
        return
    if msvcrt is None:
        return
    handle.seek(0)
    if handle.read(1) == "":
        handle.write("0")
        handle.flush()
    deadline = time.monotonic() + 30.0
    while True:
        try:
            handle.seek(0)
            msvcrt.locking(fd, msvcrt.LK_NBLCK, 1)
            return
        except OSError:
            if time.monotonic() >= deadline:
                handle.seek(0)
                msvcrt.locking(fd, msvcrt.LK_LOCK, 1)
                return
            time.sleep(0.05)


def unlock(handle: IO[Any]) -> None:
    """Release a lock taken by ``lock_exclusive``."""
    fd = handle.fileno()
    if fcntl is not None:
        fcntl.flock(fd, fcntl.LOCK_UN)
        return
    if msvcrt is None:
        return
    try:
        handle.seek(0)
        msvcrt.locking(fd, msvcrt.LK_UNLCK, 1)
    except OSError:
        pass
