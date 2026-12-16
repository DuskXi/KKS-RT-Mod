"""Starts the game's engine from a standalone renderer instance (instance.py) with the render bot serving, as a kksbot Session:
existing Bot / HBot scripts work on it unchanged (Bot(session=s)).

    from launch import InstanceSession
    s = InstanceSession(r'<state root>\\kksr_instances\\t1').start()
    with HBot(session=s, caps=['config']) as h: ...
    s.close()

What it does, beside what run_jobs.ps1 does for a test copy (docs/standalone/系统设计.md section 9):
- the render lock, shared like a light run (G:\\.rtbot_run.lock opened with read/write sharing): never beside a heavy run
  (timings, 17-character maps, shader builds); and it waits while a heavy run is queued, so heavy runs are not starved. It takes
  no test copy's lock: an instance is no test copy.
- Unity's window settings in the registry (shared by every copy and instance): the protocol of run_jobs.ps1 (G:\\.rtbot_prefs:
  the first one in saves them, each running one leaves <pid>.run, the last one out puts them back).
- the game started with -rtbot-serve <folder> (the bot) and -kksr <folder> (the host: Init -> Title, saves skipped).
- the bot's ready.json awaited (10 min after the start at most); the host's host_ready.json read for the start's times.
- close(): the bot told to quit, the process (this one only, by its pid) ended if it has not after 60 s.
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import ctypes
import glob
import csv
import json
import msvcrt
import os
import subprocess
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(HERE)))
sys.path.insert(0, os.path.join(ROOT, 'tools', 'rtbot'))
from kksbot.session import Session, BotError, _process_alive  # noqa: E402
if HERE not in sys.path:
    sys.path.insert(0, HERE)
import desktop  # noqa: E402
import give_way  # noqa: E402
import gpumem  # noqa: E402
import start_trim  # noqa: E402
import user_first  # noqa: E402
import usergame  # noqa: E402

LOCK = kks_paths.state(r'.rtbot_run.lock')
STARTING = kks_paths.state(r'.rtbot_starting')  # run_jobs.ps1's start marks: one game (or instance) starting at a time
QUEUE = kks_paths.state(r'.rtbot_queue')
PREFS = kks_paths.state(r'.rtbot_prefs')
PREFS_KEY = r'HKCU\Software\illusion\KoikatsuSunshine'
SLOTS = kks_paths.state(r'.kksr_slots')  # 2026-11-17: the video memory slots (one file per running instance: its tier and budget)
LOADING = kks_paths.state(r'.kksr_loading\token.json')  # 2026-12-12: who loads now (one at a time: the peaks do not add up); not in SLOTS, whose
#                                              every file an older launcher takes for an instance
# by tier: the peak while a scene loads, what it holds once settled (MB of video memory), and how many may run.
# 2026-12-12 (the VRAM line): faithful with a light scene 9 GB at the peak, 6 settled; heavy (17 characters) 12 GB. balanced and
# fast: trials/tier_check.py, 4 characters, the minshuku's street and then its room: peaks 8187 and 5935 MB (one run each, a
# reading every 0.3 s), settled 4.3 - 4.7 and 3.5 - 3.9 GB. fastest is not measured: fast's, less as its budget was before
TIERS = {
    'fastest': (5200, 3300, 6),     # 1080p output with super resolution (neither measured)
    'fast': (6100, 3900, 4),        # 1920x1080, no MSAA (one character in an H room: 3.0 GB settled)
    'balanced': (8400, 4700, 3),    # 4K output with super resolution (FSR Quality, 1440p inside): the default
    'faithful': (9216, 6144, 2),    # 4K native, MSAA 8x: both measured with a light scene; 2 at once (3 only with the machine idle)
    'heavy': (12288, 12288, 1),     # 17-character maps, big studio scenes: the peak measured
}
# the whole card's dedicated memory (gpumem.py: Windows' own count, the desktop and every process in it) the instances keep under.
# 2026-12-12 (the VRAM line, 1646 readings of a 24 GB card): up to 18 GB no process's DXGI budget ever fell; at 18 - 20 GB in 2 %
# of the moments, at 20 - 22 in 40 %, over 22 in 50 % each was cut to an equal share, and who held more was pushed into system
# memory and stuttered. The evidence is thin above 20 GB (42 readings, most of them 14:12 - 17:12 of one day) and more is being
# taken: 19 GB for now (22 before), KKSR_CARD_LIMIT_MB overrides. The desktop's part is in the reading (2.2 GB without a game),
# nothing is taken off for it
CARD_LIMIT_MB = int(os.environ.get('KKSR_CARD_LIMIT_MB', '') or 19 * 1024)
CARD_TOTAL_MB = 24564  # the card's own memory (nvidia-smi memory.total): what give_way.py counts the rest from


def _owner_alive(pid, path):
    """the process a record file names runs, and is the one that wrote it (not a later one with its number, _process_alive)"""
    try:
        return _process_alive(int(pid), os.path.getmtime(path))
    except (OSError, ValueError, TypeError):
        return False


def _heavy_queued(patience_min=30):
    """a live ticket without load=light (a heavy run) that has waited more than 30 min: then instances wait for it, as light runs
    do in run_jobs.ps1 (light runs go first, unless a heavy one has waited that long)"""
    try:
        names = os.listdir(QUEUE)
    except OSError:
        return False
    for n in names:
        if not n.endswith('.txt'):
            continue
        owner = n[:-4].split('_')[-1]
        if not owner.isdigit() or not _owner_alive(owner, os.path.join(QUEUE, n)):
            continue
        ticks = n.split('_')[0]
        if ticks.isdigit():
            waited_min = (time.time() - (int(ticks) - 621355968000000000) / 1e7) / 60  # .NET UTC ticks -> Unix seconds
            if waited_min <= patience_min:
                continue
        try:
            with open(os.path.join(QUEUE, n), encoding='utf-8', errors='replace') as f:
                if 'load=light' not in f.read():
                    return True
        except OSError:
            continue
    return False


def _open_shared_lock(alone=False):
    """the run lock opened as light runs open it (others may read and write it too); None while a heavy run holds it.
    alone (2026-11-17, WP6: 17-character maps are heavy): opened without sharing, as heavy runs hold it - None while anyone does"""
    GENERIC_READ, GENERIC_WRITE = 0x80000000, 0x40000000
    FILE_SHARE_READ, FILE_SHARE_WRITE = 1, 2
    OPEN_ALWAYS = 4
    share = 0 if alone else FILE_SHARE_READ | FILE_SHARE_WRITE
    h = ctypes.windll.kernel32.CreateFileW(LOCK, GENERIC_READ | GENERIC_WRITE, share, None, OPEN_ALWAYS, 0, None)
    if h == ctypes.c_void_p(-1).value or h == -1:
        return None
    return h


def _push_back_later(pid, seconds=None):
    """run_jobs.ps1's background rendering for an instance: its window made never-activated (WS_EX_NOACTIVATE) and put under
    every other window without taking the focus, as soon as it appears and for as long as the process lives (every 0.5 s for
    the first 30 s, then every 2 s; 2026-11-17: a hung studio instance was seen - a hung window is left alone, Windows'
    ghost window for it is not the instance's)"""
    import threading

    def work():
        user32 = ctypes.windll.user32
        user32.GetWindowLongW.restype = ctypes.c_long
        proc = ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)
        begun = time.time()
        end = begun + seconds if seconds else float('inf')
        before = user32.GetForegroundWindow()
        while time.time() < end and _process_alive(pid):
            found = []

            def each(hwnd, _):
                owner = ctypes.c_ulong()
                user32.GetWindowThreadProcessId(hwnd, ctypes.byref(owner))
                if owner.value == pid and user32.IsWindowVisible(hwnd):
                    found.append(hwnd)
                return True

            user32.EnumWindows(proc(each), 0)
            for hwnd in found:
                if user32.IsHungAppWindow(hwnd):
                    continue
                ex = user32.GetWindowLongW(hwnd, -20)
                if not ex & 0x08000000:
                    user32.SetWindowLongW(hwnd, -20, ex | 0x08000000)
                user32.SetWindowPos(hwnd, 1, 0, 0, 0, 0, 0x4013)  # HWND_BOTTOM; NOMOVE | NOSIZE | NOACTIVATE | ASYNC
                if user32.GetForegroundWindow() == hwnd and before:
                    user32.SetForegroundWindow(before)
            time.sleep(0.5 if time.time() - begun < 30 else 2.0)

    threading.Thread(target=work, daemon=True).start()


CLAIMS = kks_paths.state(r'.kksr_claims')  # 2026-12-12: which script has an instance folder, from its choice on (a slot names it only once taken)


def _claim(name):
    """this process has the instance folder `name` now: True; another living script has it: False. Two scripts of one checkout
    waiting for a slot both chose the first free folder: the second would have built over and started in the first one's"""
    os.makedirs(CLAIMS, exist_ok=True)
    path = os.path.join(CLAIMS, name + '.json')
    for _ in range(3):
        try:
            with open(path, 'x', encoding='utf-8') as f:
                json.dump({'owner': os.getpid()}, f)
            return True
        except OSError:
            pass
        try:
            with open(path, encoding='utf-8') as f:
                owner = int(json.load(f).get('owner', 0))
        except OSError:
            continue
        except ValueError:
            return False  # being written this moment
        if owner == os.getpid():
            return True
        if _owner_alive(owner, path):
            return False
        aside = '%s.%d' % (path, os.getpid())
        try:  # its script has ended: taken away in one step, so that of two who see it only one does
            os.replace(path, aside)
            os.remove(aside)
        except OSError:
            pass
    return False


def kept_games():
    """the pids of the games left serving without a script (keep.json), of every line's instances"""
    import instance as instance_tool
    pids = []
    for p in glob.glob(os.path.join(instance_tool.DEFAULT_ROOT, '*', 'keep.json')):
        rec = _kept(os.path.dirname(p))
        if rec:
            pids.append(int(rec['pid']))
    return pids


def _kept(instance):
    """block 3: a session of this instance left serving by the last script (KKSBOT_INSTANCE_KEEP=1): its record, or None"""
    try:
        with open(os.path.join(instance, 'keep.json'), encoding='utf-8') as f:
            rec = json.load(f)
    except (OSError, ValueError):
        return None
    if _owner_alive(rec.get('pid', 0), os.path.join(instance, 'keep.json')) and os.path.exists(os.path.join(rec.get('folder', ''), 'ready.json')):
        return rec
    try:
        os.remove(os.path.join(instance, 'keep.json'))  # its game has ended (the bot's idle time ran out)
    except OSError:
        pass
    return None


def _pool_waiting(instance):
    """an instance of this folder waits in the warm pool (pool.json with a live process and its host at the title)"""
    try:
        with open(os.path.join(instance, 'pool.json'), encoding='utf-8') as f:
            rec = json.load(f)
        return _owner_alive(rec.get('pid', 0), os.path.join(instance, 'pool.json')) and os.path.exists(os.path.join(rec.get('folder', ''), 'host_ready.json'))
    except (OSError, ValueError):
        return False


_card_told = False


def gpu_used_mb():
    """the whole card's dedicated video memory in use now as Windows counts it (gpumem.py); nvidia-smi's figure when that cannot be
    read (said once), -1 when neither can"""
    global _card_told
    try:
        return gpumem.card_dedicated_mb()
    except Exception as e:  # noqa: BLE001 - any reason: the other reading, and say so
        if not _card_told:
            _card_told = True
            print('kksr: the card\'s memory not read from Windows\' counters (%s): nvidia-smi\'s figure instead' % e, flush=True)
    try:
        out = subprocess.run(['nvidia-smi', '--query-gpu=memory.used', '--format=csv,noheader,nounits'], capture_output=True,
                             text=True, timeout=10, creationflags=0x08000000).stdout
        return int(out.strip().splitlines()[0])
    except (OSError, ValueError, IndexError, subprocess.SubprocessError):
        return -1


def slot_reserved_mb(r, held):
    """what a slot's instance may still take (MB) to its tier's settled figure: until its first scene has settled; nothing after
    (it counts at what it holds). A slot of an older launcher: up to its budget. Its loading peak is not in this: card_needed_mb"""
    has = held.get(r.get('game'), 0) if r.get('game') else 0
    return 0 if r.get('settled') else max(0, r.get('budget', 0) - has)


def card_needed_mb(live, held, used, peak, settled):
    """the most the card comes to hold (MB) if one more starts (its loading peak, its settled figure) beside these. 2026-12-12 (seen:
    six waiting with the card a third full): one instance loads at a time, so the peaks do not add up - every instance
    at its settled figure (what it holds, once settled), and on top only the largest load of any of them, this one's or a running
    one's next scene. Before, each unsettled instance was counted at its peak"""
    over = [peak - settled]
    for _, r in live:
        if 'peak' in r:
            over.append(r['peak'] - max(r.get('budget', 0), held.get(r.get('game'), 0) if r.get('game') else 0))
    return used + sum(slot_reserved_mb(r, held) for _, r in live) + settled + max(0, max(over))


# ---- 2026-12-12: one instance at a time in its loading phase - from the game's start until its first scene is loaded
# and settled, and each later scene load. The phase is a token file made in one step (open 'x'); it has an end by itself, so nobody
# waits for ever: its owner gone, or its time up, and the next one takes it
LOAD_PHASE_S = 300   # a start or a scene load at most
TITLE_PHASE_S = 60   # at the title without a load asked for (a script busy with something else)
LOAD_WAIT_S = 1800   # a load waits this long at most for the others', then goes on and says so


def _loading():
    """the token of the instance loading now, or None (nobody; its owner gone; its time up: said, and taken away)"""
    try:
        with open(LOADING, encoding='utf-8') as f:
            r = json.load(f)
    except OSError:
        return None
    except ValueError:  # being written this moment
        return {'owner': 0, 'until': time.time() + 2, 'what': '?', 'instance': '?'}
    if not _owner_alive(r.get('owner', 0), LOADING):
        _drop_token(r)
        return None
    if time.time() > r.get('until', 0):
        print('kksr: %s was still in its loading phase (%s) after its time (%d s): taken as ended' % (
            os.path.basename(r.get('instance') or '?'), r.get('what'), r.get('until', 0) - r.get('since', 0)), flush=True)
        _drop_token(r)
        return None
    return r


def _drop_token(r):
    """the token away, only if it is still that one: renamed first, so that two who found it stale do not take a third one's new one"""
    aside = '%s.%d.%d' % (LOADING, os.getpid(), int(time.time() * 1000))
    try:
        os.replace(LOADING, aside)
        with open(aside, encoding='utf-8') as f:
            now = json.load(f)
        if (now.get('owner'), now.get('since')) != (r.get('owner'), r.get('since')):
            try:
                os.rename(aside, LOADING)  # somebody's fresh one: back (fails when yet another is there: theirs counts)
                return
            except OSError:
                pass
        os.remove(aside)
    except (OSError, ValueError):
        pass


TEXCACHE = kks_paths.state(r'kksr_texcache\v1')


def instance_env():
    """the environment an instance starts with (2026-11-17): the caller's, and with KKSBOT_INSTANCE_CACHE=1 the asset cache
    on - the texture cache (KKSR_TEXCACHE, this folder unless the caller set one) and Material Editor's one-pixel normal
    check (KKSR_ME_NORMAL=1); a caller's own KKSR_* values are kept. Off by default: the caches change load timing, not
    pictures (verified: texture cache 92/92, normal check 125/125, pictures within the floor), and a run says which it had
    (instance_build.json 'cache')."""
    env = dict(os.environ)
    # 2026-11-18 (byte-identical is the proof of consistency): the texture cache on by default once its verify
    # mode has passed (92 / 92 and again 11-18); KKSBOT_INSTANCE_CACHE=0 turns it off (and everything below with it)
    if env.get('KKSBOT_INSTANCE_CACHE') != '0':
        env.setdefault('KKSR_TEXCACHE', TEXCACHE)
        # 2026-11-18 (after 2445d0b's A/B): asset residency on by default in instances - the game's bundle
        # unloads skipped, loaded assets held, repeated LoadAsset answered (a reload 15.5 -> 12.1 s, less memory growth)
        env.setdefault('KKSR_RESIDENT', '1')
        env.setdefault('KKSR_ASSET_REPEAT', '1')
        # 2026-11-18: Material Editor's one-pixel normal check on by default (the condition met: verify 125 / 125
        # the same answers; 4 complete cards and the 33-person Studio scene within the floor, L1 nothing more)
        env.setdefault('KKSR_ME_NORMAL', '1')
    # 2026-11-18: the bridge's asynchronous read-backs (room material mean, skin colour) only in instances - in the game a
    # stand-in colour could show on frames after the load screen (trials/jump_check.py); the settle waits for them here
    env.setdefault('KKSR_ASYNC_READBACK', '1')
    # 2026-12-12 (WP9 9C): nobody watches an instance's scene changes: fades in one frame (host Clock/NoFade.cs), the bot's fixed
    # second after a map as conditions (RtBot SceneThere). 0 = as the game and the bot always did
    env.setdefault('KKSR_NO_FADE', '1')
    env.setdefault('KKSR_SHORT_WAITS', '1')
    # 2026-12-12 (WP9 9E): a scene's assets read ahead on Unity's loading thread (host Loader/Prefetch.cs): off until checked
    if env.get('KKSR_PREFETCH') == '1':
        env.setdefault('KKSR_PREFETCH_DIR', kks_paths.state(r'kksr_cache\prefetch'))
    # 2026-12-13 (WP9 9B): the host calls the game as a library (KksLib): no title at the start, the main game's level entered once
    # and kept, a scene = its map and time of day on it (lib_check.py: four scenes x two sessions, the L1 and pictures within the
    # floor once the guide nobody asked for and the clouds' drift are counted). 0 = the game's flow as before
    env.setdefault('KKSR_LIB', '0')  # 2026-12-13: off until the skin line's comparison round is done - its pictures must stand on one flow; KKSR_LIB=1 to use it
    # 2026-12-13 (WP9 9E): the cards' mod data deserialised on workers (host Loader/CardAhead.cs; verified 4 / 4 byte-identical)
    env.setdefault('KKSR_CARD_AHEAD', '1')
    # 2026-12-13: the clouds' drift held (managed RtBridgePlugin, UpdateClouds): it adds up with real time, and two
    # runs of one scene a few seconds apart had their shadows tens of metres apart over the street (pictures 1.6x the floor)
    env.setdefault('KKSR_CLOUD_DRIFT', '0,0')
    # 2026-12-12 (WP9 9E): the save's world without its heroines, shared by the instances (bot RunAction): 1.5 s of a first scene
    if env.get('KKSBOT_INSTANCE_CACHE') != '0':
        env.setdefault('KKSR_WORLDCACHE', kks_paths.state(r'kksr_cache\world'))
    # 2026-12-12: the rays' scene built in a few frames: nobody watches an instance's frames after a load, its pictures wait for
    # it (BotSettle.cs). The game keeps the bridge's 8 ms a frame
    env.setdefault('KKSR_NEWWORK_MS', '100')
    # 2026-12-12 (VRAM line): the display driver maps its shader cache file whole (up to 16 GB for one exe) and keeps it in the
    # working set; the bridge hands those pages back to the system here, so they count as free memory (Perf/MappedCacheTrim.cs)
    env.setdefault('KKSR_TRIM_MAPPED', '1')
    if env.get('KKSBOT_INSTANCE_CACHE') == '1':
        # 2026-11-18 (WP9 9E item 4): Material Editor's card textures as their final BC7 blocks by content (host Bc7Cache.cs;
        # verify 50 / 50 byte-identical). Off by default - near zero gain at 4 characters, one more persistent
        # cache to go wrong and to align in A/Bs; proposed again once 9E's 17-person scheduling shows it saves time
        env.setdefault('KKSR_BC7CACHE', '1')
    return env


def _cache_state(env=None):
    env = env or instance_env()
    return {'texcache': env.get('KKSR_TEXCACHE'), 'meNormal': env.get('KKSR_ME_NORMAL') == '1',
            'bc7': env.get('KKSR_BC7CACHE') == '1' and bool(env.get('KKSR_TEXCACHE')),
            'resident': env.get('KKSR_RESIDENT') == '1', 'assetRepeat': env.get('KKSR_ASSET_REPEAT') == '1',
            'verify': env.get('KKSR_VERIFY') == '1' or env.get('KKSR_TEXCACHE_VERIFY') == '1' or env.get('KKSR_BC7CACHE_VERIFY') == '1'}


PRIORITIES = {'low': 0, 'normal': 1, 'high': 2}
WAITING = os.path.join(kks_paths.state(r'.kksr_slots'), 'waiting')  # one file per script waiting for a slot: its priority and since when
USER_GAME_MARGIN_MB = 2048  # kept free on top of the card limit while the user's own game runs


BACKFILL_PATIENCE_S = int(os.environ.get('KKSR_BACKFILL_PATIENCE_S', '') or 900)


def _cannot_fit_yet(w, live, held, used, limit):
    """a waiter whose tier does not fit on the card this moment and that has waited less than BACKFILL_PATIENCE_S: smaller ones
    behind it may go first meanwhile (a tier not known: it holds its place)"""
    t = TIERS.get(w.get('tier'))
    if not t or time.time() - w.get('since', 0) > BACKFILL_PATIENCE_S:
        return False
    return card_needed_mb(live, held, used, t[0], t[1]) > limit or (w.get('tier') == 'heavy' and bool(live))


def _rank(w):
    """a waiter's priority: its own, one step up per 10 minutes waited (a low one is not kept out for ever).
    2026-12-13 (the skin line goes first): waiting never lifts a low or normal one to high - below 2 it stops at 1.99, so a
    low one that has waited 20 minutes no longer goes before a high one that has just come, and a high session that runs no
    longer yields before its loads to a normal one that has waited 10 minutes. Low still overtakes normal by waiting."""
    p = PRIORITIES.get(w.get('priority'), 1)
    r = p + (time.time() - w.get('since', time.time())) / 600.0
    return r if p >= PRIORITIES['high'] else min(r, PRIORITIES['high'] - 0.01)


def _waiters():
    out = []
    for p in glob.glob(os.path.join(WAITING, '*.json')):
        try:
            with open(p, encoding='utf-8') as f:
                w = json.load(f)
        except (OSError, ValueError):
            continue
        if _owner_alive(w.get("owner", -1), p):
            out.append(w)
        else:
            try:
                os.remove(p)  # its script is gone
            except OSError:
                pass
    return out


def user_game_running():
    """the user is playing something (2026-11-18: any game, not KoikatsuSunshine / CharaStudio only): usergame.py
    decides - the foreground window drawing in 3D or covering its monitor, or a process drawing with a lot of video memory,
    the user's own KKS (started without -rtbot / -kksr) as before, never ours, with the list file user_games.txt in the slots
    folder to correct it. Asked at most every 10 s."""
    return usergame.user_game_running()


def _set_priority(pid, below):
    """one of our processes yields to the user's game or stops yielding: CPU priority class below normal / normal, and its GPU
    scheduling priority class below normal / normal (D3DKMTSetProcessSchedulingPriorityClass, 2026-11-18); True when the CPU
    one was set (the GPU one is printed when it could not be)"""
    cpu, gpu = usergame.yield_process(pid, below)
    if not gpu:
        print('kksr: the GPU scheduling priority of pid %s not set (%s)' % (pid, 'below normal' if below else 'normal'), flush=True)
    return cpu


def game_affinity_mask():
    """2026-12-12 (builds on the E cores, game instances on the P cores, so that a build no longer waits for the
    games; docs/bot/双实例.md "E 核编译"): the logical processors an instance's game runs on. On this machine (i9-14900K:
    8 P cores = logical 0..15, 16 E cores = 16..31) the P cores, 0xFFFF. KKSR_GAME_AFFINITY overrides it (a hex or decimal
    mask; 0 = leave the game on every processor). On any other processor count nothing is set unless the variable says so:
    the layout is not known there."""
    text = os.environ.get('KKSR_GAME_AFFINITY', '').strip()
    if text:
        try:
            return int(text, 0)
        except ValueError:
            print('kksr: KKSR_GAME_AFFINITY=%r is not a number: the game stays on every processor' % text, flush=True)
            return 0
    return 0xFFFF if os.cpu_count() == 32 else 0


def _pin_game(pid):
    """the game of an instance onto the P cores (game_affinity_mask); True when set. A timed run (power_gate) is left alone:
    its figures are to be those of a game on every processor, as the user's is."""
    mask = game_affinity_mask()
    if not mask:
        return False
    try:
        import ctypes
        k32 = ctypes.windll.kernel32
        k32.OpenProcess.restype = ctypes.c_void_p
        handle = k32.OpenProcess(0x0200 | 0x1000, False, int(pid))  # PROCESS_SET_INFORMATION | PROCESS_QUERY_LIMITED_INFORMATION
        if not handle:
            return False
        try:
            return bool(k32.SetProcessAffinityMask(ctypes.c_void_p(handle), ctypes.c_size_t(mask)))
        finally:
            k32.CloseHandle(ctypes.c_void_p(handle))
    except Exception as e:  # never a reason to fail a run
        print('kksr: the game (pid %s) not pinned to the P cores: %s' % (pid, e), flush=True)
        return False


def memory_status():
    """(physical memory free for use now, MB; what the system can still commit - its commit limit less what is committed -, MB)
    (GlobalMemoryStatusEx ullAvailPhys, ullAvailPageFile); -1 for what cannot be read"""
    try:
        import ctypes

        class _Status(ctypes.Structure):
            _fields_ = [('dwLength', ctypes.c_ulong), ('dwMemoryLoad', ctypes.c_ulong)] + [
                (n, ctypes.c_ulonglong) for n in ('ullTotalPhys', 'ullAvailPhys', 'ullTotalPageFile', 'ullAvailPageFile',
                                                  'ullTotalVirtual', 'ullAvailVirtual', 'ullAvailExtendedVirtual')]
        st = _Status()
        st.dwLength = ctypes.sizeof(st)
        if not ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(st)):
            return -1, -1
        return int(st.ullAvailPhys // (1024 * 1024)), int(st.ullAvailPageFile // (1024 * 1024))
    except Exception:
        return -1, -1


def ram_available_mb():
    return memory_status()[0]


def commit_available_mb():
    return memory_status()[1]


# 2026-12-12 (seen: four instances and a shader build at 16:21 left 1.8 GB of the 64 GB free - the slots counted
# video memory only): beside a running instance, a new one starts only with this much physical memory free, and as much
# again for every instance started in the last RAM_YOUNG_S seconds (its scene's memory not taken yet). The first instance
# is never held by it. KKSR_RAM_START_MB overrides (0 = no check).
# 2026-12-12 22:33 (paged out, 7900 pages/s): the trim of the driver's mapped shader cache does not run while an instance
# starts and loads (first pass 20 s in, put off by every scene load), so the working set there reaches 14 - 20 GB, not the
# 5 GB of a settled one that 10000 / 5000 were set by. Up again until the trim runs from the start (the VRAM line)
RAM_START_MB = int(os.environ.get('KKSR_RAM_START_MB', '18000') or 0)
RAM_YOUNG_MB = 10000
RAM_YOUNG_S = 150
# 2026-12-12 (the VRAM line): and this much the system can still commit for every instance starting, this one too - the first one
# as well: past the commit limit an allocation fails, whatever memory is free. KKSR_COMMIT_START_MB overrides (0 = no check).
COMMIT_START_MB = int(os.environ.get('KKSR_COMMIT_START_MB', str(15 * 1024)) or 0)


def ram_wanted_mb(live, now=None):
    """(MB, how many still to take theirs): the free memory a new instance wants beside these running ones. Still to take theirs:
    started in the last RAM_YOUNG_S seconds (the slot file is written again as the game starts), or holding a slot with no game
    yet - it waits for the render lock or for another game's start, ten minutes and more, and its slot file is old by then."""
    now = now or time.time()
    young = 0
    for path, r in live:
        try:
            if not r.get('game') or now - os.path.getmtime(path) < RAM_YOUNG_S:
                young += 1
        except OSError:
            pass
    return RAM_START_MB + young * RAM_YOUNG_MB, young


def _slots():
    """the live slots: [(path, record)] of instances still running"""
    out = []
    try:
        names = os.listdir(SLOTS)
    except OSError:
        return out
    for n in names:
        p = os.path.join(SLOTS, n)
        try:
            with open(p, encoding='utf-8') as f:
                rec = json.load(f)
        except (OSError, ValueError):
            continue
        if _owner_alive(rec.get('owner', 0), p):
            out.append((p, rec))
        else:
            try:
                os.remove(p)  # its script has ended
            except OSError:
                pass
    return out


def gpu_dedicated_by_pid():
    """{pid: MB of dedicated video memory} of every process (Windows' counters, gpumem.py); {} when unread"""
    try:
        return gpumem.dedicated_by_pid()
    except Exception:  # noqa: BLE001 - unread: the callers count the budgets
        return {}


def process_memory(pid):
    """{'private_mb', 'working_set_mb', 'gpu_dedicated_mb', 'gpu_shared_mb'} of one process (Windows counters; None where unread)"""
    ps = ("$p = Get-Process -Id %d -ErrorAction SilentlyContinue; if ($p) { '{0}|{1}' -f $p.PrivateMemorySize64, $p.WorkingSet64 }; "
          "$c = Get-Counter -ErrorAction SilentlyContinue -Counter '\GPU Process Memory(pid_%d*)\Dedicated Usage','\GPU Process Memory(pid_%d*)\Shared Usage'; "
          "if ($c) { $d = ($c.CounterSamples | Where-Object { $_.Path -like '*dedicated usage' } | Measure-Object CookedValue -Sum).Sum; "
          "$s = ($c.CounterSamples | Where-Object { $_.Path -like '*shared usage' } | Measure-Object CookedValue -Sum).Sum; 'gpu|{0}|{1}' -f $d, $s }") % (pid, pid, pid)
    out = subprocess.run(['powershell', '-NoProfile', '-Command', ps], capture_output=True, text=True, creationflags=0x08000000).stdout.split()
    m = dict(private_mb=None, working_set_mb=None, gpu_dedicated_mb=None, gpu_shared_mb=None)
    for line in out:
        parts = line.split('|')
        try:
            if parts[0] == 'gpu' and len(parts) == 3:
                m['gpu_dedicated_mb'] = round(float(parts[1]) / 2**20)
                m['gpu_shared_mb'] = round(float(parts[2]) / 2**20)
            elif len(parts) == 2:
                m['private_mb'] = round(int(parts[0]) / 2**20)
                m['working_set_mb'] = round(int(parts[1]) / 2**20)
        except ValueError:
            pass
    return m


class InstanceSession(Session):
    """A Session on an instance instead of a test copy (no install, no copy lock). size: (width, height); native=True: no super
    resolution (as Session); idle: the bot ends the game after this many s without a command."""

    def __init__(self, instance=None, folder=None, size=(3840, 2160), native=True, upscale=None, upscale_quality='Quality', idle=600,
                 timeout=3 * 3600, studio=False, lock_hours=3, load='light', pool=None, tier=None, **_session_args):
        # kksbot.Session(...) with the instance switch on: Python calls __init__ again with the Session's own arguments on the
        # object for_line made - it is set up already
        if getattr(self, '_inited', False):
            return
        # 2026-11-17 (WP8 8c, the warm pool): pool='start' starts the instance into the pool (at the title, the mod not in;
        # start() returns once it waits there, the process goes on); pool='use' takes the instance waiting in the pool (the
        # newest mod copied in, the host told to attach: start() returns once the bot serves), or starts it cold if none waits
        self.pool = pool
        stamp = time.strftime('%Y%m%d_%H%M%S')
        if pool == 'start' and not folder:
            folder = os.path.join(ROOT, 'renders', 'kksr', 'pool_' + stamp + '_' + os.path.basename(instance.rstrip('\\/')))
        folder = folder or os.path.join(ROOT, 'renders', 'kksr', stamp + '_' + os.path.basename(instance.rstrip('\\/')))
        super().__init__(folder=folder, game=instance, timeout=timeout, idle=idle, native=native, upscale=upscale,
                         upscale_quality=upscale_quality, studio=studio, load=load)
        self._inited = True
        self.instance = os.path.abspath(instance)
        self.size = size
        self.tier = tier
        self._slot = None
        # 2026-11-17: how this line's work ranks for a video memory slot (KKSBOT_PRIORITY: high / normal / low)
        self.priority = os.environ.get('KKSBOT_PRIORITY', 'normal') if os.environ.get('KKSBOT_PRIORITY') in PRIORITIES else 'normal'
        self.user_game = False
        self.lock_hours = lock_hours
        self._lock = None
        self._process = None
        self._prefs_mark = None
        self.times = {}

    # ---------------------------------------------------------------- the lock and the registry

    def _take_lock(self):
        start = time.time()
        told = False
        while True:
            if self.load != 'light' or not _heavy_queued():
                h = _open_shared_lock(alone=self.load != 'light')
                if h is not None:
                    self._lock = h
                    break
            if time.time() - start > self.lock_hours * 3600:
                raise BotError('no turn at the render lock in %d h' % self.lock_hours)
            if not told:
                print('kksr: waiting for the render lock (a heavy run holds it, or one has waited 30 min)', flush=True)
                told = True
            time.sleep(2)
        self.times['lock_wait'] = time.time() - start

    def _release_lock(self):
        if self._lock:
            ctypes.windll.kernel32.CloseHandle(self._lock)
            self._lock = None

    @staticmethod
    def _prefs_marks():
        """(marks of living runs but this one, marks of dead ones) in PREFS: paths"""
        alive, dead = [], []
        for n in os.listdir(PREFS):
            if n.endswith('.run') and n[:-4].isdigit() and int(n[:-4]) != os.getpid():
                p = os.path.join(PREFS, n)
                (alive if _owner_alive(n[:-4], p) else dead).append(p)
        return alive, dead

    def _prefs_in(self):
        os.makedirs(PREFS, exist_ok=True)
        others, dead = self._prefs_marks()
        original = os.path.join(PREFS, 'original.reg')
        # 2026-12-12 (the reboot): a dead run's mark written after the saved values: they were never put back (every run leaves
        # or cleans up otherwise), the registry holds an instance's window now - put back, not saved over as the user's
        if not others and os.path.exists(original) and any(os.path.getmtime(p) >= os.path.getmtime(original) - 1 for p in dead):
            subprocess.call('reg import "%s"' % original, shell=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            print('kksr: the window settings a run ended without putting back, put back', flush=True)
        self._drop(dead)
        if not others:
            subprocess.call('reg export "%s" "%s" /y' % (PREFS_KEY, os.path.join(PREFS, 'original.reg')), shell=True,
                            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        self._prefs_mark = os.path.join(PREFS, '%d.run' % os.getpid())
        with open(self._prefs_mark, 'w', encoding='utf-8') as f:
            f.write('%s, %s' % (self.instance, self.folder))

    @staticmethod
    def _drop(paths):
        for p in paths:
            try:
                os.remove(p)
            except OSError:
                pass

    def _prefs_out(self):
        if not self._prefs_mark:
            return
        try:
            os.remove(self._prefs_mark)
        except OSError:
            pass
        others, dead = self._prefs_marks()
        original = os.path.join(PREFS, 'original.reg')
        if not others and os.path.exists(original):
            subprocess.call('reg import "%s"' % original, shell=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            self._drop(dead)  # put back now, theirs too
        self._prefs_mark = None

    # ---------------------------------------------------------------- start and close

    # ---------------------------------------------------------------- kksbot's switch: this checkout's own instance

    @classmethod
    def for_line(cls, folder=None, game=None, timeout=3 * 3600, idle=600, foreground=False, install=False, vanilla=False,
                 studio=False, fast=False, checkout=None, native=None, dlss=None, upscale=None, upscale_quality='Quality',
                 load='heavy', instance=None, tier=None, **_ignored):
        """kksbot.Session(...) with KKSBOT_INSTANCE=1: the instance of this checkout (line_<checkout folder>, a second one
        line_<checkout folder>_2 ... while one runs), built or refreshed from the checkout's bin when its DLLs changed, started
        in its video memory slot. The test copy is only read (its plugins and config copied, its data linked); RT2 never."""
        import instance as instance_tool
        checkout = os.path.abspath(checkout or ROOT)
        base = 'line_' + ''.join(c if c.isalnum() or c in '-_' else '_' for c in os.path.basename(checkout.rstrip('\\/')))
        source = instance_tool.DEFAULT_SOURCE
        # 2026-12-12 (a drive that stopped answering hung every script that touched it): said at once, nothing tried on it again
        for drive in sorted({os.path.splitdrive(os.path.abspath(p))[0] for p in (source, instance_tool.DEFAULT_ROOT, checkout, SLOTS)}):
            if not instance_tool.drive_answers(drive + os.sep):
                raise BotError('drive %s does not answer (%d s for a listing of its root): not started. Look at the drive; this is '
                               'not tried again' % (drive, instance_tool.DRIVE_S))
        # 2026-12-12: RT2, the user's own game, is <user game> (no KKS copy lives on C:; the old path here never matched)
        if kks_paths.is_user_game(source):
            raise BotError('an instance never comes from the user\'s own game (%s)' % source)
        # 2026-11-17 (block 2): KKSBOT_INSTANCE_POOL=1 - the line's instance is built for the warm pool (the mod loaded at the
        # title), a waiting one is taken (about 2 s to the bot), and after the session another is started to wait for the next
        pooled = os.environ.get('KKSBOT_INSTANCE_POOL') == '1'
        keep = os.environ.get('KKSBOT_INSTANCE_KEEP') == '1'
        name, waiting, kept = None, False, None
        for k in range(1, 9):
            candidate = base if k == 1 else '%s_%d' % (base, k)
            cpath = os.path.join(instance_tool.DEFAULT_ROOT, candidate)
            taken = any(os.path.normcase(r.get('instance', '')) == os.path.normcase(cpath) for _, r in _slots())
            if taken or not _claim(candidate):
                continue
            if keep and _kept(cpath):
                # a kept game runs the build it started with (managed DLLs cannot be swapped in a running process): taken only
                # while the checkout's bin is still that build; else ended, and a fresh start loads the new one
                if instance_tool.needs_build(cpath, checkout, late=pooled):
                    stale = _kept(cpath)
                    subprocess.call(['taskkill', '/PID', str(stale['pid']), '/F'], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
                    try:
                        os.remove(os.path.join(cpath, 'keep.json'))
                    except OSError:
                        pass
                    print('kksr: the kept session of %s ran an older build: ended, a fresh start loads the new one' % cpath, flush=True)
                    time.sleep(2)
                else:
                    name, kept = candidate, _kept(cpath)
                    break
            if pooled and _pool_waiting(cpath):
                name, waiting = candidate, True
                break
            if not instance_tool.games_running(cpath):
                name = candidate
                break
            try:
                os.remove(os.path.join(CLAIMS, candidate + '.json'))  # a game runs there (no slot of its own): not this one's after all
            except OSError:
                pass
        if name is None:
            raise BotError('eight instances of %s run already' % checkout)
        path = os.path.join(instance_tool.DEFAULT_ROOT, name)
        # a waiting instance gets the newest build when it is taken (refresh_late); otherwise built when its DLLs changed
        if not waiting and not kept and instance_tool.needs_build(path, checkout, late=pooled):
            instance_tool.build(name, mod=checkout, late=pooled)
        if not waiting and not kept:
            instance_tool.no_ui_translation(path)  # 2026-11-18 (WP9 9F): an instance built before this too
            if instance_tool.same_settings(path):  # 2026-12-12
                print('kksr: the bridge settings of %s differed from the test copy\'s: copied again' % name, flush=True)
        if tier is None:
            if load != 'light':
                tier = 'heavy'
            elif fast:
                tier = 'fast'
            elif native is True or upscale == 'Off':
                tier = 'faithful'
            else:
                # 2026-12-12 (without a strong need for fidelity, DLSS or FSR to take the load off): 4K native with MSAA
                # 8x only when asked for (tier='faithful' or native=True); docs/bot/双实例.md says which jobs need it
                tier = 'balanced'
        if tier == 'balanced' and (native is True or upscale == 'Off'):
            print("kksr: tier='balanced' with native=True: the faithful tier (4K native), its video memory counted as such", flush=True)
            tier = 'faithful'
        if (tier in ('balanced', 'fastest') or native is False) and not (upscale and upscale != 'Off'):
            # FSR unless DLSS is asked for by name (its hang in the studio is not cleared up)
            upscale = 'Dlss' if dlss or (dlss is None and ('--dlss' in sys.argv or os.environ.get('KKSBOT_DLSS') == '1')) else 'Fsr'
            native = False
        size = (1920, 1080) if fast or tier in ('fast', 'fastest') else (3840, 2160)
        s = cls(path, folder=folder, size=size, native=native if native is not None else not upscale, upscale=upscale,
                upscale_quality=upscale_quality, idle=idle, timeout=timeout, studio=studio, load='light' if tier != 'heavy' else 'heavy',
                tier=tier, pool='use' if pooled else None)
        print('kksr: tier %s: %dx%d, %s%s' % (tier, size[0], size[1], s.upscale + ' ' + s.upscale_quality if s.upscale != 'Off' else 'native, no MSAA' if size[0] <= 1920
              else 'native, MSAA', " - the faithful tier, asked for (tier / native): for pictures judged pixel by pixel or shown as final" if tier == 'faithful' else ''), flush=True)
        s.checkout = checkout
        s.refill = pooled and not studio  # the studio has no title to wait at: no pool there
        s.keep = keep
        s.kept_from = kept
        s.asked_folder = folder  # the folder the script named (None: it reads Session.folder); see _hand_results
        return s

    def _refill_pool(self):
        """block 2: another instance of this line started into the pool for the next session (detached: this script may end;
        it waits 10 min at most, as every pooled instance)"""
        if not getattr(self, 'refill', False) or _pool_waiting(self.instance):
            return
        try:
            subprocess.Popen([sys.executable, os.path.join(HERE, 'pool.py'), self.instance], cwd=HERE,
                             stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, stdin=subprocess.DEVNULL,
                             creationflags=0x08000000 | 0x00000200)  # CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP (2026-12-13: a hidden console of its own - with none, each console program it starts opened a window on the user's desktop)
            print('kksr: %s started into the pool for the next session' % self.instance, flush=True)
        except OSError as e:
            print('kksr: the pool not refilled (%s)' % e, flush=True)

    def _take_slot(self):
        """wait for a video memory slot: this tier under its count, and the card's use now (the whole card, the desktop too) plus what
        the instances that have not settled may still take (slot_reserved_mb) plus this one's peak while it loads under
        CARD_LIMIT_MB (2026-12-12).
        2026-11-17 (priority yielding): a slot is taken only while no waiter of a higher priority
        (KKSBOT_PRIORITY high / normal / low, one step up per 10 minutes waited) is in the waiting list; while the user's own
        game runs, one instance at a time, 2 GB more kept free, and the instance starts below normal CPU priority."""
        if not self.tier:
            return
        peak, budget, most = TIERS[self.tier]
        start = time.time()
        told = False
        ram_told = commit_told = False
        said_for = None
        os.makedirs(WAITING, exist_ok=True)
        user_first.start_guard()
        mine = os.path.join(WAITING, '%d.json' % os.getpid())
        held_s = 0.0  # what the user's own KKS took: no part of the hours this script would wait for a turn
        with open(mine, 'w', encoding='utf-8') as f:
            json.dump({'owner': os.getpid(), 'priority': self.priority, 'since': start, 'tier': self.tier}, f)
        try:
            while True:
                # 2026-12-13: the user's own KKS has the machine to itself, above heavy too: nothing starts beside it
                held_s += user_first.wait('kksr')
                live = _slots()
                user = user_game_running()
                same = sum(1 for _, r in live if r.get('tier') == self.tier)
                held = gpu_dedicated_by_pid() if live else {}
                # with the card's own reading missing: what each holds or may take
                counted = [(r, max(r.get('budget', 0), held.get(r.get('game'), 0) if r.get('game') else 0)) for _, r in live]
                used = gpu_used_mb()
                limit = CARD_LIMIT_MB - (USER_GAME_MARGIN_MB if user else 0)
                needed = card_needed_mb(live, held, max(used, 0), peak, budget)
                # 2026-12-12: one that waits only for its own tier's count takes nothing from the others: it does not hold them back
                # (two waiting for a third faithful instance kept a fast one out with 7 GB to spare)
                ahead = [w for w in _waiters() if w.get('owner') != os.getpid() and w.get('for') != 'count' and
                         _rank(w) > _rank({'priority': self.priority, 'since': start})]
                # 2026-12-12 (seen: half the card and half the memory idle with seven waiting): one ahead that does not fit
                # now - a bigger tier, or a heavy one with others running - held everyone behind it back, a fast one too that
                # fits. For its first BACKFILL_PATIENCE_S it lets the smaller ones by; after that they wait and it goes next
                if used >= 0:
                    ahead = [w for w in ahead if not _cannot_fit_yet(w, live, held, used, limit)]
                waits_for = 'count' if same >= most else 'card'
                if waits_for != said_for:
                    said_for = waits_for
                    try:
                        with open(mine + '.new', 'w', encoding='utf-8') as f:
                            json.dump({'owner': os.getpid(), 'priority': self.priority, 'since': start, 'tier': self.tier, 'for': waits_for}, f)
                        os.replace(mine + '.new', mine)
                    except OSError:
                        said_for = None  # read by another this moment: written again next time
                fits = same < most and (needed <= limit if used >= 0 else sum(c for _, c in counted) + peak <= limit) and \
                    not (self.tier == 'heavy' and live) and not any(r.get('tier') == 'heavy' for _, r in live) and \
                    not (user and live) and not ahead
                # 2026-12-12: system memory too (RAM_START_MB), beside running instances only; not for a kept session taken over:
                # its game runs already and holds its memory
                ram = ram_available_mb() if (live and RAM_START_MB and not getattr(self, 'kept_from', None)) else -1
                wanted, young = ram_wanted_mb(live)
                ram_short = ram >= 0 and ram < wanted
                commit = commit_available_mb() if (COMMIT_START_MB and not getattr(self, 'kept_from', None)) else -1
                commit_short = commit >= 0 and commit < COMMIT_START_MB * (young + 1)
                if fits and ram_short and not ram_told:
                    print('kksr: waiting for system memory (%d MB free; %d MB wanted beside %d running instance(s), %d of them still to take theirs)' % (
                        ram, wanted, len(live), young), flush=True)
                    ram_told = True
                if fits and commit_short and not commit_told:
                    print('kksr: waiting for commit room (the system can still commit %d MB; %d MB wanted: %d for each of %d instance(s) starting, this one too)' % (
                        commit, COMMIT_START_MB * (young + 1), COMMIT_START_MB, young + 1), flush=True)
                    commit_told = True
                if fits and not ram_short and not commit_short:
                    break
                if time.time() - start - held_s > self.lock_hours * 3600:
                    raise BotError('no %s in %d h' % ('commit room' if fits and commit_short else 'system memory free' if fits else 'video memory slot', self.lock_hours))
                if not told and not fits:
                    print('kksr: waiting for a video memory slot (%s, priority %s: %d of %d running; card %d MB in use of %d; with this one, all settled and the largest load on top: %d MB%s%s)' % (
                        self.tier, self.priority, same, most, used, limit, needed, '; the user plays: one instance at a time' if user else '',
                        '; %d of a higher priority waiting' % len(ahead) if ahead else ''), flush=True)
                    told = True
                time.sleep(3)
            # the slot written before the waiting file goes: between the two another script saw neither and started beside this one
            self.user_game = user_game_running()
            self._slot = os.path.join(SLOTS, '%d_%d.json' % (os.getpid(), int(time.time() * 1000)))
            with open(self._slot, 'w', encoding='utf-8') as f:
                json.dump({'owner': os.getpid(), 'tier': self.tier, 'budget': budget, 'peak': peak, 'settled': bool(getattr(self, 'kept_from', None)), 'instance': self.instance, 'folder': self.folder,
                           'since': time.time(), 'priority': self.priority, 'game': getattr(self, 'pid', None)}, f)
        finally:
            try:
                os.remove(mine)
            except OSError:
                pass
        self.times['slot_wait'] = time.time() - start
        if not getattr(self, '_yield_thread', None):
            import threading
            self._yield_thread = threading.Thread(target=self._yield_to_user, name='kksr-yield', daemon=True)
            self._yield_thread.start()

    # ---- the loading phase (one instance at a time)

    def _begin_loading(self, what, seconds=LOAD_PHASE_S, alive=None):
        """waits until no other instance loads, then this one does; what: 'start' / a command. At most LOAD_WAIT_S, then on without
        the token (said). alive: called once a minute meanwhile (the bot ends a session without commands)"""
        if not self.tier:
            return
        t0, told = time.time(), False
        me = {'owner': os.getpid(), 'game': getattr(self, 'pid', None), 'instance': self.instance, 'what': what}
        os.makedirs(os.path.dirname(LOADING), exist_ok=True)
        asked = time.time()
        while True:
            now = _loading()
            if now and now.get('owner') == os.getpid():
                self._end_loading()  # its own (the start's, at the title): begun again for this load
                now = None
            if now is None:
                try:
                    with open(LOADING, 'x', encoding='utf-8') as f:
                        since = time.time()
                        json.dump(dict(me, since=since, until=since + seconds), f)
                    break
                except OSError:
                    now = {'instance': '?', 'what': '?'}  # another was quicker
            if getattr(self, 'gave_way', None):
                raise give_way.UserNeedsMemory(self.gave_way)
            if time.time() - t0 > LOAD_WAIT_S:
                print('kksr: %s waited %d min for the others\' loads: goes on beside them' % (os.path.basename(self.instance), LOAD_WAIT_S // 60), flush=True)
                break
            if not told:
                print('kksr: %s waits with its %s: %s loads (%s)' % (os.path.basename(self.instance), what, os.path.basename(now.get('instance') or '?'), now.get('what')), flush=True)
                told = True
            if alive and time.time() - asked > 60:
                asked = time.time()
                alive()
            time.sleep(1)
        waited = time.time() - t0
        if waited > 2:
            self.times.setdefault('loading_waits', []).append([what, round(waited, 1)])

    def _at_title(self):
        """the game serves, nothing loaded yet: the phase goes on for a short while, for the script's first scene"""
        r = _loading()
        if r and r.get('owner') == os.getpid():
            r.update(what='title', since=time.time(), until=time.time() + TITLE_PHASE_S, game=self.pid)
            try:
                with open(LOADING + '.new', 'w', encoding='utf-8') as f:
                    json.dump(r, f)
                os.replace(LOADING + '.new', LOADING)
            except OSError:
                pass

    def _end_loading(self, settled=False):
        r = None
        try:
            with open(LOADING, encoding='utf-8') as f:
                r = json.load(f)
        except (OSError, ValueError):
            pass
        if r and r.get('owner') == os.getpid():
            _drop_token(r)
        if settled and self._slot:
            try:
                with open(self._slot, encoding='utf-8') as f:
                    s = json.load(f)
                if not s.get('settled'):
                    s['settled'] = True
                    with open(self._slot, 'w', encoding='utf-8') as f:
                        json.dump(s, f)
            except (OSError, ValueError):
                pass

    SCENE_COMMANDS = ('scene', 'hscene', 'job', 'member', 'gomap', 'studioscene')  # those that load a scene or people: the phase
    LOAD_COMMANDS = ('scene', 'hscene', 'job', 'member', 'outfit', 'clothes', 'cycle', 'gomap', 'studioscene')

    def call(self, client, command, args=None, timeout=None):
        """2026-11-17 (priority yielding, step 3): before a command that loads into video memory (a scene, a job, a card or
        outfit swapped, another map), while the card is over its limit and a script of a higher priority waits for a slot,
        this one waits (at most 10 minutes, then loads anyway; the wait is printed and kept in times['load_waits'])"""
        if command in self.LOAD_COMMANDS:
            t0, told = time.time(), False
            while time.time() - t0 < 600:
                used = gpu_used_mb()
                limit = CARD_LIMIT_MB - (USER_GAME_MARGIN_MB if user_game_running() else 0)
                ahead = [w for w in _waiters() if _rank(w) > PRIORITIES.get(self.priority, 1)]
                if used < 0 or used <= limit or not ahead:
                    break
                if not told:
                    print('kksr: %s waits before %s: card %d MB of %d, %d of a higher priority waiting' % (self.instance, command, used, limit, len(ahead)), flush=True)
                    told = True
                time.sleep(3)
            if told:
                self.times.setdefault('load_waits', []).append(round(time.time() - t0, 1))
        if command not in self.SCENE_COMMANDS:
            return self._call(client, command, args, timeout)
        self._begin_loading(command, alive=lambda: self._call(client, 'ping', None, 60))
        settled = False
        try:
            result = self._call(client, command, args, timeout)  # it answers when the scene is loaded and its settle= is over
            settled = True
            return result
        finally:
            self._end_loading(settled)

    def _call(self, client, command, args, timeout):
        """the command sent; UserNeedsMemory instead of "the game ended" when it was ended for the user's game (give_way.py)"""
        try:
            if not getattr(self, 'gave_way', None):
                return super().call(client, command, args, timeout)
        except BotError:
            if not getattr(self, 'gave_way', None):
                raise
        raise give_way.UserNeedsMemory(self.gave_way)

    def _yield_to_user(self):
        """2026-11-17 (priority yielding, step 2): while this session holds its slot, its game runs below normal CPU priority
        whenever the user's own game runs, and at normal priority again when it is gone (checked every 15 s).
        2026-11-18: any game (usergame.py), and the GPU scheduling priority too - set again every 15 s until it holds (the
        call fails until the game has made its D3D device)"""
        below = bool(getattr(self, 'user_game', False))  # how it was started (below normal if the user's game ran then)
        gpu_done = None  # the GPU class confirmed for this state (None: not yet)
        gpu_lowered = False  # set below normal at some time (then normal is set again when the user stops)
        while self._slot:
            pid = getattr(self, 'pid', None)
            if pid:
                want = user_game_running()
                if want != below and usergame.set_cpu_priority(pid, want):
                    below = want
                    gpu_done = None
                    games = usergame.user_games()
                    print('kksr: %s runs at %s CPU priority (%s)' % (self.instance, 'below normal' if want else 'normal',
                          "the user plays: " + ', '.join(sorted(set('%s (%s)' % (g['name'], g['why']) for g in games))) if want else "the user's game is gone"),
                          flush=True)
                if gpu_done != below and (below or gpu_lowered):
                    if usergame.set_gpu_priority(pid, 'below_normal' if below else 'normal'):
                        gpu_done = below
                        gpu_lowered = gpu_lowered or below
                        print('kksr: %s GPU scheduling priority %s' % (self.instance, 'below normal' if below else 'normal'), flush=True)
                # 2026-11-18: this instance past its tier's figure is said (once per 1 GB more); since 12-12 the peak
                try:
                    most = TIERS[self.tier][0] if self.tier else 0
                    holds = gpu_dedicated_by_pid().get(pid, 0)
                    if most and holds > most and holds >= getattr(self, '_over_told', 0) + 1024:
                        self._over_told = holds
                        print('kksr: WARNING %s holds %d MB of video memory, over its tier\'s %d MB peak (%s)' % (self.instance, holds, most, self.tier), flush=True)
                    self._watch_budget()
                except Exception:
                    pass
            time.sleep(15)

    def _watch_budget(self):
        """2026-12-12: the moments Windows' budget for this game (DXGI, the bridge's perf csv, a row a second) was under what it held:
        the rest goes to system memory and the game stutters. A line when it begins, worse by 1 GB, and when it ends"""
        folder = os.path.join(self.instance, 'BepInEx', 'KKS_RTBridge_perf')
        state = self.__dict__.setdefault('_budget_state', {'file': None, 'at': 0, 'columns': None, 'over': 0, 'worst': 0, 'rows': 0})
        files = [os.path.join(folder, n) for n in os.listdir(folder) if n.startswith('perf_') and n.endswith('.csv')] if os.path.isdir(folder) else []
        files = [f for f in files if os.path.getmtime(f) >= self.times.get('started_at', 0)]
        if not files:
            return
        newest = max(files, key=os.path.getmtime)
        if newest != state['file']:
            state.update(file=newest, at=0, columns=None)
        with open(newest, 'rb') as f:
            f.seek(state['at'])
            data = f.read()
        end = data.rfind(b'\n')
        if end < 0:
            return
        state['at'] += end + 1
        for row in csv.reader(data[:end].decode('utf-8-sig', 'replace').splitlines()):
            if state['columns'] is None:
                state['columns'] = {n: i for i, n in enumerate(row)}
                continue
            try:
                used, budget = (float(row[state['columns'][n]]) for n in ('vram_used_mb', 'vram_budget_mb'))
            except (KeyError, IndexError, ValueError):
                continue
            over = used - budget
            if budget > 0 and over > 0:
                state['rows'] += 1
                if over > state['worst'] + 1024 or state['over'] <= 0:
                    print('kksr: WARNING %s: video memory over Windows\' budget by %d MB at %s (holds %d, budget %d): the rest is in system memory' % (
                        os.path.basename(self.instance), over, row[0], used, budget), flush=True)
                    state['worst'] = max(over, state['worst'])
            elif state['over'] > 0:
                print('kksr: %s: back under Windows\' video memory budget at %s' % (os.path.basename(self.instance), row[0]), flush=True)
            state['over'] = over if budget > 0 else 0
        if state['rows']:
            self.times['vram_over_budget'] = {'rows': state['rows'], 'worst_mb': round(state['worst'])}

    def _slot_game(self):
        """the game's pid into this script's slot (the others' admission reads its video memory by it)"""
        if not self._slot or not getattr(self, 'pid', None):
            return
        try:
            with open(self._slot, encoding='utf-8') as f:
                r = json.load(f)
            r['game'] = self.pid
            with open(self._slot, 'w', encoding='utf-8') as f:
                json.dump(r, f)
        except (OSError, ValueError):
            pass

    def _release_slot(self):
        self._end_loading()
        if self._slot:
            try:
                os.remove(self._slot)
            except OSError:
                pass
            self._slot = None

    def _record_build(self):
        """which build this session ran: the instance's DLL hashes (instance.json) and the checkout's HEAD"""
        rec = {'instance': self.instance, 'tier': self.tier, 'size': list(self.size), 'cache': _cache_state()}
        try:
            with open(os.path.join(self.instance, 'instance.json'), encoding='utf-8') as f:
                manifest = json.load(f)
            rec['mod'] = manifest.get('mod')
            rec['dlls'] = manifest.get('dlls')
            rec['built'] = manifest.get('built')
        except (OSError, ValueError):
            pass
        checkout = getattr(self, 'checkout', None) or rec.get('mod')
        if checkout:
            try:
                rec['head'] = subprocess.run(['git', '-C', checkout, 'rev-parse', 'HEAD'], capture_output=True, text=True, timeout=20).stdout.strip()
                rec['dirty'] = bool(subprocess.run(['git', '-C', checkout, 'status', '--porcelain', '--untracked-files=no'],
                                                   capture_output=True, text=True, timeout=20).stdout.strip())
            except (OSError, subprocess.SubprocessError):
                pass
        self.times['build'] = rec
        try:
            with open(os.path.join(self.folder, 'instance_build.json'), 'w', encoding='utf-8') as f:
                json.dump(rec, f, indent=1)
        except OSError:
            pass

    def _pool_file(self):
        return os.path.join(self.instance, 'pool.json')

    def _from_pool(self):
        """the instance waiting in the pool taken: True, or False when none waits (then a cold start)"""
        try:
            with open(self._pool_file(), encoding='utf-8') as f:
                waiting = json.load(f)
        except (OSError, ValueError):
            return False
        pid, folder = waiting.get('pid'), waiting.get('folder')
        if not pid or not folder or not _process_alive(int(pid)) or not os.path.exists(os.path.join(folder, 'host_ready.json')):
            try:
                os.remove(self._pool_file())
            except OSError:
                pass
            return False
        os.remove(self._pool_file())  # taken: nobody else takes it
        t0 = time.time()
        # the waiting instance lets go of its light hold on the lock first (a heavy job needs it alone), then the job takes it
        for stale in ('released.json',):
            if os.path.exists(os.path.join(folder, stale)):
                os.remove(os.path.join(folder, stale))
        with open(os.path.join(folder, 'handover.json'), 'w', encoding='utf-8') as f:
            f.write('{}')
        while not os.path.exists(os.path.join(folder, 'released.json')):
            if not _process_alive(int(pid)) or time.time() - t0 > 30:
                return False
            time.sleep(0.1)
        self._take_lock()
        import instance as instance_tool
        hashes = instance_tool.refresh_late(self.instance)
        self.folder, self.pid = folder, int(pid)
        self._slot_game()
        with open(os.path.join(folder, 'session.json'), 'w', encoding='utf-8') as f:
            json.dump({'background': True, 'idle': self.idle, 'timeout': self.timeout}, f)
        ready = os.path.join(folder, 'ready.json')
        if os.path.exists(ready):
            os.remove(ready)
        with open(os.path.join(folder, 'attach.json'), 'w', encoding='utf-8') as f:
            json.dump({'mod': hashes, 'at': time.strftime('%H:%M:%S')}, f)
        while not os.path.exists(ready):
            if not _process_alive(self.pid):
                self._release_lock()
                raise BotError('the pooled instance ended before the bot was ready (%s)' % folder)
            if time.time() - t0 > 300:
                raise BotError('the pooled instance\'s bot was not ready 5 min after the attach (%s)' % folder)
            time.sleep(0.2)
        self.times['ready'] = time.time() - t0
        self.times['pool'] = {'waited_since': waiting.get('started'), 'mod': hashes}
        attached = os.path.join(folder, 'attached.json')
        if os.path.exists(attached):
            with open(attached, encoding='utf-8') as f:
                self.times['pool']['host'] = json.load(f)
        with open(ready, encoding='utf-8') as f:
            self.super_resolution = json.load(f).get('superResolution')
        self.memory('title')
        print('kksr: pooled instance %s serving %.1f s after the hand-over (pid %d), session %s' % (
            self.instance, self.times['ready'], self.pid, folder), flush=True)
        return True

    def start(self, lock_hours=None):
        kept = getattr(self, 'kept_from', None)
        if kept:
            # block 3: the session the last script left: its game, its folder, its scene (a scene command with the same keys
            # keeps it); built from the same checkout - a changed build is not swapped into a running game (needs_build next time)
            t0 = time.time()
            self.folder, self.pid = kept['folder'], int(kept['pid'])
            # 2026-11-18 (the liquid line's runs had no liquid statistics on a kept session): the game goes on serving from the folder of
            # the script that started it, and its log is the instance's. What this script makes is handed to the folder it
            # named when it ends (_hand_results): from this moment, the log from this size
            self._taken_at = kept.get('since') or time.time()  # when the last script left it: what is newer is this script's
            try:
                self._log_from = os.path.getsize(os.path.join(self.instance, 'output_log.txt'))
            except OSError:
                self._log_from = 0
            try:
                os.remove(os.path.join(self.instance, 'keep.json'))
            except OSError:
                pass
            self._take_slot()
            self._take_lock()
            give_way.watch(self)
            self._record_build()
            self.times['ready'] = time.time() - t0
            self.times['kept'] = kept
            print('kksr: the session %s left by the last script taken (pid %d) in %.1f s' % (self.folder, self.pid, self.times['ready']), flush=True)
            return self
        os.makedirs(self.folder, exist_ok=True)
        self._take_slot()
        self._record_build()
        if self.pool == 'use' and self._from_pool():
            return self
        exe = os.path.join(self.instance, 'CharaStudio.exe' if self.studio else 'KoikatsuSunshine.exe')
        if os.environ.get('KKSR_APP') == '1':  # 2026-12-13 (WP9 stage 2): our own program, KKS a library in it
            exe = os.path.join(self.instance, 'KKSRStudio.exe' if self.studio else 'KKSR.exe')
        if not os.path.exists(exe):
            raise BotError('no instance at ' + self.instance + ' (instance.py build)')
        os.makedirs(os.path.join(self.folder, 'inbox'), exist_ok=True)
        os.makedirs(os.path.join(self.folder, 'outbox'), exist_ok=True)
        for stale in ('ready.json', 'host_ready.json', 'heartbeat.json', 'hung.json'):
            p = os.path.join(self.folder, stale)
            if os.path.exists(p):
                os.remove(p)
        with open(os.path.join(self.folder, 'session.json'), 'w', encoding='utf-8') as f:
            json.dump({'background': True, 'idle': self.idle, 'timeout': self.timeout}, f)
        if self.pool != 'start':
            self._take_lock()  # a pooled start waits at the title without rays: no lock until it is used
        self._prefs_in()
        args = [exe, '-rtbot-serve', self.folder, '-kksr', self.folder, '-popupwindow', '-screen-fullscreen', '0',
                '-screen-width', str(self.size[0]), '-screen-height', str(self.size[1]),
                '-rtbot-upscale', self.upscale, '-rtbot-upscale-quality', self.upscale_quality]
        if self.size[0] <= 1920:
            args.append('-rtbot-fast')
        if os.path.basename(exe).lower().startswith('kksr') and not getattr(self, 'keep', False) and self.pool != 'start':
            args += ['-kksr-owner', str(os.getpid())]  # 2026-12-13: our program ends with this script (standalone/app/kksr_app.cpp)
        try:
            with open(os.path.join(self.instance, 'instance.json'), encoding='utf-8') as f:
                if json.load(f).get('late'):
                    args.append('-kksr-late')  # the host loads the mod and the bot at the title
                elif self.pool == 'start':
                    raise BotError('the pool needs an instance built with --late (instance.py build %s --late)' % os.path.basename(self.instance))
        except (OSError, ValueError):
            pass
        if self.pool == 'start':
            # 2026-11-17: 10 min at most waiting, registered in the render lock as a light run
            args += ['-kksr-pool', '-kksr-pool-idle', '600', '-kksr-lock', LOCK]
        ready = os.path.join(self.folder, 'host_ready.json' if self.pool == 'start' else 'ready.json')
        for attempt in (1, 2):
            self._wait_start_turn()
            self._begin_loading('start')  # 2026-12-12: until the first scene has settled (call), or the title's short while is over
            mark = os.path.join(STARTING, '%d.txt' % os.getpid())
            os.makedirs(STARTING, exist_ok=True)
            with open(mark, 'w', encoding='utf-8') as f:
                f.write('%s, %s' % (self.instance, self.folder))
            # between the slot and here it waited for others' loads: the user may have started theirs meanwhile. Nothing held while
            # waiting, then the whole turn again
            while user_first.held():
                self._release_lock()
                self._release_slot()
                self._take_slot()
                if self.pool != 'start':
                    self._take_lock()
            t0 = self.times['started_at'] = time.time()
            # while the user's own game runs, below normal CPU priority (BELOW_NORMAL_PRIORITY_CLASS): theirs goes first
            flags = 0x00004000 if getattr(self, 'user_game', False) else 0
            # 2026-12-12 (a browser's video stuttered as instances started): on a desktop of its own, its window never on the user's
            # screen (desktop.py). KKSR_DESKTOP=0, or Windows refusing: on the user's, pushed under the others as before
            self._process = None
            if os.environ.get('KKSR_DESKTOP') != '0':
                try:
                    self._process = desktop.start(args, cwd=self.instance, env=instance_env(), creationflags=flags)
                except OSError as e:
                    print('kksr: no desktop of its own for the instance (%s): its window on the user\'s' % e, flush=True)
            if self._process is None:
                self._process = subprocess.Popen(args, cwd=self.instance, env=instance_env(), creationflags=flags)
            self.pid = self._process.pid
            # 2026-12-12: onto the P cores, the E cores are the builds' (a timed run stays on every processor)
            self.pinned = (not getattr(self, 'power_gate', 0)) and _pin_game(self.pid)
            self._slot_game()
            # 2026-12-13 (the VRAM line): the driver's 16 GB shader cache out of the working set until the plugin's thread is up;
            # and the user's game first when the card runs short (give_way.py)
            start_trim.watch(self.pid)
            if attempt == 1 and self.pool != 'start':
                give_way.watch(self)
            if isinstance(self._process, subprocess.Popen):
                _push_back_later(self.pid)  # never in front, never taking the focus
            with open(os.path.join(self.folder, 'launcher.log'), 'a', encoding='utf-8') as f:
                f.write('%s starting %s (pid %d, attempt %d, %s): %s\n' % (time.strftime('%H:%M:%S'), exe, self.pid, attempt,
                        'on the user\'s desktop' if isinstance(self._process, subprocess.Popen) else 'on a desktop of its own', ' '.join(args[1:])))
            if self._wait_ready(ready, t0, mark):
                break
            if getattr(self, 'gave_way', None):
                self._finish()
                raise give_way.UserNeedsMemory(self.gave_way)
            # 2026-11-17: twice an instance ended early in its start (Mono / device creation) while another game started beside
            # it: the log kept, one more try
            try:
                import shutil
                shutil.copy2(os.path.join(self.instance, 'output_log.txt'), os.path.join(self.folder, 'game_failed_start%d.log' % attempt))
            except OSError:
                pass
            self.times.setdefault('failed_starts', []).append(dict(exit=self._process.returncode, seconds=round(time.time() - t0, 1)))
            if attempt == 2:
                self._finish()
                raise BotError('the game ended before the bot was ready, twice (exit %s; %s)' % (self._process.returncode, self.folder))
        self.times['ready'] = time.time() - t0
        if self.pool == 'start':
            # waiting in the pool: the registry put back, the process left running, its place written for pool='use'
            self._prefs_out()
            with open(self._pool_file(), 'w', encoding='utf-8') as f:
                json.dump({'pid': self.pid, 'folder': self.folder, 'started': time.strftime('%Y-%m-%dT%H:%M:%S'),
                           'title_s': round(self.times['ready'], 1)}, f)
            print('kksr: instance %s waits in the pool after %.1f s (pid %d), session %s' % (
                self.instance, self.times['ready'], self.pid, self.folder), flush=True)
            return self
        with open(ready, encoding='utf-8') as f:
            info = json.load(f)
        self.super_resolution = info.get('superResolution')
        host = os.path.join(self.folder, 'host_ready.json')
        if os.path.exists(host):
            with open(host, encoding='utf-8') as f:
                self.times['host'] = json.load(f)
        self.memory('title')
        print('kksr: instance %s serving after %.1f s (pid %d), session %s; memory at the title %s' % (
            self.instance, self.times['ready'], self.pid, self.folder, self.times['memory']['title']), flush=True)
        return self

    def memory(self, label):
        """the process's memory now, kept under times['memory'][label] (private, working set, GPU dedicated and shared, MB)"""
        m = process_memory(self.pid) if self.pid else {}
        self.times.setdefault('memory', {})[label] = m
        return m

    def _wait_start_turn(self):
        """run_jobs.ps1's rule: while another game's (or instance's) start mark is there and fresh, wait (10 min at most)"""
        start = time.time()
        while time.time() - start < 600:
            others = []
            try:
                for n in os.listdir(STARTING):
                    owner = n[:-4]
                    p = os.path.join(STARTING, n)
                    if n.endswith('.txt') and owner.isdigit() and int(owner) != os.getpid() and _owner_alive(owner, p) \
                            and time.time() - os.path.getmtime(p) < 600:
                        others.append(n)
            except OSError:
                pass
            if not others:
                return
            time.sleep(2)

    def _wait_ready(self, ready, t0, mark):
        """True once the bot is ready; False if the game ended first. The start mark goes when ready (or after 5 min)."""
        try:
            while not os.path.exists(ready):
                if self._process.poll() is not None:
                    return False
                if time.time() - t0 > 600:
                    self.close()
                    raise BotError('the bot was not ready 10 min after the start (%s)' % self.instance)
                if time.time() - t0 > 300 and os.path.exists(mark):
                    os.remove(mark)
                time.sleep(0.5)
            self._at_title()
            return True
        finally:
            if os.path.exists(mark):
                try:
                    os.remove(mark)
                except OSError:
                    pass

    def alive(self):
        if self._process is None:
            return bool(self.pid) and _process_alive(self.pid)  # a pooled instance: started by another process
        return self._process.poll() is None

    def _finish(self):
        self._prefs_out()
        self._release_lock()
        self._release_slot()
        if self.pool != 'start':
            self._refill_pool()
        self._hand_results()

    def _hand_results(self):
        """game.log, and on a kept session this script's files, where the script looks for them (2026-11-18).
        A session of its own: <folder>\\game.log = the instance's log (as before; now also when the game is left serving).
        A kept session taken over: the game serves from the first script's folder. The files made since this script took it
        (pictures, records, burst folders' files are not followed: top level only) are hard-linked (copied across volumes)
        into the folder this script named, and the log from the moment it took the session is written there as game.log;
        the first script's own game.log is left as it wrote it."""
        import shutil
        log = os.path.join(self.instance, 'output_log.txt')
        start = getattr(self, '_log_from', 0)
        own = not getattr(self, 'kept_from', None)
        asked = getattr(self, 'asked_folder', None)
        target = self.folder if own else asked
        if not target:
            return  # a kept session whose script named no folder: it reads Session.folder, where everything already is
        try:
            os.makedirs(target, exist_ok=True)
            if os.path.exists(log):
                with open(log, 'rb') as f:
                    f.seek(start)
                    data = f.read()
                if start:
                    data = data[data.find(b'\n') + 1:]  # from the next whole line
                with open(os.path.join(target, 'game.log'), 'wb') as out:
                    out.write(data)
        except OSError as e:
            print('kksr: game.log not written to %s (%s)' % (target, e), flush=True)
        if own or os.path.normcase(os.path.abspath(target)) == os.path.normcase(os.path.abspath(self.folder)):
            return
        since = getattr(self, '_taken_at', 0)
        handed = 0
        try:
            for name in os.listdir(self.folder):
                src = os.path.join(self.folder, name)
                if not os.path.isfile(src) or name in ('game.log', 'times.json') or os.path.getmtime(src) < since:
                    continue
                dst = os.path.join(target, name)
                try:
                    if os.path.exists(dst):
                        os.remove(dst)
                    try:
                        os.link(src, dst)
                    except OSError:
                        shutil.copy2(src, dst)
                    handed += 1
                except OSError:
                    pass
            with open(os.path.join(target, 'times.json'), 'w', encoding='utf-8') as f:
                json.dump(self.times, f, indent=1)
        except OSError:
            pass
        print('kksr: a kept session: %d files of this script and its part of the log handed to %s (the game serves from %s)' % (
            handed, target, self.folder), flush=True)

    def close(self):
        if getattr(self, 'keep', False) and self.alive():
            # block 3: the game left serving for the next script (its scene kept; the bot's idle time ends it); its lock and
            # slot let go - the next one takes them again
            with open(os.path.join(self.instance, 'keep.json'), 'w', encoding='utf-8') as f:
                json.dump({'pid': self.pid, 'folder': self.folder, 'since': time.time()}, f)
            give_way.start_guard(self.pid, os.path.join(self.instance, 'keep.json'))
            self._prefs_out()
            self._release_lock()
            self._release_slot()
            if not getattr(self, 'kept_from', None):
                with open(os.path.join(self.folder, 'times.json'), 'w', encoding='utf-8') as f:
                    json.dump(self.times, f, indent=1)
            self._hand_results()  # 2026-11-18: game.log (and a taken session's files) also when the game is left serving
            print('kksr: %s left serving for the next script (KKSBOT_INSTANCE_KEEP)' % self.instance, flush=True)
            return
        if self.alive():
            try:
                self.call('session', 'hello', {'script': __file__, 'modules': ['core']}, timeout=30)
                self.call('session', 'quit', timeout=60)
            except BotError:
                pass
            if self._process is None:
                # a pooled instance (another process started it): waited for by its pid, ended by it only if it hangs
                deadline = time.time() + 60
                while _process_alive(self.pid) and time.time() < deadline:
                    time.sleep(0.5)
                if _process_alive(self.pid):
                    subprocess.call(['taskkill', '/PID', str(self.pid), '/F'], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            else:
                try:
                    self._process.wait(timeout=60)
                except subprocess.TimeoutExpired:
                    self._process.kill()  # this instance's own process only
                    self._process.wait(timeout=30)
        self._finish()
        with open(os.path.join(self.folder, 'times.json'), 'w', encoding='utf-8') as f:
            json.dump(self.times, f, indent=1)
