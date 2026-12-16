"""WP9 9C, item 1 (docs/standalone/控制反转规划.md 9C): a scene settled by conditions against the bot's seconds.

    python tools/standalone/kksr/trials/c9_settle.py [rounds] [characters]

One instance session; rounds (default 5) of each, taken in turns (A B A B ...):
  A (seconds, as scripts do now)   scene(settle=12) -> hold -> 3 s -> shots(steady=4; pershot 3 s, the default)
  B (conditions)                   scene(settle=0) -> host settle -> hold -> host settle -> shots(steady=0, pershot=0)
Every picture also gets the bot's own settle before it (camera still for the bridge's history frames, the eye still), in both.
The group's seven views and a fixed view (front of the first character). Pictures, view by view: A against A (the floor,
every pair), B against A (every pair); the seconds of each step. (Run 1, 11-18: the exposure itself differs by up to 0.25 stop
between reloads in A - the eye's dead zone - so parity.judge's absolute 0.02-stop mark fails A against A too; the pairs'
spreads are what is compared.) Results: <session>/c9_settle.json and printed.
"""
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
from reference import request  # noqa: E402
from assemble import host  # noqa: E402
import parity  # noqa: E402

rounds = int(sys.argv[1]) if len(sys.argv) > 1 else 5
count = int(sys.argv[2]) if len(sys.argv) > 2 else 4
HOLD = {'id': 'hold', 'hold': True, 'time': 0.3, 'eyes': 0, 'mouth': 0, 'eyebrow': 0, 'look': False}

s = Session(load='light', idle=300, fast=True).start()
folder = s.folder
runs = []
view = None
with Bot(session=s, caps=['config'], name='c9') as b:
    for r in range(rounds):
        for mode in ('A', 'B'):
            name = '%s%d' % (mode, r + 1)
            times = {}
            t = time.time()
            b.scene(name, member=reference._members(count), settle=12 if mode == 'A' else 0, staybefore=4, **reference.MINSHUKU)
            times['scene'] = round(time.time() - t, 2)
            settles = []
            if mode == 'B':
                t = time.time()
                settles.append(host(folder, 'settle'))
                times['settle'] = round(time.time() - t, 2)
            t = time.time()
            request(folder, 'stage', HOLD)
            if mode == 'A':
                time.sleep(3)
            else:
                settles.append(host(folder, 'settle'))
            times['hold'] = round(time.time() - t, 2)
            if view is None:
                loc = b.locate(0)
                view = Bot.view('fixed', loc['eyes'], loc['front'], 2.4, -15, 0.2)
            t = time.time()
            keys = dict(steady=4) if mode == 'A' else dict(steady=0, pershot=0)
            shot = b.shots(name, shots='group', views=view, groupviews='', portraits='', **keys)
            times['shots'] = round(time.time() - t, 2)
            pics = sorted(p for p in shot.get('pictures', []) if p.endswith('.png'))
            times['total'] = round(sum(times.values()), 2)
            runs.append({'name': name, 'mode': mode, 'times': times, 'pictures': {p[len(name) + 1:]: os.path.join(folder, p) for p in pics},
                         'settles': settles})
            print(name, times, [(x['seconds'], x['frames'], x['capped']) for x in settles], flush=True)
            request(folder, 'stage', {'id': 'letgo', 'hold': False})
            b.title()
s.close()

A = [x for x in runs if x['mode'] == 'A']
B = [x for x in runs if x['mode'] == 'B']
views = sorted(set.intersection(*[set(x['pictures']) for x in runs])) if runs else []
per_view = {}
for v in views:
    aa = [parity.picture_diff(x['pictures'][v], y['pictures'][v]) for x, y in itertools.combinations(A, 2)]
    ba = [parity.picture_diff(y['pictures'][v], x['pictures'][v]) for x in B for y in A]

    def spread(ds):
        return {'mean': [round(min(d['mean'] for d in ds), 2), round(statistics.median(d['mean'] for d in ds), 2), round(max(d['mean'] for d in ds), 2)],
                'p99': [min(d['p99'] for d in ds), statistics.median(d['p99'] for d in ds), max(d['p99'] for d in ds)],
                'stops': [round(min(abs(d.get('exposure_stops') or 0) for d in ds), 3), round(max(abs(d.get('exposure_stops') or 0) for d in ds), 3)]}
    per_view[v] = {'A vs A': spread(aa), 'B vs A': spread(ba)}


def med(mode, key):
    v = [x['times'].get(key) for x in runs if x['mode'] == mode and x['times'].get(key) is not None]
    return round(statistics.median(v), 2) if v else None


out = {'rounds': rounds, 'characters': count, 'per view [min, median, max]': per_view,
       'median seconds': {m: {k: med(m, k) for k in ('scene', 'settle', 'hold', 'shots', 'total')} for m in ('A', 'B')},
       'runs': runs}
with open(os.path.join(folder, 'c9_settle.json'), 'w', encoding='utf-8') as f:
    json.dump(out, f, ensure_ascii=False, indent=1)
print('median seconds', json.dumps(out['median seconds'], ensure_ascii=False))
for v, d in per_view.items():
    print('%-14s A/A %s   B/A %s' % (v, json.dumps(d['A vs A']), json.dumps(d['B vs A'])))
print('folder', folder)
