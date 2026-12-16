"""WP9 9B (Free H entered directly) and 9D (the kept H scene reset in place), 2026-11-18.

    python tools/standalone/kksr/trials/h_direct_reset.py [rounds]

Part 1, the entry: rounds (default 3) of each, in turns: hscene(direct=0: the title's menu) and hscene(direct=1), each followed
by the same pictures (the default and three fixed views round her, pershot 0) and the title. Pictures view by view: menu/menu
(the floor) and direct/menu; the entry's seconds.
Part 2, the reset: hscene(direct=1) kept -> pictures R0 -> pose aibu/1, all clothes off, a held motion -> reset -> pictures R1
-> the same hscene again (it should reuse the kept scene: no reload) -> pictures R2. R1 and R2 against R0 next to the floor of
part 1 (reloads of one scene); the seconds of reset + pictures against a reload.
Results: <session>/h_direct_reset.json and printed.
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
from reference import CARD  # noqa: E402
import parity  # noqa: E402

rounds = int(sys.argv[1]) if len(sys.argv) > 1 else 3  # 0: part 2 only (its floor from part 1 of an earlier run: --floor <folder>)
SCENE = dict(heroine=CARD, outfit=1, mapmatch='MinsyukuMyroom', timezone=1, settle=10)
s = Session(load='light', idle=300, fast=True).start()
folder = s.folder
runs, views = [], {}


def pictures(h, name):
    if 'v' not in views:
        loc = h.locate(0)
        views['v'] = '|'.join(h.view('v%d' % i, loc['eyes'], loc['front'], 1.6, yaw, 0.1) for i, yaw in enumerate((0, 50, -50)))
    t = time.time()
    shot = h.shots(name, shots='none', views=views['v'], pershot=0)
    pics = sorted(p for p in shot.get('pictures', []) if p.endswith('.png'))
    return {p[len(name) + 1:]: os.path.join(folder, p) for p in pics}, round(time.time() - t, 1)


with HBot(session=s, caps=['config', 'keep'], name='h_direct_reset') as h:
    for r in range(rounds):
        for arm in (('menu', 'direct') if r % 2 == 0 else ('direct', 'menu')):
            name = '%s%d' % (arm, r + 1)
            t = time.time()
            h.hscene(name, direct=0 if arm == 'menu' else 1, **SCENE)
            entry = round(time.time() - t, 1)
            pics, shots = pictures(h, name)
            runs.append({'name': name, 'arm': arm, 'entry': entry, 'shots': shots, 'pictures': pics})
            print(name, 'entry %.1f s, pictures %.1f s' % (entry, shots), flush=True)
            h.title()
    # part 2
    t = time.time()
    h.hscene('R', direct=1, **SCENE)
    load = round(time.time() - t, 1)
    r0, s0 = pictures(h, 'R0')
    h.pose('aibu/1')
    h.nude(True)
    h.motion('WLoop@0.5')
    time.sleep(2)
    t = time.time()
    put_back = h.reset()
    reset_s = round(time.time() - t, 1)
    r1, s1 = pictures(h, 'R1')
    t = time.time()
    again = h.hscene('R', direct=1, **SCENE)
    again_s = round(time.time() - t, 1)
    r2, s2 = pictures(h, 'R2')
    h.title()
s.close()

menu = [x for x in runs if x['arm'] == 'menu']
direct = [x for x in runs if x['arm'] == 'direct']
names = sorted(set.intersection(*[set(x['pictures']) for x in runs] + [set(r0), set(r1), set(r2)]))
out = {'entry seconds': {a: [x['entry'] for x in runs if x['arm'] == a] for a in ('menu', 'direct')},
       'reset': {'load s': load, 'reset s': reset_s, 'hscene again s': again_s, 'put back': put_back, 'again': again}, 'views': {}}
for v in names:
    mm = [parity.picture_diff(a['pictures'][v], b['pictures'][v]) for a, b in itertools.combinations(menu, 2)]
    dm = [parity.picture_diff(a['pictures'][v], b['pictures'][v]) for a in menu for b in direct]
    rr = [parity.picture_diff(r0[v], x[v]) for x in (r1, r2)]
    out['views'][v] = {'menu/menu mean': [round(d['mean'], 2) for d in mm], 'direct/menu mean median': round(statistics.median(d['mean'] for d in dm), 2),
                       'direct/menu mean max': round(max(d['mean'] for d in dm), 2), 'menu/menu p99 max': max(d['p99'] for d in mm),
                       'direct/menu p99 max': max(d['p99'] for d in dm), 'R0/R1 (reset)': [round(rr[0]['mean'], 2), rr[0]['p99']],
                       'R0/R2 (reused)': [round(rr[1]['mean'], 2), rr[1]['p99']]}
with open(os.path.join(folder, 'h_direct_reset.json'), 'w', encoding='utf-8') as f:
    json.dump(dict(out, runs=runs, r=[r0, r1, r2]), f, ensure_ascii=False, indent=1)
print('entry seconds', out['entry seconds'])
print('reset', json.dumps(out['reset'], ensure_ascii=False)[:600])
for v, d in out['views'].items():
    print('  %-14s %s' % (v, json.dumps(d)))
print('folder', folder)
