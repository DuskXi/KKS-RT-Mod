"""The bridge's new read-only numbers (2026-11-18: skin jobs, nipple bakes, pubic strands growing, the lights' calibration, the
eye) read every frame or not at all: the pictures must not differ beyond the floor.

    python tools/standalone/kksr/trials/ab_stats.py [rounds]

One session, minshuku outside with 4 characters, held, the eye not set at once (eyeSnap=0) in both arms; per round, in turns:
  N  host settle with stats=0 (the numbers never read) -> the group's pictures
  R  host settle reading BotStats every frame         -> the group's pictures
Pictures are compared view by view: N against N (the floor: the rays' noise makes two pictures of one held scene differ) and R
against N. Results: <session>/ab_stats.json and printed.
"""
import itertools
import json
import os
import statistics
import sys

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

rounds = int(sys.argv[1]) if len(sys.argv) > 1 else 3
s = Session(load='light', idle=300, fast=True).start()
folder = s.folder
runs = []
with Bot(session=s, caps=['config'], name='abstats') as b:
    b.scene('ab', member=reference._members(4), settle=12, staybefore=4, **reference.MINSHUKU)
    request(folder, 'stage', {'id': 'hold', 'hold': True, 'time': 0.3, 'eyes': 0, 'mouth': 0, 'eyebrow': 0, 'look': False})
    loc = b.locate(0)
    view = Bot.view('fixed', loc['eyes'], loc['front'], 2.4, -15, 0.2)
    for r in range(rounds):
        for arm in ('N', 'R'):
            name = '%s%d' % (arm, r + 1)
            st = host(folder, 'settle', stats=0 if arm == 'N' else 1, eyeSnap=0)
            shot = b.shots(name, shots='group', views=view, groupviews='', portraits='', pershot=0)
            pics = sorted(p for p in shot.get('pictures', []) if p.endswith('.png'))
            runs.append({'name': name, 'arm': arm, 'pictures': {p[len(name) + 1:]: os.path.join(folder, p) for p in pics},
                         'settle': {c['name']: c['detail'] for c in st['conditions'] if c['name'] in ('skin', 'lights', 'eye')}})
            print(name, st['frames'], runs[-1]['settle'], flush=True)
    request(folder, 'stage', {'id': 'letgo', 'hold': False})
    b.title()
s.close()
N = [x for x in runs if x['arm'] == 'N']
R = [x for x in runs if x['arm'] == 'R']
views = sorted(set.intersection(*[set(x['pictures']) for x in runs]))
out = {'per view': {}, 'runs': runs}
for v in views:
    nn = [parity.picture_diff(x['pictures'][v], y['pictures'][v]) for x, y in itertools.combinations(N, 2)]
    rn = [parity.picture_diff(y['pictures'][v], x['pictures'][v]) for x in R for y in N]
    identical = sum(1 for d in rn if d['max'] == 0)
    out['per view'][v] = {'N vs N mean': [round(d['mean'], 3) for d in nn], 'R vs N mean': [round(d['mean'], 3) for d in rn],
                          'N vs N p99 max': max(d['p99'] for d in nn), 'R vs N p99 max': max(d['p99'] for d in rn),
                          'R vs N identical pairs': identical, 'pairs': len(rn)}
with open(os.path.join(folder, 'ab_stats.json'), 'w', encoding='utf-8') as f:
    json.dump(out, f, ensure_ascii=False, indent=1)
for v, d in out['per view'].items():
    print('%-14s N/N mean %s (median %.2f)  R/N mean %s (median %.2f)  p99 max %s / %s  identical %d of %d' % (
        v, d['N vs N mean'], statistics.median(d['N vs N mean']), d['R vs N mean'], statistics.median(d['R vs N mean']),
        d['N vs N p99 max'], d['R vs N p99 max'], d['R vs N identical pairs'], d['pairs']))
print('folder', folder)
