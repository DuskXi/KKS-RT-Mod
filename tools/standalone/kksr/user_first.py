"""The user's own KKS has the machine to itself (2026-12-13: fully exclusive, a level of its own above the truly heavy
jobs; that evening 1 - 3 instances beside it took a Free H from 45 - 50 to 21 - 24 frames a second).

One level above heavy. While a KoikatsuSunshine / CharaStudio that is not ours runs (no -rtbot, no -kksr in its command line), and
for AFTER_S after it is gone (it may be opened again at once):
  - every instance ends its game within seconds and lets go of its slot and lock; its script runs again from its beginning when the
    user has stopped (give_way.py: UserNeedsMemory, a half result never passes for a whole one);
  - nothing new starts: instances, heavy ones too (launch.py), offline GPU programs (gpu_slot.py: the running one is ended and
    run again), the queue of the render lock (with_lock.ps1, run_jobs.ps1);
  - the guard (one process for all lines, started by whoever starts something) ends what is left after GRACE_S: instances left
    serving without a script, pooled ones, those of a checkout that does not know this rule yet; and puts running compilers at idle
    priority on the E cores until the user stops.
The same for any other game that is one for certain (usergame.sure: full screen in front and drawing, or 1.5 GB of video memory and
drawing, or named with + in G:\\.kksr_slots\\user_games.txt): the guard looks every OTHERS_S and notes it for all (SEEN), with the
reason, which every waiting script prints - a wrong one is put right with a line -Name.exe in that file. What is only suspected
keeps the softer rule (one instance, below normal, room left on the card: launch.py, give_way.py).

    user_first.playing()   # the user's KKS runs now: [(pid, name)]   (a few ms: no PowerShell)
    user_first.held()      # now, or less than AFTER_S ago
    python tools/standalone/kksr/user_first.py            # what it sees
    KKSR_USER_FIRST=0      # a script that must run beside the user's game: only with the user's word

Test stand-in: KKSR_USER_FIRST_TEST=<file holding a pid>: that process is "the user's game", the file's folder holds the state, and
nobody outside the processes with this variable is touched.
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import ctypes
import json
import os
import subprocess
import sys
import time
from ctypes import wintypes

AFTER_S = float(os.environ.get('KKSR_USER_FIRST_AFTER_S', '') or 120)
OTHERS_S = 8.0
FRESH_S = 20.0  # another game's note holds this long: the guard writes it again every OTHERS_S
VERSION = 3  # a guard of an older one gives its place to this (3: the guard has a hidden console, no windows flash)
GRACE_S = 6.0  # what the sessions' own watchers need; then the guard ends what is left
NAMES = ('koikatsusunshine.exe', 'charastudio.exe')
HERE = os.path.dirname(os.path.abspath(__file__))
TEST = os.environ.get('KKSR_USER_FIRST_TEST') or None
STATE = os.path.dirname(os.path.abspath(TEST)) if TEST else kks_paths.state(r'.kksr_slots')
SEEN = os.path.join(STATE, 'user_first_seen')     # one line: when the user's game was last seen (Unix seconds), pid, name | why
GUARD = os.path.join(STATE, 'user_first_guard')   # the guard's pid
LOG = os.path.join(STATE, 'user_first.log')
E_CORES = 0x7FFF0000  # the builds' (logical 16 - 30, as build.ps1)

_k = ctypes.WinDLL('kernel32', use_last_error=True)
_nt = ctypes.WinDLL('ntdll')
_k.CreateToolhelp32Snapshot.restype = wintypes.HANDLE
_k.OpenProcess.restype = wintypes.HANDLE
_k.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
for _f in (_k.CloseHandle, _k.SetPriorityClass, _k.GetPriorityClass, _k.SetProcessAffinityMask):
    _f.argtypes = {'SetPriorityClass': [wintypes.HANDLE, wintypes.DWORD], 'SetProcessAffinityMask': [wintypes.HANDLE, ctypes.c_size_t]}.get(_f.__name__, [wintypes.HANDLE])


class _Entry(ctypes.Structure):
    _fields_ = [('dwSize', wintypes.DWORD), ('cntUsage', wintypes.DWORD), ('pid', wintypes.DWORD), ('heap', ctypes.c_void_p), ('module', wintypes.DWORD),
                ('threads', wintypes.DWORD), ('parent', wintypes.DWORD), ('priority', wintypes.LONG), ('flags', wintypes.DWORD), ('exe', wintypes.WCHAR * 260)]


def processes():
    """[(pid, parent, name)] of every process"""
    out = []
    h = wintypes.HANDLE(_k.CreateToolhelp32Snapshot(2, 0))
    e = _Entry()
    e.dwSize = ctypes.sizeof(e)
    ok = _k.Process32FirstW(h, ctypes.byref(e))
    while ok:
        out.append((e.pid, e.parent, e.exe))
        ok = _k.Process32NextW(h, ctypes.byref(e))
    _k.CloseHandle(h)
    return out


def started(pid):
    """when a process was made (FILETIME, 100 ns), 0 when it cannot be read"""
    h = _k.OpenProcess(0x1000, False, int(pid))
    if not h:
        return 0
    try:
        t = [ctypes.c_ulonglong() for _ in range(4)]
        return t[0].value if _k.GetProcessTimes(wintypes.HANDLE(h), *(ctypes.byref(x) for x in t)) else 0
    finally:
        _k.CloseHandle(h)


def tree(roots, procs=None, when=started):
    """the roots and every process made under them. By parent AND time: Windows gives a dead parent's number to another process, and
    then strangers look like its children (2026-12-13: an ASUS tool "under" a Unity)"""
    children = {}
    for pid, parent, _ in procs if procs is not None else processes():
        children.setdefault(parent, []).append(pid)
    out, todo = [], list(roots)
    while todo:
        pid = todo.pop()
        if pid in out:
            continue
        out.append(pid)
        made = when(pid)
        todo.extend(c for c in children.get(pid, []) if c != pid and made and when(c) >= made)
    return out


def command_line(pid):
    """a process's command line, None when it cannot be read (gone, ending, or another user's)"""
    h = _k.OpenProcess(0x1000, False, int(pid))  # PROCESS_QUERY_LIMITED_INFORMATION
    if not h:
        return None
    try:
        buf = ctypes.create_string_buffer(70000)
        size = ctypes.c_ulong()
        if _nt.NtQueryInformationProcess(wintypes.HANDLE(h), 60, buf, len(buf), ctypes.byref(size)) != 0:  # ProcessCommandLineInformation
            return None
        n = ctypes.cast(buf, ctypes.POINTER(ctypes.c_ushort))[0]
        return ctypes.string_at(ctypes.addressof(buf) + 16, n).decode('utf-16-le', 'replace')
    finally:
        _k.CloseHandle(h)


_unread = {}  # pid -> when its command line could first not be read: ours are unreadable while they end, the user's for good
_known = set()  # pids once read as ours


def _slot_games():
    """the games the slots name: ours, whatever can be read of them"""
    out = set()
    try:
        for n in os.listdir(kks_paths.state(r'.kksr_slots')):
            if n.endswith('.json'):
                try:
                    with open(os.path.join(kks_paths.state(r'.kksr_slots'), n), encoding='utf-8') as f:
                        out.add(json.load(f).get('game'))
                except (OSError, ValueError):
                    pass
    except OSError:
        pass
    return out


def kks():
    """([the user's (pid, name)], [ours (pid, command line)]) of the KKS processes running"""
    users, ours, unread = [], [], set()
    for pid, _, name in processes():
        if name.lower() not in NAMES:
            continue
        line = command_line(pid)
        if line is None:
            unread.add(pid)
            if time.time() - _unread.setdefault(pid, time.time()) > 5 and pid not in _known and pid not in _slot_games():
                users.append((pid, name))
        elif '-kksr' in line or '-rtbot' in line:
            ours.append((pid, line))
            _known.add(pid)
        else:
            users.append((pid, name))
    for pid in set(_unread) - unread:
        _unread.pop(pid, None)
    return users, ours


def on():
    return os.environ.get('KKSR_USER_FIRST', '1') != '0'


def playing():
    """the user's game running now: [(pid, name, why)]: their KKS, read here; another, as the guard noted it. Noted for all (SEEN)"""
    if not on():
        return []
    if TEST:
        try:
            with open(TEST, encoding='utf-8') as f:
                pid = int(f.read().split()[0])
            users = [(p, n, '测试替身') for p, _, n in processes() if p == pid]
        except (OSError, ValueError, IndexError):
            users = []
    else:
        users = [(p, n, '用户的 KKS') for p, n in kks()[0]]
    if not users:
        seen, pid, name, why = _note()
        return [(pid, name, why)] if why not in ('', '用户的 KKS', '测试替身') and time.time() - seen < FRESH_S and _alive(pid) else []
    note(users[0])
    return users


def note(user):
    """(pid, name, why) written down for all, at most once a second"""
    try:
        if time.time() - _note()[0] > 1:
            with open('%s.%d' % (SEEN, os.getpid()), 'w', encoding='utf-8') as f:
                f.write('%.1f %d %s|%s' % (time.time(), user[0], user[1], user[2]))
            os.replace('%s.%d' % (SEEN, os.getpid()), SEEN)
    except OSError:
        pass


def _note():
    """(when, pid, name, why) of the last game seen"""
    try:
        with open(SEEN, encoding='utf-8-sig') as f:
            when, pid, rest = f.read().strip().split(' ', 2)
        name, _, why = rest.partition('|')
        return float(when), int(pid), name, why
    except (OSError, ValueError):
        return 0.0, 0, '', ''


def held():
    """everything waits: the user plays, or stopped less than AFTER_S ago. A text to print, or ''"""
    if not on():
        return ''
    users = playing()
    if users:
        return '用户在玩（%s），全部等待' % describe(users)
    seen, _, name, _ = _note()
    left = AFTER_S - (time.time() - seen)
    return '用户刚退出游戏（%s），再等 %d 秒' % (name, left) if 0 < left <= AFTER_S else ''


def describe(users):
    return '；'.join('%s，进程 %d，判断依据：%s' % (n, p, w) for p, n, w in users)


def wait(say, every=2.0):
    """returns once nothing holds; the seconds waited"""
    start = time.time()
    told = ''
    while True:
        text = held()
        if not text:
            return time.time() - start
        if text[:4] != told[:4]:
            print('%s: %s' % (say, text), flush=True)
            told = text
        time.sleep(every)


def log(text):
    try:
        with open(LOG, 'a', encoding='utf-8') as f:
            f.write('%s %s\n' % (time.strftime('%Y-%m-%d %H:%M:%S'), text))
    except OSError:
        pass


def end(pid):
    """a process of ours ended at once (taskkill itself took 1 - 3 s to start on a machine full of compilers)"""
    h = _k.OpenProcess(0x0001, False, int(pid))  # PROCESS_TERMINATE
    if h:
        ok = _k.TerminateProcess(wintypes.HANDLE(h), 1)
        _k.CloseHandle(h)
        if ok:
            return
    subprocess.call(['taskkill', '/PID', str(pid), '/F'], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)


# ---- the guard

def compilers(procs=None, line=command_line, when=started):
    """the pids of the projects' compilers running: a batch-mode Unity with everything under it, and compilers working for a checkout"""
    procs = procs if procs is not None else processes()
    todo = []
    for p, n in ((p, n.lower()) for p, _, n in procs):
        if n == 'unity.exe' and '-batchmode' in (line(p) or '').lower():
            todo.append(p)
        elif n in ('dxc.exe', 'fxc.exe', 'cl.exe', 'link.exe', 'csc.exe', 'rustc.exe', 'cargo.exe') and 'kks_bridge' in (line(p) or '').lower():
            todo.append(p)
    return set(tree(todo, procs, when))


def quieten(pids, before):
    """idle priority, E cores only; what they had is kept in `before` (pid -> class)"""
    for pid in pids:
        if pid in before:
            continue
        h = _k.OpenProcess(0x0200 | 0x1000, False, pid)
        if not h:
            continue
        had = _k.GetPriorityClass(h)
        if _k.SetPriorityClass(h, 0x40):  # IDLE_PRIORITY_CLASS
            before[pid] = had
        if os.cpu_count() == 32:
            _k.SetProcessAffinityMask(h, E_CORES)
        _k.CloseHandle(h)


def restore(before):
    for pid, had in list(before.items()):
        h = _k.OpenProcess(0x0200 | 0x1000, False, pid)
        if h:
            if _k.GetPriorityClass(h) == 0x40 and had:
                _k.SetPriorityClass(h, had)
            _k.CloseHandle(h)
    before.clear()


def _alive(pid):
    return any(p == pid for p, _, _ in processes())


def guard():
    """one for all lines: ends when nothing of ours has run or waited for 2 minutes"""
    with open(GUARD, 'w', encoding='utf-8') as f:
        f.write('%d %d' % (os.getpid(), VERSION))
    log('看守开始（进程 %d，第 %d 版）' % (os.getpid(), VERSION))
    since, before, idle = None, {}, time.time()
    # 2026-12-13 (06:28: the drive under the slots folder dropped out - "No such device"): while that folder cannot be read the
    # guard asks nothing of it, once a minute only, and ends after 10 minutes of it; a request a second went to a failing disk
    lost = None
    import threading
    threading.Thread(target=_others, name='others', daemon=True).start()
    while True:
        try:
            os.listdir(STATE)
            lost = None
        except OSError:
            lost = lost or time.time()
            if time.time() - lost > 600:
                return
            time.sleep(60)
            continue
        try:
            with open(GUARD, encoding='utf-8') as f:
                if f.read().split()[0] != str(os.getpid()):
                    return  # a newer one took over
            users = playing()
            if users:
                if since is None:
                    since = time.time()
                    log('用户的游戏，全部让出：%s' % describe(users))
                if not TEST:
                    quieten(compilers(), before)
                    if time.time() - since > GRACE_S:
                        for pid, line in kks()[1]:
                            log('结束没有自己让位的实例 %d：%s' % (pid, line[:160]))
                            end(pid)
            else:
                if since is not None:
                    log('用户的游戏退出，玩了 %.0f 分钟；降过优先级的编译进程 %d 个' % ((time.time() - since) / 60, len(before)))
                    since = None
                if before and not held():
                    restore(before)
                if kks()[1] or before or held() or _work():
                    idle = time.time()
                if time.time() - idle > 120:
                    log('看守结束：没有实例，也没有排队的')
                    return
        except Exception as e:  # noqa: BLE001 - the guard goes on
            log('看守出错，继续：%r' % e)
        time.sleep(1.0)


def _others():
    """the user's other games, every OTHERS_S (a reading of the performance counters, about 2 s): the certain ones noted for all"""
    import usergame
    told = None
    while True:
        try:
            games = usergame.user_games()
            certain = [g for g in games if g.get('sure') and g['name'].lower() not in NAMES]
            if certain:
                g = certain[0]
                why = '%s，显存 %d MB，3D %.0f %%' % (g['why'], g['mb'], g['engine3d'])
                if time.time() - _note()[0] > 1:
                    note((g['pid'], g['name'], why))
            said = sorted('%s（%s）：%s' % (g['name'], g['why'], '确定，全停' if g.get('sure') else '可疑，减到一个') for g in games)
            if said != told:
                told = said
                log('看到：%s' % ('；'.join(said) or '没有游戏'))
        except Exception as e:  # noqa: BLE001
            log('查别的游戏出错，继续：%r' % e)
        time.sleep(OTHERS_S)


def _work():
    """slots taken or waited for"""
    for d in (kks_paths.state(r'.kksr_slots'), kks_paths.state(r'.kksr_slots\waiting')):
        try:
            if any(n.endswith('.json') for n in os.listdir(d)):
                return True
        except OSError:
            pass
    return False


def start_guard():
    """the guard started unless it runs (asked by every start of ours)"""
    if not on() or TEST:
        return
    try:
        with open(GUARD, encoding='utf-8') as f:
            pid, version = (f.read().split() + ['1'])[:2]
        if 'user_first.py' in (command_line(int(pid)) or '') and int(version) >= VERSION:
            return
    except (OSError, ValueError):
        pass
    subprocess.Popen([sys.executable, os.path.abspath(__file__), '--guard'], cwd=HERE, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                     stderr=subprocess.DEVNULL, creationflags=0x08000000 | 0x00000200)  # CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP (2026-12-13: a hidden console of its own - with none, each console program it starts opened a window on the user's desktop)


if __name__ == '__main__':
    if sys.argv[1:] == ['--guard']:
        guard()
    else:
        sys.stdout.reconfigure(encoding='utf-8')
        t = time.perf_counter()
        users, ours = kks()
        print('用户的 KKS：%s；我们的：%s（读取 %.1f ms）' % (users, [p for p, _ in ours], (time.perf_counter() - t) * 1000))
        print('现在：%s；编译进程 %d 个' % (held() or '没有人玩，可以开', len(compilers())))
