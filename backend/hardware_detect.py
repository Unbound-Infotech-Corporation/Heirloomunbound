"""Read this computer's RAM and NVIDIA VRAM without crashing.

Windows uses ``GlobalMemoryStatusEx``. POSIX uses ``sysconf``. GPU memory
comes from ``nvidia-smi`` when that tool is on PATH. Failures return 0 so
callers can fall back to the Standard floor.
"""
from __future__ import annotations

import os
import shutil
import subprocess
import sys
from typing import Optional

_CACHE: dict[str, int] | None = None


def _windows_ram_gb() -> int:
    import ctypes

    class MemoryStatusEx(ctypes.Structure):
        _fields_ = [
            ("dwLength", ctypes.c_ulong),
            ("dwMemoryLoad", ctypes.c_ulong),
            ("ullTotalPhys", ctypes.c_ulonglong),
            ("ullAvailPhys", ctypes.c_ulonglong),
            ("ullTotalPageFile", ctypes.c_ulonglong),
            ("ullAvailPageFile", ctypes.c_ulonglong),
            ("ullTotalVirtual", ctypes.c_ulonglong),
            ("ullAvailVirtual", ctypes.c_ulonglong),
            ("ullAvailExtendedVirtual", ctypes.c_ulonglong),
        ]

    status = MemoryStatusEx()
    status.dwLength = ctypes.sizeof(MemoryStatusEx)
    if not ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(status)):
        return 0
    return max(0, int(round(status.ullTotalPhys / (1024 ** 3))))


def _posix_ram_gb() -> int:
    pages = os.sysconf("SC_PHYS_PAGES")
    page = os.sysconf("SC_PAGE_SIZE")
    if pages <= 0 or page <= 0:
        return 0
    return max(0, int(round((pages * page) / (1024 ** 3))))


def detect_ram_gb() -> int:
    try:
        if sys.platform == "win32":
            return _windows_ram_gb()
        return _posix_ram_gb()
    except Exception:
        return 0


def _nvidia_smi_exe() -> Optional[str]:
    names = ("nvidia-smi.exe", "nvidia-smi") if sys.platform == "win32" else ("nvidia-smi",)
    for name in names:
        found = shutil.which(name)
        if found:
            return found
    return None


def detect_vram_gb() -> int:
    exe = _nvidia_smi_exe()
    if not exe:
        return 0
    try:
        completed = subprocess.run(
            [exe, "--query-gpu=memory.total", "--format=csv,noheader,nounits"],
            capture_output=True,
            text=True,
            timeout=2.0,
            check=False,
        )
    except Exception:
        return 0
    best = 0
    for line in (completed.stdout or "").splitlines():
        digits = "".join(ch for ch in line if ch.isdigit() or ch == ".")
        if not digits:
            continue
        try:
            mib = float(digits)
        except ValueError:
            continue
        if mib <= 0:
            continue
        best = max(best, max(1, int(round(mib / 1024.0))))
    return best


def detect_hardware(*, refresh: bool = False) -> dict[str, int]:
    """RAM and VRAM in whole gigabytes. Failed or empty reads are not cached."""
    global _CACHE
    if _CACHE is not None and not refresh:
        cached_ram = int(_CACHE.get("ram_gb") or 0)
        cached_vram = int(_CACHE.get("vram_gb") or 0)
        gpu_tool = _nvidia_smi_exe() is not None
        if cached_ram > 0 and (cached_vram > 0 or not gpu_tool):
            return dict(_CACHE)
    ram = detect_ram_gb()
    vram = detect_vram_gb()
    found = {"ram_gb": ram, "vram_gb": vram}
    gpu_tool = _nvidia_smi_exe() is not None
    if ram > 0 and (vram > 0 or not gpu_tool):
        _CACHE = dict(found)
    else:
        _CACHE = None
    return found


def reset_hardware_cache() -> None:
    global _CACHE
    _CACHE = None
