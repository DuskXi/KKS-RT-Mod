"""What the machine was doing while a run was measured (2026-11-13: the VRAM baseline ran with private bytes
peaking at 64 GB on a 63.7 GB machine and paged throughout, so its map loads were far slower than the user's own session).

A run that looks slow, or an eye that takes longer to settle than it should, may be the machine rather than the code. Record
this beside any number that could be read as a regression, so a later reader can tell the two apart. No dependencies beyond
the standard library: GlobalMemoryStatusEx through ctypes.

    from kksbot.machine import load_now, load_line
    before = load_now()
    ...
    print(load_line(before, load_now()))
"""
import ctypes
import time


class _MemoryStatusEx(ctypes.Structure):
    _fields_ = [('dwLength', ctypes.c_ulong), ('dwMemoryLoad', ctypes.c_ulong),
                ('ullTotalPhys', ctypes.c_ulonglong), ('ullAvailPhys', ctypes.c_ulonglong),
                ('ullTotalPageFile', ctypes.c_ulonglong), ('ullAvailPageFile', ctypes.c_ulonglong),
                ('ullTotalVirtual', ctypes.c_ulonglong), ('ullAvailVirtual', ctypes.c_ulonglong),
                ('ullAvailExtendedVirtual', ctypes.c_ulonglong)]


def load_now():
    """The machine's memory right now: percent in use, free and total in GB, and the time."""
    out = {'at': time.strftime('%H:%M:%S')}
    try:
        status = _MemoryStatusEx()
        status.dwLength = ctypes.sizeof(_MemoryStatusEx)
        if ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(status)):
            gb = 1024.0 ** 3
            out.update(ram_percent=int(status.dwMemoryLoad),
                       ram_free_gb=round(status.ullAvailPhys / gb, 1),
                       ram_total_gb=round(status.ullTotalPhys / gb, 1),
                       pagefile_free_gb=round(status.ullAvailPageFile / gb, 1))
    except (AttributeError, OSError):
        pass
    return out


def paging_risk(load):
    """True when the machine is close enough to full that it may be paging - read any timing from such a run with care."""
    return load.get('ram_percent', 0) >= 90


def load_line(before, after=None):
    """One line for a report: what the memory did over the run."""
    if not before.get('ram_percent'):
        return '机器负载：读不到'
    parts = ['机器内存：开始 %d %%（空闲 %.1f / %.1f GB）' % (before['ram_percent'], before['ram_free_gb'], before['ram_total_gb'])]
    if after and after.get('ram_percent'):
        parts.append('结束 %d %%（空闲 %.1f GB）' % (after['ram_percent'], after['ram_free_gb']))
    worst = max(before.get('ram_percent', 0), (after or {}).get('ram_percent', 0))
    if worst >= 90:
        parts.append('**内存吃紧（≥ 90 %），这次运行的耗时可能是换页造成的，不是代码**')
    return '；'.join(parts)
