"""WP9 9D residency: another set of cards on the same map, in place (the bot's member command) against a reload (2026-11-18).

    python tools/standalone/kksr/trials/residency_check.py [rounds]

Cards: set X = the first 4 of reference._members, set Y = the next 4. Minshuku outside. Per round (default 2), in one session:
  load X (scene)                               -> pictures X_load
  member() x4: X's places given Y's cards      -> pictures Y_swap      (seconds of the swaps)
  load Y (scene, a reload)                      -> pictures Y_load      (seconds of the load)
Pictures: the group's views, held, pershot 0. Y_swap against Y_load next to Y_load against Y_load (the floor, over rounds).
Results: <session>/residency.json and printed.
"""
import glob
import itertools
import json
import os
import statistics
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

rounds = int(sys.argv[1]) if len(sys.argv) > 1 else 2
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


with Bot(session=s, caps=['config', 'keep'], name='residency') as b:
    for r in range(rounds):
        t = time.time()
        b.scene('X%d' % r, member=X, settle=12, staybefore=4, **reference.MINSHUKU)
        load_x = round(time.time() - t, 1)
        px = pictures(b, 'X%d' % r)
        t = time.time()
        for i, (card, outfit) in enumerate(Y):
            b.member(i, card, outfit)
        swap = round(time.time() - t, 1)
        ps = pictures(b, 'S%d' % r)
        b.title()
        t = time.time()
        b.scene('Y%d' % r, member=Y, settle=12, staybefore=4, **reference.MINSHUKU)
        load_y = round(time.time() - t, 1)
        py = pictures(b, 'Y%d' % r)
        b.title()
        runs.append({'round': r + 1, 'load X s': load_x, 'swap to Y s': swap, 'load Y s': load_y, 'X': px, 'swap': ps, 'Y': py})
        print('round %d: load X %.1f s, swap to Y %.1f s, load Y %.1f s' % (r + 1, load_x, swap, load_y), flush=True)
s.close()
views = sorted(set.intersection(*[set(x['Y']) & set(x['swap']) for x in runs]))
out = {'times': [{k: v for k, v in x.items() if k.endswith(' s')} for x in runs], 'views': {}}
for v in views:
    yy = [parity.picture_diff(a['Y'][v], b2['Y'][v]) for a, b2 in itertools.combinations(runs, 2)]
    sy = [parity.picture_diff(a['Y'][v], b2['swap'][v]) for a in runs for b2 in runs]
    out['views'][v] = {'load/load mean': [round(d['mean'], 2) for d in yy], 'swap/load mean': [round(d['mean'], 2) for d in sy],
                       'load/load p99 max': max([d['p99'] for d in yy] or [0]), 'swap/load p99 max': max(d['p99'] for d in sy)}
with open(os.path.join(folder, 'residency.json'), 'w', encoding='utf-8') as f:
    json.dump(dict(out, runs=runs), f, ensure_ascii=False, indent=1)
print(json.dumps(out['times']))
for v, d in out['views'].items():
    print('  %-12s %s' % (v, json.dumps(d)))
print('folder', folder)
