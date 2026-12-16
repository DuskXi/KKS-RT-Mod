"""Does the bot's default pershot (3 s before each view) change any picture against 0? (2026-11-18: before the
default changes, three more kinds of scene beside 9C's minshuku outside.)

    python tools/standalone/kksr/trials/pershot_check.py h|hviews|indoor|studio [rounds]

Per round (default 4) one load; in it both arms, their order alternating (A B, B A, ...):
  A  shots(pershot default: 3 s)        B  shots(pershot=0)
everything else as scripts do it now (the bot's settle, its per-picture settle: camera still frames, the eye still).
  h       Free H in the minshuku room (Vulpisfoglia, swimsuit), the bot's default H shots - not held: her idle motion, the
          clothes' and the hair's physics go on. (11-18: the default H shot does not wait pershot at all)
  hviews  the same scene, three fixed views round her (views=: each waits pershot first)
  indoor  the main game's minshuku room at night (its lamps: the lights' calibration), 2 characters, the group's views
  studio  the official scene cs0005956 (three people at a desk lamp), its own poses; the default picture (its own camera)
          and three fixed views round its first character (11-18: the default picture alone does not wait pershot)
Pictures, view by view: A against A over the rounds (the floor) and B against A (every pair, same round and across). The arm
passes a view when B/A's median mean difference and its worst p99 are within A/A's (A/A's worst, and its median x 1.25).
Results: <session>/pershot_<kind>.json and printed.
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
from kksbot import Session  # noqa: E402
from kksbot.h import HBot  # noqa: E402
import reference  # noqa: E402
from reference import CARD  # noqa: E402
import parity  # noqa: E402

kind = sys.argv[1]
rounds = int(sys.argv[2]) if len(sys.argv) > 2 else 4
assert kind in ('h', 'hviews', 'indoor', 'studio')
s = (Session(load='heavy', idle=600, fast=True, studio=True) if kind == 'studio' else Session(load='light', idle=300, fast=True)).start()
folder = s.folder
runs = []
runs_views = {}


def load(h, name):
    if kind in ('h', 'hviews'):
        h.hscene(name, heroine=CARD, outfit=1, mapmatch='MinsyukuMyroom', timezone=1, settle=10)
    elif kind == 'indoor':
        h.scene(name, member=reference._members(2), settle=12, staybefore=2, mapmatch='MinsyukuMyroom', cycle='Night')
    else:
        h.studio_scene('Official/koikatu_cs0005956.png', settle=10)


with HBot(session=s, caps=['config'], name='pershot_' + kind) as h:
    for r in range(rounds):
        t = time.time()
        load(h, 'L%d' % (r + 1))
        loaded = round(time.time() - t, 1)
        for arm in (('A', 'B') if r % 2 == 0 else ('B', 'A')):
            name = '%s%d' % (arm, r + 1)
            keys = {} if arm == 'A' else {'pershot': 0}
            if kind == 'indoor':
                keys.update(shots='group', groupviews='', portraits='')
            elif kind in ('hviews', 'studio'):
                if 'views' not in runs_views:
                    loc = h.locate(0)
                    runs_views['views'] = '|'.join(h.view('v%d' % i, loc['eyes'], loc['front'], 1.6, yaw, 0.1) for i, yaw in enumerate((0, 50, -50)))
                keys.update(shots='none', views=runs_views['views'])  # the default picture, then the three views
            t = time.time()
            shot = h.shots(name, **keys)
            took = round(time.time() - t, 1)
            pics = sorted(p for p in shot.get('pictures', []) if p.endswith('.png'))
            runs.append({'name': name, 'arm': arm, 'round': r + 1, 'load': loaded, 'shots': took, 'count': len(pics),
                         'pictures': {p[len(name) + 1:]: os.path.join(folder, p) for p in pics}})
            print(name, 'load %.0f s, %d pictures in %.1f s' % (loaded, len(pics), took), flush=True)
        if kind != 'studio':  # 11-18: Studio has no title screen (the command waited for ever); the next load replaces the scene
            h.title()
s.close()

A = [x for x in runs if x['arm'] == 'A']
B = [x for x in runs if x['arm'] == 'B']
views = sorted(set.intersection(*[set(x['pictures']) for x in runs])) if runs else []
per_view, passed = {}, 0
for v in views:
    aa = [parity.picture_diff(x['pictures'][v], y['pictures'][v]) for x, y in itertools.combinations(A, 2)]
    ba = [parity.picture_diff(y['pictures'][v], x['pictures'][v]) for x in B for y in A]
    am, bm = [d['mean'] for d in aa], [d['mean'] for d in ba]
    ok = statistics.median(bm) <= max(max(am), 1.25 * statistics.median(am)) and max(d['p99'] for d in ba) <= max(d['p99'] for d in aa) * 1.25
    passed += ok
    per_view[v] = {'A/A mean [min, median, max]': [round(min(am), 2), round(statistics.median(am), 2), round(max(am), 2)],
                   'B/A mean [min, median, max]': [round(min(bm), 2), round(statistics.median(bm), 2), round(max(bm), 2)],
                   'A/A p99 max': max(d['p99'] for d in aa), 'B/A p99 max': max(d['p99'] for d in ba),
                   'A/A stops max': round(max(abs(d.get('exposure_stops') or 0) for d in aa), 3),
                   'B/A stops max': round(max(abs(d.get('exposure_stops') or 0) for d in ba), 3), 'within': ok}
secs = {arm: round(statistics.median(x['shots'] for x in runs if x['arm'] == arm), 1) for arm in ('A', 'B')}
out = {'kind': kind, 'rounds': rounds, 'views': len(views), 'views within': passed, 'median shots seconds': secs,
       'per view': per_view, 'runs': runs}
with open(os.path.join(folder, 'pershot_%s.json' % kind), 'w', encoding='utf-8') as f:
    json.dump(out, f, ensure_ascii=False, indent=1)
print('%s: %d of %d views within A/A; shots median A %.1f s, B %.1f s' % (kind, passed, len(views), secs['A'], secs['B']))
for v, d in per_view.items():
    print('  %-28s A/A %s  B/A %s  p99 %s/%s  stops %s/%s  %s' % (v[-28:], d['A/A mean [min, median, max]'], d['B/A mean [min, median, max]'],
          d['A/A p99 max'], d['B/A p99 max'], d['A/A stops max'], d['B/A stops max'], 'ok' if d['within'] else 'OUT'))
print('folder', folder)
