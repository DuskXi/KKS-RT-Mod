"""Run an offline GPU program (a liquid check, a solver test, a referee) beside the game instances instead of holding the run lock
alone (2026-11-18: the old way, a KKS and the lock, is too slow; the liquid line's checks held the lock alone for hours at about
a quarter of the card while every game run waited).

    python tools/standalone/kksr/gpu_slot.py --mb 8192 -- obj\\check\\gpu_x67.exe [args...]
    python tools/standalone/kksr/gpu_slot.py --mb 4096 --priority high -- python liquid_offline\\run.py ...

What it takes:
  - the run lock shared, as light runs take it: a heavy run (anything timed, a shader build) waits for it and it waits for one;
  - a video memory slot in G:\\.kksr_slots, as the instances take theirs (launch.py _take_slot): the card's use now plus what each
    running instance or program may still take (its budget less what its process holds) plus --mb under 22 GB (2 GB more kept free
    while the user plays); waiters of a higher priority first (one step up per 10 minutes waited); no heavy instance beside it.
The user's own KKS has the machine to itself (2026-12-13, user_first.py): nothing starts beside it, and a program running when it
starts is ended with everything under it and run again from its beginning once the user has stopped.
While another game of the user's runs (usergame.py) it waits until nothing else holds a slot, and the program and its children run
below normal CPU and GPU priority (followed every 15 s: back to normal when the user stops).
The program's own exit code is returned. A run that measures time still takes the lock alone (tools/rtbot/with_lock.ps1, heavy).
--mb is the most the program may use (the offline checks' own cap is 8 GB): it is reserved until the program ends.
"""
import argparse
import json
import os
import subprocess
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import launch  # noqa: E402


AGAIN = object()  # ended for the user's own KKS: to be run again


def main():
    while True:
        code = once()
        if code is not AGAIN:
            return code


def end_tree(root):
    for pid in launch.user_first.tree([root]):
        launch.user_first.end(pid)


def once():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument('--mb', type=int, required=True, help='the most video memory the program may use (reserved for it)')
    ap.add_argument('--priority', choices=sorted(launch.PRIORITIES), default='normal')
    ap.add_argument('--hours', type=float, default=3.0, help='give up waiting after this long')
    ap.add_argument('--name', default='', help='what it is, for the slot file (default: the program)')
    ap.add_argument('command', nargs=argparse.REMAINDER)
    a = ap.parse_args()
    cmd = a.command[1:] if a.command[:1] == ['--'] else a.command
    if not cmd:
        ap.error('no program given (after --)')
    name = a.name or os.path.basename(cmd[0])
    start = time.time()
    os.makedirs(launch.WAITING, exist_ok=True)
    launch.user_first.start_guard()
    held_s = 0.0
    mine = os.path.join(launch.WAITING, '%d.json' % os.getpid())
    with open(mine, 'w', encoding='utf-8') as f:
        json.dump({'owner': os.getpid(), 'priority': a.priority, 'since': start, 'tier': 'offline'}, f)
    lock = None
    told = False
    try:
        while True:
            if launch.user_first.held():
                if lock is not None:
                    launch.ctypes.windll.kernel32.CloseHandle(lock)
                    lock = None
                held_s += launch.user_first.wait('gpu_slot')
            live = launch._slots()
            user = launch.user_game_running()
            held = launch.gpu_dedicated_by_pid() if live else {}
            used = launch.gpu_used_mb()
            limit = launch.CARD_LIMIT_MB - (launch.USER_GAME_MARGIN_MB if user else 0)
            ahead = [w for w in launch._waiters() if w.get('owner') != os.getpid() and launch._rank(w) > launch._rank({'priority': a.priority, 'since': start})]
            needed = launch.card_needed_mb(live, held, max(used, 0), a.mb, a.mb)  # 2026-12-12: the loads one at a time
            fits = (used < 0 or needed <= limit) and not any(r.get('tier') == 'heavy' for _, r in live) and \
                not (user and live) and not ahead
            if fits and lock is None and not launch._heavy_queued():
                lock = launch._open_shared_lock(alone=False)  # None while a heavy run holds it
            if fits and lock is not None:
                break
            if lock is not None and not fits:
                launch.ctypes.windll.kernel32.CloseHandle(lock)  # not kept while waiting for memory: a heavy run may go first
                lock = None
            if time.time() - start - held_s > a.hours * 3600:
                print('gpu_slot: no slot in %.1f h' % a.hours, flush=True)
                return 75
            if not told:
                print('gpu_slot: waiting (%s; card %d MB in use; with this one, all settled and the largest load on top: %d MB%s%s)' % (
                    'the run lock: a heavy run holds it' if fits else 'video memory or priority', used, needed,
                    '; the user plays' if user else '', '; %d of a higher priority waiting' % len(ahead) if ahead else ''), flush=True)
                told = True
            time.sleep(3)
    finally:
        try:
            os.remove(mine)
        except OSError:
            pass
    os.makedirs(launch.SLOTS, exist_ok=True)
    slot = os.path.join(launch.SLOTS, '%d_%d.json' % (os.getpid(), int(time.time() * 1000)))
    try:
        below = launch.user_game_running()
        proc = subprocess.Popen(cmd, creationflags=0x00004000 if below else 0)  # BELOW_NORMAL while the user plays
        # 2026-11-18: while it runs, the program and every process it started follow the user: below normal CPU
        # and GPU priority while the user plays, normal again when not (checked every 15 s)
        import threading

        def follow():
            state = {}
            while proc.poll() is None:
                want = launch.user_game_running()
                procs = launch.usergame.snapshot()
                tree, todo = set(), [proc.pid]
                while todo:
                    x = todo.pop()
                    if x not in tree:
                        tree.add(x)
                        todo.extend(q['pid'] for q in procs.values() if q['ppid'] == x)
                for pid in tree:
                    cpu, gpu = state.get(pid, (None, None))
                    if cpu != want and launch.usergame.set_cpu_priority(pid, want):
                        cpu = want
                        print('gpu_slot: pid %d (%s) at %s CPU priority' % (pid, procs.get(pid, {}).get('name', '?'), 'below normal' if want else 'normal'), flush=True)
                    # the GPU class: only a process with a D3D device takes it (set again every 15 s until it does)
                    if gpu != want and (want or gpu is not None) and launch.usergame.set_gpu_priority(pid, 'below_normal' if want else 'normal'):
                        gpu = want
                        print('gpu_slot: pid %d (%s) at %s GPU priority' % (pid, procs.get(pid, {}).get('name', '?'), 'below normal' if want else 'normal'), flush=True)
                    state[pid] = (cpu, gpu)
                for _ in range(15):
                    if proc.poll() is not None:
                        return
                    time.sleep(1)
        threading.Thread(target=follow, name='gpu_slot-yield', daemon=True).start()
        with open(slot, 'w', encoding='utf-8') as f:
            json.dump({'owner': os.getpid(), 'tier': 'offline', 'budget': a.mb, 'instance': name, 'folder': os.getcwd(),
                       'since': time.time(), 'priority': a.priority, 'game': proc.pid}, f)
        print('gpu_slot: %s running (pid %d, %d MB reserved) after %.0f s waiting' % (name, proc.pid, a.mb, time.time() - start), flush=True)
        while True:
            try:
                return proc.wait(timeout=1)
            except subprocess.TimeoutExpired:
                users = launch.user_first.playing()
                if users:
                    print('gpu_slot: 用户在玩（%s）：%s 结束，等用户退出后从头再跑' % (launch.user_first.describe(users), name), flush=True)
                    end_tree(proc.pid)
                    proc.wait(timeout=30)
                    return AGAIN
    finally:
        for p in (slot,):
            try:
                os.remove(p)
            except OSError:
                pass
        if lock is not None:
            launch.ctypes.windll.kernel32.CloseHandle(lock)


if __name__ == '__main__':
    sys.exit(main())
