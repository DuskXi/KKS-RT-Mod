"""The graphics card's video memory as Windows counts it (2026-12-12, from the VRAM line's 1646 readings): the
dedicated memory in use on the whole card, the desktop and every process in it - the figure the DXGI budgets follow. Up to
18 GB of it no process's budget ever fell; at 18 - 20 GB in 2 % of the moments, at 20 - 22 in 40 %, at 22 - 24 in 50 % each was cut
to an equal share, and whoever held more was pushed into system memory (thin above 20 GB: 42 readings; more are being taken).
nvidia-smi's memory.used is the same figure (within 8 - 20 MB, the VRAM line; 7 MB here) at 44 ms a reading against under 1 ms
here after the first; launch.py falls back to it. The sum over the processes is another figure.

    python tools/standalone/kksr/gpumem.py          # prints the card and the processes

The counters behind Task Manager (GPU Adapter Memory / GPU Process Memory), read through PDH in a few ms (the same values as
WMI's Win32_PerfRawData_GPUPerformanceCounters_GPUAdapterMemory, whose query takes 2 s).
"""
import ctypes
import re
from ctypes import wintypes

MB = 1024 * 1024
_pdh = None
_adapter = None


class _Value(ctypes.Structure):
    _fields_ = [('CStatus', wintypes.DWORD), ('largeValue', ctypes.c_longlong)]


class _Item(ctypes.Structure):
    _fields_ = [('szName', ctypes.c_wchar_p), ('FmtValue', _Value)]


def _counter(path):
    """{instance name: value} of a counter with a wildcard; raises OSError when PDH refuses"""
    global _pdh
    if _pdh is None:
        _pdh = ctypes.WinDLL('pdh')
    query, counter = ctypes.c_void_p(), ctypes.c_void_p()

    def ok(code, what):
        if code & 0xFFFFFFFF:
            raise OSError('%s: 0x%08X' % (what, code & 0xFFFFFFFF))

    ok(_pdh.PdhOpenQueryW(None, None, ctypes.byref(query)), 'PdhOpenQuery')
    try:
        ok(_pdh.PdhAddEnglishCounterW(query, path, None, ctypes.byref(counter)), 'PdhAddEnglishCounter ' + path)
        ok(_pdh.PdhCollectQueryData(query), 'PdhCollectQueryData')
        size, count = wintypes.DWORD(0), wintypes.DWORD(0)
        large = 0x00000400  # PDH_FMT_LARGE
        code = _pdh.PdhGetFormattedCounterArrayW(counter, large, ctypes.byref(size), ctypes.byref(count), None) & 0xFFFFFFFF
        if code != 0x800007D2:  # PDH_MORE_DATA
            raise OSError('PdhGetFormattedCounterArray: 0x%08X' % code)
        buffer = ctypes.create_string_buffer(size.value)
        ok(_pdh.PdhGetFormattedCounterArrayW(counter, large, ctypes.byref(size), ctypes.byref(count), buffer), 'PdhGetFormattedCounterArray')
        items = ctypes.cast(buffer, ctypes.POINTER(_Item))
        return {items[i].szName: items[i].FmtValue.largeValue for i in range(count.value) if items[i].FmtValue.CStatus in (0, 1)}
    finally:
        _pdh.PdhCloseQuery(query)


def _card_luids():
    """the LUIDs (low parts) DirectX gave the adapter with the most memory of its own; an adapter has one per boot, the registry
    keeps some old ones"""
    import winreg
    found = []
    with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, r'SOFTWARE\Microsoft\DirectX') as root:
        for i in range(winreg.QueryInfoKey(root)[0]):
            try:
                with winreg.OpenKey(root, winreg.EnumKey(root, i)) as k:
                    found.append((int(winreg.QueryValueEx(k, 'DedicatedVideoMemory')[0]), int(winreg.QueryValueEx(k, 'AdapterLuid')[0]) & 0xFFFFFFFF))
            except OSError:
                continue
    most = max(m for m, _ in found)
    return {luid for m, luid in found if m == most}


def card_dedicated_mb():
    """the whole card's dedicated memory in use, MB; raises OSError / ValueError when it cannot be read"""
    global _adapter
    values = _counter(r'\GPU Adapter Memory(*)\Dedicated Usage')
    if _adapter not in values:
        luids = _card_luids()
        mine = [n for n in values if (lambda m: m and int(m.group(1), 16) in luids)(re.search(r'luid_0x[0-9A-Fa-f]+_0x([0-9A-Fa-f]+)', n))]
        if not mine:
            raise ValueError('the card is not among the adapters counted (%s)' % ', '.join(sorted(values)))
        _adapter = mine[0]
    return int(values[_adapter] // MB)


def dedicated_by_pid():
    """{pid: MB of dedicated memory} of every process; raises OSError when it cannot be read"""
    out = {}
    for name, value in _counter(r'\GPU Process Memory(*)\Dedicated Usage').items():
        m = re.match(r'pid_(\d+)_', name)
        if m:
            out[int(m.group(1))] = out.get(int(m.group(1)), 0) + int(value // MB)
    return out


if __name__ == '__main__':
    import time
    t = time.time()
    print('整卡专用显存 %d MB（%s），读一次 %.0f ms' % (card_dedicated_mb(), _adapter, 1000 * (time.time() - t)))
    by = dedicated_by_pid()
    print('各进程之和 %d MB，前 8 个：' % sum(by.values()))
    for pid, mb in sorted(by.items(), key=lambda x: -x[1])[:8]:
        print('  %7d  %6d MB' % (pid, mb))
