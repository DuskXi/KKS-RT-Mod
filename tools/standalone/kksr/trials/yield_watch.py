"""Beside the user's game: what it gets and what ours do (2026-11-18: Endfield was played beside the runs).

    python tools/standalone/kksr/trials/yield_watch.py <out.csv> [seconds]

Every ~3 s (one usergame.snapshot, ~2 s): the user's games (usergame.user_games: name, 3D engine %, dedicated MB), ours
(KoikatsuSunshine / CharaStudio with -kksr / -rtbot, the slot programs and their children: 3D %, MB, CPU priority class,
GPU scheduling class), the card's memory in use, the slots held and the scripts waiting. One CSV row per process per sample.
"""
import csv
import ctypes
import json
import os
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
KKSR = os.path.dirname(HERE)
sys.path.insert(0, KKSR)
import usergame  # noqa: E402
import launch  # noqa: E402

out = sys.argv[1]
seconds = float(sys.argv[2]) if len(sys.argv) > 2 else 3600
CPU_CLASSES = {0x40: 'idle', 0x4000: 'below', 0x20: 'normal', 0x8000: 'above', 0x80: 'high'}


def cpu_class(pid):
    k = ctypes.windll.kernel32
    h = k.OpenProcess(0x1000, False, int(pid))
    if not h:
        return ''
    try:
        return CPU_CLASSES.get(k.GetPriorityClass(h), '?')
    finally:
        k.CloseHandle(h)


t0 = time.time()
with open(out, 'w', newline='', encoding='utf-8') as f:
    w = csv.writer(f)
    w.writerow(['t', 'role', 'name', 'pid', 'engine3d', 'compute', 'mb', 'cpu', 'gpu', 'why', 'card_mb', 'slots', 'waiting'])
    while time.time() - t0 < seconds:
        procs = usergame.snapshot()
        rows = usergame.classify(procs)
        card = launch.gpu_used_mb()
        slots = [r.get('instance') for _, r in launch._slots()]
        waiting = len(launch._waiters())
        t = round(time.time() - t0, 1)
        for q, why in rows:
            if why:
                role = 'user'
            elif q['tag'] == 'ours' and (q['mb'] > 50 or q['engine3d'] > 0.5 or q['compute'] > 0.5 or 'koikatsu' in q['name'].lower()):
                role = 'ours'
            else:
                continue
            w.writerow([t, role, q['name'], q['pid'], round(q['engine3d'], 1), round(q['compute'], 1), round(q['mb']), cpu_class(q['pid']),
                        usergame.get_gpu_priority(q['pid']) if role == 'ours' else '', why or '', card, '|'.join(slots), waiting])
        f.flush()
        time.sleep(1)
