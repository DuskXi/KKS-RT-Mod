"""Is the user playing? Any game, not a list of names (2026-11-18: Endfield was played beside the lines'
runs and the old rule - KoikatsuSunshine / CharaStudio only - did not see it).

    import usergame
    usergame.user_games()          # [{'pid', 'name', 'why', 'mb', 'engine3d'}] the user's games running now (cached 10 s)
    usergame.user_game_running()   # bool
    usergame.set_gpu_priority(pid, 'below_normal')   # the process's GPU scheduling priority class (D3DKMT)

    python tools/standalone/kksr/usergame.py           # what it sees now, with every process using the GPU and why

A process is the user's game when it is not ours and not on the exclusion list, and
  - it owns the foreground window and draws with the 3D engine (at least 5 %) or its window covers its monitor, or
  - it uses the 3D engine at least 15 %, or holds at least 768 MB of dedicated video memory while drawing (3D at least 2 %):
    a game in the background (a tool holding memory but not drawing - MAA, 1 GB at 0.5 % - is not), or
  - the list file names it with + (always counts while running).
Ours: KoikatsuSunshine / CharaStudio started with -kksr / -rtbot (instances, bot runs: without them it is the user's KKS,
as before), the programs in the video memory slots (gpu_slot) and their children, this process's children, and anything
started from the projects folder (the lines' tools: C:\\Users\\...\\project\\..., built test programs).
Excluded (never a game): the desktop and shell, browsers, wallpapers, overlays and recorders, chat, editors and terminals,
Python, compilers, video players (EXCLUDED below), and the list file's - names.

2026-12-13: two degrees. The user's game has the machine to itself now (user_first.py), so a wrong guess stops every line: a music
player drawing its lyrics (cloudmusic.exe, 43 - 78 % "3D", 77 MB) had kept them at one instance for an hour. SURE (everything
stops) is only: their KKS; a + name; the foreground window covering its monitor and drawing (3D 5 %); or 1.5 GB of dedicated memory
while drawing at 10 %. The rest of the rules above is a suspicion: one instance at a time, as before. And only the big card's
engines and memory count (by its LUID): what draws on the processor's graphics takes nothing from us.

The list file G:\\.kksr_slots\\user_games.txt (made with a header when missing; the user may edit it):
    +SomeGame.exe     counts as the user's game whenever it runs
    -SomeTool.exe     never counts
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import ctypes
import json
import os
import subprocess
import sys
import time
from ctypes import wintypes

SLOTS = kks_paths.state(r'.kksr_slots')
LIST_FILE = os.path.join(SLOTS, 'user_games.txt')
HERE = os.path.dirname(os.path.abspath(__file__))
PROJECTS = os.path.normcase(os.path.dirname(os.path.dirname(os.path.dirname(os.path.dirname(HERE)))))  # the checkouts' parent
DEDICATED_MB = 768
ENGINE_BACKGROUND = 15.0
ENGINE_FOREGROUND = 5.0
SURE_MB, SURE_ENGINE = 1536, 10.0  # 2026-12-13: a game for certain, wherever its window is
ENGINE_WITH_MEMORY = 2.0  # 11-18: MAA (a game's helper tool) held 1 GB at 0.5 % 3D - memory alone is not playing

EXCLUDED = {n.lower() for n in (
    # the system, the shell, the desktop
    'system', 'idle', 'registry', 'dwm.exe', 'csrss.exe', 'winlogon.exe', 'explorer.exe', 'searchhost.exe', 'searchapp.exe',
    'startmenuexperiencehost.exe', 'shellexperiencehost.exe', 'textinputhost.exe', 'applicationframehost.exe', 'lockapp.exe',
    'widgets.exe', 'phoneexperiencehost.exe', 'gamebar.exe', 'gamebarftserver.exe', 'systemsettings.exe', 'taskmgr.exe',
    'ctfmon.exe', 'sihost.exe', 'fontdrvhost.exe', 'audiodg.exe', 'svchost.exe', 'runtimebroker.exe', 'smartscreen.exe',
    # browsers and web views
    'chrome.exe', 'msedge.exe', 'msedgewebview2.exe', 'firefox.exe', 'brave.exe', 'opera.exe', 'vivaldi.exe', 'iexplore.exe',
    # wallpapers
    'wallpaper32.exe', 'wallpaper64.exe', 'webwallpaper32.exe', 'wallpaperservice32.exe', 'lively.exe', 'livelywpf.exe',
    # overlays, recorders, launchers' helpers, GPU tools
    'nvidia share.exe', 'nvidia overlay.exe', 'nvcontainer.exe', 'nvsphelper64.exe', 'nvidia app.exe', 'nvidia-smi.exe',
    'gameoverlayui.exe', 'steamwebhelper.exe', 'steam.exe', 'epicgameslauncher.exe', 'eadesktop.exe', 'ubisoftconnect.exe',
    'obs64.exe', 'obs32.exe', 'rtss.exe', 'msiafterburner.exe', 'radeonsoftware.exe', 'amdrsserv.exe',
    # chat, editors, terminals, this app
    'discord.exe', 'telegram.exe', 'qq.exe', 'wechat.exe', 'weixin.exe', 'slack.exe', 'teams.exe', 'ms-teams.exe',
    'claude.exe', 'code.exe', 'cursor.exe', 'devenv.exe', 'rider64.exe', 'windowsterminal.exe', 'openconsole.exe',
    'conhost.exe', 'powershell.exe', 'pwsh.exe', 'cmd.exe', 'bash.exe', 'mintty.exe',
    # Python, compilers, engines' editors
    'python.exe', 'pythonw.exe', 'py.exe', 'cargo.exe', 'rustc.exe', 'csc.exe', 'msbuild.exe', 'cl.exe', 'link.exe',
    'unity.exe', 'unity hub.exe', 'unitycrashhandler64.exe', 'blender.exe',
    # video players
    'vlc.exe', 'mpv.exe', 'potplayermini64.exe', 'potplayermini.exe', 'mpc-hc64.exe', 'mpc-be64.exe', 'wmplayer.exe',
    'video.ui.exe', 'microsoft.media.player.exe', 'potplayer.exe', 'potplayer64.exe', 'mpc-hc.exe', 'mpc-be.exe', 'kmplayer.exe',
    'kmplayer64.exe', 'smplayer.exe', 'kodi.exe', 'plex.exe', 'plexmediaplayer.exe', 'jellyfinmediaplayer.exe', 'stremio.exe', 'gom.exe',
    'qqlive.exe', 'qyclient.exe', 'qiyi.exe', 'youkudesktop.exe', 'mgtv.exe', 'bilibili.exe', '哔哩哔哩.exe', 'douyin.exe',
    'xmp.exe', 'splayer.exe', 'baofeng.exe', 'stormplayer.exe',
    # music players (2026-12-13: cloudmusic.exe, 43 - 78 % "3D", taken for a game)
    'cloudmusic.exe', 'cloudmusic_reporter.exe', 'qqmusic.exe', 'kugou.exe', 'kwmusic.exe', 'kuwo.exe', 'spotify.exe', 'itunes.exe',
    'applemusic.exe', 'amplibraryagent.exe', 'foobar2000.exe', 'musicbee.exe', 'aimp.exe', 'winamp.exe', 'tidal.exe', 'deezer.exe',
    'amazon music.exe', 'youtube music.exe', 'ytmdesktop.exe', 'lx-music-desktop.exe', 'dopamine.exe', 'vmusic.exe', 'migumusic.exe',
    # our own: video memory held beside a test run (tools/vram/pressure.py)
    'vram_hold.exe',
)}

LIST_HEADER = """# Which programs count as "the user is playing" for the standalone renderer's scheduling (tools/standalone/kksr/usergame.py).
# Any game is found by itself (the foreground window drawing in 3D or covering the screen, or a lot of video memory / 3D
# engine use); this file only corrects it. One name a line:
#   +SomeGame.exe     always counts as the user's game while it runs
#   -SomeTool.exe     never counts
"""

_cache = [0.0, []]


def _list_file():
    plus, minus = set(), set()
    try:
        if not os.path.exists(LIST_FILE):
            os.makedirs(SLOTS, exist_ok=True)
            with open(LIST_FILE, 'w', encoding='utf-8') as f:
                f.write(LIST_HEADER)
        with open(LIST_FILE, encoding='utf-8') as f:
            for line in f:
                line = line.strip()
                if len(line) > 1 and line[0] in '+-':
                    (plus if line[0] == '+' else minus).add(line[1:].strip().lower())
    except OSError:
        pass
    return plus, minus


_luid = [None]


def big_card():
    """'luid_0x........_0x........' of the adapter with the most memory of its own, as the performance counters name it; '' unread"""
    if _luid[0] is None:
        _luid[0] = ''
        try:
            class Desc(ctypes.Structure):  # DXGI_ADAPTER_DESC1
                _fields_ = [('name', ctypes.c_wchar * 128), ('ids', wintypes.UINT * 4), ('dedicated', ctypes.c_size_t), ('system', ctypes.c_size_t),
                            ('shared', ctypes.c_size_t), ('low', wintypes.DWORD), ('high', wintypes.LONG), ('flags', wintypes.UINT)]
            iid = (ctypes.c_ubyte * 16)(0x78, 0xae, 0x0a, 0x77, 0x6f, 0xf2, 0xba, 0x4d, 0xa8, 0x29, 0x25, 0x3c, 0x83, 0xd1, 0xb3, 0x87)  # IDXGIFactory1
            factory = ctypes.c_void_p()
            if ctypes.WinDLL('dxgi').CreateDXGIFactory1(iid, ctypes.byref(factory)) == 0:
                table = lambda o: ctypes.cast(ctypes.cast(o, ctypes.POINTER(ctypes.c_void_p))[0], ctypes.POINTER(ctypes.c_void_p))  # noqa: E731
                call = lambda o, i, *t: ctypes.WINFUNCTYPE(ctypes.c_long, ctypes.c_void_p, *t)(table(o)[i])  # noqa: E731
                best, i = 0, 0
                while True:
                    a = ctypes.c_void_p()
                    if call(factory, 12, wintypes.UINT, ctypes.c_void_p)(factory, i, ctypes.byref(a)) != 0:
                        break
                    d = Desc()
                    if call(a, 10, ctypes.c_void_p)(a, ctypes.byref(d)) == 0 and d.dedicated > best:
                        best, _luid[0] = d.dedicated, 'luid_0x%08x_0x%08x' % (d.high & 0xffffffff, d.low)
                    call(a, 2)(a)
                    i += 1
                call(factory, 2)(factory)
        except (OSError, AttributeError, ValueError):
            pass
    return _luid[0]


_PS = r"""
$ErrorActionPreference = 'SilentlyContinue'
Get-CimInstance Win32_Process | ForEach-Object { 'P|{0}|{1}|{2}|{3}|{4}' -f $_.ProcessId, $_.ParentProcessId, $_.Name, $_.ExecutablePath, (($_.CommandLine -replace '\|', ' ') -replace '[\r\n]', ' ') }
$c = Get-Counter -Counter '\GPU Process Memory(*)\Dedicated Usage','\GPU Engine(*engtype_3D)\Utilization Percentage','\GPU Engine(*engtype_Compute)\Utilization Percentage'
if ($c) { $c.CounterSamples | Where-Object { $_.CookedValue -gt 0 } | ForEach-Object { 'C|{0}|{1}|{2}' -f $_.Path.Split('\')[-1], $_.InstanceName, $_.CookedValue } }
"""


def snapshot():
    """{pid: {'pid', 'ppid', 'name', 'exe', 'cmd', 'mb', 'engine3d'}} of every process (one PowerShell call, about 2 s)"""
    procs, card = {}, big_card()
    try:
        out = subprocess.run(['powershell', '-NoProfile', '-Command', _PS], capture_output=True, text=True, timeout=40,
                             encoding='utf-8', errors='replace',
                             creationflags=0x08000000).stdout  # CREATE_NO_WINDOW: asked from a program without a console, no window opens
    except (OSError, subprocess.SubprocessError):
        return procs
    for line in out.splitlines():
        parts = line.split('|')
        if parts[0] == 'P' and len(parts) >= 6:
            try:
                pid = int(parts[1])
                procs[pid] = {'pid': pid, 'ppid': int(parts[2] or 0), 'name': parts[3], 'exe': parts[4], 'cmd': '|'.join(parts[5:]),
                              'mb': 0.0, 'engine3d': 0.0, 'compute': 0.0}
            except ValueError:
                pass
    for line in out.splitlines():
        parts = line.split('|')
        if parts[0] != 'C' or len(parts) < 4 or not parts[2].startswith('pid_'):
            continue
        if card and card not in parts[2].lower():
            continue  # another adapter (the processor's graphics)
        try:
            pid, value = int(parts[2].split('_')[1]), float(parts[3])
        except (ValueError, IndexError):
            continue
        p = procs.get(pid)
        if p is None:
            continue
        if parts[1].lower().startswith('dedicated'):
            if value / 2**20 <= 65536:  # 11-18: NVIDIA Overlay's counter read 1.4 TB - a bad reading, not memory
                p['mb'] += value / 2**20
        elif parts[2].lower().endswith('engtype_compute'):
            p['compute'] += value
        else:
            p['engine3d'] += value
    return procs


def _foreground():
    """(pid of the foreground window, whether that window covers its monitor)"""
    u = ctypes.windll.user32
    hwnd = u.GetForegroundWindow()
    if not hwnd:
        return 0, False
    pid = wintypes.DWORD()
    u.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
    rect = wintypes.RECT()
    u.GetWindowRect(hwnd, ctypes.byref(rect))

    class MONITORINFO(ctypes.Structure):
        _fields_ = [('cbSize', wintypes.DWORD), ('rcMonitor', wintypes.RECT), ('rcWork', wintypes.RECT), ('dwFlags', wintypes.DWORD)]
    mi = MONITORINFO()
    mi.cbSize = ctypes.sizeof(MONITORINFO)
    mon = u.MonitorFromWindow(hwnd, 2)  # MONITOR_DEFAULTTONEAREST
    full = False
    if mon and u.GetMonitorInfoW(mon, ctypes.byref(mi)):
        m = mi.rcMonitor
        full = rect.left <= m.left and rect.top <= m.top and rect.right >= m.right and rect.bottom >= m.bottom
    return pid.value, full


def _ours(procs):
    """the pids that are ours: instances / bot runs, slot programs and their children, this process's tree, the projects folder's"""
    roots = {os.getpid()}
    try:
        for n in os.listdir(SLOTS):
            if n.endswith('.json'):
                try:
                    with open(os.path.join(SLOTS, n), encoding='utf-8') as f:
                        r = json.load(f)
                    for k in ('game', 'owner'):
                        if r.get(k):
                            roots.add(int(r[k]))
                except (OSError, ValueError):
                    pass
    except OSError:
        pass
    # not this process's ancestors: they lead to the user's shell (explorer), whose children are the user's programs
    children = {}
    for q in procs.values():
        children.setdefault(q['ppid'], []).append(q['pid'])
    ours, todo = set(), list(roots)
    while todo:
        x = todo.pop()
        if x in ours:
            continue
        ours.add(x)
        todo.extend(children.get(x, []))
    for q in procs.values():
        name = q['name'].lower()
        if name in ('kksr.exe', 'kksrstudio.exe') or name in ('koikatsusunshine.exe', 'charastudio.exe') and ('-kksr' in q['cmd'] or '-rtbot' in q['cmd']):  # KKSR.exe: the standalone renderer's own program (12-13)
            ours.add(q['pid'])
        elif q['exe'] and os.path.normcase(q['exe']).startswith(PROJECTS + os.sep):
            ours.add(q['pid'])
    return ours


def classify(procs=None):
    """[(process, why or None)] for every process using the GPU, the foreground one and the listed ones"""
    procs = procs if procs is not None else snapshot()
    plus, minus = _list_file()
    fg, full = _foreground()
    ours = _ours(procs)
    out = []
    for q in procs.values():
        name = q['name'].lower()
        relevant = q['mb'] > 1 or q['engine3d'] > 0.1 or q['compute'] > 0.1 or q['pid'] == fg or name in plus
        if not relevant:
            continue
        why = None
        if name in plus:
            why = 'listed (+)'
        elif q['pid'] in ours or name in minus or name in EXCLUDED:
            why = None
        elif name in ('koikatsusunshine.exe', 'charastudio.exe'):
            why = "the user's KKS"
        elif q['pid'] == fg and (q['engine3d'] >= ENGINE_FOREGROUND or full):
            why = 'foreground, %s' % ('3D %.0f %%' % q['engine3d'] if q['engine3d'] >= ENGINE_FOREGROUND else 'full screen')
        elif q['mb'] >= DEDICATED_MB and q['engine3d'] >= ENGINE_WITH_MEMORY:
            why = '%.0f MB video memory, 3D %.0f %%' % (q['mb'], q['engine3d'])
        elif q['engine3d'] >= ENGINE_BACKGROUND:
            why = '3D %.0f %%' % q['engine3d']
        tag = 'ours' if q['pid'] in ours else 'excluded' if (name in minus or name in EXCLUDED) else ''
        out.append((dict(q, foreground=q['pid'] == fg, full=q['pid'] == fg and full, tag=tag), why))
    return out


def sure(q, why):
    """a game for certain (q, why: a row of classify): what stops every line; the rest of the user's games only thins ours out"""
    if not why:
        return False
    return why == 'listed (+)' or why == "the user's KKS" or \
        (q['foreground'] and q.get('full') and q['engine3d'] >= ENGINE_FOREGROUND) or (q['mb'] >= SURE_MB and q['engine3d'] >= SURE_ENGINE)


def user_games():
    """the user's games running now: [{'pid', 'name', 'why', 'mb', 'engine3d'}] (asked at most every 10 s)"""
    if time.time() - _cache[0] < 10:
        return _cache[1]
    games = [{'pid': q['pid'], 'name': q['name'], 'why': why, 'sure': sure(q, why), 'mb': round(q['mb']), 'engine3d': round(q['engine3d'], 1)}
             for q, why in classify() if why]
    _cache[0], _cache[1] = time.time(), games
    return games


def user_game_running():
    return bool(user_games())


# ---- the GPU's scheduling priority of a process (D3DKMT, gdi32): IDLE 0, BELOW_NORMAL 1, NORMAL 2, ABOVE_NORMAL 3, HIGH 4

GPU_CLASSES = {'idle': 0, 'below_normal': 1, 'normal': 2}
# 11-18 measured: it works on a process that has a D3D device; before its first device the call returns
# STATUS_INVALID_PARAMETER - so a game just started is set again until it holds (launch.py, gpu_slot.py)
ctypes.windll.kernel32.OpenProcess.restype = wintypes.HANDLE


def set_gpu_priority(pid, cls):
    """True when the process's GPU scheduling priority class is now `cls` (read back)"""
    k, g = ctypes.windll.kernel32, ctypes.windll.gdi32
    h = k.OpenProcess(0x0200 | 0x0400, False, int(pid))  # PROCESS_SET_INFORMATION | PROCESS_QUERY_INFORMATION
    if not h:
        return False
    try:
        g.D3DKMTSetProcessSchedulingPriorityClass.argtypes = [wintypes.HANDLE, ctypes.c_int]
        status = g.D3DKMTSetProcessSchedulingPriorityClass(h, GPU_CLASSES[cls])
        now = ctypes.c_int(-1)
        g.D3DKMTGetProcessSchedulingPriorityClass.argtypes = [wintypes.HANDLE, ctypes.POINTER(ctypes.c_int)]
        g.D3DKMTGetProcessSchedulingPriorityClass(h, ctypes.byref(now))
        return status == 0 and now.value == GPU_CLASSES[cls]
    except (AttributeError, OSError):
        return False
    finally:
        k.CloseHandle(h)


def get_gpu_priority(pid):
    """the process's GPU scheduling priority class, None when it cannot be read (no D3D device yet: STATUS_INVALID_PARAMETER;
    the query needs the same access as the setting, 11-18)"""
    k, g = ctypes.windll.kernel32, ctypes.windll.gdi32
    h = k.OpenProcess(0x0200 | 0x0400, False, int(pid))
    if not h:
        return None
    try:
        now = ctypes.c_int(-1)
        g.D3DKMTGetProcessSchedulingPriorityClass.argtypes = [wintypes.HANDLE, ctypes.POINTER(ctypes.c_int)]
        return now.value if g.D3DKMTGetProcessSchedulingPriorityClass(h, ctypes.byref(now)) == 0 else None
    finally:
        k.CloseHandle(h)


def set_cpu_priority(pid, below):
    """a process's CPU priority class: below normal or normal; True when set"""
    k = ctypes.windll.kernel32
    h = k.OpenProcess(0x0200, False, int(pid))
    if not h:
        return False
    try:
        return bool(k.SetPriorityClass(h, 0x00004000 if below else 0x00000020))
    finally:
        k.CloseHandle(h)


def yield_process(pid, below):
    """CPU and GPU priority of one of our processes: below normal while the user plays, normal otherwise; (cpu ok, gpu ok)"""
    return set_cpu_priority(pid, below), set_gpu_priority(pid, 'below_normal' if below else 'normal')


if __name__ == '__main__':
    t = time.time()
    rows = classify()
    print('read in %.1f s; projects folder %s; list file %s; the big card %s' % (time.time() - t, PROJECTS, LIST_FILE, big_card() or '?'))
    for q, why in sorted(rows, key=lambda r: -r[0]['mb']):
        print('%-28s pid %6d  %6.0f MB  3D %5.1f %%  compute %5.1f %%  %-10s %-28s %s' % (q['name'][:28], q['pid'], q['mb'], q['engine3d'], q['compute'],
                                                                     ('fg ' if q['foreground'] else '') + q['tag'], why or '', (q['exe'] or '')[-60:]))
    print('the user plays:', ['%s%s' % (g['name'], ' (certain: every line stops)' if g['sure'] else ' (a suspicion: one instance at a time)') for g in user_games()] or 'no')
    sys.exit(0)
