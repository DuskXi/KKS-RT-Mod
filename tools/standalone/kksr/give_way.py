"""Instances give way to the user's game (2026-12-13, the main line; the VRAM line).

The user went from Free H into the main game with 17 characters beside a running instance: their game grew to 17.7 GB, the
instance held 3.9, the card was full and up to 4 GB of the user's game went to system memory. Until then a running game of the
user's only kept new instances from starting.

Now: while the user plays (usergame.py) and the card has less than FREE_MB left at two readings running, one instance ends its own
game at once and lets go of its slot - those left serving without a script first, then the lowest priority, then the one started
last; the next one follows only if the card is still short. Its script gets UserNeedsMemory from the command it is in. That is no
Exception: a script's own "except Exception" does not take it for a failed step, its "finally" still runs. Left uncaught it makes
the same script run again from its beginning (RERUNS times at most, a half result is never taken for a whole one), and that run
waits for its slot as any start does: not before the user's game has left enough room.

Since the same day the user's own KKS has the machine to itself, a level above heavy (user_first.py). So for a KoikatsuSunshine /
CharaStudio of the user's nothing is measured: every instance gives way the moment it is seen (looked at every second), its slot
and lock let go at once, and runs again - as often as it takes - once the user has stopped. The card's room decides only beside
their other games.

Two switches (2026-12-13, after the merge of both): the room-on-the-card rule as the VRAM line decided it, off until it has been
checked with real games (KKSR_GIVE_WAY=1 on); giving way to the user's game for certain, always (KKSR_USER_FIRST=0 off: only on
the user's own word).
"""
import os
import subprocess
import sys
import threading
import time

import user_first

FREE_MB = 3072
EVERY_S = 3.0
LOOK_S = 1.0  # for the user's own KKS
RERUNS = 3
RERUNS_USER = 1000  # given way to the user's own KKS: as often as they play
HERE = os.path.dirname(os.path.abspath(__file__))


class UserNeedsMemory(BaseException):
    """this session's game was ended for the user's game"""


def on():
    """the room-on-the-card rule (beside the user's other games): off until checked with real games (the VRAM line, 3bd3cd0)"""
    return os.environ.get('KKSR_GIVE_WAY', '0') == '1'


def watching():
    """either rule: the user's game for certain (always) or the card's room (on())"""
    return on() or user_first.on()


def card_free_mb():
    """what is left on the card, MB, the desktop and every process counted; None when unread"""
    import launch
    used = launch.gpu_used_mb()
    return launch.CARD_TOTAL_MB - used if used >= 0 else None


def short(state):
    """True when the user plays and the card was short at this reading and the one before (state: a dict the caller keeps)"""
    import usergame
    games = usergame.user_games()
    free = card_free_mb() if games else None
    state['count'] = state.get('count', 0) + 1 if free is not None and free < FREE_MB else 0
    state['why'] = '%s needs the card: %s MB left of the %d kept free' % (', '.join(sorted({g['name'] for g in games})), free, FREE_MB)
    return state['count'] >= 2


def first_to_go(records, kept, alive, priorities):
    """the pid of the game to end next: one left serving without a script, else the lowest priority, the last started of those"""
    for pid in sorted(kept):
        if alive(pid):
            return pid
    running = [r for r in records if r.get('game') and alive(r['game'])]
    if not running:
        return None
    return min(running, key=lambda r: (priorities.get(r.get('priority'), 1), -r.get('since', 0)))['game']


def _next():
    import launch
    return first_to_go([r for _, r in launch._slots()], launch.kept_games(), launch._process_alive, launch.PRIORITIES)


def _end(pid):
    user_first.end(pid)


def watch(session):
    """a daemon thread for a session holding a slot (launch.py, once its game runs)"""
    if not watching():
        return
    _rerun_when_uncaught()

    def run():
        state = {}
        measured = time.time()
        while session._slot and not getattr(session, 'gave_way', None):
            time.sleep(min(LOOK_S, EVERY_S))
            pid = getattr(session, 'pid', None)
            try:
                users = user_first.playing()
                if pid and users:
                    _give(session, pid, '用户在玩（%s），实例全部让出' % user_first.describe(users))
                    return
                if not on() or time.time() - measured < EVERY_S:
                    continue
                measured = time.time()
                if pid and short(state) and _next() == pid:
                    _give(session, pid, state['why'])
            except Exception as e:  # noqa: BLE001 - a reading failed: looked at again
                state['error'] = repr(e)

    threading.Thread(target=run, name='kksr-give-way', daemon=True).start()


def _give(session, pid, why):
    """its game ended, its slot and lock let go now - not when the script comes round to it - and the folder marked as not whole"""
    session.gave_way = why
    print('kksr: %s gives way (%s): its game ended, this script runs again when there is room' % (os.path.basename(session.instance), why), flush=True)
    _end(pid)
    for let_go in (session._release_slot, session._release_lock):
        try:
            let_go()
        except Exception as e:  # noqa: BLE001 - the other one still
            print('kksr: %r' % e, flush=True)
    try:
        with open(os.path.join(session.folder, 'GAVE_WAY.txt'), 'w', encoding='utf-8') as f:
            f.write('%s 这一局被打断，里面的结果不完整：%s\n' % (time.strftime('%Y-%m-%d %H:%M:%S'), why))
    except OSError:
        pass


def _rerun_when_uncaught():
    if getattr(sys, '_kksr_give_way', False):
        return
    sys._kksr_give_way = True
    before = sys.excepthook

    def hook(kind, value, trace):
        if not issubclass(kind, UserNeedsMemory):
            return before(kind, value, trace)
        done = int(os.environ.get('KKSR_GAVE_WAY', '0'))
        most = RERUNS_USER if '用户在玩' in str(value) else RERUNS
        command = [sys.executable] + list(sys.orig_argv[1:])
        runnable = bool(sys.argv and sys.argv[0] not in ('', '-', '-c') and os.path.isfile(sys.argv[0]))
        if not runnable or done >= most:
            print('kksr: %s; not run again (%s)' % (value, 'given way %d times' % done if runnable else 'no script file'), flush=True)
            sys.stdout.flush()
            os._exit(75)
        print('kksr: %s; %s runs again from its beginning (%d of %d)' % (value, os.path.basename(sys.argv[0]), done + 1, most), flush=True)
        sys.stdout.flush()
        sys.stderr.flush()
        os._exit(subprocess.call(command, env=dict(os.environ, KKSR_GAVE_WAY=str(done + 1))))

    sys.excepthook = hook
    # a session used from a thread: uncaught there it would leave the rest of the script going on without it
    thread_before = threading.excepthook
    threading.excepthook = lambda a: hook(a.exc_type, a.exc_value, a.exc_traceback) if issubclass(a.exc_type, UserNeedsMemory) else thread_before(a)


def guard(pid, keep):
    """for a game left serving without a script (KKSBOT_INSTANCE_KEEP): until it ends or a script takes it (keep.json gone)"""
    import launch
    state = {}
    while launch._process_alive(pid) and os.path.exists(keep):
        time.sleep(EVERY_S)
        if user_first.playing() or on() and short(state) and _next() == pid and os.path.exists(keep):
            _end(pid)
            return


def start_guard(pid, keep):
    if watching():
        subprocess.Popen([sys.executable, os.path.join(HERE, 'give_way.py'), '--guard', str(pid), keep], cwd=HERE,
                         stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, stdin=subprocess.DEVNULL,
                         creationflags=0x08000000 | 0x00000200)  # CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP (2026-12-13: a hidden console of its own - with none, each console program it starts opened a window on the user's desktop)


if __name__ == '__main__' and len(sys.argv) == 4 and sys.argv[1] == '--guard':
    sys.path.insert(0, HERE)
    guard(int(sys.argv[2]), sys.argv[3])
