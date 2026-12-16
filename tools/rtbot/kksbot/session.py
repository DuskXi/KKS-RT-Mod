"""A game serving bot scripts (the render bot's scripted API, BotServer.cs).

A session is one start of the test copy's game with the bot serving commands from a folder: started through
run_jobs.ps1 -Serve (the render lock, the user's live log kept, FreeHDefaults / saves / window settings backed up and put
back), or attached to when another script already started it. Commands go in as files (inbox/<n>.json) and come back as
files (outbox/<n>.json); every one is also in the folder's audit.jsonl. No network.
"""
import ctypes
import json
import os
import subprocess
import sys
import time

RTBOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))  # tools/rtbot
ROOT = os.path.dirname(os.path.dirname(RTBOT))  # the checkout


class BotError(Exception):
    """A command refused or failed (the bot's own reason), or the game gone."""


def _process_alive(pid, since=None):
    """The process runs. since (Unix seconds): when the record naming it was written, its owner running then - a process made
    later is another one that got the number (2026-12-12: after a reboot the slots of dead scripts could pass as living ones)."""
    # never os.kill(pid, 0) on Windows: that ends the process
    handle = ctypes.windll.kernel32.OpenProcess(0x1000, False, int(pid))  # PROCESS_QUERY_LIMITED_INFORMATION
    if not handle:
        return False
    try:
        code = ctypes.c_ulong()
        ctypes.windll.kernel32.GetExitCodeProcess(handle, ctypes.byref(code))
        if code.value != 259:  # STILL_ACTIVE
            return False
        if since is not None:
            times = [ctypes.c_ulonglong() for _ in range(4)]  # made, ended, kernel, user: FILETIME, 100 ns since 1601
            if ctypes.windll.kernel32.GetProcessTimes(handle, *(ctypes.byref(t) for t in times)):
                return times[0].value / 1e7 - 11644473600 <= since + 5
        return True
    finally:
        ctypes.windll.kernel32.CloseHandle(handle)


def describe_upscale(state):
    """A picture json's / ready.json's 'superResolution' in a few words: 'Dlss Quality 2560x1440 -> 3840x2160',
    'native (MSAA 8x)', 'unknown' (a bot older than 2026-11-12)."""
    if not state:
        return 'unknown'
    mode = state.get('mode')
    if mode in ('Off', 'none'):
        return 'native (MSAA %sx)' % state.get('msaa')
    text = '%s %s' % (mode, state.get('quality'))
    if state.get('running'):
        return text + ' %sx%s -> %sx%s' % (state.get('innerWidth'), state.get('innerHeight'), state.get('outputWidth'), state.get('outputHeight'))
    return text + ' (not running yet, status %s)' % state.get('status')


def _instance_mode(kw):
    """2026-11-17 (the standalone renderer; docs/standalone/使用手册.md "各线用自己的实例"): KKSBOT_INSTANCE=1 in the
    environment, or Session(instance=True): the session runs in this checkout's own renderer instance instead of the shared
    test copy - no install into it, no queue behind other lines' light runs"""
    if 'instance' in kw:
        return bool(kw['instance'])
    return os.environ.get('KKSBOT_INSTANCE') == '1'


class Session:
    def __new__(cls, *args, **kw):
        if cls is Session and _instance_mode(kw):
            kksr = os.path.join(ROOT, 'tools', 'standalone', 'kksr')
            if not os.path.exists(os.path.join(kksr, 'launch.py')):
                raise BotError('KKSBOT_INSTANCE=1 but this checkout has no standalone renderer (%s): merge the standalone-renderer '
                               'branch first, or run without it' % kksr)
            if kksr not in sys.path:
                sys.path.insert(0, kksr)
            from launch import InstanceSession
            return InstanceSession.for_line(*args, **kw)
        return super().__new__(cls)

    """One serving game. Session().start() waits for the render lock (another line's run first) and for the title.

    folder: the session's folder (default renders/<time>_session); game: the test copy (default: the checkout's
    local.game.txt, else G:/Koikatsu Party); timeout: the whole session's limit in s; idle: the game ends after this many s
    without a command (the lock is shared: a forgotten session must not hold it); foreground: the game in front; install:
    the checkout's built plugin and bot (bin/KKS_RTBridge, bin/KKS_RTBot) installed once the lock is held, before the game
    starts (an install cannot slip in under another line's run); checkout: whose run_jobs.ps1 and build (default this one).

    Super resolution (2026-11-12, docs/bot/超分默认.md): a session renders native by default (the game's own resolution and
    MSAA) until DLSS's picture is confirmed close to native; DLSS quality (less video memory, about 19 ms instead of 32.5 for
    a 4K single character) is chosen explicitly: dlss=True, or dlss=None (default) and the script started with --dlss or the
    environment KKSBOT_DLSS=1 (scripts whose argparse refuses unknown arguments). native=True: native whatever else says;
    native=False: DLSS quality. upscale: any mode by name ('Dlss', 'Fsr', 'Bilinear', 'Off'), upscale_quality ('Quality',
    'Balanced', 'Performance', 'UltraPerformance'). What ran is in self.super_resolution once started (the bot's ready.json),
    in every picture's json ('superResolution') and in the shot and frame-time log lines."""

    def __init__(self, folder=None, game=None, timeout=3 * 3600, idle=600, foreground=False, install=False, vanilla=False, studio=False,
                 fast=False, checkout=None, native=None, dlss=None, upscale=None, upscale_quality='Quality', ignore_hold=False,
                 power_gate=0, load='heavy', any_copy=False, instance=None, tier=None):
        # instance / tier: the standalone renderer's switch (Session.__new__); without it a test copy session as always
        # 2026-11-14 (each run declares its load; two light runs go at once, before heavy ones; docs/bot/双实例.md):
        # load='light' - at most two characters (an H room, a small studio scene), no timing or performance figures, no card
        # census, no 17-character map: it may run beside another light run, one per test copy. load='heavy' (the default): the
        # machine to itself. any_copy=True (light only): whichever test copy is free (<test copy> or ...\RT2)
        if load not in ('heavy', 'light'):
            raise BotError("load is 'heavy' or 'light', not %r" % (load,))
        if load == 'light' and power_gate:
            raise BotError('a timed run (power_gate) is heavy: it needs the machine to itself')
        self.load, self.any_copy = load, bool(any_copy) and load == 'light'
        # 2026-11-13: ignore_hold=True passes run_jobs.ps1 -IgnoreHold - only for the build BUILD_HOLD.md names; with install=True
        # and a hold present, start() refuses at once instead of queueing for the lock and refusing there
        self.ignore_hold = ignore_hold
        # 2026-11-13: timing runs: power_gate=W (run_jobs.ps1 -PowerGate) - with the lock held and no game running, the card must
        # draw under W watts before the game starts (up to 300 s). The result, once started: self.power_gate_result (the dict of
        # power_gate.json: quiet True / False / None without nvidia-smi, waitedSeconds, lastWatts) and power_gate_line()
        self.power_gate = int(power_gate or 0)
        self.power_gate_result = None
        # 2026-11-12 (look bench): another checkout's run_jobs.ps1, so install= puts that checkout's build in (a worktree that only
        # changes tools has no bin of its own; the main checkout's bin is the current build)
        self.rtbot = os.path.join(os.path.abspath(checkout), 'tools', 'rtbot') if checkout else RTBOT
        self.studio = studio  # 2026-11-11: CharaStudio.exe instead of the game (Bot.studio_scene loads a scene file)
        self.fast = fast  # 2026-11-12: 1920 x 1080, no MSAA (run_jobs -Fast): look tests, not performance
        # 2026-11-12: super resolution (the docstring): native unless DLSS (or another mode) is asked for
        if native is True:
            mode = 'Off'
        elif upscale:
            mode = upscale
        elif native is False or dlss is True or (dlss is None and ('--dlss' in sys.argv or os.environ.get('KKSBOT_DLSS') == '1')):
            mode = 'Dlss'
        else:
            mode = 'Off'
        self.upscale, self.upscale_quality = mode, upscale_quality
        self.native = mode == 'Off'
        self.super_resolution = None  # the bot's ready.json: what the session runs with
        self.vanilla = vanilla  # 2026-11-11: run_jobs.ps1 -Vanilla (the bridge and Graphics Port set aside: the game's own baseline)
        self.folder = os.path.abspath(folder or os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_session'))
        self.game, self.timeout, self.idle, self.foreground, self.install = game, int(timeout), int(idle), foreground, install
        self._launcher = None
        self.pid = None

    @classmethod
    def attach(cls, folder):
        """A session another script started (its folder): the game must still be serving."""
        s = cls(folder, instance=False)  # an existing session: never redirected to an instance
        ready = os.path.join(s.folder, 'ready.json')
        if not os.path.exists(ready):
            raise BotError('no serving game in ' + s.folder)
        with open(ready, encoding='utf-8') as f:
            s.pid = json.load(f).get('pid')
        if not s.alive():
            raise BotError('the game of ' + s.folder + ' has ended')
        return s

    def start(self, lock_hours=3):
        hold = os.path.join(os.path.dirname(os.path.dirname(self.rtbot)), 'BUILD_HOLD.md')
        if self.install and not self.ignore_hold and os.path.exists(hold):
            raise BotError('install held: ' + hold + ' is present (read it). Run without install=True against what is in the '
                           'test copy, or pass ignore_hold=True only if that file names you.')
        os.makedirs(self.folder, exist_ok=True)
        args = ['powershell', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', os.path.join(self.rtbot, 'run_jobs.ps1'),
                '-Serve', '-RunDir', self.folder, '-Timeout', str(self.timeout), '-Idle', str(self.idle)]
        if self.game:
            args += ['-Game', self.game]
        if self.foreground:
            args.append('-Foreground')
        if self.install:
            args.append('-Install')
        if self.ignore_hold:
            args.append('-IgnoreHold')
        if self.power_gate > 0:
            args += ['-PowerGate', str(self.power_gate)]
        args += ['-Load', self.load]  # 2026-11-14
        if self.any_copy:
            args.append('-AnyCopy')
        if self.vanilla:
            args.append('-Vanilla')
        if self.studio:
            args.append('-Studio')
        if self.fast:  # 2026-11-12: a fast look test (1920 x 1080, no MSAA): not for performance measurements
            args.append('-Fast')
        # 2026-11-12: the session's super resolution, always said (Off: the native picture, MSAA as the game has it)
        args += ['-Upscale', self.upscale, '-UpscaleQuality', self.upscale_quality]
        log = open(os.path.join(self.folder, 'launcher.log'), 'a', encoding='utf-8')
        self._launcher = subprocess.Popen(args, stdout=log, stderr=subprocess.STDOUT, cwd=self.rtbot)
        ready = os.path.join(self.folder, 'ready.json')
        deadline = time.time() + lock_hours * 3600 + 600
        told = False
        # 2026-11-12 (a studio stuck in its Init scene held the lock for an hour): once the launcher has started
        # the game, 10 minutes for it to be ready (the bot itself gives up after 5 and ends the game)
        launcher_log, started_at = os.path.join(self.folder, 'launcher.log'), None
        while not os.path.exists(ready):
            if self._launcher.poll() is not None:
                why = self.hung()
                raise BotError('the launcher ended before the game was ready' + (': ' + why if why else '') + ': ' + launcher_log)
            if time.time() > deadline:
                raise BotError('no serving game after %d h (the render lock, or the game\'s start)' % lock_hours)
            if started_at is None:
                try:
                    with open(launcher_log, encoding='utf-8', errors='replace') as f:
                        if 'starting the game' in f.read():
                            started_at = time.time()
                except OSError:
                    pass
            elif time.time() - started_at > 600:
                raise BotError('the game started but was not ready after 10 min (see run.log / launcher.log in %s)' % self.folder)
            if not told and time.time() > deadline - lock_hours * 3600 - 540:
                print('kksbot: waiting for the render lock and the game (' + self.folder + ')')
                told = True
            time.sleep(1)
        with open(ready, encoding='utf-8') as f:
            info = json.load(f)
        self.pid = info.get('pid')
        self.super_resolution = info.get('superResolution')
        print('kksbot: bot %s serving (%s commands), session %s; super resolution: %s' % (
            info.get('version'), info.get('commands'), self.folder, describe_upscale(self.super_resolution)))
        if self.power_gate > 0:
            try:
                with open(os.path.join(self.folder, 'power_gate.json'), encoding='utf-8') as f:
                    self.power_gate_result = json.load(f)
            except (OSError, ValueError):
                self.power_gate_result = None
            print('kksbot: ' + self.power_gate_line())
        return self

    def power_gate_line(self):
        """One line on the power gate before the game started (power_gate=W), for a report beside the frame times."""
        if self.power_gate <= 0:
            return 'power gate: not asked'
        g = self.power_gate_result
        if not g:
            return 'power gate: NO RESULT (run_jobs.ps1 without -PowerGate? power_gate.json missing): timings unchecked'
        last = ', '.join(str(w) for w in (g.get('lastWatts') or []))
        if g.get('quiet') is None:
            return 'power gate: nvidia-smi not found, the card unchecked'
        if g.get('quiet'):
            return 'power gate: the card under %s W before the game (after %s s; last %s W)' % (g.get('watts'), g.get('waitedSeconds'), last)
        return ('power gate: NOT QUIET - the card stayed over %s W for %s s before the game (last %s): other GPU work was '
                'running; these timings are not a baseline' % (g.get('watts'), g.get('waitedSeconds'), last))

    def alive(self):
        if self._launcher is not None and self._launcher.poll() is not None:
            return False
        return self.pid is None or _process_alive(self.pid)

    def hung(self):
        """2026-11-12: the watchdog's reason when run_jobs.ps1 ended the game as hung (hung.json in the session folder), else
        None. hung.json also holds the last command, how long it was stuck and the bot's last heartbeat; game_hung.log the
        game's log at that moment."""
        path = os.path.join(self.folder, 'hung.json')
        if not os.path.exists(path):
            return None
        try:
            with open(path, encoding='utf-8-sig') as f:
                return json.load(f).get('reason') or 'hung (no reason given)'
        except (OSError, ValueError):
            return 'hung (hung.json unreadable)'

    def _next_id(self):
        inbox = os.path.join(self.folder, 'inbox')
        ids = [int(n[:-5]) for n in os.listdir(inbox) if n.endswith('.json') and n[:-5].isdigit()]
        return max(ids) + 1 if ids else 1

    def call(self, client, command, args=None, timeout=None):
        """Sends one command and waits for its answer; returns its result, raises BotError when refused or failed."""
        n = self._next_id()
        request = {'id': n, 'client': client, 'command': command, 'args': args or {}}
        path = os.path.join(self.folder, 'inbox', '%d.json' % n)
        with open(path + '.tmp', 'w', encoding='utf-8') as f:
            json.dump(request, f, ensure_ascii=False)
        os.replace(path + '.tmp', path)
        answer_path = os.path.join(self.folder, 'outbox', '%d.json' % n)
        start = time.time()
        timeout = timeout or self.timeout + 60  # 2026-12-12: never without an end: the whole session's limit (the bot ends by it itself)
        next_hung_check = 0.0
        while not os.path.exists(answer_path):
            if time.time() >= next_hung_check:  # 2026-11-12: the watchdog (docs/bot/卡死检测.md) ended the game
                next_hung_check = time.time() + 1.0
                why = self.hung()
                if why:
                    raise BotError('%s: the watchdog ended the game: %s (hung.json in %s)' % (command, why, self.folder))
            if not self.alive():
                why = self.hung()
                if why:  # the watchdog ended it between two looks (hung.json is written just before the game is ended)
                    raise BotError('%s: the watchdog ended the game: %s (hung.json in %s)' % (command, why, self.folder))
                raise BotError('the game ended during ' + command + ' (see run.log in ' + self.folder + ')')
            if timeout and time.time() - start > timeout:
                raise BotError(command + ': no answer after %d s' % timeout)
            time.sleep(0.1)
        with open(answer_path, encoding='utf-8') as f:
            answer = json.load(f)
        if not answer.get('ok'):
            raise BotError(command + ': ' + str(answer.get('error')))
        return answer.get('result') or {}

    def close(self):
        """Ends the game (every script's settings put back) and waits for the launcher's restores."""
        if self.alive():
            try:
                self.call('session', 'hello', {'script': __file__, 'modules': ['core']})
                self.call('session', 'quit')
            except BotError:
                pass
        if self._launcher is not None:
            self._launcher.wait(timeout=600)
