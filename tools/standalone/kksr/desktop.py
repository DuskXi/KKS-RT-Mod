"""A process started on a desktop of its own (2026-12-12, seen: a browser's video stutters and jumps the moment an instance
starts, with nothing at its limit). An instance's window used to come up on the desktop the user looks at - borderless, the screen's
size - and was pushed under the others up to half a second later; some 14 s on the game makes itself a full-screen window, and the
bot puts it back. Each time the screen was covered, the display's composition changed under the video.

Windows keeps several desktops in one logon session (CreateDesktop; the lock screen is one). A process started with one named
(STARTUPINFO.lpDesktop) makes its windows there: never on the user's screen, never in front, never with the focus. Direct3D works
there as for a covered window. The desktop lives as long as a process on it or a handle to it.
"""
import ctypes
import subprocess
import time
from ctypes import wintypes

NAME = 'kksr'
_user32 = ctypes.WinDLL('user32', use_last_error=True)
_kernel32 = ctypes.WinDLL('kernel32', use_last_error=True)
_desktop = None


class _Startup(ctypes.Structure):
    _fields_ = [('cb', wintypes.DWORD), ('lpReserved', wintypes.LPWSTR), ('lpDesktop', wintypes.LPWSTR), ('lpTitle', wintypes.LPWSTR)] + [
        (n, wintypes.DWORD) for n in ('dwX', 'dwY', 'dwXSize', 'dwYSize', 'dwXCountChars', 'dwYCountChars', 'dwFillAttribute', 'dwFlags')] + [
        ('wShowWindow', wintypes.WORD), ('cbReserved2', wintypes.WORD), ('lpReserved2', ctypes.c_void_p), ('hStdInput', wintypes.HANDLE),
        ('hStdOutput', wintypes.HANDLE), ('hStdError', wintypes.HANDLE)]


class _Info(ctypes.Structure):
    _fields_ = [('hProcess', wintypes.HANDLE), ('hThread', wintypes.HANDLE), ('dwProcessId', wintypes.DWORD), ('dwThreadId', wintypes.DWORD)]


_user32.CreateDesktopW.restype = wintypes.HANDLE
_user32.CreateDesktopW.argtypes = [wintypes.LPCWSTR, wintypes.LPCWSTR, ctypes.c_void_p, wintypes.DWORD, wintypes.DWORD, ctypes.c_void_p]
_kernel32.CreateProcessW.argtypes = [wintypes.LPCWSTR, wintypes.LPWSTR, ctypes.c_void_p, ctypes.c_void_p, wintypes.BOOL, wintypes.DWORD,
                                     ctypes.c_void_p, wintypes.LPCWSTR, ctypes.POINTER(_Startup), ctypes.POINTER(_Info)]
_kernel32.GetExitCodeProcess.argtypes = [wintypes.HANDLE, ctypes.POINTER(wintypes.DWORD)]
_kernel32.WaitForSingleObject.argtypes = [wintypes.HANDLE, wintypes.DWORD]
_kernel32.TerminateProcess.argtypes = [wintypes.HANDLE, wintypes.UINT]
_kernel32.CloseHandle.argtypes = [wintypes.HANDLE]


class Process:
    """what launch.py uses of subprocess.Popen: pid, poll(), wait(timeout), kill(), returncode"""

    def __init__(self, handle, pid, args):
        self._handle, self.pid, self.args, self.returncode = handle, pid, args, None

    def poll(self):
        if self.returncode is None and _kernel32.WaitForSingleObject(self._handle, 0) == 0:
            code = wintypes.DWORD()
            _kernel32.GetExitCodeProcess(self._handle, ctypes.byref(code))
            self.returncode = code.value
        return self.returncode

    def wait(self, timeout=None):
        end = None if timeout is None else time.time() + timeout
        while self.poll() is None:
            left = 1000 if end is None else int(max(0, min(1, end - time.time())) * 1000)
            if end is not None and left == 0:
                raise subprocess.TimeoutExpired(self.args, timeout)
            _kernel32.WaitForSingleObject(self._handle, left)
        return self.returncode

    def kill(self):
        if self.poll() is None:
            _kernel32.TerminateProcess(self._handle, 1)

    terminate = kill

    def __del__(self):
        try:
            _kernel32.CloseHandle(self._handle)
        except Exception:  # noqa: BLE001 - the interpreter going down
            pass


def start(args, cwd=None, env=None, creationflags=0):
    """args started on the desktop NAME (made if it is not there); raises OSError when Windows refuses"""
    global _desktop
    if not _desktop:
        _desktop = _user32.CreateDesktopW(NAME, None, None, 0, 0x10000000, None)  # GENERIC_ALL; opened when it is there already
        if not _desktop:
            raise ctypes.WinError(ctypes.get_last_error())
    startup, info = _Startup(), _Info()
    startup.cb = ctypes.sizeof(startup)
    startup.lpDesktop = 'WinSta0\\' + NAME
    block = None
    if env is not None:
        text = ''.join('%s=%s\0' % (k, v) for k, v in sorted(env.items(), key=lambda kv: kv[0].upper()) if k and '=' not in k[1:]) + '\0'
        block = ctypes.create_unicode_buffer(text, len(text))
    line = ctypes.create_unicode_buffer(subprocess.list2cmdline(args))
    if not _kernel32.CreateProcessW(None, line, None, None, False, creationflags | 0x00000400, block, cwd, ctypes.byref(startup), ctypes.byref(info)):
        raise ctypes.WinError(ctypes.get_last_error())
    _kernel32.CloseHandle(info.hThread)
    return Process(info.hProcess, info.dwProcessId, args)


def windows_on_screen(pid):
    """the visible windows of a process on the desktop this one runs on (the user's): [(handle, (left, top, right, bottom))]"""
    found = []
    proc = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)

    def each(hwnd, _):
        owner = wintypes.DWORD()
        _user32.GetWindowThreadProcessId(hwnd, ctypes.byref(owner))
        if owner.value == pid and _user32.IsWindowVisible(hwnd):
            r = wintypes.RECT()
            _user32.GetWindowRect(hwnd, ctypes.byref(r))
            found.append((hwnd, (r.left, r.top, r.right, r.bottom)))
        return True

    _user32.EnumWindows(proc(each), 0)
    return found
