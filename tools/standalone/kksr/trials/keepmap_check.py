"""WP9 9D: the map kept, the group swapped (the bot's 'keepmap', 2026-12-11) against a fresh load of the same scene.

    python tools/standalone/kksr/trials/keepmap_check.py [rounds]

Cards: set X = the first 4 of the reference cards, set Y = the next 4 (as residency_check.py). Minshuku outside. Per round
(default 3), in one session:
  title, scene X (a fresh load)                         -> pictures X
  scene Y with keepmap (the map kept, the group swapped) -> pictures S   (seconds of the swap)
  title, scene Y (a fresh load)                         -> pictures Y   (seconds of the load)
Pictures: the group's views, held, pershot 0. S against Y next to Y against Y over rounds (the floor).
Results: <session>/keepmap.json and printed (中文报告).
"""
import glob
import itertools
import json
import os
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
KKSR = os.path.dirname(HERE)
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(KKSR)))
sys.path.insert(0, os.path.join(ROOT, 'tools', 'rtbot'))
sys.path.insert(0, KKSR)
os.environ['KKSBOT_INSTANCE'] = '1'
from kksbot import Session, Bot  # noqa: E402
import reference  # noqa: E402
from reference import request, CARD  # noqa: E402
import parity  # noqa: E402

rounds = int(sys.argv[1]) if len(sys.argv) > 1 else 3
others = [c for c in sorted(glob.glob(os.path.join(os.path.dirname(CARD), '**', '*.png'), recursive=True)) if os.path.normcase(c) != os.path.normcase(CARD)]
X = [(CARD, 1)] + [(c, 1) for c in others[:3]]
Y = [(c, 1) for c in others[3:7]]
HOLD = {'id': 'hold', 'hold': True, 'time': 0.3, 'eyes': 0, 'mouth': 0, 'eyebrow': 0, 'look': False}
s = Session(load='light', idle=300, fast=True).start()
folder = s.folder
runs = []


def pictures(b, name):
    request(folder, 'stage', HOLD)
    shot = b.shots(name, shots='group', groupviews='', portraits='', pershot=0)
    request(folder, 'stage', {'id': 'letgo', 'hold': False})
    pics = sorted(p for p in shot.get('pictures', []) if p.endswith('.png'))
    return {p[len(name) + 1:]: os.path.join(folder, p) for p in pics}


with Bot(session=s, caps=['config', 'keep', 'keepmap'], name='keepmap') as b:
    for r in range(rounds):
        b.title()
        t = time.time()
        b.scene('X%d' % r, member=X, settle=12, staybefore=4, **reference.MINSHUKU)
        load_x = round(time.time() - t, 1)
        px = pictures(b, 'X%d' % r)
        t = time.time()
        res = b.scene('S%d' % r, member=Y, settle=12, staybefore=4, **reference.MINSHUKU)
        swap = round(time.time() - t, 1)
        if not res.get('keptMap'):
            print('第 %d 轮：没有走保留地图换人（%s）' % (r + 1, res.get('keptMapRefused') or res.get('keptMapFailed') or res), flush=True)
        ps = pictures(b, 'S%d' % r)
        b.title()
        t = time.time()
        b.scene('Y%d' % r, member=Y, settle=12, staybefore=4, **reference.MINSHUKU)
        load_y = round(time.time() - t, 1)
        py = pictures(b, 'Y%d' % r)
        runs.append({'round': r + 1, 'load X s': load_x, 'swap to Y s': swap, 'swap kept map': bool(res.get('keptMap')),
                     'swap host s': res.get('swapSeconds'), 'load Y s': load_y, 'X': px, 'swap': ps, 'Y': py})
        print('第 %d 轮：新载入 X %.1f s，保留地图换成 Y %.1f s，新载入 Y %.1f s' % (r + 1, load_x, swap, load_y), flush=True)
s.close()
views = sorted(set.intersection(*[set(x['Y']) & set(x['swap']) for x in runs]))
out = {'times': [{k: v for k, v in x.items() if k.endswith(' s') or k == 'swap kept map'} for x in runs], 'views': {}}
for v in views:
    yy = [parity.picture_diff(a['Y'][v], b2['Y'][v]) for a, b2 in itertools.combinations(runs, 2)]
    sy = [parity.picture_diff(a['Y'][v], b2['swap'][v]) for a in runs for b2 in runs]
    out['views'][v] = {'load/load mean': [round(d['mean'], 2) for d in yy], 'swap/load mean': [round(d['mean'], 2) for d in sy],
                       'load/load p99 max': max([d['p99'] for d in yy] or [0]), 'swap/load p99 max': max(d['p99'] for d in sy)}
with open(os.path.join(folder, 'keepmap.json'), 'w', encoding='utf-8') as f:
    json.dump(dict(out, runs=runs), f, ensure_ascii=False, indent=1)
print('用时（秒）：', json.dumps(out['times'], ensure_ascii=False))
print('各机位平均差（新载入对新载入 = 底噪；换人对新载入）：')
for v, d in out['views'].items():
    print('  %-12s %s' % (v, json.dumps(d)))
print('会话目录', folder)
