"""The display driver's mapped shader cache, handed back while an instance starts (2026-12-13, the VRAM line).

The first game process running gets the driver's 16 GB cache file, mapped whole, and the driver reads every page of it 3 - 14 s
after the process starts: about 13.5 GB of working set with 0.4 GB of private memory. The plugin's own thread
(managed/Perf/MappedCacheTrim.cs) takes it out again, but only once it runs, some 40 s after the start. Until then this does, from
outside: whenever the working set is more than OVER_MB above the private memory - which only pages of files can make it -
EmptyWorkingSet on the instance's own process. Those pages stay in memory as standby, free for whoever needs them, and the few
private ones come back by soft faults.

    start_trim.watch(pid)        # right after the process is started; returns at once, a daemon thread does the rest

KKSR_TRIM_MAPPED=0 leaves it off, as it does the plugin's. After SECONDS, or with the process gone, the thread ends.
"""
import ctypes
import os
import threading
import time
from ctypes import wintypes

OVER_MB = 2048
EVERY_S = 1.0
SECONDS = 70.0

_kernel32 = ctypes.WinDLL('kernel32', use_last_error=True)


class _Counters(ctypes.Structure):  # PROCESS_MEMORY_COUNTERS_EX
    _fields_ = [('cb', wintypes.DWORD), ('PageFaultCount', wintypes.DWORD)] + [(n, ctypes.c_size_t) for n in (
        'PeakWorkingSetSize', 'WorkingSetSize', 'QuotaPeakPagedPoolUsage', 'QuotaPagedPoolUsage', 'QuotaPeakNonPagedPoolUsage',
        'QuotaNonPagedPoolUsage', 'PagefileUsage', 'PeakPagefileUsage', 'PrivateUsage')]


_kernel32.OpenProcess.restype = wintypes.HANDLE
_kernel32.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
_kernel32.CloseHandle.argtypes = [wintypes.HANDLE]
_kernel32.WaitForSingleObject.argtypes = [wintypes.HANDLE, wintypes.DWORD]
_kernel32.K32EmptyWorkingSet.argtypes = [wintypes.HANDLE]
_kernel32.K32GetProcessMemoryInfo.argtypes = [wintypes.HANDLE, ctypes.POINTER(_Counters), wintypes.DWORD]


def _run(handle, told):
    end, trims, most = time.time() + SECONDS, 0, 0
    c = _Counters()
    c.cb = ctypes.sizeof(c)
    try:
        while time.time() < end and _kernel32.WaitForSingleObject(handle, 0) != 0 and _kernel32.K32GetProcessMemoryInfo(handle, ctypes.byref(c), c.cb):
            most = max(most, c.WorkingSetSize >> 20)
            if c.WorkingSetSize > c.PrivateUsage + (OVER_MB << 20) and _kernel32.K32EmptyWorkingSet(handle):
                trims += 1
                time.sleep(EVERY_S)
            else:
                time.sleep(0.2)
    finally:
        _kernel32.CloseHandle(handle)
    if trims:
        told('kksr: the driver\'s mapped shader cache handed back %d times while the game started (working set %d MB at most)' % (trims, most))


def watch(pid, told=lambda line: print(line, flush=True)):
    """pid: an instance's game, just started by this script. False when switched off or the process cannot be opened."""
    if os.environ.get('KKSR_TRIM_MAPPED', '1') != '1':
        return False
    handle = _kernel32.OpenProcess(0x100500, False, int(pid))  # SYNCHRONIZE | PROCESS_QUERY_INFORMATION | PROCESS_SET_QUOTA
    if not handle:
        return False
    threading.Thread(target=_run, args=(handle, told), name='kksr-start-trim', daemon=True).start()
    return True
